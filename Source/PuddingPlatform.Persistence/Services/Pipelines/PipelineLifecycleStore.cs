using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingWorkspaceIsolation.Contracts;
using System.Data.Common;

namespace PuddingPlatform.Services.Pipelines;

internal static class PipelineLifecycleStore
{
    internal static IQueryable<string> ChildRuns(
        PlatformDbContext db, string runId, TaskPipelineRunRecord existing)
        => db.Database.SqlQuery<string>($"""
            SELECT r.run_id AS Value FROM pipeline_child_runs c JOIN pipeline_runs r ON r.run_id=c.child_run_id
            WHERE c.parent_run_id={runId} AND r.workspace_id={existing.WorkspaceId}
              AND r.status NOT IN ({(int)TaskPipelineRunStatus.Completed},{(int)TaskPipelineRunStatus.Failed})
              AND (r.status<>{(int)TaskPipelineRunStatus.Cancelled} OR EXISTS(
                SELECT 1 FROM pipeline_node_runs n WHERE n.run_id=r.run_id AND n.lease_id IS NOT NULL))
            """);

    internal static Task<int> CancelRunAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_runs SET status = $st, updated_at = $uat, completed_at = $uat WHERE run_id = $rid;",
            ct, ("$st", (int)TaskPipelineRunStatus.Cancelled), ("$uat", nowMs), ("$rid", runId));

    internal static Task<int> CancelNodesAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $can, updated_at = $uat WHERE run_id = $rid AND status NOT IN ($done, $failed);",
            ct, ("$can", (int)PipelineNodeLifecycleStatus.Cancelled), ("$uat", nowMs), ("$rid", runId),
            ("$done", (int)PipelineNodeLifecycleStatus.Completed), ("$failed", (int)PipelineNodeLifecycleStatus.Failed));

    internal static Task<int> ClearLeaseAsync(
        DbConnection conn, string runId, TaskPipelineNodeRunRecord node, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, null, """
                UPDATE pipeline_node_runs SET lease_id=NULL,shared_from_lease_id=NULL
                WHERE run_id=$rid AND node_id=$node AND attempt=$attempt AND lease_id=$lease
                """, ct, ("$rid",runId), ("$node",node.NodeId), ("$attempt",node.Attempt), ("$lease",node.LeaseId));

    internal static Task<int> RollbackNodeAsync(
        DbConnection conn, DbTransaction tx, PipelineNodeLifecycleStatus nextStatus, long nowMs, string runId,
        string? nodeId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
                UPDATE pipeline_node_runs
                SET status = $st,
                    attempt = attempt + 1,
                    next_eligible_at = NULL,
                    last_verification_reason = NULL,
                    last_verification_summary = NULL,
                    verification_loop_count = 0,
                    consecutive_no_progress_count = 0,
                    last_evidence_fingerprint = NULL,
                    last_question_for_human = NULL,
                    lease_id = NULL,
                    working_directory_path = NULL,
                    git_branch_name = NULL,
                    base_commit_sha = NULL,
                    head_commit_sha = NULL,
                    shared_from_lease_id = NULL,
                    updated_at = $uat
                WHERE run_id = $rid AND node_id = $nid;
                """, ct, ("$st", (int)nextStatus), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));

    internal static Task<int> RollbackHandoffAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, string? nodeId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
                UPDATE pipeline_handoff_envelopes
                SET status = 'superseded', updated_at = $uat
                WHERE run_id = $rid AND from_node_id = $nid;
                """, ct, ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));

    internal static Task<int> MarkRunningAsync(
        DbConnection conn, DbTransaction tx, TaskPipelineNodeRunRecord candidate, WorkspaceIsolationLease lease,
        long nowMs, string? runId, string? nodeId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs
            SET status = $st,
                lease_id = $lid,
                effective_isolation_mode = $mode,
                working_directory_path = $dir,
                git_repository_root = $groot,
                git_branch_name = $branch,
                base_commit_sha = $baseSha,
                head_commit_sha = $headSha,
                shared_from_lease_id = $shared,
                updated_at = $uat
            WHERE run_id = $rid AND node_id = $nid AND attempt = $attempt AND status = $expected;
            """, ct,
            ("$st", (int)PipelineNodeLifecycleStatus.Running), ("$attempt", candidate.Attempt), ("$expected", (int)PipelineNodeLifecycleStatus.Claimed),
            ("$lid", lease.LeaseId),
            ("$mode", (int)lease.EffectiveMode),
            ("$dir", lease.WorkingDirectoryPath),
            ("$groot", lease.GitRepositoryRoot),
            ("$branch", lease.GitBranchName),
            ("$baseSha", lease.BaseCommitSha),
            ("$headSha", lease.HeadCommitSha),
            ("$shared", lease.SharedFromLeaseId),
            ("$uat", nowMs),
            ("$rid", runId),
            ("$nid", nodeId));

    internal static Task<int> StartAttemptAsync(
        DbConnection conn, DbTransaction tx, string? runId, string? nodeId, TaskPipelineNodeRunRecord candidate,
        long nowMs, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
            INSERT OR IGNORE INTO pipeline_node_attempts(run_id,node_id,attempt,started_at)
            VALUES($rid,$nid,$attempt,$now)
            """, ct, ("$rid", runId), ("$nid", nodeId), ("$attempt", candidate.Attempt), ("$now", nowMs));
}
