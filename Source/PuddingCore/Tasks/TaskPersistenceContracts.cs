namespace PuddingCode.Tasks;

/// <summary>WorkspaceTask 持久化抽象（仅接口契约，TB-02 实现 SqliteWorkspaceTaskStore，本层不实现）。</summary>
public interface ITaskStore
{
    /// <summary>创建任务。</summary>
    Task<WorkspaceTask> CreateTaskAsync(CreateTaskRequest request, CancellationToken ct = default);

    /// <summary>按工作区与任务 ID 获取任务。</summary>
    Task<WorkspaceTask?> GetTaskAsync(string workspaceId, string taskId, CancellationToken ct = default);

    /// <summary>按查询条件分页获取任务列表。</summary>
    Task<IReadOnlyList<WorkspaceTask>> QueryTasksAsync(TaskQuery query, CancellationToken ct = default);

    /// <summary>更新任务（CAS：expectedVersion 不匹配抛/返回冲突）。</summary>
    Task<WorkspaceTask> UpdateTaskAsync(UpdateTaskRequest request, CancellationToken ct = default);

    /// <summary>硬删除任务（仅无历史 Backlog）。</summary>
    Task<bool> HardDeleteTaskAsync(string workspaceId, string taskId, CancellationToken ct = default);

    /// <summary>追加任务事件。</summary>
    Task AppendEventAsync(TaskEvent evt, CancellationToken ct = default);
}

/// <summary>Advisory repository-relative write intent. Never grants access or selects a checkout.</summary>
public sealed record TaskWritePlan(string? RepositoryId, string[]? WriteScopes, string? Worktree, string? Branch);

/// <summary>创建任务请求。</summary>
public sealed record CreateTaskRequest
{
    public string? ParallelGroup { get; init; }
    public TaskDependencyEdit? Dependencies { get; init; }
    /// <summary>所属工作区 ID。</summary>
    public required string WorkspaceId { get; init; }

    /// <summary>任务标题。</summary>
    public required string Title { get; init; }

    /// <summary>任务描述。</summary>
    public string? Description { get; init; }

    /// <summary>验收标准。</summary>
    public string? AcceptanceCriteria { get; init; }
    public TaskWritePlan? WritePlan { get; init; }

    /// <summary>优先级。</summary>
    public TaskPriority Priority { get; init; } = TaskPriority.P3;

    /// <summary>执行窗口。</summary>
    public TaskExecutionWindow ExecutionWindow { get; init; } = TaskExecutionWindow.Inherit;

    /// <summary>偏好 Agent ID。</summary>
    public string? PreferredAgentId { get; init; }

    /// <summary>工作项类型（四类标准研发单据，默认 task）。</summary>
    public WorkItemKind WorkItemKind { get; init; } = WorkItemKind.Task;
    public string TriageState { get; init; } = "accepted";
    public string? ReporterUserId { get; init; }
    public string? FoundInReleaseId { get; init; }
    public string? FoundInArtifactId { get; init; }

    /// <summary>所属模块目录 ID（单归属，可空 = 未归类）。</summary>
    public string? ModuleId { get; init; }

    /// <summary>所属排期 / 里程碑 ID（可空 = 未排期）。</summary>
    public string? MilestoneId { get; init; }

    /// <summary>缺陷严重程度（仅 defect 单据有意义，可空）。</summary>
    public DefectSeverity? DefectSeverity { get; init; }

    /// <summary>结构化任务类型；默认 general。</summary>
    public string TaskType { get; init; } = "general";

    /// <summary>执行 Agent 必须具备的 Capability ID 集合。</summary>
    public IReadOnlyList<string> RequiredCapabilityIds { get; init; } = [];

    public string? RequiredProviderId { get; init; }
    public string? RequiredModelId { get; init; }
    public bool AllowAgentFallback { get; init; }
    public bool AutoDispatchEnabled { get; init; }
    public string? DispatchPolicyTemplateId { get; init; }
    public string[]? VerificationRulePackIds { get; init; }

    /// <summary>最早可执行时间（UTC）。</summary>
    public DateTimeOffset? NotBeforeUtc { get; init; }

    /// <summary>截止时间（UTC）。</summary>
    public DateTimeOffset? DueAtUtc { get; init; }

    /// <summary>排序序号。</summary>
    public long SortOrder { get; init; }

