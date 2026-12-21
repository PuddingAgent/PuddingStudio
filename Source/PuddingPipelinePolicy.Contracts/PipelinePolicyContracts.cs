namespace PuddingPipelinePolicy.Contracts;

/// <summary>节点级审批门控策略（ADR-100 D5）。</summary>
public enum PipelineApprovalGateMode
{
    /// <summary>自动执行并在验证通过后自动交付下游。</summary>
    Auto = 0,
    /// <summary>节点启动前需人工确认。</summary>
    ApproveBeforeStart = 1,
    /// <summary>节点通过完成门禁后、交付下游前需人工审批。</summary>
    ApproveBeforeHandoff = 2,
    /// <summary>启动前与交接前均需审批。</summary>
    ApproveBoth = 3
}

/// <summary>流水线节点完整生命周期态（ADR-100 §4.1）。</summary>
public enum PipelineNodeLifecycleStatus
{
    Pending = 0,
    Ready = 1,
    AwaitingStartApproval = 2,
    Claimed = 3,
    Running = 4,
    Paused = 5,
    Verifying = 6,
    AwaitingHumanInput = 7,
    Deferred = 8,
    AwaitingHandoffApproval = 9,
    Completed = 10,
    Failed = 11,
    Skipped = 12,
    Cancelled = 13,
    RolledBack = 14
}

/// <summary>L2 语义检查器（Checker/分类器）允许输出的五态受控裁决（ADR-100 D6）。</summary>
public enum PipelineVerificationDecision
{
    /// <summary>目标与证据充分，允许进入审批或交付下游。</summary>
    Handoff = 0,
    /// <summary>尚未完成但可自主推进，携带反馈进入下一轮有界循环。</summary>
    Continue = 1,
    /// <summary>子代理发问、遇歧义或需人工干预，暂停等待用户对话，绝不判完成。</summary>
    NeedHuman = 2,
    /// <summary>外部依赖暂不可用，延迟重试。</summary>
    Defer = 3,
    /// <summary>不可恢复失败或越界，终止节点。</summary>
    Abort = 4
}

/// <summary>达到循环上限或预算耗尽时的兜底行为。</summary>
public enum PipelineExhaustionBehavior
{
    Abort = 0,
    AwaitHuman = 1
}

/// <summary>L1 确定性程序检查器类型。</summary>
public enum PipelineL1CheckKind
{
    CommandExitZero = 0,
    GitDiffNonEmpty = 1,
    GitCleanWorktree = 2,
    RequiredArtifactsExist = 3,
    JsonSchemaMatch = 4
}

/// <summary>来自节点定义的预期检查，独立于本轮实际报告。</summary>
public record PipelineL1CheckRequirement
{
    public required string CheckId { get; init; }
    public PipelineL1CheckKind Kind { get; init; }
    public bool Required { get; init; } = true;
    public string? Command { get; init; }
    public IReadOnlyList<string> RequiredPaths { get; init; } = [];
    /// <summary>测试命令在隔离目录内生成的 TRX 相对路径。</summary>
    public string? TrxPath { get; init; }
    /// <summary>按 TRX 的 testName 精确匹配，所有同名结果均须通过。</summary>
    public IReadOnlyList<string> RequiredTests { get; init; } = [];
    /// <summary>实测要求。未设置时不要求设备证据。</summary>
    public string? RequiredEvidence { get; init; }
}

public static class PipelineEvidenceSource
{
    public const string RealDevice = "real_device";
    public const string Synthetic = "synthetic";
    public const string Pending = "pending";
}

/// <summary>仅保留已核实的目标名称，避免将整个测试套件传给 L2。</summary>
public sealed record PipelineTrxEvidence(int Executed, int Passed, int Failed, int Skipped, IReadOnlyList<string> PassedTargets);

