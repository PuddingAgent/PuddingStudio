using System.Text.Json;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingMemoryEngine.Data;
using PuddingRuntime.Services.Tools.Handlers;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// 记忆工具编排器：只负责 action 分发，具体逻辑委托给 Handler。
/// Agent 自有 Memory 库写入属低风险自治操作，经用户指示（2026-08-27）归类 AutoAllowed 免运行时审批。
/// </summary>
[Tool(
    id: "manage_memory",
    name: "manage_memory",
    description: "管理记忆图书馆结构。action: read_chapter（按 chapter_id 读取正文）|pin_chapter（星标）|unpin_chapter（取消星标）|list_books|create_book|update_book（改书名/书摘要，传 book_id+title/summary）|delete_book|list_chapters|add_chapter|update_chapter（传 book_id 可把章节移到另一本书）|delete_chapter|add_pointer|list_pointers|add_relation|list_relations|get_related|dedup_report|merge_chapters。章节支持设置 scene（场景）/ constraints（约束）/ tags（标签）和 source_reference（引用来源），用于溯源核实和知识图谱关联。",
    category: ToolCategory.Memory,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ConcurrencySafe,
    CatalogPath = "记忆与会话/记忆图书馆", ShortDescription = "管理记忆图书馆")]
public sealed class ManageMemoryTool : PuddingToolBase<ManageMemoryArgs>
{
    /// <summary>支持的 action 白名单，与下方 switch 分支一一对应；未知 action 一律 fail-closed。</summary>
    private static readonly string[] SupportedActions = new[]
    {
        "read_chapter", "pin_chapter", "unpin_chapter",
        "list_books", "create_book", "update_book", "delete_book",
        "list_chapters", "add_chapter", "update_chapter", "delete_chapter",
        "add_pointer", "list_pointers",
        "add_relation", "list_relations", "get_related",
        "dedup_report", "merge_chapters",
    };

    private readonly IMemoryLibrary _lib;
    private readonly ILogger<ManageMemoryTool> _logger;
    private readonly BookHandler _bookHandler;
    private readonly ChapterHandler _chapterHandler;
    private readonly ReferenceHandler _referenceHandler;
    private readonly GraphHandler _graphHandler;
    private readonly DedupHandler _dedupHandler;

    public ManageMemoryTool(
        IMemoryLibrary lib,
        ILogger<ManageMemoryTool> logger,
        BookHandler bookHandler,
        ChapterHandler chapterHandler,
        ReferenceHandler referenceHandler,
        GraphHandler graphHandler,
        DedupHandler dedupHandler)
    {
        _lib = lib;
        _logger = logger;
        _bookHandler = bookHandler;
        _chapterHandler = chapterHandler;
        _referenceHandler = referenceHandler;
        _graphHandler = graphHandler;
        _dedupHandler = dedupHandler;
    }

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        ManageMemoryArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var root = BuildRoot(args, context);
        // T01：action 归一化（去空白 + 小写），并在进入任何写路径之前做白名单校验，
        // 未知 action 一律 fail-closed，不得以成功结果返回错误语义。
        var action = (root.GetOptionalString("action") ?? "list_books").Trim().ToLowerInvariant();
        var workspaceId = context.WorkspaceId;

        if (Array.IndexOf(SupportedActions, action) < 0)
        {
            _logger.LogWarning("[ManageMemory] Rejected unknown action={Action}", action);
            return ToolExecutionResult.Fail(
                $"Unknown memory action '{action}'. Supported actions: {string.Join(", ", SupportedActions)}.");
        }

