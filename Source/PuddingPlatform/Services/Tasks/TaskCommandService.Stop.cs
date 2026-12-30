using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingCode.Goals;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Goals;
using PuddingPlatform.Services.Scheduling;

namespace PuddingPlatform.Services.Tasks;

public sealed partial class TaskCommandService
{
    // Explicit close only. A missing rule is not evidence that the agent stopped. Verify the
    // submitted turn in the writer transaction before exempting just its assignment from Busy.
    private async Task<TaskAssignmentAttemptEntity?> StoppedPolicyWaitAsync(
        PlatformDbContext db, WorkspaceTaskEntity task, CancellationToken ct)
    {
        if (task.Status != WorkspaceTaskStatus.InProgress || task.ActiveAssignmentId is not { } assignment ||
            task.CurrentGateRunId == null || task.DispatchPolicyTemplateId != null) return null;
        var ws = task.WorkspaceId;
        var id = task.TaskId;
        var wait = await TaskGateQueue.WaitingForPolicyAsync(db, gates?.CurrentValue, ws, id, task.CurrentGateRunId, ct);
        if (wait is not { Source: "assignment", Duplicate: false, Generation: 0, ExecutionId.Length: > 0 }) return null;

        var attempt = await db.TaskAssignmentAttempts.SingleOrDefaultAsync(a => a.AttemptId == assignment &&
            a.WorkspaceId == ws && a.TaskId == id && a.AgentId == wait.Initiator &&
            a.Status == AssignmentAttemptStatus.InProgress && a.ReleasedAtUtc == null, ct);
        if (attempt == null) return null;
        var bindings = await db.TaskExecutionBindings.Where(b => b.TaskId == id && b.AssignmentId == assignment)
            .Take(2).ToListAsync(ct);
        if (bindings is not [{ StartedAtUtc: not null, ExecutionId: { Length: > 0 } claim } binding]) return null;
        var (run, command) = await LegacyTaskExecutionProbe.ResolveRunAsync(db, claim, ct);
        if (run is not { CompletedAt: not null, Status: "succeeded" } ||
            command is not { CompletedAt: not null, Status: "succeeded" } ||
            command.WorkspaceId != ws || command.AgentInstanceId != attempt.AgentId ||
            run.ConversationId != command.SessionId || run.TurnId != null && run.TurnId != command.TurnId ||
            binding.SessionId != null && binding.SessionId != command.SessionId ||
            claim != run.RunId && claim != run.CommandId ||
            wait.ExecutionId != run.RunId && wait.ExecutionId != run.CommandId) return null;
        if (await db.TaskDispatchOutbox.AnyAsync(o => o.WorkspaceId == ws && o.TaskId == id &&
                (o.Status == TaskDispatchOutboxStatuses.Pending || o.Status == TaskDispatchOutboxStatuses.Failed), ct) ||
            await db.MessageDeliveries.AnyAsync(d => d.WorkspaceId == ws && d.DeliveryId == binding.DeliveryId &&
                (d.Status == "queued" || d.Status == "retrying"), ct)) return null;
        return attempt;
    }

    // Unlike StopAsync, this command must never cancel a turn, even if claim races the click.
    public async Task<WorkspaceTask> WithdrawAssignmentAsync(string ws, string id, int version,
        string? assignmentId, string? actor, CancellationToken ct)
    {
        RequireActor(id, actor);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await LoadCurrentAsync(db, ws, id, version, ct);
        var facts = await TaskConclusionGate.ReadAsync(db, task, ct);
        if (facts.UnclaimedAgentId == null || task.ActiveAssignmentId != assignmentId)
            throw TaskConclusionGate.Conflict(id, "指派已变化或执行者已接手，请刷新后查看执行记录。");

        var attempt = await db.TaskAssignmentAttempts.SingleAsync(a => a.WorkspaceId == ws &&
            a.TaskId == id && a.AttemptId == assignmentId && a.ReleasedAtUtc == null, ct);
        attempt.Status = Data.Entities.AssignmentAttemptStatus.Cancelled;
        attempt.UpdatedAtUtc = DateTimeOffset.UtcNow;
        attempt.ReleasedAtUtc = attempt.UpdatedAtUtc;
        task.ActiveAssignmentId = null;
        var review = task.Status == WorkspaceTaskStatus.NeedsReview ||
            await (from c in db.TaskComments join d in db.TaskPostDetails on c.CommentId equals d.CommentId
                   where c.WorkspaceId == ws && c.TaskId == id && d.Deliverable select c.Id).AnyAsync(ct);
        task.Status = review ? WorkspaceTaskStatus.NeedsReview : WorkspaceTaskStatus.Ready;
        await RecordActionAsync(db, task, actor!, TaskEventType.TaskUpdated,
            "assignment_withdrawn", assignmentId, ct);
        await tx.CommitAsync(ct);
        return (await _store.GetTaskAsync(ws, id, ct))!;
    }

