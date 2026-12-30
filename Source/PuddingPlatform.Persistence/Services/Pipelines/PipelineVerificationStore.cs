using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;
using System.Data.Common;
using System.Text.Json;

namespace PuddingPlatform.Services.Pipelines;

internal static class PipelineVerificationStore
{
    internal static Task<int> CheckAttemptAsync(
        DbConnection conn, DbTransaction tx, long nowMs, TaskPipelineRunRecord run, PipelineNodeSpec nodeSpec,
        int attempt, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs SET updated_at=$now WHERE run_id=$rid AND node_id=$nid
                AND attempt=$attempt AND status=$running;
            """, ct, ("$now", nowMs), ("$rid", run.RunId), ("$nid", nodeSpec.NodeId),
            ("$attempt", attempt), ("$running", (int)PipelineNodeLifecycleStatus.Running));

    internal static Task<int> SaveAttemptAsync(
        DbConnection conn, DbTransaction tx, string? firedPort, string? outputJson,
        PipelineNodeAgentTurnResult? turn, long nowMs, TaskPipelineRunRecord run, PipelineNodeSpec nodeSpec,
        int attempt, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
            UPDATE pipeline_node_attempts SET fired_port=$port,output_json=$json,
                sub_agent_run_id=COALESCE($sub,sub_agent_run_id),actual_sub_session_id=COALESCE($session,actual_sub_session_id),
                finished_at=CASE WHEN $port IS NULL THEN NULL ELSE $now END
            WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt;
            """, ct, ("$port", firedPort), ("$json", outputJson), ("$sub", turn?.SubAgentRunId),
            ("$session", turn?.ActualSubSessionId), ("$now", nowMs), ("$rid", run.RunId),
            ("$nid", nodeSpec.NodeId), ("$attempt", attempt));

    internal static Task<int> InsertVerificationAsync(
        DbConnection conn, DbTransaction tx, TaskPipelineRunRecord run, PipelineNodeSpec nodeSpec, int loopCount,
        IReadOnlyList<PipelineL1CheckResult> l1Results, PipelineVerificationOutcome outcome, long nowMs,
        CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
            INSERT INTO pipeline_node_verifications (
                verification_id, run_id, node_id, loop_index, l1_results_json,
                final_decision, next_node_status, reason_code, summary,
                feedback_to_subagent, question_for_human, was_downgraded, created_at)
            VALUES ($vid, $rid, $nid, $loop, $l1, $dec, $nst, $rc, $sum, $fb, $q, $dg, $cat);
            """, ct,
            ("$vid", $"ver_{Guid.NewGuid():N}"[..24]),
            ("$rid", run.RunId),
            ("$nid", nodeSpec.NodeId),
            ("$loop", loopCount),
            ("$l1", JsonSerializer.Serialize(l1Results, PipelineDslJson.Options)),
            ("$dec", (int)outcome.FinalDecision),
            ("$nst", (int)outcome.NextNodeStatus),
            ("$rc", outcome.ReasonCode),
            ("$sum", outcome.Summary),
            ("$fb", outcome.FeedbackToSubAgent),
            ("$q", outcome.QuestionForHuman),
            ("$dg", outcome.WasDowngraded ? 1 : 0),
            ("$cat", nowMs));

    internal static Task<int> TransitionNodeAsync(
        DbConnection conn, DbTransaction tx, PipelineVerificationOutcome outcome, int loopCount, int noProgress,
        string evidenceFingerprint, WorkspaceIsolationSnapshot snapshot, WorkspaceIsolationLease lease,
        string replyText, long? nextEligibleMs, long nowMs, TaskPipelineRunRecord run, PipelineNodeSpec nodeSpec,
        CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs
            SET status = $st,
                verification_loop_count = $loop,
                consecutive_no_progress_count = $np,
                last_evidence_fingerprint = $fp,
                head_commit_sha = $headSha,
                last_reply = $reply,
                last_question_for_human = $q,
                last_verification_decision = $dec,
                last_verification_reason = $rc,
                last_verification_summary = $sum,
                next_eligible_at = $nextElig,
                updated_at = $uat
            WHERE run_id = $rid AND node_id = $nid;
            """, ct,
            ("$st", (int)outcome.NextNodeStatus),
            ("$loop", loopCount),
            ("$np", noProgress),
            ("$fp", evidenceFingerprint),
            ("$headSha", snapshot.HeadCommitSha ?? lease.HeadCommitSha),
            ("$reply", replyText),
            ("$q", outcome.QuestionForHuman),
            ("$dec", (int)outcome.FinalDecision),
            ("$rc", outcome.ReasonCode),
            ("$sum", outcome.Summary),
            ("$nextElig", nextEligibleMs),
            ("$uat", nowMs),
            ("$rid", run.RunId),
            ("$nid", nodeSpec.NodeId));

