using System.Text.Json;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using static PuddingCode.Platform.ConversationEventTypes;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services;

/// <summary>
/// Token 成本聚合查询服务。
/// 提供 per-turn、per-tool、daily 维度的成本分析，用于 admin 页面和 agent 诊断。
/// </summary>
public sealed class TokenCostService(PlatformDbContext db, ILlmConfigService? config = null)
{
    // The model pool records unit prices in RMB per million tokens. TokenUsageEvents
    // stores the resulting amounts unchanged, independently of the balance currency.
    public const string LedgerCurrency = "CNY";

    private sealed record UsagePayload(TokenUsageDto? Usage, string? ProviderId, string? ModelId, int? InvocationIndex,
        string? ModelName, bool AggregateOfSubAgent = false);
    private sealed record StartPayload(string? ProviderId, string? ModelId, string? ModelName, string? ExecutionProvider);
    private sealed record CompletionPayload(TurnTimingSummary? Timings);

    private static T? ReadPayload<T>(string? json) where T : class
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }

    // Only the requested page and event types are read. Never infer a charge from
    // timestamps, session totals or round numbers shared by unrelated runs.
    public async Task<List<TurnMetricsRow>> GetTurnMetricsAsync(
        string sessionId, string[] turnIds, CancellationToken ct)
    {
        string[] types = [TurnStarted, TurnCompleted, TurnFailed, TurnCancelled, ToolCallRequested, UsageRecorded];
        var facts = await db.ConversationEvents.AsNoTracking()
            .Where(e => e.ConversationId == sessionId && turnIds.Contains(e.TurnId) && types.Contains(e.Type))
            .Select(e => new
            {
                e.TurnId, e.Sequence, e.Type, e.OccurredAt, e.EventId, e.TraceId, e.RunId,
                Payload = e.Type == UsageRecorded || e.Type == TurnCompleted || e.Type == TurnStarted ? e.Payload : null
            }).ToListAsync(ct);

        var calls = facts.Where(e => e.Type == UsageRecorded).Select(e =>
        {
            var frame = ReadPayload<UsagePayload>(e.Payload);
            var directId = frame?.InvocationIndex is > 0 && !string.IsNullOrEmpty(e.TraceId) && !string.IsNullOrEmpty(e.RunId)
                ? $"{sessionId}:{e.TraceId}:{e.RunId}:{frame.InvocationIndex}" : null;
            return new { e.TurnId, e.EventId, e.RunId, e.Sequence, DirectId = directId, Frame = frame };
        }).ToLookup(x => x.TurnId);

        // Direct attribution and a ledger rebuilt from canonical events use different keys.
        var keys = calls.SelectMany(g => g).SelectMany(x => new[] { x.DirectId, x.EventId })
            .OfType<string>().Distinct().ToArray();
        var ledger = await db.TokenUsageEvents.AsNoTracking()
            .Where(x => x.SessionId == sessionId && x.SourceType == "agent_llm" && keys.Contains(x.SourceId))
            .Select(x => new
            {
                x.SourceId, x.ProviderId, x.ModelId, x.OccurredAtUtc, x.PromptTokens, x.CompletionTokens, x.TotalTokens,
                x.CacheHitTokens, x.CacheMissTokens, x.InputCost, x.CacheHitCost, x.OutputCost, x.TotalCost
            }).ToDictionaryAsync(x => x.SourceId, ct);

        var prices = TokenUsageRates.Lookup(config);
        var results = new List<TurnMetricsRow>();
        foreach (var group in facts.GroupBy(e => e.TurnId))
        {
            var end = group.Where(e => e.Type is TurnCompleted or TurnFailed or TurnCancelled).MaxBy(e => e.Sequence);
            if (end is null) continue;
            var start = group.Where(e => e.Type == TurnStarted).MinBy(e => e.Sequence);
            var timing = ReadPayload<CompletionPayload>(end.Payload)?.Timings;
            long? duration = timing?.CompletedMs;
            if (duration is null && DateTimeOffset.TryParse(start?.OccurredAt, out var from) &&
                DateTimeOffset.TryParse(end.OccurredAt, out var to) && to >= from)
                duration = (long)(to - from).TotalMilliseconds;

            var usage = calls[group.Key].ToArray();
            // Attribute the reply to its own run, even when the CLI supplied no billable token counts.
            var started = ReadPayload<StartPayload>(group.Where(e => e.Type == TurnStarted && e.RunId == end.RunId)
                .MinBy(e => e.Sequence)?.Payload);
            var last = usage.Where(x => x.RunId == end.RunId && x.Frame is { AggregateOfSubAgent: false, ProviderId.Length: > 0 })
                .MaxBy(x => x.Sequence)?.Frame;
            var provider = last?.ProviderId ?? started?.ProviderId ?? started?.ExecutionProvider;
            var model = last?.ModelId ?? (provider == started?.ProviderId ? started?.ModelId : null);
            var name = last?.ModelName ?? (provider == started?.ProviderId && model == started?.ModelId ? started?.ModelName : null);
            var count = Math.Max(usage.Length, timing?.ModelCalls ?? 0);
            var complete = usage.Length > 0 && usage.Length == count;
            var matched = new HashSet<string>();
            long total = 0, input = 0, output = 0;
            decimal cost = 0, inputCost = 0, cacheCost = 0, outputCost = 0;
            foreach (var call in usage)
            {
                var frame = call.Frame;
                var tokens = frame?.Usage;
                if (tokens?.GetReportedTotal() is not long reported)
                {
                    complete = false;
                    continue;
                }
                total += reported;
                input += tokens.PromptTokens ?? 0;
                output += tokens.CompletionTokens ?? 0;

                var row = ledger.GetValueOrDefault(call.DirectId ?? call.EventId) ?? ledger.GetValueOrDefault(call.EventId);
                if (row is null || row.TotalCost <= 0 || row.ProviderId != frame!.ProviderId ||
                    row.ModelId != frame.ModelId || row.TotalTokens != reported ||
                    row.PromptTokens != tokens.PromptTokens || row.CompletionTokens != tokens.CompletionTokens ||
                    (row.CacheMissTokens > 0 && row.InputCost <= 0) ||
                    (row.CacheHitTokens > 0 && row.CacheHitCost <= 0) ||
                    (row.CompletionTokens > 0 && row.OutputCost <= 0) ||
                    !matched.Add(row.SourceId)) continue;
                var factor = prices(row.ProviderId, row.ModelId).RecordedFactor(row.OccurredAtUtc,
                    row.CacheMissTokens, row.CacheHitTokens, row.CompletionTokens,
                    row.InputCost, row.CacheHitCost, row.OutputCost, row.TotalCost);
                cost += row.TotalCost * factor;
                inputCost += row.InputCost * factor;
                cacheCost += row.CacheHitCost * factor;
                outputCost += row.OutputCost * factor;
            }

            var priced = complete && matched.Count == count;
            results.Add(new(group.Key, timing?.ProviderTtftMs, duration,
                group.Count(e => e.Type == ToolCallRequested), count, matched.Count,
                complete ? total : null,
                complete && usage.All(x => x.Frame?.Usage?.PromptTokens is >= 0) ? input : null,
                complete && usage.All(x => x.Frame?.Usage?.CompletionTokens is >= 0) ? output : null,
                priced ? new(cost, inputCost, cacheCost, outputCost) : null,
                provider, model == "cli-managed" ? null : model, name));
        }
        return results;
    }

    /// <summary>
    /// 按轮次聚合：返回指定 session 每轮 LLM 调用的成本明细。
    /// </summary>
    public async Task<List<TurnCostRow>> GetTurnCostsAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        return await db.TokenUsageEvents.AsNoTracking()
            .Where(e => e.SessionId == sessionId && e.TurnRound != null)
            .OrderBy(e => e.TurnRound)
            .Select(e => new TurnCostRow(
                TurnRound: e.TurnRound!.Value,
                ModelId: e.ModelId ?? "unknown",
                PromptTokens: e.PromptTokens,
                CacheHitTokens: e.CacheHitTokens,
                CacheMissTokens: e.CacheMissTokens,
                CacheHitRate: e.CacheHitRate,
                CompletionTokens: e.CompletionTokens,
                ToolNames: e.ToolNames,
                InputCost: e.InputCost,
                CacheHitCost: e.CacheHitCost,
                OutputCost: e.OutputCost,
                TotalCost: e.TotalCost,
                OccurredAtUtc: e.OccurredAtUtc))
            .ToListAsync(ct);
    }

    /// <summary>
    /// 按工具聚合：统计各工具的累计 token 消耗。
    /// </summary>
    public async Task<List<ToolCostRow>> GetToolCostsAsync(
        string? workspaceId = null,
        string? providerId = null,
        string? modelId = null,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        CancellationToken ct = default)
    {
        var query = db.TokenUsageEvents.AsNoTracking()
            .Where(e => !string.IsNullOrEmpty(e.ToolNames));

        if (!string.IsNullOrWhiteSpace(workspaceId))
            query = query.Where(e => e.WorkspaceId == workspaceId);
        if (!string.IsNullOrWhiteSpace(providerId))
            query = query.Where(e => e.ProviderId == providerId);
        if (!string.IsNullOrWhiteSpace(modelId))
            query = query.Where(e => e.ModelId == modelId);
        if (from.HasValue)
            query = query.Where(e => e.OccurredAtUtc >= from.Value);
        if (to.HasValue)
            query = query.Where(e => e.OccurredAtUtc <= to.Value);

        var events = await query
            .Select(e => new { e.ToolNames, e.TotalCost, e.CacheHitTokens, e.CacheMissTokens, e.CompletionTokens })
            .ToListAsync(ct);

        // 在客户端拆分逗号分隔的工具名并聚合
        var toolMap = new Dictionary<string, ToolCostAccumulator>();
        foreach (var ev in events)
        {
            if (string.IsNullOrWhiteSpace(ev.ToolNames)) continue;
            foreach (var toolName in ev.ToolNames.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = toolName.Trim();
                if (string.IsNullOrWhiteSpace(trimmed)) continue;

                if (!toolMap.TryGetValue(trimmed, out var acc))
                {
                    acc = new();
                    toolMap[trimmed] = acc;
                }
                acc.CallCount++;
                acc.TotalCost += ev.TotalCost;
                acc.CacheHitTokens += ev.CacheHitTokens;
                acc.CacheMissTokens += ev.CacheMissTokens;
                acc.CompletionTokens += ev.CompletionTokens;
            }
        }

        return toolMap
            .Select(kv => new ToolCostRow(
                ToolName: kv.Key,
                CallCount: kv.Value.CallCount,
                CacheHitTokens: kv.Value.CacheHitTokens,
                CacheMissTokens: kv.Value.CacheMissTokens,
                CompletionTokens: kv.Value.CompletionTokens,
                TotalCost: kv.Value.TotalCost))
            .OrderByDescending(r => r.TotalCost)
            .ToList();
    }

    /// <summary>
    /// 按日聚合：返回指定日期的成本汇总（与 DeepSeek 后台对比）。
    /// </summary>
    public async Task<DailyCostSummary> GetDailySummaryAsync(
        DateTimeOffset date,
        CancellationToken ct = default)
    {
        var dayStart = date.Date;
        var dayEnd = dayStart.AddDays(1);

        var events = await db.TokenUsageEvents.AsNoTracking()
            .Where(e => e.OccurredAtUtc >= dayStart && e.OccurredAtUtc < dayEnd)
            .Select(e => new
            {
                e.ProviderId,
                e.ModelId,
                e.CacheHitTokens,
                e.CacheMissTokens,
                e.CompletionTokens,
                e.InputCost,
                e.CacheHitCost,
                e.OutputCost,
                e.TotalCost,
            })
            .ToListAsync(ct);

        var providerGroups = events
            .GroupBy(e => (ProviderId: e.ProviderId ?? "unknown", ModelId: e.ModelId ?? "unknown"))
            .Select(g => new ProviderDailyRow(
                ProviderId: g.Key.ProviderId,
                ModelId: g.Key.ModelId,
                RequestCount: g.Count(),
                CacheHitTokens: g.Sum(e => e.CacheHitTokens),
                CacheMissTokens: g.Sum(e => e.CacheMissTokens),
                CompletionTokens: g.Sum(e => e.CompletionTokens),
                InputCost: Math.Round(g.Sum(e => e.InputCost), 6),
                CacheHitCost: Math.Round(g.Sum(e => e.CacheHitCost), 6),
                OutputCost: Math.Round(g.Sum(e => e.OutputCost), 6),
                TotalCost: Math.Round(g.Sum(e => e.TotalCost), 6)))
            .ToList();

        return new DailyCostSummary(
            Date: date.ToString("yyyy-MM-dd"),
            TotalCacheHitTokens: events.Sum(e => e.CacheHitTokens),
            TotalCacheMissTokens: events.Sum(e => e.CacheMissTokens),
            TotalCompletionTokens: events.Sum(e => e.CompletionTokens),
            TotalRequests: events.Count,
            InputCost: Math.Round(events.Sum(e => e.InputCost), 6),
            CacheHitCost: Math.Round(events.Sum(e => e.CacheHitCost), 6),
            OutputCost: Math.Round(events.Sum(e => e.OutputCost), 6),
            TotalCost: Math.Round(events.Sum(e => e.TotalCost), 6),
            ByProvider: providerGroups);
    }

    private class ToolCostAccumulator
    {
        public int CallCount;
        public decimal TotalCost;
        public long CacheHitTokens;
        public long CacheMissTokens;
        public long CompletionTokens;
    }
}

