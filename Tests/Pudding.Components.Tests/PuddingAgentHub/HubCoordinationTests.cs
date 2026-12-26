using PuddingAgentHub;
using PuddingAgentHub.Contracts;

namespace PuddingAgentHubTests;

[TestClass]
[TestCategory("Component.PuddingAgentHub")]
public sealed class HubCoordinationTests
{
    private sealed class CoordinationClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly CoordinationClock clock = new();
    private readonly string root = Directory.CreateTempSubdirectory("pudding-coordination-").FullName;
    private static readonly HubPrincipal A = new("ws", "owner", "a");
    private static readonly HubPrincipal B = new("ws", "other", "b");
    private static readonly HubSubscriber Owner = new(A, "session", "command", "cli:dsh", "rev");

    [TestCleanup]
    public void Cleanup() => Directory.Delete(root, recursive: true);

    [TestMethod]
    public async Task PublicBoardIsBoundedByWorkspaceAndUnicodeAndSurvivesRestart()
    {
        var board = new HubAnnouncementBoard(root, clock);
        var text = string.Concat(Enumerable.Repeat("🐳", 256));
        var first = await board.PutAsync(A, "one", text, default);
        Assert.AreEqual(first, await board.PutAsync(A, "one", text, default));
        var conflict = await Assert.ThrowsExactlyAsync<HubException>(() => board.PutAsync(A, "one", "other", default));
        Assert.AreEqual(HubError.OperationConflict, conflict.Code);
        foreach (var invalid in new[] { text + "a", new string('字', 257), " ", "hi\0" })
            await Assert.ThrowsExactlyAsync<HubException>(() => board.PutAsync(A, "two", invalid, default));
        await board.PutAsync(B, "one", "二", default);
        var reopened = new HubAnnouncementBoard(root);
        Assert.AreEqual(0L, (await reopened.GetAsync("other", 0, default)).Version);
        var result = await reopened.GetAsync(A.WorkspaceId, first.Version, default);
        Assert.AreEqual(B.AgentId, result.Items.Single().AuthorId);
        Assert.AreEqual("二", result.Items.Single().Text);
        Assert.IsFalse(result.Truncated);
        await Assert.ThrowsExactlyAsync<HubException>(() => reopened.GetAsync(A.WorkspaceId, 3, default));
    }

    [TestMethod]
    public async Task ConcurrentPutsPreserveOrderAndReportEvictedHistory()
    {
        var board = new HubAnnouncementBoard(root);
        await Task.WhenAll(Enumerable.Range(1, 66).Select(i => board.PutAsync(A, i.ToString(), "公告", default)));
        var page = await board.GetAsync("ws", 0, default);
        Assert.IsTrue(page.Truncated);
        CollectionAssert.AreEqual(Enumerable.Range(3, 64).Select(i => (long)i).ToArray(),
            page.Items.Select(i => i.Version).ToArray());
        Assert.IsEmpty((await board.GetAsync("ws", page.Version, default)).Items);
    }

    [TestMethod]
    public async Task OneShotWatchesAreScopedAndRetryWithTheSameOperationAcrossRestart()
    {
        var path = Path.Combine(root, "subscriptions.json");
        var store = new HubEventSubscriptions(path, clock);
        var sub = await store.SubscribeAsync(Owner, "peer_idle", "b", null, 60, default);
        Assert.AreEqual(sub, await store.SubscribeAsync(Owner, "peer_idle", "b", null, 60, default));
        Assert.IsTrue(await store.WaitForChangeAsync(TimeSpan.Zero, default));
        Assert.IsFalse(await store.CancelAsync(A with { ActorId = "other" }, sub.Id, default));
        Assert.IsFalse(await store.CancelAsync(A with { WorkspaceId = "other" }, sub.Id, default));
        await Assert.ThrowsExactlyAsync<IOException>(() => store.ConsumeAsync(A, sub.Id, (s, _) =>
            throw new IOException(s.RequestId), default));
        var reopened = new HubEventSubscriptions(path, clock);
        Assert.AreEqual(sub.RequestId, (await reopened.PendingAsync(default)).Single().RequestId);
        var accepted = 0;
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => reopened.ConsumeAsync(A, sub.Id, (s, ct) =>
        {
            accepted++;
            return Task.CompletedTask;
        }, default)));
        Assert.AreEqual(1, accepted);
        Assert.IsEmpty(await new HubEventSubscriptions(path, clock).PendingAsync(default));
    }

    [TestMethod]
    public async Task ExpiredCancelledAndSupersededSubscriptionsCannotWake()
    {
        var store = new HubEventSubscriptions(Path.Combine(root, "subscriptions.json"), clock);
        var one = await store.SubscribeAsync(Owner, "board_updated", null, 0, 60, default);
        Assert.AreEqual(one, await store.SubscribeAsync(Owner, "board_updated", null, 1, 60, default));
        var two = await store.SubscribeAsync(Owner with { CommandId = "new" }, "board_updated", null, 1, 60, default);
        Assert.IsFalse(await store.CancelAsync(A, one.Id, default));
        Assert.IsTrue(await store.CancelAsync(A, two.Id, default));
        await Assert.ThrowsExactlyAsync<HubException>(() => store.SubscribeAsync(Owner, "peer_idle", "a", null, 60, default));
        await Assert.ThrowsExactlyAsync<HubException>(() => store.SubscribeAsync(Owner, "board_updated", "a", 1, 60, default));
        await Assert.ThrowsExactlyAsync<HubException>(() => store.SubscribeAsync(Owner, "peer_idle", "b", null, 86401, default));
        for (var i = 0; i < 8; i++) await store.SubscribeAsync(Owner, "peer_idle", $"peer{i}", null, 60, default);
        await Assert.ThrowsExactlyAsync<HubException>(() => store.SubscribeAsync(Owner, "peer_idle", "overflow", null, 60, default));
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.IsEmpty(await store.PendingAsync(default));
    }

    [TestMethod]
    public void InterventionIsPerReadAndAllowsWorkHandoffAndExpiry()
    {
        var hub = new HubPeerActivity(clock);
        using var a = hub.Open(A);
        var busy = new Dictionary<string, string?> { ["b"] = "busy" };
        for (var i = 1; i <= 5; i++)
        {
            a.CheckRead("hub_list_peers");
            var view = a.Observe(busy)["b"];
            if (i == 5) StringAssert.Contains(view.CoordinationHint!, "冷却");
        }
        Assert.AreEqual(HubError.RateLimited, Assert.ThrowsExactly<HubException>(() => a.CheckRead("hub_list_peers")).Code);
        a.CheckRead("hub_subscribe");
        for (var i = 1; i <= 5; i++) Assert.AreEqual(i, a.ObserveBoard(7));
        Assert.ThrowsExactly<HubException>(() => a.CheckRead("hub_board_get"));
        clock.Now += TimeSpan.FromSeconds(30);
        a.CheckRead("hub_list_peers");
        a.CheckRead("hub_board_get");
        Assert.AreEqual(1, a.ObserveBoard(8));
        a.Observe(busy);
        a.ResumeWork();
        a.CheckRead("hub_list_peers");
        Assert.AreEqual(0, a.PeerPolls);
    }
}