        try
        {
            if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(context.AgentInstanceId))
                return ToolExecutionResult.Fail("当前会话缺少工作区或智能体，无法管理记忆。");
            var shelf = new AgentShelf(_lib, workspaceId, context.AgentInstanceId);
            const string missing = "当前记忆库中没有此页面，请先用 search_memory 核实编号。";
            foreach (var id in new[] { args.ChapterId, args.SourceChapterId, args.TargetChapterId })
                if (!string.IsNullOrWhiteSpace(id) && !await shelf.ChapterAsync(id, ct))
                    return ToolExecutionResult.Fail(missing);
            foreach (var id in new[] { args.BookId, args.SourceBookId, args.TargetBookId })
                if (!string.IsNullOrWhiteSpace(id) && !await shelf.BookAsync(id, ct))
                    return ToolExecutionResult.Fail(missing);
            if (action == "delete_book" && !await shelf.WholeBookAsync(args.BookId ?? "", ct) ||
                action == "merge_chapters" && (!await shelf.WholeBookAsync(args.SourceBookId ?? "", ct) ||
                    !await shelf.WholeBookAsync(args.TargetBookId ?? "", ct)))
                return ToolExecutionResult.Fail(missing);
            if (action == "add_pointer" &&
                (string.Equals(args.Title, "chapter", StringComparison.OrdinalIgnoreCase) && !await shelf.ChapterAsync(args.Content ?? "", ct) ||
                 string.Equals(args.Title, "book", StringComparison.OrdinalIgnoreCase) && !await shelf.BookAsync(args.Content ?? "", ct)))
                return ToolExecutionResult.Fail(missing);
            if (action == "create_book")
            {
                var owner = await shelf.OwnerAsync(ct);
                if (!string.IsNullOrWhiteSpace(args.LibraryId) && args.LibraryId != owner &&
                    !(await _lib.ListLibrariesAsync(workspaceId, ct)).Any(l => l.LibraryId == args.LibraryId && l.AgentId == shelf.Agent))
                    return ToolExecutionResult.Fail(missing);
                if (string.IsNullOrWhiteSpace(args.LibraryId)) root = BuildRoot(args with { LibraryId = owner }, context);
            }
            if (action == "add_chapter" && !string.IsNullOrWhiteSpace(args.BookId))
            {
                var book = await _lib.GetBookReadOnlyAsync(args.BookId, ct);
                if (book == null || (await _lib.GetLibraryAsync(book.LibraryId, ct))?.AgentId != shelf.Agent)
                    return ToolExecutionResult.Fail("请先在当前智能体的图书馆中建立页面。");
            }
            if (action is "pin_chapter" or "unpin_chapter" or "read_chapter")
            {
                if (string.IsNullOrWhiteSpace(args.ChapterId)) return ToolExecutionResult.Fail("请提供 chapter_id。");
                var page = await _lib.GetChapterAsync(args.ChapterId, ct);
                if (page == null) return ToolExecutionResult.Fail(missing);
                if (action != "read_chapter")
                    page = await _lib.UpdateChapterImportanceAsync(page.ChapterId, action == "pin_chapter" ? .95 : .5, ct);
                return ToolExecutionResult.Ok(JsonSerializer.Serialize(new
                {
                    status = "ok", action, page.BookId, page.ChapterId, page.Title, page.Importance,
                    content = page.Content.Length > 12000 ? page.Content[..12000] + "…" : page.Content,
                    page.SourceMessageId, page.SourceSessionId
                }));
            }
            var result = action switch
            {
                // ── Book 操作 ──
                "list_books" => await _bookHandler.ListBooksAsync(workspaceId, shelf, ct),
                "create_book" => await _bookHandler.CreateBookAsync(root, workspaceId, ct),
                "update_book" => await _bookHandler.UpdateBookAsync(
                    root.GetOptionalString("book_id") ?? "", root, ct),
                "delete_book" => await _bookHandler.DeleteBookAsync(
                    root.GetOptionalString("book_id") ?? "", ct),

                // ── Chapter 操作 ──
                "list_chapters" => await _chapterHandler.ListChaptersAsync(
                    root.GetOptionalString("book_id") ?? "",
                    root.GetBoolean("include_history", false), shelf, ct),
                "add_chapter" => await _chapterHandler.AddChapterAsync(
                    root, root.GetOptionalString("book_id") ?? "", ct),
                "update_chapter" => await _chapterHandler.UpdateChapterAsync(root, ct),
                "delete_chapter" => await _chapterHandler.DeleteChapterAsync(
                    root.GetOptionalString("chapter_id") ?? "", ct),

                // ── Pointer 操作 ──
                "add_pointer" => await _referenceHandler.AddPointerAsync(root, ct),
                "list_pointers" => await _referenceHandler.ListPointersAsync(root, workspaceId, shelf, ct),

                // ── Relation 操作 ──
                "add_relation" => await _graphHandler.AddRelationAsync(root, ct),
                "list_relations" => await _graphHandler.ListRelationsAsync(root, shelf, ct),
                "get_related" => await _graphHandler.GetRelatedAsync(root, shelf, ct),

                // ── Dedup 操作 ──
                "dedup_report" => await _dedupHandler.DedupReportAsync(workspaceId, shelf, ct),
                "merge_chapters" => await _dedupHandler.MergeChaptersAsync(
                    root.GetOptionalString("source_book_id") ?? "",
                    root.GetOptionalString("target_book_id") ?? "", ct),

                // ── 未知 action：上方白名单已拦截，此分支不可达 ──
                _ => throw new InvalidOperationException($"Unknown memory action '{action}'.")
            };

            return ToolExecutionResult.Ok(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // T01：取消不是业务错误，必须向上传播，不得被吞成失败结果。
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ManageMemory] Failed action={Action}", action);

            // Phase 0: 将底层异常包装为友好错误信息，避免泄露原始 SQL 错误
            var friendlyMessage = ex switch
            {
                Microsoft.Data.Sqlite.SqliteException sqliteEx =>
                    $"数据库操作失败 (action={action})。ErrorCode={sqliteEx.ErrorCode}，Message={sqliteEx.Message}。如果操作是创建或添加，请先使用 list_books / list_chapters 检查是否已存在同名记录。",
                InvalidOperationException =>
                    $"操作无效 (action={action})：{ex.Message}",
                _ =>
                    $"操作失败 (action={action})：{ex.Message}"
            };

            // T01：业务失败必须以 Success=false 返回，避免调用方把错误当成功。
            return ToolExecutionResult.Fail(friendlyMessage);
        }
    }

    private static JsonElement BuildRoot(ManageMemoryArgs args, ToolExecutionContext context)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["action"] = args.Action,
            ["book_id"] = args.BookId,
            ["include_history"] = args.IncludeHistory,
            ["library_id"] = args.LibraryId,
            ["title"] = args.Title,
            ["content"] = args.Content,
            ["summary"] = args.Summary,
            ["chapter_id"] = args.ChapterId,
            ["source_type"] = args.SourceType,
            ["source_id"] = args.SourceId,
            ["tags"] = args.Tags,
            ["chapter_order"] = args.ChapterOrder,
            ["source_reference"] = args.SourceReference,
            ["reference_type"] = args.ReferenceType,
            ["scene"] = args.Scene,
            ["constraints"] = args.Constraints,
            ["source_chapter_id"] = args.SourceChapterId,
            ["target_chapter_id"] = args.TargetChapterId,
            ["relation_type"] = args.RelationType,
            ["description"] = args.Description,
            ["weight"] = args.Weight,
            ["depth"] = args.Depth,
            ["min_weight"] = args.MinWeight,
            ["source_book_id"] = args.SourceBookId,
            ["target_book_id"] = args.TargetBookId,
        };

        if (!string.IsNullOrWhiteSpace(context.AgentInstanceId))
            values["agent_instance_id"] = context.AgentInstanceId;

        return JsonSerializer.SerializeToElement(values);
    }
}
