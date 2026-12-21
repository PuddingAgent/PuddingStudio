using PuddingPlatform.Services.Eventing;

namespace PuddingAgent.Services;

/// <summary>Independent loops, hints, retry budgets and durable checkpoints for both consumers.</summary>
public sealed class PlatformEventDispatchHostedService(PluginEventDispatchWorker plugins,
    PluginSubscriptionLifecycle lifecycle, IEventDispatchWorkspaceSource workspaces,
    PipelineTriggerOutboxConsumer pipelines, IOutboxCommitSignal signal, EventDispatchOptions options,
    ILogger<PlatformEventDispatchHostedService> logger) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Establish the cold watermarks before serving writes. A temporary failure is retried by the pump.
        try { await pipelines.InitializeAsync(cancellationToken); }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not initialize pipeline outbox checkpoints");
        }
        await base.StartAsync(cancellationToken);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(PumpAsync(false, stoppingToken), PumpAsync(true, stoppingToken));

    private async Task PumpAsync(bool plugin, CancellationToken ct)
    {
        await Task.Yield();
        int backoff = 1;
        var nextSync = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (plugin)
                {
                    if (DateTimeOffset.UtcNow >= nextSync)
                    {
                        await lifecycle.SyncAsync(await workspaces.ListAsync(ct), ct);
                        nextSync = DateTimeOffset.UtcNow.AddSeconds(2);
                    }
                    await plugins.RunOnceAsync(maxWorkspaces: 64, ct: ct);
                }
                else if (await pipelines.PollOnceAsync(ct))
                {
                    backoff = 1;
                    continue;
                }

                backoff = 1;
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(Math.Max(1, options.PollIntervalMs));
                try { await signal.WaitAsync(wait.Token, plugin); }
                catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Outbox consumer {Consumer} retry in {Seconds}s",
                    plugin ? "plugins" : "pipeline_triggers", backoff);
                await Task.Delay(TimeSpan.FromSeconds(backoff), ct);
                backoff = Math.Min(30, backoff * 2);
            }
        }
    }
}
