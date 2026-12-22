using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PuddingCode.Tasks;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Agents;

/// <summary>用已提交的招募与回收事件对账，覆盖验收、手工结案、级联取消和重启后的未完成回收。</summary>
public sealed class TaskCrewReclaimer(IDbContextFactory<PlatformDbContext> factory, ITaskCrewAgentService crew,
    ILogger<TaskCrewReclaimer> logger) : BackgroundService
{
    private static readonly WorkspaceTaskStatus[] Terminal =
        Enum.GetValues<WorkspaceTaskStatus>().Where(TaskStateMachine.IsTerminal).ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try { await ProcessOnceAsync(stoppingToken); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Task crew reconciliation deferred");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task ProcessOnceAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // RecordCrewAsync 的 payload_ref 为 agent/{id}/spawn 或 agent/{id}/reclaim。
        // 只按单据回收，实际成员由清单复核。超时或繁忙时没有回收事件，下轮自动重试。
        var tasks = await (from created in db.EventOutbox.AsNoTracking()
            join task in db.WorkspaceTasks on new { created.WorkspaceId, TaskId = created.BusinessRef }
                equals new { task.WorkspaceId, task.TaskId }
            where created.Kind == "agent.spawned" && Terminal.Contains(task.Status) &&
                !db.EventOutbox.Any(done => done.Kind == "agent.reclaimed" && done.WorkspaceId == created.WorkspaceId &&
                    done.BusinessRef == created.BusinessRef && done.PayloadRef == created.PayloadRef.Replace("/spawn", "/reclaim"))
            select new { task.WorkspaceId, task.TaskId }).Distinct().ToListAsync(ct);

        foreach (var task in tasks)
        {
            try
            {
                // Failed 允许重新打开，长批次中再次核对。
                if (!await db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == task.WorkspaceId &&
                        t.TaskId == task.TaskId && Terminal.Contains(t.Status), ct)) continue;
                await crew.ReclaimAsync(new(task.WorkspaceId, TaskInstructionEnvelope.FromSystemId, null),
                    task.TaskId, null, "单据已结束", false, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Reclaim deferred for task {TaskId}", task.TaskId);
            }
        }
    }
}
