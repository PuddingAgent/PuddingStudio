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

        // Tier 1：核心工具（名称 + 极简短描述）
        var core = tools.Where(t => ToolExposurePlanner.MainToolIds.Contains(t.Id))
            .OrderBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // Tier 2：常用工具（仅暴露名称，不带短描述，也不自动加载 Schema）
        var common = tools.Where(t => !ToolExposurePlanner.MainToolIds.Contains(t.Id)
                && ToolExposurePlanner.MainCommonToolIds.Contains(t.Id))
            .OrderBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // Tier 3：其他非常用工具（仅暴露一级工具族名称）
        var otherRoots = tools
            .Where(t => !ToolExposurePlanner.MainToolIds.Contains(t.Id)
                && !ToolExposurePlanner.MainCommonToolIds.Contains(t.Id))
            .Select(t => t.Path?.Split('/', 2)[0] ?? "其他工具")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .Take(MaxRootHints + 1)
            .ToArray();

        var sb = new StringBuilder()
            .Append("核心 ").AppendJoin("、", core.Select(t => t.Purpose is { Length: > 0 and <= 32 } label
                && !label.Any(char.IsControl) ? $"{t.Id} {label}" : t.Id)).AppendLine();
        if (common.Length > 0)
            sb.Append("常用 ").AppendJoin(", ", common.Select(t => t.Id)).AppendLine();
        if (otherRoots.Length > 0)
            sb.Append("其他分类 ").AppendJoin("、", otherRoots.Take(MaxRootHints))
              .AppendLine(otherRoots.Length > MaxRootHints ? "（更多分类用 action=list）" : "");
        return sb
            .Append("优先用专用工具。只能直接调用本轮提供完整定义的函数，列表和历史记录不代表已加载。")
            .Append("已知工具名直接 search_tools(query=工具名) 加载；未知工具用 action=list(可加 path 或 names_only=true 仅看工具名) 浏览，或传 1~2 个中英文场景词单独搜索（勿与已知工具名混搜）。")
            .Append("按 loaded_tool_ids 确认加载结果，下轮按完整定义调用。用 action=loaded 核对当前列表。")
            .ToString();
    }
}
