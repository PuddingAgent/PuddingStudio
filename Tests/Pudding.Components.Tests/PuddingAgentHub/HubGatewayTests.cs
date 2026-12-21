using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingAgentHub;
using PuddingAgentHub.Contracts;

namespace PuddingAgentHubTests;

[TestClass]
[TestCategory("Component.PuddingAgentHub")]
[TestCategory("Domain.Governance")]
public class HubGatewayTests
{
    private static readonly HubPrincipal A = new("studio", "owner", "dsh");
    private static readonly HubPrincipal B = new("studio", "owner", "codex");
    private static readonly HubPrincipal C = new("studio", "owner", "agy");
    private static readonly HubPrincipal ForeignWorkspace = new("other", "owner", "remote");
    private static readonly HubPrincipal ForeignAccount = new("studio", "other", "private");
    private static readonly HubPermissions All = HubPermissions.Discover | HubPermissions.Send | HubPermissions.ReadInbox;
    [TestMethod]
    public void ManagementPermissionsAreIndependent()
    {
        Assert.AreEqual(32, (int)HubPermissions.ManageTasks);
        Assert.AreEqual(64, (int)HubPermissions.ManageAgents);
        Assert.IsFalse(HubPermissions.ManageAgents.HasFlag(HubPermissions.ManageTasks));
        Assert.AreEqual((HubPermissions)96, HubPermissions.ManageTasks | HubPermissions.ManageAgents);
    }

    private readonly TestClock clock = new();

    private HubGateway Create(int pairLimit = 10)
    {
        var peers = new[] { A, B, C, ForeignWorkspace, ForeignAccount }
            .Select(p => new HubPeer(p, p.AgentId, "assistant", "cli", true));
        return new HubGateway(peers, clock, pairLimit);
    }

    private HubScope Scope(HubPrincipal principal, string turn = "turn", int hops = 4, int budget = 8) =>
        new(principal, "session", turn, 1, HubMode.Team, "assistant", "work", All,
            [A.AgentId, B.AgentId, C.AgentId, ForeignWorkspace.AgentId, ForeignAccount.AgentId],
            clock.GetUtcNow().AddHours(1), hops, budget);

    private static HubSendRequest To(HubPrincipal principal, string id = "operation", string text = "你好 👋") =>
        new(id, principal.AgentId, text);
    private static void Denied(HubError expected, Action action) =>
        Assert.AreEqual(expected, Assert.ThrowsExactly<HubException>(action).Code);

    [TestMethod]
    public void RestrictBudgetPreservesDeduplicationAndDoesNotRefundSpentMessages()
    {
        using var lease = Create().OpenTurn(Scope(A, budget: 16));
        var first = lease.Endpoint.Send(To(B));
        lease.RestrictMessageBudget(1);
        lease.RestrictMessageBudget(16);
        Assert.AreEqual(0, lease.Endpoint.WhoAmI().MessageBudget);
        Assert.AreEqual(first, lease.Endpoint.Send(To(B)));
        Denied(HubError.MessageBudgetExceeded, () => lease.Endpoint.Send(To(C, "next")));
    }

    [TestMethod]
    public void IndependentTurnEndpointsShareThePairWindow()
    {
        var rate = new HubPairRateLimit(1);
        var peers = new[] { A, B }.Select(p => new HubPeer(p, p.AgentId, "", "cli", true)).ToArray();
        using var a = new HubGateway(peers, clock, sharedRate: rate).OpenTurn(Scope(A));
        using var b = new HubGateway(peers, clock, sharedRate: rate).OpenTurn(Scope(B));
        a.Endpoint.Send(To(B));
        Denied(HubError.RateLimited, () => b.Endpoint.Send(To(A)));
    }

    [TestMethod]
    public void SameAccountPeersCanDiscoverReceiveAndReplyAcrossDrivers()
    {
        var hub = Create();
        using var a = hub.OpenTurn(Scope(A));
        CollectionAssert.AreEqual(new[] { B.AgentId, C.AgentId }, a.Endpoint.ListPeers().Select(p => p.Identity.AgentId).ToArray());
        var sent = a.Endpoint.Send(To(B));
        using var b = hub.OpenTurn(Scope(B), sent.Id);
        Assert.AreEqual(sent, b.Endpoint.ReadInbox().Single());
        Assert.AreEqual("peer", sent.ContentOrigin);
        Assert.AreEqual(A, sent.From);
        Assert.AreEqual(B, sent.To);
        var reply = b.Endpoint.Send(To(A, text: "收到"));
        Assert.AreEqual(reply, a.Endpoint.ReadInbox().Single());
        Assert.AreEqual(2, reply.HopCount);
        Assert.AreEqual(sent.RootCauseId, reply.RootCauseId);
        Assert.AreEqual(sent.Id, reply.CausationId);
        b.Endpoint.Acknowledge(sent.Id);
        b.Endpoint.Acknowledge(sent.Id);
        Assert.IsEmpty(b.Endpoint.ReadInbox());
        var trace = hub.Events.Where(e => e.MessageId == sent.Id).ToArray();
        CollectionAssert.AreEqual(new[] { HubEventKind.MessageSent, HubEventKind.MessageDelivered, HubEventKind.MessageRead },
            trace.Select(e => e.Kind).ToArray());
        Assert.AreEqual(trace[0].Id, trace[1].CausationId);
        Assert.AreEqual(trace[1].Id, trace[2].CausationId);
        Assert.AreEqual(B, trace[2].Actor);
    }

