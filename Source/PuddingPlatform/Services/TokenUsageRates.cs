using PuddingCode.Abstractions;
using PuddingCode.Models;

namespace PuddingPlatform.Services;

/// <summary>RMB per million tokens. Only an official, undiscounted DeepSeek tariff opts in.</summary>
internal readonly record struct TokenUsageRates(
    decimal Input, decimal CacheHit, decimal Output, DateTimeOffset? PeakPricingSince = null)
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);

    // Take one catalog snapshot for a page of receipts or a ledger rebuild.
    public static Func<string?, string?, TokenUsageRates> Lookup(ILlmConfigService? config)
    {
        var models = new Dictionary<string, TokenUsageRates>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in config?.GetAllModels() ?? [])
        {
            if (!string.IsNullOrWhiteSpace(model.ProviderId) && !string.IsNullOrWhiteSpace(model.ModelId))
                models.TryAdd(Key(model.ProviderId, model.ModelId), FromModel(config, model, model.ProviderId));
        }
        return (providerId, modelId) => models.GetValueOrDefault(Key(providerId, modelId));

        static string Key(string? providerId, string? modelId) => $"{providerId}\u001f{modelId}";
    }

    public static TokenUsageRates FromModel(ILlmConfigService? config, LlmModelInfo? model, string? providerId)
    {
        if (model is null) return default;
        var input = model.InputPricePer1MTokens;
        var hit = model.CacheHitPricePer1MTokens;
        var output = model.OutputPricePer1MTokens;
        var fixedRates = new TokenUsageRates(input, hit > 0 ? hit : input, output);

        // https://api-docs.deepseek.com/zh-cn/quick_start/pricing/
        // An identically named model on a proxy, a custom quote or an already halved
        // price must keep its own rates. Never apply a schedule to a model-only fallback.
        DateTimeOffset? since = (model.ModelId.ToLowerInvariant(), input, hit, output) switch
        {
            ("deepseek-flash" or "deepseek-v4-flash" or "deepseek-v4-flash-vision-exp", 2m, 0.04m, 8m)
                => new DateTimeOffset(2026, 9, 10, 12, 0, 0, Beijing),
            ("deepseek-v4-pro", 9m, 0.30m, 27m)
                => new DateTimeOffset(2026, 8, 17, 0, 0, 0, Beijing),
            _ => null
        };
        if (since is null || string.IsNullOrWhiteSpace(providerId)
            || !string.Equals(providerId, model.ProviderId, StringComparison.OrdinalIgnoreCase))
            return fixedRates;

        var provider = config?.GetEnabledProviders().FirstOrDefault(p =>
            string.Equals(p.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
        return Uri.TryCreate(provider?.BaseUrl, UriKind.Absolute, out var url)
            && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.IdnHost == "api.deepseek.com"
            ? fixedRates with { PeakPricingSince = since }
            : fixedRates;
    }

    private bool IsOffPeak(DateTimeOffset occurredAt)
    {
        if (PeakPricingSince is not { } since || occurredAt < since) return false;
        var local = occurredAt.ToOffset(Beijing);
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
            || local.Hour is < 9 or >= 12 and < 14 or >= 18)
            return true;

        // Published holiday periods after the tariffs took effect (国务院办公厅
        // 国办发明电〔2025〕7号、〔2026〕10号). Weekends always qualify, even on make-up days.
        var day = local.Month * 100 + local.Day;
        return local.Year switch
        {
            2026 => day is >= 925 and <= 927 or >= 1001 and <= 1007,
            2027 => day is >= 101 and <= 103 or >= 205 and <= 213 or >= 403 and <= 405
                or >= 501 and <= 505 or 609 or 915 or >= 1001 and <= 1007,
            _ => false
        };
    }

    public TokenUsageNormalizer.NormalizedUsage Normalize(
        TokenUsageNormalizer normalizer, TokenUsageDto usage, DateTimeOffset occurredAt)
    {
        var factor = IsOffPeak(occurredAt) ? 0.5m : 1m;
        return normalizer.Normalize(usage, Input * factor, Output * factor, CacheHit * factor);
    }

    // Earlier ledgers stored peak amounts around the clock. Only adjust an exact
    // three-part peak receipt. Never reprice missing, custom or already discounted rows.
    public (decimal Input, decimal CacheHit, decimal Output, decimal Total) RecordedCosts(
        DateTimeOffset occurredAt, long miss, long hit, long output,
        decimal inputCost, decimal hitCost, decimal outputCost, decimal totalCost)
    {
        // SQLite may return e.g. 0.0009859999999999999 for 0.000986. Use the same
        // decimal(18,10) scale as the ledger and TokenUsageNormalizer, not a fuzzy tolerance.
        inputCost = Math.Round(inputCost, 10);
        hitCost = Math.Round(hitCost, 10);
        outputCost = Math.Round(outputCost, 10);
        totalCost = Math.Round(totalCost, 10);
        if (IsOffPeak(occurredAt) && totalCost > 0
            && inputCost == miss * Input / 1_000_000m
            && hitCost == hit * CacheHit / 1_000_000m
            && outputCost == output * Output / 1_000_000m
            && totalCost == inputCost + hitCost + outputCost)
            return (inputCost / 2m, hitCost / 2m, outputCost / 2m, totalCost / 2m);
        return (inputCost, hitCost, outputCost, totalCost);
    }
}