    // Stop is two-phase: send cancellation to the exact owners outside the write lock, then
    // recheck every binding under CAS. A cancellation request is never a terminal receipt.
    public Task<WorkspaceTask> StopAsync(string ws, string id, int version, string? actor, CancellationToken ct)
        => StopCoreAsync(ws, id, version, actor, null, ct);

    internal Task<WorkspaceTask> PauseForCostAsync(WorkspaceTaskEntity task, string message, CancellationToken ct)
        => StopCoreAsync(task.WorkspaceId, task.TaskId, task.Version, "system", message, ct);

    private async Task<WorkspaceTask> StopCoreAsync(string ws, string id, int version, string? actor, string? budget, CancellationToken ct)
    {
        RequireActor(id, actor);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var task = await LoadCurrentAsync(db, ws, id, version, ct);
        var before = await TaskConclusionGate.ReadAsync(db, task, ct);
        if (!before.Busy)
            throw TaskConclusionGate.Conflict(id, "没有需要停止的执行，请刷新任务。");

        var activeGoals = await db.TaskGoalBindings.Where(b => b.WorkspaceId == ws && b.TaskId == id && b.Status == "active")
            .Select(b => b.GoalRunId).ToListAsync(ct);
        foreach (var goalId in activeGoals)
        {
            var current = await db.GoalRuns.AsNoTracking().SingleOrDefaultAsync(g => g.GoalRunId == goalId && g.WorkspaceId == ws, ct);
            if (goals == null || current == null)
                throw TaskConclusionGate.Conflict(id, "无法核实目标运行，请刷新后重试。");
            if (GoalStateMachine.IsTerminal(current.Status)) continue;
            var (changed, _) = await goals.TryMutateAsync(goalId, current.AggregateVersion, g =>
            {
                if (!GoalStateMachine.CanTransition(g.Status, GoalPhase.Cancelled)) return false;
                g.Status = GoalPhase.Cancelled;
                g.StatusReason = "task_execution_stopped";
                g.ActivationEpoch++;
                g.TerminalAtUtc = DateTimeOffset.UtcNow;
                return true;
            }, new GoalRunStore.GoalEventAppend(GoalEventTypes.Cancelled, new { actor, taskId = id }),
                Guid.NewGuid().ToString("N"), ct);
            if (changed == null) throw TaskConclusionGate.Conflict(id, "执行已变化，请刷新后重试。");
        }

        var commands = await TaskConclusionGate.LiveCommands(db, ws, id).AsNoTracking().ToListAsync(ct);
        foreach (var command in commands)
        {
            if (controls == null) throw TaskConclusionGate.Conflict(id, "执行控制暂不可用，请重试。");
            await controls.SubmitAsync(new ExecutionControlCommand(command.SessionId, command.TurnId,
                ControlMessageKind.CancelRequested, "task_execution_stopped", actor, 1000), ct);
        }
        foreach (var run in before.Runs.Where(TaskConclusionGate.NeedsStop))
        {
            if (pipelines == null) throw TaskConclusionGate.Conflict(id, "工作流控制暂不可用，请重试。");
            try { await pipelines.CancelRunAsync(run.RunId, actor!, ct); }
            catch (InvalidOperationException ex) { throw TaskConclusionGate.Conflict(id, ex.Message); }
        }

        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        task = await LoadCurrentAsync(db, ws, id, version, ct);
        var now = DateTimeOffset.UtcNow;
        foreach (var binding in await db.TaskGoalBindings.Where(b => b.WorkspaceId == ws && b.TaskId == id && b.Status == "active").ToListAsync(ct))
        {
            if (!activeGoals.Contains(binding.GoalRunId))
                throw TaskConclusionGate.Conflict(id, "目标运行已变化，请刷新后重试。");
            binding.Status = "terminal";
            binding.ReleasedAtUtc = now;
        }
        await db.SaveChangesAsync(ct);
        var after = await TaskConclusionGate.ReadAsync(db, task, ct);
        if (after.Executing || after.Runs.Any(TaskConclusionGate.NeedsStop))
            throw TaskConclusionGate.Conflict(id, "仍有执行在运行，暂时无法确认退出。请稍后重试停止执行。");

        var attempts = await db.TaskAssignmentAttempts.Where(a => a.WorkspaceId == ws && a.TaskId == id &&
            a.ReleasedAtUtc == null).ToListAsync(ct);
        foreach (var attempt in attempts)
        {
            attempt.Status = Data.Entities.AssignmentAttemptStatus.Cancelled;
            attempt.UpdatedAtUtc = now;
            attempt.ReleasedAtUtc = now;
        }
        await db.TaskDispatchOutbox.Where(o => o.WorkspaceId == ws && o.TaskId == id &&
            (o.Status == TaskDispatchOutboxStatuses.Pending || o.Status == TaskDispatchOutboxStatuses.Failed))
            .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, TaskDispatchOutboxStatuses.Dead), ct);
        await db.MessageDeliveries.Where(d => d.WorkspaceId == ws && (d.Status == "queued" || d.Status == "retrying") &&
            db.TaskExecutionBindings.Any(b => b.TaskId == id && b.DeliveryId == d.DeliveryId))
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.Status, "cancelled"), ct);
        foreach (var r in await db.AgentExecutionReservations.Where(r => r.WorkspaceId == ws && r.TaskId == id && r.Status == "active").ToListAsync(ct))
        {
            r.Status = "released";
            r.ReleasedAtUtc = r.UpdatedAtUtc = now;
            r.ReleaseReason = "task_execution_stopped";
        }
        // Explicit stop commits a blocked card. A later resume must dispatch a
        // fresh run, never re-enter the stopped run with a reclaimed identity.
        if (task.DispatchPolicyTemplateId != null)
        {
            var running = (await StageStorage.Stages(db, ws, id, ct))
                .SingleOrDefault(s => s.Status == "running" && s.TaskBound);
            if (running != null)
            {
                var owner = await db.Database.SqlQuery<string>(
                    $"SELECT actor Value FROM task_stages WHERE id={running.StageId}").SingleAsync(ct);
                var ready = new TaskStage(running.StageId, id, running.TemplateId, running.Config, "ready",
                    running.Round, running.Version + 1, LastRollbackReason: running.LastRollbackReason);
                var checks = await StageStorage.Checks(db, running.StageId, ct);
                await StageStorage.Save(db, ws, ready, owner, checks.Select(c => c with
                    { Checked = false, CheckedBy = null, CheckedAtUtc = null, Evidence = null }).ToArray(), ct);
            }
        }
        task.ActiveAssignmentId = null;
        var ended = TaskStateMachine.IsHistoryOnly(task.Status) || task.Status == WorkspaceTaskStatus.Completed;
        if (!ended)
        {
            task.Status = WorkspaceTaskStatus.Blocked;
            task.BlockerKind = budget == null ? "execution_stopped" : TaskCostGuard.Blocker;
            task.BlockerReason = budget ?? "执行已停止，请决定重新启动或关闭任务。";
            if (budget != null) task.AutoDispatchEnabled = false;
        }
        await RecordActionAsync(db, task, actor!, ended ? TaskEventType.TaskUpdated : TaskEventType.TaskBlocked,
            budget == null ? "execution_stopped" : TaskCostGuard.Blocker, null, ct);
        await tx.CommitAsync(ct);
        if (availability != null)
        {
            foreach (var agent in attempts.Select(a => a.AgentId).Distinct())
            {
                try { await availability.RebuildAsync(ws, agent, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning(ex, "Failed to refresh availability after stopping task {TaskId}", id);
                }
            }
        }
        return (await _store.GetTaskAsync(ws, id, ct))!;
    }
}
