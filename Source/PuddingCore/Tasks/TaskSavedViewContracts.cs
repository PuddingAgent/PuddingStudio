namespace PuddingCode.Tasks;

/// <summary>
/// 用户收藏的自定义任务组合筛选视图（左侧导航栏快捷入口）。
/// 按 workspace + owner 隔离；filter_json 按组合筛选条件的 JSON 原样保存，本层不解释其语义。
/// </summary>
public sealed record TaskSavedView
{
    public required string ViewId { get; init; }
    public required string WorkspaceId { get; init; }

    /// <summary>视图属主（用户 / 智能体标识）；同 workspace 下按 owner 隔离可见性与重名校验。</summary>
    public required string OwnerId { get; init; }

    public required string Name { get; init; }

    /// <summary>组合筛选条件的 JSON 文本（原样保存，只校验是合法 JSON）。</summary>
    public required string FilterJson { get; init; }

    public required long SortOrder { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>收藏视图业务约束（存储层强制校验，失败抛 InvalidOperationException 错误码）。</summary>
public static class TaskSavedViewRules
{
    public const int MaxNameLength = 120;
    public const int MaxOwnerIdLength = 128;
    public const int MaxFilterJsonLength = 4000;

    public const string OwnerRequired = "task_saved_view_owner_required";
    public const string OwnerTooLong = "task_saved_view_owner_too_long";
    public const string NameRequired = "task_saved_view_name_required";
    public const string NameTooLong = "task_saved_view_name_too_long";
    public const string NameDuplicate = "task_saved_view_name_duplicate";
    public const string FilterRequired = "task_saved_view_filter_required";
    public const string FilterTooLong = "task_saved_view_filter_too_long";
    public const string FilterInvalidJson = "task_saved_view_filter_invalid_json";
    public const string NotFound = "task_saved_view_not_found";
}

/// <summary>
/// 收藏视图存储。按 workspace + owner 隔离；
/// 列表按 SortOrder 升序、同序按创建时间、再按 ViewId 确定性排序。
/// </summary>
public interface ITaskSavedViewStore
{
    /// <summary>列出某工作区某属主的全部收藏视图。</summary>
    Task<IReadOnlyList<TaskSavedView>> ListAsync(string workspaceId, string ownerId, CancellationToken ct = default);

    Task<TaskSavedView?> GetAsync(string workspaceId, string viewId, CancellationToken ct = default);

    /// <summary>创建收藏视图。同 owner 下名称不区分大小写唯一；filterJson 必须是合法 JSON。</summary>
    Task<TaskSavedView> CreateAsync(
        string workspaceId,
        string ownerId,
        string name,
        string filterJson,
        long? sortOrder = null,
        CancellationToken ct = default);

    /// <summary>局部更新（null 表示不改该字段）；视角不存在抛 NotFound 错误码。</summary>
    Task<TaskSavedView> UpdateAsync(
        string workspaceId,
        string viewId,
        string? name = null,
        string? filterJson = null,
        long? sortOrder = null,
        CancellationToken ct = default);

    /// <summary>删除收藏视图；不存在返回 false。</summary>
    Task<bool> DeleteAsync(string workspaceId, string viewId, CancellationToken ct = default);
}
