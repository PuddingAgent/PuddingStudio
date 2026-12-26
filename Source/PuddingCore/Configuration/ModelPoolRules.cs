using System.IO.Enumeration;

namespace PuddingCode.Configuration;

public sealed class ModelConfigException(string message) : Exception(message);

/// <summary>Pure configuration validation and static candidate expansion. Runtime admission belongs to the scheduler.</summary>
public static class ModelPoolRules
{
    public static ModelPoolsConfig Defaults() => new([
        new() { PoolId = "pool_lightweight", Name = "轻量处理池", IsSystem = true },
        new() { PoolId = "pool_reasoning", Name = "深度推理池", IsSystem = true },
        new() { PoolId = "pool_coding", Name = "主力编码池", IsSystem = true, AllowCodeWrite = true },
        new() { PoolId = "pool_reviewer", Name = "独立验收池", IsSystem = true }
    ]);

    private static bool Text(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value == value.Trim() && !value.Any(char.IsControl);

    public static bool IsValidId(string? id) => id is { Length: > 0 and <= 128 } &&
        char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static void Validate(ModelParameters? parameters)
    {
        if (parameters == null) return;
        if (parameters.MaxOutputTokens is <= 0 ||
            parameters.Temperature is { } t && (!double.IsFinite(t) || t is < 0 or > 2) ||
            parameters.ReasoningEffort != null && !Text(parameters.ReasoningEffort) ||
            parameters.ThinkingMode != null && !Text(parameters.ThinkingMode) ||
            parameters.Extra?.Keys.Any(k => !Text(k)) == true)
            throw new ModelConfigException("请检查模型参数，温度应在 0 到 2 之间，输出上限须为正数。");
    }

    public static void Validate(CliProvider provider)
    {
        if (!IsValidId(provider.ProviderId) || !Text(provider.Name) ||
            provider.Driver is not ("dsh" or "codex" or "antigravity" or "claude") ||
            provider.MaxConcurrent <= 0 || provider.Models == null)
            throw new ModelConfigException("请检查提供方标识、名称、工具类型和并发上限。");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in provider.Models)
        {
            if (model == null || !Text(model.ModelId) || !ids.Add(model.ModelId) || !Text(model.Name) ||
                model.Source is not ("manual" or "discovered") || model.MaxConcurrent <= 0 ||
                model.CapabilityTags == null || model.CapabilityTags.Any(tag => !Text(tag)) || model.PriceWindows == null)
                throw new ModelConfigException("请检查模型标识、名称、来源、能力标签和并发上限，模型标识不可重复。");
            Validate(model.DefaultParameters);
            var windows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var window in model.PriceWindows)
            {
                if (window == null || !Text(window.WindowKey) || !windows.Add(window.WindowKey) ||
                    !Text(window.TimeZoneId) || !TimeZoneInfo.TryFindSystemTimeZoneById(window.TimeZoneId, out _) ||
                    !TimeOnly.TryParseExact(window.StartLocalTime, "HH:mm", out var start) ||
                    !TimeOnly.TryParseExact(window.EndLocalTime, "HH:mm", out var end) || start == end ||
                    window.DaysOfWeek == null || window.DaysOfWeek.Any(day =>
                        !Enum.TryParse<DayOfWeek>(day, true, out var value) || !Enum.IsDefined(value)) ||
                    window.ExpiresAtUtc <= window.EffectiveAtUtc)
                    throw new ModelConfigException("请检查错峰时段的名称、时区、星期和起止时间。");
            }
        }
    }

    public static void Validate(ModelPool pool, IReadOnlyList<UnifiedModel>? catalog = null)
    {
        if (!IsValidId(pool.PoolId) || !Text(pool.Name) || pool.Scope is not ("global" or "workspace") ||
            pool.RoutingStrategy is not ("priority_overflow" or "weighted_rr" or "least_busy" or "cost_first") ||
            pool.AgentAcquisitionMode is not ("reuse_then_spawn" or "always_spawn_task_bound" or "reuse_resident_only") ||
            pool.MaxConcurrent <= 0 || pool.Members == null || pool.ExcludedModelPatterns == null ||
            pool.ExcludedModelPatterns.Any(p => !Text(p)))
            throw new ModelConfigException("请检查模型池标识、名称、策略、并发上限和排除规则。");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in pool.Members)
        {
            if (member == null || !IsValidId(member.MemberId) || !ids.Add(member.MemberId) ||
                member.SourceKind is not ("api" or "cli") || !Text(member.ProviderId) || !Text(member.ModelId) ||
                member.Priority < 0 || member.Weight <= 0 || member.MaxConcurrent <= 0)
                throw new ModelConfigException("请检查成员标识、模型来源、优先级、权重和并发上限，成员标识不可重复。");
            Validate(member.Parameters);
            if (catalog != null && Find(catalog, member) == null)
                throw new ModelConfigException("模型目录中找不到所选模型，请刷新后重新选择。");
        }
    }

    private static UnifiedModel? Find(IReadOnlyList<UnifiedModel> catalog, ModelPoolMember member) =>
        catalog.FirstOrDefault(m => m.SourceKind == member.SourceKind &&
            string.Equals(m.ProviderId, member.ProviderId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.ModelId, member.ModelId, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<ModelPool> Merge(IEnumerable<ModelPool> global, IEnumerable<ModelPool> workspace)
    {
        var pools = global.ToDictionary(p => p.PoolId, StringComparer.Ordinal);
        foreach (var pool in workspace) pools[pool.PoolId] = pool;
        return pools.Values.ToArray();
    }

    public static ResolvedModelPool Expand(ModelPool pool, IReadOnlyList<UnifiedModel> catalog)
    {
        Validate(pool);
        if (!pool.IsEnabled) return new(pool, []);
        var candidates = new List<ModelPoolCandidate>();
        foreach (var member in pool.Members.OrderBy(m => m.Priority))
        {
            if (!member.Enabled || Find(catalog, member) is not { IsAvailable: true } model ||
                pool.ExcludedModelPatterns.Any(p => FileSystemName.MatchesSimpleExpression(p, model.ModelId, true)))
                continue;
            var ceiling = Math.Min(Math.Min(pool.MaxConcurrent, member.MaxConcurrent),
                Math.Min(model.ProviderMaxConcurrent, model.MaxConcurrent));
            if (ceiling > 0)
                candidates.Add(new(member, model, ceiling, (model.DefaultParameters ?? new()).Overlay(member.Parameters)));
        }
        return new(pool, candidates);
    }
}
