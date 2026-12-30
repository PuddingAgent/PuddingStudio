using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;

namespace PuddingPlatform.Services.Pipelines;

internal static class TaskWorkflowSchema
{
    internal const string Requests = """
        CREATE TABLE IF NOT EXISTS task_start_requests(
            workspace_id TEXT NOT NULL, caller_id TEXT NOT NULL, request_id TEXT NOT NULL,
            task_id TEXT, digest TEXT NOT NULL, kind TEXT NOT NULL, execution_id TEXT NOT NULL,
            PRIMARY KEY(workspace_id,caller_id,request_id));
        """;

    // The outbox doubles as the durable lease and grant. Receipts cannot select a different
    // destination: each subscription references exactly one immutable dispatch identity.
    private const string RelayTables = """
        CREATE TABLE IF NOT EXISTS workflow_merges(
            gate TEXT PRIMARY KEY, run TEXT NOT NULL, branch TEXT NOT NULL, original TEXT NOT NULL,
            tip TEXT NOT NULL, candidate TEXT NOT NULL, reports TEXT NOT NULL,
            merged INTEGER, cleaned INTEGER);
        CREATE TABLE IF NOT EXISTS workflow_dispatches(
            operation TEXT PRIMARY KEY, workspace TEXT NOT NULL, task TEXT NOT NULL, run TEXT NOT NULL,
            node TEXT NOT NULL, generation INTEGER NOT NULL, mode TEXT NOT NULL, receiver TEXT NOT NULL,
            session TEXT NOT NULL, due INTEGER NOT NULL, state TEXT NOT NULL, policy TEXT NOT NULL,
            version INTEGER NOT NULL, request TEXT, command TEXT, result TEXT, accepted INTEGER,
            executing INTEGER NOT NULL DEFAULT 0,
            lease_until INTEGER, owner TEXT, error TEXT, created INTEGER NOT NULL,
            UNIQUE(run,node,generation,mode));
        CREATE INDEX IF NOT EXISTS ix_dispatch_pending ON workflow_dispatches(state,lease_until,due);
        CREATE TABLE IF NOT EXISTS workflow_subscriptions(
            operation TEXT NOT NULL REFERENCES workflow_dispatches(operation), source TEXT NOT NULL,
            kind TEXT NOT NULL, PRIMARY KEY(operation,source,kind));
        CREATE TABLE IF NOT EXISTS workflow_receipts(
            operation TEXT NOT NULL, source TEXT NOT NULL, event TEXT NOT NULL, kind TEXT NOT NULL,
            causation TEXT NOT NULL, accepted INTEGER NOT NULL, disposition TEXT NOT NULL,
            PRIMARY KEY(operation,source,event));
        CREATE TABLE IF NOT EXISTS workflow_projections(
            operation TEXT PRIMARY KEY, run TEXT NOT NULL, outcome TEXT NOT NULL, projected INTEGER);
        """;

    // Keep the expected set separately. Losing a link must never shrink the checklist.
    internal static readonly string Tables = Requests + RelayTables + $"""

        CREATE TABLE IF NOT EXISTS task_workflow_plans(
            workspace_id TEXT NOT NULL, task_id TEXT NOT NULL, delivery_revision INTEGER NOT NULL,
            slots TEXT NOT NULL CHECK(json_array_length(slots)>0), policy_hash TEXT, deadline TEXT,
            PRIMARY KEY(workspace_id,task_id,delivery_revision));
        CREATE TABLE IF NOT EXISTS task_workflow_links(
            workspace_id TEXT NOT NULL, task_id TEXT NOT NULL, delivery_revision INTEGER NOT NULL,
            slot_id TEXT NOT NULL, required INTEGER NOT NULL, run_id TEXT NOT NULL, revision_id TEXT NOT NULL,
            replaces_run_id TEXT,
            PRIMARY KEY(workspace_id,task_id,delivery_revision,slot_id),
            UNIQUE(workspace_id,task_id,delivery_revision,run_id));
        CREATE INDEX IF NOT EXISTS ix_task_workflow_run ON task_workflow_links(run_id);
        CREATE TABLE IF NOT EXISTS pipeline_verification_waits(
            wait_id TEXT PRIMARY KEY, run_id TEXT NOT NULL, node_id TEXT NOT NULL,
            attempt INTEGER NOT NULL, commit_sha TEXT NOT NULL, worktree TEXT NOT NULL,
            UNIQUE(run_id,node_id,attempt));
        CREATE TRIGGER IF NOT EXISTS workflow_wait_fixed BEFORE UPDATE ON pipeline_verification_waits
        BEGIN SELECT RAISE(ABORT,'workflow_wait_fixed'); END;
        CREATE TRIGGER IF NOT EXISTS workflow_plan_fixed BEFORE UPDATE ON task_workflow_plans
        BEGIN SELECT RAISE(ABORT,'workflow_plan_fixed'); END;
        CREATE TRIGGER IF NOT EXISTS workflow_plan_retained BEFORE DELETE ON task_workflow_plans
        BEGIN SELECT RAISE(ABORT,'workflow_plan_retained'); END;

        CREATE VIEW IF NOT EXISTS workflow_verifier_slots AS SELECT run_id,workspace_id FROM pipeline_runs WHERE 0;
        CREATE VIEW IF NOT EXISTS task_workflow_ready AS
        SELECT p.workspace_id, p.task_id, p.delivery_revision, p.policy_hash FROM task_workflow_plans p
        WHERE NOT EXISTS(
            SELECT 1 FROM json_each(p.slots) s
            LEFT JOIN task_workflow_links l ON l.workspace_id=p.workspace_id AND l.task_id=p.task_id
              AND l.delivery_revision=p.delivery_revision AND l.slot_id=json_extract(s.value,'$.slotId')
              AND l.required=json_extract(s.value,'$.required') AND l.run_id=json_extract(s.value,'$.runId')
              AND l.revision_id=json_extract(s.value,'$.revisionId')
            LEFT JOIN pipeline_runs r ON r.workspace_id=l.workspace_id AND r.task_id=l.task_id
              AND r.run_id=l.run_id AND r.revision_id=l.revision_id
            WHERE r.run_id IS NULL
              OR r.status NOT IN ({(int)TaskPipelineRunStatus.Completed},{(int)TaskPipelineRunStatus.Failed},{(int)TaskPipelineRunStatus.Cancelled})
              OR EXISTS(SELECT 1 FROM pipeline_node_runs n WHERE n.run_id=r.run_id AND
                 (n.status IN ({(int)PipelineNodeLifecycleStatus.Claimed},{(int)PipelineNodeLifecycleStatus.Running},{(int)PipelineNodeLifecycleStatus.Verifying})
                  OR (r.status={(int)TaskPipelineRunStatus.Cancelled} AND n.lease_id IS NOT NULL)))
              OR (l.required=1 AND (r.status!={(int)TaskPipelineRunStatus.Completed}
                  OR json_array_length(r.definition_json,'$.nodes') IS NOT
                      (SELECT count(*) FROM pipeline_node_runs n WHERE n.run_id=r.run_id)
                  OR NOT EXISTS(SELECT 1 FROM pipeline_node_runs n WHERE n.run_id=r.run_id
                      AND n.status={(int)PipelineNodeLifecycleStatus.Completed})
                  OR EXISTS(SELECT 1 FROM pipeline_node_runs n WHERE n.run_id=r.run_id
                      AND n.status NOT IN ({(int)PipelineNodeLifecycleStatus.Completed},{(int)PipelineNodeLifecycleStatus.Skipped})))));
        """;

