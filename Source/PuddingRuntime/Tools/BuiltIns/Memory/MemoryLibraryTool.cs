using System.Text.Json;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// 记忆图书馆检索工具：供主 Agent 主动检索用户历史记忆（档案、偏好、摘要、计划）。
/// </summary>
[Tool(
    id: "search_memory",
    name: "search_memory",
    description: "搜索用户的记忆图书馆，包括个人档案、偏好、对话摘要等。当需要回忆用户之前说过的话时使用此工具。",
    category: ToolCategory.Memory,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    CatalogPath = "记忆与会话/记忆图书馆", ShortDescription = "检索记忆")]
public sealed class MemoryLibraryTool : PuddingToolBase<SearchMemoryArgs>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private readonly IMemoryLibrary _memoryLibrary;

    public MemoryLibraryTool(IMemoryLibrary memoryLibrary) => _memoryLibrary = memoryLibrary;

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        SearchMemoryArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var query = args.Query;
        var book = args.Book;

        if (string.IsNullOrWhiteSpace(query))
            return ToolExecutionResult.Fail("query is required.");

        if (string.IsNullOrWhiteSpace(context.WorkspaceId) || string.IsNullOrWhiteSpace(context.AgentInstanceId))
            return ToolExecutionResult.Fail("当前会话缺少工作区或智能体，无法检索记忆。");
        var results = (await _memoryLibrary.SearchChaptersFtsScopedAsync(
            context.WorkspaceId, query, 24, ct, context.AgentInstanceId)).ToList();

        if (!string.IsNullOrWhiteSpace(book))
        {
            results = results
                .Where(r => string.Equals(r.BookTitle, book, StringComparison.OrdinalIgnoreCase)
                         || r.BookTitle.Contains(book, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var mappedResults = results
            .OrderByDescending(r => r.Score)
            .Take(5)
            .Select(r => new SearchMemoryItem(
                r.BookId, r.ChapterId, r.BookTitle,
                r.ChapterTitle,
                r.Snippet,
                r.Score,
                r.MatchSource))
            .ToList();

        return ToolExecutionResult.Ok(JsonSerializer.Serialize(new
        {
            query, book, results = mappedResults,
            next = mappedResults.Count > 0
                ? "使用 manage_memory 的 read_chapter 操作，按 chapter_id 查看正文。"
                : "未找到匹配的页面。请换用关键词或通过 query_session_logs 核实原始会话。"
        }, JsonOptions));
    }

    private sealed record SearchMemoryItem(
        string BookId,
        string? ChapterId,
        string Book,
        string? Chapter,
        string Snippet,
        double Score,
        string Source);
}

public sealed record SearchMemoryArgs
{
    [ToolParam("Search keywords or question for memory retrieval.")]
    public required string? Query { get; init; }

    [ToolParam("Optional book hint such as 用户档案 or 用户偏好.")]
    public string? Book { get; init; }
}
