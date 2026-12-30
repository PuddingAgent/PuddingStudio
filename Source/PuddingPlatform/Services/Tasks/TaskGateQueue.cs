using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

internal static class TaskGateQueue
{
    internal sealed record Candidate(string Workspace, string TaskId);

    internal sealed record PolicyWait(string Source, string Initiator, int Generation, string? ExecutionId, bool Duplicate)
    {
        internal const string MissingRule = "交付已提交，本任务尚未配置自动验收规则。请联系管理员补配规则，平台会继续验收，无需重复提交。";
        internal const string DuplicateRule = "本任务匹配了多条自动验收规则。请联系管理员只保留一条，平台会继续验收，无需重复提交。";
        internal string Message => Duplicate ? DuplicateRule : MissingRule +
            "如需放弃验收，请在执行结束后填写原因关闭任务。若仍有占用，请先停止执行。关闭不代表验收通过。";
    }

    // A policy lookup alone says nothing about whether the current delivery is waiting for this worker.
    internal static async Task<PolicyWait?> WaitingForPolicyAsync(PlatformDbContext db, TaskGateOptions? options,
        string workspace, string taskId, string? runId, CancellationToken ct)
    {
        if (runId == null || options == null) return null;
        var duplicate = !options.TryResolveCard(workspace, taskId, out var policy);
        if (!duplicate && policy != null) return null;
        return await db.Database.SqlQuery<PolicyWait>($"""
            SELECT g.source Source, g.initiator Initiator, g.lease_generation Generation,
                json_extract(g.snapshot_json, '$.executionId') ExecutionId, {duplicate} Duplicate
            FROM gate_runs g JOIN workspace_tasks t ON t.current_gate_run_id=g.gate_run_id
              AND t.workspace_id=g.workspace_id AND t.task_id=g.target_id AND t.delivery_revision=g.delivery_revision
              AND t.active_assignment_id IS g.assignment_id AND t.completion_receipt_id IS NULL
            WHERE g.gate_run_id={runId} AND g.workspace_id={workspace} AND g.target_id={taskId}
              AND ({duplicate} OR t.acceptance_criteria_markdown IS NULL)
              AND g.action='complete' AND g.target_kind='task' AND g.source IN ('assignment','post','workflow')
              AND g.status='queued' AND g.lease_owner IS NULL AND g.lease_until_utc IS NULL
            """).SingleOrDefaultAsync(ct);
    }

    // Discovery grants no authority. ClaimAsync rechecks the current revision, limits
    // and lease under the writer lock. Keep compensation and post-merge cleanup reachable.
    internal static Task<List<Candidate>> CandidatesAsync(PlatformDbContext db, TaskGatePolicy[] cards, CancellationToken ct)
    {
        var ids = GateJson.Serialize(cards.Select(c => c.TaskId));
        return db.Database.SqlQuery<Candidate>($"""
            SELECT g.workspace_id Workspace, g.target_id TaskId FROM gate_runs g
            JOIN workspace_tasks t ON t.workspace_id=g.workspace_id AND t.task_id=g.target_id
              AND t.current_gate_run_id=g.gate_run_id AND t.delivery_revision=g.delivery_revision
              AND t.active_assignment_id IS g.assignment_id AND t.completion_receipt_id IS NULL
            WHERE g.action='complete' AND g.target_kind='task' AND g.source IN ('assignment','post','workflow')
              AND g.status IN ('queued','review','approval','running')
              AND ((g.status<>'running' AND julianday(g.next_attempt_utc)<=julianday('now'))
                OR (g.status='running' AND julianday(g.lease_until_utc)<=julianday('now')))
            UNION ALL
            SELECT workspace_id, task_id FROM workspace_tasks WHERE task_id IN (SELECT value FROM json_each({ids}))
              AND ((current_gate_run_id IS NULL AND active_assignment_id IS NOT NULL)
                OR (current_gate_run_id IS NOT NULL AND completion_receipt_id IS NOT NULL))
            """).ToListAsync(ct);
    }

    internal static Task<TaskGateLease?> CurrentAsync(PlatformDbContext db, string id, CancellationToken ct)
        => db.Database.SqlQuery<TaskGateLease>($"""
            SELECT g.gate_run_id Id,g.workspace_id Workspace,g.target_id TaskId,g.assignment_id Assignment,
                g.source Source,g.initiator Initiator,g.delivery_revision Revision,g.contract_version Contract,g.snapshot_json Submission,
                g.required_checks_json Required,g.attempt Attempt,g.lease_generation Generation,
                coalesce(g.lease_owner,'') Owner,g.deadline_utc Deadline
            FROM gate_runs g JOIN workspace_tasks t ON t.current_gate_run_id=g.gate_run_id
              AND t.workspace_id=g.workspace_id AND t.task_id=g.target_id
              AND t.delivery_revision=g.delivery_revision AND g.assignment_id IS t.active_assignment_id
            WHERE g.gate_run_id={id} AND g.action='complete' AND g.target_kind='task'
              AND g.policy_version={TaskGateSchema.PolicyVersion} AND g.deadline_utc IS NOT NULL
              AND g.status IN ('running','review','approval','queued')
              AND ((g.source='assignment' AND t.status={(int)WorkspaceTaskStatus.InProgress})
                OR (g.source IN ('post','workflow') AND t.status IN ({(int)WorkspaceTaskStatus.Ready},{(int)WorkspaceTaskStatus.NeedsReview})))
            """).SingleOrDefaultAsync(ct);

