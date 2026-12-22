using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Pipelines;
using PuddingPlatform.Data;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.Pipelines;

internal sealed record WorkflowDispatch(string Operation, string Workspace, string Task, string Run, string Node,
    int Generation, string Mode, string Receiver, string Session, long Due, string State, string Policy,
    long Version, string? Request, string? Command, string? Result, long? Accepted, string? Error, long Created);

/// <summary>The host chooses the executor. Neither a trigger payload nor a reply can supply a grant.</summary>
public sealed partial class MessageFabricNodeAdapter(IServiceScopeFactory scopes, IWorkspaceAgentQueryService agents,
    IWorkflowNodeTurnQueue queue)
{
    internal const string Persistent = "persistent", Writer = "perWorkflow", Reviewer = "perRequest", Signature = "crewVerifier";
    // Dedicated Fabric inbox: ordinary chat polling and batching cannot take this delivery.
    internal const string WorkflowEndpoint = "workflow.agent";

    internal static string[] RequireGrant(TaskGateOptions options, TaskGatePolicy policy, string mode)
    {
        var relay = policy.Workflow!.Relay!;
        (string id, string[] required) = mode switch
        {
            Persistent => (relay.PlannerId, new string[] { "plan" }),
            Writer => (policy.AuthorId, ["file_read", "list_dir", "file_patch", "file_write"]),
            Reviewer or Signature => (policy.ReviewerAgentId, ["review"]),
            _ => throw new GateIssue("workflow_unknown_executor")
        };
        var effective = required.Intersect(options.WorkflowCapabilities ?? []).Intersect(relay.TaskCapabilities)
            .Intersect(relay.ExecutorCapabilities.GetValueOrDefault(id) ?? []).ToArray();
        if (effective.Length != required.Length)
            throw new GateIssue($"workflow_missing_capability:{id}:{string.Join(",", required.Except(effective))}");
        return effective;
    }

    internal static async Task RegisterAsync(PlatformDbContext db, TaskGatePolicy policy, string run,
        string node, int generation, string mode, string receiver, string session, string operation,
        long due, string? request, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var state = mode switch { Reviewer => "review", Signature => "signing", _ => "queued" };
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO workflow_dispatches(operation,workspace,task,run,node,generation,mode,receiver,
                session,due,state,policy,version,request,created)
            SELECT {operation},workspace_id,task_id,{run},{node},{generation},{mode},{receiver},
                {session},{due},{state},{policy.Hash},version,{request},{now}
            FROM workspace_tasks WHERE workspace_id={policy.WorkspaceId} AND task_id={policy.TaskId};
            INSERT INTO workflow_subscriptions VALUES({operation},'task','task.updated');
            """, ct);
        if (mode == Reviewer)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO workflow_subscriptions VALUES({operation},'gate','gate.result')
                """, ct);
            return;
        }
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO workflow_subscriptions VALUES
                ({operation},'clock','timer.timeout'),({operation},'turn','workflow.node.result')
            """, ct);
        if (mode == Persistent)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO workflow_subscriptions VALUES
                    ({operation},'fabric','message.delivered'),({operation},'fabric','message.replied'),
                    ({operation},'fabric','message.dead_letter')
                """, ct);
    }

    internal async Task<string> PublishAsync(PlatformDbContext db, WorkflowDispatch d, TaskGatePolicy policy,
        CancellationToken ct)
    {
        var request = GateJson.Read<PipelineNodeAgentTurnRequest>(d.Request!);
        var relay = policy.Workflow!.Relay!;
        WorkflowNodeInvocation invocation = new(request, relay.WriterProvider, relay.WriterModel, "workflow.writer");
        if (d.Operation != invocation.OperationId || request.TaskId != d.Task || request.ExecutorMode != d.Mode ||
            request.Node.TargetAgentId != d.Receiver || request.SubSessionId != d.Session)
            throw new GateIssue("workflow_dispatch_mismatch");

        if (d.Mode == Persistent)
        {
            var matches = (await agents.ListAgentsAsync(d.Workspace, ct)).Where(a => a.AgentId == d.Receiver).ToArray();
            if (matches.Length != 1 || !matches[0].IsEnabled || matches[0].IsFrozen || d.Receiver != relay.PlannerId)
                throw new GateIssue("workflow_planner_unavailable");
            using var scope = scopes.CreateScope();
            var profile = await scope.ServiceProvider.GetRequiredService<IAgentRuntimeProfileResolver>()
                .ResolveAsync(d.Workspace, d.Receiver, ct);
            if (profile.WorkspaceId != d.Workspace || profile.AgentId != d.Receiver)
                throw new GateIssue("workflow_planner_unavailable");
            if (profile.UsesCli)
                invocation = CliInvocation(scope.ServiceProvider, request, null);
            else if (
                profile.LlmConfig == null || string.IsNullOrWhiteSpace(profile.PreferredProviderId) ||
                string.IsNullOrWhiteSpace(profile.PreferredModelId))
                throw new GateIssue("workflow_planner_api_route_required");
            else invocation = new(request, profile.PreferredProviderId, profile.PreferredModelId, "workflow.fabric");
            await RouteAsync(db, d, request.Prompt, ct);
        }
        else if (request.Node.ExecutorPool != null)
            invocation = await BindCrewAsync(scopes, db, request, ct);
        // Idempotent by operation, even if power is lost before the command ID is saved.
        return await queue.EnqueueAsync(invocation, ct);
    }

    internal static Task<bool> HasReviewGrantAsync(PlatformDbContext db, TaskGateLease lease, TaskGatePolicy policy,
        CancellationToken ct) => db.Database.SqlQuery<int>($"""
            SELECT 1 Value FROM workflow_dispatches d JOIN workflow_subscriptions s USING(operation)
            JOIN pipeline_verification_waits w ON w.wait_id=d.operation AND w.run_id=d.run
              AND w.node_id=d.node AND w.attempt=d.generation
            JOIN pipeline_runs r ON r.run_id=w.run_id
            WHERE d.operation={lease.Id} AND d.mode='perRequest' AND d.state='review' AND d.policy={policy.Hash}
              AND d.workspace={lease.Workspace} AND d.task={lease.TaskId} AND d.receiver={policy.ReviewerAgentId}
              AND d.due>{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} AND s.source='gate' AND s.kind='gate.result'
              AND r.status={(int)TaskPipelineRunStatus.Active}
            """).AnyAsync(ct);

    private static async Task RouteAsync(PlatformDbContext db, WorkflowDispatch d, string content, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var route = await new MessageRouter().RouteAsync(new()
        {
            RoomId = d.Run, MessageId = d.Operation, ConversationId = d.Session, CorrelationId = d.Run,
            CausationId = d.Task, From = new() { Kind = "workflow", Id = d.Run, WorkspaceId = d.Workspace },
            To = [new() { Kind = WorkflowEndpoint, Id = d.Receiver, WorkspaceId = d.Workspace }],
            Audience = MessageAudiences.Direct, Visibility = MessageVisibilities.Private, Content = content, CreatedAt = d.Created
        }, [], ct);
        var deliveryId = route.Deliveries.Single().DeliveryId;
        await new MessageFabricStore(db).PersistRouteAsync(d.Workspace, route, ct);
        if (!await db.RoomMessages.AnyAsync(m => m.MessageId == d.Operation && m.WorkspaceId == d.Workspace &&
            m.ConversationId == d.Session && m.FromKind == "workflow" && m.FromId == d.Run && m.Content == content, ct))
            throw new GateIssue("workflow_fabric_collision");
        var item = await db.MessageDeliveries.SingleOrDefaultAsync(x => x.WorkspaceId == d.Workspace &&
            x.TargetId == d.Receiver && x.TargetKind == WorkflowEndpoint && x.DeliveryId == deliveryId &&
            x.RoomId == d.Run && x.MessageId == d.Operation, ct);
        if (item == null || item.Status is not (MessageDeliveryStatuses.Queued or MessageDeliveryStatuses.Delivering))
            throw new GateIssue("workflow_fabric_delivery_invalid");
        item.Status = MessageDeliveryStatuses.Delivering;
        item.AttemptCount = 1;
        item.ClaimedByExecutionId = d.Operation;
        item.LeaseUntil = d.Due;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
