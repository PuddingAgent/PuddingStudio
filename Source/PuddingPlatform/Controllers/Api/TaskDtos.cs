using PuddingPlatform.Services.Tasks;
using PuddingPlatform.Data.Dtos;
using System.Text.Json.Serialization;
using PuddingCode.Tasks;

namespace PuddingPlatform.Controllers.Api;

public abstract record TaskWriteFieldsDto
{
    private readonly string? parallelGroup;
    public string? ParallelGroup { get => parallelGroup; init { parallelGroup = value; HasParallelGroup = true; } }
    [JsonIgnore] internal bool HasParallelGroup { get; private init; }
    public string? RepositoryId { get; init; }
    public string[]? WriteScopes { get; init; }
    public string? Worktree { get; init; }
    public string? Branch { get; init; }

    internal TaskWritePlan? WriteIntent() =>
        RepositoryId == null && WriteScopes == null && Worktree == null && Branch == null
            ? null : new(RepositoryId, WriteScopes, Worktree, Branch);
}

/// <summary>
/// TB-03: WorkspaceTask 查询响应 DTO（wire 值见 TaskWireMaps，不直接暴露 EF Entity）。
/// ARCH-HARDEN-004：所有端点返回专用 DTO。
/// </summary>
public sealed record TaskDto : TaskWriteFieldsDto
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NodeOverride { get; init; }
    public long DeliveryRevision { get; init; }
    public string? CurrentGateRunId { get; init; }
    public bool CanSubmitVerification { get; init; }
    public bool HistoricalUnverified { get; init; }
    public string? CloseDecision { get; init; }
    public string? EndOutcome { get; init; }
    public required string TaskId { get; init; }
    public long TaskNumber { get; init; }
    public long? SubtaskNumber { get; init; }
    public string DisplayKey { get; init; } = string.Empty;
    public required string WorkspaceId { get; init; }
    public required string Title { get; init; }
    public string? Description { get; init; }
    public string? AcceptanceCriteria { get; init; }

    /// <summary>wire: "Backlog"/"Ready"/"Deferred"/"Reserved"/"Assigned"/"NeedsReview"/"InProgress"/"Blocked"/"Completed"/"Failed"/"Cancelled"/"Closed"/"Archived"。</summary>
    public required string Status { get; init; }

    /// <summary>当前状态允许迁移到的目标状态 wire 列表（由 TaskStateMachine.GetAllowedTransitions 派生，前端只消费不实现状态机）。</summary>
    public required IReadOnlyList<string> AllowedTransitions { get; init; }

    /// <summary>wire: "Backlog"/"Todo"/"InProgress"/"Done"/"Failed"（Cancelled/Closed/Archived 无看板列，回退为状态 wire）。</summary>
    public required string BoardColumn { get; init; }
    public TaskExecutionView? ExecutionView { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TaskOwnerProfileDto? OwnerProfile { get; init; }

    /// <summary>wire: "p0"/"p1"/"p2"/"p3"。</summary>
    public required string Priority { get; init; }

    /// <summary>wire: "inherit"/"anytime"/"off_peak_only"。</summary>
    public required string ExecutionWindow { get; init; }

    public string? PreferredAgentId { get; init; }
    public string TaskType { get; init; } = "general";
    public string WorkItemKind { get; init; } = "task";
    public string TriageState { get; init; } = "accepted";
    public string? ReporterUserId { get; init; }
    public string? FoundInReleaseId { get; init; }
    public string? FoundInArtifactId { get; init; }
    public string? FixedInReleaseId { get; init; }
    public string? ModuleId { get; init; }
    public string? MilestoneId { get; init; }
    /// <summary>上级任务 ID，顶层任务为 null。</summary>
    public string? ParentTaskId { get; init; }
    public int ChildCount { get; init; }
    public int CompletedChildCount { get; init; }
    /// <summary>结束结论 wire（completed/converted/answered/duplicate/wont_fix/cancelled）；未end状态为 null。</summary>
    public string? Resolution { get; init; }
    /// <summary>问题单转化后的目标单 ID（跳转链接，可空）。</summary>
    public string? ConvertedToTaskId { get; init; }
    /// <summary>缺陷严重程度 wire（blocker/critical/major/minor）；可空。</summary>
    public string? DefectSeverity { get; init; }
    public IReadOnlyList<string> RequiredCapabilityIds { get; init; } = [];
    public string? RequiredProviderId { get; init; }
    public string? RequiredModelId { get; init; }
    public bool AllowAgentFallback { get; init; }
    public bool AutoDispatchEnabled { get; init; }
    public string? DispatchPolicyTemplateId { get; init; }
    public string[]? VerificationRulePackIds { get; init; }
    public string? ActiveAssignmentId { get; init; }
    public DateTimeOffset? NotBeforeUtc { get; init; }
    public DateTimeOffset? DueAtUtc { get; init; }
    public DateTimeOffset? NextEligibleAtUtc { get; init; }
    public long SortOrder { get; init; }
    public int? ProgressPercent { get; init; }
    public string? ProgressSummary { get; init; }
    public string? BlockerKind { get; init; }
    public string? BlockerReason { get; init; }
    public string? FailureCode { get; init; }
    public string? FailureReason { get; init; }

    /// <summary>wire: "task.manual"/"task.auto"/"automation.schedule"。</summary>
    public string? Origin { get; init; }

    public required int Version { get; init; }
    public string? CreatedBy { get; init; }
    public string? UpdatedBy { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset UpdatedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public DateTimeOffset? FailedAtUtc { get; init; }
    public DateTimeOffset? ArchivedAtUtc { get; init; }
}

/// <summary>创建任务请求 DTO。priority/executionWindow 为 wire 值，缺省时 p3 / inherit。</summary>
public sealed record CreateTaskDto : TaskWriteFieldsDto
{
    public string? FoundInReleaseId { get; init; }
    public string? FoundInArtifactId { get; init; }
    /// <summary>同一工作区、同一创建者的一次提交标识。重试时保持不变。</summary>
    public string? ClientRequestId { get; init; }
    public string? ParentTaskId { get; init; }
    public string[]? DependsOnTaskIds { get; init; }
    public bool ReplaceDependencies { get; init; }
    public bool AllowEarlyResearch { get; init; }
    public required string Title { get; init; }
    public string? Description { get; init; }
    public string? AcceptanceCriteria { get; init; }
    public string? Priority { get; init; }
    public string? ExecutionWindow { get; init; }
    public string? PreferredAgentId { get; init; }
    public string? TaskType { get; init; }
    public string? WorkItemKind { get; init; }
    public string? ModuleId { get; init; }
    public string? MilestoneId { get; init; }
    public string? DefectSeverity { get; init; }
    public IReadOnlyList<string>? RequiredCapabilityIds { get; init; }
    public string? RequiredProviderId { get; init; }
    public string? RequiredModelId { get; init; }
    public bool AllowAgentFallback { get; init; }
    public bool AutoDispatchEnabled { get; init; }
    public string? DispatchPolicyTemplateId { get; init; }
    public string[]? VerificationRulePackIds { get; init; }
    public DateTimeOffset? NotBeforeUtc { get; init; }
    public DateTimeOffset? DueAtUtc { get; init; }
    public long? SortOrder { get; init; }
}

/// <summary>更新任务请求 DTO（CAS，expectedVersion 必填；可空字段 null 表示不更新）。</summary>
public sealed record PatchTaskDto : TaskWriteFieldsDto
{
    public string[]? DependsOnTaskIds { get; init; }
    public bool ReplaceDependencies { get; init; }
    public bool AllowEarlyResearch { get; init; }
    public required int ExpectedVersion { get; init; }

    /// <summary>可选显式状态迁移目标（wire 字符串）。非空时经 TaskStateMachine.CanTransition 校验后迁移。</summary>
    public string? Status { get; init; }

    public string? Title { get; init; }
    public string? Description { get; init; }
    public string? AcceptanceCriteria { get; init; }
    public string? Priority { get; init; }
    public string? ExecutionWindow { get; init; }
    public string? PreferredAgentId { get; init; }
    public string? TaskType { get; init; }
    public string? WorkItemKind { get; init; }
    /// <summary>所属模块目录 ID（null = 不更新；清空用 ClearModule=true）。</summary>
    public string? ModuleId { get; init; }
    /// <summary>显式清除模块归属；与 ModuleId 互斥。</summary>
    public bool ClearModule { get; init; }
    /// <summary>所属排期 / 里程碑 ID（null = 不更新；清空用 ClearMilestone=true）。</summary>
    public string? MilestoneId { get; init; }
    /// <summary>显式清除排期 / 里程碑归属；与 MilestoneId 互斥。</summary>
    public bool ClearMilestone { get; init; }
    /// <summary>缺陷严重程度 wire（blocker/critical/major/minor；null = 不更新）。</summary>
    public string? DefectSeverity { get; init; }
    /// <summary>显式清除缺陷严重程度；与 DefectSeverity 互斥。</summary>
    public bool ClearDefectSeverity { get; init; }
    public IReadOnlyList<string>? RequiredCapabilityIds { get; init; }
    public string? RequiredProviderId { get; init; }
    public string? RequiredModelId { get; init; }
    public bool? AllowAgentFallback { get; init; }
    public bool? AutoDispatchEnabled { get; init; }
    public string? DispatchPolicyTemplateId { get; init; }
    public string[]? VerificationRulePackIds { get; init; }
    public DateTimeOffset? NotBeforeUtc { get; init; }
    public DateTimeOffset? DueAtUtc { get; init; }
    public long? SortOrder { get; init; }
}

public sealed record SetTaskParentDto(int ExpectedVersion,
    [property: System.Text.Json.Serialization.JsonRequired] string? ParentTaskId);

/// <summary>问题单转缺陷 / 需求请求 DTO（POST api/workspaces/{workspaceId}/tasks/{taskId}/convert）。</summary>
public sealed record ConvertIssueDto
{
    /// <summary>目标单据类型 wire（仅 defect / requirement）。</summary>
    public required string TargetKind { get; init; }
    /// <summary>目标单标题；null/空 = 继承源问题单标题。</summary>
    public string? Title { get; init; }
    /// <summary>目标单描述；null = 继承源问题单描述。</summary>
    public string? Description { get; init; }
    /// <summary>目标单优先级 wire（p0/p1/p2/p3）；null = 继承源问题单优先级。</summary>
    public string? Priority { get; init; }
    /// <summary>源问题单期望版本（可选 CAS）。</summary>
    public int? ExpectedVersion { get; init; }
}

/// <summary>问题转化结果 DTO：源问题单（已标 converted）+ 新建目标单。</summary>
public sealed record ConvertIssueResultDto
{
    public required TaskDto Source { get; init; }
    public required TaskDto Target { get; init; }
}

/// <summary>反向跳转 DTO：哪张问题单转化成了本单。</summary>
public sealed record ConvertedFromDto
{
    public string? SourceTaskId { get; init; }
}

/// <summary>POST api/workspaces/{workspaceId}/tasks/batch — 批量字段变更请求（逐单 CAS，失败跳过不中断）。</summary>
public sealed record BatchTaskUpdateDto
{
    public string? Status { get; init; }

    /// <summary>提供时必须覆盖全部任务，按调用方看到的版本逐项检查。未提供时使用批次开始时的版本。</summary>
    public Dictionary<string, int>? ExpectedVersions { get; init; }

    /// <summary>目标任务 ID 列表（去重保序；1..200）。</summary>
    public required IReadOnlyList<string> TaskIds { get; init; }

    /// <summary>wire 优先级（p0/p1/p2/p3）；null = 不变更。</summary>
    public string? Priority { get; init; }

    /// <summary>所属模块目录 ID；null = 不变更。</summary>
    public string? ModuleId { get; init; }

    /// <summary>显式清除模块归属；与 ModuleId 互斥。</summary>
    public bool ClearModule { get; init; }

    /// <summary>所属排期 / 里程碑 ID；null = 不变更。</summary>
    public string? MilestoneId { get; init; }

    /// <summary>显式清除排期 / 里程碑归属；与 MilestoneId 互斥。</summary>
    public bool ClearMilestone { get; init; }
}

/// <summary>批量变更单条结果。</summary>
public sealed record BatchTaskUpdateItemDto
{
    public required string TaskId { get; init; }
    public required bool Succeeded { get; init; }
    /// <summary>成功时为更新后的版本号。</summary>
    public int? Version { get; init; }
    /// <summary>失败时为稳定错误码 wire（如 task.not_found / task.invalid_transition）。</summary>
    public string? Code { get; init; }
    public string? Message { get; init; }
}

/// <summary>批量变更结果（成功 / 跳过计数 + 逐条明细）。</summary>
public sealed record BatchTaskUpdateResultDto
{
    public required int SucceededCount { get; init; }
    public required int SkippedCount { get; init; }
    public required IReadOnlyList<BatchTaskUpdateItemDto> Items { get; init; }
}

/// <summary>指派请求 DTO。</summary>
public sealed record AssignDto
{
    public required string AgentId { get; init; }
    public required int ExpectedVersion { get; init; }
}

/// <summary>立即执行请求 DTO（windowDecision 仅记录，不判定）。</summary>
public sealed record RunNowDto
{
    public required string AgentId { get; init; }
    public required int ExpectedVersion { get; init; }
    public string? WindowDecision { get; init; }
}

/// <summary>cancel/reopen/archive/mark-failed/resume/requeue 通用命令 DTO。</summary>
public sealed record CommandDto
{
    public string? ExpectedAssignmentId { get; init; }
    public string? DeliverableId { get; init; }
    public string? ExpectedVerificationId { get; init; }
    public required int ExpectedVersion { get; init; }
    public string? Reason { get; init; }
}

/// <summary>任务分页响应（keyset）。NextCursor 无更多时为 null。</summary>
public sealed record TaskPageDto
{
    public required IReadOnlyList<TaskDto> Items { get; init; }
    public string? NextCursor { get; init; }

    /// <summary>
    /// 当前过滤条件（workspaceId + status/boardColumn + agentId + priority）下的命中行总数，
    /// <b>与 cursor 无关</b>：翻页时该值恒定不变（第 2 页与第 1 页相同）。
    /// 加性字段（非 required），旧构造点无需修改。
    /// </summary>
    public int TotalCount { get; init; }
}

/// <summary>
/// DELETE 智能删除响应：Action = "deleted"（硬删，Task 为 null）| "archived"（归档软删，Task 为归档后任务）。
/// </summary>
public sealed record TaskDeleteResultDto
{
    /// <summary>wire: "deleted" | "archived"。</summary>
    public required string Action { get; init; }

    /// <summary>归档后的任务（硬删时为 null）。</summary>
    public TaskDto? Task { get; init; }
}

/// <summary>Watch SSE 事件 payload（task_events 自增 id 游标 + 当前任务快照）。</summary>
public sealed record TaskWatchEventDto
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Notification { get; init; }

    /// <summary>task_events 全局自增 id（游标，Last-Event-ID 续传用）。</summary>
    public required long Id { get; init; }

    public required string EventId { get; init; }
    public required string TaskId { get; init; }
    public required string WorkspaceId { get; init; }
    public required long Sequence { get; init; }

    public string? ActorId { get; init; }
    public string? ActorName { get; init; }
    public string? AgentId { get; init; }
    public IReadOnlyList<TaskFieldChange>? Changes { get; init; }

    /// <summary>wire: "task.created"/"task.ready"/...（见 TaskWireMaps.EventTypeToString）。</summary>
    public required string EventType { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }

    /// <summary>读取这批事件时的任务状态。只订阅事件或任务已删除时为 null。</summary>
    public TaskDto? Task { get; init; }
}

