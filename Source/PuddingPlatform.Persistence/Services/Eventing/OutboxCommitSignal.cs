using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace PuddingPlatform.Services.Eventing;

public interface IOutboxCommitSignal
{
    void Notify();
    void NotifyDomain(bool reconcileCrew) => Notify();
    ValueTask WaitAsync(CancellationToken ct, bool plugin = false);
}

/// <summary>A hint only. The durable stream remains the source of truth.</summary>
public sealed class OutboxCommitSignal : IOutboxCommitSignal
{
    // One pending bit per consumer so a slow plugin never steals a workflow wake-up.
    private readonly Channel<bool> _pipelines = Slot();
    private readonly Channel<bool> _plugins = Slot();
    private readonly Channel<bool> _owners = Slot();
    private readonly Channel<bool> _crew = Slot();
    private readonly Channel<bool> _stages = Slot();
    internal ValueTask<bool> WaitForStagesAsync(CancellationToken ct) => _stages.Reader.ReadAsync(ct);
    internal ValueTask<bool> WaitForCrewAsync(CancellationToken ct) => _crew.Reader.ReadAsync(ct);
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
        _stages.Writer.TryWrite(true);
    }

    public void NotifyDomain(bool reconcileCrew)
    {
        Notify();
        if (reconcileCrew) _crew.Writer.TryWrite(true);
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
    private sealed class CommitHint { internal bool ReconcileCrew; }
    private static readonly ConditionalWeakTable<DbTransaction, CommitHint> Pending = new();

    internal static void Mark(DbTransaction tx, bool reconcileCrew)
    {
        // A nonterminal entry later in a cascade must not clear a pending terminal hint.
        Pending.GetValue(tx, static _ => new()).ReconcileCrew |= reconcileCrew;
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        if (Pending.TryGetValue(transaction, out var hint) && Pending.Remove(transaction))
            signal.NotifyDomain(hint.ReconcileCrew);
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        TransactionCommitted(transaction, eventData);
        return Task.CompletedTask;
    }
}
