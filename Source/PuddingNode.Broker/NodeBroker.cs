using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using PuddingExecution.Contracts;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Broker;

/// <summary>控制面内存注册表。所有状态变更（含换代、续租、派发和吊销）在同一把锁下排序。</summary>
public sealed class NodeBroker : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<NodeId, NodeConnection> _connections = [];
    private readonly OperationLedger _ledger = new();
    private readonly INodeAuthenticator _authority;
    private readonly Func<NodeId, NodePolicy?> _lookupPolicy;
    private readonly TimeProvider _clock;
    private readonly BrokerLimits _limits;
    private readonly ITimer _timer;
    private ulong _generation;
    private bool _disposed;

    public event Action<PayloadConflict>? Conflict;

    public NodeBroker(INodeAuthenticator authority, Func<NodeId, NodePolicy?> lookupPolicy, TimeProvider clock,
        BrokerLimits? limits = null, ulong generationFloor = 0)
    {
        _generation = generationFloor;
        _authority = authority;
        _lookupPolicy = lookupPolicy;
        _clock = clock;
        _limits = limits ?? new();
        if (_limits.HeartbeatSeconds == 0 || _limits.HeartbeatSeconds >= _limits.SuspectSeconds
            || _limits.SuspectSeconds >= _limits.FenceSeconds || _limits.MaxFrameBytes < 128
            || _limits.MaxQueuedBytes < _limits.MaxFrameBytes || _limits.MaxInFlightOps is < 1 or > 100000)
            throw new ArgumentOutOfRangeException(nameof(limits));
        _timer = clock.CreateTimer(_ => Sweep(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        _authority.RevocationsChanged += Sweep;
    }

    /// <summary>peer 只能取自已完成双向 TLS 的传输上下文。L2 归属来自受信任策略。</summary>
    public NodeConnection Connect(X509Certificate2 peer, Wire.Hello hello) =>
        Connect(_authority.Authenticate(peer), hello);

    /// <summary>从实际连接获取传输模式和唯一的 authorization 元数据，不能由节点业务帧指定。</summary>
    public NodeConnection Connect(string authorization, Wire.Hello hello, TransportMode transport = TransportMode.Plain)
    {
        const string prefix = "Bearer ";
        Span<byte> token = stackalloc byte[32];
        if (transport is not (TransportMode.Plain or TransportMode.Tls)
            || authorization is null || authorization.Length != prefix.Length + 44
            || !authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !Convert.TryFromBase64Chars(authorization.AsSpan(prefix.Length), token, out var written)
            || written != token.Length)
            throw new UnauthorizedAccessException("缺少有效的节点令牌");
        return Connect(_authority.AuthenticateToken(token, transport), hello);
    }

    private NodeConnection Connect(NodeIdentity identity, Wire.Hello hello)
    {
        if (hello.Version != 1 || hello.CalculateSize() > _limits.MaxFrameBytes)
            throw new InvalidDataException("握手版本或大小无效");
        var tools = new NodeToolSet(hello.ToolProtocolVersion, hello.SupportedTools, hello.ProbeKeys);
        var policy = _lookupPolicy(identity.Id) ?? throw new UnauthorizedAccessException("未登记节点");
        var capabilities = policy.EffectiveCapabilities(hello.Facts.Select(f => new CapabilityTag(f.Key, f.Value)));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = _clock.GetUtcNow();
            if (!_authority.IsValid(identity, now)) throw new UnauthorizedAccessException("节点凭据已吊销或过期");
            if (policy.ParentId is { } parent
                && (!_connections.TryGetValue(parent, out var host) || host.Policy.ParentId != null
                    || parent == identity.Id || Refresh(host, now) != NodeState.Online))
                throw new UnauthorizedAccessException("父节点不可用");
            if (_connections.TryGetValue(identity.Id, out var previous))
                CloseTree(previous, NodeState.Fenced);
            var current = new NodeConnection(identity, checked(++_generation), policy, capabilities, _limits, now,
                _clock, hello.SupportsProbes, tools);
            current.Ping(periodic: true);
            _connections[identity.Id] = current;
            return current;
        }
    }

    public NodeState StateOf(NodeId node)
    {
        lock (_gate)
            return _connections.TryGetValue(node, out var link) ? Refresh(link, _clock.GetUtcNow()) : NodeState.Offline;
    }

    /// <summary>调用方在审批及槽位校验之后派发。幂等键在整个注册表中唯一。</summary>
    public DispatchResult Dispatch(NodeConnection link, OperationId id, Wire.ToolCall call)
    {
        if (call.Lease == null || string.IsNullOrWhiteSpace(call.Lease.LeaseId)
            || string.IsNullOrWhiteSpace(call.Lease.SlotId) || string.IsNullOrWhiteSpace(call.Tool)
            || !link.Policy.Workspaces.Contains(call.Lease.WorkspaceId))
            return new(DispatchKind.InvalidRequest);
        if (call.CalculateSize() > _limits.MaxFrameBytes) return new(DispatchKind.Backpressure);
        var payload = call.ToByteString();
        DispatchResult result;
        DateTimeOffset now;
        lock (_gate)
        {
            now = _clock.GetUtcNow();
            if (!Current(link) || Refresh(link, now) != NodeState.Online)
                return new(DispatchKind.Unavailable);
            _ledger.Purge(now);
            result = _ledger.Start(link, id, call, payload, _limits.MaxInFlightOps);
        }
        if (result.Kind == DispatchKind.InvalidRequest) Conflict?.Invoke(new(link.Id, id, now));
        return result;
    }

    /// <summary>Only from a durable Core checkpoint. The next matching dispatch can only issue Resume.</summary>
    public void RestorePending(NodeId node, OperationId id, Wire.ToolCall request, ulong through)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(request.ToByteArray());
        lock (_gate) _ledger.Restore(node, id, ByteString.CopyFrom(hash), through);
    }

    /// <summary>租约由控制面统一分配或作废，节点心跳不能自行领取租约。</summary>
    public bool UpdateLease(NodeConnection link, Wire.LeaseUpdate update)
    {
        lock (_gate)
            return update.Lease is { } lease && !string.IsNullOrWhiteSpace(lease.LeaseId)
                && !string.IsNullOrWhiteSpace(lease.SlotId) && link.Policy.Workspaces.Contains(lease.WorkspaceId)
                && Current(link) && Refresh(link, _clock.GetUtcNow()) == NodeState.Online
                && link.Enqueue(new() { Lease = update.Clone() });
    }

    public Task<int?>? Ping(NodeConnection link)
    {
        lock (_gate)
            return Current(link) && Refresh(link, _clock.GetUtcNow()) == NodeState.Online
                ? link.Ping(periodic: false) : null;
    }

    public bool Reprobe(NodeConnection link, ulong seq)
    {
        lock (_gate)
            return link.SupportsProbes && Current(link) && Refresh(link, _clock.GetUtcNow()) == NodeState.Online
                && link.Enqueue(new() { Reprobe = new() { Seq = seq } });
    }

    // Only called after the controller matches the response to its pending request.
    public bool RefreshCapabilities(NodeConnection link, Wire.CapabilitiesSnapshot snapshot)
    {
        lock (_gate)
        {
            if (!Current(link) || !link.SupportsProbes) return false;
            try
            {
                var tools = new NodeToolSet(link.ToolProtocolVersion, snapshot.SupportedTools, snapshot.ProbeKeys);
                link.Capabilities = link.Policy.EffectiveCapabilities(
                    snapshot.Facts.Select(f => new CapabilityTag(f.Key, f.Value)));
                link.Tools = tools;
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException) { return false; }
        }
    }

    public bool Cancel(NodeConnection link, OperationId id, string reason)
    {
        lock (_gate)
            return Current(link) && Refresh(link, _clock.GetUtcNow()) == NodeState.Online
                && _ledger.Find(link.Id, id) is { Receipt: null }
                && link.Enqueue(new() { Cancel = new() { OpId = id.Value, Reason = reason } });
    }

    /// <summary>
    /// 单读者逐帧调用。旧流、旧世代、越序或非法回执不传给上层。
    /// Output 返回 true 后，上层保存该片并调用 AcknowledgeOutput，再读取下一帧。
    /// 回执校验通过后先调用 persistReceipt，再发送最终确认。写入失败时仍可续接。
    /// </summary>
    public bool Receive(NodeConnection link, Wire.NodeFrame frame, long? receivedTimestamp = null,
        Action<Wire.OperationReceipt>? persistReceipt = null)
    {
        var received = receivedTimestamp ?? _clock.GetTimestamp();
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (!Current(link) || frame.Generation != link.Generation || frame.CalculateSize() > _limits.MaxFrameBytes
                || Refresh(link, now) is not (NodeState.Online or NodeState.Suspect)) return false;
            switch (frame.BodyCase)
            {
                case Wire.NodeFrame.BodyOneofCase.Pong:
                    if (!link.SupportsProbes) return false;
                    link.Pong(frame.Pong.Seq, received);
                    return true;
                case Wire.NodeFrame.BodyOneofCase.Capabilities:
                    return link.SupportsProbes;
                case Wire.NodeFrame.BodyOneofCase.Heartbeat:
                    link.LastHeartbeat = now;
                    link.State = NodeState.Online;
                    return true;
                case Wire.NodeFrame.BodyOneofCase.Output:
                    var output = frame.Output;
                    if (!TryOperationId(output.OpId, out var outputId)
                        || _ledger.Find(link.Id, outputId) is not { Receipt: null } op
                        || op.PendingGeneration == link.Generation || output.Seq == 0 || output.Seq - 1 != op.Acknowledged) return false;
                    op.PendingGeneration = link.Generation;
                    return true;
                case Wire.NodeFrame.BodyOneofCase.Receipt:
                    var receipt = frame.Receipt;
                    if (receipt.ErrorDetail.Length > 512 || receipt.ErrorDetail.Any(char.IsControl)
                        || !TryOperationId(receipt.OpId, out var receiptId)
                        || !_ledger.Complete(link.Id, receiptId, receipt, now, persistReceipt)) return false;
                    // ACK 丢失时对端可重发相同终态，本地只记一次。
                    return link.Enqueue(new() { Ack = new()
                    {
                        OpId = receipt.OpId, ThroughSeq = receipt.LastSeq, FinalReceipt = true
                    } });
                case Wire.NodeFrame.BodyOneofCase.Degraded:
                    return link.Capabilities.Any(c => c.Key == frame.Degraded.Key);
                default:
                    return false;
            }
        }
    }

    public bool AcknowledgeOutput(NodeConnection link, OperationId id, ulong through)
    {
        lock (_gate)
        {
            if (!Current(link) || Refresh(link, _clock.GetUtcNow()) is not (NodeState.Online or NodeState.Suspect)
                || _ledger.Find(link.Id, id) is not { Receipt: null } op || op.PendingGeneration != link.Generation
                || through == 0 || through - 1 != op.Acknowledged) return false;
            if (!link.Enqueue(new() { Ack = new() { OpId = id.Value, ThroughSeq = through } })) return false;
            op.Acknowledged = through;
            op.PendingGeneration = 0;
            return true;
        }
    }

    private static bool TryOperationId(string value, out OperationId id)
    {
        if (OperationId.IsValid(value))
        {
            id = new(value);
            return true;
        }
        id = null!;
        return false;
    }

    public void Disconnect(NodeConnection link)
    {
        lock (_gate)
            if (Current(link)) CloseTree(link, NodeState.Offline);
    }

    public void Sweep()
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var link in _connections.Values)
            {
                if (Refresh(link, now) == NodeState.Online) link.Ping(periodic: true);
                else link.ExpirePing();
            }
            _ledger.Purge(now);
        }
    }

    private bool Current(NodeConnection link) =>
        !link.Closed.IsCancellationRequested && _connections.GetValueOrDefault(link.Id) == link;

    private NodeState Refresh(NodeConnection link, DateTimeOffset now)
    {
        if (link.Closed.IsCancellationRequested) return link.State;
        if (!_authority.IsValid(link.Identity, now))
            CloseTree(link, NodeState.Revoked);
        else if ((now - link.LastHeartbeat).TotalSeconds >= _limits.FenceSeconds)
            CloseTree(link, NodeState.Fenced);
        else if ((now - link.LastHeartbeat).TotalSeconds >= _limits.SuspectSeconds
            || link.Policy.ParentId is { } parent && Refresh(_connections[parent], now) != NodeState.Online)
        {
            if (!link.Closed.IsCancellationRequested) link.State = NodeState.Suspect;
        }
        else link.State = NodeState.Online;
        return link.State;
    }

    private void CloseTree(NodeConnection link, NodeState reason)
    {
        link.Close(reason);
        foreach (var child in _connections.Values)
            if (child.Policy.ParentId == link.Id && !child.Closed.IsCancellationRequested)
                child.Close(reason);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _authority.RevocationsChanged -= Sweep;
            _timer.Dispose();
            foreach (var link in _connections.Values) link.Close(NodeState.Offline);
            _connections.Clear();
        }
    }
}
