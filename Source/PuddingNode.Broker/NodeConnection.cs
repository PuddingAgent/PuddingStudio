using System.Collections.Frozen;
using System.Threading.Channels;
using PuddingExecution.Contracts;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Broker;

public sealed record BrokerLimits(uint HeartbeatSeconds = 15, uint SuspectSeconds = 45, uint FenceSeconds = 300,
    int MaxFrameBytes = 4 * 1024 * 1024, int MaxInFlightOps = 32, int MaxQueuedBytes = 32 * 1024 * 1024)
{
    internal HelloAck ToAck() => new()
    {
        Version = 1, HeartbeatSeconds = HeartbeatSeconds, SuspectSeconds = SuspectSeconds,
        FenceSeconds = FenceSeconds, MaxFrameBytes = (uint)MaxFrameBytes,
        MaxInFlightOps = (uint)MaxInFlightOps, MaxQueuedBytes = (uint)MaxQueuedBytes
    };
}

/// <summary>传输适配器把 Closed 绑定到双向流终止，入站帧交由 NodeBroker.Receive 校验。</summary>
public interface INodeTransportChannel
{
    CancellationToken Closed { get; }
    ValueTask<ControlFrame> ReadAsync(CancellationToken cancellationToken = default);
}

/// <summary>每个世代独享有界出站队列，关闭时废弃所有未发送的命令。</summary>
public sealed class NodeConnection : INodeTransportChannel
{
    private readonly Channel<ControlFrame> _frames;
    private readonly CancellationTokenSource _closed = new();
    private readonly BrokerLimits _limits;
    private int _queuedBytes;

    public NodeId Id => Identity.Id;
    public ulong Generation { get; }
    public FrozenSet<CapabilityTag> Capabilities { get; internal set; }
    public bool SupportsProbes { get; }
    public bool Revoked => State == NodeState.Revoked;
    internal NodeToolSet Tools { get; set; }
    public uint ToolProtocolVersion => Tools.Version;
    public FrozenSet<string> SupportedTools => Tools.Names;
    public FrozenSet<string> ProbeKeys => Tools.Probes;
    public bool Supports(ToolCall call) => Tools.Supports(call);
    private volatile int _rtt = -1;
    public int? RttMs => _rtt is >= 0 and var ms ? ms : null;
    private long? _lastPing;
    private readonly TimeProvider _clock;
    private ulong _sequence;
    private volatile PendingPing? _ping;

    private sealed class PendingPing(ulong seq)
    {
        public ulong Seq { get; } = seq;
        public long Sent = long.MinValue;
        public TaskCompletionSource<int?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public CancellationToken Closed => _closed.Token;
    internal NodeIdentity Identity { get; }
    internal NodePolicy Policy { get; }
    internal DateTimeOffset LastHeartbeat { get; set; }
    internal NodeState State { get; set; } = NodeState.Online;

    internal NodeConnection(NodeIdentity identity, ulong generation, NodePolicy policy,
        FrozenSet<CapabilityTag> capabilities, BrokerLimits limits, DateTimeOffset now,
        TimeProvider clock, bool supportsProbes, NodeToolSet tools)
    {
        _clock = clock;
        SupportsProbes = supportsProbes;
        Tools = tools;
        Identity = identity;
        Generation = generation;
        Policy = policy;
        Capabilities = capabilities;
        LastHeartbeat = now;
        _limits = limits;
        _frames = Channel.CreateBounded<ControlFrame>(limits.MaxInFlightOps * 4 + 1);
        Enqueue(new() { HelloAck = limits.ToAck() });
    }

    // 单写者由注册表锁保证。失败时不登记新操作，调用方可按背压重试。
    internal bool Enqueue(ControlFrame frame)
    {
        frame.Generation = Generation;
        var size = frame.CalculateSize();
        if (size > _limits.MaxFrameBytes || size > _limits.MaxQueuedBytes - Volatile.Read(ref _queuedBytes))
            return false;
        Interlocked.Add(ref _queuedBytes, size);
        if (_frames.Writer.TryWrite(frame)) return true;
        Interlocked.Add(ref _queuedBytes, -size);
        return false;
    }

    public async ValueTask<ControlFrame> ReadAsync(CancellationToken cancellationToken = default)
    {
        Closed.ThrowIfCancellationRequested();
        var frame = await _frames.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Add(ref _queuedBytes, -frame.CalculateSize());
        Closed.ThrowIfCancellationRequested();
        // Timestamp on dequeue, never include time waiting behind tool output or lease updates.
        if (frame.Ping is { } ping && _ping is { } pending && pending.Seq == ping.Seq)
            Volatile.Write(ref pending.Sent, _clock.GetTimestamp());
        return frame;
    }

    // Broker lock serializes requests, replies and timeouts. Only the stream writer stamps Sent.
    internal Task<int?>? Ping(bool periodic)
    {
        if (!SupportsProbes) return null;
        ExpirePing();
        if (_ping != null) return _ping.Result.Task;
        if (periodic && _lastPing is long last && _clock.GetElapsedTime(last) < TimeSpan.FromSeconds(15)) return null;
        var pending = _ping = new(++_sequence);
        if (!Enqueue(new() { Ping = new() { Seq = pending.Seq } }))
        {
            _ping = null;
            return null;
        }
        _lastPing = _clock.GetTimestamp();
        return pending.Result.Task;
    }

    internal void ExpirePing()
    {
        if (_ping != null && _lastPing is long last && _clock.GetElapsedTime(last) >= TimeSpan.FromSeconds(10))
        {
            _rtt = -1;
            _ping.Result.TrySetResult(null);
            _ping = null;
        }
    }

    internal void Pong(ulong seq, long received)
    {
        ExpirePing();
        if (_ping is not { } pending || seq != pending.Seq) return;
        var sent = Volatile.Read(ref pending.Sent);
        if (sent == long.MinValue || received < sent) return;
        _rtt = (int)Math.Round(_clock.GetElapsedTime(sent, received).TotalMilliseconds);
        pending.Result.TrySetResult(RttMs);
        _ping = null;
    }

    internal void Close(NodeState reason)
    {
        State = reason;
        _ping?.Result.TrySetResult(null);
        _ping = null;
        _rtt = -1;
        // 立即置位，但绝不在注册表锁内同步执行传输回调。
        _ = _closed.CancelAsync();
        _frames.Writer.TryComplete();
        while (_frames.Reader.TryRead(out _)) { }
    }
}