/// <summary>稳定错误响应（ST-00.4，用 TB-01 已冻结的 TaskErrorCode 映射）。</summary>
public sealed record TaskErrorResponse
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? MissingSteps { get; init; }
    public string ErrorCode => Code;
    /// <summary>稳定 code，如 "task.version_conflict"。</summary>
    public required string Code { get; init; }

    /// <summary>面向操作者的消息。</summary>
    public required string Message { get; init; }

    public required string TraceId { get; init; }

    /// <summary>CAS 冲突时返回当前 version。</summary>
    public int? Version { get; init; }

    public int? ExpectedVersion { get; init; }
    public int? ActualVersion { get; init; }
}

/// <summary>任务评论/备注 DTO。</summary>
public sealed record TaskCommentDto
{
    public required string CommentId { get; init; }
    public required string TaskId { get; init; }
    public required string WorkspaceId { get; init; }

    /// <summary>wire: "user"|"agent"|"system"。</summary>
    public required string AuthorKind { get; init; }

    public string? AuthorId { get; init; }
    public required string Content { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
}

/// <summary>创建任务评论/备注请求 DTO。authorKind 缺省 "user"。</summary>
public sealed record CreateTaskCommentDto
{
    public required string Content { get; init; }

    /// <summary>浏览器的发帖人由登录身份决定，不能指定智能体或系统身份。</summary>
    public string? AuthorKind { get; init; }
}

public sealed record TaskCatalogPageDto(IReadOnlyList<TaskDto> Items, string? NextCursor,
    TaskCatalogCounts Counts, bool IsComplete);
