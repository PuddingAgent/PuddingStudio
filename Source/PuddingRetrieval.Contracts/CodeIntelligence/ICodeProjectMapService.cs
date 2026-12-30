namespace PuddingCodeIntelligence.Contracts;

/// <summary>
/// <c>project_map</c> 的目录树模型（原先工具内的私有嵌套类，搬出来才能被服务与工具共用）。
/// </summary>
public sealed class ProjectMapNode
{
    public string Name { get; set; } = "";
    public bool IsRoot { get; set; }
    public List<ProjectMapFileEntry> Files { get; set; } = [];
    public List<ProjectMapNode> Children { get; set; } = [];
    public int TotalFileCount { get; set; }
}

public sealed class ProjectMapFileEntry
{
    public string Name { get; set; } = "";
    public List<string> Types { get; set; } = [];
    public int TotalTypeCount { get; set; }
}

/// <summary><c>project_map</c> 的结构化结果：只回答「目录里有什么」，不回答「怎么排版」。</summary>
public sealed record ProjectMapOutcome(
    bool Success,
    string? Error,
    string? RootPath,
    int Depth,
    ProjectMapNode? Root)
{
    public static ProjectMapOutcome Failed(string error) => new(false, error, null, 0, null);
}

/// <summary>
/// <c>project_map</c> 的数据获取层：解析根路径、按深度遍历目录、对每个 .cs 文件取顶层类型。
/// 排版（树形文本与 JSON 投影）留在工具层。
/// </summary>
public interface ICodeProjectMapService
{
    public const int MaxTopLevelTypes = 3;

    public const int MaxFilesPerDir = 50;

    Task<ProjectMapOutcome> BuildAsync(
        string? projectPath,
        string? workingDirectory,
        int? depth,
        CancellationToken cancellationToken);
}
