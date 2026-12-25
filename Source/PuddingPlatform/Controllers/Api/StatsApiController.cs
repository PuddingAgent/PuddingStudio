using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// Token 使用统计 API — 聚合查询 + 明细事件 + 数据重建。
/// ADR-018：上下文缓存可观测性体系。ADR-043：缓存统计闭环。
/// 已结束 UTC 日的统计读取按日聚合缓存（渐进加载）；仅当前 UTC 日实时扫描事件表。
/// </summary>
[Authorize]
[ApiController]
[Route("api/stats")]
public class StatsApiController(
    PlatformDbContext db,
    TokenUsageRebuildService rebuildService,
    TokenUsageDailyAggregateService aggregateService,
    ContextLayerDailyRollupService contextLayerRollupService,
    ILlmConfigService llmConfigService) : ControllerBase
{
    /// <summary>
    /// GET /api/stats/tokens/monthly?yearMonth=2026-05&amp;providerId=&amp;modelId=
    /// 返回指定月份的 Token 用量统计，按 Provider → Model 二级分组。
    /// yearMonth 格式：yyyy-MM，默认当月。
    /// </summary>
    [Authorize(Roles = "admin")]
    [HttpGet("tokens/monthly")]
    public async Task<IActionResult> GetMonthlyTokenStats(
        [FromQuery] string? yearMonth = null,
        [FromQuery] string? providerId = null,
        [FromQuery] string? modelId = null,
        CancellationToken ct = default)
    {
        yearMonth ??= DateTimeOffset.UtcNow.ToString("yyyy-MM");

        var aggregateRows = await LoadMonthAggregateRowsAsync(yearMonth, ct);
        var hasGatewayFacts = aggregateRows.Any(r => r.Source == LlmUsageAggregateSources.Gateway);
        // 与旧查询口径一致：本月存在网关事实时只按网关账本统计，不叠加 legacy 投影
        var filteredRows = aggregateRows
            .Where(r => r.Source == LlmUsageAggregateSources.Gateway)
            .Where(r => MatchesAggregateFilter(r, providerId, modelId))
            .ToList();

        List<TokenUsageStatsEntity> stats;
        if (hasGatewayFacts)
        {
            stats = filteredRows
                .GroupBy(r => (r.ProviderId, r.ModelId))
                .Select(g => new TokenUsageStatsEntity
                {
                    ProviderId = g.Key.ProviderId,
                    ModelId = g.Key.ModelId,
                    YearMonth = yearMonth,
                    PromptTokens = g.Sum(r => r.PromptTokens),
                    CompletionTokens = g.Sum(r => r.CompletionTokens),
                    CacheHitTokens = g.Sum(r => r.CacheHitTokens),
                    CacheMissTokens = g.Sum(r => r.CacheMissTokens),
                    RequestCount = g.Sum(r => r.RequestCount),
                    TotalCost = Math.Round(g.Sum(r => r.TotalCost), 6),
                })
                .OrderBy(s => s.ProviderId)
                .ThenBy(s => s.ModelId)
                .ToList();
        }
        else
        {
            var query = db.TokenUsageStats.AsNoTracking()
                .Where(s => s.YearMonth == yearMonth);

            if (!string.IsNullOrWhiteSpace(providerId))
                query = query.Where(s => s.ProviderId == providerId);

            if (!string.IsNullOrWhiteSpace(modelId))
                query = query.Where(s => s.ModelId == modelId);

            stats = await query
                .OrderBy(s => s.ProviderId)
                .ThenBy(s => s.ModelId)
                .ToListAsync(ct);
        }

        if (stats.Count == 0)
        {
            return Ok(new
            {
                yearMonth,
                totalPromptTokens = 0L,
                totalCompletionTokens = 0L,
                totalCacheHitTokens = 0L,
                totalCacheMissTokens = 0L,
                cacheHitRate = 0.0,
                inputCost = 0m,
                cacheHitCost = 0m,
                outputCost = 0m,
                totalCost = 0m,
                totalRequests = 0L,
                dataSource = hasGatewayFacts ? "local_gateway" : "legacy_projection",
                byProvider = Array.Empty<object>(),
            });
        }

        // 加载价格配置（用于费用计算）
        var priceRows = llmConfigService.GetAllModels();

        var priceMap = priceRows
            .GroupBy(m => new { m.ProviderId, m.ModelId })
            .ToDictionary(
                g => (g.Key.ProviderId, g.Key.ModelId),
                g => new TokenPrice(
                    g.First().InputPricePer1MTokens,
                    g.First().OutputPricePer1MTokens,
                    g.First().CacheHitPricePer1MTokens));

        var unambiguousPriceMap = priceRows
            .GroupBy(m => m.ModelId)
            .Where(g => g.Count() == 1)
            .ToDictionary(
                g => g.Key,
                g => new TokenPrice(
                    g.First().InputPricePer1MTokens,
                    g.First().OutputPricePer1MTokens,
                    g.First().CacheHitPricePer1MTokens));

        List<TokenCostRow> eventCostRows;
        if (hasGatewayFacts)
        {
            eventCostRows = filteredRows
                .GroupBy(r => (r.ProviderId, r.ModelId))
                .Select(g => new TokenCostRow(
                    g.Key.ProviderId,
                    g.Key.ModelId,
                    Math.Round(g.Sum(r => r.InputCost), 6),
                    Math.Round(g.Sum(r => r.CacheHitCost), 6),
                    Math.Round(g.Sum(r => r.OutputCost), 6)))
                .ToList();
        }
        else
        {
            eventCostRows = await ApplyTokenEventFilters(
                    db.TokenUsageEvents.AsNoTracking(),
                    providerId,
                    modelId)
                .Where(e => e.YearMonth == yearMonth)
                .GroupBy(e => new
                {
                    ProviderId = e.ProviderId ?? "unknown",
                    ModelId = e.ModelId ?? "unknown",
                })
                .Select(g => new TokenCostRow(
                    g.Key.ProviderId,
                    g.Key.ModelId,
                    Math.Round(g.Sum(e => e.InputCost), 6),
                    Math.Round(g.Sum(e => e.CacheHitCost), 6),
                    Math.Round(g.Sum(e => e.OutputCost), 6)))
                .ToListAsync(ct);
        }

        var eventCostMap = eventCostRows.ToDictionary(
            r => (r.ProviderId, r.ModelId),
            r => new TokenCostBreakdown(r.InputCost, r.CacheHitCost, r.OutputCost));

        // ── 补充未使用的 Provider/Model 零值行 ──
        var allModels = llmConfigService.GetAllModels();
        var existingKeys = new HashSet<(string, string)>();
        foreach (var s in stats)
            existingKeys.Add((s.ProviderId, s.ModelId));

        foreach (var model in allModels)
        {
            if (model.IsEmbedding) continue;
            if (string.IsNullOrWhiteSpace(model.ProviderId) || string.IsNullOrWhiteSpace(model.ModelId))
                continue;
            // 应用筛选
            if (!string.IsNullOrWhiteSpace(providerId)
                && !string.Equals(providerId, model.ProviderId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrWhiteSpace(modelId)
                && !string.Equals(modelId, model.ModelId, StringComparison.OrdinalIgnoreCase))
                continue;

            var key = (model.ProviderId, model.ModelId);
            if (existingKeys.Contains(key)) continue;

            stats.Add(new TokenUsageStatsEntity
            {
                ProviderId = model.ProviderId,
                ModelId = model.ModelId,
                YearMonth = yearMonth,
                PromptTokens = 0,
                CompletionTokens = 0,
                CacheHitTokens = 0,
                CacheMissTokens = 0,
                RequestCount = 0,
                TotalCost = 0,
            });
        }

        // 按 Provider 分组。必须在补零值行之后执行，否则已配置但未使用的模型不会出现在 byProvider 输出中。
        var providerGroups = stats
            .GroupBy(s => s.ProviderId)
            .Select(pg =>
            {
                var models = pg.Select(s =>
                {
                    var cost = ResolveCostBreakdown(
                        s,
                        eventCostMap,
                        priceMap,
                        unambiguousPriceMap);

                    var totalCache = s.CacheHitTokens + s.CacheMissTokens;
                    var hitRate = totalCache > 0 ? (double)s.CacheHitTokens / totalCache : 0.0;

                    return new
                    {
                        modelId = s.ModelId,
                        promptTokens = s.PromptTokens,
                        completionTokens = s.CompletionTokens,
                        cacheHitTokens = s.CacheHitTokens,
                        cacheMissTokens = s.CacheMissTokens,
                        cacheHitRate = Math.Round(hitRate, 4),
                        inputCost = cost.InputCost,
                        cacheHitCost = cost.CacheHitCost,
                        outputCost = cost.OutputCost,
                        totalCost = cost.TotalCost,
                        requestCount = s.RequestCount,
                    };
                }).ToList();

                return new
                {
                    providerId = pg.Key,
                    promptTokens = pg.Sum(s => s.PromptTokens),
                    completionTokens = pg.Sum(s => s.CompletionTokens),
                    cacheHitTokens = pg.Sum(s => s.CacheHitTokens),
                    cacheMissTokens = pg.Sum(s => s.CacheMissTokens),
                    cacheHitRate = Math.Round(
                        (pg.Sum(s => s.CacheHitTokens) + pg.Sum(s => s.CacheMissTokens)) > 0
                            ? (double)pg.Sum(s => s.CacheHitTokens) / (pg.Sum(s => s.CacheHitTokens) + pg.Sum(s => s.CacheMissTokens))
                            : 0.0, 4),
                    inputCost = Math.Round(models.Sum(m => (decimal?)m.inputCost) ?? 0m, 6),
                    cacheHitCost = Math.Round(models.Sum(m => (decimal?)m.cacheHitCost) ?? 0m, 6),
                    outputCost = Math.Round(models.Sum(m => (decimal?)m.outputCost) ?? 0m, 6),
                    totalCost = Math.Round(models.Sum(m => (decimal?)m.totalCost) ?? 0m, 6),
                    requestCount = pg.Sum(s => s.RequestCount),
                    models,
                };
            }).ToList();

        var totalCacheHitTokens = stats.Sum(s => s.CacheHitTokens);
        var totalCacheMissTokens = stats.Sum(s => s.CacheMissTokens);
        var totalCacheTokens = totalCacheHitTokens + totalCacheMissTokens;
        var overallCacheHitRate = totalCacheTokens > 0 ? (double)totalCacheHitTokens / totalCacheTokens : 0.0;

        return Ok(new
        {
            yearMonth,
            totalPromptTokens = stats.Sum(s => s.PromptTokens),
            totalCompletionTokens = stats.Sum(s => s.CompletionTokens),
            totalCacheHitTokens,
            totalCacheMissTokens,
            cacheHitRate = Math.Round(overallCacheHitRate, 4),
            inputCost = Math.Round(providerGroups.Sum(p => (decimal?)p.inputCost) ?? 0m, 6),
            cacheHitCost = Math.Round(providerGroups.Sum(p => (decimal?)p.cacheHitCost) ?? 0m, 6),
            outputCost = Math.Round(providerGroups.Sum(p => (decimal?)p.outputCost) ?? 0m, 6),
            totalCost = Math.Round(providerGroups.Sum(p => (decimal?)p.totalCost) ?? 0m, 6),
            totalRequests = stats.Sum(s => s.RequestCount),
            dataSource = hasGatewayFacts ? "local_gateway" : "legacy_projection",
            byProvider = providerGroups,
        });
    }

    /// <summary>
    /// GET /api/stats/tokens/series?yearMonth=2026-06&amp;providerId=&amp;modelId=
    /// 返回指定月份的按日序列，以及同年度的按月序列，用于 Token 用量图表。
    /// 已结束 UTC 日来自按日聚合缓存，当前 UTC 日实时计算。
    /// </summary>
    [Authorize(Roles = "admin")]
    [HttpGet("tokens/series")]
    public async Task<IActionResult> GetTokenStatsSeries(
        [FromQuery] string? yearMonth = null,
        [FromQuery] string? providerId = null,
        [FromQuery] string? modelId = null,
        CancellationToken ct = default)
    {
        yearMonth ??= DateTimeOffset.UtcNow.ToString("yyyy-MM");
        if (!DateTime.TryParse($"{yearMonth}-01", out var monthStart))
        {
            return BadRequest(new { message = "yearMonth must use yyyy-MM format." });
        }

        var year = monthStart.Year;
        var daysInMonth = DateTime.DaysInMonth(monthStart.Year, monthStart.Month);

        var rows = (await aggregateService.GetClosedDaysAsync(
                new DateTime(year, 1, 1),
                new DateTime(year + 1, 1, 1),
                ct))
            .ToList();
        if (DateTime.UtcNow.Year == year)
            rows.AddRange(await aggregateService.GetLiveTodayAsync(ct));

        var filtered = rows
            .Where(r => MatchesAggregateFilter(r, providerId, modelId))
            .ToList();

        // 月份级网关切换口径：某月一旦存在（过滤后）网关事实，则该月忽略 legacy 投影
        var gatewayMonths = filtered
            .Where(r => r.Source == LlmUsageAggregateSources.Gateway)
            .Select(r => r.DayUtc[..7])
            .ToHashSet(StringComparer.Ordinal);
        var effective = filtered
            .Where(r => r.Source == LlmUsageAggregateSources.Gateway
                        || !gatewayMonths.Contains(r.DayUtc[..7]))
            .ToList();

        var monthlyLookup = effective
            .GroupBy(r => r.DayUtc[..7])
            .ToDictionary(g => g.Key, g => ToSeriesPoint(g.Key, g));

        var dailyLookup = effective
            .Where(r => r.DayUtc.StartsWith(yearMonth, StringComparison.Ordinal))
            .GroupBy(r => r.DayUtc)
            .ToDictionary(g => g.Key, g => ToSeriesPoint(g.Key, g));

        var monthly = Enumerable.Range(1, 12)
            .Select(month =>
            {
                var period = $"{year}-{month:00}";
                return monthlyLookup.TryGetValue(period, out var point)
                    ? point
                    : TokenSeriesPoint.Empty(period);
            })
            .ToArray();

        var daily = Enumerable.Range(1, daysInMonth)
            .Select(day =>
            {
                var period = $"{yearMonth}-{day:00}";
                return dailyLookup.TryGetValue(period, out var point)
                    ? point
                    : TokenSeriesPoint.Empty(period);
            })
            .ToArray();

        return Ok(new
        {
            yearMonth,
            year,
            monthly,
            daily,
        });
    }

    /// <summary>
    /// GET /api/stats/tokens/events?from=&amp;to=&amp;providerId=&amp;modelId=&amp;sessionId=
    /// 查询 Token 使用事件明细（ADR-043）。
    /// 支持按时间范围、Provider、Model、Session 筛选。
    /// </summary>
    [HttpGet("tokens/events")]
    public async Task<IActionResult> GetTokenEvents(
        [FromQuery] string? from = null,
        [FromQuery] string? to = null,
        [FromQuery] string? providerId = null,
        [FromQuery] string? modelId = null,
        [FromQuery] string? sessionId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        // EF Core SQLite 无法翻译 DateTimeOffset 参数比较，时间范围按存储格式文本比较
        DateTimeOffset.TryParse(from, out var fromDate);
        DateTimeOffset.TryParse(to, out var toDate);
        string? fromText = fromDate != default ? DailyCacheUtility.ToSqliteUtcText(fromDate.UtcDateTime) : null;
        string? toText = toDate != default ? DailyCacheUtility.ToSqliteUtcText(toDate.UtcDateTime) : null;

        var query = fromText is null && toText is null
            ? db.TokenUsageEvents.AsNoTracking()
            : db.TokenUsageEvents
                .FromSqlInterpolated($"""
                    SELECT * FROM "TokenUsageEvents"
                    WHERE ("OccurredAtUtc" >= {fromText} OR {fromText} IS NULL)
                      AND ("OccurredAtUtc" <= {toText} OR {toText} IS NULL)
                    """)
                .AsNoTracking();

        if (!string.IsNullOrWhiteSpace(providerId))
            query = query.Where(e => e.ProviderId == providerId);

        if (!string.IsNullOrWhiteSpace(modelId))
            query = query.Where(e => e.ModelId == modelId);

        if (!string.IsNullOrWhiteSpace(sessionId))
            query = query.Where(e => e.SessionId == sessionId);

        if (HttpContext != null && !User.IsInRole("admin"))
        {
            var visible = Services.WorkspaceAccessQuery.FilterAccessibleWorkspaces(db, ChatOwner.Authenticated(User) ?? "")
                .Select(w => w.WorkspaceId);
            query = query.Where(e => visible.Contains(e.WorkspaceId!));
        }
        var total = await query.CountAsync(ct);

        var events = await query
            .OrderByDescending(e => e.OccurredAtUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(e => new
            {
                e.Id,
                e.SourceType,
                e.SourceId,
                e.WorkspaceId,
                e.SessionId,
                e.ProviderId,
                e.ModelId,
                e.OccurredAtUtc,
                e.YearMonth,
                e.PromptTokens,
                e.CompletionTokens,
                e.TotalTokens,
                e.CacheHitTokens,
                e.CacheMissTokens,
                                e.CacheEligibleTokens,
                e.CacheHitRate,
                e.MessageTokens,
                e.ToolDefinitionTokens,
                e.SystemMessageTokens,
                e.HistoryMessageTokens,
                e.InputCost,
                e.OutputCost,
                e.CacheHitCost,
                e.TotalCost,
            })
            .ToListAsync(ct);

        return Ok(new
        {
            total,
            page,
            pageSize,
            events,
        });
    }

    /// <summary>
    /// GET /api/stats/tokens/context-layers?from=&amp;to=&amp;providerId=&amp;modelId=&amp;sessionId=
    /// 返回上下文层级 token 占比、缓存命中率中位数和易变性统计。
    /// 无 sessionId 过滤且 from/to 可解析时走按日 rollup 缓存（闭日缓存 + 当天实时 +
    /// 非对齐边界日直查），结果与明细直查完全一致；否则回退明细直查。
    /// </summary>
    [HttpGet("tokens/context-layers")]
    public async Task<IActionResult> GetContextLayerTokenStats(
        [FromQuery] string? from = null,
        [FromQuery] string? to = null,
        [FromQuery] string? providerId = null,
        [FromQuery] string? modelId = null,
        [FromQuery] string? sessionId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) && (HttpContext == null || User.IsInRole("admin")))
        {
            var analysis = await contextLayerRollupService.GetAnalysisAsync(from, to, providerId, modelId, ct);
            if (analysis is not null)
            {
                return Ok(new
                {
                    from,
                    to,
                    providerId,
                    modelId,
                    sessionId,
                    totalEvents = analysis.TotalEvents,
                    totalLayerTokens = analysis.TotalLayerTokens,
                    totalRawUtf8Bytes = analysis.TotalRawUtf8Bytes,
                    totalGzipBytes = analysis.TotalGzipBytes,
                    gzipRatio = ContextLayerDailyRollupService.RoundRatio(
                        analysis.TotalGzipBytes > 0
                            ? (double)analysis.TotalRawUtf8Bytes / analysis.TotalGzipBytes
                            : 0),
                    layers = analysis.Layers.Select(l => new
                    {
                        layerName = l.LayerName,
                        layerOrder = l.LayerOrder,
                        layerRole = l.LayerRole,
                        calls = l.Calls,
                        tokenCount = l.TokenCount,
                        rawUtf8Bytes = l.RawUtf8Bytes,
                        gzipBytes = l.GzipBytes,
                        gzipRatio = l.GzipRatio,
                        tokenShare = l.TokenShare,
                        avgTokens = l.AvgTokens,
                        medianTokens = l.MedianTokens,
                        p95Tokens = l.P95Tokens,
                        estimatedHitTokens = l.EstimatedHitTokens,
                        estimatedMissTokens = l.EstimatedMissTokens,
                        avgCacheHitRate = l.AvgCacheHitRate,
                        medianCacheHitRate = l.MedianCacheHitRate,
                        changeCount = l.ChangeCount,
                        changeRate = l.ChangeRate,
                        distinctHashes = l.DistinctHashes,
                        changeReasons = l.ChangeReasons.Select(rc => new
                        {
                            reason = rc.Reason,
                            count = rc.Count,
                        }),
                    }),
                });
            }
        }

        var query = db.ContextLayerMetricEvents.AsNoTracking();
        if (HttpContext != null && !User.IsInRole("admin"))
        {
            var visible = Services.WorkspaceAccessQuery.FilterAccessibleWorkspaces(db, ChatOwner.Authenticated(User) ?? "")
                .Select(w => w.WorkspaceId);
            query = query.Where(e => visible.Contains(e.WorkspaceId!));
        }

        DateTimeOffset? fromDate = null;
        if (!string.IsNullOrWhiteSpace(from) && DateTimeOffset.TryParse(from, out var parsedFrom))
            fromDate = parsedFrom;

        DateTimeOffset? toDate = null;
        if (!string.IsNullOrWhiteSpace(to) && DateTimeOffset.TryParse(to, out var parsedTo))
            toDate = parsedTo;

        if (!string.IsNullOrWhiteSpace(providerId))
            query = query.Where(e => e.ProviderId == providerId);

        if (!string.IsNullOrWhiteSpace(modelId))
            query = query.Where(e => e.ModelId == modelId);

        if (!string.IsNullOrWhiteSpace(sessionId))
            query = query.Where(e => e.SessionId == sessionId);

        var rows = (await query
            .OrderBy(e => e.LayerOrder)
            .ThenBy(e => e.LayerName)
            .ToListAsync(ct))
            .Where(e => !fromDate.HasValue || e.OccurredAtUtc >= fromDate.Value)
            .Where(e => !toDate.HasValue || e.OccurredAtUtc <= toDate.Value)
            .ToList();
        var totalTokens = rows.Sum(e => e.TokenCount);
        var totalRawUtf8Bytes = rows.Sum(e => e.RawUtf8Bytes);
        var totalGzipBytes = rows.Sum(e => e.GzipBytes);
        var layers = rows
            .GroupBy(e => new { e.LayerName, e.LayerOrder, e.LayerRole })
            .OrderBy(g => g.Key.LayerOrder)
            .ThenBy(g => g.Key.LayerName)
            .Select(g =>
            {
                var items = g.ToList();
                var cacheRates = items
                    .Select(e => e.EstimatedCacheHitRate)
                    .Where(v => v.HasValue)
                    .Select(v => v!.Value)
                    .ToList();
                var tokenCount = items.Sum(e => e.TokenCount);
                var rawUtf8Bytes = items.Sum(e => e.RawUtf8Bytes);
                var gzipBytes = items.Sum(e => e.GzipBytes);
                var changeReasons = items
                    .Where(e => !string.IsNullOrWhiteSpace(e.ChangeReason))
                    .GroupBy(e => e.ChangeReason!)
                    .OrderByDescending(rg => rg.Count())
                    .Select(rg => new
                    {
                        reason = rg.Key,
                        count = rg.Count(),
                    })
                    .ToArray();

                return new
                {
                    layerName = g.Key.LayerName,
                    layerOrder = g.Key.LayerOrder,
                    layerRole = g.Key.LayerRole,
                    calls = items.Count,
                    tokenCount,
                    rawUtf8Bytes,
                    gzipBytes,
                    gzipRatio = RoundRatio(gzipBytes > 0 ? (double)rawUtf8Bytes / gzipBytes : 0),
                    tokenShare = RoundRatio(totalTokens > 0 ? (double)tokenCount / totalTokens : 0),
                    avgTokens = Math.Round(items.Average(e => e.TokenCount), 2),
                    medianTokens = Median(items.Select(e => (double)e.TokenCount)),
                    p95Tokens = Percentile(items.Select(e => (double)e.TokenCount), 95),
                    estimatedHitTokens = items.Sum(e => e.EstimatedCacheHitTokens),
                    estimatedMissTokens = items.Sum(e => e.EstimatedCacheMissTokens),
                    avgCacheHitRate = cacheRates.Count == 0 ? 0 : RoundRatio(cacheRates.Average()),
                    medianCacheHitRate = Median(cacheRates),
                    changeCount = items.Count(e => e.IsChanged),
                    changeRate = RoundRatio(items.Count == 0 ? 0 : (double)items.Count(e => e.IsChanged) / items.Count),
                    distinctHashes = items.Select(e => e.ContentHash).Distinct(StringComparer.Ordinal).Count(),
                    changeReasons,
                };
            })
            .ToArray();

        return Ok(new
        {
            from,
            to,
            providerId,
            modelId,
            sessionId,
            totalEvents = rows.Count,
            totalLayerTokens = totalTokens,
            totalRawUtf8Bytes,
            totalGzipBytes,
            gzipRatio = RoundRatio(totalGzipBytes > 0 ? (double)totalRawUtf8Bytes / totalGzipBytes : 0),
            layers,
        });
    }

    /// <summary>
    /// POST /api/stats/tokens/rebuild
    /// 从 Conversation Event Store 的 usage.recorded v2 事实事件重建 Agent LLM 明细账本，
    /// 再从完整 TokenUsageEvents 账本重建月度汇总。
    /// 仅管理员可用。
    /// 可选参数 yearMonth=2026-05 限制重建范围。
    /// </summary>
    [HttpPost("tokens/rebuild")]
    [Authorize(Roles = "admin")]
    public async Task<IActionResult> RebuildTokenEvents(
        [FromQuery] string? yearMonth = null,
        CancellationToken ct = default)
    {
        var result = await rebuildService.RebuildAsync(yearMonth, ct);
        return Ok(result);
    }

    private static IQueryable<TokenUsageEventEntity> ApplyTokenEventFilters(
        IQueryable<TokenUsageEventEntity> query,
        string? providerId,
        string? modelId)
    {
        if (!string.IsNullOrWhiteSpace(providerId))
        {
            query = providerId == "unknown"
                ? query.Where(e => e.ProviderId == null || e.ProviderId == "unknown")
                : query.Where(e => e.ProviderId == providerId);
        }

        if (!string.IsNullOrWhiteSpace(modelId))
        {
            query = modelId == "unknown"
                ? query.Where(e => e.ModelId == null || e.ModelId == "unknown")
                : query.Where(e => e.ModelId == modelId);
        }

        return query;
    }

    /// <summary>月度聚合行：闭日缓存 +（当月时）当天实时。非法 yearMonth 返回空。</summary>
    private async Task<List<LlmUsageDailyAggregateRow>> LoadMonthAggregateRowsAsync(
        string yearMonth,
        CancellationToken ct)
    {
        if (!DateTime.TryParseExact(
                yearMonth,
                "yyyy-MM",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out var monthStart))
        {
            return [];
        }

        var monthEnd = monthStart.AddMonths(1);
        var rows = (await aggregateService.GetClosedDaysAsync(monthStart, monthEnd, ct)).ToList();
        if (DateTime.UtcNow.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture) == yearMonth)
            rows.AddRange(await aggregateService.GetLiveTodayAsync(ct));
        return rows;
    }

    /// <summary>聚合行过滤：legacy 的 null 维度已在聚合时折叠为 "unknown"，与旧明细过滤语义一致。</summary>
    private static bool MatchesAggregateFilter(
        LlmUsageDailyAggregateRow row,
        string? providerId,
        string? modelId)
        => (string.IsNullOrWhiteSpace(providerId)
                || string.Equals(row.ProviderId, providerId, StringComparison.Ordinal))
            && (string.IsNullOrWhiteSpace(modelId)
                || string.Equals(row.ModelId, modelId, StringComparison.Ordinal));

    private static TokenSeriesPoint ToSeriesPoint(
        string period,
        IEnumerable<LlmUsageDailyAggregateRow> rows)
        => new(
            period,
            rows.Sum(r => r.CacheMissTokens),
            rows.Sum(r => r.CacheHitTokens),
            rows.Sum(r => r.CompletionTokens),
            rows.Sum(r => r.RequestCount),
            Math.Round(rows.Sum(r => r.InputCost), 6),
            Math.Round(rows.Sum(r => r.CacheHitCost), 6),
            Math.Round(rows.Sum(r => r.OutputCost), 6),
            Math.Round(rows.Sum(r => r.TotalCost), 6));

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0)
            return 0;
        var mid = sorted.Length / 2;
        var value = sorted.Length % 2 == 0
            ? (sorted[mid - 1] + sorted[mid]) / 2
            : sorted[mid];
        return Math.Round(value, 6);
    }

    private static double Percentile(IEnumerable<double> values, int percentile)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0)
            return 0;
        var rank = (percentile / 100.0) * (sorted.Length - 1);
        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        if (lower == upper)
            return Math.Round(sorted[lower], 6);
        var weight = rank - lower;
        return Math.Round(sorted[lower] * (1 - weight) + sorted[upper] * weight, 6);
    }

    private static double RoundRatio(double value) => Math.Round(value, 6);

    private static TokenCostBreakdown ResolveCostBreakdown(
        TokenUsageStatsEntity stats,
        IReadOnlyDictionary<(string ProviderId, string ModelId), TokenCostBreakdown> eventCostMap,
        IReadOnlyDictionary<(string ProviderId, string ModelId), TokenPrice> priceMap,
        IReadOnlyDictionary<string, TokenPrice> unambiguousPriceMap)
    {
        if (eventCostMap.TryGetValue((stats.ProviderId, stats.ModelId), out var recorded))
        {
            return recorded;
        }

        if (!priceMap.TryGetValue((stats.ProviderId, stats.ModelId), out var price))
        {
            unambiguousPriceMap.TryGetValue(stats.ModelId, out price);
        }

        var inputPrice = price?.InputPricePer1MTokens ?? 0m;
        var outputPrice = price?.OutputPricePer1MTokens ?? 0m;
        var cacheHitPrice = price?.CacheHitPricePer1MTokens ?? inputPrice;

        return new TokenCostBreakdown(
            Math.Round(stats.CacheMissTokens / 1_000_000m * inputPrice, 6),
            Math.Round(stats.CacheHitTokens / 1_000_000m * cacheHitPrice, 6),
            Math.Round(stats.CompletionTokens / 1_000_000m * outputPrice, 6));
    }

    private sealed record TokenSeriesPoint(
        string Period,
        long CacheMissTokens,
        long CacheHitTokens,
        long CompletionTokens,
        long RequestCount,
        decimal InputCost,
        decimal CacheHitCost,
        decimal OutputCost,
        decimal TotalCost)
    {
        public static TokenSeriesPoint Empty(string period) => new(period, 0, 0, 0, 0, 0m, 0m, 0m, 0m);
    }

    private sealed record TokenPrice(
        decimal InputPricePer1MTokens,
        decimal OutputPricePer1MTokens,
        decimal CacheHitPricePer1MTokens);

    private sealed record TokenCostRow(
        string ProviderId,
        string ModelId,
        decimal InputCost,
        decimal CacheHitCost,
        decimal OutputCost);

    private sealed record TokenCostBreakdown(
        decimal InputCost,
        decimal CacheHitCost,
        decimal OutputCost)
    {
        public decimal TotalCost => Math.Round(InputCost + CacheHitCost + OutputCost, 6);
    }
}
