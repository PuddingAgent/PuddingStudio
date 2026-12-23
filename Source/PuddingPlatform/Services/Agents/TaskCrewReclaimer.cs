using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Execution;

namespace PuddingPlatform.Services.Agents;

/// <summary>用已提交的招募与回收事件对账，覆盖验收、手工结案、级联取消和重启后的未完成回收。</summary>
public sealed class TaskCrewReclaimer(IDbContextFactory<PlatformDbContext> factory, ITaskCrewAgentService crew,
    ILogger<TaskCrewReclaimer> logger, OutboxCommitSignal signal, ICommittedEventSignal? events = null,
    ConversationProjector? projector = null) : BackgroundService
{
    private static readonly WorkspaceTaskStatus[] Terminal =
        Enum.GetValues<WorkspaceTaskStatus>().Where(TaskStateMachine.IsTerminal).ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Reconcile once on startup. No timer while idle. A failed drain or busy worktree keeps
        // the spawn outstanding and arms a bounded retry, even if no further commits arrive.
        var backoff = 5;
        while (!stoppingToken.IsCancellationRequested)
        {
            var retry = true;
            try { retry = await ProcessOnceAsync(stoppingToken); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Task crew reconciliation deferred");
            }
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            if (retry) wait.CancelAfter(TimeSpan.FromSeconds(backoff));
            backoff = retry ? Math.Min(60, backoff * 2) : 5;
            try { await signal.WaitForCrewAsync(wait.Token); }
            catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
        }
    }

    public async Task<bool> ProcessOnceAsync(CancellationToken ct)
    {
        var retry = await ReconcileTurnsAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        // RecordCrewAsync 的 payload_ref 为 agent/{id}/spawn 或 agent/{id}/reclaim。
        // 只按单据回收，实际成员由清单复核。超时或繁忙时没有回收事件，下轮自动重试。
        var tasks = await (from created in db.EventOutbox.AsNoTracking()
            join task in db.WorkspaceTasks on new { created.WorkspaceId, TaskId = created.BusinessRef }
                equals new { task.WorkspaceId, task.TaskId }
            where created.Kind == "agent.spawned" && Terminal.Contains(task.Status) &&
                !db.EventOutbox.Any(done => done.Kind == "agent.reclaimed" && done.WorkspaceId == created.WorkspaceId &&
                    done.BusinessRef == created.BusinessRef && done.PayloadRef == created.PayloadRef.Replace("/spawn", "/reclaim"))
            select new { task.WorkspaceId, task.TaskId }).Distinct().ToListAsync(ct);

        foreach (var task in tasks)
        {
            try
            {
                // Failed 允许重新打开，长批次中再次核对。
                if (!await db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == task.WorkspaceId &&
                        t.TaskId == task.TaskId && Terminal.Contains(t.Status), ct)) continue;
                var result = await crew.ReclaimAsync(new(task.WorkspaceId, TaskInstructionEnvelope.FromSystemId, null),
                    task.TaskId, null, "单据已结束", false, ct);
                retry |= result.Skipped.Any(s => s.Reason != "AlreadyReclaimed");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                retry = true;
                logger.LogWarning(ex, "Reclaim deferred for task {TaskId}", task.TaskId);
            }
        }
        return retry;
    }

    private async Task<bool> ReconcileTurnsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var candidates = await (from state in db.ConversationReadStates
            join c in db.ChatExecutionCommands on new { Session = state.ConversationId, Turn = state.CurrentTurnId }
                equals new { Session = c.SessionId, Turn = c.TurnId }
            where state.ConversationId.StartsWith("tchat-") && state.CurrentRootTerminalState == 0 &&
                c.AgentInstanceId.StartsWith("crew.") && c.Status != "waiting_child" && c.Status != "pending" &&
                !db.ExecutionRuns.Any(r => r.CommandId == c.CommandId && r.CompletedAt == null &&
                    (r.Status == "waiting_child" || r.LeaseUntil >= now))
            select new { c.CommandId, c.SessionId, c.TurnId, c.WorkspaceId, c.AgentInstanceId }).ToListAsync(ct);

        var retry = false;
        foreach (var item in candidates)
        {
            try
            {
                var manifest = await crew.ReadCallerAsync(item.WorkspaceId, item.AgentInstanceId, ct);
                if (manifest is not { Lifecycle: "TaskBound", BoundTaskId: { } taskId }) continue;
                await using var write = await factory.CreateDbContextAsync(ct);
                await using var tx = await write.Database.BeginTransactionAsync(ct);
                if (!await write.ConversationReadStates.AnyAsync(s => s.ConversationId == item.SessionId &&
                    s.CurrentTurnId == item.TurnId && s.CurrentRootTerminalState == 0, ct)) continue;
                var stopped = manifest.ReclaimedAtUtc != null || await write.WorkspaceTasks.AnyAsync(t =>
                    t.WorkspaceId == item.WorkspaceId && t.TaskId == taskId &&
                    (Terminal.Contains(t.Status) || t.BlockerKind == "execution_stopped"), ct);
                var sequence = await SqliteExecutionJournal.TryCloseInterruptedTaskTurnAsync(write,
                    item.CommandId, item.SessionId, item.TurnId, null, now, stopped, ct);
                await tx.CommitAsync(ct);
                if (sequence.HasValue) events?.Signal(item.SessionId, sequence.Value);
                // An existing terminal may still be ahead of the read model after a crash.
                if (projector != null && (sequence.HasValue || await write.ConversationEvents.AnyAsync(e =>
                        e.ConversationId == item.SessionId && e.TurnId == item.TurnId &&
                        (e.Type == ConversationEventTypes.TurnCancelled || e.Type == ConversationEventTypes.TurnFailed ||
                         e.Type == ConversationEventTypes.TurnCompleted), ct)))
                {
                    var projection = await projector.ProjectAsync(item.SessionId, ct);
                    retry |= projection.Error != null || projection.HasMore;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                retry = true;
                logger.LogWarning(ex, "Task turn reconciliation deferred for command {CommandId}", item.CommandId);
            }
        }
        return retry;
    }
}
