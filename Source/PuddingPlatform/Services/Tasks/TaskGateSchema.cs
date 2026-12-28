using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

/// <summary>SQLite is the final guard for EF, raw SQL and bulk writers alike.</summary>
internal static class TaskGateSchema
{
    internal const int PolicyVersion = 1;
    private const int Done = (int)WorkspaceTaskStatus.Completed;
    private const int Archived = (int)WorkspaceTaskStatus.Archived;

    internal static async Task InstallAsync(PlatformDbContext db, CancellationToken ct)
    {
        if (!await db.Database.SqlQueryRaw<int>(
            "SELECT 1 AS Value FROM pragma_table_info('task_acceptance_evidence') WHERE name='delivery_revision'").AnyAsync(ct))
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE task_acceptance_evidence ADD COLUMN delivery_revision INTEGER", ct);
        await db.Database.ExecuteSqlRawAsync(Tables, ct);
        await db.Database.ExecuteSqlRawAsync(Guards, ct);
        // These tables have independent bootstrappers. The host creates both before workspace_tasks.
        var tables = await db.Database.SqlQueryRaw<string>(
            "SELECT name AS Value FROM sqlite_master WHERE type='table'").ToListAsync(ct);
        if (tables.Contains("task_execution_bindings"))
            await db.Database.ExecuteSqlRawAsync(ExecutionScope, ct);
        if (tables.Contains("pipeline_runs"))
            await InstallWorkflowsAsync(db, ct);
    }

    internal static async Task InstallWorkflowsAsync(PlatformDbContext db, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync(Pipelines.TaskWorkflowSchema.Tables, ct);
        await db.Database.ExecuteSqlRawAsync(Workflows, ct);
        if (await db.Database.SqlQueryRaw<int>(
            "SELECT 1 AS Value FROM sqlite_master WHERE type='table' AND name='gate_runs'").AnyAsync(ct))
            await db.Database.ExecuteSqlRawAsync(Pipelines.TaskWorkflowSchema.Guards, ct);
    }

