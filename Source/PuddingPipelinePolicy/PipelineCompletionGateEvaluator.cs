using PuddingPipelinePolicy.Contracts;

namespace PuddingPipelinePolicy;

/// <summary>
/// 任务流水线完成门禁、审批流转与回滚影响面的纯策略引擎（ADR-100 D5/D6/D9）。
/// 无 IO、无模型调用、无状态写操作，输入冻结快照即产出确定性裁决。
/// </summary>
public static class PipelineCompletionGateEvaluator
{
    public const int MinDeferSeconds = 30;
    public const int MaxDeferSeconds = 3600;
    public const int DefaultDeferSeconds = 300;
    public const int MaxAllowedLoopsHardCap = 32;

    /// <summary>判定节点就绪后应进入启动审批态还是直接可被认领执行。</summary>
    public static PipelineNodeLifecycleStatus ResolveInitialDispatchStatus(PipelineApprovalGateMode gateMode)
        => gateMode is PipelineApprovalGateMode.ApproveBeforeStart or PipelineApprovalGateMode.ApproveBoth
            ? PipelineNodeLifecycleStatus.AwaitingStartApproval
            : PipelineNodeLifecycleStatus.Ready;

    /// <summary>判定节点通过完成门禁后应进入交接审批态还是直接完成。</summary>
    public static PipelineNodeLifecycleStatus ResolveHandoffStatus(PipelineApprovalGateMode gateMode)
        => gateMode is PipelineApprovalGateMode.ApproveBeforeHandoff or PipelineApprovalGateMode.ApproveBoth
            ? PipelineNodeLifecycleStatus.AwaitingHandoffApproval
            : PipelineNodeLifecycleStatus.Completed;

