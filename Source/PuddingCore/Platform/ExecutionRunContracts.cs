using System.Text.Json;

namespace PuddingCode.Platform;

// ═══════════════════════════════════════════════════════════════
// Frozen Contracts — ADR-059 Phase 1
// 这些类型定义了 Harness Execution Kernel 的不可变契约。
// 只有 API 契约隐含向后兼容时才允许修改。
// ═══════════════════════════════════════════════════════════════

/// <summary>
/// 执行租约 — Worker 从 LeaseStore 获取的唯一执行凭证。
/// 整个执行链路（Worker → Coordinator → Journal → Inbox）透传同一个实例。
/// 禁止下游组件重新创建或修改 Lease。
/// </summary>
public sealed record ExecutionLease(
    string CommandId,
    string WorkerId,
    string WorkspaceId,
    string ConversationId,
    string TurnId,
    string RunId,
    long FencingToken,
    DateTimeOffset ExpiresAt)
{
    /// <summary>P0-4f-2: 稳定 trace_id — 从 command 显式透传至 journal 的中间环（可空）。</summary>
    public required string? TraceId { get; init; }

    /// <summary>领取命令的事务分配的 attempt_count。未知时不开启自动续跑。</summary>
    public int AttemptCount { get; init; }

    public bool HasExpired(DateTimeOffset now) => now >= ExpiresAt;

    public bool IsOwnedBy(string workerId) =>
        string.Equals(WorkerId, workerId, StringComparison.Ordinal);

    public void Deconstruct(
        out string commandId, out string workerId, out string workspaceId,
        out string conversationId, out string turnId, out string runId,
        out long fencingToken, out DateTimeOffset expiresAt)
    {
        commandId = CommandId;
        workerId = WorkerId;
        workspaceId = WorkspaceId;
        conversationId = ConversationId;
        turnId = TurnId;
        runId = RunId;
        fencingToken = FencingToken;
        expiresAt = ExpiresAt;
    }
}

/// <summary>仅保留本轮的实测耗时和调用次数，缺失字段不推算。</summary>
public sealed record TurnTimingSummary(long? ProviderTtftMs, long? CompletedMs, int? ModelCalls);

/// <summary>
/// Turn 终态 — Coordinator 写入 Journal 的终端事件。
/// Kind 决定 Command/Turn/Run 的最终状态，禁止从字符串推测。
/// </summary>
public sealed record TurnTerminal(
    TurnTerminalKind Kind,
    string? ErrorCode,
    string? ErrorMessage,
    string? Reply,
    JsonElement? Usage)
{
    /// <summary>Redacted runtime error report; persisted separately from reply text.</summary>
    public JsonElement? Diagnostic { get; init; }

    public TurnTimingSummary? Timings { get; init; }

    /// <summary>
    /// A1（G92-1 S1-c 片6）：从 Runtime terminal 透传的结构化合同提议
    /// （仅 canonical Goal Turn 的 Completed 终态携带；其余为 null）。
    /// 落盘时由 SqliteExecutionJournal.BuildTerminalPayload 作为独立键持久化，不混入 reply 原文。
    /// </summary>
    public PuddingCode.Goals.GoalContractProposal? GoalContractProposal { get; init; }

    public static TurnTerminal Success(
        string? reply,
        JsonElement? usage,
        PuddingCode.Goals.GoalContractProposal? goalContractProposal = null) =>
        new(TurnTerminalKind.Completed, null, null, reply, usage)
        {
            GoalContractProposal = goalContractProposal,
        };

    public static TurnTerminal Failure(string errorCode, string errorMessage) =>
        new(TurnTerminalKind.Failed, errorCode, errorMessage, null, null);

    public static TurnTerminal Cancelled =>
        new(TurnTerminalKind.Cancelled,
            TerminalErrorCodes.ExecutionCancelled,
            "Turn was cancelled.", null, null);

    public static TurnTerminal LeaseLost =>
        new(TurnTerminalKind.Failed,
            TerminalErrorCodes.LeaseLost,
            "Execution lease lost.", null, null);

    public static TurnTerminal ProtocolError(string message) =>
        new(TurnTerminalKind.Failed,
            TerminalErrorCodes.ExecutionProtocolError,
            message, null, null);

    public string TerminalEventType => Kind switch
    {
        TurnTerminalKind.Completed => ConversationEventTypes.TurnCompleted,
        TurnTerminalKind.Failed => ConversationEventTypes.TurnFailed,
        TurnTerminalKind.Cancelled => ConversationEventTypes.TurnCancelled,
        _ => ConversationEventTypes.TurnFailed,
    };

    public CommandStatus CommandStatus => Kind switch
    {
        TurnTerminalKind.Completed => CommandStatus.Succeeded,
        TurnTerminalKind.Failed => CommandStatus.Failed,
        TurnTerminalKind.Cancelled => CommandStatus.Cancelled,
        _ => CommandStatus.Failed,
    };

    public RunStatus RunStatus => Kind switch
    {
        TurnTerminalKind.Completed => RunStatus.Succeeded,
        TurnTerminalKind.Failed => RunStatus.Failed,
        TurnTerminalKind.Cancelled => RunStatus.Cancelled,
        _ => RunStatus.Failed,
    };
}