    private const string Tables = """
        -- A versioned undo record, never a verification receipt. The writer inserts it in
        -- the same transaction as the status change, after checking the execution graph.
        CREATE TABLE IF NOT EXISTS task_todo_completions (
            workspace_id TEXT NOT NULL, task_id TEXT NOT NULL, version INTEGER NOT NULL,
            previous_status INTEGER NOT NULL, delivery_revision INTEGER NOT NULL, actor_id TEXT NOT NULL,
            PRIMARY KEY(workspace_id, task_id, version)
        );
        CREATE TRIGGER IF NOT EXISTS task_receipt_version AFTER INSERT ON task_acceptance_evidence
        WHEN NEW.delivery_revision IS NULL
        BEGIN
            UPDATE task_acceptance_evidence SET delivery_revision=(
                SELECT delivery_revision FROM workspace_tasks WHERE workspace_id=NEW.workspace_id
                  AND task_id=NEW.task_id AND version=NEW.task_version)
            WHERE verification_id=NEW.verification_id;
        END;
        CREATE TABLE IF NOT EXISTS gate_runs (
            gate_run_id TEXT PRIMARY KEY NOT NULL,
            workspace_id TEXT NOT NULL, action TEXT NOT NULL, target_kind TEXT NOT NULL, target_id TEXT NOT NULL,
            delivery_revision INTEGER NOT NULL, contract_version TEXT NOT NULL, policy_version INTEGER NOT NULL,
            initiator TEXT NOT NULL, assignment_id TEXT, source TEXT NOT NULL,
            snapshot_json TEXT NOT NULL CHECK(json_valid(snapshot_json)),
            required_checks_json TEXT NOT NULL CHECK(json_type(required_checks_json)='array'
                AND json_array_length(required_checks_json)>0),
            status TEXT NOT NULL DEFAULT 'queued', attempt INTEGER NOT NULL DEFAULT 1,
            created_at_utc TEXT NOT NULL, deadline_utc TEXT, next_attempt_utc TEXT,
            lease_owner TEXT, lease_generation INTEGER NOT NULL DEFAULT 0, lease_until_utc TEXT,
            evidence_summary TEXT, failure_code TEXT, receipt_id TEXT UNIQUE,
            UNIQUE(workspace_id,action,target_kind,target_id,delivery_revision,contract_version,policy_version)
        );
        CREATE TABLE IF NOT EXISTS gate_check_results (
            gate_run_id TEXT NOT NULL REFERENCES gate_runs(gate_run_id), check_id TEXT NOT NULL,
            attempt INTEGER NOT NULL, lease_generation INTEGER NOT NULL, status TEXT NOT NULL,
            evidence_json TEXT NOT NULL CHECK(json_valid(evidence_json)), review_job_id TEXT,
            created_at_utc TEXT NOT NULL, PRIMARY KEY(gate_run_id,check_id,attempt)
        );
        CREATE INDEX IF NOT EXISTS ix_gate_due ON gate_runs(workspace_id,status,next_attempt_utc);
        CREATE INDEX IF NOT EXISTS ix_gate_pending ON gate_runs(status,workspace_id,target_id)
            WHERE status IN ('queued','review','approval','running');
        CREATE TABLE IF NOT EXISTS gate_task_snapshots(
            run_id TEXT PRIMARY KEY REFERENCES gate_runs(gate_run_id),
            frozen TEXT NOT NULL CHECK(json_valid(frozen)), frozen_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS gate_machine_reports(
            run_id TEXT NOT NULL REFERENCES gate_task_snapshots(run_id), check_id TEXT NOT NULL,
            generation INTEGER NOT NULL, report TEXT NOT NULL CHECK(json_valid(report)),
            original BLOB NOT NULL, mutant BLOB, PRIMARY KEY(run_id,check_id));
        CREATE TABLE IF NOT EXISTS gate_review_deliveries(
            run_id TEXT NOT NULL REFERENCES gate_task_snapshots(run_id), job_id TEXT PRIMARY KEY,
            event_id TEXT NOT NULL UNIQUE, verified INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS gate_task_decisions(
            run_id TEXT PRIMARY KEY REFERENCES gate_task_snapshots(run_id), job_id TEXT UNIQUE NOT NULL,
            actor TEXT NOT NULL, approved INTEGER NOT NULL, decided_at TEXT NOT NULL, consumed_at TEXT);
        CREATE TABLE IF NOT EXISTS gate_task_returns(
            run_id TEXT PRIMARY KEY REFERENCES gate_runs(gate_run_id), fingerprint TEXT NOT NULL,
            repair INTEGER NOT NULL, ticket TEXT NOT NULL CHECK(json_valid(ticket)));
        CREATE TRIGGER IF NOT EXISTS gate_snapshot_no_delete BEFORE DELETE ON gate_task_snapshots
        BEGIN SELECT RAISE(ABORT,'gate_snapshot_immutable'); END;
        CREATE TRIGGER IF NOT EXISTS gate_machine_no_delete BEFORE DELETE ON gate_machine_reports
        BEGIN SELECT RAISE(ABORT,'gate_machine_immutable'); END;
        CREATE TRIGGER IF NOT EXISTS gate_snapshot_fixed BEFORE UPDATE ON gate_task_snapshots
        BEGIN SELECT RAISE(ABORT,'gate_snapshot_immutable'); END;
        CREATE TRIGGER IF NOT EXISTS gate_machine_fixed BEFORE UPDATE ON gate_machine_reports
        BEGIN SELECT RAISE(ABORT,'gate_machine_immutable'); END;
        CREATE TRIGGER IF NOT EXISTS gate_machine_current BEFORE INSERT ON gate_machine_reports
        WHEN NOT EXISTS(SELECT 1 FROM gate_runs g JOIN workspace_tasks t ON t.current_gate_run_id=g.gate_run_id
            WHERE g.gate_run_id=NEW.run_id AND g.status='running' AND g.lease_generation=NEW.generation
              AND julianday(g.lease_until_utc)>julianday('now') AND t.delivery_revision=g.delivery_revision)
        BEGIN SELECT RAISE(ABORT,'gate_machine_stale'); END;
        DROP TRIGGER IF EXISTS gate_task_proof;
        CREATE TRIGGER gate_task_proof BEFORE UPDATE OF status ON gate_runs
        WHEN NEW.source IN ('assignment','post','workflow') AND NEW.status='settled' AND NOT EXISTS(
            SELECT 1 FROM gate_task_snapshots s WHERE s.run_id=NEW.gate_run_id
              AND EXISTS(SELECT 1 FROM gate_review_deliveries v WHERE v.run_id=s.run_id
                  AND v.job_id='gate-'||s.run_id||'-'||NEW.attempt AND v.verified=1)
              AND json_array_length(s.frozen,'$.selected')>0
              AND NOT EXISTS(SELECT 1 FROM json_each(s.frozen,'$.selected') c WHERE NOT EXISTS(
                SELECT 1 FROM gate_machine_reports m WHERE m.run_id=s.run_id AND m.check_id=c.value
                    AND json_extract(m.report,'$.failure') IS NULL))
              AND NOT EXISTS(SELECT 1 FROM gate_check_results r WHERE r.gate_run_id=s.run_id
                AND r.attempt=NEW.attempt AND r.review_job_id IS NOT ('gate-'||s.run_id||'-'||NEW.attempt))
              AND (json_extract(s.frozen,'$.policy.approverId') IS NULL OR EXISTS(
                SELECT 1 FROM gate_task_decisions d WHERE d.run_id=s.run_id AND d.approved=1
                  AND d.actor=json_extract(s.frozen,'$.policy.approverId') AND d.consumed_at IS NOT NULL
                  AND d.job_id='gate-'||s.run_id||'-'||NEW.attempt)))
        BEGIN SELECT RAISE(ABORT,'gate_proof_missing'); END;
        CREATE TRIGGER IF NOT EXISTS gate_results_current BEFORE INSERT ON gate_check_results
        WHEN NOT EXISTS (
            SELECT 1 FROM gate_runs g JOIN workspace_tasks t ON t.current_gate_run_id=g.gate_run_id
              AND t.workspace_id=g.workspace_id AND t.task_id=g.target_id AND t.delivery_revision=g.delivery_revision
            WHERE g.gate_run_id=NEW.gate_run_id AND g.status='running'
              AND g.attempt=NEW.attempt AND g.lease_generation=NEW.lease_generation
              AND g.lease_owner IS NOT NULL AND julianday(g.lease_until_utc)>julianday('now')
              AND EXISTS(SELECT 1 FROM json_each(g.required_checks_json) WHERE value=NEW.check_id)
        ) OR EXISTS(SELECT 1 FROM gate_check_results WHERE gate_run_id=NEW.gate_run_id
                    AND check_id=NEW.check_id AND attempt=NEW.attempt)
        BEGIN SELECT RAISE(ABORT,'gate_result_stale'); END;
        CREATE TRIGGER IF NOT EXISTS gate_results_no_update BEFORE UPDATE ON gate_check_results
        BEGIN SELECT RAISE(ABORT,'gate_result_immutable'); END;
        CREATE TRIGGER IF NOT EXISTS gate_results_no_delete BEFORE DELETE ON gate_check_results
        BEGIN SELECT RAISE(ABORT,'gate_result_immutable'); END;
        CREATE TRIGGER IF NOT EXISTS gate_identity_immutable BEFORE UPDATE OF
            gate_run_id,workspace_id,action,target_kind,target_id,delivery_revision,contract_version,
            policy_version,assignment_id,source,snapshot_json,required_checks_json ON gate_runs
        BEGIN SELECT RAISE(ABORT,'gate_identity_immutable'); END;
        """;

