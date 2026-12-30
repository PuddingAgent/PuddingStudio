using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services;

/// <summary>已结束 UTC 日的一条 Token 用量聚合（day × source × provider × model）。</summary>
public sealed record LlmUsageDailyAggregateRow(
    string DayUtc,
    string Source,
    string ProviderId,
    string ModelId,
    long PromptTokens,
    long CompletionTokens,
    long CacheHitTokens,
    long CacheMissTokens,
    long RequestCount,
    decimal InputCost,
    decimal CacheHitCost,
    decimal OutputCost,
    decimal TotalCost);

/// <summary>
/// Token 统计按日聚合缓存（ADR-018/ADR-043 统计口径的渐进加载层）。
/// 已结束的 UTC 日在首次被查询时聚合一次并写入 llm_usage_daily_aggregates（含零数据日的完成标记），
/// 之后的请求直接读缓存；只有当前 UTC 日从 llm_gateway_usage_events / TokenUsageEvents 实时计算。
/// 账本重建（TokenUsageRebuildService）后按月失效，下次查询自动重算。
/// </summary>
public sealed class TokenUsageDailyAggregateService(
    IDbContextFactory<PlatformDbContext> dbFactory,
    ILogger<TokenUsageDailyAggregateService> logger,
    ILlmConfigService? config = null)
{
    private const int BuildChunkDays = 31;
    private readonly SemaphoreSlim _buildGate = new(1, 1);

    /// <summary>
    /// 返回 [startUtcDate, endUtcDateExclusive) 内已结束 UTC 日的聚合行，缺失日期按需构建。
    /// 范围末端自动裁剪到今天之前。
    /// </summary>
    public async Task<IReadOnlyList<LlmUsageDailyAggregateRow>> GetClosedDaysAsync(
        DateTime startUtcDate,
        DateTime endUtcDateExclusive,
        CancellationToken ct = default)
    {
        var today = DateTime.UtcNow.Date;
        if (endUtcDateExclusive > today)
            endUtcDateExclusive = today;
        if (startUtcDate >= endUtcDateExclusive)
            return [];

        await EnsureBuiltAsync(startUtcDate, endUtcDateExclusive, ct);

        var startDay = DailyCacheUtility.FormatDay(startUtcDate);
        var endDay = DailyCacheUtility.FormatDay(endUtcDateExclusive);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.LlmUsageDailyAggregates.AsNoTracking()
            .Where(a => string.Compare(a.DayUtc, startDay) >= 0 && string.Compare(a.DayUtc, endDay) < 0)
            .Select(a => new LlmUsageDailyAggregateRow(
                a.DayUtc,
                a.Source,
                a.ProviderId,
                a.ModelId,
                a.PromptTokens,
                a.CompletionTokens,
                a.CacheHitTokens,
                a.CacheMissTokens,
                a.RequestCount,
                a.InputCost,
                a.CacheHitCost,
                a.OutputCost,
                a.TotalCost))
            .ToListAsync(ct);
    }

    /// <summary>当前 UTC 日的实时聚合（数据量小，不落缓存）。</summary>
    public async Task<IReadOnlyList<LlmUsageDailyAggregateRow>> GetLiveTodayAsync(CancellationToken ct = default)
    {
        var today = DateTime.UtcNow.Date;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await AggregateRangeAsync(db, today, today.AddDays(1), ct);
    }

    /// <summary>账本重建后失效缓存：yearMonth 为空时清空全部。</summary>
    public async Task InvalidateAsync(string? yearMonth, CancellationToken ct = default)
    {
        await _buildGate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            if (string.IsNullOrWhiteSpace(yearMonth))
            {
                db.LlmUsageDailyAggregates.RemoveRange(db.LlmUsageDailyAggregates);
                db.StatsDailyCacheDays.RemoveRange(db.StatsDailyCacheDays
                    .Where(d => d.CacheKey == DailyCacheUtility.TokenUsageCacheKey));
            }
            else
            {
                db.LlmUsageDailyAggregates.RemoveRange(
                    db.LlmUsageDailyAggregates.Where(a => a.YearMonth == yearMonth));
                db.StatsDailyCacheDays.RemoveRange(db.StatsDailyCacheDays
                    .Where(d => d.CacheKey == DailyCacheUtility.TokenUsageCacheKey && d.DayUtc.StartsWith(yearMonth)));
            }

            await db.SaveChangesAsync(ct);
            logger.LogInformation(
                "[TokenDailyAggregate] Invalidated yearMonth={YearMonth}",
                string.IsNullOrWhiteSpace(yearMonth) ? "<all>" : yearMonth);
        }
        finally
        {
            _buildGate.Release();
        }
    }

    /// <summary>
    /// S01-B：迟到 usage 补录作用于已构建的闭日聚合缓存。按自然日失效受影响的那一天
    /// （同时移除该日的完成标记），下一次查询按账本重算；当前 UTC 日走实时聚合，不失效。
    /// </summary>
    public async Task InvalidateDayAsync(DateTimeOffset occurredAtUtc, CancellationToken ct = default)
    {
        var day = occurredAtUtc.UtcDateTime.Date;
        if (day >= DateTime.UtcNow.Date)
            return;

        var dayText = DailyCacheUtility.FormatDay(day);

        await _buildGate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.LlmUsageDailyAggregates.RemoveRange(
                db.LlmUsageDailyAggregates.Where(a => a.DayUtc == dayText));
            db.StatsDailyCacheDays.RemoveRange(db.StatsDailyCacheDays
                .Where(d => d.CacheKey == DailyCacheUtility.TokenUsageCacheKey && d.DayUtc == dayText));
            await db.SaveChangesAsync(ct);
            logger.LogInformation(
                "[TokenDailyAggregate] Invalidated late-arrival day={Day}",
                dayText);
        }
        finally
        {
            _buildGate.Release();
        }
    }

    private async Task EnsureBuiltAsync(DateTime startUtcDate, DateTime endUtcDateExclusive, CancellationToken ct)
    {
        await _buildGate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var builtDays = await DailyCacheUtility.LoadBuiltDaysAsync(
                db,
                DailyCacheUtility.TokenUsageCacheKey,
                startUtcDate,
                endUtcDateExclusive,
                ct);
            var missingRuns = DailyCacheUtility
                .EnumerateMissingRuns(startUtcDate, endUtcDateExclusive, builtDays)
                .ToList();
            if (missingRuns.Count == 0)
                return;

            var totalRows = 0;
            foreach (var (runStart, runEndExclusive) in missingRuns)
            {
                var chunkStart = runStart;
                while (chunkStart < runEndExclusive)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunkEnd = chunkStart.AddDays(BuildChunkDays) < runEndExclusive
                        ? chunkStart.AddDays(BuildChunkDays)
                        : runEndExclusive;

                    var rows = await AggregateRangeAsync(db, chunkStart, chunkEnd, ct);
                    await WriteChunkAsync(db, chunkStart, chunkEnd, rows, ct);
                    totalRows += rows.Count;
                    chunkStart = chunkEnd;
                }
            }

            logger.LogInformation(
                "[TokenDailyAggregate] Built closed-day cache {Start}..{EndExclusive} runs={Runs} rows={Rows}",
                DailyCacheUtility.FormatDay(startUtcDate),
                DailyCacheUtility.FormatDay(endUtcDateExclusive),
                missingRuns.Count,
                totalRows);
        }
        finally
        {
            _buildGate.Release();
        }
    }

    private static async Task WriteChunkAsync(
        PlatformDbContext db,
        DateTime chunkStart,
        DateTime chunkEndExclusive,
        IReadOnlyList<LlmUsageDailyAggregateRow> rows,
        CancellationToken ct)
    {
        var days = DailyCacheUtility.EnumerateDays(chunkStart, chunkEndExclusive)
            .Select(DailyCacheUtility.FormatDay)
            .ToList();
        var builtAt = DateTimeOffset.UtcNow;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // A previous cache generation may outlive its raw events. Replace a closed
        // group only if we still have the full request and token counts for it.
        var existing = await db.LlmUsageDailyAggregates.Where(a => days.Contains(a.DayUtc)).ToListAsync(ct);
        var pending = rows.ToDictionary(r => (r.DayUtc, r.Source, r.ProviderId, r.ModelId));
        foreach (var old in existing)
        {
            var key = (old.DayUtc, old.Source, old.ProviderId, old.ModelId);
            if (!pending.Remove(key, out var fresh)) continue;
            if (old.RequestCount != fresh.RequestCount || old.PromptTokens != fresh.PromptTokens
                || old.CompletionTokens != fresh.CompletionTokens || old.CacheHitTokens != fresh.CacheHitTokens
                || old.CacheMissTokens != fresh.CacheMissTokens)
                continue;
            if (old.TotalCost == fresh.TotalCost && old.InputCost == fresh.InputCost
                && old.CacheHitCost == fresh.CacheHitCost && old.OutputCost == fresh.OutputCost)
                continue;
            old.InputCost = fresh.InputCost;
            old.CacheHitCost = fresh.CacheHitCost;
            old.OutputCost = fresh.OutputCost;
            old.TotalCost = fresh.TotalCost;
            old.BuiltAtUtc = builtAt;
        }
        db.LlmUsageDailyAggregates.AddRange(pending.Values.Select(r => new LlmUsageDailyAggregateEntity
        {
            DayUtc = r.DayUtc,
            YearMonth = r.DayUtc[..7],
            Source = r.Source,
            ProviderId = r.ProviderId,
            ModelId = r.ModelId,
            PromptTokens = r.PromptTokens,
            CompletionTokens = r.CompletionTokens,
            CacheHitTokens = r.CacheHitTokens,
            CacheMissTokens = r.CacheMissTokens,
            RequestCount = r.RequestCount,
            InputCost = r.InputCost,
            CacheHitCost = r.CacheHitCost,
            OutputCost = r.OutputCost,
            TotalCost = r.TotalCost,
            BuiltAtUtc = builtAt,
        }));
        db.StatsDailyCacheDays.AddRange(days.Select(day => new StatsDailyCacheDayEntity
        {
            CacheKey = DailyCacheUtility.TokenUsageCacheKey,
            DayUtc = day,
            BuiltAtUtc = builtAt,
        }));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task<List<LlmUsageDailyAggregateRow>> AggregateRangeAsync(
        PlatformDbContext db,
        DateTime startUtc,
        DateTime endUtcExclusive,
        CancellationToken ct)
    {
        var startText = DailyCacheUtility.ToSqliteUtcText(startUtc);
        var endText = DailyCacheUtility.ToSqliteUtcText(endUtcExclusive);

        var gatewayRaw = await db.LlmGatewayUsageEvents
            .FromSqlInterpolated($"""
                SELECT * FROM llm_gateway_usage_events
                WHERE occurred_at_utc >= {startText} AND occurred_at_utc < {endText}
                """)
            .AsNoTracking()
            .Select(e => new UsageRaw(
                e.OccurredAtUtc,
                e.ProviderId,
                e.ModelId,
                e.PromptTokens,
                e.CompletionTokens,
                e.CacheHitTokens,
                e.CacheMissTokens,
                e.InputCost,
                e.CacheHitCost,
                e.OutputCost,
                e.TotalCost))
            .ToListAsync(ct);

        var legacyRaw = await db.TokenUsageEvents
            .FromSqlInterpolated($"""
                SELECT * FROM "TokenUsageEvents"
                WHERE "OccurredAtUtc" >= {startText} AND "OccurredAtUtc" < {endText}
                """)
            .AsNoTracking()
            .Select(e => new UsageRaw(
                e.OccurredAtUtc,
                e.ProviderId ?? "unknown",
                e.ModelId ?? "unknown",
                e.PromptTokens,
                e.CompletionTokens,
                e.CacheHitTokens,
                e.CacheMissTokens,
                e.InputCost,
                e.CacheHitCost,
                e.OutputCost,
                e.TotalCost))
            .ToListAsync(ct);

        var prices = TokenUsageRates.Lookup(config);
        UsageRaw Price(UsageRaw row)
        {
            var charge = prices(row.ProviderId, row.ModelId).RecordedCosts(row.OccurredAtUtc,
                row.CacheMissTokens, row.CacheHitTokens, row.CompletionTokens,
                row.InputCost, row.CacheHitCost, row.OutputCost, row.TotalCost);
            return charge == (row.InputCost, row.CacheHitCost, row.OutputCost, row.TotalCost) ? row : row with
            {
                InputCost = charge.Input, CacheHitCost = charge.CacheHit,
                OutputCost = charge.Output, TotalCost = charge.Total
            };
        }

        return GroupRows(gatewayRaw.Select(Price), LlmUsageAggregateSources.Gateway)
            .Concat(GroupRows(legacyRaw.Select(Price), LlmUsageAggregateSources.Legacy))
            .ToList();
    }

    private static IEnumerable<LlmUsageDailyAggregateRow> GroupRows(IEnumerable<UsageRaw> raw, string source)
        => raw
            .GroupBy(r => (Day: r.OccurredAtUtc.UtcDateTime.ToString("yyyy-MM-dd"), r.ProviderId, r.ModelId))
            .Select(g => new LlmUsageDailyAggregateRow(
                g.Key.Day,
                source,
                g.Key.ProviderId,
                g.Key.ModelId,
                g.Sum(r => r.PromptTokens),
                g.Sum(r => r.CompletionTokens),
                g.Sum(r => r.CacheHitTokens),
                g.Sum(r => r.CacheMissTokens),
                g.LongCount(),
                g.Sum(r => r.InputCost),
                g.Sum(r => r.CacheHitCost),
                g.Sum(r => r.OutputCost),
                g.Sum(r => r.TotalCost)));

    private sealed record UsageRaw(
        DateTimeOffset OccurredAtUtc,
        string ProviderId,
        string ModelId,
        long PromptTokens,
        long CompletionTokens,
        long CacheHitTokens,
        long CacheMissTokens,
        decimal InputCost,
        decimal CacheHitCost,
        decimal OutputCost,
        decimal TotalCost);
}
