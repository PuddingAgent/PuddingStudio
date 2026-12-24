using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

// Separate, explicit allowlist: enabling preflight never opts existing Docker-only gates into host execution.
internal sealed class TaskStageCheckOptions
{
    public bool Enabled { get; set; }
    public Dictionary<string, string[]> PeerWorktrees { get; set; } = new();
    public int TimeoutSeconds { get; set; } = 600;
    public TaskGatePolicy[] Cards { get; set; } = [];
}

internal sealed record StageDelivery(string WorkspaceId, string TaskId, int TaskVersion, string DeliverableId, string AuthorId)
{
    internal static StageDelivery Parse(OutboxEventEntity row)
    {
        using var doc = JsonDocument.Parse(row.PayloadJson ?? "{}");
        var root = doc.RootElement;
        // DomainEventOutboxWriter wraps attributes. A flat producer may also send numeric taskVersion.
        var data = root.TryGetProperty("attributes", out var attributes) ? attributes : root;
        string? Field(string name) => data.TryGetProperty(name, out var value) || root.TryGetProperty(name, out value)
            ? value.GetString() : null;
        var ws = Field("workspaceId") ?? row.WorkspaceId;
        var task = Field("taskId");
        var author = Field("authorId") ?? Field("actorId");
        var id = Field("deliverableId");
        if (ws != row.WorkspaceId || ws != row.StreamId || string.IsNullOrWhiteSpace(task) ||
            row.BusinessRef != null && row.BusinessRef != task || string.IsNullOrWhiteSpace(author) ||
            string.IsNullOrWhiteSpace(id) || id.Length > 64 ||
            !int.TryParse((data.TryGetProperty("taskVersion", out var v) ? v : root.GetProperty("taskVersion")).ToString(),
                out var version) || version < 0)
            throw new JsonException();
        return new(ws, task, version, id, author);
    }
}

