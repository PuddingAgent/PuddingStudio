using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Models;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.Tasks;
using System.Text.Json;
using static PuddingPlatform.Services.Pipelines.MessageFabricNodeAdapter;

namespace PuddingPlatform.Services.Pipelines;

internal static class PipelineReceipts
{
    // Only readers of platform-owned rows call this method, never the public event API.
    internal static async Task<bool> ReceiveAsync(PlatformDbContext db, WorkflowDispatch d, string source,
        string kind, string id, string cause, long at, CancellationToken ct, string disposition = "received")
        => await WorkflowReceiptStore.InsertReceiptAsync(db, id, cause, at, disposition, d, source, kind, ct) == 1;

    internal static async Task AcknowledgeAsync(PlatformDbContext db, WorkflowDispatch d, string command,
        long now, CancellationToken ct)
    {
        if (d.Mode == Persistent)
        {
            var delivery = await WorkflowContextStore.ReadDeliveryAsync(db, d, WorkflowEndpoint, ct);
            if (delivery.Status != MessageDeliveryStatuses.Delivered)
            {
                if (delivery.Status != MessageDeliveryStatuses.Delivering || delivery.ClaimedByExecutionId != d.Operation)
                    throw new GateIssue("workflow_delivery_revoked");
                delivery.Status = MessageDeliveryStatuses.Delivered;
                delivery.AckAt = delivery.UpdatedAt = now;
                delivery.LeaseUntil = null;
                await db.SaveChangesAsync(ct);
            }
            await ReceiveAsync(db, d, "fabric", "message.delivered", "ack-" + command, d.Operation,
                delivery.AckAt ?? now, ct);
        }
        await WorkflowReceiptStore.AcknowledgeDispatchAsync(db, command, d, ct);
    }

    // The canonical journal records terminal_sequence and completed_at in the same SQLite
    // transaction. Always read that row under the timer's writer lock, including after restart.
    internal static async Task<string?> ProbeAsync(PlatformDbContext db, WorkflowDispatch d, long now, CancellationToken ct)
    {
        var command = await WorkflowContextStore.FindCommandAsync(db, d, ct);
        if (command != null)
        {
            var invocation = JsonSerializer.Deserialize<WorkflowNodeInvocation>(command.WorkflowNodeJson!)!;
            var request = invocation.Request;
            if (invocation.OperationId != d.Operation || request.TaskId != d.Task || request.WorkspaceId != d.Workspace ||
                request.RunId != d.Run || request.Node.NodeId != d.Node || request.Attempt != d.Generation ||
                request.ExecutorMode != d.Mode || request.SubSessionId != d.Session || request.Node.TargetAgentId != d.Receiver ||
                d.Command != null && command.CommandId != d.Command)
                throw new GateIssue("workflow_receipt_mismatch");
            if (d.Command == null) await AcknowledgeAsync(db, d, command.CommandId, now, ct);
            if (command.TerminalSequence is { } end && command.CompletedAt is { } accepted)
            {
                var (terminal, report) = await WorkflowContextStore.ReadTerminalAsync(db, d, command, end, ct);
                if (report == null || command.WorkflowStartedRunId == null || command.WorkflowStartedRunId != terminal.RunId)
                    throw new GateIssue("workflow_result_missing");
                var turn = JsonSerializer.Deserialize<PipelineNodeAgentTurnResult>(report.Payload)!;
                if (terminal.Type == ConversationEventTypes.TurnCancelled ||
                    turn.Succeeded != (terminal.Type == ConversationEventTypes.TurnCompleted))
                    throw new GateIssue("workflow_terminal_mismatch");
                var timely = accepted <= d.Due;
                if (d.Mode == Persistent)
                {
                    // Only the authenticated terminal projects a reply. No executable return
                    // delivery: the reply and result are observations of the same operation.
                    var replyId = "reply-" + d.Operation;
                    await new MessageFabricStore(db).PersistRouteAsync(d.Workspace, new()
                    {
                        MessageId = replyId, Deliveries = [], RoomMessage = new()
                        {
                            MessageId = replyId, RoomId = d.Run, ReplyToMessageId = d.Operation, ConversationId = d.Session,
                            From = new() { Kind = WorkflowEndpoint, Id = d.Receiver, WorkspaceId = d.Workspace },
                            CorrelationId = d.Run, CausationId = terminal.EventId, CreatedAt = accepted,
                            Visibility = MessageVisibilities.Private, Audience = MessageAudiences.Direct, Content = turn.Reply
                        }
                    }, ct);
                    await ReceiveAsync(db, d, "fabric", "message.replied", replyId, d.Operation,
                        accepted, ct, timely ? "received" : "late");
                }
                if (await ReceiveAsync(db, d, "turn", report.Type, report.EventId, command.CommandId,
                    accepted, ct, timely ? "accepted" : "late") && timely)
                {
                    await WorkflowReceiptStore.RecordTurnAsync(db, accepted, d, Signature, GateJson.Serialize(turn), ct);
                    return "accepted";
                }
            }
        }

        if (d.Mode == Persistent)
        {
            var dead = await WorkflowContextStore.FindDeadDeliveryAsync(db, d, WorkflowEndpoint, ct);
            if (dead != null)
            {
                await ReceiveAsync(db, d, "fabric", "message.dead_letter", "dead-" + d.Operation, d.Operation, dead.UpdatedAt, ct);
                return "message.dead_letter";
            }
        }
        if (now > d.Due)
        {
            await ReceiveAsync(db, d, "clock", "timer.timeout", "due-" + d.Generation, d.Operation, now, ct);
            return "timer.timeout";
        }
        return command == null && d.Command == null ? "publish" : null;
    }

    // Gate pass, handoff and task settlement share the HG-3 transaction. Only the activity
    // projection can lag. Write the projection marker in the transaction that appends it.
    internal static async Task RecordGateAsync(PlatformDbContext db, TaskGateLease lease, WorkflowWait wait,
        string outcome, long now, CancellationToken ct)
    {
        var d = await PipelineOutbox.FindDispatchAsync(db, lease.Id, ct);
        if (d == null)
        {
            if (await WorkflowReceiptStore.IsRelayRun(db, wait, WorkflowLaunchWrites.RelayRevision).AnyAsync(ct)) throw new GateIssue("workflow_review_missing");
            return;
        }
        if (d.Mode != Reviewer || d.State != "review" || d.Run != wait.RunId || d.Node != wait.NodeId ||
            d.Workspace != lease.Workspace || d.Task != lease.TaskId || d.Generation != wait.Attempt ||
            !await ReceiveAsync(db, d, "gate", "gate.result", lease.JobId, lease.Id, now, ct))
            throw new GateIssue("workflow_review_stale");
        await WorkflowReceiptStore.RecordGateAsync(db, wait, now, outcome, Signature, lease.Id, ct);
    }

    internal static async Task ProjectAsync(PlatformDbContext db, CancellationToken ct)
    {
        var ids = await WorkflowReceiptStore.Unprojected(db).ToListAsync(ct);
        foreach (var id in ids)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (await WorkflowReceiptStore.MarkProjectedAsync(db, now, id, ct) != 1) continue;
            var d = (await PipelineOutbox.FindDispatchAsync(db, id, ct))!;
            await TaskPipelineStore.AppendEventInternalAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), d.Run,
                "pipeline.gate.projected", d.Node, "workflow", $"{id}:{d.Result}", now, ct);
            await tx.CommitAsync(ct);
        }
    }
}
