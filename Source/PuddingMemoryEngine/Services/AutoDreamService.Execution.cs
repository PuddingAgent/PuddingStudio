using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingCode.Platform;
using PuddingMemoryEngine.Data;

namespace PuddingMemoryEngine.Services;

public sealed partial class AutoDreamService
{
    public async Task<AutoDreamReport> RunAsync(ConsolidationJob job, string requestKey, MemoryLlmConfig? config, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(job.WorkspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(job.AgentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestKey);
        var clock = Stopwatch.StartNew();
        await using var db = await factory.CreateDbContextAsync(ct);
        var run = new DreamRun { WorkspaceId = job.WorkspaceId, AgentId = job.AgentId,
            Mode = job.Metadata?.GetValueOrDefault("mode") ?? "maintenance",
            Trigger = job.Metadata?.GetValueOrDefault("trigger") ?? "periodic" };
        db.DreamRuns.Add(run);
        async Task Step(string stage, string detail, CancellationToken token)
        {
            var step = new DreamStep { Stage = stage, Detail = detail, Sequence = run.Steps.Count + 1 };
            run.Steps.Add(step);
            run.UpdatedAt = step.At;
            await db.SaveChangesAsync(token);
            logger.LogInformation("[AutoDream] run={RunId} step={Stage} elapsedMs={Elapsed} scanned={Scanned} applied={Applied} skipped={Skipped}",
                run.Id, stage, clock.ElapsedMilliseconds, run.Scanned, run.Applied, run.Skipped);
        }

        await Step("开始", "已限定当前工作区和智能体，排除终端流水、归档、候选及已替代内容。", ct);
        try
        {
            var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new[] { job.WorkspaceId, job.AgentId, requestKey })));
            var plan = await db.DreamPlans.AsNoTracking().Include(p => p.Changes)
                .SingleOrDefaultAsync(p => p.RequestKey == key && p.WorkspaceId == job.WorkspaceId && p.AgentId == job.AgentId, ct);
            if (plan == null)
            {
                List<DreamChange>? local = null;
                if (run.Mode == "deep")
                {
                    var organized = 0;
                    while (await MemoryCatalog.OrganizeAsync(factory, ct, run.WorkspaceId, run.AgentId) is > 0 and var batch)
                        organized += batch;
                    if (organized > 0)
                        await Step("图书馆编目", $"已整理 {organized} 条历史素材，提取结果见对应的编目记录。", ct);
                    run.Total = await Visible(db, run.WorkspaceId, run.AgentId).CountAsync(c => c.Status == "active", ct);
                    await Step("全库扫描", $"本地检查 {run.Total} 条记忆，每批最多 256 条，不读取向量。", ct);
                    local = await ScanAsync(db, run, ct);
                    await Step("核对重复", $"发现 {run.DuplicateCount} 条同书重复内容，进入校验 {local.Count(x => x.Kind == "merge")} 条，另有 {local.Count(x => x.Kind == "relate")} 条同源关联。", ct);
                }
                await Step("分析", job.Metadata?.GetValueOrDefault("localOnly") == "true"
                    ? run.Mode == "session" ? "仅保存用户明确要求记住的内容。" : "模型不可用，仅执行本地去重与同源关联。" : "模型仅分析当前批次，最多读取 24 个章节摘要。", ct);
                plan = await PlanAsync(job, requestKey, config, ct, local: local);
            }
            else await Step("断点恢复", "复用已保存的分析结果，跳过已处理的记忆。", ct);
            run.PlanId = plan.Id;
            run.Scanned = Math.Max(run.Scanned, plan.Scanned);
            run.Total = Math.Max(run.Total, run.Scanned);
            run.Skipped = plan.Rejected;
            await Step("验证", $"模型批次覆盖 {plan.Scanned} 个章节，输入 {plan.InputChars} 字符，过滤 {plan.Rejected} 条无效或重复结果。", ct);
            var merged = 0;
            var archived = 0;
            var conflicts = 0;
            var protectedCount = 0;
            var replayed = 0;
            foreach (var change in plan.Changes)
            {
                // Never archive on age or model judgment alone. An explicit source is required.
                var action = change.Kind == "archive" && change.SourceMessageId == null ? "reject" : "apply";
                var result = await DecideAsync(job.WorkspaceId, job.AgentId, plan.Id, change.Id, action, "AutoDream", ct);
                if (result == "unchanged") replayed++;
                else if (result == "ok" && action == "apply")
                {
                    run.Applied++;
                    if (change.Kind == "merge") merged++;
                    if (change.Kind == "archive") archived++;
                }
                else if (result == "protected" || action == "reject") protectedCount++;
                else conflicts++;
            }
            run.Skipped += protectedCount + conflicts + replayed;
            await Step("自动写入", $"写入 {run.Applied} 条，保护或证据不足 {protectedCount} 条，版本冲突 {conflicts} 条，已处理 {replayed} 条。", ct);
            run.State = "completed";
            var summary = $"检查 {run.Scanned} 条，自动更新 {run.Applied} 条，跳过 {run.Skipped} 条。";
            await Step("完成", summary, ct);
            return new AutoDreamReport { PlanId = plan.Id, Suggested = plan.Changes.Count, Executed = run.Applied,
                Merged = merged, Archived = archived, DurationMs = clock.ElapsedMilliseconds,
                Timestamp = DateTime.UtcNow, Summary = summary };
        }
        catch (Exception ex)
        {
            run.State = ex is OperationCanceledException ? "cancelled" : "failed";
            var message = ex switch
            {
                OperationCanceledException => "任务中止，已写入的记忆会在重试时跳过。",
                TimeoutException => "模型未及时响应，请检查后台模型连接。",
                JsonException => "模型结果格式不符合要求，已保留原文。",
                DbUpdateException => "保存失败，请检查存储空间和数据库状态。",
                _ => "整理未完成，请按运行编号查看系统日志。"
            };
            try { await Step("中断", message, CancellationToken.None); }
            catch (Exception) { logger.LogWarning("[AutoDream] Unable to save final step for {RunId}", run.Id); }
            throw;
        }
    }

    private sealed class FingerprintRow
    {
        public long Cursor { get; set; }
        public string ChapterId { get; set; } = "";
        public string BookId { get; set; } = "";
        public string? AgentInstanceId { get; set; }
        public string? Body { get; set; }
        public string? Origin { get; set; }
    }

    // Project a bounded slice, not ChapterEntity. Embeddings, FTS tokens and long documents stay on disk.
    private static async Task<List<DreamChange>> ScanAsync(MemoryLibraryDbContext db, DreamRun run, CancellationToken ct)
    {
        var ids = new Dictionary<string, string>();
        var changes = new List<DreamChange>();
        var origins = new Dictionary<string, string>();
        var pairs = new List<(string First, string Second)>();
        var max = await db.Database.SqlQueryRaw<long>("SELECT COALESCE(MAX(rowid),0) AS Value FROM Chapters").SingleAsync(ct);
        long cursor = 0;
        while (cursor < max)
        {
            var rows = await db.Database.SqlQuery<FingerprintRow>($"""
                SELECT c.rowid AS Cursor, c.ChapterId, c.BookId, c.AgentInstanceId,
                  CASE WHEN length(c.SourceMessageId)>0 THEN c.SourceMessageId END AS Origin,
                  CASE WHEN c.Importance < 0.8 AND length(c.Content) BETWEEN 1 AND 4000 THEN c.Content END AS Body
                FROM Chapters c JOIN Books b ON b.BookId=c.BookId JOIN Libraries l ON l.LibraryId=b.LibraryId
                WHERE c.rowid>{cursor} AND c.rowid<={max} AND l.WorkspaceId={run.WorkspaceId}
                  AND (l.AgentId={run.AgentId} OR l.AgentId IS NULL)
                  AND (c.AgentInstanceId={run.AgentId} OR (c.AgentInstanceId IS NULL AND l.AgentId={run.AgentId}))
                  AND b.Status='active' AND c.Status='active'
                  AND NOT (c.Importance < 0.7 AND c.Title LIKE '终端执行: %' AND c.Content LIKE '[终端执行记录]%')
                ORDER BY c.rowid LIMIT 256
                """).ToListAsync(ct);
            if (rows.Count == 0) break;
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(row.Body)) continue;
                var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    new[] { row.BookId, row.AgentInstanceId, row.Body.Trim() })));
                if (!ids.TryGetValue(hash, out var first))
                {
                    // Bound auxiliary storage even for extremely large libraries.
                    if (ids.Count >= 100_000) ids.Clear();
                    ids[hash] = row.ChapterId;
                    if (row.Origin != null && pairs.Count < 1024)
                    {
                        if (origins.Count >= 100_000) origins.Clear();
                        var key = row.BookId + ":" + row.Origin;
                        if (origins.TryGetValue(key, out var anchor)) pairs.Add((anchor, row.ChapterId));
                        else origins[key] = row.ChapterId;
                    }
                    continue;
                }
                run.DuplicateCount++;
                if (changes.Count >= 32) continue;
                var pair = await Visible(db, run.WorkspaceId, run.AgentId).AsNoTracking()
                    .Where(c => c.Status == "active" && (c.ChapterId == first || c.ChapterId == row.ChapterId))
                    .ToDictionaryAsync(c => c.ChapterId, ct);
                if (!pair.TryGetValue(first, out var keep) || !pair.TryGetValue(row.ChapterId, out var redundant)) continue;
                var proposal = new DreamSuggestion("merge", first, row.ChapterId, null, null, null,
                    "同一本书中两条记忆正文完全一致，保留原始来源和替代记录。");
                if (Validate(proposal, keep, redundant, null) is { } change) changes.Add(change);
            }
            cursor = rows[^1].Cursor;
            run.Scanned += rows.Count;
            run.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await db.SaveChangesAsync(ct);
            if (rows.Count < 256) break;
        }
        // A shared source message is direct evidence. A whole conversation is too broad for an edge.
        if (pairs.Count > 0)
        {
            var targetIds = pairs.Select(x => x.Second).ToArray();
            var linked = await db.ChapterRelations.AsNoTracking()
                .Where(x => targetIds.Contains(x.TargetChapterId) || targetIds.Contains(x.SourceChapterId))
                .Select(x => new { x.SourceChapterId, x.TargetChapterId }).ToListAsync(ct);
            var existing = linked.Select(x => (x.SourceChapterId, x.TargetChapterId)).ToHashSet();
            foreach (var pair in pairs.Where(p => !existing.Contains(p) && !existing.Contains((p.Second, p.First))).Take(32))
            {
                var chapters = await Visible(db, run.WorkspaceId, run.AgentId).AsNoTracking()
                    .Where(c => c.Status == "active" && (c.ChapterId == pair.First || c.ChapterId == pair.Second))
                    .ToDictionaryAsync(c => c.ChapterId, ct);
                if (!chapters.TryGetValue(pair.First, out var a) || !chapters.TryGetValue(pair.Second, out var b) ||
                    a.SourceMessageId == null || a.SourceMessageId != b.SourceMessageId || a.Content == b.Content) continue;
                var relation = new DreamSuggestion("relate", pair.First, pair.Second, null, null, null, "来自同一条用户消息。");
                if (Validate(relation, a, b, null) is { } edge) changes.Add(edge);
            }
        }
        return changes;
    }
}
