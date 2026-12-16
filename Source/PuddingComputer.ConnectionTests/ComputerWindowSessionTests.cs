using Microsoft.VisualStudio.TestTools.UnitTesting;
using Pudding.Contracts.Computer;
using PuddingComputer.Connection;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]
namespace PuddingComputer.ConnectionTests;

[TestClass]
public sealed class ComputerWindowSessionTests
{
    private sealed class SnapshotTestClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly ComputerPrincipal Owner = new("ws", "chat", "agent", "run", null, false);
    private static readonly WindowStamp Window = new(55, 10, 101, 4, new(10, 15, 400, 400), 96);
    private static ObservedControl Node(string id) => new(new(id, null, "Button", "Save", null, null, false, ["invoke"]), id, id);
    private sealed class RecordingWindowWorker : IComputerWorker
    {
        public int Writes;
        public bool Break;
        public WorkerReply Next = new(ComputerCompletion.Verified, Window: Window, Controls: [Node("a"), Node("b"), Node("c")]);
        public WorkerRequest? Last;
        public Task<WorkerReply> SendAsync(WorkerRequest request, CancellationToken cancellation)
        {
            Last = request;
            if (request.Action is null) return Task.FromResult(Next);
            Writes++;
            if (Break) throw new EndOfStreamException();
            return Task.FromResult(new WorkerReply(ComputerCompletion.Dispatched));
        }
    }

    private readonly RecordingWindowWorker _worker = new();
    private readonly SnapshotTestClock _clock = new();

    [TestMethod]
    public async Task CannotEscalateReadOrMixOwnersOrReuseSnapshot()
    {
        var service = new ComputerWindowSession(_worker, _clock);
        var read = await service.ObserveAsync(Owner, 55, false, false, false, default);
        Task<WorkerReply> Act(ComputerPrincipal owner, WindowObservation view) =>
            service.ActAsync(owner, view.SnapshotId!, "a", "invoke", null, default);
        Assert.AreEqual(ComputerCompletion.Blocked, (await Act(Owner, read)).Completion);
        var write = await service.ObserveAsync(Owner, 55, true, false, false, default);
        Assert.IsNull(_worker.Last!.Approved);
        foreach (var other in new[] { Owner with { RunId = "x" }, Owner with { WorkspaceId = "x" },
            Owner with { ChatSessionId = "x" }, Owner with { AgentInstanceId = "x" }, Owner with { IsSubAgent = true } })
            Assert.AreEqual(ComputerCompletion.Blocked, (await Act(other, write)).Completion);
        Assert.AreEqual(0, _worker.Writes);
        var replies = await Task.WhenAll(Act(Owner, write), Act(Owner, write));
        Assert.AreEqual(1, _worker.Writes);
        Assert.AreEqual(1, replies.Count(r => r.Completion == ComputerCompletion.Blocked));
    }

    [TestMethod]
    public async Task UnknownCannotBeReplayedAndExpiryBlocks()
    {
        var service = new ComputerWindowSession(_worker, _clock);
        var view = await service.ObserveAsync(Owner, 55, true, false, false, default);
        Task<WorkerReply> Act() => service.ActAsync(Owner, view.SnapshotId!, "a", "invoke", null, default);
        _worker.Break = true;
        Assert.AreEqual(ComputerCompletion.Unknown, (await Act()).Completion);
        Assert.AreEqual(ComputerCompletion.Blocked, (await Act()).Completion);
        view = await service.ObserveAsync(Owner, 55, true, false, false, default);
        _clock.Now = _clock.Now.AddSeconds(45);
        Assert.AreEqual(ComputerCompletion.Blocked, (await Act()).Completion);
        Assert.AreEqual(1, _worker.Writes);
    }

    [TestMethod]
    public async Task DiffRequiresCompleteComparableTreesAndDiscardsStaleRefs()
    {
        var service = new ComputerWindowSession(_worker, _clock);
        Task<WindowObservation> Read() => service.ObserveAsync(Owner, 55, true, false, true, default);
        var first = await Read();
        Assert.IsFalse(first.Delta);
        _worker.Next = _worker.Next with { Controls = [Node("a"), Node("c")] };
        var second = await Read();
        Assert.AreEqual(Window, _worker.Last!.Approved);
        Assert.IsTrue(second.Delta);
        Assert.AreEqual("b", second.Removed!.Single());
        Assert.IsEmpty(second.Rows!);
        Assert.AreEqual(ComputerCompletion.Blocked,
            (await service.ActAsync(Owner, first.SnapshotId!, "b", "invoke", null, default)).Completion);
        _worker.Next = _worker.Next with { Incomplete = true };
        Assert.IsFalse((await Read()).Delta);
        _worker.Next = _worker.Next with { Incomplete = false };
        Assert.IsFalse((await Read()).Delta);
        _worker.Next = _worker.Next with { Window = Window with { Started = 105 } };
        Assert.IsNull((await Read()).SnapshotId);
        Assert.AreEqual(0, _worker.Writes);
    }

    [TestMethod]
    public async Task NarrowGrantCannotSilentlyAddImagesAndExpiresWithoutRenewal()
    {
        var service = new ComputerWindowSession(_worker, _clock);
        await service.ObserveAsync(Owner, 55, true, false, false, default);
        await service.ObserveAsync(Owner, 55, true, true, false, default);
        Assert.IsNull(_worker.Last!.Approved);
        _clock.Now = _clock.Now.AddMinutes(2);
        await service.ObserveAsync(Owner, 55, true, true, false, default);
        Assert.IsNotNull(_worker.Last!.Approved);
        _clock.Now = _clock.Now.AddMinutes(1);
        await service.ObserveAsync(Owner, 55, true, true, false, default);
        Assert.IsNull(_worker.Last!.Approved);
    }

    [TestMethod]
    public async Task BoundedFramesRejectOversizeAndTruncation()
    {
        using var stream = new MemoryStream();
        await WindowProtocol.WriteAsync(stream, Window, 4096, default);
        stream.Position = 0;
        Assert.AreEqual(Window, await WindowProtocol.ReadAsync<WindowStamp>(stream, 4096, default));
        stream.Position = 0;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => WindowProtocol.ReadAsync<WindowStamp>(stream, 1, default));
        stream.SetLength(8);
        stream.Position = 0;
        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => WindowProtocol.ReadAsync<WindowStamp>(stream, 4096, default));
    }

    [TestMethod]
    public void ConnectionOnlyReferencesContractsAndFramework()
    {
        foreach (var name in typeof(ComputerWindowSession).Assembly.GetReferencedAssemblies().Select(x => x.Name!))
            Assert.IsTrue(name.StartsWith("System.", StringComparison.Ordinal) || name == "Pudding.Contracts", name);
    }
}
