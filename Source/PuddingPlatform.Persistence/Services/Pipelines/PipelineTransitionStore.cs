using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPipelinePolicy;
using PuddingPipelineRouting;
using PuddingPlatform.Data;
using System.Data.Common;
using System.Data;
using System.Text.Json;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class PipelineTransitionStore(IDbContextFactory<PlatformDbContext> dbFactory, TaskPipelineStore runs)
{
    internal static async Task CancelChildRunsAsync(DbConnection conn, DbTransaction tx, string parentId,
        string? nodeId, long now, CancellationToken ct)
    {
        const string descendants = """
            WITH RECURSIVE children(run_id) AS (
                SELECT child_run_id FROM pipeline_child_runs WHERE parent_run_id=$parent AND ($node IS NULL OR parent_node_id=$node)
                UNION ALL
                SELECT c.child_run_id FROM pipeline_child_runs c JOIN children p ON c.parent_run_id=p.run_id
            )

            """;
        await TaskPipelineStore.ExecAsync(conn, tx, descendants + """
            UPDATE pipeline_runs SET status=$cancel, completed_at=$now, updated_at=$now
            WHERE run_id IN children AND status NOT IN ($done,$failed,$cancel);
            """ + "\n" + descendants + """
            UPDATE pipeline_node_runs SET status=$cancelNode, updated_at=$now
            WHERE run_id IN (SELECT run_id FROM pipeline_runs WHERE run_id IN children AND status=$cancel)
              AND status NOT IN ($doneNode,$failedNode,$cancelNode);
            """, ct, ("$parent",parentId), ("$node",nodeId), ("$now",now),
            ("$cancel",(int)TaskPipelineRunStatus.Cancelled), ("$done",(int)TaskPipelineRunStatus.Completed),
            ("$failed",(int)TaskPipelineRunStatus.Failed), ("$cancelNode",(int)PipelineNodeLifecycleStatus.Cancelled),
            ("$doneNode",(int)PipelineNodeLifecycleStatus.Completed), ("$failedNode",(int)PipelineNodeLifecycleStatus.Failed));
    }

    internal static async Task RecoverInterruptedNodesAsync(PuddingPlatform.Data.PlatformDbContext db, long startedBefore, CancellationToken ct)
    {
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var runs = new List<string>();
        await using (var query = conn.CreateCommand())
        {
            query.Transaction = tx;
            query.CommandText = """
                SELECT DISTINCT n.run_id FROM pipeline_node_runs n JOIN pipeline_runs r USING(run_id)
                WHERE n.status IN ($claim,$running,$verify) AND n.updated_at < $start AND r.status NOT IN ($cancel,$done)
                  AND NOT EXISTS (SELECT 1 FROM workflow_dispatches d WHERE d.run=n.run_id AND d.node=n.node_id
                    AND d.generation=n.attempt);
                """;
            TaskPipelineStore.AddParam(query,"$claim",(int)PipelineNodeLifecycleStatus.Claimed);
            TaskPipelineStore.AddParam(query,"$running",(int)PipelineNodeLifecycleStatus.Running);
            TaskPipelineStore.AddParam(query,"$verify",(int)PipelineNodeLifecycleStatus.Verifying);
            TaskPipelineStore.AddParam(query,"$cancel",(int)TaskPipelineRunStatus.Cancelled);
            TaskPipelineStore.AddParam(query,"$done",(int)TaskPipelineRunStatus.Completed);
            TaskPipelineStore.AddParam(query,"$start",startedBefore);
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) runs.Add(reader.GetString(0));
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var id in runs)
        {
            await TaskPipelineStore.ExecAsync(conn,tx,"""
                UPDATE pipeline_node_runs SET
                    last_question_for_human=CASE WHEN status=$claim OR lower(kind)='workflow' THEN NULL ELSE '执行期间服务重启，请核对已产生的结果后恢复。' END,
                    status=CASE WHEN status=$claim OR lower(kind)='workflow' THEN $ready ELSE $human END,updated_at=$now
                WHERE run_id=$rid AND status IN ($claim,$running,$verify) AND updated_at < $start
                  AND NOT EXISTS(SELECT 1 FROM workflow_dispatches d WHERE d.run=pipeline_node_runs.run_id
                      AND d.node=pipeline_node_runs.node_id AND d.generation=pipeline_node_runs.attempt)
                  AND NOT (status=$verify AND EXISTS(SELECT 1 FROM pipeline_verification_waits w
                      WHERE w.run_id=pipeline_node_runs.run_id AND w.node_id=pipeline_node_runs.node_id
                        AND w.attempt=pipeline_node_runs.attempt));
                """,ct, ("$rid",id), ("$start",startedBefore), ("$now",now), ("$claim",(int)PipelineNodeLifecycleStatus.Claimed),
                ("$running",(int)PipelineNodeLifecycleStatus.Running), ("$verify",(int)PipelineNodeLifecycleStatus.Verifying),
                ("$ready",(int)PipelineNodeLifecycleStatus.Ready), ("$human",(int)PipelineNodeLifecycleStatus.AwaitingHumanInput));
            await RecomputeRunStatusInternalAsync(conn,tx,null,id,now,ct);
        }
        await tx.CommitAsync(ct);
    }

    internal static async Task<List<TaskPipelineEdgeRunRecord>> ReadCurrentEdgesAsync(
        DbConnection conn, DbTransaction? tx, string runId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        if (tx is not null) cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT e.edge_id,e.from_node_id,e.attempt,e.decision FROM pipeline_edge_decisions e
            JOIN pipeline_node_runs n ON n.run_id=e.run_id AND n.node_id=e.from_node_id AND n.attempt=e.attempt
            WHERE e.run_id=$rid;
            """;
        TaskPipelineStore.AddParam(cmd,"$rid",runId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var records = new List<TaskPipelineEdgeRunRecord>();
        while (await reader.ReadAsync(ct))
            records.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2),
                ((PipelineEdgeDecision)reader.GetInt32(3)).ToString()));
        return records;
    }

    internal static async Task<PipelineNodeLifecycleStatus?> SettlePortAsync(DbConnection conn, DbTransaction tx, PipelineGraphDocument doc,
        string runId, string sourceId, string port, long now, CancellationToken ct)
    {
        await using (var legacy = conn.CreateCommand())
        {
            legacy.Transaction = tx;
            legacy.CommandText = """
                SELECT n.node_id,n.attempt,n.status,h.to_node_ids_json
                FROM pipeline_node_runs n LEFT JOIN pipeline_node_attempts a USING(run_id,node_id,attempt)
                LEFT JOIN pipeline_handoff_envelopes h ON h.run_id=n.run_id AND h.from_node_id=n.node_id AND h.status='committed'
                WHERE n.run_id=$rid AND a.run_id IS NULL AND n.status IN ($completed,$failed,$skip)
                    AND NOT EXISTS(SELECT 1 FROM pipeline_edge_decisions d WHERE d.run_id=n.run_id AND d.from_node_id=n.node_id AND d.attempt=n.attempt);
                """;
            TaskPipelineStore.AddParam(legacy,"$rid",runId);
            TaskPipelineStore.AddParam(legacy,"$completed",(int)PipelineNodeLifecycleStatus.Completed);
            TaskPipelineStore.AddParam(legacy,"$failed",(int)PipelineNodeLifecycleStatus.Failed);
            TaskPipelineStore.AddParam(legacy,"$skip",(int)PipelineNodeLifecycleStatus.Skipped);
            var prior = new List<(string Id,int Attempt,PipelineNodeLifecycleStatus Status,string[] Targets)>();
            await using (var reader = await legacy.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    prior.Add((reader.GetString(0),reader.GetInt32(1),(PipelineNodeLifecycleStatus)reader.GetInt32(2),
                        reader.IsDBNull(3) ? [] : JsonSerializer.Deserialize<string[]>(reader.GetString(3)) ?? []));
            foreach (var node in prior)
                foreach (var edge in doc.Edges.Where(e => e.FromNodeId == node.Id && !PipelinePortCatalog.IsLoopbackCapableEdge(e)))
                {
                    bool taken = node.Status == PipelineNodeLifecycleStatus.Failed ? edge.EffectiveSourcePort == "failed"
                        : node.Status == PipelineNodeLifecycleStatus.Completed && node.Targets.Contains(edge.ToNodeId)
                            && PipelineEdgeOutcomes.IsForwardCompletionOutcome(edge.Outcome);
                    await TaskPipelineStore.ExecAsync(conn,tx,"INSERT INTO pipeline_edge_decisions(run_id,edge_id,from_node_id,attempt,decision) VALUES($rid,$edge,$node,$attempt,$decision)",
                        ct, ("$rid",runId), ("$edge",edge.EdgeId), ("$node",node.Id), ("$attempt",node.Attempt),
                        ("$decision",(int)(taken ? PipelineEdgeDecision.Taken : PipelineEdgeDecision.Pruned)));
                }
        }
        var current = (await ReadCurrentEdgesAsync(conn, tx, runId, ct))
            .ToDictionary(e => e.EdgeId, e => Enum.Parse<PipelineEdgeDecision>(e.Decision), StringComparer.Ordinal);
        var states = new Dictionary<string, (int Attempt, PipelineNodeLifecycleStatus Status, PipelineApprovalGateMode Gate)>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT node_id,attempt,status,approval_gate_mode FROM pipeline_node_runs WHERE run_id=$rid";
            TaskPipelineStore.AddParam(cmd,"$rid",runId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                states.Add(reader.GetString(0), (reader.GetInt32(1),(PipelineNodeLifecycleStatus)reader.GetInt32(2),(PipelineApprovalGateMode)reader.GetInt32(3)));
        }
        var retries = new Dictionary<string,int>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT edge_id,COUNT(*) FROM pipeline_edge_decisions WHERE run_id=$rid AND decision=$retry GROUP BY edge_id";
            TaskPipelineStore.AddParam(cmd,"$rid",runId);
            TaskPipelineStore.AddParam(cmd,"$retry",(int)PipelineEdgeDecision.Retry);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) retries.Add(reader.GetString(0),reader.GetInt32(1));
        }
        var pending = states.Where(p => p.Value.Status == PipelineNodeLifecycleStatus.Pending)
            .Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        var edges = doc.Edges.ToDictionary(e => e.EdgeId, StringComparer.Ordinal);
        var plan = new PipelinePortRouter(doc).Settle(sourceId, port, current, pending, retries);
        foreach (var (edgeId, decision) in plan.EdgeDecisions)
        {
            var from = edges[edgeId].FromNodeId;
            await TaskPipelineStore.ExecAsync(conn, tx, """
                INSERT INTO pipeline_edge_decisions(run_id,edge_id,from_node_id,attempt,decision)
                VALUES($rid,$edge,$from,$attempt,$decision)
                """,ct, ("$rid",runId), ("$edge",edgeId), ("$from",from),
                ("$attempt",states[from].Attempt), ("$decision",(int)decision));
        }
        if (plan.ExhaustedEdges.Count > 0)
        {
            var node = doc.Nodes.First(n => n.NodeId == sourceId);
            var status = node.CompletionGate.ExhaustionBehavior == PipelineExhaustionBehavior.AwaitHuman
                ? PipelineNodeLifecycleStatus.AwaitingHumanInput : PipelineNodeLifecycleStatus.Failed;
            var reason = $"回环达到重试上限 · {string.Join(", ", plan.ExhaustedEdges)}";
            await TaskPipelineStore.ExecAsync(conn, tx, """
                UPDATE pipeline_node_runs SET status=$st, last_verification_reason='loop.exhausted',last_verification_summary=$reason,
                    last_question_for_human=$question,updated_at=$now WHERE run_id=$rid AND node_id=$id;
                UPDATE pipeline_handoff_envelopes SET status='superseded',updated_at=$now WHERE run_id=$rid AND from_node_id=$id;
                """, ct, ("$rid",runId), ("$id",sourceId), ("$st",(int)status), ("$now",now),
                ("$reason",reason), ("$question",status == PipelineNodeLifecycleStatus.AwaitingHumanInput ? reason : null));
            await TaskPipelineStore.AppendEventInternalAsync(conn,tx,runId,TaskPipelineEventTypes.OutcomeRouted,sourceId,"system",reason,now,ct);
            return status;
        }
        foreach (var id in plan.ResetNodes)
        {
            await CancelChildRunsAsync(conn, tx, runId, id, now, ct);
            var status = plan.RetryTargets.Contains(id) ? PipelineCompletionGateEvaluator.ResolveInitialDispatchStatus(states[id].Gate)
                : PipelineNodeLifecycleStatus.Pending;
            await TaskPipelineStore.ExecAsync(conn,tx,"""
                UPDATE pipeline_node_runs SET attempt=attempt+1,status=$st,verification_loop_count=0,
                    consecutive_no_progress_count=0,last_evidence_fingerprint=NULL,last_question_for_human=NULL,
                    next_eligible_at=NULL,last_reply=NULL,last_verification_decision=NULL,last_verification_reason=NULL,last_verification_summary=NULL,
                    lease_id=NULL,working_directory_path=NULL,git_branch_name=NULL,base_commit_sha=NULL,head_commit_sha=NULL,shared_from_lease_id=NULL,updated_at=$now WHERE run_id=$rid AND node_id=$id;
                UPDATE pipeline_handoff_envelopes SET status='superseded',updated_at=$now WHERE run_id=$rid AND from_node_id=$id;
                """,ct, ("$rid",runId), ("$id",id), ("$st",(int)status), ("$now",now));
        }
        foreach (var id in plan.ReadyNodes.Concat(plan.SkippedNodes))
        {
            var status = plan.SkippedNodes.Contains(id) ? PipelineNodeLifecycleStatus.Skipped
                : PipelineCompletionGateEvaluator.ResolveInitialDispatchStatus(states[id].Gate);
            await TaskPipelineStore.ExecAsync(conn,tx,"UPDATE pipeline_node_runs SET status=$st,updated_at=$now WHERE run_id=$rid AND node_id=$id AND status=$pending",
                ct, ("$rid",runId), ("$id",id), ("$st",(int)status), ("$now",now), ("$pending",(int)PipelineNodeLifecycleStatus.Pending));
            var eventType = status switch
            {
                PipelineNodeLifecycleStatus.Skipped => "pipeline.node.skipped",
                PipelineNodeLifecycleStatus.AwaitingStartApproval => TaskPipelineEventTypes.NodeAwaitingStartApproval,
                _ => TaskPipelineEventTypes.NodeReady
            };
            await TaskPipelineStore.AppendEventInternalAsync(conn,tx,runId,eventType,id,"system",$"节点 {id} · {status}",now,ct);
        }
        foreach (var (edgeId, decision) in plan.EdgeDecisions.Where(e => e.Value is PipelineEdgeDecision.Taken or PipelineEdgeDecision.Retry))
            await TaskPipelineStore.AppendEventInternalAsync(conn,tx,runId,TaskPipelineEventTypes.OutcomeRouted,sourceId,"system",
                $"{sourceId} [{port}] → {edges[edgeId].ToNodeId} · {decision}",now,ct);
        return null;
    }

    internal async Task<TaskPipelineRunRecord> PauseRunAsync(string runId, string actor = "user", CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND status NOT IN ($done,$cancelled,$failed);",
            ct, ("$st", (int)TaskPipelineRunStatus.Paused), ("$uat", nowMs), ("$rid", runId),
            ("$done",(int)TaskPipelineRunStatus.Completed), ("$cancelled",(int)TaskPipelineRunStatus.Cancelled),
            ("$failed",(int)TaskPipelineRunStatus.Failed));
        // 已领取的节点允许完成当前步骤。把执行中的节点直接改回待派发会在恢复时重复执行。
        await TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $paused, updated_at = $uat WHERE run_id = $rid AND status = $ready;",
            ct, ("$paused", (int)PipelineNodeLifecycleStatus.Paused), ("$uat", nowMs), ("$rid", runId),
            ("$ready", (int)PipelineNodeLifecycleStatus.Ready));
        await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.RunPaused, null, actor, "流水线已暂停", nowMs, ct);

        await tx.CommitAsync(ct);
        return (await TaskPipelineStore.GetRunInternalAsync(conn, runId, ct))!;
    }

    internal async Task<TaskPipelineRunRecord> ResumeRunAsync(string runId, string actor = "user", CancellationToken ct = default)
    {
        var run = await runs.GetRunAsync(runId, ct) ?? throw new KeyNotFoundException($"Run '{runId}' not found.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $ready, updated_at = $uat WHERE run_id = $rid AND status = $paused;",
            ct, ("$ready", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId),
            ("$paused", (int)PipelineNodeLifecycleStatus.Paused));
        await TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND status=$paused;",
            ct, ("$st", (int)TaskPipelineRunStatus.Active), ("$uat", nowMs), ("$rid", runId), ("$paused", (int)TaskPipelineRunStatus.Paused));
        await RecomputeRunStatusInternalAsync(conn, tx, run.Definition, runId, nowMs, ct);
        await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.RunResumed, null, actor, "流水线已恢复运行", nowMs, ct);

        await tx.CommitAsync(ct);
        return (await TaskPipelineStore.GetRunInternalAsync(conn, runId, ct))!;
    }

    internal static async Task RecomputeRunStatusInternalAsync(
        DbConnection conn,
        DbTransaction tx,
        PipelineGraphDocument? def,
        string runId,
        long nowMs,
        CancellationToken ct)
    {
        // A retry, resume or rollback cannot reactivate an already concluded task.
        await using (var guard = conn.CreateCommand())
        {
            guard.Transaction = tx;
            guard.CommandText = """
                SELECT t.status FROM pipeline_runs r JOIN workspace_tasks t
                  ON r.task_id=t.task_id AND r.workspace_id=t.workspace_id WHERE r.run_id=$rid
                """;
            TaskPipelineStore.AddParam(guard, "$rid", runId);
            if (await guard.ExecuteScalarAsync(ct) is long value &&
                (TaskStateMachine.IsHistoryOnly((WorkspaceTaskStatus)value) || (WorkspaceTaskStatus)value == WorkspaceTaskStatus.Completed))
                throw new InvalidOperationException("任务已结束，不能重启工作流。");
        }
        var nodeMap = new Dictionary<string, PipelineNodeLifecycleStatus>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT node_id, status FROM pipeline_node_runs WHERE run_id = $rid;";
            TaskPipelineStore.AddParam(cmd, "$rid", runId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                nodeMap[reader.GetString(0)] = (PipelineNodeLifecycleStatus)reader.GetInt32(1);
        }

        var nextRunStatus = TaskPipelineStateMachine.Resolve(nodeMap.Values);
        if (nextRunStatus == TaskPipelineRunStatus.Failed)
        {
            var takenEdges = (await ReadCurrentEdgesAsync(conn, tx, runId, ct))
                .Where(e => e.Decision == nameof(PipelineEdgeDecision.Taken))
                .Select(e => e.EdgeId).ToHashSet();
            if (TaskPipelineStateMachine.IsFailureHandled(def, nodeMap, takenEdges))
                nextRunStatus = TaskPipelineRunStatus.Completed;
        }
        long? completedAt = nextRunStatus == TaskPipelineRunStatus.Completed ? nowMs : null;

        await TaskPipelineStore.ExecAsync(conn, tx, "UPDATE pipeline_runs SET status = $st, updated_at = $uat, completed_at = $cat WHERE run_id = $rid AND status NOT IN ($paused,$cancelled);",
            ct, ("$paused",(int)TaskPipelineRunStatus.Paused), ("$cancelled",(int)TaskPipelineRunStatus.Cancelled), ("$st", (int)nextRunStatus), ("$uat", nowMs), ("$cat", completedAt), ("$rid", runId));
    }
}
