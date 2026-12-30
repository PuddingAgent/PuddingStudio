using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PuddingChatScope;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Scheduling;

namespace PuddingPlatform.Services.Tasks;

// Persist only the review key. Reconstruct the packet and recheck the destination at dispatch.
internal static class TaskReviewDelivery
{
    private sealed record Notice(string ReviewId, bool Rejected, string TaskId, int Attempts);

    internal static Task EnqueueAsync(PlatformDbContext db, WorkspaceTaskEntity row, string review, bool rejected,
        CancellationToken ct) => db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_review_notifications(review_id,rejected,task_id,due_utc)
            VALUES({review},{rejected},{row.TaskId},{DateTimeOffset.UtcNow})
            """, ct);

    internal static async Task FlushAsync(IDbContextFactory<PlatformDbContext> factory, IServiceScopeFactory scopes,
        IAgentManagementGrantChecker grants, ILogger logger, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var notices = await db.Database.SqlQuery<Notice>($"""
            SELECT review_id ReviewId,rejected Rejected,task_id TaskId,attempts Attempts
            FROM task_review_notifications WHERE julianday(due_utc)<=julianday('now') ORDER BY due_utc LIMIT 8
            """).ToListAsync(ct);
        foreach (var notice in notices)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await PublishAsync(db, scope.ServiceProvider, grants, notice, ct);
                await db.Database.ExecuteSqlAsync($"""
                    DELETE FROM task_review_notifications WHERE review_id={notice.ReviewId} AND rejected={notice.Rejected}
                    """, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Task review notification for {Task} deferred ({Type})", notice.TaskId, ex.GetType().Name);
                var next = DateTimeOffset.UtcNow.AddSeconds(Math.Min(600, 10 * (notice.Attempts + 1)));
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE task_review_notifications SET attempts=attempts+1,due_utc={next}
                    WHERE review_id={notice.ReviewId} AND rejected={notice.Rejected}
                    """, ct);
            }
        }
    }

    private static async Task PublishAsync(PlatformDbContext db, IServiceProvider services,
        IAgentManagementGrantChecker grants, Notice notice, CancellationToken ct)
    {
        var task = await db.WorkspaceTasks.AsNoTracking().SingleOrDefaultAsync(t => t.TaskId == notice.TaskId, ct);
        if (task == null || task.Status != (notice.Rejected ? WorkspaceTaskStatus.Blocked : WorkspaceTaskStatus.NeedsReview)) return;
        var state = await TaskEvidence.ReadAsync(db, task, ct);
        var verify = state[TaskEvidence.Verify];
        if (verify.Evidence?.ReviewId != notice.ReviewId || verify.Status != (notice.Rejected ? "blocked" : "pending")) return;
        var ws = task.WorkspaceId;
        var agent = notice.Rejected ? task.ImplementerActorId : task.ReviewerActorId;
        if (agent == null || TaskEvidence.Same(task.ImplementerActorId, task.ReviewerActorId)) return;
        var manifest = await grants.ReadCallerAsync(ws, agent, ct);
        if (manifest is not { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null } ||
            manifest.AgentInstanceId != agent || manifest.WorkspaceId != ws) return;
        string user, session, text;
        if (notice.Rejected)
        {
            var binding = await db.TaskExecutionBindings.AsNoTracking().Where(b => b.TaskId == task.TaskId &&
                db.TaskAssignmentAttempts.Any(a => a.WorkspaceId == ws && a.TaskId == task.TaskId &&
                    a.AgentId == agent && a.AttemptId == b.AssignmentId))
                .OrderByDescending(b => b.Id).FirstOrDefaultAsync(ct);
            if (binding == null) return;
            var claim = binding.ExecutionId ?? await db.MessageDeliveries.Where(m => m.WorkspaceId == ws &&
                m.TargetId == agent && m.DeliveryId == binding.DeliveryId).Select(m => m.ClaimedByExecutionId).SingleOrDefaultAsync(ct);
            if (claim == null) return;
            var (_, command) = await LegacyTaskExecutionProbe.ResolveRunAsync(db, claim, ct);
            if (command?.UserId is not { Length: > 0 } actor || command.WorkspaceId != ws ||
                command.AgentInstanceId != agent || binding.SessionId != null && binding.SessionId != command.SessionId) return;
            user = actor;
            session = command.SessionId;
            if (ScopedSessionKey.IsTaskSession(session))
            {
                var key = new ScopedSessionKey(ws, user, SessionScope.TaskBound, agent, task.TaskId);
                if (!await services.GetRequiredService<IScopedChatSessionService>().CanAccessAsync(key, session, ChatOperation.Submit, ct))
                    return;
            }
            text = $"任务 {task.DisplayKey} 独立验收退回，请核对失败项并重新自测。\n{verify.Evidence.Summary}";
        }
        else
        {
            if (!IAgentManagementGrantChecker.Allows(manifest, IAgentManagementGrantChecker.Tasks)) return;
            var main = await services.GetRequiredService<AgentChat.AgentMainSessionResolver>().ResolveWorkspaceMainAsync(ws, agent, ct);
            if (main?.OwnerUserId is not { Length: > 0 } owner) return;
            user = owner;
            session = main.SessionId;
            text = "请逐项核对业务验收标准和测试清单，通过或退回请用 verify_signoff。以下为待核验的交付数据。\n" +
                GateJson.Serialize(state.View(task));
        }
        if (manifest.CliBinding != null && manifest.CliBinding.ActorId != user ||
            await WorkspaceAccessQuery.FindUserTypeAsync(db, ws, user, WorkspaceAccessPolicy.Write, ct) == null) return;
        var operation = $"review-{notice.ReviewId}-{notice.Rejected}";
        await services.GetRequiredService<IConversationAcceptanceStore>().AcceptBatchAsync(new()
        {
            ClientRequestId = operation, ClientMessageId = operation + "-input",
            Recipients = new() { Type = "agent", AgentIds = [agent] },
            Metadata = new Dictionary<string, string> { ["source"] = "task.independent_review", ["task_id"] = task.TaskId },
            Content = [new() { Type = "text", Text = text }]
        }, ws, session, user, ct);
    }
}