    /// <summary>任务来源。</summary>
    public TaskOrigin? Origin { get; init; }

    /// <summary>创建者。</summary>
    public string? CreatedBy { get; init; }

    /// <summary>最后更新者。</summary>
    public string? UpdatedBy { get; init; }
}

/// <summary>更新任务请求（CAS：expectedVersion 不匹配抛/返回冲突）。可空字段表示“不更新”。</summary>
public sealed record UpdateTaskRequest
{
    public string? ParallelGroup { get; init; }
    public TaskDependencyEdit? Dependencies { get; init; }
    /// <summary>任务 ID。</summary>
    public required string TaskId { get; init; }

    /// <summary>期望的当前版本号（乐观并发）。</summary>
    public required int ExpectedVersion { get; init; }

    /// <summary>任务标题。</summary>
    public string? Title { get; init; }

    /// <summary>任务描述。</summary>
    public string? Description { get; init; }

    /// <summary>验收标准。</summary>
    public string? AcceptanceCriteria { get; init; }
    public TaskWritePlan? WritePlan { get; init; }

    /// <summary>优先级。</summary>
    public TaskPriority? Priority { get; init; }

    /// <summary>执行窗口。</summary>
    public TaskExecutionWindow? ExecutionWindow { get; init; }

    /// <summary>偏好 Agent ID。</summary>
    public string? PreferredAgentId { get; init; }

    public string? TaskType { get; init; }
    public WorkItemKind? WorkItemKind { get; init; }

    /// <summary>所属模块目录 ID（null = 不更新；清空用 ClearModule=true）。</summary>
    public string? ModuleId { get; init; }

    /// <summary>显式清除模块归属（设为未归类）；与 ModuleId 互斥。</summary>
    public bool ClearModule { get; init; }

    /// <summary>所属排期 / 里程碑 ID（null = 不更新；清空用 ClearMilestone=true）。</summary>
    public string? MilestoneId { get; init; }

    /// <summary>显式清除排期 / 里程碑归属；与 MilestoneId 互斥。</summary>
    public bool ClearMilestone { get; init; }

    /// <summary>结束结论（null = 不更新）；由问题转化等流程写入。</summary>
    public TaskResolution? Resolution { get; init; }

    /// <summary>问题单转化后的目标单 ID（null = 不更新）。</summary>
    public string? ConvertedToTaskId { get; init; }

    /// <summary>缺陷严重程度（null = 不更新）。</summary>
    public DefectSeverity? DefectSeverity { get; init; }

    /// <summary>显式清除缺陷严重程度；与 DefectSeverity 互斥。</summary>
    public bool ClearDefectSeverity { get; init; }
    public IReadOnlyList<string>? RequiredCapabilityIds { get; init; }
    public string? RequiredProviderId { get; init; }
    public string? RequiredModelId { get; init; }
    public bool? AllowAgentFallback { get; init; }
    public bool? AutoDispatchEnabled { get; init; }
    public string? DispatchPolicyTemplateId { get; init; }
    public string[]? VerificationRulePackIds { get; init; }

    /// <summary>最早可执行时间（UTC）。</summary>
    public DateTimeOffset? NotBeforeUtc { get; init; }

    /// <summary>截止时间（UTC）。</summary>
    public DateTimeOffset? DueAtUtc { get; init; }

    /// <summary>排序序号。</summary>
    public long? SortOrder { get; init; }

    /// <summary>最后更新者。</summary>
    public string? UpdatedBy { get; init; }
}

/// <summary>任务查询条件。</summary>
public sealed record TaskQuery
{
    public string? Query { get; init; }
    public string? ParentTaskId { get; init; }
    public DefectSeverity? DefectSeverity { get; init; }

    /// <summary>所属工作区 ID（必填）。</summary>
    public required string WorkspaceId { get; init; }

    /// <summary>按状态过滤。</summary>
    public WorkspaceTaskStatus? Status { get; init; }

    /// <summary>按 Agent 过滤。</summary>
    public string? AgentId { get; init; }

    /// <summary>按优先级过滤。</summary>
    public TaskPriority? Priority { get; init; }

    /// <summary>分页游标（可为空，首次查询不传）。</summary>
    public string? Cursor { get; init; }

    /// <summary>分页大小。</summary>
    public int Limit { get; init; } = 100;
}
