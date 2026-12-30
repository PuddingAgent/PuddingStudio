using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPipelinePolicy;
using PuddingWorkspaceIsolation.Contracts;
using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class PipelineVerificationWriter(TaskPipelineContext pipeline)
{
    internal async Task<PipelineVerificationOutcome?> PersistVerificationAndTransitionAsync(
        TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec,
        WorkspaceIsolationLease lease,
        WorkspaceIsolationSnapshot snapshot,
        string replyText,
        int loopCount,
        int noProgress,
        string evidenceFingerprint,
        IReadOnlyList<PipelineL1CheckResult> l1Results,
        PipelineVerificationOutcome outcome,
        CancellationToken ct, string? firedPort = null, string? outputJson = null, PipelineNodeAgentTurnResult? turn = null)
    {
        // 非代理组件不经过验证循环。在事务外执行其声明的检查，交接前统一复核，禁止 needHuman 路由绕过 L1。
        var gate = nodeSpec.CompletionGate;
        if (turn is null && outcome.FinalDecision == PipelineVerificationDecision.Handoff && gate.L1Checks.Count > 0)
            l1Results = await pipeline.Checks.RunL1ChecksAsync(run, nodeSpec, lease, snapshot, ct, outputJson ?? replyText);
        var l1Failure = PipelineL1Gate.Failure(gate.RequireL1Pass, gate.L1Checks, l1Results);
        if (outcome.FinalDecision == PipelineVerificationDecision.Handoff && l1Failure is not null)
        {
            firedPort = "failed";
            outcome = outcome with
            {
                FinalDecision = PipelineVerificationDecision.Abort, NextNodeStatus = PipelineNodeLifecycleStatus.Failed,
                ReasonCode = "l1_required_checks_failed", Summary = l1Failure, WasDowngraded = true
            };
        }
        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nextEligibleMs = outcome.DeferSeconds.HasValue
            ? DateTimeOffset.UtcNow.AddSeconds(outcome.DeferSeconds.Value).ToUnixTimeMilliseconds()
            : (long?)null;

        var attempt = run.Nodes.First(n => n.NodeId == nodeSpec.NodeId).Attempt;
        // A rollback, cancellation, or prior settlement can invalidate this callback.
        if (await PipelineVerificationStore.CheckAttemptAsync(conn, tx, nowMs, run, nodeSpec, attempt, ct) == 0) return null;
        firedPort ??= outcome.NextNodeStatus switch
        {
            PipelineNodeLifecycleStatus.Completed or PipelineNodeLifecycleStatus.AwaitingHandoffApproval => "completed",
            PipelineNodeLifecycleStatus.Failed => "failed",
            PipelineNodeLifecycleStatus.AwaitingHumanInput => "needHuman",
            _ => null
        };
        if (l1Failure is null && outcome.NextNodeStatus == PipelineNodeLifecycleStatus.AwaitingHumanInput && run.Definition!.Edges.Any(
            e => e.FromNodeId == nodeSpec.NodeId && string.Equals(e.EffectiveSourcePort,"needHuman",StringComparison.OrdinalIgnoreCase)))
            outcome = outcome with { NextNodeStatus = PipelineNodeLifecycleStatus.Completed, FinalDecision = PipelineVerificationDecision.Handoff };
        outputJson ??= PipelineOutputs.DefaultOutput(nodeSpec, run, snapshot, replyText, outcome, turn);
        if (outcome.FinalDecision == PipelineVerificationDecision.Handoff && PipelineOutputs.ValidateOutput(nodeSpec, outputJson) is { } problem)
        {
            firedPort = "failed";
            outcome = outcome with
            {
                NextNodeStatus = PipelineNodeLifecycleStatus.Failed, FinalDecision = PipelineVerificationDecision.Abort,
                ReasonCode = "output.schema_invalid", Summary = problem, ShouldContinueLoop = false
            };
        }
        await PipelineVerificationStore.SaveAttemptAsync(
            conn, tx, firedPort, outputJson, turn, nowMs, run, nodeSpec, attempt, ct);

        // 1. 写入验证审计记录
        await PipelineVerificationStore.InsertVerificationAsync(
            conn, tx, run, nodeSpec, loopCount, l1Results, outcome, nowMs, ct);

        // 同时向节点对话流记录一条 checker 消息，方便用户在监控界面一眼看懂检查器为何暂停/继续/放行
        await TaskPipelineStore.AppendMessageInternalAsync(conn, tx, run.RunId, nodeSpec.NodeId, "checker", "checker",
            $"[{outcome.FinalDecision}] {outcome.Summary}" +
            (string.IsNullOrWhiteSpace(outcome.QuestionForHuman) ? "" : $"\n\n待确认：{outcome.QuestionForHuman}"),
            null, null, nowMs, ct);

        // 2. 更新节点状态
        await PipelineVerificationStore.TransitionNodeAsync(
            conn, tx, outcome, loopCount, noProgress, evidenceFingerprint, snapshot, lease, replyText, nextEligibleMs,
            nowMs, run, nodeSpec, ct);

        await TaskPipelineStore.AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.VerificationCompleted, nodeSpec.NodeId, "checker",
            $"第 {loopCount} 轮校验结论：{outcome.FinalDecision}（{outcome.ReasonCode}）", nowMs, ct);

        // 3. 若校验通过（Handoff），生成或更新 HandoffEnvelope（仅向前向完成出口投递）
        if (outcome.FinalDecision == PipelineVerificationDecision.Handoff)
        {
            var toNodeIds = run.Definition!.Edges
                .Where(e => e.FromNodeId == nodeSpec.NodeId && string.Equals(e.EffectiveSourcePort, firedPort, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.ToNodeId)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var handoffStatus = outcome.NextNodeStatus == PipelineNodeLifecycleStatus.AwaitingHandoffApproval
                ? "awaiting_approval"
                : "committed";
            var handoffId = $"ho_{run.RunId}_{nodeSpec.NodeId}";
            var summaryMd = PipelineLifecycle.Truncate(replyText, 4000);
            var context = ChildPipelineStore.ExpressionContext(run, nodeSpec.NodeId, PipelineNodePrompt.BuildOperatorInputText(run, ChildPipelineStore.CollectUpstreamHandoffs(run, nodeSpec.NodeId)));
            var defaultDownstream = PipelineTemplateRenderer.Render(nodeSpec.HandoffContract.DefaultDownstreamPrompt ?? "", context);
            var l1Passed = l1Failure is null && gate.L1Checks.Any(c => c.Required);

            await PipelineVerificationStore.InsertHandoffAsync(
                conn, tx, handoffId, run, nodeSpec, toNodeIds, handoffStatus, summaryMd, snapshot, lease, l1Passed,
                outcome, loopCount, defaultDownstream, nowMs, ct);

            await TaskPipelineStore.AppendEventInternalAsync(conn, tx, run.RunId,
                handoffStatus == "committed" ? TaskPipelineEventTypes.HandoffCommitted : TaskPipelineEventTypes.NodeAwaitingHandoffApproval,
                nodeSpec.NodeId, "system",
                handoffStatus == "committed"
                    ? $"节点「{nodeSpec.Title}」已完成并自动交接下游"
                    : $"节点「{nodeSpec.Title}」已完成校验，等待人工审批交接包",
                nowMs, ct);

            if (outcome.NextNodeStatus == PipelineNodeLifecycleStatus.Completed)
            {
                var exhausted = await PipelineTransitionStore.SettlePortAsync(conn, tx, run.Definition!, run.RunId, nodeSpec.NodeId, firedPort!, nowMs, ct);
                if (exhausted.HasValue)
                    outcome = outcome with { NextNodeStatus = exhausted.Value, ReasonCode = "loop.exhausted",
                        FinalDecision = exhausted == PipelineNodeLifecycleStatus.Failed ? PipelineVerificationDecision.Abort : PipelineVerificationDecision.NeedHuman };
            }
        }
        else if (outcome.NextNodeStatus == PipelineNodeLifecycleStatus.AwaitingHumanInput)
        {
            await TaskPipelineStore.AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.NodeAwaitingHumanInput, nodeSpec.NodeId, "checker",
                $"节点「{nodeSpec.Title}」暂停等待人工介入：{outcome.QuestionForHuman ?? outcome.Summary}", nowMs, ct);
        }
        else if (outcome.NextNodeStatus == PipelineNodeLifecycleStatus.Failed && run.Definition is not null)
        {
            await PipelineTransitionStore.SettlePortAsync(conn, tx, run.Definition, run.RunId, nodeSpec.NodeId, "failed", nowMs, ct);
        }

        await PipelineTransitionStore.RecomputeRunStatusInternalAsync(conn, tx, run.Definition, run.RunId, nowMs, ct);
        await tx.CommitAsync(ct);
        return outcome;
    }

    internal async Task ExecuteNodeHooksAsync(
        TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec,
        string lifecycleEvent,
        string actor,
        CancellationToken ct)
    {
        if (nodeSpec.Hooks.Count == 0)
            return;

        var matched = nodeSpec.Hooks
            .Where(h => h.Enabled && string.Equals(h.LifecycleEvent, lifecycleEvent, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matched.Length == 0)
            return;

        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var eventsToEmit = new List<string>();
        foreach (var hook in matched)
        {
            await TaskPipelineStore.AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.HookExecuted, nodeSpec.NodeId, actor,
                $"已触发组件 Hook `{hook.HookId}`（{lifecycleEvent} -> {hook.Action}）", nowMs, ct);

            if (string.Equals(hook.Action, "emitEvent", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(hook.EventType))
            {
                eventsToEmit.Add(hook.EventType.Trim());
                await TaskPipelineStore.AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.CustomEventEmitted, nodeSpec.NodeId, actor,
                    $"组件 Hook 发射自定义事件 `{hook.EventType.Trim()}`", nowMs, ct);
            }
        }

        await tx.CommitAsync(ct);

        foreach (var eventType in eventsToEmit)
        {
            try
            {
                await pipeline.TriggerDispatcher.DispatchStartAsync(run, new PipelineTriggerEventEnvelope
                {
                    SourceKind = PipelineTriggerSourceKind.InternalDomain,
                    SourceAdapter = "component_hook",
                    EventType = eventType,
                    WorkspaceId = run.WorkspaceId,
                    IdempotencyKey = $"hook:{run.RunId}:{nodeSpec.NodeId}:{lifecycleEvent}:{eventType}:{nowMs}",
                    ActorKind = "hook",
                    ActorId = actor,
                    TaskId = run.TaskId,
                    PayloadJson = JsonSerializer.Serialize(new { runId = run.RunId, nodeId = nodeSpec.NodeId, lifecycleEvent, eventType })
                }, ct);
            }
            catch (Exception ex)
            {
                pipeline.Logger.LogWarning(ex, "[TaskPipeline] Hook event emit failed for {EventType}", eventType);
            }
        }
    }

    internal static string ComputeEvidenceFingerprint(
        string snapshotFp,
        IReadOnlyList<PipelineL1CheckResult> l1Results,
        string replyText)
    {
        var sb = new StringBuilder();
        sb.Append(snapshotFp).Append('|');
        foreach (var r in l1Results)
            sb.Append(r.CheckId).Append('=').Append(r.Passed).Append(':').Append(r.ExitCode).Append(';');
        sb.Append('|').Append(PipelineLifecycle.Truncate(replyText, 512));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}
