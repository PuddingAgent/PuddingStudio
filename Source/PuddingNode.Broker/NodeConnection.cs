using System.Collections.Frozen;
using System.Threading.Channels;
using PuddingExecution.Contracts;
using PuddingNode.CA;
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
    public FrozenSet<CapabilityTag> Capabilities { get; }
    public CancellationToken Closed => _closed.Token;
    internal CertificateIdentity Identity { get; }
    internal NodePolicy Policy { get; }
    internal DateTimeOffset LastHeartbeat { get; set; }
    internal NodeState State { get; set; } = NodeState.Online;

    internal NodeConnection(CertificateIdentity identity, ulong generation, NodePolicy policy,
        FrozenSet<CapabilityTag> capabilities, BrokerLimits limits, DateTimeOffset now)
    {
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
        return frame;
    }

    internal void Close(NodeState reason)
    {
        State = reason;
        // 立即置位，但绝不在注册表锁内同步执行传输回调。
        _ = _closed.CancelAsync();
        _frames.Writer.TryComplete();
        while (_frames.Reader.TryRead(out _)) { }
    }
}
