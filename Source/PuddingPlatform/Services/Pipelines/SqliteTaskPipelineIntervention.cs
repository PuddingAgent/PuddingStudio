using System.Data;
using System.Text.Json;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    public async Task<TaskPipelineRunRecord> UpdateNodeApprovalGateAsync(
        string runId,
        string nodeId,
        PipelineApprovalGateMode mode,
        string actor = "user",
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var affected = await ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs
            SET approval_gate_mode = $mode, updated_at = $uat
            WHERE run_id = $rid AND node_id = $nid;
            """, ct, ("$mode", (int)mode), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
        if (affected == 0)
            throw new KeyNotFoundException($"Node '{nodeId}' not found in run '{runId}'.");

        await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.NodeReady, nodeId, actor,
            $"节点「{nodeId}」审批策略切换为 {mode}", nowMs, ct);

        await tx.CommitAsync(ct);
        return (await GetRunInternalAsync(conn, runId, ct))!;
    }

    public Task<TaskPipelineRunRecord> ApproveNodeAsync(
        string runId,
        string nodeId,
        string? note = null,
        string? updatedDownstreamMessage = null,
        string actor = "user",
        CancellationToken ct = default)
        => ApproveNodeCoreAsync(runId, nodeId, note, updatedDownstreamMessage, actor, null, ct);

    private async Task<TaskPipelineRunRecord> ApproveNodeCoreAsync(
        string runId,
        string nodeId,
        string? note,
        string? updatedDownstreamMessage,
        string actor,
        InboxGuard? guardRequest, CancellationToken ct)
    {
        var run = await GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Pipeline run '{runId}' not found.");
        var node = run.Nodes.FirstOrDefault(n => n.NodeId == nodeId)
            ?? throw new KeyNotFoundException($"Node '{nodeId}' not found in run '{runId}'.");

        if (node.Status is not (PipelineNodeLifecycleStatus.AwaitingStartApproval or PipelineNodeLifecycleStatus.AwaitingHandoffApproval))
            throw new InvalidOperationException($"Node '{nodeId}' is in status '{node.Status}' and does not await approval.");

        if (!string.IsNullOrWhiteSpace(updatedDownstreamMessage)
            && node.Status == PipelineNodeLifecycleStatus.AwaitingHandoffApproval)
        {
            await EditHandoffAsync(new EditPipelineHandoffRequest
            {
                RunId = runId,
                FromNodeId = nodeId,
                DownstreamMessageMarkdown = updatedDownstreamMessage,
                Comment = string.IsNullOrWhiteSpace(note) ? "审批放行时更新下游上下文" : note,
                Actor = actor
            }, ct);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (guardRequest != null) await guardRequest.VerifyAsync(db, tx, ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (await ExecAsync(conn,tx,"UPDATE pipeline_node_runs SET updated_at=$now WHERE run_id=$rid AND node_id=$id AND attempt=$attempt AND status=$expected",
            ct, ("$now",nowMs), ("$rid",runId), ("$id",nodeId), ("$attempt",node.Attempt), ("$expected",(int)node.Status)) == 0)
            throw new InvalidOperationException("节点审批状态已变化。");
        if (node.Status == PipelineNodeLifecycleStatus.AwaitingStartApproval)
        {
            await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$st", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
            await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.ApprovalGranted, nodeId, actor,
                $"已批准启动节点「{node.Title}」" + (string.IsNullOrWhiteSpace(note) ? "" : $"：{note}"), nowMs, ct);
        }
        else
        {
            var gate = run.Definition?.Nodes.SingleOrDefault(n => n.NodeId == nodeId)?.CompletionGate
                ?? throw new InvalidOperationException("缺少节点门禁定义，不能批准交接。");
            await VerifyHandoffL1Async(conn, tx, node, gate, ct);
            await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$st", (int)PipelineNodeLifecycleStatus.Completed), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
            await ExecAsync(conn, tx, "UPDATE pipeline_handoff_envelopes SET status = 'committed', updated_at = $uat WHERE run_id = $rid AND from_node_id = $nid;",
                ct, ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
            await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.ApprovalGranted, nodeId, actor,
                $"已批准交接节点「{node.Title}」" + (string.IsNullOrWhiteSpace(note) ? "" : $"：{note}"), nowMs, ct);
            await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.HandoffCommitted, nodeId, actor,
                $"节点「{node.Title}」交接包已定稿并投递至下游", nowMs, ct);

            if (node.Kind == PipelineNodeKinds.HumanGate)
                await ExecAsync(conn,tx,"UPDATE pipeline_node_attempts SET output_json=$json WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt",ct,
                    ("$rid",runId), ("$nid",nodeId), ("$attempt",node.Attempt),
                    ("$json",JsonSerializer.Serialize(new { decision = "approved", comment = note, editedHandoff = updatedDownstreamMessage })));
            await SettlePortAsync(conn, tx, run.Definition!, runId, nodeId, node.FiredPort ?? "completed", nowMs, ct);
        }

        await RecomputeRunStatusInternalAsync(conn, tx, run.Definition, runId, nowMs, ct);
        await tx.CommitAsync(ct);
        var approvedRun = (await GetRunInternalAsync(conn, runId, ct))!;
        if (node.Status == PipelineNodeLifecycleStatus.AwaitingHandoffApproval && run.Definition is not null)
        {
            var spec = run.Definition.Nodes.FirstOrDefault(n => n.NodeId == nodeId);
            if (spec is not null && spec.Hooks.Count > 0)
            {
                await ExecuteNodeHooksAsync(approvedRun, spec, "onCompleted", actor, ct);
                return (await GetRunAsync(runId, ct))!;
            }
        }
        return approvedRun;
    }

    public Task<TaskPipelineRunRecord> RejectNodeAsync(
        string runId,
        string nodeId,
        string reason,
        string actor = "user",
        CancellationToken ct = default)
        => RejectNodeCoreAsync(runId, nodeId, reason, actor, null, ct);

    private async Task<TaskPipelineRunRecord> RejectNodeCoreAsync(
        string runId,
        string nodeId,
        string reason,
        string actor,
        InboxGuard? guardRequest, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Rejection reason is required.", nameof(reason));

        var currentRun = await GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Pipeline run '{runId}' not found.");
        var def = currentRun.Definition;
        var nodeSpec = def?.Nodes.FirstOrDefault(n => n.NodeId == nodeId);
        var source = currentRun.Nodes.FirstOrDefault(n => n.NodeId == nodeId)
            ?? throw new KeyNotFoundException($"Node '{nodeId}' not found.");
        if (source.Status is not (PipelineNodeLifecycleStatus.AwaitingStartApproval or PipelineNodeLifecycleStatus.AwaitingHandoffApproval))
            throw new InvalidOperationException("节点当前未等待审批。");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (guardRequest != null) await guardRequest.VerifyAsync(db, tx, ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (await ExecAsync(conn,tx,"UPDATE pipeline_node_runs SET updated_at=$now WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt AND status=$expected",
            ct, ("$now",nowMs), ("$rid",runId), ("$nid",nodeId), ("$attempt",source.Attempt), ("$expected",(int)source.Status)) == 0)
            throw new InvalidOperationException("节点审批状态已变化。");
        if (def is not null && def.Edges.Any(e => e.FromNodeId == nodeId && string.Equals(e.EffectiveSourcePort, "rejected", StringComparison.OrdinalIgnoreCase)))
        {
            await ExecAsync(conn,tx,"""
                INSERT INTO pipeline_node_attempts(run_id,node_id,attempt,fired_port,output_json,finished_at)
                VALUES($rid,$nid,$attempt,'rejected',$json,$now)
                ON CONFLICT(run_id,node_id,attempt) DO UPDATE SET fired_port='rejected',output_json=$json,finished_at=$now;
                UPDATE pipeline_node_runs SET status=$done WHERE run_id=$rid AND node_id=$nid;
                """,ct, ("$rid",runId), ("$nid",nodeId), ("$attempt",source.Attempt), ("$now",nowMs),
                ("$json",JsonSerializer.Serialize(new { decision = "rejected", comment = reason })), ("$done",(int)PipelineNodeLifecycleStatus.Completed));
            await SettlePortAsync(conn,tx,def,runId,nodeId,"rejected",nowMs,ct);
            foreach (var target in def.Edges.Where(e => e.FromNodeId == nodeId && string.Equals(e.EffectiveSourcePort,"rejected",StringComparison.OrdinalIgnoreCase)))
                await AppendMessageInternalAsync(conn,tx,runId,target.ToNodeId,"steering",actor,reason,null,null,nowMs,ct);
            await RecomputeRunStatusInternalAsync(conn,tx,def,runId,nowMs,ct);
            await tx.CommitAsync(ct);
            if (nodeSpec is not null) await ExecuteNodeHooksAsync(currentRun,nodeSpec,"onRejected",actor,ct);
            return (await GetRunAsync(runId,ct))!;
        }

        await AppendMessageInternalAsync(conn, tx, runId, nodeId, "steering", actor,
            $"【审批打回意见】{reason.Trim()}", null, null, nowMs, ct);
        await ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs
            SET status = $ready,
                verification_loop_count = 0,
                consecutive_no_progress_count = 0,
                last_question_for_human = NULL,
                updated_at = $uat
            WHERE run_id = $rid AND node_id = $nid;
            """, ct, ("$ready", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
        await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.ApprovalRejected, nodeId, actor,
            $"节点「{nodeId}」已被打回重做：{reason.Trim()}", nowMs, ct);
        await RecomputeRunStatusInternalAsync(conn, tx, def, runId, nowMs, ct);

        await tx.CommitAsync(ct);
        var updatedRun = (await GetRunInternalAsync(conn, runId, ct))!;
        if (nodeSpec is not null && nodeSpec.Hooks.Count > 0)
        {
            await ExecuteNodeHooksAsync(updatedRun, nodeSpec, "onRejected", actor, ct);
            return (await GetRunAsync(runId, ct))!;
        }
        return updatedRun;
    }

    public async Task<TaskPipelineRunRecord> EscalateNodeToMainAgentAsync(
        string runId,
        string nodeId,
        string? reason = null,
        string actor = "user",
        CancellationToken ct = default)
    {
        var run = await GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Pipeline run '{runId}' not found.");
        var def = run.Definition;
        if (run.GraphId == SingleGraph && run.RevisionId == RelayRevision)
            throw new InvalidOperationException("接力模板只允许策略指定的执行者。");
        var note = string.IsNullOrWhiteSpace(reason) ? "由人工手动升级交由主代理接管处理" : reason.Trim();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // 若工作流中配置了 mainAgent 兜底节点（或任意 mainAgent 节点），优先激活该节点接管
        var mainNode = def?.Nodes.FirstOrDefault(n =>
            string.Equals(n.Kind, PipelineNodeKinds.MainAgent, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(n.NodeId, nodeId, StringComparison.Ordinal));

        if (mainNode is not null)
        {
            await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$st", (int)PipelineNodeLifecycleStatus.Paused), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
            await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$st", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId), ("$nid", mainNode.NodeId));
            await AppendMessageInternalAsync(conn, tx, runId, mainNode.NodeId, "steering", actor,
                $"【来自节点「{nodeId}」的主代理接管请求】{note}", null, null, nowMs, ct);
            await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.EscalatedToMainAgent, nodeId, actor,
                $"已将节点「{nodeId}」升级路由至主代理节点「{mainNode.Title}」：{note}", nowMs, ct);
        }
        else
        {
            // 无独立主代理节点时，将当前节点切为 mainAgent 执行模式并唤醒重跑
            await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET kind = $kind, status = $st, last_question_for_human = NULL, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$kind", PipelineNodeKinds.MainAgent), ("$st", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
            await AppendMessageInternalAsync(conn, tx, runId, nodeId, "steering", actor,
                $"【主代理接管指令】{note}", null, null, nowMs, ct);
            await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.EscalatedToMainAgent, nodeId, actor,
                $"节点「{nodeId}」已切换为主代理接管模式：{note}", nowMs, ct);
        }

        await RecomputeRunStatusInternalAsync(conn, tx, def, runId, nowMs, ct);
        await tx.CommitAsync(ct);
        return (await GetRunInternalAsync(conn, runId, ct))!;
    }

    public Task<TaskPipelineRunRecord> SendMessageToNodeAgentAsync(
        string runId,
        string nodeId,
        string content,
        bool resumeIfWaiting = true,
        string actor = "user",
        string role = "user",
        CancellationToken ct = default)
        => SendMessageToNodeAgentCoreAsync(runId, nodeId, content, resumeIfWaiting, actor, role, null, ct);

    private async Task<TaskPipelineRunRecord> SendMessageToNodeAgentCoreAsync(
        string runId,
        string nodeId,
        string content,
        bool resumeIfWaiting,
        string actor,
        string role,
        InboxGuard? guardRequest, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new ArgumentException("Message content cannot be empty.", nameof(content));

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (guardRequest != null) await guardRequest.VerifyAsync(db, tx, ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await using (var guard = conn.CreateCommand())
        {
            guard.Transaction = tx;
            guard.CommandText = "SELECT 1 FROM pipeline_runs WHERE run_id=$run AND graph_id=$graph AND revision_id=$relay";
            AddParam(guard, "$run", runId);
            AddParam(guard, "$graph", SingleGraph);
            AddParam(guard, "$relay", RelayRevision);
            if (await guard.ExecuteScalarAsync(ct) != null)
                throw new InvalidOperationException("接力节点只接受已登记的交付与验收回执。");
        }
        await AppendMessageInternalAsync(conn, tx, runId, nodeId, role, actor, content.Trim(), null, null, nowMs, ct);

        if (resumeIfWaiting)
        {
            // A restart can leave the next loop's operation already consumed, before its
            // verification was persisted. Keep the workspace and history, but fence that
            // command with a new attempt. Earlier, settled loops are ordinary conversation.
            await ExecAsync(conn, tx, """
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
        }

        await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.NodeHumanIntervened, nodeId, actor,
            $"向节点「{nodeId}」子代理发送消息" + (resumeIfWaiting ? "并恢复推进" : ""), nowMs, ct);
        var sendRun = await GetRunInternalAsync(conn, runId, ct);
        await RecomputeRunStatusInternalAsync(conn, tx, sendRun?.Definition, runId, nowMs, ct);

        await tx.CommitAsync(ct);
        return (await GetRunInternalAsync(conn, runId, ct))!;
    }

    public async Task<TaskPipelineHandoffRecord> EditHandoffAsync(
        EditPipelineHandoffRequest request,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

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
            AddParam(cmd, "$rid", request.RunId);
            AddParam(cmd, "$nid", request.FromNodeId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                if (reader.GetBoolean(3)) throw new InvalidOperationException("已验收的交接不可编辑。");
                handoffId = reader.GetString(0);
                currentVersion = reader.GetInt32(1);
                existingSummary = reader.GetString(2);
            }
        }

        if (handoffId is null)
            throw new KeyNotFoundException($"Handoff envelope for node '{request.FromNodeId}' in run '{request.RunId}' not found.");

        if (request.ExpectedVersion.HasValue && request.ExpectedVersion.Value != currentVersion)
            throw new InvalidOperationException($"Handoff version conflict: expected {request.ExpectedVersion.Value}, actual {currentVersion}.");

        var nextVersion = currentVersion + 1;
        var summary = string.IsNullOrWhiteSpace(request.SummaryMarkdown) ? existingSummary : request.SummaryMarkdown.Trim();
        var mode = string.Equals(request.DownstreamContextMode, "replace", StringComparison.OrdinalIgnoreCase) ? "replace" : "append";

        await ExecAsync(conn, tx, """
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

        await ExecAsync(conn, tx, """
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

        await AppendEventInternalAsync(conn, tx, request.RunId, TaskPipelineEventTypes.HandoffRevised, request.FromNodeId, request.Actor,
            $"已更新节点「{request.FromNodeId}」交接包（v{nextVersion}）", nowMs, ct);

        await tx.CommitAsync(ct);

        var run = (await GetRunInternalAsync(conn, request.RunId, ct))!;
        return run.Handoffs.First(h => h.HandoffId == handoffId);
    }
}