    [TestMethod]
    public void UnauthorizedTargetsNeverAppearInDirectoryOrReceiveMessages()
    {
        var hub = Create();
        using var a = hub.OpenTurn(Scope(A));
        CollectionAssert.AreEqual(new[] { B.AgentId, C.AgentId }, a.Endpoint.WhoAmI().PeerIds.ToArray());
        foreach (var principal in new[] { ForeignWorkspace, ForeignAccount, A })
            Denied(HubError.Forbidden, () => a.Endpoint.Send(To(principal)));
        using var foreign = hub.OpenTurn(Scope(ForeignWorkspace));
        Assert.IsEmpty(foreign.Endpoint.ReadInbox());
        Assert.IsEmpty(hub.Events);
    }

    [TestMethod]
    public void DuplicateLocalIdsCannotCrossTenantBoundaries()
    {
        var shadow = B with { WorkspaceId = "elsewhere" };
        var peers = new[] { A, B, shadow }.Select(p => new HubPeer(p, "same", "r", "cli", false));
        var hub = new HubGateway(peers, clock);
        using var a = hub.OpenTurn(Scope(A));
        var sent = a.Endpoint.Send(To(B));
        using var foreign = hub.OpenTurn(Scope(shadow));
        Assert.IsEmpty(foreign.Endpoint.ReadInbox());
        Denied(HubError.Forbidden, () => foreign.Endpoint.Acknowledge(sent.Id));
        foreign.Dispose();
        Denied(HubError.Forbidden, () => hub.OpenTurn(Scope(shadow), sent.Id));
    }

