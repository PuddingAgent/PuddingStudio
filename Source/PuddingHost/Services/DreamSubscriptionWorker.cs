using Microsoft.Extensions.Options;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingPlatform.Services.Eventing;
using PuddingRuntime;

namespace PuddingHost.Services;

/// <summary>Polls committed events only. Execution stays in the leased, budgeted subconscious queue.</summary>
public sealed class DreamSubscriptionWorker(DreamEventConsumer consumer, IIdleDetector idle,
    ISubconsciousRuntimeControl control, IOptions<SubconsciousOptions> options,
    ILogger<DreamSubscriptionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        do
        {
            try
            {
                var settings = options.Value.Scheduling;
                if (!control.IsPaused && settings.Enabled && !settings.DryRun)
                    await consumer.PollAsync(idle.IdleDuration >= TimeSpan.FromMinutes(15), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not queue memory windows. Will retry on next poll.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
