using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using System.Data.Common;
using System.Text.Json;

namespace PuddingPlatform.Services.Pipelines;

internal static class PipelineInterventionStore
{
    internal static Task<int> SetApprovalGateAsync(
        DbConnection conn, DbTransaction tx, PipelineApprovalGateMode mode, long nowMs, string runId,
        string nodeId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs
            SET approval_gate_mode = $mode, updated_at = $uat
            WHERE run_id = $rid AND node_id = $nid;
            """, ct, ("$mode", (int)mode), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));

    internal static Task<int> CheckApprovalAttemptAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, string nodeId,
        TaskPipelineNodeRunRecord node, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn,tx,"UPDATE pipeline_node_runs SET updated_at=$now WHERE run_id=$rid AND node_id=$id AND attempt=$attempt AND status=$expected",
            ct, ("$now",nowMs), ("$rid",runId), ("$id",nodeId), ("$attempt",node.Attempt), ("$expected",(int)node.Status));

    internal static Task<int> ApproveStartAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, string nodeId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$st", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));

    internal static Task<int> ApproveHandoffAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, string nodeId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$st", (int)PipelineNodeLifecycleStatus.Completed), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));

    internal static Task<int> CommitHandoffAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, string nodeId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_handoff_envelopes SET status = 'committed', updated_at = $uat WHERE run_id = $rid AND from_node_id = $nid;",
                ct, ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));

    internal static Task<int> SaveDecisionAsync(
        DbConnection conn, DbTransaction tx, string runId, string nodeId, TaskPipelineNodeRunRecord node,
        string? note, string? updatedDownstreamMessage, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn,tx,"UPDATE pipeline_node_attempts SET output_json=$json WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt",ct,
                    ("$rid",runId), ("$nid",nodeId), ("$attempt",node.Attempt),
                    ("$json",JsonSerializer.Serialize(new { decision = "approved", comment = note, editedHandoff = updatedDownstreamMessage })));

    internal static Task<int> CheckRejectionAttemptAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, string nodeId,
        TaskPipelineNodeRunRecord source, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn,tx,"UPDATE pipeline_node_runs SET updated_at=$now WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt AND status=$expected",
            ct, ("$now",nowMs), ("$rid",runId), ("$nid",nodeId), ("$attempt",source.Attempt), ("$expected",(int)source.Status));

    internal static Task<int> InsertRetryAsync(
        DbConnection conn, DbTransaction tx, string runId, string nodeId, TaskPipelineNodeRunRecord source,
        long nowMs, string reason, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn,tx,"""
                INSERT INTO pipeline_node_attempts(run_id,node_id,attempt,fired_port,output_json,finished_at)
                VALUES($rid,$nid,$attempt,'rejected',$json,$now)
                ON CONFLICT(run_id,node_id,attempt) DO UPDATE SET fired_port='rejected',output_json=$json,finished_at=$now;
                UPDATE pipeline_node_runs SET status=$done WHERE run_id=$rid AND node_id=$nid;
                """,ct, ("$rid",runId), ("$nid",nodeId), ("$attempt",source.Attempt), ("$now",nowMs),
                ("$json",JsonSerializer.Serialize(new { decision = "rejected", comment = reason })), ("$done",(int)PipelineNodeLifecycleStatus.Completed));

    internal static Task<int> RejectNodeAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, string nodeId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs
            SET status = $ready,
                verification_loop_count = 0,
                consecutive_no_progress_count = 0,
                last_question_for_human = NULL,
                updated_at = $uat
            WHERE run_id = $rid AND node_id = $nid;
            """, ct, ("$ready", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));

    internal static Task<int> EscalateNodeAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, string nodeId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$st", (int)PipelineNodeLifecycleStatus.Paused), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));

    internal static Task<int> WakeMainAgentAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, PipelineNodeSpec mainNode,
        CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$st", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId), ("$nid", mainNode.NodeId));

    internal static Task<int> AssignMainAgentAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, string nodeId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET kind = $kind, status = $st, last_question_for_human = NULL, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$kind", PipelineNodeKinds.MainAgent), ("$st", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));

