using System.Runtime.CompilerServices;
using System.Text.Json;
using PuddingAgentRuntimeBridge;

namespace PuddingAgentRuntimeBridgeTests;

[TestClass]
[TestCategory("Component.PuddingAgentRuntimeBridge")]
[TestCategory("Domain.Governance")]
public sealed class RuntimeBridgeContractTests
{
    private static readonly BridgeSession Session = new("workspace", "agent", "actor", "session", "provider", "revision");
    private static readonly BridgeTurn Turn = new(Session, "turn", "operation", "run", new BridgeOrigin.UserChat(), "task");
    private static BridgeEvent Event(long seq, string type) => new(Turn, seq, type, JsonSerializer.SerializeToElement(new { }));

    [TestMethod]
    public void AcceptedOriginAndUpstreamEvidenceMustMatch()
    {
        BridgeOrigin[] origins = [new BridgeOrigin.UserChat(), new BridgeOrigin.AgentDelegation("parent"),
            new BridgeOrigin.TaskDiscussion("comment"), new BridgeOrigin.TaskAssignment("assignment"),
            new BridgeOrigin.WorkflowNode("workflow", "node"), new BridgeOrigin.EventTrigger("event")];
        foreach (var origin in origins)
        {
            var accepted = Turn with { Origin = origin };
            accepted.DemandMatch(accepted with { });
            Assert.AreEqual(accepted, JsonSerializer.Deserialize<BridgeTurn>(JsonSerializer.Serialize(accepted)));
            foreach (var other in origins.Where(value => value != origin))
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => accepted.DemandMatch(accepted with { Origin = other }));
        }
        Assert.ThrowsExactly<ArgumentException>(() => (Turn with { Origin = new BridgeOrigin.WorkflowNode("wf", " ") }).Validate());
        Assert.ThrowsExactly<ArgumentException>(() => (Turn with { Origin = new BridgeOrigin.EventTrigger("") }).Validate());
        Assert.ThrowsExactly<ArgumentException>(() => (Turn with { Origin = new BridgeOrigin.AgentDelegation("") }).Validate());
        Assert.ThrowsExactly<ArgumentException>(() => (Turn with { Origin = new BridgeOrigin.TaskDiscussion("") }).Validate());
        Assert.ThrowsExactly<ArgumentException>(() => (Turn with { Origin = new BridgeOrigin.TaskAssignment("") }).Validate());
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            (Turn with { Origin = new BridgeOrigin.TaskAssignment("assignment"), TaskId = null }).Validate());
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            (Turn with { Origin = new BridgeOrigin.TaskDiscussion("comment"), TaskId = null }).Validate());
    }

    [TestMethod]
    public void RejectsDifferentPrincipalTargetOrInvocation()
    {
        BridgeTurn[] changed = [Turn with { Session = Session with { WorkspaceId = "other" } },
            Turn with { Session = Session with { ActorId = "other" } }, Turn with { Session = Session with { AgentId = "other" } },
            Turn with { Session = Session with { SessionId = "other" } }, Turn with { OperationId = "other" },
            Turn with { AttemptId = "other" }, Turn with { TurnId = "other" }, Turn with { TaskId = "other" }];
        foreach (var claim in changed)
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => Turn.DemandMatch(claim));
    }

    [TestMethod]
    public void ResumeRequiresSameOwnerProviderRevisionAndCapability()
    {
        var continuation = new BridgeContinuation(Session, "opaque");
        continuation.ValidateFor(Session, BridgeCapabilities.Resume);
        var request = new BridgeInput(Turn, "next", continuation);
        Assert.ThrowsExactly<NotSupportedException>(() => request.ValidateFor(new WaitingBridge()));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() =>
            (request with { Turn = Turn with { OperationId = "forged" } }).ValidateFor(new WaitingBridge()));
        Assert.ThrowsExactly<NotSupportedException>(() => continuation.ValidateFor(Session, BridgeCapabilities.TextStream));
        foreach (var other in new[] { Session with { BindingRevision = "v2" }, Session with { ProviderId = "other" },
                     Session with { SessionId = "other" }, Session with { ActorId = "other" } })
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => continuation.ValidateFor(other, BridgeCapabilities.Resume));
    }

    [TestMethod]
    public async Task ApprovalIsScopedToThePendingToolAndAuthenticatedActor()
    {
        var pending = new BridgeApproval(Turn, "ticket", "tool");
        pending.ValidateDecision(pending, "actor");
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => pending.ValidateDecision(pending, "other"));
        foreach (var other in new[] { pending with { RequestId = "other" }, pending with { ToolCallId = "other" },
                     pending with { Turn = Turn with { AttemptId = "other" } } })
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => pending.ValidateDecision(other, "actor"));
        IAgentRuntimeBridge singleTurn = new WaitingBridge();
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() =>
            singleTurn.DecideApprovalAsync(pending, "actor", true, default).AsTask());
    }

    [TestMethod]
    public void CursorRejectsGapsAndMixedTurnsAndResumesWithoutRepeatingEvents()
    {
        const BridgeCapabilities caps = BridgeCapabilities.TextStream | BridgeCapabilities.Usage;
        var cursor = new BridgeEventCursor(Turn, caps);
        var first = Event(1, BridgeEventTypes.TextDelta);
        var second = Event(2, BridgeEventTypes.UsageReported);
        Assert.ThrowsExactly<InvalidDataException>(() => cursor.TryAccept(second));
        Assert.AreEqual(0L, cursor.LastSequence);
        Assert.IsTrue(cursor.TryAccept(first));
        var resumed = new BridgeEventCursor(Turn, caps, cursor.LastSequence);
        Assert.IsFalse(resumed.TryAccept(first with { }));
        Assert.AreEqual(first.EventId, (first with { }).EventId);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => resumed.TryAccept(second with { Turn = Turn with { AttemptId = "other" } }));
        Assert.IsTrue(resumed.TryAccept(second));
    }

    [TestMethod]
    [DataRow(BridgeEventTypes.TurnCompleted, BridgeEventTypes.TurnCancelled)]
    [DataRow(BridgeEventTypes.TurnCancelled, BridgeEventTypes.TurnCompleted)]
    [DataRow(BridgeEventTypes.TurnFailed, BridgeEventTypes.TurnCancelled)]
    public void FirstTerminalWinsIncludingAfterReconnect(string first, string late)
    {
        var cursor = new BridgeEventCursor(Turn, BridgeCapabilities.None);
        Assert.IsTrue(cursor.TryAccept(Event(1, first)));
        var restored = new BridgeEventCursor(Turn, BridgeCapabilities.None, cursor.LastSequence, cursor.IsTerminal);
        Assert.IsFalse(restored.TryAccept(Event(1, first)));
        Assert.IsFalse(restored.TryAccept(Event(2, late)));
        Assert.AreEqual(1L, restored.LastSequence);
    }

    [TestMethod]
    public void FinalOnlyDriverCanReportFailureButCannotStreamOrRequestApproval()
    {
        var cursor = new BridgeEventCursor(Turn, BridgeCapabilities.None);
        foreach (var kind in new[] { BridgeEventTypes.TextDelta, BridgeEventTypes.ThinkingDelta,
                     BridgeEventTypes.ToolCallStarted, BridgeEventTypes.ToolCheckpoint,
                     BridgeEventTypes.ApprovalRequired, BridgeEventTypes.UsageReported })
            Assert.ThrowsExactly<InvalidDataException>(() => cursor.TryAccept(Event(1, kind)));
        var error = new BridgeFailure("driver.timeout", "The request timed out.", "timeout", true, "Retry.", "diag");
        Assert.IsTrue(cursor.TryAccept(new(Turn, 1, BridgeEventTypes.TurnFailed, JsonSerializer.SerializeToElement(error))));
        Assert.IsTrue(cursor.IsTerminal);
    }

    [TestMethod]
    public async Task OwnerCancellationStopsActiveEnumeration()
    {
        IAgentRuntimeBridge provider = new WaitingBridge();
        using var stop = new CancellationTokenSource();
        await using var reader = provider.ExecuteAsync(new(Turn, "run"), stop.Token).GetAsyncEnumerator();
        Assert.IsTrue(await reader.MoveNextAsync());
        var pending = reader.MoveNextAsync().AsTask();
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class WaitingBridge : IAgentRuntimeBridge
    {
        public BridgeTurn Turn => RuntimeBridgeContractTests.Turn;
        public BridgeCapabilities Capabilities => BridgeCapabilities.Cancellation;
        public async IAsyncEnumerable<BridgeEvent> ExecuteAsync(BridgeInput input, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            input.ValidateFor(this);
            yield return Event(1, BridgeEventTypes.TextDelta);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
