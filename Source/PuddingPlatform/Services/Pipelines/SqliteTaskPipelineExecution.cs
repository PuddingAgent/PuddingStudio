using System.Text.Json;
using PuddingCode.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingPipelineDsl;
using PuddingPipelinePolicy;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    // ─── Core Execution Step (Isolation + SubAgent + L1/L2 Gate Loop) ────

    private sealed record Flight(string RunId, CancellationTokenSource Source, TaskCompletionSource Done);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Flight, byte> _flights = new();

    public async Task<bool> ExecuteNextReadyNodeAsync(string runId, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var flight = new Flight(runId, linked, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _flights.TryAdd(flight, 0);
        try { return await ExecuteNextAsync(runId, linked.Token); }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !ct.IsCancellationRequested) { return false; }
        finally
        {
            _flights.TryRemove(flight, out _);
            flight.Done.TrySetResult();
        }
    }

    private async Task<bool> ExecuteNextAsync(string runId, CancellationToken ct)
    {
        var run = await GetRunAsync(runId, ct);
        if (run?.Definition is null || run.Status != TaskPipelineRunStatus.Active)
            return false;

        using var cause = EventCausationContext.Push(run.CorrelationId ?? run.RunId,
            run.TriggerEventId ?? run.RunId, run.TriggerDepth, run.GraphId);
        var candidate = await ClaimReadyNodeAsync(run, ct);
        if (candidate is null)
            return false;

        var nodeSpec = run.Definition.Nodes.First(n => n.NodeId == candidate.NodeId);
        WorkspaceIsolationLease? lease = null;
        try
        {
            lease = await EnsureNodeLeaseAsync(run, candidate, nodeSpec, ct);
            if (!await UpdateNodeRunningStateAsync(run, candidate, lease, ct)) return false;
            if (run.RevisionId == RelayRevision && run.GraphId == SingleGraph) return true;
        }
        catch (GateIssue issue) when (issue.Message == "workflow_crew_busy")
        {
            if (lease != null && lease.LeaseId != candidate.LeaseId)
                await _isolation.ReleaseAsync(lease, removeBranch: true, ct);
            await ReleaseClaimAsync(runId, candidate);
            return false;
        }
        catch (GateIssue issue) when (run.GraphId == SingleGraph && run.RevisionId == RelayRevision)
        {
            await FailRelayAsync(runId, candidate.NodeId, candidate.Attempt, issue.Message, null, ct);
            if (lease != null && lease.LeaseId != candidate.LeaseId)
                await _isolation.ReleaseAsync(lease, removeBranch: false, ct);
            return true;
        }
        catch
        {
            await ReleaseClaimAsync(runId, candidate);
            throw;
        }
        try
        {
            _executing[(runId, candidate.NodeId, candidate.Attempt)] = true;
            return await ExecuteClaimedNodeAsync(run, candidate, nodeSpec, lease, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var failure = new PipelineVerificationOutcome
            {
                FinalDecision = PipelineVerificationDecision.Abort, NextNodeStatus = PipelineNodeLifecycleStatus.Failed,
                ReasonCode = "component.execution_failed", Summary = ex.Message
            };
            var settled = await PersistVerificationAndTransitionAsync(run, nodeSpec, lease, new WorkspaceIsolationSnapshot { LeaseId = lease.LeaseId, EffectiveMode = lease.EffectiveMode, EvidenceFingerprint = "error" },
                ex.Message, 1, 0, "error", [], failure, ct);
            if (settled is not null) await ExecuteNodeHooksAsync(run, nodeSpec, "onFailed", "system", ct);
            return settled is not null;
        }
        finally
        {
            _executing.TryRemove((runId, candidate.NodeId, candidate.Attempt), out _);
        }
    }

    private async Task ReleaseClaimAsync(string runId, TaskPipelineNodeRunRecord node)
    {
        var ct = CancellationToken.None;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await ExecAsync(conn, null, """
            UPDATE pipeline_node_runs SET status=$next,updated_at=$now
            WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt AND status=$claimed;
            """, ct, ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$next", (int)node.Status),
            ("$rid", runId), ("$nid", node.NodeId), ("$attempt", node.Attempt), ("$claimed", (int)PipelineNodeLifecycleStatus.Claimed));
    }

    private async Task<bool> ExecuteClaimedNodeAsync(TaskPipelineRunRecord run, TaskPipelineNodeRunRecord candidate,
        PipelineNodeSpec nodeSpec, WorkspaceIsolationLease lease, CancellationToken ct)
    {
        var runId = run.RunId;
        var effectiveGate = candidate.ApprovalGateMode;
        if (run.GraphId == SingleGraph) return await ExecuteSingleAsync(run, candidate, lease, ct);
        if (candidate.LastVerificationReason != "workflow.waiting")
            await ExecuteNodeHooksAsync(run, nodeSpec, "onEnter", "system", ct);

        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Workflow, StringComparison.OrdinalIgnoreCase))
            return await ExecuteWorkflowCallAsync(run, candidate, nodeSpec, lease, ct);

        // 2.5 人工关卡（humanGate）直接生成待审交接包并暂停等待人工审批
        if (string.Equals(nodeSpec.Kind, PipelineNodeKinds.HumanGate, StringComparison.OrdinalIgnoreCase))
        {
            var gateOutcome = new PipelineVerificationOutcome
            {
                FinalDecision = PipelineVerificationDecision.Handoff,
                NextNodeStatus = PipelineNodeLifecycleStatus.AwaitingHandoffApproval,
                ShouldContinueLoop = false,
                ReasonCode = "human_gate.awaiting_approval",
                Summary = $"到达人工审批关卡「{nodeSpec.Title}」，等待人工审阅并决定放行或打回。"
            };
            var gateSnap = await _isolation.CaptureSnapshotAsync(lease, commitChanges: false, null, ct);
            await PersistVerificationAndTransitionAsync(
                run, nodeSpec, lease, gateSnap,
                $"已到达人工审批关卡「{nodeSpec.Title}」：{nodeSpec.Objective}",
                loopCount: 1, noProgress: 0, evidenceFingerprint: "human_gate",
                l1Results: Array.Empty<PipelineL1CheckResult>(), outcome: gateOutcome, ct);
            return true;
        }

        // 2.6 自定义事件发射节点（eventEmit）
        if (string.Equals(nodeSpec.Kind, PipelineNodeKinds.EventEmit, StringComparison.OrdinalIgnoreCase))
        {
            var emitType = string.IsNullOrWhiteSpace(nodeSpec.EmitEventType) ? $"workflow.{nodeSpec.NodeId}.emitted" : nodeSpec.EmitEventType.Trim();
            await DispatchStartAsync(run, new PipelineTriggerEventEnvelope
            {
                SourceKind = PipelineTriggerSourceKind.InternalDomain,
                SourceAdapter = "workflow_event_emit",
                EventType = emitType,
                WorkspaceId = run.WorkspaceId,
                IdempotencyKey = $"emit:{run.RunId}:{nodeSpec.NodeId}:a{candidate.Attempt}",
                ActorKind = "workflow",
                ActorId = run.RunId,
                TaskId = run.TaskId,
                PayloadJson = run.InputPayloadJson
            }, ct);
            var emitSnap = await _isolation.CaptureSnapshotAsync(lease, commitChanges: false, null, ct);
            var emitOutcome = new PipelineVerificationOutcome
            {
                FinalDecision = PipelineVerificationDecision.Handoff,
                NextNodeStatus = PipelineNodeLifecycleStatus.Completed,
                ShouldContinueLoop = false,
                ReasonCode = "event_emit.dispatched",
                Summary = $"已向事件总线发射自定义事件 `{emitType}`。"
            };
            var settlement = await PersistVerificationAndTransitionAsync(
                run, nodeSpec, lease, emitSnap,
                $"已发射自定义事件 `{emitType}`。",
                loopCount: 1, noProgress: 0, evidenceFingerprint: $"emit:{emitType}",
                l1Results: Array.Empty<PipelineL1CheckResult>(), outcome: emitOutcome, ct);
            if (settlement is not null)
                await ExecuteNodeHooksAsync(run, nodeSpec, settlement.NextNodeStatus == PipelineNodeLifecycleStatus.Completed
                    ? "onCompleted" : "onFailed", "system", ct);
            return true;
        }

        // 2.7 Jev 算子组件（classifier 分类器 / scorer 打分器 / judge 判断器）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Classifier, StringComparison.OrdinalIgnoreCase)
            || nodeSpec.Kind.Equals(PipelineNodeKinds.Scorer, StringComparison.OrdinalIgnoreCase)
            || nodeSpec.Kind.Equals(PipelineNodeKinds.Judge, StringComparison.OrdinalIgnoreCase))
        {
            var upstreamHandoffsForOp = CollectUpstreamHandoffs(run, candidate.NodeId);
            var opInput = PipelineNodePrompt.BuildOperatorInputText(run, upstreamHandoffsForOp);
            var evalRes = await _agentRunner.EvaluateOperatorNodeAsync(new PipelineOperatorEvalRequest
            {
                WorkspaceId = run.WorkspaceId,
                RunId = run.RunId,
                Node = nodeSpec,
                InputText = opInput,
                RunDefaultRouteKey = run.DefaultCheckerRouteKey ?? run.DefaultNodeRouteKey,
                GraphDefaultRouteKey = run.Definition?.DefaultCheckerRouteKey ?? run.Definition?.DefaultNodeRouteKey
            }, ct);
            var result = evalRes.FiredPort is null || evalRes.OutputJson is null ? ResolveOperator(nodeSpec, evalRes) : null;
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: evalRes.Succeeded && (evalRes.FiredPort is not null || result is not null),
                firedPort: evalRes.FiredPort ?? result?.FiredPort ?? "failed",
                summaryText: evalRes.Succeeded ? evalRes.SummaryMarkdown : $"[Jev 算子失败] {evalRes.Error}",
                reasonCode: evalRes.Succeeded ? (evalRes.Passed ? $"{nodeSpec.Kind}.passed" : $"{nodeSpec.Kind}.rejected") : $"{nodeSpec.Kind}.error",
                outputJson: evalRes.OutputJson ?? result?.Output.GetRawText(),
                ct);
        }

        // 2.8 计数器组件（counter）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Counter, StringComparison.OrdinalIgnoreCase))
        {
            var counterKey = nodeSpec.Config.TryGetValue("counterKey", out var ck) && !string.IsNullOrWhiteSpace(ck) ? ck.Trim() : nodeSpec.NodeId;
            var increment = nodeSpec.Config.TryGetValue("increment", out var incStr) && int.TryParse(incStr, out var inc) ? inc : 1;
            var maxCount = nodeSpec.Config.TryGetValue("maxCount", out var maxStr) && int.TryParse(maxStr, out var mc) ? mc : 3;
            var newVal = await IncrementRunCounterAsync(candidate, counterKey, increment, ct);
            var withinLimit = newVal <= maxCount;
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: true,
                firedPort: withinLimit ? "withinLimit" : "exceeded",
                summaryText: $"**计数器 `{counterKey}`**：当前值 `{newVal}` / 上限 `{maxCount}` → **{(withinLimit ? "未超限（继续）" : "已超限（走打回/跳出分支）")}**",
                reasonCode: withinLimit ? "counter.within_limit" : "counter.exceeded",
                outputJson: JsonSerializer.Serialize(new { counterKey, count = newVal, maxCount, remaining = Math.Max(0, maxCount - newVal), withinLimit }),
                ct);
        }

        // 2.9 条件分支器组件（condition）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Condition, StringComparison.OrdinalIgnoreCase))
        {
            var upstreamHandoffsForCond = CollectUpstreamHandoffs(run, candidate.NodeId);
            var (matched, detail) = await EvaluateConditionComponentAsync(run, nodeSpec, upstreamHandoffsForCond, ct);
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: true,
                firedPort: matched ? "true" : "false",
                summaryText: $"**条件判定**：{detail} → **{(matched ? "条件成立（通过）" : "条件不成立（走打回分支）")}**",
                reasonCode: matched ? "condition.matched" : "condition.unmatched",
                outputJson: JsonSerializer.Serialize(new { matched, expression = nodeSpec.Config.GetValueOrDefault("expression"), detail }),
                ct);
        }

        // 2.10 Python / C# 编译执行组件（codeExec）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.CodeExec, StringComparison.OrdinalIgnoreCase))
        {
            var upstreamHandoffsForCode = CollectUpstreamHandoffs(run, candidate.NodeId);
            var (ok, outputMd, outputJson) = await ExecuteCodeComponentAsync(run, nodeSpec, lease, upstreamHandoffsForCode, ct);
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: ok,
                firedPort: ok ? "completed" : "failed",
                summaryText: outputMd,
                reasonCode: ok ? "code_exec.exit_zero" : "code_exec.failed",
                outputJson: outputJson,
                ct);
        }

        // 2.11 WEB 请求组件（httpRequest）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.HttpRequest, StringComparison.OrdinalIgnoreCase))
        {
            var upstreamHandoffsForHttp = CollectUpstreamHandoffs(run, candidate.NodeId);
            var (ok, outputMd, outputJson) = await ExecuteHttpComponentAsync(run, nodeSpec, upstreamHandoffsForHttp, ct);
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: ok,
                firedPort: ok ? "completed" : "failed",
                summaryText: outputMd,
                reasonCode: ok ? "http_request.ok" : "http_request.failed",
                outputJson: outputJson,
                ct);
        }

        // 2.12 延迟等待组件（delay）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Delay, StringComparison.OrdinalIgnoreCase))
        {
            var delaySec = nodeSpec.Config.TryGetValue("delaySeconds", out var ds) && int.TryParse(ds, out var sec) ? Math.Clamp(sec, 1, 86400) : 5;
            if (!candidate.NextEligibleAtUtc.HasValue)
            {
                var snap = await _isolation.CaptureSnapshotAsync(lease, commitChanges: false, null, ct);
                var deferOutcome = new PipelineVerificationOutcome
                {
                    FinalDecision = PipelineVerificationDecision.Defer,
                    NextNodeStatus = PipelineNodeLifecycleStatus.Deferred,
                    ShouldContinueLoop = false,
                    DeferSeconds = delaySec,
                    ReasonCode = "delay.scheduled",
                    Summary = $"延迟等待组件已挂起，将在 {delaySec} 秒后自动恢复推进。"
                };
                await PersistVerificationAndTransitionAsync(
                    run, nodeSpec, lease, snap,
                    $"已安排延迟等待 {delaySec} 秒。",
                    loopCount: 1, noProgress: 0, evidenceFingerprint: $"delay:{delaySec}",
                    l1Results: Array.Empty<PipelineL1CheckResult>(), outcome: deferOutcome, ct);
                return true;
            }
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: true,
                firedPort: "completed",
                summaryText: $"延迟等待 {delaySec} 秒已到期，放行下游节点。",
                reasonCode: "delay.completed",
                outputJson: JsonSerializer.Serialize(new { delaySeconds = delaySec }),
                ct);
        }

        // 2.13 数据模板变换组件（transform）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Transform, StringComparison.OrdinalIgnoreCase))
        {
            var upstreamHandoffsForTx = CollectUpstreamHandoffs(run, candidate.NodeId);
            var upstreamText = PipelineNodePrompt.BuildOperatorInputText(run, upstreamHandoffsForTx);
            var tpl = nodeSpec.Config.TryGetValue("template", out var t) && !string.IsNullOrWhiteSpace(t) ? t : "{{upstream}}";
            var rendered = PipelineTemplateRenderer.Render(tpl, ExpressionContext(run, nodeSpec.NodeId, upstreamText));
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: true,
                firedPort: "completed",
                summaryText: rendered,
                reasonCode: "transform.completed",
                outputJson: JsonSerializer.Serialize(new { value = ParseJsonOrText(rendered) }),
                ct);
        }

        // 3. 拼装上游 Handoff 上下文 + 本节点任务目标 + 历史交互消息
        var upstreamHandoffs = CollectUpstreamHandoffs(run, candidate.NodeId);
        var promptSpec = nodeSpec with { Objective = PipelineTemplateRenderer.Render(nodeSpec.Objective, ExpressionContext(run, nodeSpec.NodeId, PipelineNodePrompt.BuildOperatorInputText(run, upstreamHandoffs))) };
        var basePrompt = PipelineNodePrompt.BuildNodeExecutionPrompt(run, promptSpec, upstreamHandoffs, lease);

        var loopCount = candidate.VerificationLoopCount;
        var noProgress = candidate.ConsecutiveNoProgressCount;
        var prevFingerprint = candidate.LastEvidenceFingerprint;
        string? loopFeedback = null;

        var maxLoops = Math.Clamp(nodeSpec.CompletionGate.MaxVerificationLoops, 1, PipelineCompletionGateEvaluator.MaxAllowedLoopsHardCap);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var freshRun = await GetRunAsync(runId, ct);
            if (freshRun is null || freshRun.Status == TaskPipelineRunStatus.Cancelled)
                return true;

            var freshNode = freshRun.Nodes.First(n => n.NodeId == candidate.NodeId);
            if (freshNode.Attempt != candidate.Attempt || freshNode.Status != PipelineNodeLifecycleStatus.Running)
                return false;
            if (freshRun.Status == TaskPipelineRunStatus.Paused)
            {
                await using var pauseDb = await _dbFactory.CreateDbContextAsync(ct);
                var pauseConn = await OpenAsync(pauseDb, ct);
                if (await ExecAsync(pauseConn, null, """
                    UPDATE pipeline_node_runs SET status=$paused WHERE run_id=$rid AND node_id=$nid
                        AND attempt=$attempt AND status=$running
                        AND EXISTS(SELECT 1 FROM pipeline_runs WHERE run_id=$rid AND status=$pausedRun);
                    """, ct, ("$rid",runId), ("$nid",candidate.NodeId), ("$attempt",candidate.Attempt),
                    ("$running",(int)PipelineNodeLifecycleStatus.Running), ("$paused",(int)PipelineNodeLifecycleStatus.Paused),
                    ("$pausedRun",(int)TaskPipelineRunStatus.Paused)) == 1) return true;
                continue;
            }
            loopCount++;

            var turnPrompt = string.IsNullOrWhiteSpace(loopFeedback)
                ? basePrompt
                : $"【完成门禁反馈 · 第 {loopCount} 轮】\n{loopFeedback}\n\n请基于以上反馈继续完成本节点目标。";

            PipelineNodeAgentTurnResult turnResult;
            if (string.Equals(nodeSpec.Kind, "tool", StringComparison.OrdinalIgnoreCase))
            {
                turnResult = await ExecuteBuiltinToolNodeAsync(freshRun, freshNode, nodeSpec, lease, upstreamHandoffs, ct);
            }
            else
            {
                // While the command is queued or executing, only its started, leased run is evidence.
                _executing[(runId, candidate.NodeId, candidate.Attempt)] = false;
                turnResult = await _agentRunner.RunNodeTurnAsync(new PipelineNodeAgentTurnRequest
                {
                    Causation = EventCausationContext.Current,
                    Attempt = freshNode.Attempt,
                    TaskId = run.TaskId,
                    ActorId = run.CreatedBy,
                    WorkspaceId = run.WorkspaceId,
                    RunId = run.RunId,
                    RootSessionId = run.RootSessionId,
                    SubSessionId = freshNode.SubSessionId ?? $"pipe-{run.RunId}-{nodeSpec.NodeId}",
                    Node = nodeSpec,
                    WorkingDirectoryPath = lease.WorkingDirectoryPath,
                    Prompt = turnPrompt,
                    ConversationHistory = freshNode.Messages,
                    LoopIndex = loopCount,
                    RunDefaultRouteKey = run.DefaultNodeRouteKey,
                    GraphDefaultRouteKey = run.Definition?.DefaultNodeRouteKey
                }, ct);
                _executing[(runId, candidate.NodeId, candidate.Attempt)] = true;
            }

            // 落盘子代理输出消息（失败时同时保留真实失败原因与子代理原始阻塞/诊断报告，不丢弃详情）
            var errorDetail = string.IsNullOrWhiteSpace(turnResult.Error) ? "未知错误" : turnResult.Error.Trim();
            var rawReply = turnResult.Reply?.Trim() ?? string.Empty;
            var replyText = turnResult.Succeeded
                ? rawReply
                : (!string.IsNullOrWhiteSpace(rawReply) && !string.Equals(rawReply, errorDetail, StringComparison.Ordinal)
                    ? $"[节点执行受阻] {errorDetail}\n\n{rawReply}"
                    : $"[节点执行错误] {errorDetail}");
            await RecordNodeTurnMessageAsync(runId, nodeSpec.NodeId, replyText, turnResult.Reasoning, turnResult.ToolCallsJson, ct);

            // 采集隔离目录快照
            var snapshot = await _isolation.CaptureSnapshotAsync(
                lease,
                commitChanges: string.Equals(nodeSpec.PermissionMode, "explicitWrite", StringComparison.OrdinalIgnoreCase),
                commitMessage: $"chore(pipeline): {nodeSpec.NodeId} loop {loopCount}",
                ct);
            lease = lease with { HeadCommitSha = snapshot.HeadCommitSha ?? lease.HeadCommitSha };

            // 运行 L1 确定性程序检查器
            var l1Results = await RunL1ChecksAsync(run, nodeSpec, lease, snapshot, ct, rawReply);

            // 运行 L2 语义检查器子代理 / 分类器
            // 若阶段子代理自身执行异常失败，直接透传明确的执行错误，不再徒耗 Checker 调用并产生误导性 checker_verdict_invalid。
            PipelineL2CheckerVerdict? l2Verdict = null;
            if (!turnResult.Succeeded)
            {
                var briefError = Truncate(errorDetail, 300);
                l2Verdict = new PipelineL2CheckerVerdict
                {
                    Decision = PipelineVerificationDecision.NeedHuman,
                    Confidence = 1.0,
                    ReasonCode = "agent_execution_failed",
                    Summary = $"阶段子代理执行受阻：{Truncate(errorDetail, 400)}",
                    QuestionForHuman = $"阶段子代理执行受阻：{briefError}。请查看对话详情并补充输入/指令后恢复重试，或一键交由主代理接管。",
                    ParseSucceeded = true
                };
            }
            else if (nodeSpec.CompletionGate.L2Checker.Enabled)
            {
                l2Verdict = await _agentRunner.EvaluateNodeTurnAsync(new PipelineCheckerRequest
                {
                    WorkspaceId = run.WorkspaceId,
                    RunId = run.RunId,
                    Node = nodeSpec,
                    SubAgentReply = replyText,
                    L1Results = l1Results,
                    IsolationSnapshot = snapshot,
                    LoopIndex = loopCount,
                    MaxLoops = maxLoops,
                    RunDefaultCheckerRouteKey = run.DefaultCheckerRouteKey ?? run.DefaultNodeRouteKey,
                    GraphDefaultCheckerRouteKey = run.Definition?.DefaultCheckerRouteKey ?? run.Definition?.DefaultNodeRouteKey
                }, ct);
            }

            // 调用纯策略组件裁决下一步状态
            var evidenceFingerprint = ComputeEvidenceFingerprint(snapshot.EvidenceFingerprint, l1Results, replyText);
            var outcome = PipelineCompletionGateEvaluator.Evaluate(new PipelineVerificationInput
            {
                LoopIndex = loopCount,
                ConsecutiveNoProgressCount = noProgress,
                PreviousEvidenceFingerprint = prevFingerprint,
                CurrentEvidenceFingerprint = evidenceFingerprint,
                BudgetExhausted = turnResult.BudgetExhausted,
                EmptySubAgentReply = string.IsNullOrWhiteSpace(turnResult.Reply),
                ExpectedL1Checks = nodeSpec.CompletionGate.L1Checks,
                L1Results = l1Results,
                L2Verdict = l2Verdict,
                Policy = new PipelineCompletionGatePolicy
                {
                    MaxVerificationLoops = nodeSpec.CompletionGate.MaxVerificationLoops,
                    NoProgressThreshold = nodeSpec.CompletionGate.NoProgressThreshold,
                    RequireL1Pass = nodeSpec.CompletionGate.RequireL1Pass,
                    RequireL2Checker = nodeSpec.CompletionGate.L2Checker.Enabled,
                    ApprovalGateMode = effectiveGate,
                    ExhaustionBehavior = nodeSpec.CompletionGate.ExhaustionBehavior
                }
            });

            noProgress = outcome.NextConsecutiveNoProgressCount;
            prevFingerprint = evidenceFingerprint;

            var settlement = await PersistVerificationAndTransitionAsync(
                run,
                nodeSpec,
                lease,
                snapshot,
                replyText,
                loopCount,
                noProgress,
                evidenceFingerprint,
                l1Results,
                outcome,
                ct, turn: turnResult);
            if (settlement is null) return false;
            outcome = settlement;

            if (!outcome.ShouldContinueLoop)
            {
                var lifecycle = outcome.NextNodeStatus switch
                {
                    PipelineNodeLifecycleStatus.Completed => "onCompleted",
                    PipelineNodeLifecycleStatus.Failed => "onFailed",
                    PipelineNodeLifecycleStatus.AwaitingHumanInput => "onNeedHuman",
                    _ => null
                };
                if (lifecycle is not null)
                    await ExecuteNodeHooksAsync(run, nodeSpec, lifecycle, "system", ct);
                return true;
            }

            loopFeedback = outcome.FeedbackToSubAgent ?? outcome.Summary;
        }
    }
}
