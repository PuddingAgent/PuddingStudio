using PuddingExecution.Contracts;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Control;

public sealed record NodeOperationView(string OpId, string Tool, string AgentId, string? TaskId, bool IsCli,
    DateTimeOffset? StartedAt, DateTimeOffset DeadlineAt, long? ElapsedMs, string Status, string? ErrorCode);

public sealed record NodeOperations(IReadOnlyList<NodeOperationView> Active, IReadOnlyList<NodeOperationView> Recent);

public sealed partial class NodeControl
{
    // Keep only the projection, never extend the lifetime of a request, output buffer or receipt.
    private readonly Dictionary<NodeId, Queue<NodeOperationView>> _recent = [];

    private static NodeOperationView Describe(RemoteOperation op, DateTimeOffset at, Wire.OperationReceipt? receipt = null)
    {
        // ErrorCode can contain free-form node diagnostics. Only expose known codes.
        var code = receipt?.ErrorCode switch
        {
            "node.nonzero_exit" or "node.cancelled" or "node.path_denied" or "node.not_found" or
            "node.execution_failed" or "node.timeout" or "node.deadline" or "node.egress_policy_blocked" or
            "node.resource_limit" or "node.output_unavailable" or "invalid_request" or "cli.model_http_unsupported"
                => receipt.ErrorCode,
            _ => null
        };
        return new(op.OperationId.Value, op.Request.Tool, op.Agent, op.TaskId, op.IsCli, op.StartedAt, op.Deadline,
            op.StartedAt is { } start ? Math.Max(0, (long)(at - start).TotalMilliseconds) : null,
            (receipt?.Status ?? Wire.Status.Running).ToString(), code);
    }

    // Completion happens under _gate. Reading an old checkpoint must not promote it to recent.
    internal void RecordCompletion(RemoteOperation op, Wire.OperationReceipt receipt)
    {
        if (_operations.GetValueOrDefault(op.OperationId) != op) return;
        if (!_recent.TryGetValue(op.Node, out var history)) _recent[op.Node] = history = new(10);
        if (history.Count == 10) history.Dequeue();
        history.Enqueue(Describe(op, Now, receipt));
    }

    public NodeOperations? Operations(string workspace, NodeId id)
    {
        lock (_gate)
        {
            if (_registry.Read(workspace, id).Count == 0) return null;
            var now = Now;
            var active = _operations.Values.Where(op => op.Workspace == workspace && op.Node == id && !op.Done)
                .OrderByDescending(op => op.StartedAt).Select(op => Describe(op, now)).ToArray();
            return new(active, _recent.GetValueOrDefault(id)?.Reverse().ToArray() ?? []);
        }
    }

    // A queued Cancel is only a request. Keep the operation live until the original receipt or deadline.
    public NodeOperationView? CancelOperation(string workspace, NodeId id, OperationId opId)
    {
        lock (_gate)
        {
            if (!_operations.TryGetValue(opId, out var op) || op.Node != id || op.Workspace != workspace) return null;
            if (op.Done) throw new NodeUnavailableException("操作已结束，请刷新操作列表。");
            if (!Cancel(op)) throw new NodeUnavailableException("暂时无法发送取消请求，请检查节点连接后重试。");
            return Describe(op, Now);
        }
    }
}
