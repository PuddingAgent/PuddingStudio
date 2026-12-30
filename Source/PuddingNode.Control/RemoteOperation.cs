using System.Runtime.CompilerServices;
using Google.Protobuf;
using PuddingExecution.Contracts;
using PuddingNode.Broker;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Control;

internal sealed class RemoteOperation(NodeControl control, RemoteNode remote, ExecutionCall call, Wire.ToolCall request) : IExecutionStream
{
    private readonly TaskCompletionSource<Wire.OperationReceipt> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<OutputChunk> _chunks = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _bytes;
    internal Wire.ToolCall Request => request;
    internal bool IsCli => request.Tool.StartsWith("cli.session.", StringComparison.Ordinal);
    internal bool Checkpointed => IsCli || request.Tool == "run_command";
    internal ulong Through { get { lock (_chunks) return (ulong)_chunks.Count; } }
    internal DateTimeOffset LeaseUntil => IsCli && Deadline < control.Now.AddMinutes(15)
        ? control.Now.AddMinutes(15) : Deadline;
    internal bool AlreadySaved(Wire.OutputChunk chunk)
    {
        lock (_chunks)
            return chunk.Seq == (ulong)_chunks.Count && chunk.Seq != 0 &&
                (int)_chunks[^1].Kind + 1 == (int)chunk.Kind && _chunks[^1].Data.Span.SequenceEqual(chunk.Data.Span);
    }
    internal StageLease Lease => remote.Lease;
    internal NodeId Node => remote.Lease.PrimaryNodeId;
    internal string Workspace => remote.Workspace;
    internal string Agent => remote.Agent;
    internal string? TaskId => remote.TaskId;
    internal DateTimeOffset? StartedAt { get; init; } = control.Now;
    internal DateTimeOffset Deadline => call.Deadline;
    public OperationId OperationId => call.OperationId;
    public bool Done => _completion.Task.IsCompleted;

    internal bool Append(Wire.OutputChunk chunk, Action<Wire.OutputChunk>? persist = null)
    {
        lock (_chunks)
        {
            if (Done || chunk.OpId != OperationId.Value || chunk.Seq != (ulong)_chunks.Count + 1
                || chunk.Kind is < Wire.OutputKind.Stdout or > Wire.OutputKind.HubRequest
                || _chunks.Count >= 8192 || _bytes + chunk.Data.Length > 8 * 1024 * 1024) return false;
            persist?.Invoke(chunk);
            _bytes += chunk.Data.Length;
            _chunks.Add(new(chunk.Seq, (OutputKind)((int)chunk.Kind - 1), chunk.Data.Memory));
            _changed.TrySetResult();
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    internal void Complete(Wire.OperationReceipt receipt)
    {
        lock (_chunks)
        {
            if (_completion.TrySetResult(receipt)) control.RecordCompletion(this, receipt);
            _changed.TrySetResult();
        }
    }

    internal void Fail(string reason, Action<Wire.OperationReceipt>? persist = null, Wire.Status status = Wire.Status.Unknown)
    {
        if (Done) return;
        var receipt = new Wire.OperationReceipt
            { OpId = OperationId.Value, Status = status, LastSeq = Through, ErrorCode = reason };
        if (Checkpointed) persist?.Invoke(receipt);
        Complete(receipt);
    }

    public async IAsyncEnumerable<OutputChunk> ReadAsync(ulong afterSequence,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int index = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task? wait = null;
            OutputChunk? next = null;
            lock (_chunks)
            {
                if (index < _chunks.Count) next = _chunks[index++];
                else if (Done) yield break;
                else wait = _changed.Task;
            }
            if (wait != null) await wait.WaitAsync(cancellationToken);
            if (next != null && next.Sequence > afterSequence) yield return next;
        }
    }

    internal Task<Wire.OperationReceipt> ReceiptAsync(CancellationToken ct) => _completion.Task.WaitAsync(ct);

    public async ValueTask<OperationReceipt> WaitAsync(CancellationToken cancellationToken)
    {
        var r = await ReceiptAsync(cancellationToken);
        return new(OperationId, (OperationState)(int)r.Status, r.LastSeq, r.HasExitCode ? r.ExitCode : null,
            string.IsNullOrEmpty(r.ErrorCode) ? null : r.ErrorCode);
    }

    public ValueTask CancelAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        control.Cancel(this);
        return ValueTask.CompletedTask;
    }
}

