using System.Text.Json.Serialization;

namespace PuddingCode.Tasks;

/// <summary>工作区任务状态（WorkspaceTask 生命周期，13 态）。wire 值见各成员注释，序列化映射由 TB-03 API 层处理。</summary>
public enum WorkspaceTaskStatus
{
    /// <summary>待规划（目标/验收/执行信息未完整）。wire: Backlog</summary>
    Backlog,

    /// <summary>待办。wire: Ready</summary>
    Ready,

    /// <summary>待办（被 Fence 推迟，必有 decisionCode + nextEligibleAtUtc）。wire: Deferred</summary>
    Deferred,

    /// <summary>待办（Scheduler 短暂持久所有权）。wire: Reserved</summary>
    Reserved,

    /// <summary>待办（已分配 Agent）。wire: Assigned</summary>
    Assigned,

    /// <summary>待办（需用户复盘）。wire: NeedsReview</summary>
    NeedsReview,

    /// <summary>进行中。wire: InProgress</summary>
    InProgress,

    /// <summary>进行中（阻塞，必有 blockerKind + blockerReason）。wire: Blocked</summary>
    Blocked,

    /// <summary>已完成。wire: Completed</summary>
    Completed,

    /// <summary>已失败（闭合失败）。wire: Failed</summary>
    Failed,

    /// <summary>已取消（历史筛选）。wire: Cancelled</summary>
    Cancelled,

    /// <summary>已归档（历史筛选）。wire: Archived</summary>
    Archived,

    /// <summary>人工关闭，保留记录，不代表交付通过。wire: Closed</summary>
    Closed
}

/// <summary>看板五列投影（不是第二套状态机，由 TaskStateMachine 投影）。</summary>
public enum BoardColumn
{
    /// <summary>待规划列。← Backlog</summary>
    Backlog,

    /// <summary>待办列。← Ready | Deferred | Reserved | Assigned | NeedsReview</summary>
    Todo,

    /// <summary>进行中列。← InProgress | Blocked</summary>
    InProgress,

    /// <summary>已完成列。← Completed</summary>
    Done,

    /// <summary>已失败列。← Failed</summary>
    Failed
}

/// <summary>task_update 的 disposition（Agent 不直接写状态，由后端状态机解释）。</summary>
public enum TaskDisposition
{
    /// <summary>accept。wire: accept</summary>
    Accept,

    /// <summary>progress（仅更新进度，状态不变）。wire: progress</summary>
    Progress,

    /// <summary>todo（回退待办）。wire: todo</summary>
    Todo,

    /// <summary>blocked（必填 reason）。wire: blocked</summary>
    Blocked,

    /// <summary>needs_approval → Blocked + blockerKind=approval_required。wire: needs_approval</summary>
    NeedsApproval,

    /// <summary>rejected（必填 reason，终止 Assignment 不终止 Task）。wire: rejected</summary>
    Rejected,

    /// <summary>completed（必填 resultSummary + 必需 Artifact）。wire: completed</summary>
    Completed
}

/// <summary>任务来源。</summary>
public enum TaskOrigin
{
    /// <summary>手工创建。wire: task.manual</summary>
    Manual,

    /// <summary>自动创建。wire: task.auto</summary>
    Auto,

    /// <summary>定时任务创建。wire: automation.schedule</summary>
    AutomationSchedule,

    /// <summary>第三方 External API 创建（ADR-075）。wire: external.api</summary>
    ExternalApi
}

/// <summary>任务优先级。</summary>
public enum TaskPriority
{
    /// <summary>P0。wire: p0</summary>
    P0,

    /// <summary>P1。wire: p1</summary>
    P1,

    /// <summary>P2。wire: p2</summary>
    P2,

    /// <summary>P3。wire: p3</summary>
    P3
}

/// <summary>任务执行窗口。</summary>
public enum TaskExecutionWindow
{
    /// <summary>继承工作区策略。wire: inherit</summary>
    Inherit,

