using PuddingPlatform.Services.Agents;
using PuddingCode.Configuration;
using PuddingWorkspaceIsolation;

namespace PuddingHost.Hosting;

internal sealed class WorktreeGarbageCollectorWorker(WarmWorktreePool pool, PuddingDataPaths paths,
    IConfiguration config, IServiceScopeFactory scopes, ILogger<WorktreeGarbageCollectorWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim gate = new(1);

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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        do
        {
            try
            {
                await ScanAsync(true, stoppingToken);
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<TaskCrewWorktrees>().ReclaimClosedAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "Worktree maintenance deferred until next scan"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
