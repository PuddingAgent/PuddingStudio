using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingAgentHub;
using PuddingAgentHub.Contracts;

namespace PuddingAgentHubTests;

[TestClass]
[TestCategory("Component.PuddingAgentHub")]
public sealed class HubPeerActivityTests
{
    private sealed class PeerActivityClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly PeerActivityClock clock = new();

    [TestMethod]
    public void PeekCooldownIsPerPeerAndResetsOnProgress()
    {
        using var lease = new HubPeerActivity(clock).Open(Who("a"));
        for (var i = 0; i < 10; i++) lease.ObservePeek("b", i);
        for (var i = 0; i < 4; i++)
        {
            lease.CheckRead("hub_peek_peer", "b");
            lease.ObservePeek("b", 9);
        }
        Assert.AreEqual(HubError.RateLimited, Assert.ThrowsExactly<HubException>(
            () => lease.CheckRead("hub_peek_peer", "b")).Code);
        lease.CheckRead("hub_peek_peer", "c");
        clock.Now += TimeSpan.FromSeconds(30);
        lease.CheckRead("hub_peek_peer", "b");
        Assert.IsNull(lease.ObservePeek("b", 10));
    }

    [TestMethod]
    public async Task SteeringSurvivesAnUnconfirmedTurnAndOnlyTheRecipientCanClaimOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var inbox = new HubSteeringInbox(root);
            var scope = new HubScope(Who("b"), "s", "t", 1, HubMode.Standalone, "", "",
                HubPermissions.ReadInbox, ["a"], DateTimeOffset.MaxValue, 1, 1);
            var item = new HubInterjection("id", "a", "change", ["file"]);
            async Task<string> Send() => await inbox.EnqueueAsync(Who("b"), "s", "t", item, default);
            Assert.AreEqual("queued_in_inbox", await Send());
            using (var channel = inbox.Open(scope))
            {
                Assert.AreEqual("queued_for_tool_piggyback", await Send());
                Assert.IsNull(await channel.TakeAsync([], default));
                Assert.IsNotNull(await channel.TakeAsync(["a"], default));
                Assert.IsNull(await channel.TakeAsync(["a"], default));
            }
            inbox = new(root);
            using var other = inbox.Open(scope with { Principal = Who("b") with { ActorId = "other" } });
            Assert.IsNull(await other.TakeAsync(["a"], default));
            using var next = inbox.Open(scope with { TurnId = "next" });
            var pending = await next.TakeAsync(["a"], default);
            Assert.AreEqual("change", pending!.Items.Single().Message);
            await pending.ConfirmAsync();
            Assert.AreEqual("delivered", await Send());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    private static HubPrincipal Who(string id) => new("workspace", "account", id);
    private static Dictionary<string, string?> Busy(params string[] ids) => ids.ToDictionary(id => id, _ => (string?)"busy");

    [TestMethod]
    public void DeclaredWaitTracksElapsedTimeAndBreaksMutualWaitWithoutGrantingIdle()
    {
        var hub = new HubPeerActivity(clock);
        using var a = hub.Open(Who("a"));
        using var b = hub.Open(Who("b"));
        a.Observe(Busy("b"), "b");
        clock.Now += TimeSpan.FromSeconds(37);
        var first = b.Observe(Busy("a"))["a"];
        Assert.AreEqual("waiting", first.Activity);
        Assert.AreEqual("b", first.WaitingFor);
        Assert.AreEqual(37, first.WaitSeconds);
        Assert.IsTrue(first.WaitingForYou);
        Assert.IsFalse(first.WaitCycle);
        var last = b.Observe(Busy("a"), "a")["a"];
        Assert.IsTrue(last.WaitCycle);
        StringAssert.Contains(last.CoordinationHint, "结束本轮");
        var other = a.Observe(Busy("b"), "b")["b"];
        Assert.IsTrue(other.WaitCycle);
        Assert.AreNotEqual(last.CoordinationHint, other.CoordinationHint);
        b.Observe(Busy("a"), clearWait: true);
        Assert.AreEqual("busy", a.Observe(Busy("b"))["b"].Activity);
    }

    [TestMethod]
    public void PollingWarnsOncePerSnapshotWithoutInventingTargetsAndResetsOnChangeOrWork()
    {
        var hub = new HubPeerActivity(clock);
        using var a = hub.Open(Who("a"));
        using var b = hub.Open(Who("b"));
        for (int i = 0; i < 2; i++)
            Assert.IsNull(a.Observe(Busy("b","c"))["b"].CoordinationHint);
        var result = a.Observe(Busy("c","b"));
        Assert.AreEqual(1, result.Values.Count(x => x.CoordinationHint != null));
        var peer = b.Observe(Busy("a"))["a"];
        Assert.AreEqual("polling", peer.Activity);
        Assert.IsNull(peer.WaitingFor);
        Assert.IsFalse(peer.WaitCycle);
        b.Observe(Busy("a"));
        StringAssert.Contains(b.Observe(Busy("a"))["a"].CoordinationHint, "可能");
        Assert.IsNull(a.Observe(Busy("b"))["b"].CoordinationHint);
        a.Observe(Busy("b"), "b");
        a.ResumeWork();
        Assert.AreEqual("busy", b.Observe(Busy("a"))["a"].Activity);
        clock.Now += TimeSpan.FromMinutes(7);
        Assert.IsNull(b.Observe(Busy("a"))["a"].CoordinationHint);
    }