    /// <summary>任意时间。wire: anytime</summary>
    Anytime,

    /// <summary>仅峰谷低峰。wire: off_peak_only</summary>
    OffPeakOnly
}

/// <summary>工作项类型（四类标准研发单据）。wire: requirement / defect / issue / task</summary>
public enum WorkItemKind
{
    /// <summary>需求（新功能/改进/体验升级）。wire: requirement</summary>
    Requirement,

    /// <summary>缺陷（Bug/报错/回归）。wire: defect</summary>
    Defect,

    /// <summary>问题（待排查的异常反馈/技术疑问）。wire: issue</summary>
    Issue,

    /// <summary>任务（可执行工作单元，默认）。wire: task</summary>
    Task
}

/// <summary>任务结束结论（Resolution）：把「生命周期状态」与「结束结论」分离。wire: completed / converted / answered / duplicate / wont_fix / cancelled</summary>
public enum TaskResolution
{
    /// <summary>已通过硬门禁验收正式交付。wire: completed</summary>
    Completed,

    /// <summary>问题单已转化为正式缺陷单或需求单（见 ConvertedToTaskId）。wire: converted</summary>
    Converted,

    /// <summary>问题 / 咨询已给出确凿结论结清。wire: answered</summary>
    Answered,

    /// <summary>重复单。wire: duplicate</summary>
    Duplicate,

    /// <summary>不予处理。wire: wont_fix</summary>
    WontFix,

    /// <summary>已取消。wire: cancelled</summary>
    Cancelled
}

/// <summary>缺陷严重程度（仅 defect 单据使用）。wire: blocker（致命）/ critical（严重）/ major（一般）/ minor（轻微）</summary>
public enum DefectSeverity
{
    /// <summary>致命。wire: blocker</summary>
    Blocker,

    /// <summary>严重。wire: critical</summary>
    Critical,

    /// <summary>一般。wire: major</summary>
    Major,

    /// <summary>轻微。wire: minor</summary>
    Minor
}

/// <summary>WorkAdmissionFence 决策码。</summary>
public enum DecisionCode
{
    /// <summary>wire: allowed_user_direct</summary>
    AllowedUserDirect,

    /// <summary>wire: allowed_off_peak</summary>
    AllowedOffPeak,

    /// <summary>wire: allowed_priority_bypass</summary>
    AllowedPriorityBypass,

    /// <summary>wire: allowed_explicit_override</summary>
    AllowedExplicitOverride,

    /// <summary>wire: deferred_peak_window</summary>
    DeferredPeakWindow,

    /// <summary>wire: deferred_not_before</summary>
    DeferredNotBefore,

    /// <summary>wire: deferred_agent_busy</summary>
    DeferredAgentBusy,

    /// <summary>wire: deferred_agent_offline</summary>
    DeferredAgentOffline,

    /// <summary>wire: deferred_agent_cooldown</summary>
    DeferredAgentCooldown,

    /// <summary>wire: deferred_user_message_pending</summary>
    DeferredUserMessagePending,

    /// <summary>wire: denied_policy_invalid</summary>
    DeniedPolicyInvalid,

    /// <summary>wire: denied_task_state_changed</summary>
    DeniedTaskStateChanged,

    /// <summary>wire: denied_stale_assignment</summary>
    DeniedStaleAssignment,

    /// <summary>wire: denied_workspace_frozen</summary>
    DeniedWorkspaceFrozen,

    /// <summary>wire: denied_agent_frozen</summary>
    DeniedAgentFrozen
}

/// <summary>任务命令（幂等）。</summary>
public enum TaskCommand
{
    /// <summary>新建任务 → Backlog。wire: Create</summary>
    Create,

    /// <summary>更新元数据（非终态保持当前状态）。wire: Update</summary>
    Update,

    /// <summary>分配（Ready → Reserved）。wire: Assign</summary>
    Assign,

