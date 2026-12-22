using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Pipelines;
using PuddingHost.Services;

namespace PuddingHost.Tests;

public sealed class StudioWorkflowBridgeTests : IWorkflowNodeTurnQueue
{
    Task<string> IWorkflowNodeTurnQueue.EnqueueAsync(WorkflowNodeInvocation invocation, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<PipelineNodeAgentTurnResult> IWorkflowNodeTurnQueue.SubmitAsync(WorkflowNodeInvocation invocation, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<bool> IWorkflowNodeTurnQueue.TryStartAsync(string commandId, string runId, CancellationToken ct) =>
        Task.FromResult(commandId == "cmd" && runId == "execution");

    [Theory]
    [InlineData("codex", true)]
    [InlineData("antigravity", true)]
    [InlineData("dsh", true)]
    [InlineData("codex", false)]
    public async Task SingleShotWorkerHasNoHubAndReturnsCanonicalReceipt(string driver, bool write)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var script = Path.Combine(dir.FullName, "worker.mjs");
            File.WriteAllText(Path.Combine(dir.FullName, ".git"), "fixture");
            File.WriteAllText(script, """
                import {createInterface} from 'node:readline';
                import {existsSync} from 'node:fs';
                const send = x => console.log(JSON.stringify(x));
                send({type:'ready'});
                let req;
                createInterface({input:process.stdin}).on('line', line => {
                  const x = JSON.parse(line);
                  if (x.type === 'start') {
                    req=x;
                    if(x.hubPipe || x.session || x.userChat || x.tools.length || x.peerReply === existsSync('.git')) process.exit(2);
                    send({type:'tool',callId:'dm',name:'hub_send_message',args:{}});
                  } else if (x.type === 'decision' && x.allowed === false)
                    send({type:'receipt',turnId:req.operation,state:'completed',text:req.driver});
                });
                """);
            var launch = new CliLaunch("node", script, driver, null, dir.FullName, "journal", false, TimeSpan.FromSeconds(10));
            var request = new PipelineNodeAgentTurnRequest
            {
                WorkspaceId = "ws", TaskId = "task", RunId = "run", SubSessionId = "sub", RootSessionId = "root",
                ActorId = "owner", WorkingDirectoryPath = dir.FullName, Prompt = "input",
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                ExecutorMode = write ? "perWorkflow" : "crewVerifier",
                Node = new() { NodeId = "implement", Title = "work", TargetAgentId = "crew",
                    PermissionMode = write ? "explicitWrite" : "readOnly", ExecutorPool = new("taskCrew", write ? "coder" : "verifier") }
            };
            var invocation = new WorkflowNodeInvocation(request, "cli:" + driver, "rev", "workflow.cli");
            var turn = new BridgeTurn(new("ws", "crew", "owner", "sub", invocation.ProviderId, "rev"), "turn",
                invocation.OperationId, "execution", new BridgeOrigin.WorkflowNode("run", "implement"), "task");
            var bridge = new StudioWorkflowBridge(turn, invocation, "cmd", "execution", launch, this);
            var events = await bridge.ExecuteAsync(new(turn, "input"), default).ToListAsync();
            Assert.Equal([WorkflowNodeInvocation.ResultEvent, BridgeEventTypes.TurnCompleted], events.Select(e => e.Type));
            Assert.Equal(driver, events[0].Payload.Deserialize<PipelineNodeAgentTurnResult>()!.Reply);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
                await bridge.ExecuteAsync(new(turn, "different"), default).ToListAsync());
        }
        finally { dir.Delete(true); }
    }
}