public sealed partial class NodeControl
{
    private readonly Dictionary<OperationId, RemoteOperation> _operations = [];
    private readonly Dictionary<NodeId, RemoteNode> _edits = [];

    internal void BeginEdit(RemoteNode remote)
    {
        lock (_gate)
        {
            var node = remote.Lease.PrimaryNodeId;
            if (Busy(node) || !_edits.TryAdd(node, remote))
                throw new NodeUnavailableException("此节点有未结束的操作，请稍后重试。") { ErrorCode = "node.busy" };
        }
    }

    internal void EndEdit(RemoteNode remote)
    {
        lock (_gate) _edits.Remove(remote.Lease.PrimaryNodeId);
    }

    private bool Busy(NodeId node, string? exceptAgent = null) =>
        _edits.TryGetValue(node, out var editing) && editing.Agent != exceptAgent ||
        _operations.Values.Any(op => op.Node == node && op.Agent != exceptAgent && !op.Done);

    public DateTimeOffset DeadlineFor(OperationId id)
    {
        lock (_gate) return _operations.GetValueOrDefault(id)?.Deadline ?? _registry.SavedDeadline(id) ?? Now.AddMinutes(15);
    }

    internal bool Cancel(RemoteOperation op)
    {
        lock (_gate)
            return !op.Done && _links.TryGetValue(op.Node, out var link) &&
                _broker.Cancel(link, op.OperationId, "cancelled");
    }

    internal IExecutionStream Attach(RemoteNode remote, OperationId id)
    {
        lock (_gate)
            return FindOperation(remote, id) ?? throw new NodeUnavailableException("找不到当前节点的会话。");
    }

