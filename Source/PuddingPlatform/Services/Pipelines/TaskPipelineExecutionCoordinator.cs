using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPipelinePolicy;
using PuddingPlatform.Services.Tasks;
using PuddingWorkspaceIsolation.Contracts;
using System.Text.Json;

namespace PuddingPlatform.Services.Pipelines;

/// <summary>串联节点领取、隔离、执行与结算。原子写入与条件更新由持久化层完成。</summary>
internal sealed class TaskPipelineExecutionCoordinator(TaskPipelineContext pipeline)
{
    internal async Task<bool> ExecuteNextReadyNodeAsync(string runId, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var flight = new TaskPipelineContext.Flight(runId, linked, new(TaskCreationOptions.RunContinuationsAsynchronously));
        pipeline.Flights.TryAdd(flight, 0);
        try { return await ExecuteNextAsync(runId, linked.Token); }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !ct.IsCancellationRequested) { return false; }
        finally
        {
            pipeline.Flights.TryRemove(flight, out _);
            flight.Done.TrySetResult();
        }
    }

    internal async Task<bool> ExecuteNextAsync(string runId, CancellationToken ct)
    {
        var run = await pipeline.Runs.GetRunAsync(runId, ct);
        if (run?.Definition is null || run.Status != TaskPipelineRunStatus.Active)
            return false;

        using var cause = EventCausationContext.Push(run.CorrelationId ?? run.RunId,
            run.TriggerEventId ?? run.RunId, run.TriggerDepth, run.GraphId);
        var candidate = await pipeline.DispatchStore.ClaimReadyNodeAsync(run, ct);
        if (candidate is null)
            return false;

        var nodeSpec = run.Definition.Nodes.First(n => n.NodeId == candidate.NodeId);
        WorkspaceIsolationLease? lease = null;
        try
        {
            lease = await pipeline.NodeLease.EnsureNodeLeaseAsync(run, candidate, nodeSpec, ct);
            if (!await pipeline.NodeLease.UpdateNodeRunningStateAsync(run, candidate, lease, ct)) return false;
            if (run.RevisionId == WorkflowLaunchWrites.RelayRevision && run.GraphId == PipelineDefinitionStore.SingleGraph) return true;
        }
        catch (GateIssue issue) when (issue.Message == "workflow_crew_busy")
        {
            if (lease != null && lease.LeaseId != candidate.LeaseId)
                await pipeline.Isolation.ReleaseAsync(lease, removeBranch: true, ct);
            await pipeline.DispatchStore.ReleaseClaimAsync(runId, candidate);
            return false;
        }
        catch (GateIssue issue) when (run.GraphId == PipelineDefinitionStore.SingleGraph && run.RevisionId == WorkflowLaunchWrites.RelayRevision)
        {
            await pipeline.Relay.FailRelayAsync(runId, candidate.NodeId, candidate.Attempt, issue.Message, null, ct);
            if (lease != null && lease.LeaseId != candidate.LeaseId)
                await pipeline.Isolation.ReleaseAsync(lease, removeBranch: false, ct);
            return true;
        }
        catch
        {
            await pipeline.DispatchStore.ReleaseClaimAsync(runId, candidate);
            throw;
        }
        try
        {
            pipeline.Executing[(runId, candidate.NodeId, candidate.Attempt)] = true;
            return await ExecuteClaimedNodeAsync(run, candidate, nodeSpec, lease, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var failure = new PipelineVerificationOutcome
            {
                FinalDecision = PipelineVerificationDecision.Abort, NextNodeStatus = PipelineNodeLifecycleStatus.Failed,
                ReasonCode = "component.execution_failed", Summary = ex.Message
            };
            var settled = await pipeline.VerificationWriter.PersistVerificationAndTransitionAsync(run, nodeSpec, lease, new WorkspaceIsolationSnapshot { LeaseId = lease.LeaseId, EffectiveMode = lease.EffectiveMode, EvidenceFingerprint = "error" },
                ex.Message, 1, 0, "error", [], failure, ct);
            if (settled is not null) await pipeline.VerificationWriter.ExecuteNodeHooksAsync(run, nodeSpec, "onFailed", "system", ct);
            return settled is not null;
        }
        finally
        {
            pipeline.Executing.TryRemove((runId, candidate.NodeId, candidate.Attempt), out _);
        }
    }

    internal async Task<bool> ExecuteClaimedNodeAsync(TaskPipelineRunRecord run, TaskPipelineNodeRunRecord candidate,
        PipelineNodeSpec nodeSpec, WorkspaceIsolationLease lease, CancellationToken ct)
    {
        var runId = run.RunId;
        var effectiveGate = candidate.ApprovalGateMode;
        if (run.GraphId == PipelineDefinitionStore.SingleGraph) return await pipeline.SingleTaskExecution.ExecuteSingleAsync(run, candidate, lease, ct);
        if (candidate.LastVerificationReason != "workflow.waiting")
            await pipeline.VerificationWriter.ExecuteNodeHooksAsync(run, nodeSpec, "onEnter", "system", ct);

        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Workflow, StringComparison.OrdinalIgnoreCase))
            return await pipeline.Children.ExecuteWorkflowCallAsync(run, candidate, nodeSpec, lease, ct);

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
            var gateSnap = await pipeline.Isolation.CaptureSnapshotAsync(lease, commitChanges: false, null, ct);
            await pipeline.VerificationWriter.PersistVerificationAndTransitionAsync(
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
            await pipeline.TriggerDispatcher.DispatchStartAsync(run, new PipelineTriggerEventEnvelope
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
            var emitSnap = await pipeline.Isolation.CaptureSnapshotAsync(lease, commitChanges: false, null, ct);
            var emitOutcome = new PipelineVerificationOutcome
            {
                FinalDecision = PipelineVerificationDecision.Handoff,
                NextNodeStatus = PipelineNodeLifecycleStatus.Completed,
                ShouldContinueLoop = false,
                ReasonCode = "event_emit.dispatched",
                Summary = $"已向事件总线发射自定义事件 `{emitType}`。"
            };
            var settlement = await pipeline.VerificationWriter.PersistVerificationAndTransitionAsync(
                run, nodeSpec, lease, emitSnap,
                $"已发射自定义事件 `{emitType}`。",
                loopCount: 1, noProgress: 0, evidenceFingerprint: $"emit:{emitType}",
                l1Results: Array.Empty<PipelineL1CheckResult>(), outcome: emitOutcome, ct);
            if (settlement is not null)
                await pipeline.VerificationWriter.ExecuteNodeHooksAsync(run, nodeSpec, settlement.NextNodeStatus == PipelineNodeLifecycleStatus.Completed
                    ? "onCompleted" : "onFailed", "system", ct);
            return true;
        }

        // 2.7 Jev 算子组件（classifier 分类器 / scorer 打分器 / judge 判断器）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Classifier, StringComparison.OrdinalIgnoreCase)
            || nodeSpec.Kind.Equals(PipelineNodeKinds.Scorer, StringComparison.OrdinalIgnoreCase)
            || nodeSpec.Kind.Equals(PipelineNodeKinds.Judge, StringComparison.OrdinalIgnoreCase))
        {
            var upstreamHandoffsForOp = ChildPipelineStore.CollectUpstreamHandoffs(run, candidate.NodeId);
            var opInput = PipelineNodePrompt.BuildOperatorInputText(run, upstreamHandoffsForOp);
            var evalRes = await pipeline.AgentRunner.EvaluateOperatorNodeAsync(new PipelineOperatorEvalRequest
            {
                WorkspaceId = run.WorkspaceId,
                RunId = run.RunId,
                Node = nodeSpec,
                InputText = opInput,
                RunDefaultRouteKey = run.DefaultCheckerRouteKey ?? run.DefaultNodeRouteKey,
                GraphDefaultRouteKey = run.Definition?.DefaultCheckerRouteKey ?? run.Definition?.DefaultNodeRouteKey
            }, ct);
            var result = evalRes.FiredPort is null || evalRes.OutputJson is null ? PipelineOutputs.ResolveOperator(nodeSpec, evalRes) : null;
            return await pipeline.Components.CompleteDeterministicOrBranchComponentAsync(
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
            var newVal = await pipeline.DispatchStore.IncrementRunCounterAsync(candidate, counterKey, increment, ct);
            var withinLimit = newVal <= maxCount;
            return await pipeline.Components.CompleteDeterministicOrBranchComponentAsync(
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
            var upstreamHandoffsForCond = ChildPipelineStore.CollectUpstreamHandoffs(run, candidate.NodeId);
            var (matched, detail) = await pipeline.Components.EvaluateConditionComponentAsync(run, nodeSpec, upstreamHandoffsForCond, ct);
            return await pipeline.Components.CompleteDeterministicOrBranchComponentAsync(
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
            var upstreamHandoffsForCode = ChildPipelineStore.CollectUpstreamHandoffs(run, candidate.NodeId);
            var (ok, outputMd, outputJson) = await pipeline.Components.ExecuteCodeComponentAsync(run, nodeSpec, lease, upstreamHandoffsForCode, ct);
            return await pipeline.Components.CompleteDeterministicOrBranchComponentAsync(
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
            var upstreamHandoffsForHttp = ChildPipelineStore.CollectUpstreamHandoffs(run, candidate.NodeId);
            var (ok, outputMd, outputJson) = await PipelineComponents.ExecuteHttpComponentAsync(run, nodeSpec, upstreamHandoffsForHttp, ct);
            return await pipeline.Components.CompleteDeterministicOrBranchComponentAsync(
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
                var snap = await pipeline.Isolation.CaptureSnapshotAsync(lease, commitChanges: false, null, ct);
                var deferOutcome = new PipelineVerificationOutcome
                {
                    FinalDecision = PipelineVerificationDecision.Defer,
                    NextNodeStatus = PipelineNodeLifecycleStatus.Deferred,
                    ShouldContinueLoop = false,
                    DeferSeconds = delaySec,
                    ReasonCode = "delay.scheduled",
                    Summary = $"延迟等待组件已挂起，将在 {delaySec} 秒后自动恢复推进。"
                };
                await pipeline.VerificationWriter.PersistVerificationAndTransitionAsync(
                    run, nodeSpec, lease, snap,
                    $"已安排延迟等待 {delaySec} 秒。",
                    loopCount: 1, noProgress: 0, evidenceFingerprint: $"delay:{delaySec}",
                    l1Results: Array.Empty<PipelineL1CheckResult>(), outcome: deferOutcome, ct);
                return true;
            }
            return await pipeline.Components.CompleteDeterministicOrBranchComponentAsync(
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
            var upstreamHandoffsForTx = ChildPipelineStore.CollectUpstreamHandoffs(run, candidate.NodeId);
            var upstreamText = PipelineNodePrompt.BuildOperatorInputText(run, upstreamHandoffsForTx);
            var tpl = nodeSpec.Config.TryGetValue("template", out var t) && !string.IsNullOrWhiteSpace(t) ? t : "{{upstream}}";
            var rendered = PipelineTemplateRenderer.Render(tpl, ChildPipelineStore.ExpressionContext(run, nodeSpec.NodeId, upstreamText));
            return await pipeline.Components.CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: true,
                firedPort: "completed",
                summaryText: rendered,
                reasonCode: "transform.completed",
                outputJson: JsonSerializer.Serialize(new { value = ChildPipelineStore.ParseJsonOrText(rendered) }),
                ct);
        }

        // 3. 拼装上游 Handoff 上下文 + 本节点任务目标 + 历史交互消息
        var upstreamHandoffs = ChildPipelineStore.CollectUpstreamHandoffs(run, candidate.NodeId);
        var promptSpec = nodeSpec with { Objective = PipelineTemplateRenderer.Render(nodeSpec.Objective, ChildPipelineStore.ExpressionContext(run, nodeSpec.NodeId, PipelineNodePrompt.BuildOperatorInputText(run, upstreamHandoffs))) };
        var basePrompt = PipelineNodePrompt.BuildNodeExecutionPrompt(run, promptSpec, upstreamHandoffs, lease);
        if (run.TaskId != null || CollaborationPlaybooks.Contains(run.GraphId))
        {
            await using var contextDb = await pipeline.DbFactory.CreateDbContextAsync(ct);
            var hub = await ProjectContextHub.OpenAsync(contextDb, pipeline.DataPaths, run.WorkspaceId, ct);
            basePrompt = await hub.AssembleAsync(contextDb, run.TaskId, ct, includeBody: true) + basePrompt;
        }

        var loopCount = candidate.VerificationLoopCount;
        var noProgress = candidate.ConsecutiveNoProgressCount;
        var prevFingerprint = candidate.LastEvidenceFingerprint;
        string? loopFeedback = null;

        var maxLoops = Math.Clamp(nodeSpec.CompletionGate.MaxVerificationLoops, 1, PipelineCompletionGateEvaluator.MaxAllowedLoopsHardCap);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var freshRun = await pipeline.Runs.GetRunAsync(runId, ct);
            if (freshRun is null || freshRun.Status == TaskPipelineRunStatus.Cancelled)
                return true;

            var freshNode = freshRun.Nodes.First(n => n.NodeId == candidate.NodeId);
            if (freshNode.Attempt != candidate.Attempt || freshNode.Status != PipelineNodeLifecycleStatus.Running)
                return false;
            if (freshRun.Status == TaskPipelineRunStatus.Paused)
            {
                if (await pipeline.DispatchStore.TryPauseNodeAsync(runId, candidate, ct)) return true;
                continue;
            }
            loopCount++;

            var turnPrompt = string.IsNullOrWhiteSpace(loopFeedback)
                ? basePrompt
                : $"【完成门禁反馈 · 第 {loopCount} 轮】\n{loopFeedback}\n\n请基于以上反馈继续完成本节点目标。";

            PipelineNodeAgentTurnResult turnResult;
            if (string.Equals(nodeSpec.Kind, "tool", StringComparison.OrdinalIgnoreCase))
            {
                turnResult = await pipeline.NodeLease.ExecuteBuiltinToolNodeAsync(freshRun, freshNode, nodeSpec, lease, upstreamHandoffs, ct);
            }
            else
            {
                // While the command is queued or executing, only its started, leased run is evidence.
                pipeline.Executing[(runId, candidate.NodeId, candidate.Attempt)] = false;
                turnResult = await pipeline.AgentRunner.RunNodeTurnAsync(new PipelineNodeAgentTurnRequest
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
                pipeline.Executing[(runId, candidate.NodeId, candidate.Attempt)] = true;
                if (run.GraphId == CollaborationPlaybooks.Review && nodeSpec.NodeId == "verify" && turnResult.Succeeded)
                {
                    // These are spawned subagents. Compare actual runtime identities, not requested role labels.
                    var author = freshRun.Nodes.Single(n => n.NodeId == "implement");
                    if (string.IsNullOrWhiteSpace(author.ActualSubSessionId) ||
                        string.IsNullOrWhiteSpace(turnResult.ActualSubSessionId) ||
                        author.ActualSubSessionId == turnResult.ActualSubSessionId ||
                        (author.ActiveSubAgentRunId != null && author.ActiveSubAgentRunId == turnResult.SubAgentRunId))
                        turnResult = turnResult with { Succeeded = false, Error = "无法确认验收方独立于实施方，请更换验收智能体后重试。" };
                }
            }

            // 落盘子代理输出消息（失败时同时保留真实失败原因与子代理原始阻塞/诊断报告，不丢弃详情）
            var errorDetail = string.IsNullOrWhiteSpace(turnResult.Error) ? "未知错误" : turnResult.Error.Trim();
            var rawReply = turnResult.Reply?.Trim() ?? string.Empty;
            var replyText = turnResult.Succeeded
                ? rawReply
                : (!string.IsNullOrWhiteSpace(rawReply) && !string.Equals(rawReply, errorDetail, StringComparison.Ordinal)
                    ? $"[节点执行受阻] {errorDetail}\n\n{rawReply}"
                    : $"[节点执行错误] {errorDetail}");
            await pipeline.DispatchStore.RecordNodeTurnMessageAsync(runId, nodeSpec.NodeId, replyText, turnResult.Reasoning, turnResult.ToolCallsJson, ct);

            // 采集隔离目录快照
            var snapshot = await pipeline.Isolation.CaptureSnapshotAsync(
                lease,
                commitChanges: string.Equals(nodeSpec.PermissionMode, "explicitWrite", StringComparison.OrdinalIgnoreCase),
                commitMessage: $"chore(pipeline): {nodeSpec.NodeId} loop {loopCount}",
                ct);
            lease = lease with { HeadCommitSha = snapshot.HeadCommitSha ?? lease.HeadCommitSha };

            // 运行 L1 确定性程序检查器
            var l1Results = await pipeline.Checks.RunL1ChecksAsync(run, nodeSpec, lease, snapshot, ct, rawReply);

            // 运行 L2 语义检查器子代理 / 分类器
            // 若阶段子代理自身执行异常失败，直接透传明确的执行错误，不再徒耗 Checker 调用并产生误导性 checker_verdict_invalid。
            PipelineL2CheckerVerdict? l2Verdict = null;
            if (!turnResult.Succeeded)
            {
                var briefError = PipelineLifecycle.Truncate(errorDetail, 300);
                l2Verdict = new PipelineL2CheckerVerdict
                {
                    Decision = PipelineVerificationDecision.NeedHuman,
                    Confidence = 1.0,
                    ReasonCode = "agent_execution_failed",
                    Summary = $"阶段子代理执行受阻：{PipelineLifecycle.Truncate(errorDetail, 400)}",
                    QuestionForHuman = $"阶段子代理执行受阻：{briefError}。请查看对话详情并补充输入/指令后恢复重试，或一键交由主代理接管。",
                    ParseSucceeded = true
                };
            }
            else if (nodeSpec.CompletionGate.L2Checker.Enabled)
            {
                l2Verdict = await pipeline.AgentRunner.EvaluateNodeTurnAsync(new PipelineCheckerRequest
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
            var evidenceFingerprint = PipelineVerificationWriter.ComputeEvidenceFingerprint(snapshot.EvidenceFingerprint, l1Results, replyText);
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

            var settlement = await pipeline.VerificationWriter.PersistVerificationAndTransitionAsync(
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
                    await pipeline.VerificationWriter.ExecuteNodeHooksAsync(run, nodeSpec, lifecycle, "system", ct);
                return true;
            }

            loopFeedback = outcome.FeedbackToSubAgent ?? outcome.Summary;
        }
    }
}