    /// <summary>立即执行（Ready/Deferred → Reserved）。wire: RunNow</summary>
    RunNow,

    /// <summary>取消。wire: Cancel</summary>
    Cancel,

    /// <summary>归档（Completed/Cancelled/Closed/Failed → Archived）。wire: Archive</summary>
    Archive,

    /// <summary>重开（Failed → Ready 或 Closed → Backlog，递增 Version，产生 task.reopened）。wire: Reopen</summary>
    Reopen,

    /// <summary>标记失败。wire: MarkFailed</summary>
    MarkFailed,

    /// <summary>恢复（Blocked/NeedsReview → Ready）。wire: Resume</summary>
    Resume,

    /// <summary>重新排队（Deferred/Ready → Ready）。wire: Requeue</summary>
    Requeue,

    /// <summary>关闭任务。wire: Close</summary>
    Close
}

/// <summary>任务错误码（稳定 code，随 HTTP 状态返回）。</summary>
public enum TaskErrorCode
{
    /// <summary>task.not_found 404</summary>
    TaskNotFound,

    /// <summary>task.version_conflict 409</summary>
    TaskVersionConflict,

    /// <summary>task.state_conflict 409</summary>
    TaskStateConflict,

    /// <summary>task.invalid_transition 422</summary>
    TaskInvalidTransition,

    /// <summary>task.invalid_disposition 422</summary>
    TaskInvalidDisposition,

    /// <summary>task.reason_required 422</summary>
    TaskReasonRequired,

    /// <summary>task.result_required 422</summary>
    TaskResultRequired,

    /// <summary>task.artifact_required 422</summary>
    TaskArtifactRequired,

    /// <summary>task.not_reopenable 422</summary>
    TaskNotReopenable,

    /// <summary>task.cannot_hard_delete 422</summary>
    TaskCannotHardDelete,

    /// <summary>assignment.not_found 404</summary>
    AssignmentNotFound,

    /// <summary>assignment.already_active 409</summary>
    AssignmentAlreadyActive,

    /// <summary>assignment.stale 409</summary>
    AssignmentStale,

    /// <summary>agent.not_found 404</summary>
    AgentNotFound,

    /// <summary>agent.unavailable 409</summary>
    AgentUnavailable,

    /// <summary>capability.missing 403</summary>
    CapabilityMissing,

    /// <summary>policy.invalid 422</summary>
    PolicyInvalid,

    /// <summary>policy.version_conflict 409</summary>
    PolicyVersionConflict,

    /// <summary>task.active_context_missing 422（claim/update 无 Active Task Context）</summary>
    TaskActiveContextMissing,

    /// <summary>task.invalid_cursor 422（task_list 游标非法）</summary>
    TaskInvalidCursor,

    /// <summary>task.parent_not_found 404（挂父时父任务不存在）</summary>
    TaskParentNotFound,

    /// <summary>task.hierarchy_invalid 422（违反单层约束：自引用、成环或多级挂载，D1）</summary>
    TaskHierarchyInvalid,

    /// <summary>task.has_non_terminal_children 409（母卡仍有未终态子卡，归档/取消被 fail-closed 拒绝，D4）</summary>
    TaskHasNonTerminalChildren,

    /// <summary>task.dependency_task_not_found 404（建立看板卡依赖时前置任务不存在）</summary>
    TaskDependencyTaskNotFound,

    /// <summary>task.dependency_invalid 422（看板卡依赖自引用或成环，fail-closed 拒绝）</summary>
    TaskDependencyInvalid,

    /// <summary>completion_requires_gate 409</summary>
    CompletionRequiresGate,

    /// <summary>task.module_not_found 404（指定模块 ID 不存在于当前工作区）</summary>
    TaskModuleNotFound,

    /// <summary>task.milestone_not_found 404（指定里程碑 ID 不存在于当前工作区）</summary>
    TaskMilestoneNotFound,
    TaskDependencyCycle,
    TaskDependencySelfReference,
    TaskTriageRequired
}

