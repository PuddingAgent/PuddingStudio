using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using System.Data;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class PipelineIntervention(TaskPipelineContext pipeline)
{
    internal async Task<TaskPipelineRunRecord> UpdateNodeApprovalGateAsync(
        string runId,
        string nodeId,
        PipelineApprovalGateMode mode,
        string actor = "user",
        CancellationToken ct = default)
    {
        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var affected = await PipelineInterventionStore.SetApprovalGateAsync(conn, tx, mode, nowMs, runId, nodeId, ct);
        if (affected == 0)
            throw new KeyNotFoundException($"Node '{nodeId}' not found in run '{runId}'.");

        await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.NodeReady, nodeId, actor,
            $"节点「{nodeId}」审批策略切换为 {mode}", nowMs, ct);

        await tx.CommitAsync(ct);
        return (await TaskPipelineStore.GetRunInternalAsync(conn, runId, ct))!;
    }

    internal Task<TaskPipelineRunRecord> ApproveNodeAsync(
        string runId,
        string nodeId,
        string? note = null,
        string? updatedDownstreamMessage = null,
        string actor = "user",
        CancellationToken ct = default)
        => ApproveNodeCoreAsync(runId, nodeId, note, updatedDownstreamMessage, actor, null, ct);

    internal async Task<TaskPipelineRunRecord> ApproveNodeCoreAsync(
        string runId,
        string nodeId,
        string? note,
        string? updatedDownstreamMessage,
        string actor,
        PipelineInbox.InboxGuard? guardRequest, CancellationToken ct)
    {
        var run = await pipeline.Runs.GetRunAsync(runId, ct)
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

        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (guardRequest != null) await guardRequest.VerifyAsync(db, tx, ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (await PipelineInterventionStore.CheckApprovalAttemptAsync(conn, tx, nowMs, runId, nodeId, node, ct) == 0)
            throw new InvalidOperationException("节点审批状态已变化。");
        if (node.Status == PipelineNodeLifecycleStatus.AwaitingStartApproval)
        {
            await PipelineInterventionStore.ApproveStartAsync(conn, tx, nowMs, runId, nodeId, ct);
            await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.ApprovalGranted, nodeId, actor,
                $"已批准启动节点「{node.Title}」" + (string.IsNullOrWhiteSpace(note) ? "" : $"：{note}"), nowMs, ct);
        }
        else
        {
            var gate = run.Definition?.Nodes.SingleOrDefault(n => n.NodeId == nodeId)?.CompletionGate
                ?? throw new InvalidOperationException("缺少节点门禁定义，不能批准交接。");
            await PipelineChecks.VerifyHandoffL1Async(conn, tx, node, gate, ct);
            await PipelineInterventionStore.ApproveHandoffAsync(conn, tx, nowMs, runId, nodeId, ct);
            await PipelineInterventionStore.CommitHandoffAsync(conn, tx, nowMs, runId, nodeId, ct);
            await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.ApprovalGranted, nodeId, actor,
                $"已批准交接节点「{node.Title}」" + (string.IsNullOrWhiteSpace(note) ? "" : $"：{note}"), nowMs, ct);
            await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.HandoffCommitted, nodeId, actor,
                $"节点「{node.Title}」交接包已定稿并投递至下游", nowMs, ct);

            if (node.Kind == PipelineNodeKinds.HumanGate)
                await PipelineInterventionStore.SaveDecisionAsync(conn, tx, runId, nodeId, node, note, updatedDownstreamMessage, ct);
            await PipelineTransitionStore.SettlePortAsync(conn, tx, run.Definition!, runId, nodeId, node.FiredPort ?? "completed", nowMs, ct);
        }

        await PipelineTransitionStore.RecomputeRunStatusInternalAsync(conn, tx, run.Definition, runId, nowMs, ct);
        await tx.CommitAsync(ct);
        var approvedRun = (await TaskPipelineStore.GetRunInternalAsync(conn, runId, ct))!;
        if (node.Status == PipelineNodeLifecycleStatus.AwaitingHandoffApproval && run.Definition is not null)
        {
            var spec = run.Definition.Nodes.FirstOrDefault(n => n.NodeId == nodeId);
            if (spec is not null && spec.Hooks.Count > 0)
            {
                await pipeline.VerificationWriter.ExecuteNodeHooksAsync(approvedRun, spec, "onCompleted", actor, ct);
                return (await pipeline.Runs.GetRunAsync(runId, ct))!;
            }
        }
        return approvedRun;
    }

    internal Task<TaskPipelineRunRecord> RejectNodeAsync(
        string runId,
        string nodeId,
        string reason,
        string actor = "user",
        CancellationToken ct = default)
        => RejectNodeCoreAsync(runId, nodeId, reason, actor, null, ct);

    internal async Task<TaskPipelineRunRecord> RejectNodeCoreAsync(
        string runId,
        string nodeId,
        string reason,
        string actor,
        PipelineInbox.InboxGuard? guardRequest, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Rejection reason is required.", nameof(reason));

        var currentRun = await pipeline.Runs.GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Pipeline run '{runId}' not found.");
        var def = currentRun.Definition;
        var nodeSpec = def?.Nodes.FirstOrDefault(n => n.NodeId == nodeId);
        var source = currentRun.Nodes.FirstOrDefault(n => n.NodeId == nodeId)
            ?? throw new KeyNotFoundException($"Node '{nodeId}' not found.");
        if (source.Status is not (PipelineNodeLifecycleStatus.AwaitingStartApproval or PipelineNodeLifecycleStatus.AwaitingHandoffApproval))
            throw new InvalidOperationException("节点当前未等待审批。");

        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (guardRequest != null) await guardRequest.VerifyAsync(db, tx, ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (await PipelineInterventionStore.CheckRejectionAttemptAsync(conn, tx, nowMs, runId, nodeId, source, ct) == 0)
            throw new InvalidOperationException("节点审批状态已变化。");
        if (def is not null && def.Edges.Any(e => e.FromNodeId == nodeId && string.Equals(e.EffectiveSourcePort, "rejected", StringComparison.OrdinalIgnoreCase)))
        {
            await PipelineInterventionStore.InsertRetryAsync(conn, tx, runId, nodeId, source, nowMs, reason, ct);
            await PipelineTransitionStore.SettlePortAsync(conn,tx,def,runId,nodeId,"rejected",nowMs,ct);
            foreach (var target in def.Edges.Where(e => e.FromNodeId == nodeId && string.Equals(e.EffectiveSourcePort,"rejected",StringComparison.OrdinalIgnoreCase)))
                await TaskPipelineStore.AppendMessageInternalAsync(conn,tx,runId,target.ToNodeId,"steering",actor,reason,null,null,nowMs,ct);
            await PipelineTransitionStore.RecomputeRunStatusInternalAsync(conn,tx,def,runId,nowMs,ct);
            await tx.CommitAsync(ct);
            if (nodeSpec is not null) await pipeline.VerificationWriter.ExecuteNodeHooksAsync(currentRun,nodeSpec,"onRejected",actor,ct);
            return (await pipeline.Runs.GetRunAsync(runId,ct))!;
        }

        await TaskPipelineStore.AppendMessageInternalAsync(conn, tx, runId, nodeId, "steering", actor,
            $"【审批打回意见】{reason.Trim()}", null, null, nowMs, ct);
        await PipelineInterventionStore.RejectNodeAsync(conn, tx, nowMs, runId, nodeId, ct);
        await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.ApprovalRejected, nodeId, actor,
            $"节点「{nodeId}」已被打回重做：{reason.Trim()}", nowMs, ct);
        await PipelineTransitionStore.RecomputeRunStatusInternalAsync(conn, tx, def, runId, nowMs, ct);

        await tx.CommitAsync(ct);
        var updatedRun = (await TaskPipelineStore.GetRunInternalAsync(conn, runId, ct))!;
        if (nodeSpec is not null && nodeSpec.Hooks.Count > 0)
        {
            await pipeline.VerificationWriter.ExecuteNodeHooksAsync(updatedRun, nodeSpec, "onRejected", actor, ct);
            return (await pipeline.Runs.GetRunAsync(runId, ct))!;
        }
        return updatedRun;
    }

    internal async Task<TaskPipelineRunRecord> EscalateNodeToMainAgentAsync(
        string runId,
        string nodeId,
        string? reason = null,
        string actor = "user",
        CancellationToken ct = default)
    {
        var run = await pipeline.Runs.GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Pipeline run '{runId}' not found.");
        var def = run.Definition;
        if (run.GraphId == PipelineDefinitionStore.SingleGraph && run.RevisionId == WorkflowLaunchWrites.RelayRevision)
            throw new InvalidOperationException("接力模板只允许策略指定的执行者。");
        var note = string.IsNullOrWhiteSpace(reason) ? "由人工手动升级交由主代理接管处理" : reason.Trim();

        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // 若工作流中配置了 mainAgent 兜底节点（或任意 mainAgent 节点），优先激活该节点接管
        var mainNode = def?.Nodes.FirstOrDefault(n =>
            string.Equals(n.Kind, PipelineNodeKinds.MainAgent, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(n.NodeId, nodeId, StringComparison.Ordinal));

        if (mainNode is not null)
        {
            await PipelineInterventionStore.EscalateNodeAsync(conn, tx, nowMs, runId, nodeId, ct);
            await PipelineInterventionStore.WakeMainAgentAsync(conn, tx, nowMs, runId, mainNode, ct);
            await TaskPipelineStore.AppendMessageInternalAsync(conn, tx, runId, mainNode.NodeId, "steering", actor,
                $"【来自节点「{nodeId}」的主代理接管请求】{note}", null, null, nowMs, ct);
            await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.EscalatedToMainAgent, nodeId, actor,
                $"已将节点「{nodeId}」升级路由至主代理节点「{mainNode.Title}」：{note}", nowMs, ct);
        }
        else
        {
            // 无独立主代理节点时，将当前节点切为 mainAgent 执行模式并唤醒重跑
            await PipelineInterventionStore.AssignMainAgentAsync(conn, tx, nowMs, runId, nodeId, ct);
            await TaskPipelineStore.AppendMessageInternalAsync(conn, tx, runId, nodeId, "steering", actor,
                $"【主代理接管指令】{note}", null, null, nowMs, ct);
            await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.EscalatedToMainAgent, nodeId, actor,
                $"节点「{nodeId}」已切换为主代理接管模式：{note}", nowMs, ct);
        }

        await PipelineTransitionStore.RecomputeRunStatusInternalAsync(conn, tx, def, runId, nowMs, ct);
        await tx.CommitAsync(ct);
        return (await TaskPipelineStore.GetRunInternalAsync(conn, runId, ct))!;
    }

    internal Task<TaskPipelineRunRecord> SendMessageToNodeAgentAsync(
        string runId,
        string nodeId,
        string content,
        bool resumeIfWaiting = true,
        string actor = "user",
        string role = "user",
        CancellationToken ct = default)
        => SendMessageToNodeAgentCoreAsync(runId, nodeId, content, resumeIfWaiting, actor, role, null, ct);

    internal async Task<TaskPipelineRunRecord> SendMessageToNodeAgentCoreAsync(
        string runId,
        string nodeId,
        string content,
        bool resumeIfWaiting,
        string actor,
        string role,
        PipelineInbox.InboxGuard? guardRequest, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new ArgumentException("Message content cannot be empty.", nameof(content));

        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (guardRequest != null) await guardRequest.VerifyAsync(db, tx, ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await PipelineInterventionStore.CheckRelayAsync(conn, tx, runId, WorkflowLaunchWrites.RelayRevision, ct);
        await TaskPipelineStore.AppendMessageInternalAsync(conn, tx, runId, nodeId, role, actor, content.Trim(), null, null, nowMs, ct);

        if (resumeIfWaiting)
        {
            // A restart can leave the next loop's operation already consumed, before its
            // verification was persisted. Keep the workspace and history, but fence that
            // command with a new attempt. Earlier, settled loops are ordinary conversation.
            await PipelineInterventionStore.ResumeWaitingNodeAsync(conn, tx, nowMs, runId, nodeId, ct);
        }

        await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.NodeHumanIntervened, nodeId, actor,
            $"向节点「{nodeId}」子代理发送消息" + (resumeIfWaiting ? "并恢复推进" : ""), nowMs, ct);
        var sendRun = await TaskPipelineStore.GetRunInternalAsync(conn, runId, ct);
        await PipelineTransitionStore.RecomputeRunStatusInternalAsync(conn, tx, sendRun?.Definition, runId, nowMs, ct);

        await tx.CommitAsync(ct);
        return (await TaskPipelineStore.GetRunInternalAsync(conn, runId, ct))!;
    }

    internal async Task<TaskPipelineHandoffRecord> EditHandoffAsync(
        EditPipelineHandoffRequest request,
        CancellationToken ct = default)
    {
        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var (handoffId, currentVersion, existingSummary) = await PipelineInterventionStore.ReadHandoffAsync(conn, tx, request, ct);
        if (handoffId is null)
            throw new KeyNotFoundException($"Handoff envelope for node '{request.FromNodeId}' in run '{request.RunId}' not found.");

        if (request.ExpectedVersion.HasValue && request.ExpectedVersion.Value != currentVersion)
            throw new InvalidOperationException($"Handoff version conflict: expected {request.ExpectedVersion.Value}, actual {currentVersion}.");

        var nextVersion = currentVersion + 1;
        var summary = string.IsNullOrWhiteSpace(request.SummaryMarkdown) ? existingSummary : request.SummaryMarkdown.Trim();
        var mode = string.Equals(request.DownstreamContextMode, "replace", StringComparison.OrdinalIgnoreCase) ? "replace" : "append";

        await PipelineInterventionStore.UpdateHandoffAsync(
            conn, tx, nextVersion, summary, mode, request, nowMs, handoffId, ct);

        await PipelineInterventionStore.InsertHandoffRevisionAsync(
            conn, tx, handoffId, nextVersion, request, mode, nowMs, ct);

        await TaskPipelineStore.AppendEventInternalAsync(conn, tx, request.RunId, TaskPipelineEventTypes.HandoffRevised, request.FromNodeId, request.Actor,
            $"已更新节点「{request.FromNodeId}」交接包（v{nextVersion}）", nowMs, ct);

        await tx.CommitAsync(ct);

        var run = (await TaskPipelineStore.GetRunInternalAsync(conn, request.RunId, ct))!;
        return run.Handoffs.First(h => h.HandoffId == handoffId);
    }
}
