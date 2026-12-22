using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.Pipelines;

internal sealed record WorkflowWait(string RunId, string NodeId, int Attempt, string Head, string Worktree, bool Active);

public sealed partial class SqliteTaskPipelineService
{
    // Only retire platform leases after the merge and gate receipt are durable. A busy or dirty
    // checkout is kept for the next reconciliation. No branch or history is deleted.
    internal async Task ReleaseMergedAsync(PlatformDbContext db, string gate, CancellationToken ct)
    {
        var runId = await db.Database.SqlQuery<string>($"""
            SELECT run Value FROM workflow_merges WHERE gate={gate} AND merged IS NOT NULL AND cleaned IS NULL
            """).SingleOrDefaultAsync(ct);
        if (runId == null || await GetRunAsync(runId, ct) is not { Status: TaskPipelineRunStatus.Completed } run) return;
        foreach (var node in run.Nodes.Where(n => n.LeaseId != null && Directory.Exists(n.WorkingDirectoryPath)))
        {
            await _isolation.ReleaseAsync(new()
            {
                LeaseId = node.LeaseId!, RunId = runId, NodeId = node.NodeId, Attempt = node.Attempt,
                WorkingDirectoryPath = node.WorkingDirectoryPath!, GitBranchName = node.GitBranchName,
                GitRepositoryRoot = node.GitRepositoryRoot, RequireCleanWorktree = true,
                EffectiveMode = PuddingWorkspaceIsolation.Contracts.WorkspaceIsolationMode.IsolatePerNode
            }, false, ct);
        }
        await db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_merges SET cleaned={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} WHERE gate={gate}
            """, ct);
    }

    internal static async Task<WorkflowWait> GetWaitAsync(PlatformDbContext db, TaskGateLease lease, TaskGatePolicy policy,
        CancellationToken ct)
    {
        var wait = await db.Database.SqlQuery<WorkflowWait>($"""
            SELECT w.run_id RunId,w.node_id NodeId,w.attempt Attempt,w.commit_sha Head,w.worktree Worktree,
                r.status={(int)TaskPipelineRunStatus.Active} Active
            FROM pipeline_verification_waits w JOIN pipeline_node_runs n USING(run_id,node_id,attempt)
            JOIN pipeline_runs r USING(run_id) JOIN task_workflow_links l ON l.run_id=r.run_id
              AND l.workspace_id=r.workspace_id AND l.task_id=r.task_id AND l.revision_id=r.revision_id
            JOIN task_workflow_plans p ON p.workspace_id=l.workspace_id AND p.task_id=l.task_id
              AND p.delivery_revision=l.delivery_revision
            WHERE w.wait_id={lease.Id} AND n.status={(int)PipelineNodeLifecycleStatus.Verifying}
              AND n.head_commit_sha=w.commit_sha AND n.working_directory_path=w.worktree
              AND r.graph_id={SingleGraph} AND r.workspace_id={lease.Workspace} AND r.task_id={lease.TaskId}
              AND l.delivery_revision={lease.Revision} AND l.required=1 AND l.slot_id='main'
              AND json_array_length(p.slots)=1 AND json_extract(p.slots,'$[0].runId')=r.run_id
              AND p.policy_hash={policy.Hash} AND p.deadline={lease.Deadline}
            """).SingleOrDefaultAsync(ct);
        if (wait == null || policy.Workflow == null || lease.Assignment != null || lease.Initiator != policy.AuthorId)
            throw new GateIssue("workflow_wait_mismatch");
        return wait;
    }

    // Runs in the HG-3 lease transaction. A duplicate callback cannot commit a second envelope.
    internal static async Task FinishWaitAsync(PlatformDbContext db, TaskGateLease lease, TaskGateSnapshot? snapshot,
        string? ticket, bool retry, CancellationToken ct)
    {
        var wait = await db.Database.SqlQuery<WorkflowWait>($"""
            SELECT run_id RunId,node_id NodeId,attempt Attempt,commit_sha Head,worktree Worktree,1 Active
            FROM pipeline_verification_waits WHERE wait_id={lease.Id}
            """).SingleAsync(ct);
        var ok = ticket == null;
        var next = ok ? PipelineNodeLifecycleStatus.Completed :
            retry ? PipelineNodeLifecycleStatus.Ready : PipelineNodeLifecycleStatus.Failed;
        var state = ok ? TaskPipelineRunStatus.Completed : retry ? TaskPipelineRunStatus.Active : TaskPipelineRunStatus.Failed;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await RecordGateAsync(db, lease, wait, ok ? "passed" : retry ? "returned" : "failed", now, ct);
        var run = wait.RunId;
        var node = wait.NodeId;
        var changed = await db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_node_runs SET status={(int)next},attempt=attempt+{(retry ? 1 : 0)},updated_at={now},
                last_verification_reason={(ok ? "workflow.verified" : "workflow.returned")},last_verification_summary={ticket ?? lease.Id}
            WHERE run_id={run} AND node_id={node} AND attempt={wait.Attempt}
                AND status={(int)PipelineNodeLifecycleStatus.Verifying}
            """, ct);
        if (changed != 1) throw new GateIssue("workflow_wait_stale");
        await db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_runs SET status={(int)state},updated_at={now},completed_at=CASE WHEN {retry} THEN NULL ELSE {now} END
            WHERE run_id={run};
            UPDATE pipeline_node_attempts SET fired_port={(ok ? "completed" : "failed")},finished_at={now}
            WHERE run_id={run} AND node_id={node} AND attempt={wait.Attempt}
            """, ct);
        var conn = db.Database.GetDbConnection();
        var tx = db.Database.CurrentTransaction!.GetDbTransaction();
        if (ok)
        {
            if (snapshot == null || snapshot.Commit != wait.Head) throw new GateIssue("workflow_head_changed");
            var summary = "gate://" + lease.Id;
            if (snapshot.Policy.Workflow?.Relay?.ExecutorPool != null)
            {
                var review = await TaskGateReview.LoadAsync(db, lease, snapshot, ct);
                var signatures = await db.Database.SqlQuery<string>($"""
                    SELECT receiver Value FROM workflow_dispatches WHERE run={run} AND node={node}
                      AND generation={wait.Attempt} AND mode='crewVerifier' AND state='signed'
                      AND session={"sign-" + lease.Id} AND policy={snapshot.Policy.Hash}
                    """).ToListAsync(ct);
                if (snapshot.Policy.Workflow.Relay.VerifierPool != null && signatures.Count != 1)
                    throw new GateIssue("workflow_signature_missing");
                string? mergedCommit = null;
                if (snapshot.Policy.Workflow.Relay.MergeBranch is { } target)
                {
                    mergedCommit = await db.Database.SqlQuery<string>($"""
                        SELECT candidate Value FROM workflow_merges WHERE gate={lease.Id} AND run={run}
                          AND original={snapshot.Commit} AND branch={target} AND merged IS NULL
                        """).SingleOrDefaultAsync(ct) ?? throw new GateIssue("merge_receipt_missing");
                }
                summary = GateJson.Serialize(new { gate = summary, snapshot.Commit, mergedCommit, diff = GateJson.Hash(snapshot.Diff),
                    trx = review.Reports, verifier = signatures.SingleOrDefault(), lease.JobId });
            }
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO pipeline_handoff_envelopes(handoff_id,run_id,from_node_id,to_node_ids_json,status,
                    summary_markdown,base_commit_sha,head_commit_sha,changed_files_json,diff_summary,
                    l1_passed,l2_decision,loop_count,updated_at)
                VALUES({lease.Id},{run},{node},'[]','committed',{summary},{snapshot.Policy.BaseCommit},
                    {snapshot.Commit},{GateJson.Serialize(snapshot.Files)},{snapshot.Diff},1,
                    {(int)PipelineVerificationDecision.Handoff},{wait.Attempt},{now})
                """, ct);
        }
        else
        {
            await AppendMessageInternalAsync(conn, tx, run, node, "checker", "task-gate", ticket!, null, null, now, ct);
            if (retry)
            {
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE workspace_tasks SET delivery_revision=delivery_revision+1
                    WHERE current_gate_run_id={lease.Id} AND delivery_revision={lease.Revision}
                    """, ct);
                await BindAsync(db, lease.Workspace, lease.TaskId,
                    [new("main", true, run, Revision(snapshot!.Policy))], snapshot!.Policy, ct);
            }
        }
        await AppendEventInternalAsync(conn, tx, run, ok ? TaskPipelineEventTypes.HandoffCommitted : "pipeline.node.returned",
            node, "task-gate", lease.Id, now, ct);
    }
}