/// <summary>task.* 事件类型（不含 automation.* / work_policy.*，那是 P1）。</summary>
public enum TaskEventType
{
    /// <summary>task.created</summary>
    TaskCreated,

    /// <summary>task.updated</summary>
    TaskUpdated,

    /// <summary>task.ready</summary>
    TaskReady,

    /// <summary>task.deferred</summary>
    TaskDeferred,

    /// <summary>task.reserved</summary>
    TaskReserved,

    /// <summary>task.assigned</summary>
    TaskAssigned,

    /// <summary>task.accepted</summary>
    TaskAccepted,

    /// <summary>task.progressed</summary>
    TaskProgressed,

    /// <summary>task.blocked</summary>
    TaskBlocked,

    /// <summary>task.assignment_rejected</summary>
    TaskAssignmentRejected,

    /// <summary>task.completed</summary>
    TaskCompleted,

    /// <summary>task.failed</summary>
    TaskFailed,

    /// <summary>task.reopened</summary>
    TaskReopened,

    /// <summary>task.cancelled</summary>
    TaskCancelled,

    /// <summary>task.archived</summary>
    TaskArchived,

    /// <summary>task.dispatch.requested</summary>
    TaskDispatchRequested,

    /// <summary>task.dispatch.deferred</summary>
    TaskDispatchDeferred,

    /// <summary>task.evaluated（ADR-075 追加式评价；不改 Task 状态/version）</summary>
    TaskEvaluated,

    /// <summary>task.closed</summary>
    TaskClosed
}

/// <summary>Assignment Attempt 状态（最小集）。</summary>
public enum AssignmentStatus
{
    /// <summary>已分配，等待 Agent 认领/执行。</summary>
    Assigned,

    /// <summary>Agent 已认领（task_claim + task_update accept）。</summary>
    Accepted,

    /// <summary>完成终态。</summary>
    Completed,

    /// <summary>拒绝终态（固化 reason）。</summary>
    Rejected
}

/// <summary>Task 路由元数据的单一规范化与边界。</summary>
public static class TaskRoutingMetadata
{
    public const int MaxTaskTypeLength = 64;
    public const int MaxCapabilityCount = 64;
    public const int MaxCapabilityIdLength = 128;

    public static string NormalizeTaskType(string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? "general" : value.Trim().ToLowerInvariant();
        if (normalized.Length > MaxTaskTypeLength)
            throw Invalid($"taskType must be at most {MaxTaskTypeLength} characters.");
        return normalized;
    }

    public static IReadOnlyList<string> NormalizeCapabilityIds(IEnumerable<string>? values)
    {
        var normalized = (values ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        if (normalized.Length > MaxCapabilityCount)
            throw Invalid($"requiredCapabilityIds must contain at most {MaxCapabilityCount} values.");
        if (normalized.Any(value => value.Length > MaxCapabilityIdLength))
            throw Invalid($"Each required capability ID must be at most {MaxCapabilityIdLength} characters.");
        return normalized;
    }

    public static string? NormalizeOptionalIdentifier(string? value, int maxLength, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var normalized = value.Trim();
        if (normalized.Length > maxLength)
            throw Invalid($"{fieldName} must be at most {maxLength} characters.");
        return normalized;
    }

    private static TaskStoreException Invalid(string message)
        => new(TaskErrorCode.PolicyInvalid, message);
}

/// <summary>工作区任务台账（与 TaskPlanRun/TaskNode 严格分离，不复用不继承）。</summary>
public sealed record WorkspaceTask
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NodeOverride { get; init; }

    /// <summary>任务 ID。</summary>
    public required string TaskId { get; init; }
    public long TaskNumber { get; init; }
    public long? SubtaskNumber { get; init; }
    public string DisplayKey { get; init; } = string.Empty;