    private static readonly string Guards = $"""
        CREATE VIEW IF NOT EXISTS task_verified_gates AS
        SELECT g.* FROM gate_runs g
        WHERE g.action='complete' AND g.target_kind='task' AND g.policy_version={PolicyVersion}
          AND g.status IN ('passed','settled') AND length(trim(g.contract_version))>0
          AND json_array_length(g.required_checks_json)>0
          AND json_array_length(g.required_checks_json)=(SELECT count(DISTINCT value) FROM json_each(g.required_checks_json))
          AND NOT EXISTS(
            SELECT 1 FROM json_each(g.required_checks_json) c
            WHERE c.type!='text' OR length(trim(c.value))=0 OR NOT EXISTS(
                SELECT 1 FROM gate_check_results r WHERE r.gate_run_id=g.gate_run_id AND r.check_id=c.value
                  AND r.attempt=g.attempt AND r.lease_generation=g.lease_generation
                  AND r.status='passed' AND json_array_length(r.evidence_json)>0
                  AND NOT EXISTS (SELECT 1 FROM json_each(r.evidence_json) ref
                                  WHERE ref.type!='text' OR length(trim(ref.value))=0)))
          AND (g.source!='receipt' OR EXISTS(
            SELECT 1 FROM task_acceptance_evidence e WHERE e.verification_id=json_extract(g.snapshot_json,'$.verificationId')
              AND e.workspace_id=g.workspace_id AND e.task_id=g.target_id AND e.revoked=0
              AND e.delivery_revision=g.delivery_revision));

        CREATE TRIGGER IF NOT EXISTS task_no_completed_insert BEFORE INSERT ON workspace_tasks
        WHEN NEW.status={Done}
        BEGIN SELECT RAISE(ABORT,'completion_requires_gate'); END;

        SAVEPOINT install_task_completion_guard;
        DROP TRIGGER IF EXISTS task_completion_guard;
        CREATE TRIGGER task_completion_guard BEFORE UPDATE ON workspace_tasks
        WHEN NEW.status={Done} AND (OLD.status!={Done} OR NEW.completion_receipt_id IS NOT OLD.completion_receipt_id
            OR NEW.task_id!=OLD.task_id OR NEW.workspace_id!=OLD.workspace_id
            OR NEW.delivery_revision!=OLD.delivery_revision OR NEW.current_gate_run_id IS NOT OLD.current_gate_run_id)
          AND NOT EXISTS(
            SELECT 1 FROM task_verified_gates g WHERE g.gate_run_id=OLD.current_gate_run_id
              AND g.gate_run_id=NEW.current_gate_run_id AND g.receipt_id=NEW.completion_receipt_id
              AND g.status='settled' AND g.target_id=OLD.task_id AND g.workspace_id=OLD.workspace_id
              AND g.target_id=NEW.task_id AND g.workspace_id=NEW.workspace_id
              AND g.delivery_revision=OLD.delivery_revision AND g.delivery_revision=NEW.delivery_revision
              AND OLD.completion_receipt_id IS NULL AND g.assignment_id IS OLD.active_assignment_id
              AND OLD.status IN ({(int)WorkspaceTaskStatus.Ready},{(int)WorkspaceTaskStatus.NeedsReview},
                  {(int)WorkspaceTaskStatus.Assigned},{(int)WorkspaceTaskStatus.InProgress})
              AND NEW.active_assignment_id IS NULL AND NEW.completed_at_utc IS NOT NULL)
          AND NOT (
            OLD.status IN ({(int)WorkspaceTaskStatus.Backlog},{(int)WorkspaceTaskStatus.Ready})
            AND NEW.task_id=OLD.task_id AND NEW.workspace_id=OLD.workspace_id
            AND NEW.delivery_revision=OLD.delivery_revision AND NEW.version=OLD.version+1
            AND NEW.current_gate_run_id IS NULL AND OLD.current_gate_run_id IS NULL
            AND NEW.completion_receipt_id IS NULL AND OLD.completion_receipt_id IS NULL
            AND NEW.active_assignment_id IS NULL AND OLD.active_assignment_id IS NULL
            AND NEW.completed_at_utc IS NOT NULL AND OLD.auto_dispatch_enabled=0 AND NEW.auto_dispatch_enabled=0
            AND OLD.dispatch_policy_template_id IS NULL AND NEW.dispatch_policy_template_id IS NULL
            AND OLD.verification_rule_pack_ids IS NEW.verification_rule_pack_ids
            AND (OLD.verification_rule_pack_ids IS NULL OR CASE WHEN json_valid(OLD.verification_rule_pack_ids)
                THEN json(OLD.verification_rule_pack_ids)='[]' ELSE 0 END)
            AND trim(coalesce(OLD.acceptance_criteria,''),char(9,10,13,32))=''
            AND OLD.task_type='general' AND OLD.work_item_kind='task'
            AND NOT EXISTS(SELECT 1 FROM task_assignment_attempts WHERE task_id=OLD.task_id)
            AND NOT EXISTS(SELECT 1 FROM task_dependencies WHERE workspace_id=OLD.workspace_id AND predecessor_task_id=OLD.task_id)
            AND EXISTS(SELECT 1 FROM task_todo_completions t WHERE t.workspace_id=OLD.workspace_id
                AND t.task_id=OLD.task_id AND t.version=NEW.version AND t.previous_status=OLD.status
                AND t.delivery_revision=OLD.delivery_revision AND t.actor_id=NEW.updated_by))
          AND NOT (
            OLD.status IN ({(int)WorkspaceTaskStatus.Ready},{(int)WorkspaceTaskStatus.Backlog})
            AND NEW.task_id=OLD.task_id AND NEW.workspace_id=OLD.workspace_id
            AND NEW.delivery_revision=OLD.delivery_revision AND NEW.version=OLD.version+1
            AND NEW.current_gate_run_id IS NULL AND OLD.current_gate_run_id IS NULL
            AND OLD.completion_receipt_id IS NULL AND NEW.completion_receipt_id IS NULL
            AND NEW.active_assignment_id IS NULL AND OLD.active_assignment_id IS NULL
            AND NEW.completed_at_utc IS NOT NULL AND NEW.auto_dispatch_enabled=0
            AND NEW.dispatch_policy_template_id IS OLD.dispatch_policy_template_id
            AND EXISTS(SELECT 1 FROM task_stage_verdicts v JOIN task_stages a
                ON a.task=v.task AND a.ws=v.ws AND a.ordinal=5
                WHERE v.task=OLD.task_id AND v.ws=OLD.workspace_id
                AND json_extract(v.body,'$.snapshot.stageId')=a.id
                AND json_extract(v.body,'$.snapshot.status')='passed'
                AND json_extract(v.body,'$.snapshot.runId')=json_extract(a.body,'$.runId'))
            AND 6=(SELECT count(*) FROM task_stages s WHERE s.ws=OLD.workspace_id AND s.task=OLD.task_id
                AND json_extract(s.body,'$.templateId')=OLD.dispatch_policy_template_id
                AND json_extract(s.body,'$.status')=s.state
                AND ((s.ordinal=0 AND s.kind='research' AND s.state='passed')
                  OR (s.ordinal BETWEEN 1 AND 4 AND s.state IN ('passed','skipped'))
                  OR (s.ordinal=5 AND s.kind='archive' AND s.state='passed'
                      AND json_extract(s.body,'$.runId') IS NOT NULL))))
        BEGIN SELECT RAISE(ABORT,'completion_requires_gate'); END;
        RELEASE install_task_completion_guard;

        CREATE TRIGGER IF NOT EXISTS task_delivery_changed AFTER UPDATE ON workspace_tasks
        WHEN NEW.acceptance_criteria IS NOT OLD.acceptance_criteria OR NEW.description IS NOT OLD.description
          OR NEW.task_type!=OLD.task_type OR NEW.required_capabilities_json!=OLD.required_capabilities_json
          OR NEW.required_provider_id IS NOT OLD.required_provider_id OR NEW.required_model_id IS NOT OLD.required_model_id
          OR (NEW.status!={Done} AND NEW.active_assignment_id IS NOT OLD.active_assignment_id)
          OR (OLD.current_gate_run_id IS NOT NULL AND OLD.status!={Done} AND OLD.status!=NEW.status AND NEW.status IN (
              {Archived},
              {(int)WorkspaceTaskStatus.Cancelled},{(int)WorkspaceTaskStatus.Closed},{(int)WorkspaceTaskStatus.Failed}))
        BEGIN
            SELECT CASE WHEN NEW.status={Done} THEN RAISE(ABORT,'completion_requires_gate') END;
            UPDATE workspace_tasks SET delivery_revision=delivery_revision+1 WHERE task_id=NEW.task_id;
        END;
        CREATE TRIGGER IF NOT EXISTS task_revision_changed AFTER UPDATE OF delivery_revision ON workspace_tasks
        WHEN OLD.delivery_revision!=NEW.delivery_revision
        BEGIN
            SELECT CASE WHEN NEW.delivery_revision<=OLD.delivery_revision THEN RAISE(ABORT,'delivery_revision_stale') END;
            UPDATE gate_runs SET status='superseded',failure_code='delivery_changed'
              WHERE workspace_id=NEW.workspace_id AND target_kind='task' AND target_id=NEW.task_id
                AND delivery_revision<NEW.delivery_revision AND status NOT IN ('settled','superseded');
            UPDATE workspace_tasks SET current_gate_run_id=NULL WHERE task_id=NEW.task_id;
        END;
        CREATE TRIGGER IF NOT EXISTS task_deliverable_added AFTER INSERT ON task_post_details
        WHEN NEW.deliverable=1
        BEGIN
            UPDATE workspace_tasks SET delivery_revision=delivery_revision+1
              WHERE (workspace_id,task_id)=(SELECT workspace_id,task_id FROM task_comments WHERE comment_id=NEW.comment_id)
                AND status NOT IN ({Done},{Archived});
        END;
        """;

