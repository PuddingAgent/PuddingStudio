using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services;

/// <summary>Single reader for non-authoritative diagnostics only. Writers never wait for SQLite.</summary>
public sealed class ObservationBatchWriter : IAsyncDisposable, IDisposable
{
    private const int BatchSize = 100;
    private readonly Channel<object> _queue = Channel.CreateBounded<object>(
        new BoundedChannelOptions(4096) { SingleReader = true });
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ObservationBatchWriter> _logger;
    private readonly Task _consumer;
    private long _dropped;

    public ObservationBatchWriter(IServiceScopeFactory scopes, ILogger<ObservationBatchWriter> logger)
    {
        _scopes = scopes;
        _logger = logger;
        _consumer = ConsumeAsync();
    }

    public long Dropped => Interlocked.Read(ref _dropped);

    internal void Enqueue(TelemetryMetricEventEntity metric) => Offer(metric);
    internal void Enqueue(RuntimeActivityEntity activity) => Offer(activity);

    private void Offer(object row)
    {
        if (_queue.Writer.TryWrite(row)) return;
        var count = Interlocked.Increment(ref _dropped);
        if (count == 1 || count % 1000 == 0)
            _logger.LogWarning("Observation queue full or closed. Dropped {Count} rows", count);
    }

    // Barriers share FIFO ordering with rows, but must never be dropped on overflow.
    public async Task FlushAsync(CancellationToken ct = default)
    {
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await _queue.Writer.WriteAsync(barrier, ct).ConfigureAwait(false);
            await barrier.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException) { await _consumer.WaitAsync(ct).ConfigureAwait(false); }
    }

    public Task StopAsync(CancellationToken ct)
    {
        _queue.Writer.TryComplete();
        return _consumer.WaitAsync(ct);
    }

    public ValueTask DisposeAsync() => new(StopAsync(default));
    public void Dispose() => StopAsync(default).GetAwaiter().GetResult();

    private async Task ConsumeAsync()
    {
        var reader = _queue.Reader;
        var rows = new List<object>(BatchSize);
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            TaskCompletionSource? barrier = null;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            try
            {
                do
                {
                    while (rows.Count < BatchSize && reader.TryRead(out var item))
                    {
                        if (item is TaskCompletionSource marker)
                        {
                            barrier = marker;
                            break;
                        }
                        rows.Add(item);
                    }
                } while (barrier is null && rows.Count < BatchSize &&
                    await reader.WaitToReadAsync(deadline.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }

            if (rows.Count != 0)
            {
                await PersistAsync(rows).ConfigureAwait(false);
                rows.Clear();
            }
            barrier?.TrySetResult();
        }
    }

    private async Task PersistAsync(List<object> rows)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            db.AddRange(rows);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (rows.Count > 1 &&
            (ex is InvalidOperationException || ex.GetBaseException() is SqliteException { SqliteErrorCode: 19 }))
        {
            // Isolate bad keys without repeatedly retrying an unavailable database.
            var middle = rows.Count / 2;
            await PersistAsync(rows[..middle]).ConfigureAwait(false);
            await PersistAsync(rows[middle..]).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Interlocked.Add(ref _dropped, rows.Count);
            _logger.LogWarning(ex, "Failed to persist {Count} observation rows", rows.Count);
        }
    }
}
