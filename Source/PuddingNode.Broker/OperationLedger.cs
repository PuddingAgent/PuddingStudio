using System.Security.Cryptography;
using Google.Protobuf;
using PuddingExecution.Contracts;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Broker;

public enum DispatchKind { Unavailable, Started, Attached, Replayed, InvalidRequest, Backpressure, Unsupported }
public sealed record DispatchResult(DispatchKind Kind, Wire.OperationReceipt? Receipt = null);
public sealed record PayloadConflict(NodeId Node, OperationId Operation, DateTimeOffset At);

/// <summary>仅由 Broker 在注册表锁内调用。连接断开保留游标及未知结果，绝不因换代重新下发 Execute。</summary>
internal sealed class OperationLedger
{
    internal sealed class Entry(NodeId owner, ByteString hash)
    {
        public NodeId Owner => owner;
        public ByteString Hash => hash;
        public ulong PendingGeneration { get; set; }
        public ulong Acknowledged { get; set; }
        public Wire.OperationReceipt? Receipt { get; set; }
    }

    private readonly Dictionary<OperationId, Entry> _entries = [];
    private readonly Dictionary<NodeId, int> _running = [];
    private readonly PriorityQueue<OperationId, DateTimeOffset> _expiry = new();

    internal void Purge(DateTimeOffset now)
    {
        while (_expiry.TryPeek(out _, out var deadline) && deadline <= now)
            _entries.Remove(_expiry.Dequeue());
    }

    internal Entry? Find(NodeId node, OperationId id) =>
        _entries.TryGetValue(id, out var entry) && entry.Owner == node ? entry : null;

    internal void Restore(NodeId node, OperationId id, ByteString hash, ulong through)
    {
        _entries.Add(id, new(node, hash) { Acknowledged = through });
        _running[node] = _running.GetValueOrDefault(node) + 1;
    }

    internal DispatchResult Start(NodeConnection connection, OperationId id, Wire.ToolCall call, ByteString payload, int limit)
    {
        var hash = ByteString.CopyFrom(SHA256.HashData(payload.Span));
        var node = connection.Id;
        if (_entries.TryGetValue(id, out var entry))
        {
            if (entry.Owner != node || entry.Hash != hash)
                return new(DispatchKind.InvalidRequest, new()
                {
                    OpId = id.Value, Status = Wire.Status.Failed, ErrorCode = "invalid_request"
                });
            if (entry.Receipt != null) return new(DispatchKind.Replayed, entry.Receipt.Clone());
            var resume = new Wire.ResumeOperation { OpId = id.Value, AfterSeq = entry.Acknowledged };
            return new(connection.Enqueue(new() { Resume = resume }) ? DispatchKind.Attached : DispatchKind.Backpressure);
        }

        // Only new executions need support. Resume and replay must survive a capability change.
        if (!connection.Supports(call))
            return new(DispatchKind.Unsupported, new()
            {
                OpId = id.Value, Status = Wire.Status.Failed, ErrorCode = "node.tool_unsupported",
                ErrorDetail = "当前节点不支持此工具，请升级节点或选择其他节点。"
            });
        var count = _running.GetValueOrDefault(node);
        if (count >= limit) return new(DispatchKind.Backpressure);
        var execute = new Wire.ExecuteCommand { OpId = id.Value, Payload = payload, PayloadHash = hash };
        if (!connection.Enqueue(new() { Execute = execute })) return new(DispatchKind.Backpressure);
        _entries.Add(id, new(node, hash));
        _running[node] = count + 1;
        return new(DispatchKind.Started);
    }

    internal bool Complete(NodeId node, OperationId id, Wire.OperationReceipt receipt, DateTimeOffset now,
        Action<Wire.OperationReceipt>? persistReceipt)
    {
        var entry = Find(node, id);
        if (entry == null || entry.Hash != receipt.PayloadHash || entry.Acknowledged != receipt.LastSeq || entry.PendingGeneration != 0
            || receipt.Status is not (Wire.Status.Completed or Wire.Status.Failed or Wire.Status.Cancelled))
            return false;
        if (entry.Receipt != null) return entry.Receipt.Equals(receipt);
        persistReceipt?.Invoke(receipt);
        entry.Receipt = receipt.Clone();
        _running[node]--;
        _expiry.Enqueue(id, now.AddHours(24));
        return true;
    }
}