    internal static Task<int> InsertHandoffAsync(
        DbConnection conn, DbTransaction tx, string? handoffId, TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec, string[] toNodeIds, string? handoffStatus, string? summaryMd,
        WorkspaceIsolationSnapshot snapshot, WorkspaceIsolationLease lease, bool l1Passed,
        PipelineVerificationOutcome outcome, int loopCount, string? defaultDownstream, long nowMs,
        CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
                INSERT INTO pipeline_handoff_envelopes (
                    handoff_id, run_id, from_node_id, to_node_ids_json, version, status,
                    summary_markdown, git_branch_name, base_commit_sha, head_commit_sha,
                    changed_files_json, diff_summary, l1_passed, l2_decision, loop_count,
                    downstream_context_mode, downstream_message_md, edited_by, updated_at)
                VALUES ($hid, $rid, $from, $to, 1, $st, $sum, $br, $base, $head, $files, $diff, $l1, $l2, $loop, $mode, $dmsg, 'system', $uat)
                ON CONFLICT(run_id, from_node_id) DO UPDATE SET
                    version = version + 1,
                    to_node_ids_json = excluded.to_node_ids_json,
                    downstream_context_mode = excluded.downstream_context_mode,
                    downstream_message_md = excluded.downstream_message_md,
                    edited_by = NULL,
                    status = excluded.status,
                    summary_markdown = excluded.summary_markdown,
                    head_commit_sha = excluded.head_commit_sha,
                    changed_files_json = excluded.changed_files_json,
                    diff_summary = excluded.diff_summary,
                    l1_passed = excluded.l1_passed,
                    l2_decision = excluded.l2_decision,
                    loop_count = excluded.loop_count,
                    updated_at = excluded.updated_at;
                """, ct,
                ("$hid", handoffId),
                ("$rid", run.RunId),
                ("$from", nodeSpec.NodeId),
                ("$to", JsonSerializer.Serialize(toNodeIds)),
                ("$st", handoffStatus),
                ("$sum", summaryMd),
                ("$br", snapshot.GitBranchName ?? lease.GitBranchName),
                ("$base", snapshot.BaseCommitSha ?? lease.BaseCommitSha),
                ("$head", snapshot.HeadCommitSha ?? lease.HeadCommitSha),
                ("$files", JsonSerializer.Serialize(snapshot.ChangedFiles)),
                ("$diff", snapshot.DiffSummary),
                ("$l1", l1Passed ? 1 : 0),
                ("$l2", (int)outcome.FinalDecision),
                ("$loop", loopCount),
                ("$mode", nodeSpec.HandoffContract.DownstreamContextMode),
                ("$dmsg", defaultDownstream),
                ("$uat", nowMs));

    internal static async Task<PipelineL1CheckResult[]> ReadReportsAsync(
        DbConnection conn, DbTransaction tx, TaskPipelineNodeRunRecord node, CancellationToken ct)
    {
        // 回滚后循环编号会复用。验证记录与当前尝试在同一事务用同一时间戳落盘。
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT v.l1_results_json FROM pipeline_node_verifications v
            JOIN pipeline_node_attempts a USING(run_id, node_id)
            WHERE v.run_id=$rid AND v.node_id=$nid AND a.attempt=$attempt AND v.loop_index=$loop
              AND v.created_at=a.finished_at AND v.next_node_status=$approval AND v.final_decision=$handoff;
            """;
        TaskPipelineStore.AddParam(cmd, "$rid", node.RunId);
        TaskPipelineStore.AddParam(cmd, "$nid", node.NodeId);
        TaskPipelineStore.AddParam(cmd, "$attempt", node.Attempt);
        TaskPipelineStore.AddParam(cmd, "$loop", node.VerificationLoopCount);
        TaskPipelineStore.AddParam(cmd, "$approval", (int)PipelineNodeLifecycleStatus.AwaitingHandoffApproval);
        TaskPipelineStore.AddParam(cmd, "$handoff", (int)PipelineVerificationDecision.Handoff);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("缺少本轮交接验证记录。");
        var reports = JsonSerializer.Deserialize<PipelineL1CheckResult[]>(reader.GetString(0), PipelineDslJson.Options);
        if (reports is null || await reader.ReadAsync(ct)) throw new InvalidOperationException("本轮交接报告为空或重复。");
        return reports;
    }
}
