namespace PuddingExecution.Contracts;

/// <summary>Optional resident CLI extension. Lookup is scoped to the same node, workspace, agent and stage.</summary>
public interface ICliSessionPort
{
    StageLease Lease { get; }
    IExecutionStream? FindCli(OperationId id);
    ValueTask<IExecutionStream> ReplyCliAsync(OperationId turn, ExecutionCall call, object arguments, CancellationToken ct);
    IExecutionStream StartCli(ExecutionCall call, string action, object arguments, CancellationToken ct);
}