    [TestMethod]
    public void SlowScheduledChecksAlsoWarnButWaitUpdatesAreNotPolls()
    {
        var hub = new HubPeerActivity(clock);
        using var a = hub.Open(Who("a"));
        using var b = hub.Open(Who("b"));
        for (int i = 0; i < 4; i++)
            Assert.IsNull(a.Observe(Busy("b"), "b")["b"].CoordinationHint);
        a.Observe(Busy("b"), clearWait: true);
        for (int i = 0; i < 2; i++)
        {
            Assert.IsNull(a.Observe(Busy("b"))["b"].CoordinationHint);
            clock.Now += TimeSpan.FromMinutes(5);
        }
        Assert.IsNotNull(a.Observe(Busy("b"))["b"].CoordinationHint);
        Assert.AreEqual("polling", b.Observe(Busy("a"))["a"].Activity);
        Assert.AreEqual("idle", b.Observe(new Dictionary<string, string?> { ["a"] = "idle" })["a"].Activity);
    }

    [TestMethod]
    public void AnUnrelatedDeclaredTargetDoesNotImplyMutualWaiting()
    {
        var hub = new HubPeerActivity(clock);
        using var a = hub.Open(Who("a"));
        using var b = hub.Open(Who("b"));
        a.Observe(Busy("b", "c"), "c");
        for (var i = 0; i < 3; i++)
        {
            a.Observe(Busy("b", "c"));
            b.Observe(Busy("a"));
        }
        var peer = b.Observe(Busy("a"))["a"];
        Assert.IsFalse(peer.WaitCycle || peer.WaitingForYou);
        Assert.IsNull(peer.WaitingFor);
        Assert.DoesNotContain("可能互等", peer.CoordinationHint!);
        Assert.IsNull(a.Observe(Busy("b", "c"))["b"].CoordinationHint);
    }

    [TestMethod]
    public void ScopeVisibilityExpiryAndDisposalBoundAllWaitState()
    {
        var hub = new HubPeerActivity(clock);
        using var a = hub.Open(Who("a"));
        using var b = hub.Open(Who("b"));
        using var c = hub.Open(Who("c"));
        Assert.ThrowsExactly<HubException>(() => a.Observe(Busy("b"), "hidden"));
        Assert.ThrowsExactly<HubException>(() => a.Observe(Busy("a"), "a"));
        Assert.ThrowsExactly<HubException>(() => a.Observe(Busy("b"), "b", true));
        a.Observe(Busy("b"), "b");
        Assert.IsNull(c.Observe(Busy("a"))["a"].WaitingFor);
        foreach (var foreign in new[] { Who("b") with { ActorId = "other" }, Who("b") with { WorkspaceId = "other" } })
        {
            using var outsider = hub.Open(foreign);
            Assert.AreEqual("busy", outsider.Observe(Busy("a"))["a"].Activity);
        }
        clock.Now += TimeSpan.FromMinutes(11);
        Assert.AreEqual("busy", b.Observe(Busy("a"))["a"].Activity);
        a.Observe(Busy("b"), "b");
        a.Observe(new Dictionary<string, string?> { ["b"] = "idle" });
        Assert.AreEqual("busy", b.Observe(Busy("a"))["a"].Activity);
        a.Observe(Busy("b"), "b");
        a.Dispose();
        Assert.AreEqual("busy", b.Observe(Busy("a"))["a"].Activity);
    }

    [TestMethod]
    public void ThreePartyCycleIsVisibleOnlyToParticipantsWithRosterAccess()
    {
        var hub = new HubPeerActivity(clock);
        using var a = hub.Open(Who("a"));
        using var b = hub.Open(Who("b"));
        using var c = hub.Open(Who("c"));
        a.Observe(Busy("b","c"), "b");
        b.Observe(Busy("a","c"), "c");
        var result = c.Observe(Busy("a","b"), "a")["a"];
        Assert.IsTrue(result.WaitCycle);
        Assert.IsFalse(result.WaitingForYou);
        Assert.IsFalse(c.Observe(Busy("a"))["a"].WaitCycle);
        b.Dispose();
        Assert.IsFalse(c.Observe(Busy("a","b"))["a"].WaitCycle);
    }
}