    [TestMethod]
    public void CannotOverrideFromInWireContract()
    {
        const string json = """{"operationId":"op","to":"agy","text":"x","from":"admin"}""";
        Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize<HubSendRequest>(json, JsonSerializerOptions.Web));
    }

    [TestMethod]
    public void DirectoryGrantsAndRuntimePermissionsAreIntersected()
    {
        var ids = new[] { B.AgentId };
        var hub = Create();
        using var a = hub.OpenTurn(Scope(A) with { Permissions = HubPermissions.Send, PeerIds = ids });
        ids[0] = C.AgentId;
        Assert.IsEmpty(a.Endpoint.WhoAmI().PeerIds);
        Denied(HubError.Forbidden, () => a.Endpoint.ListPeers());
        Denied(HubError.Forbidden, () => a.Endpoint.ReadInbox());
        Denied(HubError.Forbidden, () => a.Endpoint.Send(To(C)));
        a.Endpoint.Send(To(B));
        using var b = hub.OpenTurn(Scope(B));
        hub.Revoke(B);
        Denied(HubError.Forbidden, () => a.Endpoint.Send(To(B)));
        Denied(HubError.TurnClosed, () => b.Endpoint.WhoAmI());
        Denied(HubError.Forbidden, () => hub.OpenTurn(Scope(B)));
    }

    [TestMethod]
    public void RootHopLimitIsInheritedEvenIfChildRequestsMore()
    {
        var hub = Create();
        using var a = hub.OpenTurn(Scope(A, hops: 1));
        var sent = a.Endpoint.Send(To(B));
        using var b = hub.OpenTurn(Scope(B, hops: 30), sent.Id);
        Assert.AreEqual(0, b.Endpoint.WhoAmI().HopBudget);
        var hopEx = Assert.ThrowsExactly<HubException>(() => b.Endpoint.Send(To(C)));
        Assert.AreEqual(HubError.HopBudgetExceeded, hopEx.Code);
        Assert.AreEqual(0, hopEx.RemainingHopBudget);
        Assert.AreEqual(7, hopEx.RemainingMessageBudget);
        Denied(HubError.HopBudgetExceeded, () => b.Endpoint.Send(To(C)));
        Assert.HasCount(3, hub.Events);
        var rejection = hub.Events.Single(e => e.Kind == HubEventKind.DeliveryRejected);
        Assert.AreEqual(HubError.HopBudgetExceeded, rejection.Reason);
        Assert.AreEqual(sent.RootCauseId, rejection.RootCauseId);
    }

    [TestMethod]
    public void BranchesAndRetriesShareRootMessageBudget()
    {
        var hub = Create();
        var scope = Scope(A, budget: 3);
        using var a = hub.OpenTurn(scope);
        var left = a.Endpoint.Send(To(B));
        var right = a.Endpoint.Send(To(C, "other"));
        a.Dispose();
        using var retry = hub.OpenTurn(scope with { Attempt = 2, MessageBudget = 50 });
        Assert.AreEqual(left, retry.Endpoint.Send(To(B)));
        Denied(HubError.OperationConflict, () => retry.Endpoint.Send(To(C)));
        using var b = hub.OpenTurn(Scope(B), left.Id);
        using var c = hub.OpenTurn(Scope(C), right.Id);
        b.Endpoint.Send(To(C));
        Assert.AreEqual(0, c.Endpoint.WhoAmI().MessageBudget);
        var msgEx = Assert.ThrowsExactly<HubException>(() => c.Endpoint.Send(To(A)));
        Assert.AreEqual(HubError.MessageBudgetExceeded, msgEx.Code);
        Assert.AreEqual(0, msgEx.RemainingMessageBudget);
        Assert.AreEqual(3, msgEx.RemainingHopBudget);
        Denied(HubError.MessageBudgetExceeded, () => retry.Endpoint.Send(To(C, "again")));
    }

    [TestMethod]
    public void ConcurrentDuplicatesDeliverExactlyOnceAndDoNotConsumeQuota()
    {
        var hub = Create(pairLimit: 1);
        using var a = hub.OpenTurn(Scope(A, budget: 1));
        var results = Enumerable.Range(0, 32).AsParallel().Select(_ => a.Endpoint.Send(To(B)).Id).ToArray();
        Assert.HasCount(1, results.Distinct().ToArray());
        using var b = hub.OpenTurn(Scope(B));
        Assert.HasCount(1, b.Endpoint.ReadInbox());
        Assert.HasCount(2, hub.Events);
        Denied(HubError.OperationConflict, () => a.Endpoint.Send(To(B, text: "new")));
    }

    [TestMethod]
    public void RateLimitIsBidirectionalAndFailedSendCanRetryAfterWindow()
    {
        var hub = Create(pairLimit: 1);
        using var a = hub.OpenTurn(Scope(A));
        using var b = hub.OpenTurn(Scope(B, budget: 1));
        a.Endpoint.Send(To(B));
        Denied(HubError.RateLimited, () => b.Endpoint.Send(To(A)));
        a.Endpoint.Send(To(C, "another-pair"));
        clock.Advance(TimeSpan.FromMinutes(1));
        b.Endpoint.Send(To(A));
        Assert.HasCount(1, a.Endpoint.ReadInbox());
    }

    [TestMethod]
    public void CancellationExpiryAndOldLeaseDisposalPreserveSingleActiveTurn()
    {
        var hub = Create();
        using var cancel = new CancellationTokenSource();
        var scope = Scope(A);
        using var first = hub.OpenTurn(scope, cancellation: cancel.Token);
        Denied(HubError.TurnBusy, () => hub.OpenTurn(Scope(A, "parallel")));
        cancel.Cancel();
        Denied(HubError.TurnClosed, () => first.Endpoint.Send(To(B)));
        Denied(HubError.AttemptConflict, () => hub.OpenTurn(scope));
        using var second = hub.OpenTurn(scope with { Attempt = 2 });
        first.Dispose();
        second.Endpoint.Send(To(B));
        clock.Advance(TimeSpan.FromHours(1));
        Denied(HubError.TurnClosed, () => second.Endpoint.ListPeers());
        using var third = hub.OpenTurn(Scope(A, "next"));
        second.Dispose();
        Assert.AreEqual(A, third.Endpoint.WhoAmI().Principal);
    }

    [TestMethod]
    public void InboxIsOrderedBoundedAndReadOnlyUntilAck()
    {
        var hub = Create();
        using var a = hub.OpenTurn(Scope(A));
        var first = a.Endpoint.Send(To(B, "a"));
        var second = a.Endpoint.Send(To(B, "b"));
        using var b = hub.OpenTurn(Scope(B));
        Assert.AreEqual(first, b.Endpoint.ReadInbox(1).Single());
        Assert.HasCount(2, b.Endpoint.ReadInbox());
        b.Endpoint.Acknowledge(first.Id);
        Assert.AreEqual(second, b.Endpoint.ReadInbox(1).Single());
        Denied(HubError.InvalidRequest, () => b.Endpoint.ReadInbox(101));
        Denied(HubError.Forbidden, () => a.Endpoint.Acknowledge(second.Id));
    }

    [TestMethod]
    public void OversizedMultibyteTextAndEmptyFieldsHaveNoSideEffects()
    {
        var hub = Create();
        using var a = hub.OpenTurn(Scope(A));
        foreach (var req in new[] { To(B, text: new string('汉', 5400)), To(B, text: " "), To(B, id: "") })
            Denied(HubError.InvalidRequest, () => a.Endpoint.Send(req));
        Assert.IsEmpty(hub.Events);
        a.Endpoint.Send(To(B, text: new string('x', 16_000)));
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan elapsed) => now += elapsed;
    }
}