    private const string ExecutionScope = """
        CREATE TRIGGER IF NOT EXISTS task_scope_changed AFTER UPDATE OF worktree,branch ON task_execution_bindings
        WHEN NEW.worktree IS NOT OLD.worktree OR NEW.branch IS NOT OLD.branch
        BEGIN
            UPDATE workspace_tasks SET delivery_revision=delivery_revision+1
              WHERE task_id=NEW.task_id AND active_assignment_id=NEW.assignment_id;
        END;
        CREATE TRIGGER IF NOT EXISTS task_scope_removed AFTER DELETE ON task_execution_bindings
        WHEN OLD.worktree IS NOT NULL OR OLD.branch IS NOT NULL
        BEGIN
            UPDATE workspace_tasks SET delivery_revision=delivery_revision+1
              WHERE task_id=OLD.task_id AND active_assignment_id=OLD.assignment_id;
        END;
        CREATE TRIGGER IF NOT EXISTS task_scope_bound AFTER INSERT ON task_execution_bindings
        WHEN NEW.worktree IS NOT NULL OR NEW.branch IS NOT NULL
        BEGIN
            UPDATE workspace_tasks SET delivery_revision=delivery_revision+1
              WHERE task_id=NEW.task_id AND active_assignment_id=NEW.assignment_id;
        END;
        """;

