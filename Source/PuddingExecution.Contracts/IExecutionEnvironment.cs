namespace PuddingExecution.Contracts;

/// <summary>每个实例绑定一个阶段租约。主节点失联时冻结有状态调用，专用能力可独立选路。</summary>
public interface IExecutionEnvironment
{
    StageLease Lease { get; }
    ExecutionRuntimeContext Runtime { get; }
    IFileSystemPort Files { get; }
    IShellExecutionPort Shell { get; }
    ITerminalSessionPort Terminal { get; }
    IGitOperationsPort Git { get; }
    ICliTurnPort Cli { get; }
    IArtifactOutboxPort Artifacts { get; }
    ICapabilitySidePort Side { get; }
}

public sealed record ExecutionCall(OperationId OperationId, DateTimeOffset Deadline, bool IsReadOnlyIdempotent = false);
public enum OutputKind { Stdout, Stderr, Terminal, CliEvent, ApprovalRequest, HubRequest }
public sealed record OutputChunk(ulong Sequence, OutputKind Kind, ReadOnlyMemory<byte> Data);
public enum OperationState { Unknown, Running, Completed, Failed, Cancelled }
public sealed record OperationReceipt(OperationId OperationId, OperationState State, ulong LastSequence,
    int? ExitCode = null, string? ErrorCode = null);

/// <summary>断线不等于失败或取消。读取从已确认序号之后开始，只有显式取消才停止远端进程。</summary>
public interface IExecutionStream
{
    OperationId OperationId { get; }
    IAsyncEnumerable<OutputChunk> ReadAsync(ulong afterSequence, CancellationToken cancellationToken);
    ValueTask<OperationReceipt> WaitAsync(CancellationToken cancellationToken);
    ValueTask CancelAsync(CancellationToken cancellationToken);
}

/// <summary>路径均为工作区逻辑相对路径，实现方在解析链接后再次校验根边界。</summary>
public interface IFileSystemPort
{
    ValueTask<Stream> OpenReadAsync(ExecutionCall call, string relativePath, CancellationToken cancellationToken);
    ValueTask WriteAsync(ExecutionCall call, string relativePath, Stream data, CancellationToken cancellationToken);
    ValueTask ApplyPatchAsync(ExecutionCall call, string patch, CancellationToken cancellationToken);
    IAsyncEnumerable<string> FindAsync(ExecutionCall call, string pattern, CancellationToken cancellationToken);
}

public interface IShellExecutionPort
{
    ValueTask<IExecutionStream> RunAsync(ExecutionCall call, string command, string relativeDirectory,
        CancellationToken cancellationToken);
}

public interface ITerminalSessionPort
{
    ValueTask<IExecutionStream> StartAsync(ExecutionCall call, string relativeDirectory, CancellationToken cancellationToken);
    ValueTask WriteAsync(ExecutionCall call, OperationId session, ReadOnlyMemory<byte> input, CancellationToken cancellationToken);
    ValueTask<IExecutionStream> AttachAsync(OperationId session, CancellationToken cancellationToken);
}

public interface IGitOperationsPort
{
    ValueTask<IExecutionStream> RunAsync(ExecutionCall call, IReadOnlyList<string> arguments, CancellationToken cancellationToken);
}

public interface ICliTurnPort
{
    ValueTask<IExecutionStream> StartAsync(ExecutionCall call, string cli, string prompt, CancellationToken cancellationToken);
    ValueTask ReplyAsync(ExecutionCall call, OperationId turn, string requestId, ReadOnlyMemory<byte> response,
        CancellationToken cancellationToken);
}

public interface IArtifactOutboxPort
{
    ValueTask<string> PublishAsync(ExecutionCall call, string name, Stream data, string sha256, CancellationToken cancellationToken);
}

public interface ICapabilitySidePort
{
    ValueTask<IExecutionStream> InvokeAsync(ExecutionCall call, CapabilityTag required, string tool,
        ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);
}
