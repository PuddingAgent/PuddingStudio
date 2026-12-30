using PuddingExecution.Contracts;

namespace PuddingNode.Control;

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

    internal IExecutionStream? FindCli(RemoteNode remote, OperationId id)
    {
        lock (_gate)
        {
            var op = FindOperation(remote, id);
            if (op is { IsCli: false }) throw new NodeUnavailableException("此操作不是远程 CLI 回合。");
            return op;
        }
    }
}
