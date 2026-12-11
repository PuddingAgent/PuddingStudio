using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Pipelines;

public sealed class WorkflowNodeTurnQueue(IServiceScopeFactory scopes, IDbContextFactory<PlatformDbContext> databases,
    ICommittedEventSignal signal) : IWorkflowNodeTurnQueue
{
    public async Task<PipelineNodeAgentTurnResult> SubmitAsync(WorkflowNodeInvocation invocation, CancellationToken ct)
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
        var commandId = accepted.CommandIds.Single();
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
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE chat_execution_commands SET workflow_started_run_id={executionRunId}
            WHERE command_id={commandId} AND status='running'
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
                  AND n.status={(int)PipelineNodeLifecycleStatus.Running} AND r.status<>{(int)TaskPipelineRunStatus.Cancelled})
            """, ct) == 1;
    }
}