public sealed record TurnCostRow(
    int TurnRound,
    string ModelId,
    long PromptTokens,
    long CacheHitTokens,
    long CacheMissTokens,
    double? CacheHitRate,
    long CompletionTokens,
    string? ToolNames,
    decimal InputCost,
    decimal CacheHitCost,
    decimal OutputCost,
    decimal TotalCost,
    DateTimeOffset OccurredAtUtc);

public sealed record ToolCostRow(
    string ToolName,
    int CallCount,
    long CacheHitTokens,
    long CacheMissTokens,
    long CompletionTokens,
    decimal TotalCost);

public sealed record DailyCostSummary(
    string Date,
    long TotalCacheHitTokens,
    long TotalCacheMissTokens,
    long TotalCompletionTokens,
    int TotalRequests,
    decimal InputCost,
    decimal CacheHitCost,
    decimal OutputCost,
    decimal TotalCost,
    IReadOnlyList<ProviderDailyRow> ByProvider);

public sealed record ProviderDailyRow(
    string ProviderId,
    string ModelId,
    int RequestCount,
    long CacheHitTokens,
    long CacheMissTokens,
    long CompletionTokens,
    decimal InputCost,
    decimal CacheHitCost,
    decimal OutputCost,
    decimal TotalCost);

public sealed record TurnMetricsRow(
    string TurnId, long? ProviderTtftMs, long? TotalDurationMs, int ToolCount, int ModelCalls,
    int PricedCalls, long? TotalTokens, long? PromptTokens, long? CompletionTokens, TurnPrice? Price,
    string? ProviderId, string? ModelId, string? ModelName);

public sealed record TurnPrice(decimal Total, decimal Input, decimal CacheHit, decimal Output)
{
    public string Currency => TokenCostService.LedgerCurrency;
}
