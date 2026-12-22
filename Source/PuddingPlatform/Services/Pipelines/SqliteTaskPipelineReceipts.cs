using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PuddingCode.Models;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.Tasks;
using static PuddingPlatform.Services.Pipelines.MessageFabricNodeAdapter;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    // Only readers of platform-owned rows call this method, never the public event API.
    private static async Task<bool> ReceiveAsync(PlatformDbContext db, WorkflowDispatch d, string source,
        string kind, string id, string cause, long at, CancellationToken ct, string disposition = "received")
        => await db.Database.ExecuteSqlAsync($"""
            INSERT OR IGNORE INTO workflow_receipts(operation,source,event,kind,causation,accepted,disposition)
            SELECT s.operation,s.source,{id},s.kind,{cause},{at},{disposition} FROM workflow_subscriptions s
            JOIN workflow_dispatches w USING(operation)
            WHERE s.operation={d.Operation} AND s.source={source} AND s.kind={kind}
              AND w.workspace={d.Workspace} AND w.task={d.Task} AND w.run={d.Run} AND w.node={d.Node}
              AND w.generation={d.Generation} AND w.receiver={d.Receiver} AND w.session={d.Session}
            """, ct) == 1;

    private static async Task AcknowledgeAsync(PlatformDbContext db, WorkflowDispatch d, string command,
        long now, CancellationToken ct)
    {
        if (d.Mode == Persistent)
        {
            var delivery = await db.MessageDeliveries.SingleAsync(x => x.WorkspaceId == d.Workspace &&
                x.MessageId == d.Operation && x.TargetKind == WorkflowEndpoint &&
                x.TargetId == d.Receiver && x.RoomId == d.Run, ct);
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
        await db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET state='sent',command={command} WHERE operation={d.Operation}
            """, ct);
    }

    // The canonical journal records terminal_sequence and completed_at in the same SQLite
    // transaction. Always read that row under the timer's writer lock, including after restart.
    private static async Task<string?> ProbeAsync(PlatformDbContext db, WorkflowDispatch d, long now, CancellationToken ct)
    {
        var command = await db.ChatExecutionCommands.AsNoTracking().SingleOrDefaultAsync(c =>
            c.WorkspaceId == d.Workspace && c.ClientRequestId == d.Operation && c.SessionId == d.Session &&
            c.AgentInstanceId == d.Receiver && c.WorkflowNodeJson != null, ct);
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
                var events = db.ConversationEvents.AsNoTracking().Where(e => e.WorkspaceId == d.Workspace &&
                    e.ConversationId == d.Session && e.CommandId == command.CommandId && e.TurnId == command.TurnId);
                var terminal = await events.SingleAsync(e => e.Sequence == end, ct);
                var report = await events.SingleOrDefaultAsync(e => e.RunId == terminal.RunId &&
                    e.Type == WorkflowNodeInvocation.ResultEvent && e.Sequence < end, ct);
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
                    await db.Database.ExecuteSqlAsync($"""
                        UPDATE workflow_dispatches SET state=CASE WHEN mode={Signature} THEN 'signing' ELSE 'accepted' END,executing=0,accepted={accepted},result={GateJson.Serialize(turn)}
                        WHERE operation={d.Operation} AND state IN ('sent','signing') AND due>={accepted}
                        """, ct);
                    return "accepted";
                }
            }
        }

        if (d.Mode == Persistent)
        {
            var dead = await db.MessageDeliveries.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == d.Workspace &&
                x.MessageId == d.Operation && x.RoomId == d.Run &&
                x.TargetId == d.Receiver && x.TargetKind == WorkflowEndpoint && x.Status == MessageDeliveryStatuses.DeadLetter, ct);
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
    private static async Task RecordGateAsync(PlatformDbContext db, TaskGateLease lease, WorkflowWait wait,
        string outcome, long now, CancellationToken ct)
    {
        var d = await FindDispatchAsync(db, lease.Id, ct);
        if (d == null)
        {
            if (await db.Database.SqlQuery<int>($"""
                SELECT 1 Value FROM pipeline_runs WHERE run_id={wait.RunId} AND revision_id={RelayRevision}
                """).AnyAsync(ct)) throw new GateIssue("workflow_review_missing");
            return;
        }
        if (d.Mode != Reviewer || d.State != "review" || d.Run != wait.RunId || d.Node != wait.NodeId ||
            d.Workspace != lease.Workspace || d.Task != lease.TaskId || d.Generation != wait.Attempt ||
            !await ReceiveAsync(db, d, "gate", "gate.result", lease.JobId, lease.Id, now, ct))
            throw new GateIssue("workflow_review_stale");
        await db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET state='failed',request=NULL,executing=0
                WHERE run={wait.RunId} AND node={wait.NodeId} AND generation={wait.Attempt} AND state='signing';
            DELETE FROM workflow_subscriptions WHERE operation IN (SELECT operation FROM workflow_dispatches
                WHERE run={wait.RunId} AND generation={wait.Attempt} AND mode={Signature});
            UPDATE workflow_dispatches SET state='applied',accepted={now},result={outcome} WHERE operation={lease.Id};
            DELETE FROM workflow_subscriptions WHERE operation={lease.Id};
            INSERT INTO workflow_projections(operation,run,outcome) VALUES({lease.Id},{wait.RunId},{outcome})
            """, ct);
    }

    private static async Task ProjectAsync(PlatformDbContext db, CancellationToken ct)
    {
        var ids = await db.Database.SqlQueryRaw<string>(
            "SELECT operation Value FROM workflow_projections WHERE projected IS NULL LIMIT 64").ToListAsync(ct);
        foreach (var id in ids)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (await db.Database.ExecuteSqlAsync($"""
                UPDATE workflow_projections SET projected={now} WHERE operation={id} AND projected IS NULL
                """, ct) != 1) continue;
            var d = (await FindDispatchAsync(db, id, ct))!;
            await AppendEventInternalAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), d.Run,
                "pipeline.gate.projected", d.Node, "workflow", $"{id}:{d.Result}", now, ct);
            await tx.CommitAsync(ct);
        }
    }
}