/// <summary>
/// 冻结的 LLM 路由能力快照（ADR-077 §4.3）。Coordinator、Image Reader 与调用链
/// 消费同一份快照，不再各自读取可热变的模型目录。
/// V5：快照同时承载视觉预算策略 <see cref="VisionPolicy"/>，DirectLlmClient 创建
/// Gateway 时注入；视觉能力与预算策略均以本快照为唯一可信源。
/// </summary>
public sealed record LlmRouteSnapshot(
    string ProviderId,
    string ModelId,
    string? Protocol,
    IReadOnlyList<string> CapabilityTags,
    PuddingCode.Core.VisionRequestPolicy? VisionPolicy = null,
    string? ReasoningEffort = null)
{
    public bool SupportsVision => CapabilityTags.Contains("vision", StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Agent 执行快照 — Run 启动时由 SnapshotFactory 一次性生产。
/// 快照不可变；同一 Turn 的重试复用第一次生成的快照。
/// 快照不保存 API Key 等秘密；LlmConfig 内密钥在快照化前剥离。
/// </summary>
public sealed record AgentExecutionSnapshot(
    string SnapshotId,
    string WorkspaceId,
    string AgentId,
    int Revision,
    string SnapshotHash,
    string? DisplayName,
    string? AvatarUrl,
    string? SystemPrompt,
    string? PersonaJson,
    string? ProviderId,
    string? ProfileId,
    string? ModelId,
    CapabilityPolicy? CapabilityPolicy,
    IReadOnlyList<SnapshotToolRef>? ToolDefinitions,
    IReadOnlyList<SnapshotSkillRef>? SkillReferences,
    string? MemoryPolicyJson,
    int? BudgetTotalTokens,
    int? BudgetMaxRounds,
    int? BudgetMaxToolCalls,
    TimeSpan? Timeout,
    DateTimeOffset CreatedAt,
    IReadOnlyList<string>? CapabilityTags = null,
    string? Protocol = null,
    PuddingCode.Core.VisionRequestPolicy? VisionPolicy = null)
{
    /// <summary>主模型是否声明 vision；Coordinator/Image Reader 只消费该冻结判定。</summary>
    public bool SupportsVision =>
        CapabilityTags?.Contains("vision", StringComparer.OrdinalIgnoreCase) ?? false;
}

/// <summary>
/// 快照内工具引用 — 只保存工具标识和版本，不保存完整实现。
/// </summary>
public sealed record SnapshotToolRef(
    string Name,
    string? Version,
    string? Source);

/// <summary>
/// 快照内 Skill 引用 — 只保存 Skill ID 和修订号。
/// </summary>
public sealed record SnapshotSkillRef(
    string SkillId,
    int Revision);

/// <summary>
/// 执行结果 — Coordinator 向 Worker 上报的完整运行结果。
/// </summary>
public sealed record ExecutionRunOutcome(
    string CommandId,
    string TurnId,
    string RunId,
    TurnTerminal Terminal,
    long TerminalSequence,
    long FirstEventSequence,
    long LastEventSequence,
    int TotalEventCount)
{
    /// <summary>
    /// A01-slice-4c：本次执行把父 Turn park 为 non-terminal waiting_child（Turn 仍有 running 子代理）。
    /// true 时 <see cref="Terminal"/> 是「待提交终态」，尚未成为已提交事实、不得当作 completed 投影；
    /// TerminalSequence/事件计数只反映本轮 park 前已提交的 pending 输出。
    /// </summary>
    public bool WaitingForChildren { get; init; }
}

/// <summary>
/// Output Chunker 输出契约。Terminal 事件不得与普通 Output 混合；
/// 调用方必须先 flush pending output，然后单独提交 terminal。
/// </summary>
public sealed record ChunkerFlushResult(
    IReadOnlyList<NewConversationEvent> OutputEvents,
    TurnTerminal? Terminal);

/// <summary>
/// 控制消息类型 — 统一 Cancel、Steering、Approval、Budget 变更等入口。
/// </summary>
public enum ControlMessageKind
{
    CancelRequested,
    Steering,
    ToolApprovalGranted,
    ToolApprovalDenied,
    Pause,
    Resume,
    BudgetChanged,
}