    internal RemoteOperation Dispatch(RemoteNode remote, ExecutionCall call, string tool, ByteString json)
    {
        lock (_gate)
        {
            var node = remote.Lease.PrimaryNodeId;
            if (_edits.TryGetValue(node, out var editing) && editing != remote)
                throw new NodeUnavailableException("节点正在编辑文件，请稍后重试。") { ErrorCode = "node.busy" };
            if (Resolve(remote.Workspace, remote.Agent, remote.TaskId)?.Lease != remote.Lease)
                throw new NodeUnavailableException("工作节点已变更，请重新发起操作。");
            var request = new Wire.ToolCall
            {
                Tool = tool, Arguments = json, ReadOnlyIdempotent = call.IsReadOnlyIdempotent,
                DeadlineUnixMs = call.Deadline.ToUnixTimeMilliseconds(),
                Lease = new() { WorkspaceId = remote.Workspace, SlotId = remote.Lease.WorktreeSlotId,
                    LeaseId = remote.Lease.LeaseId }
            };
            // A completed command can be read after its execution deadline, never dispatched again.
            if (FindOperation(remote, call.OperationId) is { } existing)
            {
                if (!existing.Request.Equals(request))
                    throw new NodeUnavailableException("该操作编号已用于其他请求。");
                return existing;
            }
            var timeout = call.Deadline - Now;
            if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromDays(1))
                throw new NodeUnavailableException("操作截止时间无效。");
            var link = _links[node];
            if (!link.Supports(request))
                throw new NodeUnavailableException("当前节点不支持此工具，请升级节点或选择其他节点。")
                    { ErrorCode = "node.tool_unsupported" };
            var op = new RemoteOperation(this, remote, call, request);
            var pending = _operations.Values.Where(o => o.Node == node && !o.Done).ToArray();
            if (pending.Any(o => o.Lease != remote.Lease))
                throw new NodeUnavailableException("此节点正在执行另一任务，请稍后重试。") { ErrorCode = "node.busy" };
            var expires = pending.Select(o => o.LeaseUntil).Append(op.LeaseUntil).Max();
            if (!_broker.UpdateLease(link, new() { Lease = request.Lease, ExpiresUnixMs = expires.ToUnixTimeMilliseconds() }))
                throw new NodeUnavailableException("节点暂时无法接收操作。");
            // Once Execute might have escaped, even a zero-output checkpoint permits only Resume.
            if (op.Checkpointed) _registry.Reserve(op, Now);
            var dispatched = _broker.Dispatch(link, call.OperationId, request);
            if (dispatched.Kind is not (DispatchKind.Started or DispatchKind.Attached or DispatchKind.Replayed))
            {
                if (op.Checkpointed) _registry.ForgetRejected(op.OperationId);
                throw new NodeUnavailableException($"节点拒绝操作 ({dispatched.Kind})。");
            }
            if (dispatched.Receipt is { LastSeq: > 0, Result.Length: 0 })
                throw new NodeUnavailableException("该操作已完成，输出缓存已过期。");
            // A broker replay is not a new completion for the management history.
            if (dispatched.Receipt != null) op.Complete(dispatched.Receipt);
            _operations[op.OperationId] = op;
            _ = ExpireAsync(op, timeout);
            return op;
        }
    }

    // Resume only controller-owned operations. The original sealed payload and opId are unchanged.
    private void Resume(NodeConnection link)
    {
        var pending = _operations.Values.Where(op => op.Node == link.Id && !op.Done && op.Deadline > Now).ToArray();
        if (pending.Length == 0) return;
        Renew(link, pending);
        foreach (var op in pending)
        {
            var result = _broker.Dispatch(link, op.OperationId, op.Request);
            if (result.Kind == DispatchKind.Replayed) op.Complete(result.Receipt!);
            else if (result.Kind != DispatchKind.Attached) op.Fail("无法续接远端操作，结果未知。", _registry.Save);
        }
    }

    private void Renew(NodeConnection link, RemoteOperation[] pending)
    {
        if (pending.Length != 0)
            _broker.UpdateLease(link, new() { Lease = pending[0].Request.Lease,
                ExpiresUnixMs = pending.Max(o => o.LeaseUntil).ToUnixTimeMilliseconds() });
    }

    private async Task ExpireAsync(RemoteOperation op, TimeSpan timeout)
    {
        try { await op.ReceiptAsync(default).WaitAsync(timeout, _clock); }
        catch (TimeoutException)
        {
            lock (_gate)
            {
                Cancel(op);
                if (op.IsCli) op.Fail("node.deadline", _registry.Save, Wire.Status.Cancelled);
                else op.Fail("超过操作截止时间，远端结果未知。", _registry.Save);
            }
        }
        // Keep a short attach window. The broker retains terminal receipts for 24 hours.
        await Task.Delay(TimeSpan.FromMinutes(1), _clock);
        lock (_gate)
            if (_operations.GetValueOrDefault(op.OperationId) == op) _operations.Remove(op.OperationId);
    }

    internal bool Receive(NodeConnection link, Wire.NodeFrame frame)
    {
        var received = _clock.GetTimestamp();
        lock (_gate)
        {
            if (!_broker.Receive(link, frame, received, frame.Receipt == null ? null : PersistReceipt)) return false;
            if (frame.Capabilities is { } snapshot)
                return ApplySnapshot(link, snapshot);
            if (frame.Heartbeat is { } heartbeat)
            {
                var at = Now;
                _registry.Heartbeat(link.Id, at);
                RecordHeartbeat(link, heartbeat, at);
                Renew(link, _operations.Values.Where(op => op.Node == link.Id && !op.Done && op.Deadline > Now).ToArray());
            }
            if (frame.Output is { } chunk)
            {
                var id = new OperationId(chunk.OpId);
                if (_operations.TryGetValue(id, out var op) && op.Checkpointed && op.AlreadySaved(chunk))
                    return _broker.AcknowledgeOutput(link, id, chunk.Seq);
                if (op == null || !op.Append(chunk, op.Checkpointed ? _registry.Save : null))
                {
                    _broker.Cancel(link, id, "output_limit");
                    op?.Fail("输出超限或操作已结束。", _registry.Save);
                    return false;
                }
                return _broker.AcknowledgeOutput(link, id, chunk.Seq);
            }
            return true;
        }
    }

    private void PersistReceipt(Wire.OperationReceipt receipt)
    {
        if (!_operations.TryGetValue(new(receipt.OpId), out var op)) return;
        if (op.Checkpointed) _registry.Save(receipt);
        // Even if the link closes before the ACK is queued, the durable result wins over a timeout.
        op.Complete(receipt);
    }
}
