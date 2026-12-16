using PuddingCode.Tools;

namespace PuddingRuntime.Services;

/// <summary>Host-only identity pin and admission callback. Never reconstructed from model arguments.</summary>
internal sealed class ToolExecutionBinding(
    IPuddingTool target, Func<ToolExecutionContext, CancellationToken, ValueTask> admitted)
{
    public IPuddingTool Target => target;
    public bool Started { get; private set; }
    internal PtcReadBarrier? ReadBarrier { get; init; }
    internal IScopedSearchFiles? SearchFiles { get; init; }

    public async ValueTask StartAsync(ToolExecutionContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Started) throw new InvalidOperationException("Tool binding was already consumed.");
        await admitted(context, ct);
        ct.ThrowIfCancellationRequested();
        Started = true;
    }
}

/// <summary>
/// One invocation stays in the original async frame. Preparation admits it through the
/// firewall, a scheduler slot starts the body, and ordered commit releases telemetry,
/// circuit-breaker accounting and the other shared post-execution services.
/// </summary>
internal sealed class PtcReadBarrier
{
    private readonly TaskCompletionSource _admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _run = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<ToolExecutionResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _commit = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Admitted => _admitted.Task;
    public Task<ToolExecutionResult> Run()
    {
        _run.SetResult();
        return _result.Task;
    }
    public void Commit() => _commit.TrySetResult();

    internal Task WaitForSlotAsync(CancellationToken ct)
    {
        _admitted.SetResult();
        return _run.Task.WaitAsync(ct);
    }

    internal Task WaitForCommitAsync(ToolExecutionResult result, CancellationToken ct)
    {
        _result.TrySetResult(result);
        return _commit.Task.WaitAsync(ct);
    }
}
