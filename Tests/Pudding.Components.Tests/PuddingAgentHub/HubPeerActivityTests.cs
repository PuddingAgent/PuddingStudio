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
