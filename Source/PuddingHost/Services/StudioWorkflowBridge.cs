using System.Runtime.CompilerServices;
using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Pipelines;

namespace PuddingHost.Services;

// One-shot, no chat history, Hub, peers, dynamic tools or native session resumption.
internal sealed class StudioWorkflowBridge(BridgeTurn turn, WorkflowNodeInvocation invocation, string commandId,
    string runId, CliLaunch launch, IWorkflowNodeTurnQueue queue) : IAgentRuntimeBridge
{
    public BridgeTurn Turn => turn;
    public BridgeCapabilities Capabilities => BridgeCapabilities.Cancellation;

    public async IAsyncEnumerable<BridgeEvent> ExecuteAsync(BridgeInput input, [EnumeratorCancellation] CancellationToken ct)
    {
        input.ValidateFor(this);
        var request = invocation.Request;
        var writer = request.ExecutorMode == "perWorkflow" && request.Node.ExecutorPool?.RoleTag == "coder"
            && request.Node.PermissionMode == "explicitWrite";
        if (turn.Origin != new BridgeOrigin.WorkflowNode(request.RunId, request.Node.NodeId) ||
            turn.OperationId != invocation.OperationId || turn.TaskId != request.TaskId || request.TaskId == null ||
            turn.Session.WorkspaceId != request.WorkspaceId || turn.Session.AgentId != request.Node.TargetAgentId ||
            turn.Session.ActorId != request.ActorId || turn.Session.SessionId != request.SubSessionId ||
            input.Text != request.Prompt || request.ConversationHistory.Count != 0 ||
            (!writer && (request.Node.PermissionMode != "readOnly" || request.ExecutorMode is not ("persistent" or "crewVerifier"))) ||
            request.ExpiresAt is not { } due || !await queue.TryStartAsync(commandId, runId, ct))
            throw new UnauthorizedAccessException("Stale or mismatched workflow CLI turn.");
        var remaining = DateTimeOffset.FromUnixTimeMilliseconds(due) - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero || !File.Exists(Path.Combine(request.WorkingDirectoryPath, ".git")))
            throw new InvalidOperationException("Workflow lease unavailable.");
        var scratch = writer ? null : Directory.CreateTempSubdirectory("workflow-read-");
        CliReceipt receipt;
        try
        {
            var worker = new HostedCliProcess(launch with
            {
                Directory = scratch?.FullName ?? request.WorkingDirectoryPath, PeerReply = !writer,
                Timeout = remaining < launch.Timeout ? remaining : launch.Timeout
            });
            receipt = await worker.RunAsync(turn.OperationId, request.Prompt, [],
                (_, _, _, _) => Task.FromResult(new CliToolResult(false, "cli.tool_denied")), ct);
        }
        finally { scratch?.Delete(true); }
        var result = new PipelineNodeAgentTurnResult
        {
            Succeeded = receipt.Completed, Reply = receipt.Text ?? "", Error = receipt.Reason, SubAgentRunId = runId,
            ActualSubSessionId = request.SubSessionId, ResolvedRouteSource = invocation.RouteSource
        };
        yield return new(turn, 1, WorkflowNodeInvocation.ResultEvent, JsonSerializer.SerializeToElement(result));
        yield return result.Succeeded
            ? new(turn, 2, BridgeEventTypes.TurnCompleted, JsonSerializer.SerializeToElement(new { reply = result.Reply }))
            : new(turn, 2, BridgeEventTypes.TurnFailed, JsonSerializer.SerializeToElement(
                new BridgeFailure("workflow.cli_failed", receipt.Reason ?? "Workflow CLI failed.")));
    }
}
