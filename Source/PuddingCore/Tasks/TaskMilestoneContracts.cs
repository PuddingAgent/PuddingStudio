namespace PuddingCode.Tasks;

/// <summary>
/// 工作项排期 / 里程碑（时间维顶层归组容器，不混同于执行工单）。
/// 一批「需求 / 缺陷 / 任务」可划入同一排期，按里程碑汇总完成进度。
/// </summary>
public sealed record TaskMilestone
{
    public required string MilestoneId { get; init; }
    public required string WorkspaceId { get; init; }
    public required string Title { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset? TargetDateUtc { get; init; }
    /// <summary>状态：active / completed / archived。</summary>
    public required string Status { get; init; }
    public required long SortOrder { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>里程碑进度聚合（只读投影：按归属该里程碑的任务当前状态统计）。</summary>
public sealed record TaskMilestoneProgress
{
    public required string MilestoneId { get; init; }
    public required string WorkspaceId { get; init; }
    public required string Title { get; init; }
    public required string Status { get; init; }
    public DateTimeOffset? TargetDateUtc { get; init; }

    /// <summary>归属该里程碑的任务总数（含终态与非终态）。</summary>
    public required int TotalTasks { get; init; }

    /// <summary>已完成数（Status=Completed，或 CompletedAtUtc 非空的 Archived）。</summary>
    public required int CompletedTasks { get; init; }

    /// <summary>未完成且非终态的任务数（待规划 / 待办 / 进行中 / 阻塞等）。</summary>
    public required int OpenTasks { get; init; }

    /// <summary>其他终态数（Cancelled / Failed / Closed，以及未完成即归档的 Archived）。</summary>
    public required int OtherTerminalTasks { get; init; }

    /// <summary>完成百分比（0..100，四舍五入；TotalTasks=0 时为 0）。</summary>
    public required int PercentComplete { get; init; }

    /// <summary>按状态 wire 字符串分组的计数（仅包含出现过的状态）。</summary>
    public required IReadOnlyDictionary<string, int> StatusCounts { get; init; }
}

/// <summary>里程碑业务约束（存储层强制校验，失败抛 InvalidOperationException 错误码）。</summary>
public static class TaskMilestoneRules
{
    public const int MaxTitleLength = 120;
    public const int MaxDescriptionLength = 2000;

    public const string Active = "active";
    public const string Completed = "completed";
    public const string Archived = "archived";

    public const string DefaultStatus = Active;

    public static readonly IReadOnlyList<string> AllowedStatuses = [Active, Completed, Archived];

    public const string TitleRequired = "task_milestone_title_required";
    public const string TitleTooLong = "task_milestone_title_too_long";
    public const string DescriptionTooLong = "task_milestone_description_too_long";
    public const string StatusInvalid = "task_milestone_status_invalid";
    public const string NotFound = "task_milestone_not_found";
    public const string HasTasks = "task_milestone_has_tasks";

    public static bool IsAllowedStatus(string? status)
        => status is not null && AllowedStatuses.Contains(status, StringComparer.Ordinal);
}

/// <summary>工作项里程碑存储。按 workspace 隔离；排序按 SortOrder 升序、同序按创建时间。</summary>
public interface ITaskMilestoneStore
{
    Task<IReadOnlyList<TaskMilestone>> ListAsync(string workspaceId, CancellationToken ct = default);

    Task<TaskMilestone?> GetAsync(string workspaceId, string milestoneId, CancellationToken ct = default);

    /// <summary>创建里程碑。SortOrder 未指定时追加到末尾；status 未指定时 active。</summary>
    Task<TaskMilestone> CreateAsync(
        string workspaceId,
        string title,
        string? description = null,
        DateTimeOffset? targetDateUtc = null,
        string? status = null,
        long? sortOrder = null,
        CancellationToken ct = default);

    /// <summary>局部更新（null 表示不改该字段）；clearTargetDate=true 显式清空目标日期。</summary>
    Task<TaskMilestone> UpdateAsync(
        string workspaceId,
        string milestoneId,
        string? title = null,
        string? description = null,
        DateTimeOffset? targetDateUtc = null,
        bool clearTargetDate = false,
        string? status = null,
        long? sortOrder = null,
        CancellationToken ct = default);

    /// <summary>删除里程碑；不存在返回 false。任务上的 milestone_id 引用清理由任务挂接层负责。</summary>
    Task<bool> DeleteAsync(string workspaceId, string milestoneId, CancellationToken ct = default);

    /// <summary>里程碑进度聚合；里程碑不存在返回 null。</summary>
    Task<TaskMilestoneProgress?> GetProgressAsync(string workspaceId, string milestoneId, CancellationToken ct = default);
}
