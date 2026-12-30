using PuddingPipelineRouting;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelineDsl;
using PuddingPipelinePolicy;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    private async Task<PipelineVerificationOutcome?> PersistVerificationAndTransitionAsync(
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
            l1Results = await RunL1ChecksAsync(run, nodeSpec, lease, snapshot, ct, outputJson ?? replyText);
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
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nextEligibleMs = outcome.DeferSeconds.HasValue
            ? DateTimeOffset.UtcNow.AddSeconds(outcome.DeferSeconds.Value).ToUnixTimeMilliseconds()
            : (long?)null;

        var attempt = run.Nodes.First(n => n.NodeId == nodeSpec.NodeId).Attempt;
        // A rollback, cancellation, or prior settlement can invalidate this callback.
        if (await ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs SET updated_at=$now WHERE run_id=$rid AND node_id=$nid
                AND attempt=$attempt AND status=$running;
            """, ct, ("$now", nowMs), ("$rid", run.RunId), ("$nid", nodeSpec.NodeId),
            ("$attempt", attempt), ("$running", (int)PipelineNodeLifecycleStatus.Running)) == 0) return null;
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
        outputJson ??= DefaultOutput(nodeSpec, run, snapshot, replyText, outcome, turn);
        if (outcome.FinalDecision == PipelineVerificationDecision.Handoff && ValidateOutput(nodeSpec, outputJson) is { } problem)
        {
            firedPort = "failed";
            outcome = outcome with
            {
                NextNodeStatus = PipelineNodeLifecycleStatus.Failed, FinalDecision = PipelineVerificationDecision.Abort,
                ReasonCode = "output.schema_invalid", Summary = problem, ShouldContinueLoop = false
            };
        }
        await ExecAsync(conn, tx, """
            UPDATE pipeline_node_attempts SET fired_port=$port,output_json=$json,
                sub_agent_run_id=COALESCE($sub,sub_agent_run_id),actual_sub_session_id=COALESCE($session,actual_sub_session_id),
                finished_at=CASE WHEN $port IS NULL THEN NULL ELSE $now END
            WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt;
            """, ct, ("$port", firedPort), ("$json", outputJson), ("$sub", turn?.SubAgentRunId),
            ("$session", turn?.ActualSubSessionId), ("$now", nowMs), ("$rid", run.RunId),
            ("$nid", nodeSpec.NodeId), ("$attempt", attempt));

        // 1. 写入验证审计记录
        await ExecAsync(conn, tx, """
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

        // 同时向节点对话流记录一条 checker 消息，方便用户在监控界面一眼看懂检查器为何暂停/继续/放行
        await AppendMessageInternalAsync(conn, tx, run.RunId, nodeSpec.NodeId, "checker", "checker",
            $"[{outcome.FinalDecision}] {outcome.Summary}" +
            (string.IsNullOrWhiteSpace(outcome.QuestionForHuman) ? "" : $"\n\n待确认：{outcome.QuestionForHuman}"),
            null, null, nowMs, ct);

        // 2. 更新节点状态
        await ExecAsync(conn, tx, """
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

        await AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.VerificationCompleted, nodeSpec.NodeId, "checker",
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
            var summaryMd = Truncate(replyText, 4000);
            var context = ExpressionContext(run, nodeSpec.NodeId, PipelineNodePrompt.BuildOperatorInputText(run, CollectUpstreamHandoffs(run, nodeSpec.NodeId)));
            var defaultDownstream = PipelineTemplateRenderer.Render(nodeSpec.HandoffContract.DefaultDownstreamPrompt ?? "", context);
            var l1Passed = l1Failure is null && gate.L1Checks.Any(c => c.Required);

            await ExecAsync(conn, tx, """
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

            await AppendEventInternalAsync(conn, tx, run.RunId,
                handoffStatus == "committed" ? TaskPipelineEventTypes.HandoffCommitted : TaskPipelineEventTypes.NodeAwaitingHandoffApproval,
                nodeSpec.NodeId, "system",
                handoffStatus == "committed"
                    ? $"节点「{nodeSpec.Title}」已完成并自动交接下游"
                    : $"节点「{nodeSpec.Title}」已完成校验，等待人工审批交接包",
                nowMs, ct);

            if (outcome.NextNodeStatus == PipelineNodeLifecycleStatus.Completed)
            {
                var exhausted = await SettlePortAsync(conn, tx, run.Definition!, run.RunId, nodeSpec.NodeId, firedPort!, nowMs, ct);
                if (exhausted.HasValue)
                    outcome = outcome with { NextNodeStatus = exhausted.Value, ReasonCode = "loop.exhausted",
                        FinalDecision = exhausted == PipelineNodeLifecycleStatus.Failed ? PipelineVerificationDecision.Abort : PipelineVerificationDecision.NeedHuman };
            }
        }
        else if (outcome.NextNodeStatus == PipelineNodeLifecycleStatus.AwaitingHumanInput)
        {
            await AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.NodeAwaitingHumanInput, nodeSpec.NodeId, "checker",
                $"节点「{nodeSpec.Title}」暂停等待人工介入：{outcome.QuestionForHuman ?? outcome.Summary}", nowMs, ct);
        }
        else if (outcome.NextNodeStatus == PipelineNodeLifecycleStatus.Failed && run.Definition is not null)
        {
            await SettlePortAsync(conn, tx, run.Definition, run.RunId, nodeSpec.NodeId, "failed", nowMs, ct);
        }

        await RecomputeRunStatusInternalAsync(conn, tx, run.Definition, run.RunId, nowMs, ct);
        await tx.CommitAsync(ct);
        return outcome;
    }

    private async Task ExecuteNodeHooksAsync(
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

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var eventsToEmit = new List<string>();
        foreach (var hook in matched)
        {
            await AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.HookExecuted, nodeSpec.NodeId, actor,
                $"已触发组件 Hook `{hook.HookId}`（{lifecycleEvent} -> {hook.Action}）", nowMs, ct);

            if (string.Equals(hook.Action, "emitEvent", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(hook.EventType))
            {
                eventsToEmit.Add(hook.EventType.Trim());
                await AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.CustomEventEmitted, nodeSpec.NodeId, actor,
                    $"组件 Hook 发射自定义事件 `{hook.EventType.Trim()}`", nowMs, ct);
            }
        }

        await tx.CommitAsync(ct);

        foreach (var eventType in eventsToEmit)
        {
            try
            {
                await DispatchStartAsync(run, new PipelineTriggerEventEnvelope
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
                _logger.LogWarning(ex, "[TaskPipeline] Hook event emit failed for {EventType}", eventType);
            }
        }
    }

    private static async Task RecomputeRunStatusInternalAsync(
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
            AddParam(guard, "$rid", runId);
            if (await guard.ExecuteScalarAsync(ct) is long value &&
                (TaskStateMachine.IsHistoryOnly((WorkspaceTaskStatus)value) || (WorkspaceTaskStatus)value == WorkspaceTaskStatus.Completed))
                throw new InvalidOperationException("任务已结束，不能重启工作流。");
        }
        var nodeMap = new Dictionary<string, PipelineNodeLifecycleStatus>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT node_id, status FROM pipeline_node_runs WHERE run_id = $rid;";
            AddParam(cmd, "$rid", runId);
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

        await ExecAsync(conn, tx, "UPDATE pipeline_runs SET status = $st, updated_at = $uat, completed_at = $cat WHERE run_id = $rid AND status NOT IN ($paused,$cancelled);",
            ct, ("$paused",(int)TaskPipelineRunStatus.Paused), ("$cancelled",(int)TaskPipelineRunStatus.Cancelled), ("$st", (int)nextRunStatus), ("$uat", nowMs), ("$cat", completedAt), ("$rid", runId));
    }

    private static IReadOnlyList<TaskPipelineHandoffRecord> CollectUpstreamHandoffs(TaskPipelineRunRecord run, string nodeId)
    {
        var upstreamIds = run.Definition!.Edges
            .Where(e => e.ToNodeId == nodeId)
            .Select(e => e.FromNodeId)
            .ToHashSet(StringComparer.Ordinal);
        return run.Handoffs
            .Where(h => upstreamIds.Contains(h.FromNodeId) && h.ToNodeIds.Contains(nodeId) && h.Status == "committed")
            .Select(h =>
            {
                var edges = run.Definition.Edges.Where(e => e.FromNodeId == h.FromNodeId && e.ToNodeId == nodeId
                    && run.EdgeDecisions.Any(d => d.EdgeId == e.EdgeId && d.Decision == nameof(PipelineEdgeDecision.Taken)));
                var context = ExpressionContext(run, nodeId, h.SummaryMarkdown);
                var instructions = edges.Where(e => !string.IsNullOrWhiteSpace(e.HandoffTemplate))
                    .Select(e => PipelineTemplateRenderer.Render(e.HandoffTemplate!, context));
                return h with { DownstreamMessageMarkdown = string.Join("\n", instructions.Prepend(h.DownstreamMessageMarkdown).Where(t => t.Length > 0)) };
            })
            .ToArray();
    }

    private static string ComputeEvidenceFingerprint(
        string snapshotFp,
        IReadOnlyList<PipelineL1CheckResult> l1Results,
        string replyText)
    {
        var sb = new StringBuilder();
        sb.Append(snapshotFp).Append('|');
        foreach (var r in l1Results)
            sb.Append(r.CheckId).Append('=').Append(r.Passed).Append(':').Append(r.ExitCode).Append(';');
        sb.Append('|').Append(Truncate(replyText, 512));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}