    /// <summary>所属工作区 ID。</summary>
    public required string WorkspaceId { get; init; }

    /// <summary>任务标题。</summary>
    public required string Title { get; init; }

    /// <summary>任务描述。</summary>
    public string? Description { get; init; }

    /// <summary>验收标准。</summary>
    public string? AcceptanceCriteria { get; init; }
    public TaskWritePlan? WritePlan { get; init; }

    /// <summary>任务状态。</summary>
    public WorkspaceTaskStatus Status { get; init; } = WorkspaceTaskStatus.Backlog;

    /// <summary>优先级。</summary>
    public TaskPriority Priority { get; init; } = TaskPriority.P3;

    /// <summary>执行窗口。</summary>
    public TaskExecutionWindow ExecutionWindow { get; init; } = TaskExecutionWindow.Inherit;

    /// <summary>偏好 Agent ID。</summary>
    public string? PreferredAgentId { get; init; }

    /// <summary>工作项类型（四类标准研发单据，默认 task）；与调度路由用的 TaskType 正交。</summary>
    public WorkItemKind WorkItemKind { get; init; } = WorkItemKind.Task;
    public string TriageState { get; init; } = "accepted";
    public string? ReporterUserId { get; init; }
    public string? FoundInReleaseId { get; init; }
    public string? FoundInArtifactId { get; init; }
    public string? FixedInReleaseId { get; init; }

    /// <summary>所属模块目录 ID（单归属，可空 = 未归类）；模块树见 workspace_task_modules。</summary>
    public string? ModuleId { get; init; }

    /// <summary>所属排期 / 里程碑 ID（时间维归组，可空 = 未排期）；容器见 workspace_task_milestones。</summary>
    public string? MilestoneId { get; init; }

    /// <summary>结束结论（可空 = 尚未进入结束态或无明确结论）；见 TaskResolution。</summary>
    public TaskResolution? Resolution { get; init; }

    /// <summary>问题单转化为正式缺陷 / 需求后的目标单 ID（跳转链接，可空）。</summary>
    public string? ConvertedToTaskId { get; init; }

    /// <summary>缺陷严重程度（仅 defect 单据有意义，可空）。</summary>
    public DefectSeverity? DefectSeverity { get; init; }

    /// <summary>结构化任务类型；供调度路由使用，不从标题猜测。</summary>
    public string TaskType { get; init; } = "general";

    /// <summary>执行 Agent 必须具备的 Capability ID 集合。</summary>
    public IReadOnlyList<string> RequiredCapabilityIds { get; init; } = [];

    /// <summary>执行 Agent 模板必须使用的 Provider；空表示不限制。</summary>
    public string? RequiredProviderId { get; init; }

    /// <summary>执行 Agent 模板必须使用的 Model；空表示不限制。</summary>
    public string? RequiredModelId { get; init; }

    /// <summary>首选 Agent 不可用时，是否允许选择满足约束的兼容 Agent。</summary>
    public bool AllowAgentFallback { get; init; }

    /// <summary>是否显式允许后台自动派发；默认关闭。</summary>
    public bool AutoDispatchEnabled { get; init; }
    public string? DispatchPolicyTemplateId { get; init; }
    public string[]? VerificationRulePackIds { get; init; }

    /// <summary>当前活跃 Assignment ID。</summary>
    public string? ActiveAssignmentId { get; init; }

    /// <summary>最早可执行时间（UTC）。</summary>
    public DateTimeOffset? NotBeforeUtc { get; init; }

    /// <summary>截止时间（UTC）。</summary>
    public DateTimeOffset? DueAtUtc { get; init; }

    /// <summary>下一次可派发时间（UTC）。</summary>
    public DateTimeOffset? NextEligibleAtUtc { get; init; }

    /// <summary>排序序号。</summary>
    public long SortOrder { get; init; }

    /// <summary>进度百分比。</summary>
    public int? ProgressPercent { get; init; }

