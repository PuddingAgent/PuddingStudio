namespace PuddingCode.Tasks;

/// <summary>
/// 工作项模块目录（单归属多级树，最多 <see cref="TaskModuleRules.MaxDepth"/> 层）。
/// 空间维归组：每张单据最多归属一个模块；<see cref="DefaultWriteScopes"/> 是与代码目录绑定的默认写入范围。
/// </summary>
public sealed record TaskModule
{
    public required string ModuleId { get; init; }
    public required string WorkspaceId { get; init; }
    /// <summary>父模块 ID；null = 顶层模块。</summary>
    public string? ParentModuleId { get; init; }
    public required string Name { get; init; }
    public string? Icon { get; init; }
    public required long SortOrder { get; init; }
    /// <summary>默认写入范围（相对仓库根的目录列表，可为空）。</summary>
    public required IReadOnlyList<string> DefaultWriteScopes { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>任务模块目录的业务约束（存储层强制校验，失败抛 <see cref="InvalidOperationException"/> 错误码）。</summary>
public static class TaskModuleRules
{
    /// <summary>模块树最大深度（根节点深度为 1）。</summary>
    public const int MaxDepth = 5;

    /// <summary>模块名称最大长度。</summary>
    public const int MaxNameLength = 120;

    public const string NameRequired = "task_module_name_required";
    public const string NameTooLong = "task_module_name_too_long";
    public const string NotFound = "task_module_not_found";
    public const string ParentNotFound = "task_module_parent_not_found";
    public const string DepthExceeded = "task_module_depth_exceeded";
    public const string Cycle = "task_module_cycle";
    public const string HasChildren = "task_module_has_children";
    public const string HasTasks = "task_module_has_tasks";
}

/// <summary>
/// 模块目录存储。模块树按 workspace 隔离；排序按 SortOrder 升序、同序按创建时间。
/// </summary>
public interface ITaskModuleStore
{
    /// <summary>列出工作区全部模块（扁平列表，含父指针；调用方自行组装树）。</summary>
    Task<IReadOnlyList<TaskModule>> ListAsync(string workspaceId, CancellationToken ct = default);

    Task<TaskModule?> GetAsync(string workspaceId, string moduleId, CancellationToken ct = default);

    /// <summary>创建模块。SortOrder 未指定（null）时追加到同级末尾。</summary>
    Task<TaskModule> CreateAsync(
        string workspaceId,
        string name,
        string? parentModuleId = null,
        string? icon = null,
        long? sortOrder = null,
        IReadOnlyList<string>? defaultWriteScopes = null,
        CancellationToken ct = default);

    /// <summary>
    /// 更新模块。<paramref name="parentModuleId"/> 与 <paramref name="changeParent"/>：
    /// changeParent=false 表示不改父；为 true 时 parentModuleId=null 表示提升为顶层。
    /// </summary>
    Task<TaskModule> UpdateAsync(
        string workspaceId,
        string moduleId,
        string? name = null,
        string? icon = null,
        long? sortOrder = null,
        IReadOnlyList<string>? defaultWriteScopes = null,
        bool changeParent = false,
        string? parentModuleId = null,
        CancellationToken ct = default);

    /// <summary>删除模块；仍有子模块或仍有任务引用时拒绝（fail-closed，不自动改挂）。</summary>
    Task<bool> DeleteAsync(string workspaceId, string moduleId, CancellationToken ct = default);
}