    internal static readonly string Guards = $"""
        DROP VIEW IF EXISTS workflow_verifier_slots;
        CREATE VIEW workflow_verifier_slots AS
        SELECT w.run_id,g.workspace_id FROM pipeline_verification_waits w JOIN gate_runs g ON g.gate_run_id=w.wait_id
        WHERE (g.status='running' AND julianday(g.lease_until_utc)>julianday('now'))
           OR (g.status='review' AND julianday(g.deadline_utc)>julianday('now'));

        CREATE TRIGGER IF NOT EXISTS workflow_wait_superseded AFTER UPDATE OF status ON gate_runs
        WHEN NEW.source='workflow' AND NEW.status='superseded'
        BEGIN
            UPDATE pipeline_runs SET status={(int)TaskPipelineRunStatus.Failed}
            WHERE status IN ({(int)TaskPipelineRunStatus.Active},{(int)TaskPipelineRunStatus.Paused})
              AND run_id IN (SELECT w.run_id FROM pipeline_verification_waits w
                JOIN pipeline_node_runs n USING(run_id,node_id,attempt) WHERE w.wait_id=NEW.gate_run_id
                  AND n.status={(int)PipelineNodeLifecycleStatus.Verifying});
            UPDATE pipeline_node_runs SET status={(int)PipelineNodeLifecycleStatus.Failed},
              last_verification_reason='workflow.superseded'
            WHERE status={(int)PipelineNodeLifecycleStatus.Verifying} AND EXISTS(
                SELECT 1 FROM pipeline_verification_waits w WHERE w.wait_id=NEW.gate_run_id
                  AND w.run_id=pipeline_node_runs.run_id AND w.attempt=pipeline_node_runs.attempt
                  AND w.node_id=pipeline_node_runs.node_id);
        END;
        CREATE TRIGGER IF NOT EXISTS workflow_cancel_gate AFTER UPDATE OF status ON pipeline_runs
        WHEN NEW.status={(int)TaskPipelineRunStatus.Cancelled} AND OLD.status!=NEW.status
        BEGIN
            UPDATE workspace_tasks SET delivery_revision=delivery_revision+1
              WHERE workspace_id=NEW.workspace_id AND task_id=NEW.task_id AND current_gate_run_id IN
                (SELECT wait_id FROM pipeline_verification_waits WHERE run_id=NEW.run_id);
        END;

        CREATE TRIGGER IF NOT EXISTS workflow_fixed_handoff BEFORE UPDATE ON pipeline_handoff_envelopes
        WHEN EXISTS(SELECT 1 FROM pipeline_verification_waits WHERE wait_id=OLD.handoff_id)
        BEGIN SELECT RAISE(ABORT,'workflow_handoff_fixed'); END;
        CREATE TRIGGER IF NOT EXISTS workflow_completion_guard BEFORE UPDATE OF status ON workspace_tasks
        WHEN NEW.status={(int)WorkspaceTaskStatus.Completed} AND OLD.status!=NEW.status
          AND EXISTS(SELECT 1 FROM task_workflow_plans WHERE workspace_id=NEW.workspace_id AND task_id=NEW.task_id)
          AND NOT EXISTS(SELECT 1 FROM task_workflow_ready p WHERE p.workspace_id=NEW.workspace_id
              AND p.task_id=NEW.task_id AND p.delivery_revision=NEW.delivery_revision
              AND (p.policy_hash IS NULL OR EXISTS(SELECT 1 FROM gate_runs g WHERE g.gate_run_id=NEW.current_gate_run_id
                  AND g.source='workflow' AND g.status='settled')))
        BEGIN SELECT RAISE(ABORT,'workflow_requirements_missing'); END;
        """;
}