    private static readonly string Workflows = $"""
        CREATE TRIGGER IF NOT EXISTS task_workflow_changed AFTER UPDATE OF task_id,workspace_id,graph_id,revision_id ON pipeline_runs
        WHEN NEW.task_id IS NOT OLD.task_id OR NEW.workspace_id!=OLD.workspace_id
          OR NEW.graph_id!=OLD.graph_id OR NEW.revision_id IS NOT OLD.revision_id
        BEGIN
            UPDATE workspace_tasks SET delivery_revision=delivery_revision+1 WHERE status NOT IN ({Done},{Archived})
              AND ((task_id=OLD.task_id AND workspace_id=OLD.workspace_id)
                OR (task_id=NEW.task_id AND workspace_id=NEW.workspace_id));
        END;
        CREATE TRIGGER IF NOT EXISTS task_workflow_removed AFTER DELETE ON pipeline_runs WHEN OLD.task_id IS NOT NULL
        BEGIN
            UPDATE workspace_tasks SET delivery_revision=delivery_revision+1
              WHERE task_id=OLD.task_id AND workspace_id=OLD.workspace_id AND status NOT IN ({Done},{Archived});
        END;
        DROP TRIGGER IF EXISTS task_workflow_added;
        CREATE TRIGGER task_workflow_added AFTER INSERT ON pipeline_runs WHEN NEW.task_id IS NOT NULL
          AND NOT EXISTS(SELECT 1 FROM pipeline_child_runs WHERE child_run_id=NEW.run_id)
        BEGIN
            UPDATE workspace_tasks SET delivery_revision=delivery_revision+1
              WHERE task_id=NEW.task_id AND workspace_id=NEW.workspace_id AND status NOT IN ({Done},{Archived});
        END;
        """;
}