    /// <summary>
    /// 评估一轮子代理执行结束后的 L1/L2 证据，产出确定性下一步状态。
    /// 强制不变量：
    /// 1. 预算耗尽严禁 Handoff/Continue；
    /// 2. 必填 L1 未通过严禁放行 Handoff；
    /// 3. RequireL2Checker 且未解析/缺失时一律 fail-closed 转 NeedHuman；
    /// 4. L2 判 NeedHuman（例如子代理提问）固定转 AwaitingHumanInput，绝不判完成；
    /// 5. Continue 受 MaxVerificationLoops 与 NoProgressThreshold 双重有界熔断。
    /// </summary>
    public static PipelineVerificationOutcome Evaluate(PipelineVerificationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var policy = input.Policy ?? new PipelineCompletionGatePolicy();
        var maxLoops = Math.Clamp(policy.MaxVerificationLoops, 1, MaxAllowedLoopsHardCap);
        var noProgressThreshold = Math.Clamp(policy.NoProgressThreshold, 1, MaxAllowedLoopsHardCap);
        var loopIndex = Math.Max(1, input.LoopIndex);

        var nextNoProgress = ComputeNextNoProgressCount(input, loopIndex);

        // 1. 预算耗尽硬栅栏
        if (input.BudgetExhausted)
        {
            return BuildExhaustedOutcome(
                policy.ExhaustionBehavior,
                nextNoProgress,
                "verification_budget_exhausted",
                "节点执行预算已耗尽，停止自动循环。",
                wasDowngraded: true);
        }

        // 2. 校验必填 L1 确定性检查
        var failedRequiredL1 = input.L1Results
            .Where(check => check.Required && !check.Passed)
            .ToArray();
        var l1Failed = policy.RequireL1Pass && failedRequiredL1.Length > 0;

        // 3. 解析 L2 语义检查器裁决（fail-closed）
        PipelineVerificationDecision rawDecision;
        string rawReason;
        string rawSummary;
        string? rawFeedback = null;
        string? rawQuestion = null;
        int? rawDeferSeconds = null;
        var downgraded = false;

        if (policy.RequireL2Checker)
        {
            if (input.L2Verdict is null || !input.L2Verdict.ParseSucceeded)
            {
                return new PipelineVerificationOutcome
                {
                    FinalDecision = PipelineVerificationDecision.NeedHuman,
                    NextNodeStatus = PipelineNodeLifecycleStatus.AwaitingHumanInput,
                    ShouldContinueLoop = false,
                    NextConsecutiveNoProgressCount = nextNoProgress,
                    ReasonCode = "checker_verdict_invalid",
                    Summary = "语义检查器未返回有效结构化裁决，按 fail-closed 原则暂停等待人工确认。",
                    QuestionForHuman = "自动检查器未能判定当前节点是否完成，请审阅子代理输出后决定继续或放行。",
                    WasDowngraded = true
                };
            }

            rawDecision = input.L2Verdict.Decision;
            rawReason = string.IsNullOrWhiteSpace(input.L2Verdict.ReasonCode)
                ? $"checker_{rawDecision.ToString().ToLowerInvariant()}"
                : input.L2Verdict.ReasonCode.Trim();
            rawSummary = input.L2Verdict.Summary;
            rawFeedback = input.L2Verdict.FeedbackToSubAgent;
            rawQuestion = input.L2Verdict.QuestionForHuman;
            rawDeferSeconds = input.L2Verdict.DeferSeconds;
        }
        else
        {
            // 关闭 L2 时仍拒绝空回复直接放行
            if (input.EmptySubAgentReply && !l1Failed)
            {
                return new PipelineVerificationOutcome
                {
                    FinalDecision = PipelineVerificationDecision.NeedHuman,
                    NextNodeStatus = PipelineNodeLifecycleStatus.AwaitingHumanInput,
                    ShouldContinueLoop = false,
                    NextConsecutiveNoProgressCount = nextNoProgress,
                    ReasonCode = "subagent_empty_reply",
                    Summary = "子代理未产生有效输出，暂停等待人工确认。",
                    QuestionForHuman = "节点子代理本轮输出为空，请检查会话并补充指示。",
                    WasDowngraded = true
                };
            }

            rawDecision = l1Failed
                ? PipelineVerificationDecision.Continue
                : PipelineVerificationDecision.Handoff;
            rawReason = l1Failed ? "l1_required_checks_failed" : "l1_checks_passed";
            rawSummary = l1Failed
                ? BuildL1FailureFeedback(failedRequiredL1)
                : "全部必填确定性检查已通过。";
        }

        // 4. L1 强约束：任一必填 L1 失败时，绝不允许 Handoff 放行
        if (l1Failed && rawDecision == PipelineVerificationDecision.Handoff)
        {
            rawDecision = PipelineVerificationDecision.Continue;
            rawReason = "l1_required_checks_failed";
            rawSummary = BuildL1FailureFeedback(failedRequiredL1);
            rawFeedback = BuildL1FailureFeedback(failedRequiredL1);
            downgraded = true;
        }

        // 5. 按最终裁决映射节点状态与熔断规则
        switch (rawDecision)
        {
            case PipelineVerificationDecision.NeedHuman:
                return new PipelineVerificationOutcome
                {
                    FinalDecision = PipelineVerificationDecision.NeedHuman,
                    NextNodeStatus = PipelineNodeLifecycleStatus.AwaitingHumanInput,
                    ShouldContinueLoop = false,
                    NextConsecutiveNoProgressCount = nextNoProgress,
                    ReasonCode = rawReason,
                    Summary = string.IsNullOrWhiteSpace(rawSummary)
                        ? "当前节点需要人工介入或回复子代理提问。"
                        : rawSummary,
                    QuestionForHuman = string.IsNullOrWhiteSpace(rawQuestion) ? rawSummary : rawQuestion,
                    WasDowngraded = downgraded
                };

            case PipelineVerificationDecision.Defer:
                return new PipelineVerificationOutcome
                {
                    FinalDecision = PipelineVerificationDecision.Defer,
                    NextNodeStatus = PipelineNodeLifecycleStatus.Deferred,
                    ShouldContinueLoop = false,
                    NextConsecutiveNoProgressCount = nextNoProgress,
                    ReasonCode = rawReason,
                    Summary = string.IsNullOrWhiteSpace(rawSummary) ? "节点已延迟等待重试。" : rawSummary,
                    DeferSeconds = Math.Clamp(rawDeferSeconds ?? DefaultDeferSeconds, MinDeferSeconds, MaxDeferSeconds),
                    WasDowngraded = downgraded
                };

            case PipelineVerificationDecision.Abort:
                return new PipelineVerificationOutcome
                {
                    FinalDecision = PipelineVerificationDecision.Abort,
                    NextNodeStatus = PipelineNodeLifecycleStatus.Failed,
                    ShouldContinueLoop = false,
                    NextConsecutiveNoProgressCount = nextNoProgress,
                    ReasonCode = rawReason,
                    Summary = string.IsNullOrWhiteSpace(rawSummary) ? "检查器判定当前节点不可恢复失败。" : rawSummary,
                    WasDowngraded = downgraded
                };

            case PipelineVerificationDecision.Continue:
                if (loopIndex >= maxLoops)
                {
                    return BuildExhaustedOutcome(
                        policy.ExhaustionBehavior,
                        nextNoProgress,
                        "verification_loop_limit_reached",
                        $"已达到最大验证循环上限（{loopIndex}/{maxLoops}）：{rawSummary}",
                        wasDowngraded: true);
                }

                if (nextNoProgress >= noProgressThreshold)
                {
                    return BuildExhaustedOutcome(
                        PipelineExhaustionBehavior.AwaitHuman,
                        nextNoProgress,
                        "verification_no_progress_breaker",
                        $"连续 {nextNoProgress} 轮未观察到新进展（证据指纹未变化），触发无进展熔断：{rawSummary}",
                        wasDowngraded: true);
                }

                return new PipelineVerificationOutcome
                {
                    FinalDecision = PipelineVerificationDecision.Continue,
                    NextNodeStatus = PipelineNodeLifecycleStatus.Running,
                    ShouldContinueLoop = true,
                    NextConsecutiveNoProgressCount = nextNoProgress,
                    ReasonCode = rawReason,
                    Summary = string.IsNullOrWhiteSpace(rawSummary) ? "节点尚未满足完成条件，继续下一轮执行。" : rawSummary,
                    FeedbackToSubAgent = string.IsNullOrWhiteSpace(rawFeedback) ? rawSummary : rawFeedback,
                    WasDowngraded = downgraded
                };

            case PipelineVerificationDecision.Handoff:
            default:
                return new PipelineVerificationOutcome
                {
                    FinalDecision = PipelineVerificationDecision.Handoff,
                    NextNodeStatus = ResolveHandoffStatus(policy.ApprovalGateMode),
                    ShouldContinueLoop = false,
                    NextConsecutiveNoProgressCount = 0,
                    ReasonCode = rawReason,
                    Summary = string.IsNullOrWhiteSpace(rawSummary) ? "完成门禁校验通过，准备交接。" : rawSummary,
                    WasDowngraded = downgraded
                };
        }
    }