internal sealed class TaskStageCheckConsumer(IDbContextFactory<PlatformDbContext> factory,
    IOptions<TaskStageCheckOptions> settings, IServiceScopeFactory scopes, ILogger<TaskStageCheckConsumer> logger)
    : BackgroundService
{
    private bool _initialized;
    private const int Batch = 32;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Value.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { if (await PollOnceAsync(stoppingToken)) continue; }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Stage checks retained checkpoint: {Error}", ex.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    internal async Task<bool> PollOnceAsync(CancellationToken ct = default)
    {
        var options = settings.Value;
        if (!options.Enabled) return false;
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!_initialized)
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS task_stage_checks(
                    workspace_id TEXT NOT NULL, task_id TEXT NOT NULL, deliverable_id TEXT NOT NULL,
                    task_version INTEGER NOT NULL, author_id TEXT NOT NULL, deadline_ms INTEGER NOT NULL,
                    summary_json TEXT, PRIMARY KEY(workspace_id,task_id,deliverable_id));
                CREATE INDEX IF NOT EXISTS ix_stage_pending ON task_stage_checks(deadline_ms) WHERE summary_json IS NULL;
                """, ct);
            _initialized = true;
        }

        // A lost process never launches the same build twice. Close orphaned attempts with explicit evidence.
        var expired = await db.Database.SqlQuery<StageDelivery>($"""
            SELECT workspace_id WorkspaceId,task_id TaskId,task_version TaskVersion,deliverable_id DeliverableId,
                author_id AuthorId FROM task_stage_checks
            WHERE summary_json IS NULL AND deadline_ms < {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} LIMIT 32
            """).ToListAsync(ct);
        foreach (var item in expired)
            await PublishAsync(item, StageSummary.Failed("check_interrupted"), ct);

        var more = false;
        foreach (var group in options.Cards.GroupBy(c => c.WorkspaceId))
        {
            var ws = group.Key;
            var after = await db.Database.SqlQuery<long>($"""
                SELECT cursor_sequence Value FROM event_consumer_cursors
                WHERE consumer_id='task_stage_checks' AND workspace_id={ws}
                """).SingleOrDefaultAsync(ct);
            var stream = db.EventOutbox.AsNoTracking().Where(e => e.StreamId == ws && e.Sequence > after);
            var high = await stream.MaxAsync(e => (long?)e.Sequence, ct);
            if (high == null) continue;
            var rows = await stream.Where(e => e.Sequence <= high && e.Kind == "task.deliverable.posted")
                .OrderBy(e => e.Sequence).Take(Batch).ToListAsync(ct);
            var pending = new List<(StageDelivery Item, TaskGatePolicy Policy)>();
            foreach (var row in rows)
            {
                try
                {
                    var item = StageDelivery.Parse(row);
                    var policy = group.SingleOrDefault(p => p.TaskId == item.TaskId);
                    if (policy != null && policy.AuthorId == item.AuthorId)
                        pending.Add((item, await TaskStageCheckBinding.ResolveAsync(db, item, policy, options, ct)));
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
                {
                    logger.LogWarning("Invalid delivery or duplicate stage policy {EventId} {Error}", row.EventId, ex.GetType().Name);
                }
            }

            // Serialize deliveries sharing a checkout. Failures never prevent unrelated cards from running.
            var retry = 0;
            await Parallel.ForEachAsync(pending.GroupBy(x =>
                    TaskStageCheckBinding.ValidPath(x.Policy.Worktree) ? TaskStageCheckBinding.Normalize(x.Policy.Worktree) : "",
                    StringComparer.OrdinalIgnoreCase),
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 2 }, async (tree, token) =>
            {
                foreach (var (item, policy) in tree)
                {
                    try { await CheckAsync(item, policy, token); }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        Interlocked.Exchange(ref retry, 1);
                        logger.LogError("Stage persistence failed for {TaskId}/{Delivery}: {Error}",
                            item.TaskId, item.DeliverableId, ex.GetType().Name);
                    }
                }
            });
            if (retry != 0) continue;
            var next = rows.Count == Batch ? rows[^1].Sequence : high.Value;
            more |= next < high;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO event_consumer_cursors(consumer_id,workspace_id,cursor_sequence,revision,updated_at_ms)
                VALUES ('task_stage_checks',{ws},{next},0,{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()})
                ON CONFLICT(consumer_id,workspace_id) DO UPDATE SET cursor_sequence=excluded.cursor_sequence,
                    revision=revision+1,updated_at_ms=excluded.updated_at_ms WHERE cursor_sequence<excluded.cursor_sequence
                """, ct);
        }
        return more;
    }

    private async Task CheckAsync(StageDelivery item, TaskGatePolicy policy, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(settings.Value.TimeoutSeconds, 1, 1800));
        await using var db = await factory.CreateDbContextAsync(ct);
        var post = await TaskDiscussionService.Posts(db, item.WorkspaceId, item.TaskId, null, item.DeliverableId)
            .SingleOrDefaultAsync(ct);
        if (post is not { Deliverable: true, AuthorKind: "agent" } || post.AuthorId != item.AuthorId)
        {
            logger.LogWarning("Stage delivery identity mismatch {TaskId}/{Delivery}", item.TaskId, item.DeliverableId);
            return;
        }
        var claimed = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_stage_checks(workspace_id,task_id,deliverable_id,task_version,author_id,deadline_ms)
            VALUES({item.WorkspaceId},{item.TaskId},{item.DeliverableId},{item.TaskVersion},{item.AuthorId},
                {deadline.AddSeconds(30).ToUnixTimeMilliseconds()})
            ON CONFLICT(workspace_id,task_id,deliverable_id) DO NOTHING
            """, ct);
        if (claimed == 0) return;

        StageSummary summary;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var remaining = deadline - DateTimeOffset.UtcNow;
            timeout.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            using var scope = scopes.CreateScope();
            summary = await scope.ServiceProvider.GetRequiredService<TaskStageCheckRunner>()
                .RunAsync(db, item, policy, post.Content, deadline, timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            summary = StageSummary.Failed(StageCheck.Error(ex));
        }
        await PublishAsync(item, summary, ct);
    }

    private async Task PublishAsync(StageDelivery item, StageSummary summary, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (summary.Passed && !await TaskStageCheckRunner.CurrentAsync(db, item, ct))
            summary = summary.WithFailure("delivery_changed");
        var json = GateJson.Serialize(new { item.TaskId, item.TaskVersion, item.DeliverableId, summary });
        var changed = await db.Database.ExecuteSqlAsync($"""
            UPDATE task_stage_checks SET summary_json={json} WHERE workspace_id={item.WorkspaceId}
            AND task_id={item.TaskId} AND deliverable_id={item.DeliverableId} AND summary_json IS NULL
            """, ct);
        if (changed != 1) return;

        var id = Guid.NewGuid().ToString("N");
        var heading = summary.Passed ? "交付预检通过，请继续正式验收。" : $"@{item.AuthorId} 交付预检未通过，请按下列结果修复后重新交付。";
        var text = $"Check Summary · {heading}\n{summary.Describe()}";
        var details = new TaskPostDetailEntity
        {
            CommentId = id, ReplyTo = item.DeliverableId, Mention = summary.Passed ? null : item.AuthorId
        };
        // Respect the discussion service's 32k post limit without cutting a JSON document in half.
        if (text.Length + json.Length + 2 <= 32000) text += "\n\n" + json;
        else
        {
            details.FileName = "check-summary.json";
            details.FileData = System.Text.Encoding.UTF8.GetBytes(json);
            details.FileSize = details.FileData.Length;
            text = text[..Math.Min(text.Length, 31800)] + "\n完整结果见附件 check-summary.json。";
        }
        db.TaskComments.Add(new()
        {
            CommentId = id, TaskId = item.TaskId, WorkspaceId = item.WorkspaceId, AuthorKind = TaskCommentAuthorKind.System,
            AuthorId = "task-stage-checks", CreatedAtUtc = DateTimeOffset.UtcNow,
            Content = text
        });
        db.TaskPostDetails.Add(details);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