    /// <summary>进度摘要。</summary>
    public string? ProgressSummary { get; init; }

    /// <summary>阻塞类型（Blocked 时必填）。</summary>
    public string? BlockerKind { get; init; }

    /// <summary>阻塞原因（Blocked 时必填）。</summary>
    public string? BlockerReason { get; init; }

    /// <summary>失败码（Failed 时）。</summary>
    public string? FailureCode { get; init; }

    /// <summary>失败原因（Failed 时）。</summary>
    public string? FailureReason { get; init; }

    /// <summary>任务来源（Manual/Auto/AutomationSchedule）。</summary>
    public TaskOrigin? Origin { get; init; }

    /// <summary>乐观并发版本号。</summary>
    public int Version { get; init; } = 1;
    public long DeliveryRevision { get; init; } = 1;
    public string? CurrentGateRunId { get; init; }
    public string? CompletionReceiptId { get; init; }
    public bool HistoricalUnverified => CompletionReceiptId == null &&
        (Status == WorkspaceTaskStatus.Completed || (Status == WorkspaceTaskStatus.Archived && CompletedAtUtc != null));

    /// <summary>创建者。</summary>
    public string? CreatedBy { get; init; }

    /// <summary>最后更新者。</summary>
    public string? UpdatedBy { get; init; }

    /// <summary>创建时间（UTC）。</summary>
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>更新时间（UTC）。</summary>
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>完成时间（UTC）。</summary>
    public DateTimeOffset? CompletedAtUtc { get; init; }

    /// <summary>失败时间（UTC）。</summary>
    public DateTimeOffset? FailedAtUtc { get; init; }

    /// <summary>归档时间（UTC）。</summary>
    public DateTimeOffset? ArchivedAtUtc { get; init; }

    /// <summary>并行组只用于分组展示，不改变依赖顺序。</summary>
    public string? ParallelGroup { get; init; }

    /// <summary>
    /// 母任务 ID；null = 顶层/独立任务（既有数据全部为 null，不做回填）。
    /// <para>
    /// 层级为<b>单层</b>（母 → 子，D1）：母卡自身不得再有父，本字段只表达一层归属，
    /// 多级遍历不在 Stage 1 范围内。判定规则集中在 <see cref="TaskHierarchyRules"/>
    /// （纯函数、无 IO），本 Stage 只提供契约与规则，不落拦截：
    /// D2 母卡一旦有子卡即为「容器」，不可 claim / 不可自动派发；
    /// 全部非取消子卡完成时，Join 可将 Backlog 母卡标为 Ready，仍不直接派发容器；
    /// D4 归档/取消母卡时若存在未终态子卡，默认 fail-closed 拒绝，须显式 force 才级联；
    /// D5 父子关系仅管理者（manage_tasks）可写，执行者侧只读。
    /// </para>
    /// </summary>
    public string? ParentTaskId { get; init; }
}

/// <summary>一次 Assignment Attempt（task_assignment_attempts）。</summary>
public sealed record AssignmentAttempt
{
    /// <summary>Assignment ID。</summary>
    public required string AssignmentId { get; init; }

    /// <summary>归属任务 ID。</summary>
    public required string TaskId { get; init; }

    /// <summary>所属工作区 ID。</summary>
    public required string WorkspaceId { get; init; }

    /// <summary>被分配 Agent ID。</summary>
    public required string AgentId { get; init; }

    /// <summary>Assignment 状态。</summary>
    public AssignmentStatus Status { get; init; } = AssignmentStatus.Assigned;

    /// <summary>乐观并发版本号。</summary>
    public int Version { get; init; } = 1;

    /// <summary>拒绝原因（Rejected 时固化）。</summary>
    public string? RejectionReason { get; init; }

    /// <summary>结果摘要。</summary>
    public string? ResultSummary { get; init; }