    /// <summary>
    /// 计算撤回到目标上游节点时的确定性影响集（目标节点 + 全部可达下游节点）。
    /// </summary>
    public static PipelineRollbackPlan ComputeRollbackPlan(
        IReadOnlyCollection<string> allNodeIds,
        IReadOnlyCollection<PipelineEdgeRef> edges,
        string targetNodeId)
    {
        ArgumentNullException.ThrowIfNull(allNodeIds);
        ArgumentNullException.ThrowIfNull(edges);
        if (string.IsNullOrWhiteSpace(targetNodeId))
            throw new ArgumentException("Target node id is required.", nameof(targetNodeId));

        var known = new HashSet<string>(allNodeIds, StringComparer.Ordinal);
        if (!known.Contains(targetNodeId))
            throw new KeyNotFoundException($"Node '{targetNodeId}' does not exist in the pipeline graph.");

        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var edge in edges)
        {
            if (!known.Contains(edge.FromNodeId) || !known.Contains(edge.ToNodeId))
                continue;
            if (!adjacency.TryGetValue(edge.FromNodeId, out var list))
            {
                list = new List<string>();
                adjacency[edge.FromNodeId] = list;
            }
            list.Add(edge.ToNodeId);
        }

        var resetOrder = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { targetNodeId };
        var queue = new Queue<string>();
        queue.Enqueue(targetNodeId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            resetOrder.Add(current);
            if (!adjacency.TryGetValue(current, out var nextNodes))
                continue;
            foreach (var next in nextNodes)
            {
                if (visited.Add(next))
                    queue.Enqueue(next);
            }
        }

        var preserved = allNodeIds
            .Where(id => !visited.Contains(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return new PipelineRollbackPlan
        {
            TargetNodeId = targetNodeId,
            ResetNodeIds = resetOrder,
            PreservedNodeIds = preserved
        };
    }

    private static int ComputeNextNoProgressCount(PipelineVerificationInput input, int loopIndex)
    {
        if (loopIndex <= 1)
            return 0;

        if (!string.IsNullOrWhiteSpace(input.PreviousEvidenceFingerprint)
            && !string.IsNullOrWhiteSpace(input.CurrentEvidenceFingerprint)
            && string.Equals(input.PreviousEvidenceFingerprint, input.CurrentEvidenceFingerprint, StringComparison.Ordinal))
        {
            return Math.Max(0, input.ConsecutiveNoProgressCount) + 1;
        }

        return 0;
    }

    private static PipelineVerificationOutcome BuildExhaustedOutcome(
        PipelineExhaustionBehavior behavior,
        int nextNoProgress,
        string reasonCode,
        string summary,
        bool wasDowngraded)
    {
        if (behavior == PipelineExhaustionBehavior.AwaitHuman)
        {
            return new PipelineVerificationOutcome
            {
                FinalDecision = PipelineVerificationDecision.NeedHuman,
                NextNodeStatus = PipelineNodeLifecycleStatus.AwaitingHumanInput,
                ShouldContinueLoop = false,
                NextConsecutiveNoProgressCount = nextNoProgress,
                ReasonCode = reasonCode,
                Summary = summary,
                QuestionForHuman = summary,
                WasDowngraded = wasDowngraded
            };
        }

        return new PipelineVerificationOutcome
        {
            FinalDecision = PipelineVerificationDecision.Abort,
            NextNodeStatus = PipelineNodeLifecycleStatus.Failed,
            ShouldContinueLoop = false,
            NextConsecutiveNoProgressCount = nextNoProgress,
            ReasonCode = reasonCode,
            Summary = summary,
            WasDowngraded = wasDowngraded
        };
    }

    private static string BuildL1FailureFeedback(PipelineL1CheckResult[] failedChecks)
    {
        var parts = failedChecks.Select(c =>
            string.IsNullOrWhiteSpace(c.Summary)
                ? $"[{c.CheckId}] 未通过（exit={c.ExitCode?.ToString() ?? "n/a"}）"
                : $"[{c.CheckId}] {c.Summary}");
        return "以下必填确定性检查未通过，请修复后重试：" + string.Join("；", parts);
    }
}