    internal static async Task<TaskGateLease?> ClaimAsync(PlatformDbContext db, TaskGatePolicy policy, int slots,
        CancellationToken ct, int workers = Pipelines.SqliteTaskPipelineService.WorkerLimit, bool evidenceOnly = false)
    {
        var owner = Guid.NewGuid().ToString("N");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var changed = await db.Database.ExecuteSqlAsync($"""
            UPDATE gate_runs SET status='running',lease_generation=lease_generation+1,lease_owner={owner},
                lease_until_utc={now.AddMinutes(2)},deadline_utc=coalesce(deadline_utc,{now.AddHours(2)})
            WHERE workspace_id={policy.WorkspaceId} AND target_id={policy.TaskId}
              AND source IN ('assignment','post','workflow')
              AND gate_run_id=(SELECT current_gate_run_id FROM workspace_tasks WHERE workspace_id={policy.WorkspaceId}
                AND task_id={policy.TaskId})
              AND ((status IN ('queued','review','approval') AND julianday(next_attempt_utc)<=julianday('now'))
                OR (status='running' AND julianday(lease_until_utc)<=julianday('now')))
              AND (SELECT count(*) FROM gate_runs WHERE workspace_id={policy.WorkspaceId} AND status='running'
                AND julianday(lease_until_utc)>julianday('now')) < {Math.Clamp(slots, 1, 8)}
            """, ct);
        if (changed != 1) return null;
        var id = await db.WorkspaceTasks.Where(t => t.TaskId == policy.TaskId && t.WorkspaceId == policy.WorkspaceId)
            .Select(t => t.CurrentGateRunId).SingleAsync(ct);
        var lease = await CurrentAsync(db, id!, ct);
        if (lease == null) return null;
        // Dynamic review is for ordinary deliveries. Workflow runs, pinned machine snapshots and
        // internal disposition-only requests without a posted delivery still need their configured policy.
        if (evidenceOnly)
        {
            if (lease.Source == "workflow" || await SnapshotAsync(db, lease.Id, ct) != null) return null;
            var row = await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == lease.TaskId, ct);
            if (lease.Source == "assignment" && !TaskEvidence.Required(row) &&
                !await db.TaskComments.AnyAsync(c => c.WorkspaceId == lease.Workspace && c.TaskId == lease.TaskId &&
                    c.AuthorId == lease.Initiator && db.TaskPostDetails.Any(d => d.CommentId == c.CommentId && d.Deliverable), ct))
                return null;
        }
        if (lease.Source == "workflow" &&
            !await Pipelines.SqliteTaskPipelineService.FitsVerifierAsync(db, lease.Workspace, workers, ct)) return null;
        await tx.CommitAsync(ct);
        return lease;
    }

    internal static async Task<bool> RenewAsync(PlatformDbContext db, TaskGateLease lease, CancellationToken ct)
        => await db.Database.ExecuteSqlAsync($"""
            UPDATE gate_runs SET lease_until_utc={DateTimeOffset.UtcNow.AddMinutes(2)}
            WHERE gate_run_id={lease.Id} AND status='running' AND lease_owner={lease.Owner}
              AND lease_generation={lease.Generation} AND julianday(lease_until_utc)>julianday('now')
              AND EXISTS(SELECT 1 FROM workspace_tasks WHERE current_gate_run_id={lease.Id})
            """, ct) == 1;

    internal static async Task<TaskGateSnapshot?> SnapshotAsync(PlatformDbContext db, string id, CancellationToken ct)
    {
        var json = await db.Database.SqlQuery<string>($"""
            SELECT frozen AS Value FROM gate_task_snapshots WHERE run_id={id}
            """).SingleOrDefaultAsync(ct);
        return json == null ? null : GateJson.Read<TaskGateSnapshot>(json);
    }

    // All state transitions, including checkpoints, go through the live lease in a short writer transaction.
    internal static async Task<bool> WriteAsync(IDbContextFactory<PlatformDbContext> factory, TaskGateLease lease,
        Func<PlatformDbContext, Task> write, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await CurrentAsync(db, lease.Id, ct) != lease || !await RenewAsync(db, lease, ct)) return false;
        await write(db);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    internal static Task ReleaseAsync(PlatformDbContext db, TaskGateLease lease, string status, int seconds,
        CancellationToken ct, string? fault = null)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE gate_runs SET status={status},lease_owner=NULL,lease_until_utc=NULL,
              next_attempt_utc={DateTimeOffset.UtcNow.AddSeconds(seconds)},failure_code={fault},
              attempt=attempt+{(fault == null ? 0 : 1)}
            WHERE gate_run_id={lease.Id}
            """, ct);

    internal static async Task<bool> DecideAsync(PlatformDbContext db, string workspace, string taskId, string runId,
        string actor, bool approve, CancellationToken ct, int? expectedVersion = null)
    {
        // Scope and actor are derived from the authenticated request. A replay cannot replace the decision.
        return await db.Database.ExecuteSqlAsync($"""
            INSERT OR IGNORE INTO gate_task_decisions(run_id,job_id,actor,approved,decided_at)
            SELECT g.gate_run_id,'gate-'||g.gate_run_id||'-'||g.attempt,{actor},{approve},{DateTimeOffset.UtcNow}
            FROM gate_runs g JOIN gate_task_snapshots s ON g.gate_run_id=s.run_id
              JOIN workspace_tasks t ON t.current_gate_run_id=g.gate_run_id AND t.task_id=g.target_id
                AND t.workspace_id=g.workspace_id AND g.delivery_revision=t.delivery_revision
                AND g.assignment_id IS t.active_assignment_id
            WHERE g.workspace_id={workspace} AND g.target_id={taskId} AND g.action='complete'
              AND ({expectedVersion} IS NULL OR t.version={expectedVersion})
              AND g.gate_run_id={runId} AND g.status='approval' AND julianday(g.deadline_utc)>julianday('now')
              AND json_extract(s.frozen,'$.policy.approverId')={actor}
            """, ct) == 1;
    }
}