/// <summary>单条 L1 确定性检查结果（只读证据，不可由执行子代理伪造）。</summary>
public sealed record PipelineL1CheckResult
{
    public required string CheckId { get; init; }
    public PipelineL1CheckKind Kind { get; init; }
    public bool Required { get; init; } = true;
    public bool Passed { get; init; }
    public int? ExitCode { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string? EvidenceFingerprint { get; init; }
    public string? EvidenceSource { get; init; }
    public string? DeviceRunId { get; init; }
    public PipelineTrxEvidence? Trx { get; init; }
}

/// <summary>L2 检查器子代理/分类器产出的结构化裁决。</summary>
public sealed record PipelineL2CheckerVerdict
{
    public PipelineVerificationDecision Decision { get; init; } = PipelineVerificationDecision.NeedHuman;
    public double Confidence { get; init; }
    public string ReasonCode { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public string? FeedbackToSubAgent { get; init; }
    public string? QuestionForHuman { get; init; }
    public int? DeferSeconds { get; init; }
    /// <summary>分类器响应是否严格通过结构化解析；false 一律 fail-closed 不得放行 Handoff。</summary>
    public bool ParseSucceeded { get; init; } = true;
}

/// <summary>节点完成门禁与有限循环配置。</summary>
public sealed record PipelineCompletionGatePolicy
{
    public int MaxVerificationLoops { get; init; } = 3;
    public int NoProgressThreshold { get; init; } = 2;
    public bool RequireL1Pass { get; init; } = true;
    public bool RequireL2Checker { get; init; } = true;
    public PipelineApprovalGateMode ApprovalGateMode { get; init; } = PipelineApprovalGateMode.Auto;
    public PipelineExhaustionBehavior ExhaustionBehavior { get; init; } = PipelineExhaustionBehavior.AwaitHuman;
}

/// <summary>提交给纯策略评估器的单轮验证冻结快照。</summary>
public sealed record PipelineVerificationInput
{
    /// <summary>当前是第几轮验证（从 1 开始）。</summary>
    public int LoopIndex { get; init; } = 1;
    public int ConsecutiveNoProgressCount { get; init; }
    public string? PreviousEvidenceFingerprint { get; init; }
    public string? CurrentEvidenceFingerprint { get; init; }
    public bool BudgetExhausted { get; init; }
    /// <summary>当前轮次子代理回复是否为空。</summary>
    public bool EmptySubAgentReply { get; init; }
    public IReadOnlyList<PipelineL1CheckRequirement> ExpectedL1Checks { get; init; } = [];
    public IReadOnlyList<PipelineL1CheckResult> L1Results { get; init; } = Array.Empty<PipelineL1CheckResult>();
    public PipelineL2CheckerVerdict? L2Verdict { get; init; }
    public PipelineCompletionGatePolicy Policy { get; init; } = new();
}

/// <summary>纯策略评估器产出的确定性下一步动作与节点目标态。</summary>
public sealed record PipelineVerificationOutcome
{
    public PipelineVerificationDecision FinalDecision { get; init; }
    public PipelineNodeLifecycleStatus NextNodeStatus { get; init; }
    public bool ShouldContinueLoop { get; init; }
    public int NextConsecutiveNoProgressCount { get; init; }
    public required string ReasonCode { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string? FeedbackToSubAgent { get; init; }
    public string? QuestionForHuman { get; init; }
    public int? DeferSeconds { get; init; }
    /// <summary>是否因 L1 失败、解析失败或熔断而被从 Handoff/Continue 降级。</summary>
    public bool WasDowngraded { get; init; }
}

/// <summary>纯图边表示，用于回滚影响面计算。</summary>
public sealed record PipelineEdgeRef(string FromNodeId, string ToNodeId);

/// <summary>撤回至上游指定节点的确定性影响面计划。</summary>
public sealed record PipelineRollbackPlan
{
    public required string TargetNodeId { get; init; }
    /// <summary>需要重置的节点集合（含目标节点与全部可达下游节点，按拓扑/BFS 顺序）。</summary>
    public IReadOnlyList<string> ResetNodeIds { get; init; } = Array.Empty<string>();
    /// <summary>不受影响、应保留的上游与旁路节点集合。</summary>
    public IReadOnlyList<string> PreservedNodeIds { get; init; } = Array.Empty<string>();
}
