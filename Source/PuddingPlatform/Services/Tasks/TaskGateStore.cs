using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;

namespace PuddingPlatform.Services.Tasks;

/// <summary>All operations run inside the caller's SQLite writer transaction.</summary>
internal static class TaskGateStore
{
    private sealed record TaskGateRunRow(string Id, string Source, string Snapshot, string Contract, int Policy, string Status);

    internal static TaskStoreException Missing(WorkspaceTaskEntity task, string message)
        => new(TaskErrorCode.CompletionRequiresGate, message, task.TaskId, task.Version, task.Version);

    internal static string[] Requirements(WorkspaceTaskEntity task)
    {
        var rows = task.AcceptanceCriteria?.Split(['\r', '\n'],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (rows.Length == 0) throw Missing(task, "请补充至少一项必验标准。");
        return rows;
    }

    internal static Task<TaskVerificationSubmission> RecoverAsync(PlatformDbContext db,
        WorkspaceTaskEntity task, TaskAssignmentAttemptEntity attempt, string executionId, CancellationToken ct,
        TaskRecoveryEvidence? recovery = null)
    {
        var requirements = Requirements(task);
        object snapshot = recovery == null
            ? new { assignmentId = attempt.AttemptId, executionId, requirements }
            : new { assignmentId = attempt.AttemptId, executionId, requirements, recovery };
        return QueueAsync(db, task, attempt.AgentId, "assignment", snapshot, requirements.Select((_, i) => $"criterion-{i + 1}").ToArray(), ct);
    }

    internal static async Task<TaskVerificationSubmission> QueueAsync(PlatformDbContext db,
        WorkspaceTaskEntity task, string actor, string source, object snapshot, string[] checks, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("Gate requires a transaction.");
        if (checks.Length == 0 || checks.Any(string.IsNullOrWhiteSpace) || checks.Distinct().Count() != checks.Length)
            throw Missing(task, "必验清单为空或检查编号重复。");

        var data = JsonSerializer.Serialize(snapshot, JsonSerializerOptions.Web);
        var checklist = JsonSerializer.Serialize(checks);
        var contract = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { task.AcceptanceCriteria, checks }))));
        const int policy = TaskGateSchema.PolicyVersion;
        if (task.CurrentGateRunId != null)
        {
            var run = await db.Database.SqlQuery<TaskGateRunRow>($"""
                SELECT gate_run_id Id, source Source, snapshot_json Snapshot, contract_version Contract,
                       policy_version Policy, status Status FROM gate_runs
                WHERE gate_run_id={task.CurrentGateRunId} AND workspace_id={task.WorkspaceId}
                  AND action='complete' AND target_kind='task' AND target_id={task.TaskId}
                  AND delivery_revision={task.DeliveryRevision} AND assignment_id IS {task.ActiveAssignmentId}
                """).SingleOrDefaultAsync(ct);
            if (run == null || run.Source != source || run.Status is "settled" or "superseded")
                throw Missing(task, "验收归属已变化，请刷新任务。");
            if (run.Snapshot == data && run.Contract == contract && run.Policy == policy)
                return new(run.Id, task.DeliveryRevision, run.Status);
            // Inline agent deliveries and versioned Goal contracts can change without a task PATCH.
            await db.Database.ExecuteSqlAsync($"""
                UPDATE workspace_tasks SET delivery_revision=delivery_revision+1
                WHERE task_id={task.TaskId} AND workspace_id={task.WorkspaceId} AND current_gate_run_id={run.Id}
                """, ct);
            await db.Entry(task).ReloadAsync(ct);
        }

        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO gate_runs(gate_run_id,workspace_id,action,target_kind,target_id,delivery_revision,
                contract_version,policy_version,initiator,assignment_id,source,snapshot_json,required_checks_json,
                created_at_utc,next_attempt_utc)
            VALUES({id},{task.WorkspaceId},'complete','task',{task.TaskId},{task.DeliveryRevision},
                {contract},{policy},{actor},{task.ActiveAssignmentId},{source},{data},{checklist},{now},{now})
            """, ct);
        var linked = await db.Database.ExecuteSqlAsync($"""
            UPDATE workspace_tasks SET current_gate_run_id={id}
            WHERE workspace_id={task.WorkspaceId} AND task_id={task.TaskId} AND version={task.Version}
              AND delivery_revision={task.DeliveryRevision} AND current_gate_run_id IS NULL
            """, ct);
        if (linked != 1) throw Missing(task, "交付版本已变化，请重新提交。");
        task.CurrentGateRunId = id;
        await DomainEventOutboxWriter.GateAsync(db, task, id, "queued", 1, actor,
            source is "post" or "receipt" ? "user" : "agent", now, ct);
        return new(id, task.DeliveryRevision, "queued");
    }

    // Only the platform can consume a positive result. A queued run or a status flag alone never suffices.
    internal static async Task<bool> TrySettleAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        string receipt, CancellationToken ct)
    {
        if (await Pipelines.TaskStartCommand.HasPipelinesAsync(db, ct) &&
            await db.Database.SqlQuery<int>($"""
                SELECT 1 AS Value FROM task_workflow_plans p WHERE p.workspace_id={task.WorkspaceId}
                AND p.task_id={task.TaskId} AND NOT EXISTS (SELECT 1 FROM task_workflow_ready r
                    WHERE r.workspace_id=p.workspace_id AND r.task_id=p.task_id AND r.delivery_revision={task.DeliveryRevision})
                """).AnyAsync(ct)) return false;
        var changed = await db.Database.ExecuteSqlAsync($"""
            UPDATE gate_runs SET status='settled',receipt_id={receipt}
            WHERE gate_run_id={task.CurrentGateRunId} AND status='passed' AND receipt_id IS NULL
              AND workspace_id={task.WorkspaceId} AND target_id={task.TaskId}
              AND delivery_revision={task.DeliveryRevision} AND assignment_id IS {task.ActiveAssignmentId}
              AND gate_run_id IN (SELECT gate_run_id FROM task_verified_gates)
            """, ct);
        if (changed != 1) return false;
        task.CompletionReceiptId = receipt;
        return true;
    }

    // /accept consumes an existing, fully validated controlled-verifier receipt. A newly submitted
    // delivery must finish its own run and cannot substitute an older receipt for queued checks.
    internal static async Task AcceptReceiptAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        string actor, TaskConclusionGate.Evidence evidence, CancellationToken ct)
    {
        if (task.CurrentGateRunId != null || evidence is not { Id: { } verificationId, Gap: null, VerifiedReports.Count: > 0 })
            throw Missing(task, "当前交付尚未通过验收。");
        var rows = evidence.VerifiedReports;
        var run = await QueueAsync(db, task, actor, "receipt", new { verificationId, evidence.Version, evidence.Checks },
            rows.Select(r => r.CheckId).ToArray(), ct);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE gate_runs SET status='running',lease_owner='controlled-receipt',lease_generation=1,
                lease_until_utc=datetime('now','+1 minute') WHERE gate_run_id={run.GateRunId} AND status='queued'
            """, ct);
        foreach (var row in rows)
        {
            var refs = row.EvidenceRefs.Where(r => !string.IsNullOrWhiteSpace(r)).ToArray();
            if (refs.Length == 0) throw Missing(task, "缺少有效检查结果。");
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO gate_check_results(gate_run_id,check_id,attempt,lease_generation,status,evidence_json,created_at_utc)
                VALUES({run.GateRunId},{row.CheckId},1,1,'passed',{JsonSerializer.Serialize(refs)},{DateTimeOffset.UtcNow})
                """, ct);
        }
        await db.Database.ExecuteSqlAsync($"""
            UPDATE gate_runs SET status='passed',lease_owner=NULL,lease_until_utc=NULL
            WHERE gate_run_id={run.GateRunId} AND status='running'
            """, ct);
        if (!await TrySettleAsync(db, task, verificationId, ct))
            throw Missing(task, "验收凭据无效。");
        await DomainEventOutboxWriter.GateAsync(db, task, run.GateRunId, "passed", 1, actor, "user", DateTimeOffset.UtcNow, ct);
    }

    internal static async Task<HashSet<string>> VerifiedDeliveriesAsync(PlatformDbContext db,
        string workspace, string[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT t.task_id AS Value FROM workspace_tasks t
            JOIN task_verified_gates g ON g.gate_run_id=t.current_gate_run_id AND g.receipt_id=t.completion_receipt_id
              AND g.workspace_id=t.workspace_id AND g.target_id=t.task_id AND g.delivery_revision=t.delivery_revision
            WHERE t.workspace_id={workspace} AND t.task_id IN (SELECT value FROM json_each({JsonSerializer.Serialize(ids)}))
              AND g.status='settled' AND t.status IN ({(int)WorkspaceTaskStatus.Completed},{(int)WorkspaceTaskStatus.Archived})
              AND EXISTS (SELECT 1 FROM task_events e WHERE e.task_id=t.task_id AND e.workspace_id=t.workspace_id
                AND e.event_type={(int)TaskEventType.TaskCompleted} AND e.correlation_id=g.receipt_id)
            """).ToListAsync(ct);
        return rows.ToHashSet(StringComparer.Ordinal);
    }
}
