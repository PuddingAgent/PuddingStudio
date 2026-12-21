using System.Text;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools;

/// <summary>主智能体只看常用工具的极简用途与当前可见的一级目录。执行契约始终取自原始定义。</summary>
internal static class MainAgentToolBriefs
{
    private const int MaxRootHints = 24;

    internal static string PathOf(ToolDescriptor tool) => !string.IsNullOrWhiteSpace(tool.CatalogPath)
        ? tool.CatalogPath
        : tool.SourceKind switch
        {
            "MCP" => "扩展工具/MCP",
            "Plugin" => "扩展工具/插件",
            _ => $"其他工具/{tool.Category}",
        };

    internal static bool CanReadGuidance(ContextRequest request) =>
        request.LoadedToolIds?.Contains("agent_skill") == true ||
        (request.LoadedToolIds?.Contains(ToolExposurePlanner.SearchToolId) == true &&
         request.ToolCatalog?.Any(t => t.Name.Equals("agent_skill", StringComparison.OrdinalIgnoreCase)) == true);

    internal static string Build(IEnumerable<(string Id, string? Purpose, string? Path)> catalog, IReadOnlySet<string> loaded)
    {
        var tools = catalog.DistinctBy(t => t.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        if (tools.Length == 0) return "当前无可用工具。";
        if (!loaded.Contains(ToolExposurePlanner.SearchToolId) ||
            !tools.Any(t => t.Id.Equals(ToolExposurePlanner.SearchToolId, StringComparison.OrdinalIgnoreCase)))
            return "直接使用本轮已提供的函数。";

        var common = tools.Where(t => ToolExposurePlanner.MainToolIds.Contains(t.Id))
            .OrderBy(t => t.Id, StringComparer.OrdinalIgnoreCase);
        var roots = tools.Select(t => t.Path?.Split('/', 2)[0] ?? "其他工具")
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).Take(MaxRootHints + 1).ToArray();
        return new StringBuilder()
            .Append("常用 ").AppendJoin("、", common.Select(t => t.Purpose is { Length: > 0 and <= 32 } label
                && !label.Any(char.IsControl) ? $"{t.Id} {label}" : t.Id)).AppendLine()
            .Append("分类 ").AppendJoin("、", roots.Take(MaxRootHints))
            .AppendLine(roots.Length > MaxRootHints ? "（更多分类用 action=list）" : "")
            .Append("优先用专用工具。只能直接调用本轮提供完整定义的函数，目录和历史记录不代表已加载。")
            .Append("search_tools(action=list) 加 path 逐层浏览，不加载。缺少定义时先单独用 search_tools(query=工具名或用途词)，")
            .Append("按 loaded_tool_ids 确认加载结果，下轮按完整定义调用。用 action=loaded 核对当前列表。")
            .ToString();
    }
}
