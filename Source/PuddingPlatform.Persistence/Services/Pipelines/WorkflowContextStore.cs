using Microsoft.EntityFrameworkCore;
using PuddingCode.Models;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Pipelines;

internal static class WorkflowContextStore
{
    internal static Task<WorkspaceTaskStatus?> ReadStatusAsync(
        PlatformDbContext db, string workspaceId, string taskId, CancellationToken ct)
        => db.WorkspaceTasks.Where(t => t.WorkspaceId == workspaceId && t.TaskId == taskId)
            .Select(t => (WorkspaceTaskStatus?)t.Status).SingleOrDefaultAsync(ct);

    internal static Task<int> ReadVersionAsync(
        PlatformDbContext db, WorkflowDispatch d, CancellationToken ct)
        => db.WorkspaceTasks.Where(t => t.WorkspaceId == d.Workspace && t.TaskId == d.Task)
                    .Select(t => t.Version).SingleAsync(ct);

    internal static Task<string?> ActiveTurnAsync(
        PlatformDbContext db, WorkflowDispatch d, CancellationToken ct)
        => db.ChatExecutionCommands.Where(c => c.WorkspaceId == d.Workspace &&
                c.SessionId == d.Session && c.ClientRequestId == d.Operation && c.TerminalSequence == null)
                .Select(c => c.TurnId).SingleOrDefaultAsync(ct);

    internal static Task<ExecutionBudgetReservationEntity?> FindReservationAsync(
        PlatformDbContext db, WorkflowDispatch d, CancellationToken ct)
        => db.ExecutionBudgetReservations.AsNoTracking().SingleOrDefaultAsync(r => r.OperationId == d.Operation, ct);

    internal static Task<int> MarkDeadAsync(
        PlatformDbContext db, WorkflowDispatch d, string endpoint, string code, CancellationToken ct)
        => db.MessageDeliveries.Where(x => x.WorkspaceId == d.Workspace && x.MessageId == d.Operation &&
                x.TargetKind == endpoint && x.TargetId == d.Receiver && x.Status == "delivering")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "dead_letter").SetProperty(x => x.LeaseUntil, (long?)null)
                    .SetProperty(x => x.LastError, code), ct);

    internal static Task<MessageDeliveryEntity> ReadDeliveryAsync(
        PlatformDbContext db, WorkflowDispatch d, string endpoint, CancellationToken ct)
        => db.MessageDeliveries.SingleAsync(x => x.WorkspaceId == d.Workspace &&
                x.MessageId == d.Operation && x.TargetKind == endpoint &&
                x.TargetId == d.Receiver && x.RoomId == d.Run, ct);

    internal static Task<ChatExecutionCommandEntity?> FindCommandAsync(
        PlatformDbContext db, WorkflowDispatch d, CancellationToken ct)
        => db.ChatExecutionCommands.AsNoTracking().SingleOrDefaultAsync(c =>
            c.WorkspaceId == d.Workspace && c.ClientRequestId == d.Operation && c.SessionId == d.Session &&
            c.AgentInstanceId == d.Receiver && c.WorkflowNodeJson != null, ct);

    internal static Task<MessageDeliveryEntity?> FindDeadDeliveryAsync(
        PlatformDbContext db, WorkflowDispatch d, string endpoint, CancellationToken ct)
        => db.MessageDeliveries.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == d.Workspace &&
                x.MessageId == d.Operation && x.RoomId == d.Run &&
                x.TargetId == d.Receiver && x.TargetKind == endpoint && x.Status == MessageDeliveryStatuses.DeadLetter, ct);

    internal static Task<ExecutionBudgetReservationEntity> ReadReservationAsync(
        PlatformDbContext db, WorkflowDispatch d, CancellationToken ct)
        => db.ExecutionBudgetReservations.AsNoTracking().SingleAsync(r => r.OperationId == d.Operation, ct);

    internal static async Task<(ConversationEventEntity Terminal, ConversationEventEntity? Report)> ReadTerminalAsync(
        PlatformDbContext db, WorkflowDispatch d, ChatExecutionCommandEntity command, long end, CancellationToken ct)
    {
        var events = db.ConversationEvents.AsNoTracking().Where(e => e.WorkspaceId == d.Workspace &&
            e.ConversationId == d.Session && e.CommandId == command.CommandId && e.TurnId == command.TurnId);
        var terminal = await events.SingleAsync(e => e.Sequence == end, ct);
        var report = await events.SingleOrDefaultAsync(e => e.RunId == terminal.RunId &&
            e.Type == WorkflowNodeInvocation.ResultEvent && e.Sequence < end, ct);
        return (terminal, report);
    }

    internal static Task<WorkspaceTaskEntity> ReadTaskAsync(
        PlatformDbContext db, string workspace, string? id, CancellationToken ct)
        => db.WorkspaceTasks.SingleAsync(t => t.WorkspaceId == workspace && t.TaskId == id, ct);

    internal static async Task<WorkspaceTaskEntity> ReloadTaskAsync(
        PlatformDbContext db, string workspace, string id, CancellationToken ct)
    {
        var task = await ReadTaskAsync(db, workspace, id, ct);
        await db.Entry(task).ReloadAsync(ct);
        return task;
    }
}
