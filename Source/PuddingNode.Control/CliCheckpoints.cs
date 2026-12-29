using Google.Protobuf;
using PuddingExecution.Contracts;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Control;

// Only the Core registry stores CLI frames. Never infer ownership or progress from Hello.
internal sealed partial class NodeRegistry
{
    public void ReserveCli(RemoteOperation op, DateTimeOffset now)
    {
        Execute("DELETE FROM cli_ops WHERE expires <= $p0", now.ToUnixTimeMilliseconds());
        Execute("INSERT INTO cli_ops(id,node,agent,task,request,expires) VALUES($p0,$p1,$p2,$p3,$p4,$p5)",
            op.OperationId.Value, op.Node.ToString(), op.Agent, op.TaskId, op.Request.ToByteArray(),
            op.Deadline.AddHours(24).ToUnixTimeMilliseconds());
    }

    public void ForgetCli(OperationId id) => Execute("DELETE FROM cli_ops WHERE id=$p0", id.Value);

    public void Save(Wire.OutputChunk chunk) =>
        Execute("INSERT INTO cli_output VALUES($p0,$p1,$p2)", chunk.OpId, checked((long)chunk.Seq), chunk.ToByteArray());

    public void Save(Wire.OperationReceipt receipt) =>
        Execute("UPDATE cli_ops SET receipt=$p1 WHERE id=$p0", receipt.OpId, receipt.ToByteArray());

    public List<OperationId> PendingCli()
    {
        using var cmd = Command("SELECT id FROM cli_ops WHERE receipt IS NULL");
        using var reader = cmd.ExecuteReader();
        List<OperationId> ids = [];
        while (reader.Read()) ids.Add(new(reader.GetString(0)));
        return ids;
    }

    public RemoteOperation? LoadCli(NodeControl control, OperationId id, out ulong through)
    {
        through = 0;
        using var cmd = Command("SELECT node,agent,task,request,receipt FROM cli_ops WHERE id=$p0", id.Value);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return null;
        var request = Wire.ToolCall.Parser.ParseFrom((byte[])row[3]);
        var node = new NodeId(Guid.Parse(row.GetString(0)));
        var remote = new RemoteNode(control, request.Lease.WorkspaceId, row.GetString(1),
            row.IsDBNull(2) ? null : row.GetString(2), node,
            new("unknown", "unknown", "unknown", [], [], ConcurrencyMode.SingleAgentExclusive));
        var result = new RemoteOperation(control, remote,
            new(id, DateTimeOffset.FromUnixTimeMilliseconds(request.DeadlineUnixMs)), request);
        using var output = Command("SELECT chunk FROM cli_output WHERE id=$p0 ORDER BY seq", id.Value);
        using var chunks = output.ExecuteReader();
        while (chunks.Read())
        {
            var chunk = Wire.OutputChunk.Parser.ParseFrom((byte[])chunks[0]);
            if (chunk.Seq != ++through || !result.Append(chunk)) throw new InvalidDataException();
        }
        if (!row.IsDBNull(4)) result.Complete(Wire.OperationReceipt.Parser.ParseFrom((byte[])row[4]));
        return result;
    }
}

public sealed partial class NodeControl
{
    private TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // An approval can finish while the node is reconnecting. Keep the decision in Core
    // and recheck the same binding and live parent before sending it.
    internal async ValueTask<IExecutionStream> ReplyCliAsync(RemoteNode remote, OperationId turn,
        ExecutionCall call, object arguments, CancellationToken ct)
    {
        while (true)
        {
            Task online;
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (FindCli(remote, turn) is not RemoteOperation { Done: false } parent || parent.Deadline <= Now)
                    throw new NodeUnavailableException("远程回合已结束，审批未发送。");
                if (_links.TryGetValue(parent.Node, out var link) && !link.Closed.IsCancellationRequested)
                    return remote.StartCli(call, "send", arguments, ct);
                online = Task.WhenAny(_connected.Task, parent.ReceiptAsync(default));
            }
            await online.WaitAsync(ct);
        }
    }

    private void RestoreCli()
    {
        foreach (var id in _registry.PendingCli())
        {
            var op = _registry.LoadCli(this, id, out var through)!;
            var remaining = op.Deadline - Now;
            if (remaining <= TimeSpan.Zero || _registry.Read(id: op.Node).SingleOrDefault() is not { Revoked: false })
            {
                _registry.Save(new Wire.OperationReceipt { OpId = id.Value, Status = Wire.Status.Failed,
                    ErrorCode = "cli.interrupted", LastSeq = through });
                continue;
            }
            _broker.RestorePending(op.Node, id, op.Request, through);
            _operations.Add(id, op);
            _ = ExpireAsync(op, remaining);
        }
    }

    internal IExecutionStream? FindCli(RemoteNode remote, OperationId id)
    {
        lock (_gate)
        {
            var op = _operations.GetValueOrDefault(id) ?? _registry.LoadCli(this, id, out _);
            if (op == null) return null;
            if (!op.IsCli || op.Lease != remote.Lease || op.Workspace != remote.Workspace ||
                op.Agent != remote.Agent || op.TaskId != remote.TaskId)
                throw new NodeUnavailableException("无法续接其他节点或任务的操作。");
            return op;
        }
    }
}
