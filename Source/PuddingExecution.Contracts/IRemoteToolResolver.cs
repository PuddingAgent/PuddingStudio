using System.Text;

namespace PuddingExecution.Contracts;

/// <summary>Only an absent binding returns null. A failed selection throws and must never trigger local execution.</summary>
public interface IRemoteToolResolver
{
    IRemoteToolNode? Resolve(string workspace, string agent, string? task, Action<ConfirmedOperation> onReceipt);
    DateTimeOffset DeadlineFor(OperationId id);
}

/// <summary>Approved workspace operations on the selected node. Only confirmed receipts count as evidence.</summary>
public interface IRemoteToolNode
{
    ExecutionRuntimeContext Runtime { get; }
    Task<RemoteResult> InvokeAsync(ExecutionCall call, string tool, object args, CancellationToken ct);
    Task<string> EditPatchTextAsync(ExecutionCall call, string patch, bool preview, CancellationToken ct);
    Task<string> EditTextAsync(ExecutionCall call, string path, Func<string, string> transform,
        bool preview, CancellationToken ct);
}

public sealed class NodeUnavailableException(string message) : InvalidOperationException(message)
{
    public string ErrorCode { get; init; } = "node.unavailable";
}

public sealed record ConfirmedOperation(string NodeId, string OpId, int? ExitCode,
    IReadOnlyList<DeniedDestination> Denials, uint OmittedDenials);

public sealed record DeniedDestination(string Rule, string Target, bool Proxy, uint Count);

public sealed record RemoteResult(byte[] Output, byte[] Error, OperationReceipt Receipt)
{
    public bool Success => Receipt.State == OperationState.Completed && Receipt.ExitCode is null or 0;
    public string Text => Encoding.UTF8.GetString(Output);

    // A receipt may contain arbitrary text. Only bounded codes can cross into status and telemetry.
    public string FailureCode => Receipt.ErrorCode is { Length: > 5 and <= 64 } code &&
        code.StartsWith("node.", StringComparison.Ordinal) && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_')
            ? code : "node.execution_failed";
}
