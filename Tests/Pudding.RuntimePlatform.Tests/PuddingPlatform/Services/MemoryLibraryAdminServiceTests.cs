using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Controllers.Api;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class MemoryLibraryAdminServiceTests
{
    [TestMethod]
    public async Task QuickSearch_FiltersBeforeGroupLimit_AndReturnsOnlyScopedActiveNotes()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        var api = new MemoryNotesController(scope.Factory);
        async Task<string> Create(string workspace, string agent, string title, string content, double importance)
        {
            var library = await scope.Service.EnsureDefaultLibraryAsync(workspace, agent);
            var book = await scope.Library.CreateBookAsync(library.LibraryId, "Book", "");
            var note = await scope.Library.AddChapterAsync(book.BookId, title, content);
            await scope.Library.UpdateChapterImportanceAsync(note.ChapterId, importance);
            return note.ChapterId;
        }
        var important = await Create("ws", "a", "决定", new string('x', 400) + "记忆_API%", .7);
        await Create("ws", "a", "资料", "记忆_API%", .6);
        var title = await Create("ws", "a", "记忆_API%", "说明", .5);
        await Create("ws", "b", "记忆_API%", "另一个智能体", .9);
        await Create("other", "a", "记忆_API%", "另一个工作区", .9);
        await Create("ws", "a", "记忆-API", "通配符", .9);
        var archived = await Create("ws", "a", "记忆_API%", "已归档", .9);
        await scope.Service.ArchiveChapterAsync("ws", "a", archived);
        var hits = (await api.Search("ws", "a", new("记忆_api%", 1), default)).Value!;
        Assert.HasCount(2, hits);
        Assert.AreEqual(important, hits.Single(h => h.Important).ChapterId);
        Assert.AreEqual(title, hits.Single(h => !h.Important).ChapterId);
        StringAssert.Contains(hits[0].Snippet, "记忆_API%");
        Assert.IsLessThan(200, hits[0].Snippet.Length);
        Assert.IsInstanceOfType<BadRequestResult>((await api.Search("ws", "a", new(" "), default)).Result);
    }

    [TestMethod]
    public async Task VirtualRootsAndNestedEditablePagesHaveScopedContentAndBacklinks()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        var lib = await scope.Service.EnsureDefaultLibraryAsync("ws", "a");
        await scope.Service.GetSourcesAsync("ws", "a", "tree_node", lib.LibraryId);
        await scope.Service.GetPointersAsync("ws", "a", "tree_node", lib.LibraryId + ":unmounted-books");
        var api = new MemoryNotesController(scope.Factory);
        static MemoryNotesController.NotebookPage Page(IActionResult result) =>
            (MemoryNotesController.NotebookPage)((OkObjectResult)result).Value!;
        var root = Page(await api.SavePage("ws", "a", "library", lib.LibraryId, new("主页", "介绍", lib.UpdatedAt), default));
        var node = await scope.Library.CreateTreeNodeAsync("ws", root.Id, null, "目录", null, "category");
        var folder = Page(await api.ReadPage("ws", "a", "node", node.NodeId, default));
        await api.SavePage("ws", "a", "node", folder.Id, new("目录改名", "笔记", folder.UpdatedAt), default);
        var book = Page(await api.AddPage("ws", "a", "node", folder.Id, new("项目", "# 决策"), default));
        var page = Page(await api.AddPage("ws", "a", "note", book.Id, new("方案", "草稿"), default));
        var legacy = await scope.Library.CreateBookAsync(lib.LibraryId, "旧笔记本", "");
        var old = Page(await api.ReadPage("ws", "a", "book", legacy.BookId, default));
        Assert.AreEqual("新笔记本", Page(await api.SavePage("ws", "a", "book", legacy.BookId,
            new("新笔记本", "更新", old.UpdatedAt), default)).Title);
        var sub = Page(await api.AddPage("ws", "a", "note", page.Id, new("结论", "正文"), default));
        var updated = Page(await api.SavePage("ws", "a", "note", sub.Id, new("结论更新", "**WinUI**", sub.UpdatedAt), default));
        Assert.IsInstanceOfType<ConflictResult>(await api.SavePage("ws", "a", "note", sub.Id, new("旧稿", "", sub.UpdatedAt), default));
        Assert.AreEqual("**WinUI**", Page(await api.ReadPage("ws", "a", "note", sub.Id, default)).Content);
        Assert.IsInstanceOfType<NotFoundResult>(await api.ReadPage("ws", "b", "note", updated.Id, default));
        var outline = (List<MemoryNotesController.NotebookPage>)((OkObjectResult)await api.Outline("ws", "a", default)).Value!;
        Assert.AreEqual(page.Id, outline.Single(x => x.Id == sub.Id).ParentId);
        Assert.AreEqual(folder.Id, outline.Single(x => x.Id == book.Id).ParentId);
        Assert.IsTrue(outline.All(x => x.Content == null));
        Assert.IsInstanceOfType<OkObjectResult>(await api.Important("ws", "a", sub.Id, new(true), default));
        Assert.IsTrue(JsonSerializer.Serialize(((OkObjectResult)await api.Counts("ws", default)).Value).Contains("\"Important\":1"));
        Assert.IsInstanceOfType<OkObjectResult>(await api.Pages("ws", "a", true, 0, default));
        await api.Important("ws", "a", sub.Id, new(false), default);
        var sibling = Page(await api.AddPage("ws", "a", "book", legacy.BookId, new("其他", "正文"), default));
        Assert.IsInstanceOfType<NotFoundResult>(await api.LinkPages("ws", "b", sibling.Id, sub.Id, default));
        await api.LinkPages("ws", "a", sibling.Id, sub.Id, default);
        Assert.IsTrue(JsonSerializer.Serialize(((OkObjectResult)await api.Links("ws", "a", sub.Id, default)).Value).Contains(sibling.Id));
        await using var db = scope.Factory.CreateDbContext();
        var edge = await db.ChapterRelations.SingleAsync(e => e.RelationType == "manual");
        Assert.IsInstanceOfType<OkObjectResult>(await api.Unlink("ws", "a", sub.Id, edge.RelationId, default));
        Assert.AreEqual(2, await db.ChapterRelations.CountAsync(r => r.RelationType == "subpage"));
        Assert.IsFalse(await db.ChapterRelations.AnyAsync(r => r.RelationType == "manual"));
        await scope.Service.UpdateChapterAsync("ws", "a", sub.Id, new("新标题", "内容", .5));
        Assert.AreEqual("新标题", Page(await api.ReadPage("ws", "a", "note", sub.Id, default)).Title);
        await scope.Service.ArchiveChapterAsync("ws", "a", sub.Id);
        Assert.IsInstanceOfType<NotFoundResult>(await api.ReadPage("ws", "a", "note", sub.Id, default));
    }

    [TestMethod]
    public async Task GetOverview_ShouldCountLibrariesAndBooks()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        var lib = await scope.Service.EnsureDefaultLibraryAsync("ws-admin", "agent-a");
        await scope.Library.CreateBookAsync(lib.LibraryId, "Book1", "Summary1");
        await scope.Library.CreateBookAsync(lib.LibraryId, "Book2", "Summary2");

        var overview = await scope.Service.GetOverviewAsync("ws-admin", "agent-a");

        Assert.AreEqual("ws-admin", overview.WorkspaceId);
        Assert.AreEqual("agent-a", overview.AgentId);
        Assert.AreEqual(1, overview.LibraryCount);
        Assert.AreEqual(2, overview.BookCount);
    }

    [TestMethod]
    public async Task GetOverview_ShouldNotCountOtherWorkspace()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        var libA = await scope.Service.EnsureDefaultLibraryAsync("ws-a", "agent-a");
        await scope.Library.CreateBookAsync(libA.LibraryId, "BookA", "SummaryA");
        var libB = await scope.Service.EnsureDefaultLibraryAsync("ws-b", "agent-a");
        await scope.Library.CreateBookAsync(libB.LibraryId, "BookB", "SummaryB");

        var overviewA = await scope.Service.GetOverviewAsync("ws-a", "agent-a");
        Assert.AreEqual(1, overviewA.LibraryCount);
        Assert.AreEqual(1, overviewA.BookCount);
    }

    [TestMethod]
    public async Task GetTree_ShouldReturnRootNodes()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        var lib = await scope.Service.EnsureDefaultLibraryAsync("ws-tree", "agent-a");
        await scope.Library.CreateTreeNodeAsync("ws-tree", lib.LibraryId, null, "系统记忆", null, "system");
        await scope.Library.CreateTreeNodeAsync("ws-tree", lib.LibraryId, null, "项目知识", null, "category");

        var tree = await scope.Service.GetTreeAsync("ws-tree", "agent-a", lib.LibraryId);

        Assert.HasCount(1, tree);
        Assert.HasCount(2, tree[0].Children);
        Assert.AreEqual("系统记忆", tree[0].Children[0].Title);
        Assert.AreEqual("项目知识", tree[0].Children[1].Title);
    }

    [TestMethod]
    public async Task GetTree_ShouldReturnNestedNodes()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        var lib = await scope.Service.EnsureDefaultLibraryAsync("ws-nested", "agent-a");
        var parent = await scope.Library.CreateTreeNodeAsync("ws-nested", lib.LibraryId, null, "技术", null, "category");
        await scope.Library.CreateTreeNodeAsync("ws-nested", lib.LibraryId, parent.NodeId, "数据库", null, "topic");

        var tree = await scope.Service.GetTreeAsync("ws-nested", "agent-a", lib.LibraryId);

        Assert.HasCount(1, tree);
        Assert.HasCount(1, tree[0].Children);
        Assert.HasCount(1, tree[0].Children[0].Children);
        Assert.AreEqual("数据库", tree[0].Children[0].Children[0].Title);
    }

    [TestMethod]
    public async Task AgentGetTree_ShouldExposeLibraryRootAndUnmountedBooks()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        var lib = await scope.Service.EnsureDefaultLibraryAsync("ws-agent-tree", "agent-a");
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "用户偏好", "稳定偏好");

        var tree = await scope.Service.GetTreeAsync("ws-agent-tree", "agent-a", lib.LibraryId);

        Assert.HasCount(1, tree);
        Assert.AreEqual("library", tree[0].Type);
        Assert.AreEqual(lib.LibraryId, tree[0].Id);

        var unmountedGroup = tree[0].Children.Single(x => x.Title == "未挂载 Book");
        var unmountedBook = unmountedGroup.Children.Single(x => x.BookId == book.BookId);
        Assert.AreEqual("book_page", unmountedBook.Type);
        Assert.AreEqual("用户偏好", unmountedBook.Title);
    }

    [TestMethod]
    public async Task GetBookPage_ShouldReturnBookWithChapters()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        var lib = await scope.Service.EnsureDefaultLibraryAsync("ws-book", "agent-a");
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "测试手册", "一本测试手册");
        await scope.Library.AddChapterAsync(book.BookId, "第一章", "内容1", chapterOrder: 0);
        await scope.Library.AddChapterAsync(book.BookId, "第二章", "内容2", chapterOrder: 1);

        var page = await scope.Service.GetBookPageAsync("ws-book", "agent-a", book.BookId);

        Assert.AreEqual("测试手册", page.Title);
        Assert.AreEqual("一本测试手册", page.Summary);
        Assert.HasCount(2, page.Chapters);
        Assert.AreEqual("第一章", page.Chapters[0].Title);
    }

    [TestMethod]
    public async Task GetBookPage_ShouldThrowOnWrongWorkspace()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        var lib = await scope.Service.EnsureDefaultLibraryAsync("ws-book-a", "agent-a");
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "BookA", "Summary");

        try
        {
            await scope.Service.GetBookPageAsync("ws-book-b", "agent-a", book.BookId);
            Assert.Fail("Expected UnauthorizedAccessException was not thrown.");
        }
        catch (UnauthorizedAccessException)
        {
            // Expected
        }
    }

    [TestMethod]
    public async Task SearchAsync_ShouldOnlyReturnCurrentWorkspace()
    {
        await using var scope = await CreateAdminTestScopeAsync(enableFts5: true);
        var libA = await scope.Service.EnsureDefaultLibraryAsync("ws-admin-a", "agent-a");
        var bookA = await scope.Library.CreateBookAsync(libA.LibraryId, "A", "A");
        await scope.Library.AddChapterAsync(bookA.BookId, "A", "shared needle");

        var libB = await scope.Service.EnsureDefaultLibraryAsync("ws-admin-b", "agent-a");
        var bookB = await scope.Library.CreateBookAsync(libB.LibraryId, "B", "B");
        await scope.Library.AddChapterAsync(bookB.BookId, "B", "shared needle");

        var hits = await scope.Service.SearchAsync("ws-admin-a", "agent-a", "shared", 10);

        Assert.IsTrue(hits.All(x => x.BookId == bookA.BookId));
    }

    [TestMethod]
    public async Task SearchAsync_ShouldReturnEmptyWhenNoMatch()
    {
        await using var scope = await CreateAdminTestScopeAsync(enableFts5: true);
        var lib = await scope.Service.EnsureDefaultLibraryAsync("ws-empty", "agent-a");
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "Empty", "Empty");
        await scope.Library.AddChapterAsync(book.BookId, "Empty", "nothing here");

        var hits = await scope.Service.SearchAsync("ws-empty", "agent-a", "zzznotfound", 10);

        Assert.HasCount(0, hits);
    }

    [TestMethod]
    public async Task AgentOverview_ShouldOnlyCountSelectedAgentLibraries()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        var libA = await scope.Service.EnsureDefaultLibraryAsync("ws-agent", "agent-a");
        await scope.Library.CreateBookAsync(libA.LibraryId, "BookA", "SummaryA");

        var libB = await scope.Service.EnsureDefaultLibraryAsync("ws-agent", "agent-b");
        await scope.Library.CreateBookAsync(libB.LibraryId, "BookB", "SummaryB");

        var overview = await scope.Service.GetOverviewAsync("ws-agent", "agent-a");

        Assert.AreEqual("agent-a", overview.AgentId);
        Assert.AreEqual(1, overview.LibraryCount);
        Assert.AreEqual(1, overview.BookCount);
    }

    [TestMethod]
    public async Task AgentGetBookPage_ShouldRejectBookFromOtherAgent()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        await scope.Service.EnsureDefaultLibraryAsync("ws-agent-book", "agent-a");
        var libB = await scope.Service.EnsureDefaultLibraryAsync("ws-agent-book", "agent-b");
        var bookB = await scope.Library.CreateBookAsync(libB.LibraryId, "BookB", "SummaryB");

        try
        {
            await scope.Service.GetBookPageAsync("ws-agent-book", "agent-a", bookB.BookId);
            Assert.Fail("Expected UnauthorizedAccessException was not thrown.");
        }
        catch (UnauthorizedAccessException)
        {
            // Expected
        }
    }

    [TestMethod]
    public async Task AgentSearch_ShouldOnlyReturnSelectedAgent()
    {
        await using var scope = await CreateAdminTestScopeAsync(enableFts5: true);
        var libA = await scope.Service.EnsureDefaultLibraryAsync("ws-agent-search", "agent-a");
        var bookA = await scope.Library.CreateBookAsync(libA.LibraryId, "BookA", "SummaryA");
        await scope.Library.AddChapterAsync(bookA.BookId, "ChapterA", "agent scoped needle");

        var libB = await scope.Service.EnsureDefaultLibraryAsync("ws-agent-search", "agent-b");
        var bookB = await scope.Library.CreateBookAsync(libB.LibraryId, "BookB", "SummaryB");
        await scope.Library.AddChapterAsync(bookB.BookId, "ChapterB", "agent scoped needle");

        var hits = await scope.Service.SearchAsync("ws-agent-search", "agent-a", "needle", 10);

        Assert.IsTrue(hits.Count > 0);
        Assert.IsTrue(hits.All(x => x.BookId == bookA.BookId));
    }

    [TestMethod]
    public async Task AgentLibraries_ShouldNotIncludeUnassignedWorkspaceLibraries()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        await scope.Library.CreateLibraryAsync("ws-new-library", "未归属图书馆", null);
        var agentLibrary = await scope.Service.EnsureDefaultLibraryAsync("ws-new-library", "agent-a");

        var libraries = await scope.Service.GetLibrariesAsync("ws-new-library", "agent-a");

        Assert.HasCount(1, libraries);
        Assert.AreEqual(agentLibrary.LibraryId, libraries[0].LibraryId);
        Assert.AreEqual("agent-a", libraries[0].AgentId);
    }

    [TestMethod]
    public async Task CreateBook_ShouldRejectTreeNodeFromDifferentLibraryEvenForSameAgent()
    {
        await using var scope = await CreateAdminTestScopeAsync();
        var libA = await scope.Service.EnsureDefaultLibraryAsync("ws-cross-lib", "agent-a");
        var nodeA = await scope.Library.CreateTreeNodeAsync("ws-cross-lib", libA.LibraryId, null, "A Node");

        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            db.Libraries.Add(new LibraryEntity
            {
                LibraryId = "lib-agent-a-second",
                WorkspaceId = "ws-cross-lib",
                AgentId = "agent-a",
                Name = "Second",
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        try
        {
            await scope.Service.CreateBookAsync("ws-cross-lib", "agent-a", new CreateMemoryBookRequest(
                "ws-cross-lib",
                "lib-agent-a-second",
                nodeA.NodeId,
                "Cross library book",
                null));
            Assert.Fail("Expected UnauthorizedAccessException was not thrown.");
        }
        catch (UnauthorizedAccessException)
        {
            // Expected
        }
    }

    // ── Test Infrastructure ────────────────────────────────────────────

    private static async Task<AdminTestScope> CreateAdminTestScopeAsync(bool enableFts5 = false)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        using (var pragmaCmd = connection.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA foreign_keys=ON;";
            await pragmaCmd.ExecuteNonQueryAsync();
        }

        var options = new DbContextOptionsBuilder<MemoryLibraryDbContext>()
            .UseSqlite(connection)
            .EnableSensitiveDataLogging()
            .Options;

        var factory = new AdminTestDbContextFactory(options);

        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
        }

        if (enableFts5)
        {
            await SetupFts5Async(connection);
        }

        var library = new MemoryLibrary(factory);
        var service = new MemoryLibraryAdminService(library, factory);

        return new AdminTestScope(connection, factory, library, service);
    }

    private static async Task SetupFts5Async(SqliteConnection connection)
    {
        var statements = new[]
        {
            "CREATE VIRTUAL TABLE IF NOT EXISTS Books_fts USING fts5(Title, Summary, BookId UNINDEXED, content=Books, content_rowid=rowid)",
            "CREATE TRIGGER IF NOT EXISTS trg_Books_ai AFTER INSERT ON Books BEGIN INSERT INTO Books_fts(rowid, Title, Summary, BookId) VALUES (new.rowid, new.Title, new.Summary, new.BookId); END",
            "CREATE TRIGGER IF NOT EXISTS trg_Books_ad AFTER DELETE ON Books BEGIN INSERT INTO Books_fts(Books_fts, rowid, Title, Summary, BookId) VALUES ('delete', old.rowid, old.Title, old.Summary, old.BookId); END",
            "CREATE TRIGGER IF NOT EXISTS trg_Books_au AFTER UPDATE ON Books BEGIN INSERT INTO Books_fts(Books_fts, rowid, Title, Summary, BookId) VALUES ('delete', old.rowid, old.Title, old.Summary, old.BookId); INSERT INTO Books_fts(rowid, Title, Summary, BookId) VALUES (new.rowid, new.Title, new.Summary, new.BookId); END",
            "CREATE VIRTUAL TABLE IF NOT EXISTS Chapters_fts USING fts5(TitleTokens, ContentTokens, ChapterId UNINDEXED, content=Chapters, content_rowid=rowid)",
            "CREATE TRIGGER IF NOT EXISTS trg_Chapters_ai AFTER INSERT ON Chapters BEGIN INSERT INTO Chapters_fts(rowid, TitleTokens, ContentTokens, ChapterId) VALUES (new.rowid, new.TitleTokens, new.ContentTokens, new.ChapterId); END",
            "CREATE TRIGGER IF NOT EXISTS trg_Chapters_ad AFTER DELETE ON Chapters BEGIN INSERT INTO Chapters_fts(Chapters_fts, rowid, TitleTokens, ContentTokens, ChapterId) VALUES ('delete', old.rowid, old.TitleTokens, old.ContentTokens, old.ChapterId); END",
            "CREATE TRIGGER IF NOT EXISTS trg_Chapters_au AFTER UPDATE ON Chapters BEGIN INSERT INTO Chapters_fts(Chapters_fts, rowid, TitleTokens, ContentTokens, ChapterId) VALUES ('delete', old.rowid, old.TitleTokens, old.ContentTokens, old.ChapterId); INSERT INTO Chapters_fts(rowid, TitleTokens, ContentTokens, ChapterId) VALUES (new.rowid, new.TitleTokens, new.ContentTokens, new.ChapterId); END",
        };

        foreach (var sql in statements)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private sealed class AdminTestScope : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        public IDbContextFactory<MemoryLibraryDbContext> Factory { get; }
        public IMemoryLibrary Library { get; }
        public IMemoryLibraryAdminService Service { get; }

        public AdminTestScope(
            SqliteConnection connection,
            IDbContextFactory<MemoryLibraryDbContext> factory,
            IMemoryLibrary library,
            IMemoryLibraryAdminService service)
        {
            _connection = connection;
            Factory = factory;
            Library = library;
            Service = service;
        }

        public async ValueTask DisposeAsync()
        {
            await _connection.DisposeAsync();
        }
    }

    private sealed class AdminTestDbContextFactory : IDbContextFactory<MemoryLibraryDbContext>
    {
        private readonly DbContextOptions<MemoryLibraryDbContext> _options;

        public AdminTestDbContextFactory(DbContextOptions<MemoryLibraryDbContext> options)
        {
            _options = options;
        }

        public MemoryLibraryDbContext CreateDbContext()
        {
            return new MemoryLibraryDbContext(_options);
        }
    }
}
