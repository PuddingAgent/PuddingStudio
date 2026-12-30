using Microsoft.Extensions.Logging;
using PuddingCode.Storage;

namespace PuddingPlatform.Services.StorageManagement;

/// <summary>
/// 由 RetentionPruningService 唯一驱动。逐目标提交真实作业，等待协调器完成后再提交下一个。
/// 只读探测由 StorageAutomaticCleanupDryRun 独立提供，不使用其目录默认值替代有效策略。
/// </summary>
public sealed class StorageAutomaticCleanupLoop(
    StorageMaintenanceCoordinator coordinator,
    ILogger<StorageAutomaticCleanupLoop> logger)
{
    public async Task RunAsync(EffectiveStoragePolicy policy, CancellationToken ct)
    {
        foreach (var warning in policy.Warnings)
            logger.LogWarning("[RetentionPruning] policy warning: {Warning}", warning);
        if (!policy.AutomaticCleanupEnabled)
            return;

        var now = DateTimeOffset.UtcNow;
        var failed = false;
        foreach (var target in policy.Targets)
        {
            ct.ThrowIfCancellationRequested();
            if (!target.Enabled || target.Suspended || !target.AutomaticCleanupAllowed || target.RetentionDays <= 0)
                continue;

            var cutoff = now.AddDays(-target.RetentionDays);
            var job = await coordinator.SubmitAutomaticAsync([target.TargetId], cutoff, ct);
            logger.LogInformation("[RetentionPruning] submitted target={Target} cutoff={Cutoff:O} job={JobId}",
                target.TargetId, cutoff, job.JobId);

            do
            {
                job = await coordinator.WaitForNextCheckpointAsync(job.JobId, TimeSpan.FromMinutes(5), ct);
            }
            while (job.Status is StorageCleanupJobStatus.Queued or StorageCleanupJobStatus.Running);

            logger.LogInformation(
                "[RetentionPruning] target={Target} status={Status} deleted={Deleted} cleared={Cleared} warnings={Warnings}",
                target.TargetId, job.Status, job.DeletedRows, job.ClearedRows, job.Warnings.Count);
            failed |= job.Status == StorageCleanupJobStatus.Failed;
        }

        if (failed)
            throw new InvalidOperationException("部分自动清理作业失败，请查看存储维护记录。");
    }
}
