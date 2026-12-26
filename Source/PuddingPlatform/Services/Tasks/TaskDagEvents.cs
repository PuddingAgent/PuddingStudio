using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;

namespace PuddingPlatform.Services.Tasks;

/// <summary>Write the replayable watch cursor and the domain event under the caller's transaction.</summary>
internal static class TaskDagEvents
{
    internal static async Task EmitAsync(PlatformDbContext db, string ws, string id, string name, CancellationToken ct,
        bool joined = false)
    {
        var sequence = await db.TaskEvents.Where(e => e.TaskId == id).MaxAsync(e => (long?)e.Sequence, ct) ?? 0;
        var evt = new TaskEventEntity
        {
            WorkspaceId = ws, TaskId = id, Sequence = sequence + 1, EventId = StageStorage.Id(),
            EventType = TaskEventType.TaskUpdated, DecisionCode = name, CreatedAtUtc = DateTimeOffset.UtcNow
        };
        db.TaskEvents.Add(evt);
        await DomainEventOutboxWriter.AppendAsync(db, new("dag:" + evt.EventId, ws, name, $"task/{id}/dag",
            "system", "task-dag", id, new(), evt.CreatedAtUtc, Fields: new() { ["allJoined"] = joined }), ct);
        await db.SaveChangesAsync(ct);
    }

    internal static async Task OnTerminalAsync(PlatformDbContext db, WorkspaceTaskEntity card, CancellationToken ct)
    {
        var ws = card.WorkspaceId;
        if (await db.TaskDependencies.AnyAsync(d => d.WorkspaceId == ws && d.PredecessorTaskId == card.TaskId, ct))
            await EmitAsync(db, ws, card.TaskId, "task.dag.frontier_changed", ct);

        if (card.ParentTaskId is not { } parent ||
            card.Status is not (WorkspaceTaskStatus.Completed or WorkspaceTaskStatus.Cancelled)) return;
        var children = await db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws && t.ParentTaskId == parent)
            .Select(t => new { t.TaskId, t.Status }).ToArrayAsync(ct);
        var verified = await TaskDependencyStore.VerifiedArchivesAsync(db, ws, children.Where(t =>
            t.Status == WorkspaceTaskStatus.Archived).Select(t => t.TaskId).ToArray(), ct);
        var graph = TaskDagAnalyzer.Analyze(children.Select(t =>
            new TaskDagNode(t.TaskId, t.Status, parent, VerifiedArchive: verified.Contains(t.TaskId))), [], parent);
        if (!graph.ForkJoin.AllJoined) return;
        var row = await db.WorkspaceTasks.SingleOrDefaultAsync(t => t.WorkspaceId == ws && t.TaskId == parent, ct);
        if (row == null || TaskStateMachine.IsTerminal(row.Status)) return;
        if (row.Status == WorkspaceTaskStatus.Backlog)
        {
            row.Status = WorkspaceTaskStatus.Ready;
            row.Version++;
            row.UpdatedAtUtc = DateTimeOffset.UtcNow;
        }
        await EmitAsync(db, ws, parent, "task.dag.frontier_changed", ct, joined: true);
    }
}