    /// <summary>创建时间（UTC）。</summary>
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>开始时间（UTC）。</summary>
    public DateTimeOffset? StartedAtUtc { get; init; }

    /// <summary>完成时间（UTC）。</summary>
    public DateTimeOffset? CompletedAtUtc { get; init; }

    /// <summary>Delivery ID。</summary>
    public string? DeliveryId { get; init; }

    /// <summary>Execution ID。</summary>
    public string? ExecutionId { get; init; }

    /// <summary>Session ID。</summary>
    public string? SessionId { get; init; }

    /// <summary>Run ID。</summary>
    public string? RunId { get; init; }

    /// <summary>Trace ID。</summary>
    public string? TraceId { get; init; }
}

/// <summary>任务执行绑定（task_execution_bindings）。</summary>
public sealed record TaskExecutionBinding
{
    /// <summary>绑定 ID。</summary>
    public required string BindingId { get; init; }

    /// <summary>归属任务 ID。</summary>
    public required string TaskId { get; init; }

    /// <summary>Assignment ID。</summary>
    public string? AssignmentId { get; init; }

    /// <summary>Delivery ID。</summary>
    public string? DeliveryId { get; init; }

    /// <summary>Execution ID。</summary>
    public string? ExecutionId { get; init; }

    /// <summary>Session ID。</summary>
    public string? SessionId { get; init; }

    /// <summary>Run ID。</summary>
    public string? RunId { get; init; }

    /// <summary>Trace ID。</summary>
    public string? TraceId { get; init; }

    /// <summary>Agent ID。</summary>
    public string? AgentId { get; init; }

    /// <summary>创建时间（UTC）。</summary>
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>单字段的历史值。Watch 只转换顶层键，嵌套字段与 REST、持久化 JSON 共用同一格式。</summary>
public sealed record TaskFieldChange(
    [property: JsonPropertyName("field")] string Field,
    [property: JsonPropertyName("before"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] object? Before,
    [property: JsonPropertyName("after"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] object? After);

/// <summary>任务事件（task_events，每 Task Sequence 单调递增）。</summary>
public sealed record TaskEvent
{
    /// <summary>事件 ID。</summary>
    public required string EventId { get; init; }

    /// <summary>归属任务 ID。</summary>
    public required string TaskId { get; init; }

    /// <summary>所属工作区 ID。</summary>
    public required string WorkspaceId { get; init; }

    /// <summary>每 Task 单调递增的序号。</summary>
    public required long Sequence { get; init; }

    /// <summary>事件类型。</summary>
    public required TaskEventType EventType { get; init; }

    /// <summary>发起本次操作的用户或智能体，可能与指派目标不同。</summary>
    public string? ActorId { get; init; }

    /// <summary>本次实际修改的字段。历史记录可能为空。</summary>
    public IReadOnlyList<TaskFieldChange>? Changes { get; init; }

    /// <summary>Assignment ID。</summary>
    public string? AssignmentId { get; init; }

    /// <summary>Agent ID。</summary>
    public string? AgentId { get; init; }

    /// <summary>Delivery ID。</summary>
    public string? DeliveryId { get; init; }

    /// <summary>Execution ID。</summary>
    public string? ExecutionId { get; init; }

    /// <summary>Session ID。</summary>
    public string? SessionId { get; init; }

    /// <summary>来源。</summary>
    public TaskOrigin? Origin { get; init; }

    /// <summary>优先级。</summary>
    public TaskPriority? Priority { get; init; }

    /// <summary>决策码（Deferred 事件必填）。</summary>
    public string? DecisionCode { get; init; }

    /// <summary>下一次可派发时间（UTC）。</summary>
    public DateTimeOffset? NextEligibleAtUtc { get; init; }

    /// <summary>Trace ID。</summary>
    public string? TraceId { get; init; }

    /// <summary>Correlation ID。</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Causation ID。</summary>
    public string? CausationId { get; init; }

    /// <summary>创建时间（UTC）。</summary>
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
