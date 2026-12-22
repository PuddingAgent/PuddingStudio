using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingCode.Platform;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;
using Microsoft.Extensions.Options;

namespace PuddingPlatform.Services.Pipelines;

public sealed class WorkflowNodeTurnQueue(IServiceScopeFactory scopes, IDbContextFactory<PlatformDbContext> databases,
    ICommittedEventSignal signal, IOptionsMonitor<TaskGateOptions>? options = null) : IWorkflowNodeTurnQueue
{
    public async Task<string> EnqueueAsync(WorkflowNodeInvocation invocation, CancellationToken ct)
    {
        var request = invocation.Request;
        var operation = invocation.OperationId;
        var session = request.SubSessionId;
        AcceptanceResult accepted;
        using (var scope = scopes.CreateScope())
        {
            accepted = await scope.ServiceProvider.GetRequiredService<IConversationAcceptanceStore>().AcceptBatchAsync(
                new SubmitTurnRequest
                {
                    ClientRequestId = operation, ClientMessageId = operation + "-input", WorkflowNode = invocation,
                    Recipients = new RecipientRequest { Type = "agent", AgentIds = [request.Node.TargetAgentId ?? "workflow-agent"] },
                    Content = [new ContentPart { Type = "text", Text = request.Prompt }]
                }, request.WorkspaceId, session, request.ActorId, ct);
        }
        return accepted.CommandIds.Single();
    }

    public async Task<PipelineNodeAgentTurnResult> SubmitAsync(WorkflowNodeInvocation invocation, CancellationToken ct)
    {
        var commandId = await EnqueueAsync(invocation, ct);
        var request = invocation.Request;
        var session = request.SubSessionId;
        while (true)
        {
            await using var db = await databases.CreateDbContextAsync(ct);
            var command = await (from c in db.ChatExecutionCommands
                                 join head in db.ConversationHeads on c.SessionId equals head.ConversationId
                                 where c.CommandId == commandId
                                 select new { c.TerminalSequence, head.HeadSequence }).SingleAsync(ct);
            if (command.TerminalSequence is { } end)
            {
                var events = db.ConversationEvents.AsNoTracking().Where(e => e.ConversationId == session &&
                    e.WorkspaceId == request.WorkspaceId && e.CommandId == commandId);
                var terminal = await events.SingleAsync(e => e.Sequence == end, ct);
                var report = await events.Where(e => e.Type == WorkflowNodeInvocation.ResultEvent && e.RunId == terminal.RunId && e.Sequence < end)
                    .Select(e => e.Payload).SingleOrDefaultAsync(ct);
                if (report is not null && terminal.Type != ConversationEventTypes.TurnCancelled)
                {
                    var result = JsonSerializer.Deserialize<PipelineNodeAgentTurnResult>(report);
                    if (result is not null && result.Succeeded == (terminal.Type == ConversationEventTypes.TurnCompleted)) return result;
                }
                using var payload = JsonDocument.Parse(terminal.Payload);
                return new() { Error = payload.RootElement.TryGetProperty("errorMessage", out var error)
                    ? error.GetString() ?? terminal.Type : terminal.Type };
            }
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(5));
            try { await signal.WaitForChangeAsync(session, command.HeadSequence, wait.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    public async Task<bool> TryStartAsync(string commandId, string executionRunId, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        var operation = await db.ChatExecutionCommands.Where(c => c.CommandId == commandId)
            .Select(c => c.ClientRequestId).SingleOrDefaultAsync(ct);
        var dispatch = await db.Database.SqlQuery<Grant>($"""
            SELECT workspace,task,mode,policy,receiver,due FROM workflow_dispatches WHERE operation={operation}
            """).SingleOrDefaultAsync(ct);
        if (dispatch == null) return await StartAsync(db, commandId, executionRunId, ct);
        while (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() <= dispatch.Due)
        {
            var current = options?.CurrentValue;
            var policy = SqliteTaskPipelineService.Policy(current, dispatch.Workspace, dispatch.Task);
            if (policy?.Hash != dispatch.Policy) return false;
            MessageFabricNodeAdapter.RequireGrant(current!, policy, dispatch.Mode);
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                // A reparent, scope edit or parent closure cannot race the start marker.
                if (policy.Workflow?.Relay?.ExecutorPool != null &&
                    dispatch.Mode is MessageFabricNodeAdapter.Writer or MessageFabricNodeAdapter.Signature &&
                    !await MessageFabricNodeAdapter.RevalidateAsync(scopes, db, commandId, ct)) return false;
                if (!await StartAsync(db, commandId, executionRunId, ct)) return false;
                await db.Database.ExecuteSqlAsync($"UPDATE workflow_dispatches SET executing=1 WHERE operation={operation}", ct);
                var busy = (dispatch.Mode == MessageFabricNodeAdapter.Persistent || policy.Workflow?.Relay?.ExecutorPool != null) &&
                    await db.Database.SqlQuery<int>($"""
                        SELECT 1 Value FROM workflow_dispatches WHERE workspace={dispatch.Workspace}
                          AND receiver={dispatch.Receiver} AND operation<>{operation} AND executing=1
                          AND state IN ('queued','sent')
                        """).AnyAsync(ct);
                if (!busy && await SqliteTaskPipelineService.FitsVerifierAsync(db, dispatch.Workspace, current!.PipelineWorkers, ct))
                {
                    await tx.CommitAsync(ct);
                    return true;
                }
            }
            await Task.Delay(300, ct);
        }
        return false;
    }

    private sealed record Grant(string Workspace, string Task, string Mode, string Policy, string Receiver, long Due);

    private static async Task<bool> StartAsync(PlatformDbContext db, string commandId, string executionRunId, CancellationToken ct)
        => await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE chat_execution_commands SET workflow_started_run_id={executionRunId}
            WHERE command_id={commandId} AND status='running'
              AND (json_extract(workflow_node_json,'$.Request.ExecutorMode') IS NULL OR EXISTS(
                SELECT 1 FROM workflow_dispatches d JOIN workspace_tasks t ON t.workspace_id=d.workspace AND t.task_id=d.task
                JOIN task_workflow_links l ON l.workspace_id=t.workspace_id AND l.task_id=t.task_id
                  AND l.delivery_revision=t.delivery_revision AND l.run_id=d.run
                WHERE d.operation=chat_execution_commands.client_request_id AND d.receiver=chat_execution_commands.agent_instance_id
                  AND d.session=chat_execution_commands.session_id AND d.workspace=chat_execution_commands.workspace_id
                  AND t.active_assignment_id IS NULL AND (
                    (d.mode!='crewVerifier' AND t.current_gate_run_id IS NULL AND d.state IN ('queued','sent'))
                    OR (d.mode='crewVerifier' AND d.state='signing' AND EXISTS(
                      SELECT 1 FROM pipeline_verification_waits w JOIN gate_runs g ON g.gate_run_id=w.wait_id
                      WHERE w.wait_id=t.current_gate_run_id AND w.run_id=d.run AND w.node_id=d.node
                        AND w.attempt=d.generation AND g.status IN ('running','review','queued')
                        AND d.session='sign-'||w.wait_id)))
                  AND t.status IN ({(int)WorkspaceTaskStatus.Ready},{(int)WorkspaceTaskStatus.NeedsReview})
                  AND d.generation=json_extract(workflow_node_json,'$.Request.Attempt')
                  AND d.run=json_extract(workflow_node_json,'$.Request.RunId')
                  AND d.node=json_extract(workflow_node_json,'$.Request.Node.NodeId')
                  AND d.mode=json_extract(workflow_node_json,'$.Request.ExecutorMode')
                  AND (d.mode!='persistent' OR EXISTS (SELECT 1 FROM message_deliveries m
                    WHERE m.message_id=d.operation AND m.target_kind='workflow.agent' AND m.target_id=d.receiver
                      AND m.workspace_id=d.workspace AND m.status IN ('delivering','delivered')))
                  AND d.due>={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}))
              AND EXISTS (SELECT 1 FROM execution_runs x WHERE x.command_id={commandId} AND x.run_id={executionRunId}
                AND x.status='running' AND x.lease_until>={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}
                AND x.attempt=chat_execution_commands.attempt_count)
              AND workflow_started_run_id IS NULL AND EXISTS (
                SELECT 1 FROM pipeline_runs r JOIN pipeline_node_runs n ON n.run_id=r.run_id
                WHERE r.workspace_id=chat_execution_commands.workspace_id
                  AND r.run_id=json_extract(workflow_node_json,'$.Request.RunId')
                  AND n.node_id=json_extract(workflow_node_json,'$.Request.Node.NodeId')
                  AND n.attempt=json_extract(workflow_node_json,'$.Request.Attempt')
                  AND n.working_directory_path=json_extract(workflow_node_json,'$.Request.WorkingDirectoryPath')
                  AND n.status=CASE WHEN json_extract(workflow_node_json,'$.Request.ExecutorMode')='crewVerifier'
                    THEN {(int)PipelineNodeLifecycleStatus.Verifying} ELSE {(int)PipelineNodeLifecycleStatus.Running} END
                  AND r.status<>{(int)TaskPipelineRunStatus.Cancelled})
            """, ct) == 1;
}
