using Google.Protobuf;
using PuddingExecution.Contracts;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Control;

// Commands and CLI sessions share the original cli_* tables and one global opId namespace.
// Only Core's committed, contiguous output determines the resume cursor. Never trust Hello.
internal sealed partial class NodeRegistry
{
    public void PurgeExpired(DateTimeOffset now) =>
        Execute("DELETE FROM cli_ops WHERE expires <= $p0", now.ToUnixTimeMilliseconds());

    public void Reserve(RemoteOperation op, DateTimeOffset now)
    {
        PurgeExpired(now);
        using var transaction = _db.BeginTransaction();
        using var insert = Command("""
            INSERT INTO cli_ops(id,node,agent,task,request,expires) VALUES($p0,$p1,$p2,$p3,$p4,$p5);
            INSERT INTO cli_op_starts(id,started_ms) VALUES($p0,$p6);
            """,
            op.OperationId.Value, op.Node.ToString(), op.Agent, op.TaskId, op.Request.ToByteArray(),
            op.Deadline.AddHours(24).ToUnixTimeMilliseconds(), (op.StartedAt ?? now).ToUnixTimeMilliseconds());
        insert.Transaction = transaction;
        insert.ExecuteNonQuery();
        transaction.Commit();
    }

    public void ForgetRejected(OperationId id) => Execute("DELETE FROM cli_ops WHERE id=$p0", id.Value);

    public void Save(Wire.OutputChunk chunk) =>
        Execute("INSERT INTO cli_output VALUES($p0,$p1,$p2)", chunk.OpId, checked((long)chunk.Seq), chunk.ToByteArray());

    public void Save(Wire.OperationReceipt receipt)
    {
        using var cmd = Command("UPDATE cli_ops SET receipt=$p1 WHERE id=$p0", receipt.OpId, receipt.ToByteArray());
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException("Missing operation checkpoint.");
    }

    public DateTimeOffset? SavedDeadline(OperationId id)
    {
        using var cmd = Command("SELECT request FROM cli_ops WHERE id=$p0", id.Value);
        return cmd.ExecuteScalar() is byte[] bytes
            ? DateTimeOffset.FromUnixTimeMilliseconds(Wire.ToolCall.Parser.ParseFrom(bytes).DeadlineUnixMs)
            : null;
    }

    public List<OperationId> PendingOperations()
    {
        using var cmd = Command("SELECT id FROM cli_ops WHERE receipt IS NULL");
        using var reader = cmd.ExecuteReader();
        List<OperationId> ids = [];
        while (reader.Read()) ids.Add(new(reader.GetString(0)));
        return ids;
    }

    public RemoteOperation? Load(NodeControl control, OperationId id)
    {
        using var cmd = Command("""
            SELECT node,agent,task,request,receipt,started_ms
            FROM cli_ops LEFT JOIN cli_op_starts USING(id) WHERE id=$p0
            """, id.Value);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return null;
        var request = Wire.ToolCall.Parser.ParseFrom((byte[])row[3]);
        var node = new NodeId(Guid.Parse(row.GetString(0)));
        var remote = new RemoteNode(control, request.Lease.WorkspaceId, row.GetString(1),
            row.IsDBNull(2) ? null : row.GetString(2), node,
            new("unknown", "unknown", "unknown", [], [], ConcurrencyMode.SingleAgentExclusive));
        var result = new RemoteOperation(control, remote,
            new(id, DateTimeOffset.FromUnixTimeMilliseconds(request.DeadlineUnixMs)), request)
        {
            StartedAt = row.IsDBNull(5) ? null : DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(5))
        };
        using var output = Command("SELECT chunk FROM cli_output WHERE id=$p0 ORDER BY seq", id.Value);
        using var chunks = output.ExecuteReader();
        while (chunks.Read())
        {
            var chunk = Wire.OutputChunk.Parser.ParseFrom((byte[])chunks[0]);
            if (!result.Append(chunk)) throw new InvalidDataException("Invalid operation checkpoint.");
        }
        if (!row.IsDBNull(4))
        {
            var receipt = Wire.OperationReceipt.Parser.ParseFrom((byte[])row[4]);
            if (receipt.OpId != id.Value || (!result.IsCli && receipt.LastSeq != result.Through))
                throw new InvalidDataException("Inconsistent operation receipt.");
            result.Complete(receipt);
        }
        return result;
    }
}

public sealed partial class NodeControl
{
    private void RestoreOperations()
    {
        _registry.PurgeExpired(Now);
        foreach (var id in _registry.PendingOperations())
        {
            var op = _registry.Load(this, id)!;
            var remaining = op.Deadline - Now;
            if (remaining <= TimeSpan.Zero || _registry.Read(op.Workspace, op.Node).SingleOrDefault() is not { Revoked: false })
            {
                _registry.Save(new Wire.OperationReceipt { OpId = id.Value, LastSeq = op.Through,
                    Status = op.IsCli ? Wire.Status.Failed : Wire.Status.Unknown,
                    ErrorCode = op.IsCli ? "cli.interrupted" : "node.interrupted" });
                continue;
            }
            _broker.RestorePending(op.Node, id, op.Request, op.Through);
            _operations.Add(id, op);
            _ = ExpireAsync(op, remaining);
        }
    }

    private RemoteOperation? FindOperation(RemoteNode remote, OperationId id)
    {
        var op = _operations.GetValueOrDefault(id) ?? _registry.Load(this, id);
        if (op != null && (op.Lease != remote.Lease || op.Workspace != remote.Workspace ||
            op.Agent != remote.Agent || op.TaskId != remote.TaskId))
            throw new NodeUnavailableException("无法续接其他节点或任务的操作。");
        return op;
    }
}
