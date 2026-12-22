using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace PuddingPlatform.Services.Eventing;

public interface IOutboxCommitSignal
{
    void Notify();
    ValueTask WaitAsync(CancellationToken ct, bool plugin = false);
}

/// <summary>A hint only. The durable stream remains the source of truth.</summary>
public sealed class OutboxCommitSignal : IOutboxCommitSignal
{
    // One pending bit per consumer so a slow plugin never steals a workflow wake-up.
    private readonly Channel<bool> _pipelines = Slot();
    private readonly Channel<bool> _plugins = Slot();
    private readonly Channel<bool> _owners = Slot();
    internal ValueTask<bool> WaitForOwnersAsync(CancellationToken ct) => _owners.Reader.ReadAsync(ct);
    private static Channel<bool> Slot() => Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite
    });

    public void Notify()
    {
        _pipelines.Writer.TryWrite(true);
        _plugins.Writer.TryWrite(true);
        _owners.Writer.TryWrite(true);
    }

    public async ValueTask WaitAsync(CancellationToken ct, bool plugin = false)
    {
        var reader = (plugin ? _plugins : _pipelines).Reader;
        await reader.ReadAsync(ct);
    }
}

/// <summary>Gate writes can belong to a task, goal or pipeline transaction. Wake only after its owner commits.</summary>
internal sealed class OutboxCommitInterceptor(IOutboxCommitSignal signal) : DbTransactionInterceptor
{
    private static readonly ConditionalWeakTable<DbTransaction, object> Pending = new();
    internal static void Mark(DbTransaction tx) => Pending.GetValue(tx, static _ => new());

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        if (Pending.Remove(transaction)) signal.Notify();
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        TransactionCommitted(transaction, eventData);
        return Task.CompletedTask;
    }
}
