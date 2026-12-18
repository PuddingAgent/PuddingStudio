namespace PuddingCode.Runtime;

/// <summary>
/// 工作区项目基路径（ProjectBasePath）内存缓存。
/// 供 Singleton 执行环境与运行时服务以 O(1) 同步读取工作区配置的项目目录，
/// 并在 CRUD 保存或启动初始化后同步刷新。
/// </summary>
public interface IWorkspaceProjectRootCache
{
    /// <summary>尝试从缓存读取工作区已配置的 ProjectBasePath（命中且为 null 表示明确使用默认托管目录）。</summary>
    bool TryGet(string workspaceId, out string? projectBasePath);

    /// <summary>写入或更新工作区的 ProjectBasePath（空/空白规整为 null）。</summary>
    void Set(string workspaceId, string? projectBasePath);

    /// <summary>从缓存移除已删除工作区的条目。</summary>
    void Remove(string workspaceId);

    /// <summary>全量替换为最新的工作区路径映射（启动预热时调用）。</summary>
    void ReplaceAll(IReadOnlyDictionary<string, string?> entries);
}

/// <summary>
/// 工作区「项目基路径」解析器。
/// 保持 <see cref="PuddingCode.Configuration.PuddingDataPaths.WorkspaceRoot(string)"/> 固定指向平台托管数据目录不变，
/// 本解析器返回 <c>ProjectBasePath ?? PuddingDataPaths.WorkspaceRoot(workspaceId)</c>。
/// </summary>
public interface IWorkspaceProjectRootResolver
{
    /// <summary>
    /// 解析指定工作区的生效项目根目录：若工作区配置了非空 <c>ProjectBasePath</c> 则返回该路径，
    /// 否则回退到 <c>PuddingDataPaths.WorkspaceRoot(workspaceId)</c>。
    /// </summary>
    string ResolveProjectRoot(string workspaceId);

    /// <summary>获取工作区显式配置的 ProjectBasePath；未配置时返回 null。</summary>
    string? TryGetConfiguredProjectBasePath(string workspaceId);
}
