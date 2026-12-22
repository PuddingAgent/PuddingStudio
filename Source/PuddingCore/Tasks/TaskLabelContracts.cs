namespace PuddingCode.Tasks;

/// <summary>
/// 工作项彩色标签（性质维多选：跨模块标注横切特征，如 安全红线 / 前端 UI / 回归退化）。
/// 与模块目录（单归属空间维）正交：一张单据可贴多个标签、同一标签可用于多张单据。
/// </summary>
public sealed record TaskLabel
{
    public required string LabelId { get; init; }
    public required string WorkspaceId { get; init; }
    public required string Name { get; init; }
    /// <summary>明暗双主题语义色令牌（见 <see cref="TaskLabelRules.AllowedColorTokens"/>，小写）。</summary>
    public required string ColorToken { get; init; }
    public required long SortOrder { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>工作项标签的业务约束（存储层强制校验，失败抛 <see cref="InvalidOperationException"/> 错误码）。</summary>
public static class TaskLabelRules
{
    /// <summary>标签名称最大长度。</summary>
    public const int MaxNameLength = 60;

    /// <summary>默认语义色（未指定 colorToken 时使用）。</summary>
    public const string DefaultColorToken = "gray";

    /// <summary>允许的语义色令牌集合（小写，明暗双主题由前端映射）。</summary>
    public static readonly IReadOnlyList<string> AllowedColorTokens =
    [
        "gray", "red", "orange", "amber", "green", "teal", "blue", "purple", "pink",
    ];

    public const string NameRequired = "task_label_name_required";
    public const string NameTooLong = "task_label_name_too_long";
    public const string NameDuplicate = "task_label_name_duplicate";
    public const string ColorInvalid = "task_label_color_invalid";
    public const string NotFound = "task_label_not_found";
    public const string TaskNotFound = "task_label_task_not_found";

    public static bool IsAllowedColor(string? token)
        => token is not null && AllowedColorTokens.Contains(token, StringComparer.Ordinal);
}

/// <summary>
/// 工作项标签存储。标签按 workspace 隔离；排序按 SortOrder 升序、同序按创建时间。
/// 名称在同一工作区内不区分大小写唯一。
/// </summary>
public interface ITaskLabelStore
{
    /// <summary>列出工作区全部标签。</summary>
    Task<IReadOnlyList<TaskLabel>> ListAsync(string workspaceId, CancellationToken ct = default);

    Task<TaskLabel?> GetAsync(string workspaceId, string labelId, CancellationToken ct = default);

    /// <summary>创建标签。SortOrder 未指定（null）时追加到末尾；colorToken 未指定时用默认灰色。</summary>
    Task<TaskLabel> CreateAsync(
        string workspaceId,
        string name,
        string? colorToken = null,
        long? sortOrder = null,
        CancellationToken ct = default);

    /// <summary>更新标签（局部更新：null 表示不改该字段）。</summary>
    Task<TaskLabel> UpdateAsync(
        string workspaceId,
        string labelId,
        string? name = null,
        string? colorToken = null,
        long? sortOrder = null,
        CancellationToken ct = default);

    /// <summary>删除标签，同时清理其全部任务关联；标签不存在返回 false。</summary>
    Task<bool> DeleteAsync(string workspaceId, string labelId, CancellationToken ct = default);

    /// <summary>列出某张任务已贴的标签（按 SortOrder 升序）。</summary>
    Task<IReadOnlyList<TaskLabel>> ListForTaskAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct = default);

    /// <summary>
    /// 整组替换某张任务的标签集合（幂等）。
    /// 任务不存在抛 <see cref="TaskLabelRules.TaskNotFound"/>；任一 labelId 不属于本工作区抛 <see cref="TaskLabelRules.NotFound"/>。
    /// </summary>
    Task<IReadOnlyList<TaskLabel>> SetTaskLabelsAsync(
        string workspaceId,
        string taskId,
        IReadOnlyCollection<string> labelIds,
        CancellationToken ct = default);
}
