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
        await Task.Delay(PollInterval, stoppingToken);

        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var startedAt = new DateTimeOffset(process.StartTime).ToUnixTimeMilliseconds();
        var inFlight = new List<Task>();
        var recovered = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                inFlight.RemoveAll(t => t.IsCompleted);
                try
                {
                    if (pipelineService is SqliteTaskPipelineService service)
                        await service.ReconcileRelayAsync(stoppingToken);
                    var workers = (pipelineService as SqliteTaskPipelineService)?.ExecutionLimit ?? SqliteTaskPipelineService.WorkerLimit;
                    var free = workers - inFlight.Count;
                    if (free > 0)
                    {
                        await using var db = await dbFactory.CreateDbContextAsync(stoppingToken);
                        if (!recovered)
                        {
                            await SqliteTaskPipelineService.RecoverInterruptedNodesAsync(db, startedAt, stoppingToken);
                            recovered = true;
                        }
                        var slots = await SqliteTaskPipelineService.ListDispatchSlotsAsync(db, free, stoppingToken, workers);
                        foreach (var runId in slots)
                        {
                            stoppingToken.ThrowIfCancellationRequested();
                            inFlight.Add(AdvanceAsync(runId, stoppingToken));
                        }
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "[TaskPipelineWorker] Poll loop failed; retrying.");
                }

                // 任意节点结束就补位。慢节点运行期间仍定时接收其他工作区的新任务。
                if (inFlight.Count == 0)
                    await Task.Delay(PollInterval, stoppingToken);
                else
                    await Task.WhenAny(inFlight.Append(Task.Delay(PollInterval, stoppingToken)));
            }
        }
        finally
        {
            await Task.WhenAll(inFlight);
        }
    }

    private async Task AdvanceAsync(string runId, CancellationToken ct)
    {
        // SQLite 及部分内置组件同步完成，先把这一轮所有名额交给线程池。
        await Task.Yield();
        try
        {
            ct.ThrowIfCancellationRequested();
            if (await pipelineService.ExecuteNextReadyNodeAsync(runId, ct)) return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[TaskPipelineWorker] Could not advance {RunId}; retrying.", runId);
        }
        // 领取竞争或隔离目录暂不可用时避免紧密重试。
        await Task.Delay(PollInterval, ct);
    }
}
