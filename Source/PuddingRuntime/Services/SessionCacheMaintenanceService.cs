using Microsoft.Extensions.Hosting;
using PuddingCode.Runtime;

namespace PuddingRuntime.Services;

/// <summary>Release expired parked candidates and recoverable history even when no new turns arrive.</summary>
internal sealed class SessionCacheMaintenanceService(
    ContextWindowManager manager, ISessionExecutionGate gate,
    ILogger<SessionCacheMaintenanceService> logger) : BackgroundService
{
    private int _offset;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await manager.Candidates.SweepExpiredAsync();
                var batch = manager.ExpiredHistoryIds().Skip(_offset).Take(64).ToArray();
                // Rotate past non-reconstructible entries so one blocked batch cannot starve the rest.
                _offset = batch.Length == 64 ? _offset + batch.Length : 0;
                foreach (var id in batch)
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromMilliseconds(10));
                    try
                    {
                        await using var lease = await gate.EnterAsync(id, "history-maintenance", timeout.Token);
                        manager.EvictExpiredHistory(id, requireDurable: true);
                    }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                    {
                        // An execution owns this session. Try again on a later sweep.
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Session cache maintenance failed");
            }
        }
    }
}
