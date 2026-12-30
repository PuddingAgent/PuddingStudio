using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Pipelines;

internal static class WorkflowSettlementStore
{
    internal static IQueryable<string> MergeRun(
        PlatformDbContext db, string gate)
        => db.Database.SqlQuery<string>($"""
            SELECT run Value FROM workflow_merges WHERE gate={gate} AND merged IS NOT NULL AND cleaned IS NULL
            """);

    internal static Task<int> MarkCleanedAsync(
        PlatformDbContext db, string gate, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_merges SET cleaned={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} WHERE gate={gate}
            """, ct);

    internal static IQueryable<WorkflowWait> ActiveWait(
        PlatformDbContext db, string leaseId, string leaseWorkspace, string leaseTaskId, long leaseRevision,
        string policyHash, DateTimeOffset leaseDeadline)
        => db.Database.SqlQuery<WorkflowWait>($"""
            SELECT w.run_id RunId,w.node_id NodeId,w.attempt Attempt,w.commit_sha Head,w.worktree Worktree,
                r.status={(int)TaskPipelineRunStatus.Active} Active
            FROM pipeline_verification_waits w JOIN pipeline_node_runs n USING(run_id,node_id,attempt)
            JOIN pipeline_runs r USING(run_id) JOIN task_workflow_links l ON l.run_id=r.run_id
              AND l.workspace_id=r.workspace_id AND l.task_id=r.task_id AND l.revision_id=r.revision_id
            JOIN task_workflow_plans p ON p.workspace_id=l.workspace_id AND p.task_id=l.task_id
              AND p.delivery_revision=l.delivery_revision
            WHERE w.wait_id={leaseId} AND n.status={(int)PipelineNodeLifecycleStatus.Verifying}
              AND n.head_commit_sha=w.commit_sha AND n.working_directory_path=w.worktree
              AND r.graph_id={PipelineDefinitionStore.SingleGraph} AND r.workspace_id={leaseWorkspace} AND r.task_id={leaseTaskId}
              AND l.delivery_revision={leaseRevision} AND l.required=1 AND l.slot_id='main'
              AND json_array_length(p.slots)=1 AND json_extract(p.slots,'$[0].runId')=r.run_id
              AND p.policy_hash={policyHash} AND p.deadline={leaseDeadline}
            """);

    internal static IQueryable<WorkflowWait> WaitByGate(
        PlatformDbContext db, string leaseId)
        => db.Database.SqlQuery<WorkflowWait>($"""
            SELECT run_id RunId,node_id NodeId,attempt Attempt,commit_sha Head,worktree Worktree,1 Active
            FROM pipeline_verification_waits WHERE wait_id={leaseId}
            """);

    internal static Task<int> SettleNodeAsync(
        PlatformDbContext db, PipelineNodeLifecycleStatus next, bool retry, long now, bool ok, string? run,
        string? node, WorkflowWait wait, string ticketleaseId, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_node_runs SET status={(int)next},attempt=attempt+{(retry ? 1 : 0)},updated_at={now},
                last_verification_reason={(ok ? "workflow.verified" : "workflow.returned")},last_verification_summary={ticketleaseId}
            WHERE run_id={run} AND node_id={node} AND attempt={wait.Attempt}
                AND status={(int)PipelineNodeLifecycleStatus.Verifying}
            """, ct);

    internal static Task<int> SettleRunAsync(
        PlatformDbContext db, TaskPipelineRunStatus state, long now, bool retry, string? run, bool ok,
        string? node, WorkflowWait wait, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_runs SET status={(int)state},updated_at={now},completed_at=CASE WHEN {retry} THEN NULL ELSE {now} END
            WHERE run_id={run};
            UPDATE pipeline_node_attempts SET fired_port={(ok ? "completed" : "failed")},finished_at={now}
            WHERE run_id={run} AND node_id={node} AND attempt={wait.Attempt}
            """, ct);

    internal static IQueryable<string> Signatures(
        PlatformDbContext db, string? run, string? node, WorkflowWait wait, string signatureleaseId,
        string policyHash)
        => db.Database.SqlQuery<string>($"""
                    SELECT receiver Value FROM workflow_dispatches WHERE run={run} AND node={node}
                      AND generation={wait.Attempt} AND mode='crewVerifier' AND state='signed'
                      AND session={signatureleaseId} AND policy={policyHash}
                    """);

    internal static IQueryable<string> MergeCandidate(
        PlatformDbContext db, string? run, string? target, string leaseId, string snapshotCommit)
        => db.Database.SqlQuery<string>($"""
                        SELECT candidate Value FROM workflow_merges WHERE gate={leaseId} AND run={run}
                          AND original={snapshotCommit} AND branch={target} AND merged IS NULL
                        """);

    internal static Task<int> CommitEnvelopeAsync(
        PlatformDbContext db, string? run, string? node, string? summary, WorkflowWait wait, long now,
        string leaseId, string policyBaseCommit, string snapshotCommit, string snapshotFilesJson,
        string snapshotDiff, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
                INSERT INTO pipeline_handoff_envelopes(handoff_id,run_id,from_node_id,to_node_ids_json,status,
                    summary_markdown,base_commit_sha,head_commit_sha,changed_files_json,diff_summary,
                    l1_passed,l2_decision,loop_count,updated_at)
                VALUES({leaseId},{run},{node},'[]','committed',{summary},{policyBaseCommit},
                    {snapshotCommit},{snapshotFilesJson},{snapshotDiff},1,
                    {(int)PipelineVerificationDecision.Handoff},{wait.Attempt},{now})
                """, ct);

    internal static Task<int> AttachDeliveryAsync(
        PlatformDbContext db, string leaseId, long leaseRevision, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
                    UPDATE workspace_tasks SET delivery_revision=delivery_revision+1
                    WHERE current_gate_run_id={leaseId} AND delivery_revision={leaseRevision}
                    """, ct);

    internal static IQueryable<string> Author(
        PlatformDbContext db, WorkflowWait wait, string writer, string policyHash)
        => db.Database.SqlQuery<string>($"""
            SELECT receiver Value FROM workflow_dispatches WHERE run={wait.RunId} AND node={wait.NodeId}
              AND generation={wait.Attempt} AND mode={writer} AND state='applied' AND policy={policyHash}
            """);

    internal static Task<int> SaveCommandAsync(
        PlatformDbContext tx, string? command, string? operation, CancellationToken ct)
        => tx.Database.ExecuteSqlAsync($"""
                UPDATE workflow_dispatches SET command={command} WHERE operation={operation} AND state='signing'
                """, ct);

    internal static Task<int> SignDispatchAsync(
        PlatformDbContext tx, PipelineNodeAgentTurnResult? turn, string? operation, CancellationToken ct)
        => tx.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET state='signed',request=NULL,result={turn.Reply} WHERE operation={operation};
            DELETE FROM workflow_subscriptions WHERE operation={operation}
            """, ct);
}
