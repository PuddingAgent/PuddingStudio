using PuddingCliRuntime;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.StorageManagement;
using PuddingCode.Configuration;
using PuddingRuntime.Services;
using PuddingWorkspaceIsolation;

namespace PuddingHost.Hosting;

internal sealed class WorktreeGarbageCollectorWorker(WarmWorktreePool pool, PuddingDataPaths paths,
    IConfiguration config, IServiceScopeFactory scopes, ILogger<WorktreeGarbageCollectorWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim gate = new(1);
    private DateTimeOffset nextRuntimeScan;
    private DateTimeOffset nextCrewScan;
    private bool wasCritical;

    internal async Task<object> ScanAsync(bool apply, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var slots = await pool.InspectAsync(apply, ct);
            var repo = config["desktop:guardian:repositoryRoot"];
            if (string.IsNullOrWhiteSpace(repo))
            {
                for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
                    if (File.Exists(Path.Combine(dir.FullName, "PuddingAgentNetwork.slnx")))
                    {
                        repo = dir.FullName;
                        break;
                    }
            }
            if (string.IsNullOrWhiteSpace(repo) || !Path.IsPathFullyQualified(repo) ||
                !File.Exists(Path.Combine(repo, "PuddingAgentNetwork.slnx"))) repo = null;
            var cache = await Task.Run(() => BuildCacheRetention.Inspect(repo, paths.DatabasesRoot, apply, ct), ct);
            return new
            {
                slots.Total, slots.Busy, slots.Stale, cache.BuildBytes, cache.SqliteBytes,
                cache.Candidates, cache.RecoverableBytes, BuildRootAvailable = repo != null
            };
        }
        finally { gate.Release(); }
    }

    // Called only by the serial worker. Desktop preview never enters a mutating maintenance path.
    internal void MaintainRuntime(DateTimeOffset now, bool critical, CancellationToken ct)
    {
        var pressure = critical && !wasCritical;
        wasCritical = critical;
        if (!pressure && now < nextRuntimeScan) return;
        nextRuntimeScan = now.AddHours(6);
        try
        {
            var removed = PtcReadOnlyBridge.CollectStalePackages(paths, ct);
            if (removed != 0) logger.LogInformation("Retired {Packages} unused PTC packages", removed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "PTC maintenance deferred");
        }
        var result = CliSessionMaintenance.Collect(Path.Combine(paths.RuntimeRoot, "cli-session-bindings"), now, ct);
        logger.LogInformation("CLI maintenance removed={Removed} checkpointed={Checkpointed} deferred={Deferred} pressure={Pressure}",
            result.Removed, result.Checkpointed, result.Deferred, pressure);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        do
        {
            var now = DateTimeOffset.UtcNow;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var disk = scope.ServiceProvider.GetService<StorageInventorySnapshotStore>()?.Current.DiskUsage;
                MaintainRuntime(now, disk?.Watermark == "critical", stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "Runtime maintenance deferred until next scan"); }
            try
            {
                await ScanAsync(true, stoppingToken);
                await using var scope = scopes.CreateAsyncScope();
                var daily = now >= nextCrewScan;
                await scope.ServiceProvider.GetRequiredService<TaskCrewWorktrees>().ReclaimClosedAsync(stoppingToken, daily);
                if (daily) nextCrewScan = now.AddDays(1);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "Worktree maintenance deferred until next scan"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
