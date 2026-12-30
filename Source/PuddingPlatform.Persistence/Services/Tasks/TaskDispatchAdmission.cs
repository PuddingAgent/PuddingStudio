using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Scheduling;

namespace PuddingPlatform.Services.Tasks;

/// <summary>Shared by the Ready planner, the transactional goal writer and the manual dispatch outbox.</summary>
internal static class TaskDispatchAdmission
{
    internal static async Task<bool> AtCapacityAsync(PlatformDbContext db, string ws, int threshold, CancellationToken ct)
    {
        return threshold > 0 && await CountWipAsync(db, ws, ct) >= threshold;
    }

    internal static async Task<int> CountWipAsync(PlatformDbContext db, string ws, CancellationToken ct)
    {
        var blocked = db.WorkspaceTasks.Where(t => t.WorkspaceId == ws &&
            (t.Status == WorkspaceTaskStatus.Blocked || t.CurrentGateRunId != null)).Select(t => t.TaskId);
        if (!await TaskStartCommand.HasPipelinesAsync(db, ct)) return await blocked.CountAsync(ct);
        var verifying = db.Database.SqlQuery<string>($"""
            SELECT r.task_id AS Value FROM pipeline_runs r JOIN pipeline_node_runs n ON r.run_id=n.run_id
            WHERE r.workspace_id={ws} AND r.task_id IS NOT NULL AND n.status={(int)PipelineNodeLifecycleStatus.Verifying}
            """);
        return await blocked.Union(verifying).CountAsync(ct);
    }

    private static readonly string[] CodingTypes = [.. TaskExecutionTypes.Implementation, "general"];
    internal static readonly string CodingTypesJson = System.Text.Json.JsonSerializer.Serialize(CodingTypes);
    internal static bool IsCoding(string kind) => CodingTypes.Contains(kind, StringComparer.OrdinalIgnoreCase);

    internal static async Task<bool> OverlapsAsync(PlatformDbContext db, WorkspaceTaskEntity task, long? outboxId,
        CancellationToken ct)
    {
        var plan = TaskWritePlans.Read(task.WritePlanJson);
        if (plan?.WriteScopes is not { Length: > 0 }) return false;
        // A later reservation must not block the first writer. Once sent it owns the paths until settlement.
        var peers = await db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == task.WorkspaceId &&
            t.TaskId != task.TaskId && t.WritePlanJson != null &&
            (t.Status == WorkspaceTaskStatus.Assigned || t.Status == WorkspaceTaskStatus.InProgress ||
             t.Status == WorkspaceTaskStatus.Reserved && (outboxId == null ||
                 db.TaskDispatchOutbox.Any(o => o.AssignmentId == t.ActiveAssignmentId && o.Id < outboxId &&
                     o.Status != TaskDispatchOutboxStatuses.Dead))))
            .Select(t => new { t.TaskId, t.WritePlanJson }).ToListAsync(ct);
        return peers.Any(p => TaskWritePlans.Read(p.WritePlanJson) is { } other &&
            TaskWritePlans.Compare(plan, other, p.TaskId, "")?.Paths.Length > 0);
    }
}
