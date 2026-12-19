using System.Text.Json;
using PuddingCliQuota;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// 查询本机 CLI 工具的剩余额度与重置时间（本期支持 <c>agy</c> / <c>antigravity</c>）。
/// <para>
/// 仿 <see cref="ProviderBalanceTool"/> 设计：走统一的 <see cref="ICliQuotaService"/>（带 60–300s 内存缓存与并发合流），
/// 查询失败时明确返回错误原因，绝不伪造 0% 额度。
/// </para>
/// </summary>
[Tool(
    id: "cli_quota",
    name: "CLI 额度",
    description: "查询本机 CLI 工具（当前支持 agy / 反重力）的剩余模型额度与重置时间。【何时用】长任务前核对 agy 剩余周/5小时额度、怀疑额度耗尽或受限时排查、向用户汇报当前 agy 额度时。【怎么用】tool 可选，缺省 agy（兼容 antigravity）；refresh 可选，默认 false 优先命中缓存避免重复耗时 ~12s。【坑】部分模型组的 5 小时限额可能为 disabled（不代表 0%）；查询失败时不伪造数值，请按返回错误排查。",
    CatalogPath = "智能体/模型",
    ShortDescription = "查询 CLI 额度")]
public sealed class CliQuotaTool(ICliQuotaService quotaService) : PuddingToolBase<CliQuotaArgs>
{
    private readonly ICliQuotaService _quotaService =
        quotaService ?? throw new ArgumentNullException(nameof(quotaService));

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        CliQuotaArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var tool = string.IsNullOrWhiteSpace(args.Tool) ? CliQuotaService.AgyTool : args.Tool.Trim();
        var snapshot = await _quotaService
            .GetQuotaAsync(tool, forceRefresh: args.Refresh, ct)
            .ConfigureAwait(false);

        if (!snapshot.IsAvailable)
        {
            return ToolExecutionResult.Fail(
                snapshot.Error ?? $"无法查询 CLI 工具 '{tool}' 的额度（{snapshot.ErrorCode ?? "unknown"}）。");
        }

        return ToolExecutionResult.Ok(ToJson(snapshot));
    }

    /// <summary>回执序列化：结构化输出模型组、周/5h 剩余百分比（含 disabled）与重置时间。</summary>
    public static string ToJson(CliQuotaSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        return JsonSerializer.Serialize(new
        {
            tool = snapshot.Tool,
            driver = snapshot.Driver,
            isAvailable = snapshot.IsAvailable,
            fromCache = snapshot.FromCache,
            queriedAtUtc = snapshot.QueriedAtUtc.ToString("O"),
            cacheExpiresAtUtc = snapshot.CacheExpiresAtUtc?.ToString("O"),
            groups = snapshot.Groups.Select(g => new
            {
                groupName = g.GroupName,
                limits = g.Limits.Select(l => new
                {
                    window = l.Window,
                    windowKind = l.WindowKind,
                    remainingPercent = l.RemainingPercent,
                    isDisabled = l.IsDisabled,
                    resetAtUtc = l.ResetAtUtc?.ToString("O"),
                }).ToList(),
            }).ToList(),
            note = "disabled 表示该限额窗口未启用，不代表 0%；默认走内存缓存，传 refresh=true 可强制刷新。",
        });
    }
}

/// <summary>CLI 额度查询工具参数。</summary>
public sealed record CliQuotaArgs
{
    /// <summary>CLI 工具名称（缺省 agy；兼容 antigravity）。</summary>
    public string? Tool { get; init; }

    /// <summary>是否绕过缓存强制重新执行 <c>agy usage</c>（默认 false）。</summary>
    public bool Refresh { get; init; }
}
