using System.Net;
using System.Net.Sockets;
using PuddingCode.Diagnostics;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services;
using PuddingRuntimeTests.Services.TaskE2E;

namespace PuddingPlatformTests.Services;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingPlatform")]
public sealed class ChatExecutionRecoveryTests
{
    private static RuntimeExecutionIdentity Identity(int delaySeconds = 0) => new()
    {
        ConversationId = "session", CommandId = "cmd", RunId = "run", TurnId = "turn",
        Kind = RuntimeExecutionKind.ConversationTurn, TraceId = null,
        Recovery = new CommandRecovery("cmd", "run", TimeSpan.FromSeconds(delaySeconds))
    };

    private static async Task<List<string>> Errors(TaskE2EHarness harness, RuntimeDispatchRequest request,
        CancellationToken ct = default)
    {
        var errors = new List<string>();
        await foreach (var frame in harness.ExecutionService.ExecuteStreamAsync(request, ct))
            if (frame.Event == "error") errors.Add(frame.Data);
        return errors;
    }

    private static Exception ResponseEnded() =>
        new HttpRequestException("send failed", new HttpIOException(HttpRequestError.ResponseEnded));

    private static Exception HeadersTimeout()
    {
        var error = new TimeoutException("headers", new TaskCanceledException());
        return LlmFailureDiagnostics.Attach(error, LlmFailureClassifier.Default.Classify(error,
            new DiagnosticContext { FirstChunkTimeout = true, ResponseHeadersReceived = false }));
    }

    [TestMethod]
    [DataRow("ResponseEnded")]
    [DataRow("direct-response-ended")]
    [DataRow("await_response_headers")]
    [DataRow("reset")]
    public async Task TransportFailure_ResumesOnceWithoutReplayingCommittedWrite(string failure)
    {
        using var h = new TaskE2EHarness();
        await h.InitializeAsync();
        var task = await h.SeedAssignedTaskAsync("ws-1", "task-1", "assign-1", "agent-1");
        var request = h.CreateDispatchRequest("session", task) with { ExecutionIdentity = Identity() };
        h.Llm.EnqueueResponse(new LlmResponse("", [new ToolCall("first", "task_claim",
            """{"task_id":"task-1","assignment_id":"assign-1","expected_version":1}""")]));
        h.Llm.EnqueueResponse(new LlmResponse("", [new ToolCall("write", "task_update",
            """{"task_id":"task-1","assignment_id":"assign-1","expected_version":2,"disposition":"progress","progress_summary":"done"}""")]));
        h.Llm.EnqueueResponse(new LlmResponse("", [new ToolCall("replay", "task_update",
            """{ "progress_summary":"done","task_id":"task-1","assignment_id":"assign-1","expected_version":2,"disposition":"progress" }""")]));
        h.Llm.Enqueue("The operation has already been completed. No further changes are needed.");
        var calls = new List<IReadOnlyList<ChatMessage>>();
        h.Llm.ValidateRequest = messages =>
        {
            calls.Add(messages);
            if (calls.Count == 3)
                throw failure switch
                {
                    "ResponseEnded" => ResponseEnded(),
                    "direct-response-ended" => new HttpRequestException(HttpRequestError.ResponseEnded),
                    "reset" => new SocketException((int)SocketError.ConnectionReset),
                    _ => HeadersTimeout()
                };
        };

        var errors = await Errors(h, request);
        Assert.IsEmpty(errors, string.Join(",", errors));
        Assert.HasCount(5, calls);
        Assert.AreEqual("write", calls[3].Last(m => m.Role == ChatRole.Tool).ToolCallId);
        Assert.AreEqual(UpstreamRecovery.Notice, calls[3][^1].Content);
        Assert.AreEqual(1, calls.SelectMany(c => c).Count(m => m.Content == UpstreamRecovery.Notice));
        Assert.AreEqual(1, h.Tools.Captured.Count(t => t.ToolName == "task_update"));
        Assert.IsTrue(h.Tools.Results[1].Success, h.Tools.Results[1].Error);
    }

    [TestMethod]
    [DataRow("twice", 2)]
    [DataRow("business", 1)]
    [DataRow("cancel", 1)]
    [DataRow("http400", 1)]
    [DataRow("partial", 1)]
    public async Task TerminalFailure_EnforcesRecoveryLimit(string scenario, int expected)
    {
        using var h = new TaskE2EHarness();
        await h.InitializeAsync();
        var count = 0;
        h.Llm.ValidateRequest = _ =>
        {
            count++;
            if (count > 3) throw new InvalidOperationException("too many attempts");
            throw scenario switch
            {
                "business" => new InvalidOperationException("ResponseEnded", new TimeoutException()),
                "cancel" => new OperationCanceledException(),
                "http400" => new HttpRequestException("bad input", null, HttpStatusCode.BadRequest),
                "partial" => LlmFailureDiagnostics.Attach(ResponseEnded(), LlmFailureClassifier.Default.Classify(
                    ResponseEnded(), new DiagnosticContext { HasYieldedDelta = true })),
                _ => ResponseEnded()
            };
        };
        var errors = await Errors(h, h.CreateDispatchRequest("session", null) with { ExecutionIdentity = Identity() });
        Assert.AreEqual(expected, count);
        Assert.IsNotEmpty(errors);
    }

    [TestMethod]
    public async Task CancellationDuringBackoff_PreventsSecondSend()
    {
        using var h = new TaskE2EHarness();
        await h.InitializeAsync();
        using var cts = new CancellationTokenSource();
        var identity = Identity(12);
        var count = 0;
        h.Llm.ValidateRequest = _ => { count++; throw ResponseEnded(); };
        var run = Errors(h, h.CreateDispatchRequest("session", null) with { ExecutionIdentity = identity }, cts.Token);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!identity.Recovery!.Claimed && !run.IsCompleted) await Task.Delay(5, timeout.Token);
        Assert.IsTrue(identity.Recovery.Claimed);
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(1, count);
    }

    [TestMethod]
    public void Permit_IsBoundToCommandAndRunAndRequiresLatestToolResult()
    {
        var identity = Identity();
        var permit = identity.Recovery!;
        Assert.IsFalse(permit.TryClaim(identity with { CommandId = "other" }));
        Assert.IsFalse(permit.TryClaim(identity with { RunId = "other" }));
        Assert.IsFalse(permit.TryClaim(identity with { Kind = RuntimeExecutionKind.SubAgent }));
        var recovery = new UpstreamRecovery(identity);
        recovery.Committed([new ToolCall("done", "write", "{}")]);
        Assert.IsFalse(recovery.TryStart(ResponseEnded(), [new(ChatRole.Tool, "ok", "old")], out _));
        Assert.IsFalse(recovery.TryStart(ResponseEnded(), [new(ChatRole.Tool, "orphan", "done")], out _));
        Assert.IsFalse(permit.Claimed);
        Assert.IsTrue(permit.TryClaim(identity));
        Assert.IsFalse(permit.TryClaim(identity));
    }
}
