using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Pudding.TestCommon;
using PuddingExecution.Contracts;
using PuddingNode.CA;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Broker.Tests;

[Trait("Component", "PuddingNode.Broker")]
public sealed class BrokerTests : IDisposable
{
    private readonly TestTimeProvider _clock = new();
    private readonly X509Certificate2 _root;
    private readonly RevokedNodeRegistry _registry = new();
    private readonly PuddingNodeCA _ca;
    private readonly Dictionary<NodeId, NodePolicy> _policies = [];
    private readonly List<X509Certificate2> _certificates = [];
    private readonly NodeBroker _broker;
    private readonly X509Certificate2 _peer;
    private readonly OperationId _op = OperationId.New();
    private static Wire.Hello Hello => new()
    {
        Version = 1,
        Facts = { new Wire.Capability { Key = "os", Value = "linux" }, new Wire.Capability { Key = "cap.gpu", Value = "true" } }
    };

    private static Wire.ToolCall Call => new()
    {
        Lease = new() { WorkspaceId = "ws", SlotId = "slot", LeaseId = "lease" },
        Tool = "run_command", Arguments = ByteString.CopyFromUtf8("dotnet test")
    };

    public BrokerTests()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        _root = PuddingNodeCA.CreateRoot(signingKey, _clock.GetUtcNow());
        _ca = new(_root, _registry, _clock);
        _peer = Pair();
        _broker = new(_ca, _policies.GetValueOrDefault, _clock);
    }

    private X509Certificate2 Pair(NodeId? parent = null)
    {
        var policy = new NodePolicy("lan", ["ws"], [new("os", "linux")], [],
            IsolationTier.Container, EgressEnforcement.Strict, parentId: parent);
        using var key = NodeCertificates.CreateKey();
        var enrolled = _ca.Enroll(_ca.Invite(policy).Token, NodeCertificates.CreateCsr(key), "device");
        Assert.NotNull(enrolled.Certificate);
        _policies.Add(enrolled.Id, enrolled.Policy);
        _certificates.Add(enrolled.Certificate);
        return enrolled.Certificate;
    }

    private static async Task<Wire.ControlFrame> Read(NodeConnection link) =>
        await link.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

    private async Task<NodeConnection> Connect()
    {
        var link = _broker.Connect(_peer, Hello);
        var ack = await Read(link);
        Assert.Equal(link.Generation, ack.Generation);
        Assert.Equal(15u, ack.HelloAck.HeartbeatSeconds);
        Assert.Equal(45u, ack.HelloAck.SuspectSeconds);
        Assert.Equal(300u, ack.HelloAck.FenceSeconds);
        Assert.Equal(32u, ack.HelloAck.MaxInFlightOps);
        Assert.Equal(4u << 20, ack.HelloAck.MaxFrameBytes);
        Assert.Equal(32u << 20, ack.HelloAck.MaxQueuedBytes);
        Assert.Equal(new CapabilityTag("os", "linux"), Assert.Single(link.Capabilities));
        return link;
    }

    private Wire.NodeFrame Chunk(NodeConnection link, ulong seq) => new()
    {
        Generation = link.Generation, Output = new() { OpId = _op.Value, Seq = seq, Kind = Wire.OutputKind.Stdout }
    };

    private Wire.NodeFrame Terminal(NodeConnection link, ByteString digest, ulong seq = 0) => new()
    {
        Generation = link.Generation, Receipt = new()
        {
            OpId = _op.Value, Status = Wire.Status.Completed, LastSeq = seq, PayloadHash = digest, ExitCode = 0
        }
    };

    private sealed class PingClock : TimeProvider
    {
        public long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    [Fact]
    public async Task IdlePingUsesOnlyDequeueToMatchedPongAndExpiresAcrossTicksAndReconnect()
    {
        var clock = new PingClock();
        using var broker = new NodeBroker(_ca, _policies.GetValueOrDefault, clock);
        var hello = Hello;
        hello.SupportsProbes = true;
        var link = broker.Connect(_peer, hello);
        Assert.NotNull((await Read(link)).HelloAck);
        var joined = broker.Ping(link)!;
        bool Pong(ulong seq) => broker.Receive(link, new() { Generation = link.Generation, Pong = new() { Seq = seq } });
        Assert.True(Pong(1));
        Assert.False(joined.IsCompleted);
        clock.Milliseconds = 3000;
        var ping = (await Read(link)).Ping;
        clock.Milliseconds += 37;
        Assert.True(Pong(ping.Seq + 1));
        Assert.Null(link.RttMs);
        Assert.True(Pong(ping.Seq));
        Assert.Equal(37, await joined.WaitAsync(TimeSpan.FromSeconds(2)));
        clock.Milliseconds = 15000;
        broker.Sweep();
        var second = (await Read(link)).Ping;
        Assert.NotEqual(ping.Seq, second.Seq);
        var pending = broker.Ping(link)!;
        Assert.True(Pong(ping.Seq));
        Assert.False(pending.IsCompleted);
        clock.Milliseconds += 10000;
        broker.Sweep();
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(Pong(second.Seq));
        Assert.Null(link.RttMs);
        var manual = broker.Ping(link)!;
        var third = (await Read(link)).Ping;
        var old = broker.Connect(_peer, Hello);
        Assert.Null(await manual.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(Pong(third.Seq));
        Assert.Null(broker.Ping(old));
        Assert.False(broker.Reprobe(old, 1));
        Assert.Null(old.RttMs);
    }

    [Fact]
    public async Task FailedReceiptCommitLeavesOnlyResumeAndDoesNotAcknowledge()
    {
        var link = await Connect();
        Assert.Equal(DispatchKind.Started, _broker.Dispatch(link, _op, Call).Kind);
        var hash = (await Read(link)).Execute.PayloadHash;
        var terminal = Terminal(link, hash);
        Assert.False(_broker.Receive(link, Terminal(link, hash, 1), persistReceipt: _ => Assert.Fail("Unvalidated receipt")));
        Assert.Throws<IOException>(() => _broker.Receive(link, terminal, persistReceipt: _ => throw new IOException()));
        Assert.Equal(DispatchKind.Attached, _broker.Dispatch(link, _op, Call).Kind);
        Assert.Equal(_op.Value, (await Read(link)).Resume.OpId);
        var writes = 0;
        Assert.True(_broker.Receive(link, terminal, persistReceipt: _ => writes++));
        Assert.True((await Read(link)).Ack.FinalReceipt);
        Assert.True(_broker.Receive(link, terminal, persistReceipt: _ => writes++));
        Assert.True((await Read(link)).Ack.FinalReceipt);
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task SuspectFreezesDispatchHeartbeatRestoresAndFenceIsFinal()
    {
        var link = await Connect();
        var beat = new Wire.NodeFrame { Generation = link.Generation, Heartbeat = new() };
        _clock.Advance(TimeSpan.FromSeconds(44));
        Assert.Equal(NodeState.Online, _broker.StateOf(link.Id));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(NodeState.Suspect, _broker.StateOf(link.Id));
        Assert.Equal(DispatchKind.Unavailable, _broker.Dispatch(link, _op, Call).Kind);
        Assert.True(_broker.Receive(link, beat));
        Assert.Equal(NodeState.Online, _broker.StateOf(link.Id));
        _clock.Advance(TimeSpan.FromSeconds(300));
        Assert.False(_broker.Receive(link, beat));
        Assert.True(link.Closed.IsCancellationRequested);
        Assert.Equal(NodeState.Fenced, _broker.StateOf(link.Id));
        Assert.True((await Connect()).Generation > link.Generation);
    }

    [Fact]
    public async Task OldConnectionAndStaleFramesCannotAffectNewGeneration()
    {
        var old = await Connect();
        _broker.Dispatch(old, _op, Call);
        var hash = (await Read(old)).Execute.PayloadHash;
        var current = await Connect();
        Assert.True(old.Closed.IsCancellationRequested);
        Assert.False(_broker.Receive(current, Terminal(old, hash)));
        Assert.False(_broker.Receive(old, Terminal(current, hash)));
        Assert.False(_broker.Receive(old, Chunk(old, 1)));
        _broker.Disconnect(old);
        Assert.Equal(NodeState.Online, _broker.StateOf(current.Id));
        Assert.Equal(DispatchKind.Attached, _broker.Dispatch(current, _op, Call).Kind);
        Assert.Equal(0ul, (await Read(current)).Resume.AfterSeq);
    }

    /// <summary>通过公开派发入口验证 OperationLedger 在断流、回放及保留期到期时的行为。</summary>
    [Fact]
    public async Task ResumeOnlyAfterAcknowledgedOutputAndReplayImmutableTerminalFor24Hours()
    {
        var link = await Connect();
        Assert.Equal(DispatchKind.Started, _broker.Dispatch(link, _op, Call).Kind);
        var execute = (await Read(link)).Execute;
        Assert.Equal(Call, Wire.ToolCall.Parser.ParseFrom(execute.Payload));
        Assert.Equal(SHA256.HashData(execute.Payload.Span), execute.PayloadHash.ToByteArray());
        Assert.False(_broker.Receive(link, Chunk(link, 2)));
        Assert.False(_broker.AcknowledgeOutput(link, _op, 1));
        Assert.True(_broker.Receive(link, Chunk(link, 1)));
        Assert.False(_broker.Receive(link, Chunk(link, 1)));
        Assert.True(_broker.AcknowledgeOutput(link, _op, 1));
        Assert.Equal(1ul, (await Read(link)).Ack.ThroughSeq);
        Assert.True(_broker.Receive(link, Chunk(link, 2)));
        _broker.Disconnect(link);
        Assert.Equal(DispatchKind.Unavailable, _broker.Dispatch(link, _op, Call).Kind);

        var next = await Connect();
        Assert.Equal(DispatchKind.Attached, _broker.Dispatch(next, _op, Call).Kind);
        Assert.Equal(1ul, (await Read(next)).Resume.AfterSeq);
        Assert.False(_broker.AcknowledgeOutput(next, _op, 2));
        Assert.False(_broker.Receive(next, Terminal(next, execute.PayloadHash, 2)));
        Assert.True(_broker.Receive(next, Chunk(next, 2)));
        Assert.True(_broker.AcknowledgeOutput(next, _op, 2));
        Assert.Equal(2ul, (await Read(next)).Ack.ThroughSeq);
        Assert.False(_broker.Receive(next, Terminal(next, ByteString.Empty, 2)));
        var terminal = Terminal(next, execute.PayloadHash, 2);
        Assert.True(_broker.Receive(next, terminal));
        Assert.True((await Read(next)).Ack.FinalReceipt);
        terminal.Receipt.ExitCode = 55;
        Assert.False(_broker.Receive(next, terminal));
        _clock.Advance(TimeSpan.FromHours(23));
        DispatchResult replay = _broker.Dispatch(await Connect(), _op, Call);
        Assert.Equal(DispatchKind.Replayed, replay.Kind);
        Assert.Equal(0, replay.Receipt!.ExitCode);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(DispatchKind.Started, _broker.Dispatch(await Connect(), _op, Call).Kind);
    }

    [Fact]
    public async Task OnlyOneConcurrentDispatchStartsAndChangedArgumentsOrLeaseAreAudited()
    {
        var link = await Connect();
        var decisions = Enumerable.Range(0, 16).AsParallel().Select(_ => _broker.Dispatch(link, _op, Call)).ToList();
        Assert.Single(decisions, d => d.Kind == DispatchKind.Started);
        Assert.Equal(15, decisions.Count(d => d.Kind == DispatchKind.Attached));
        var conflict = new List<PayloadConflict>();
        _broker.Conflict += conflict.Add;
        var changed = Call;
        changed.Arguments = ByteString.CopyFromUtf8("other");
        var rejected = _broker.Dispatch(link, _op, changed);
        Assert.Equal(DispatchKind.InvalidRequest, rejected.Kind);
        Assert.Equal("invalid_request", rejected.Receipt!.ErrorCode);
        changed = Call;
        changed.Lease.LeaseId = "new-lease";
        Assert.Equal(DispatchKind.InvalidRequest, _broker.Dispatch(link, _op, changed).Kind);
        var other = _broker.Connect(Pair(), Hello);
        Assert.Equal(DispatchKind.InvalidRequest, _broker.Dispatch(other, _op, Call).Kind);
        Assert.Equal(3, conflict.Count);
        Assert.All(conflict, c => Assert.Equal(_op, c.Operation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevocationCutsParentAndChildInUnderOneSecondAndRejectsReconnect(bool serialOnly)
    {
        var link = await Connect();
        var childCert = Pair(link.Id);
        var child = _broker.Connect(childCert, Hello);
        var other = _broker.Connect(Pair(), Hello);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = link.Closed.Register(() => stopped.TrySetResult());
        var started = Stopwatch.GetTimestamp();
        if (serialOnly) _registry.RevokeSerial(_peer.SerialNumber);
        else _registry.Revoke(link.Id);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(1));
        Assert.True(child.Closed.IsCancellationRequested);
        Assert.False(other.Closed.IsCancellationRequested);
        Assert.Equal(NodeState.Revoked, _broker.StateOf(child.Id));
        Assert.Throws<UnauthorizedAccessException>(() => _broker.Connect(_peer, Hello));
        Assert.Throws<UnauthorizedAccessException>(() => _broker.Connect(childCert, Hello));
        Assert.Equal(DispatchKind.Unavailable, _broker.Dispatch(link, _op, Call).Kind);
    }

    [Fact]
    public async Task BackpressureDoesNotReserveRejectedOperationAndCancelStillFlows()
    {
        using var limited = new NodeBroker(_ca, _policies.GetValueOrDefault, _clock,
            new(MaxInFlightOps: 1, MaxFrameBytes: 256, MaxQueuedBytes: 256));
        var link = limited.Connect(_peer, Hello);
        await Read(link);
        var huge = Call;
        huge.Arguments = ByteString.CopyFrom(new byte[257]);
        Assert.Equal(DispatchKind.Backpressure, limited.Dispatch(link, _op, huge).Kind);
        Assert.Equal(DispatchKind.Started, limited.Dispatch(link, _op, Call).Kind);
        var next = OperationId.New();
        Assert.Equal(DispatchKind.Backpressure, limited.Dispatch(link, next, Call).Kind);
        var hash = (await Read(link)).Execute.PayloadHash;
        Assert.True(limited.Cancel(link, _op, "stop"));
        Assert.Equal(_op.Value, (await Read(link)).Cancel.OpId);
        Assert.True(limited.Receive(link, Terminal(link, hash)));
        Assert.Equal(DispatchKind.Started, limited.Dispatch(link, next, Call).Kind);
    }

    [Fact]
    public async Task RevocationTakesEffectBeforePersistenceCompletes()
    {
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var registry = new RevokedNodeRegistry(persist: _ =>
        {
            saving.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
        });
        var ca = new PuddingNodeCA(_root, registry, _clock);
        using var broker = new NodeBroker(ca, _policies.GetValueOrDefault, _clock);
        var link = broker.Connect(_peer, Hello);
        var write = Task.Run(() => registry.Revoke(link.Id));
        try
        {
            await saving.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(link.Closed.IsCancellationRequested);
            Assert.Throws<UnauthorizedAccessException>(() => broker.Connect(_peer, Hello));
        }
        finally
        {
            release.Set();
            await write;
        }
    }

    [Fact]
    public async Task LeaseIsBoundToWorkspaceAndQueuedByValue()
    {
        var link = await Connect();
        var update = new Wire.LeaseUpdate { Lease = Call.Lease, Fenced = true };
        Assert.True(_broker.UpdateLease(link, update));
        update.Lease.WorkspaceId = "other";
        Assert.False(_broker.UpdateLease(link, update));
        Assert.Equal("ws", (await Read(link)).Lease.Lease.WorkspaceId);
        var wrong = Call;
        wrong.Lease.WorkspaceId = "other";
        Assert.Equal(DispatchKind.InvalidRequest, _broker.Dispatch(link, _op, wrong).Kind);
    }

    [Fact]
    public async Task HotReloadCutsStreamAndRefusesFurtherFrames()
    {
        var link = await Connect();
        var elsewhere = new RevokedNodeRegistry();
        elsewhere.RevokeSerial(_peer.SerialNumber);
        _registry.Reload(elsewhere.Snapshot);
        Assert.True(link.Closed.IsCancellationRequested);
        Assert.False(_broker.Receive(link, new() { Generation = link.Generation, Heartbeat = new() }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => link.ReadAsync().AsTask());
    }

    [Fact]
    public async Task QueueRejectsExcessBytesEvenWhenOperationLimitHasRoom()
    {
        using var small = new NodeBroker(_ca, _policies.GetValueOrDefault, _clock,
            new(MaxFrameBytes: 256, MaxQueuedBytes: 256));
        var link = small.Connect(_peer, Hello);
        await Read(link);
        var call = Call;
        call.Arguments = ByteString.CopyFrom(new byte[80]);
        Assert.Equal(DispatchKind.Started, small.Dispatch(link, _op, call).Kind);
        var second = OperationId.New();
        Assert.Equal(DispatchKind.Backpressure, small.Dispatch(link, second, call).Kind);
        await Read(link);
        Assert.Equal(DispatchKind.Started, small.Dispatch(link, second, call).Kind);
    }

    public void Dispose()
    {
        _broker.Dispose();
        foreach (var certificate in _certificates) certificate.Dispose();
        _root.Dispose();
    }
}
