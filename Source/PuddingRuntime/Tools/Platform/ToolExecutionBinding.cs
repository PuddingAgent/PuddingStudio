using PuddingCode.Tools;

namespace PuddingRuntime.Services;

/// <summary>Host-only identity pin and admission callback. Never reconstructed from model arguments.</summary>
internal sealed class ToolExecutionBinding(
    IPuddingTool target, Func<ToolExecutionContext, CancellationToken, ValueTask> admitted)
{
    public IPuddingTool Target => target;
    public bool Started { get; private set; }

    public async ValueTask StartAsync(ToolExecutionContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Started) throw new InvalidOperationException("Tool binding was already consumed.");
        await admitted(context, ct);
        ct.ThrowIfCancellationRequested();
        Started = true;
    }
}