    internal static Task<int> ResumeWaitingNodeAsync(
        DbConnection conn, DbTransaction tx, long nowMs, string runId, string nodeId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
                UPDATE pipeline_node_runs AS n
                SET status = $ready,
                    attempt = attempt + CASE WHEN EXISTS (
                        SELECT 1 FROM pipeline_edge_decisions e
                        WHERE e.run_id=n.run_id AND e.from_node_id=n.node_id AND e.attempt=n.attempt
                    ) OR EXISTS (
                        SELECT 1 FROM chat_execution_commands c
                        WHERE c.session_id=n.sub_session_id AND c.workflow_node_json IS NOT NULL
                          AND c.workspace_id=(SELECT workspace_id FROM pipeline_runs WHERE run_id=n.run_id)
                          AND (c.status IN ('succeeded','failed','cancelled') OR c.workflow_started_run_id IS NOT NULL)
                          AND json_extract(c.workflow_node_json,'$.Request.RunId')=n.run_id
                          AND json_extract(c.workflow_node_json,'$.Request.Node.NodeId')=n.node_id
                          AND json_extract(c.workflow_node_json,'$.Request.Attempt')=n.attempt
                          AND json_extract(c.workflow_node_json,'$.Request.LoopIndex')=n.verification_loop_count+1
                    ) THEN 1 ELSE 0 END,
                    last_question_for_human = NULL,
                    consecutive_no_progress_count = 0,
                    updated_at = $uat
                WHERE run_id = $rid AND node_id = $nid
                  AND status IN ($awaitHuman, $paused, $failed, $deferred);
                """, ct,
                ("$ready", (int)PipelineNodeLifecycleStatus.Ready),
                ("$uat", nowMs),
                ("$rid", runId),
                ("$nid", nodeId),
                ("$awaitHuman", (int)PipelineNodeLifecycleStatus.AwaitingHumanInput),
                ("$paused", (int)PipelineNodeLifecycleStatus.Paused),
                ("$failed", (int)PipelineNodeLifecycleStatus.Failed),
                ("$deferred", (int)PipelineNodeLifecycleStatus.Deferred));

    internal static Task<int> UpdateHandoffAsync(
        DbConnection conn, DbTransaction tx, int nextVersion, string? summary, string? mode,
        EditPipelineHandoffRequest request, long nowMs, string? handoffId, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
            UPDATE pipeline_handoff_envelopes
            SET version = $ver,
                summary_markdown = $sum,
                downstream_context_mode = $mode,
                downstream_message_md = $msg,
                edited_by = $by,
                updated_at = $uat
            WHERE handoff_id = $hid;
            """, ct,
            ("$ver", nextVersion),
            ("$sum", summary),
            ("$mode", mode),
            ("$msg", request.DownstreamMessageMarkdown ?? string.Empty),
            ("$by", request.Actor),
            ("$uat", nowMs),
            ("$hid", handoffId));

    internal static Task<int> InsertHandoffRevisionAsync(
        DbConnection conn, DbTransaction tx, string? handoffId, int nextVersion,
        EditPipelineHandoffRequest request, string? mode, long nowMs, CancellationToken ct)
        => TaskPipelineStore.ExecAsync(conn, tx, """
            INSERT INTO pipeline_handoff_revisions (
                handoff_id, version, edited_by, downstream_context_mode, message_markdown, comment, created_at)
            VALUES ($hid, $ver, $by, $mode, $msg, $cmt, $cat);
            """, ct,
            ("$hid", handoffId),
            ("$ver", nextVersion),
            ("$by", request.Actor),
            ("$mode", mode),
            ("$msg", request.DownstreamMessageMarkdown ?? string.Empty),
            ("$cmt", request.Comment),
            ("$cat", nowMs));

    internal static async Task CheckRelayAsync(DbConnection conn, DbTransaction tx, string runId, string relayRevision, CancellationToken ct)
    {
        await using (var guard = conn.CreateCommand())
        {
            guard.Transaction = tx;
            guard.CommandText = "SELECT 1 FROM pipeline_runs WHERE run_id=$run AND graph_id=$graph AND revision_id=$relay";
            TaskPipelineStore.AddParam(guard, "$run", runId);
            TaskPipelineStore.AddParam(guard, "$graph", PipelineDefinitionStore.SingleGraph);
            TaskPipelineStore.AddParam(guard, "$relay", relayRevision);
            if (await guard.ExecuteScalarAsync(ct) != null)
                throw new InvalidOperationException("接力节点只接受已登记的交付与验收回执。");
        }
    }

    internal static async Task<(string? Id, int Version, string Summary)> ReadHandoffAsync(
        DbConnection conn, DbTransaction tx, EditPipelineHandoffRequest request, CancellationToken ct)
    {
        string? handoffId = null;
        int currentVersion = 0;
        string existingSummary = string.Empty;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT handoff_id, version, summary_markdown,
                    EXISTS(SELECT 1 FROM pipeline_verification_waits WHERE wait_id=handoff_id)
                FROM pipeline_handoff_envelopes WHERE run_id = $rid AND from_node_id = $nid;
                """;
            TaskPipelineStore.AddParam(cmd, "$rid", request.RunId);
            TaskPipelineStore.AddParam(cmd, "$nid", request.FromNodeId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                if (reader.GetBoolean(3)) throw new InvalidOperationException("已验收的交接不可编辑。");
                handoffId = reader.GetString(0);
                currentVersion = reader.GetInt32(1);
                existingSummary = reader.GetString(2);
            }
        }
        return (handoffId, currentVersion, existingSummary);
    }
}
