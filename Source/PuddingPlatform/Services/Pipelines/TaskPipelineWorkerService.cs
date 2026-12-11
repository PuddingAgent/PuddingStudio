using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PuddingCode.Pipelines;
using PuddingPlatform.Data;
using Microsoft.EntityFrameworkCore;

namespace PuddingPlatform.Services.Pipelines;

/// <summary>后台任务流水线推进 Worker：周期扫描活跃 Pipeline Run 并驱动就绪节点执行。</summary>
public sealed class TaskPipelineWorkerService(
    IDbContextFactory<PlatformDbContext> dbFactory,
    ITaskPipelineService pipelineService,
    ILogger<TaskPipelineWorkerService> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);

        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var startedAt = new DateTimeOffset(process.StartTime).ToUnixTimeMilliseconds();
        var recovered = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            var didWork = false;
            try
            {
                if (!recovered)
                {
                    await using var db = await dbFactory.CreateDbContextAsync(stoppingToken);
                    await SqliteTaskPipelineService.RecoverInterruptedNodesAsync(db, startedAt, stoppingToken);
                    recovered = true;
                }
                var activeRunIds = await ListActiveRunIdsAsync(stoppingToken);
                foreach (var runId in activeRunIds)
                {
                    if (stoppingToken.IsCancellationRequested) break;
                    didWork |= await pipelineService.ExecuteNextReadyNodeAsync(runId, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[TaskPipelineWorker] Poll loop failed; retrying.");
            }

            if (!didWork)
                await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private async Task<IReadOnlyList<string>> ListActiveRunIdsAsync(CancellationToken ct)
    {
        var ids = new List<string>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT run_id FROM pipeline_runs WHERE status = $active ORDER BY updated_at ASC LIMIT 50;";
        var p = cmd.CreateParameter();
        p.ParameterName = "$active";
        p.Value = (int)TaskPipelineRunStatus.Active;
        cmd.Parameters.Add(p);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            ids.Add(reader.GetString(0));
        return ids;
    }
}
