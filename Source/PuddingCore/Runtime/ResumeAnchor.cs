using PuddingCode.Tasks;

namespace PuddingRuntime.Services.AgentLoop;

/// <summary>
/// 恢复锚点——当执行进入 WAIT 态时生成，记录恢复执行所需的最小上下文。
/// Controller + Event Bus 凭此锚点在条件命中后通过 DispatchWakeupRequest 重新唤醒 Agent。
/// </summary>
public sealed record ResumeAnchor
{
    public required string AnchorId { get; init; }
    public required string SessionId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    /// <summary>等待类型（如 "WaitingEvent"、"WaitingApproval"）。</summary>
    public required string WaitType { get; init; }
    /// <summary>LLM 在 WAIT 轮给出的等待原因（来自 meta.reason）。</summary>
    public string? WaitReason { get; init; }
    /// <summary>进入等待时已完成的最后一轮序号（0-based）。</summary>
    public required int LastRound { get; init; }
    public string? TaskPlanId { get; init; }
    public string? TaskNodeId { get; init; }
    public string? ParentTaskNodeId { get; init; }
    public int? DelegationDepth { get; init; }
    public int? MaxDelegationDepth { get; init; }
    public string? RoleInPlan { get; init; }
    public bool? AllowSubDelegation { get; init; }
    public bool? AllowAgentCreation { get; init; }
    public string? AssignedObjective { get; init; }
    public string? ExpectedOutputContract { get; init; }
    /// <summary>
    /// Active Task Runtime Context 快照（TB-07 B1）。WAIT→wakeup 时回填到 RuntimeDispatchRequest，
    /// 避免后续 task_claim/task_update 丢失 active context 而返回 active_context_missing。
    /// 类型为 ActiveTaskRuntimeContext（可 JSON 序列化，与 ResumeAnchor 持久化风格一致）。
    /// </summary>
    public ActiveTaskRuntimeContext? ActiveTask { get; init; }
}
