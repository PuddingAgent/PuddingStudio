using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PuddingPlatform.Data;
using PuddingScheduling;

namespace PuddingPlatform.Services.Scheduling;

/// <summary>One due scan for both user schedules and the optional system inspection.</summary>
public sealed class WorkspaceAutomationScheduleWorker(
    IDbContextFactory<PlatformDbContext> factory,
    WorkspaceScheduleService schedules,
    TimeProvider clock,
    ILogger<WorkspaceAutomationScheduleWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var initialized = false;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), clock);
        do
        {
            try
            {
                if (!initialized)
                {
                    await InitializeAsync(stoppingToken);
                    initialized = true;
                }
                foreach (var result in await ScanAsync(stoppingToken))
                    if (result.Error is { } error)
                        logger.LogWarning(error, "Schedule {Id} could not commit its tick", result.ScheduleId);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogWarning(error, "Workspace schedule scan failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task InitializeAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var store = await schedules.OpenAsync(db, ct);
        try
        {
            await schedules.Inspection.SyncAsync(store, clock.GetUtcNow(), ct);
        }
        catch (Exception e) when (e is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException or InvalidOperationException)
        {
            logger.LogWarning(e, "Invalid daily inspection configuration");
        }
    }

    internal async Task<IReadOnlyList<ScheduleTickResult>> ScanAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var store = await schedules.OpenAsync(db, ct);
        var results = await new ScheduleTickService(store, clock).RunDueAsync(64, ct);
        if (results.Any(r => r.Write is { Applied: true, Created: > 0 })) schedules.NotifyCommitted();
        return results;
    }
}
