using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Services;

namespace PuddingMemoryEngineTests;

[TestClass]
[TestCategory("Component.PuddingMemoryEngine")]
public sealed class AutoDreamPreviewTests
{
    private static readonly ConsolidationJob Job = new()
    {
        WorkspaceId = "ws", SessionId = "session", AgentId = "me", AgentTemplateId = "me",
        Metadata = new Dictionary<string, string> { ["mode"] = "session" }
    };

    private static AutoDreamService Create(MemoryLibraryTests.LibraryTestScope scope, string response)
    {
        var llm = new Mock<IMemoryLlmClient>(MockBehavior.Strict);
        llm.Setup(l => l.ChatWithConfigAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MemoryLlmConfig>(),
            null, It.IsAny<CancellationToken>())).ReturnsAsync(response);
        var source = new Mock<IDreamEvidenceSource>();
        source.Setup(x => x.ReadAsync(Job, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DreamEvidence[] { new("m", "t", "桌面已改用 WinUI") });
        return new AutoDreamService(scope.Factory, llm.Object, NullLogger<AutoDreamService>.Instance, source.Object);
    }

    [TestMethod]
    public async Task DryRunAndReplayDoNotWriteChapters()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var service = Create(scope, """
            {"operations":[{"kind":"create","messageId":"m","title":"桌面","content":"WinUI","reason":"用户明确指示"},
             {"kind":"create","messageId":"fake","title":"编造","content":"x","reason":"假消息"},
             {"kind":"archive","chapterId":"unknown","reason":"越界"},{"kind":"delete","reason":"禁止"}]}
            """);
        await using var db = scope.Factory.CreateDbContext();
        var preview = await service.PlanAsync(Job, "preview", null, default, false);
        Assert.AreEqual(1, preview.Changes.Count);
        Assert.AreEqual(3, preview.Rejected);
        Assert.AreEqual(0, await db.DreamPlans.CountAsync());
        var plan = await service.PlanAsync(Job, "window", null, default);
        Assert.AreEqual(plan.Id, (await service.PlanAsync(Job, "window", null, default)).Id);
        Assert.AreEqual(0, await db.Chapters.CountAsync());
        var id = plan.Changes.Single().Id;
        Assert.AreEqual("missing", await service.DecideAsync("ws", "other", plan.Id, id, "apply", "user", default));
        Assert.AreEqual("ok", await service.DecideAsync("ws", "me", plan.Id, id, "apply", "user", default));
        Assert.AreEqual("unchanged", await service.DecideAsync("ws", "me", plan.Id, id, "apply", "user", default));
        var chapter = await db.Chapters.AsNoTracking().SingleAsync();
        Assert.AreEqual("m", chapter.SourceMessageId);
        Assert.AreEqual("me", chapter.AgentInstanceId);
        Assert.AreEqual("ok", await service.DecideAsync("ws", "me", plan.Id, id, "undo", "user", default));
        Assert.IsFalse(await db.Chapters.AnyAsync(x => x.Status == "active"));
        Assert.AreEqual(2, await db.DreamDecisions.CountAsync());
    }

    [TestMethod]
    [DataRow("supersede")]
    [DataRow("update")]
    [DataRow("merge")]
    [DataRow("archive")]
    [DataRow("reinforce")]
    [DataRow("relate")]
    [DataRow("skill")]
    public async Task DecisionsAreReversibleAndRetainOriginalEvidence(string kind)
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var lib = await scope.Library.CreateLibraryAsync("ws", "Test", null);
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "Notes", "");
        var a = await scope.Library.AddChapterAsync(book.BookId, "Old", "WPF", agentInstanceId: "me", sourceMessageId: "first");
        var b = await scope.Library.AddChapterAsync(book.BookId, "Duplicate", "WPF", agentInstanceId: "me");
        var service = Create(scope, JsonSerializer.Serialize(new { operations = new[] {
            new { kind, chapterId = a.ChapterId, otherId = b.ChapterId, messageId = "m", content = "WinUI", reason = "user" } } }));
        var plan = await service.PlanAsync(Job, "window", null, default);
        var id = plan.Changes.Single().Id;
        Assert.AreEqual("ok", await service.DecideAsync("ws", "me", plan.Id, id, "apply", "user", default));
        Assert.AreEqual("ok", await service.DecideAsync("ws", "me", plan.Id, id, "useful", "user", default));
        Assert.AreEqual("ok", await service.DecideAsync("ws", "me", plan.Id, id, "undo", "user", default));
        var chapters = await scope.Library.ListChaptersAsync(book.BookId);
        Assert.AreEqual(2, chapters.Count);
        Assert.AreEqual("first", chapters.Single(x => x.ChapterId == a.ChapterId).SourceMessageId);
        Assert.AreEqual(3, (await service.HistoryAsync("ws", "me", 0, default)).Single().Changes.Single().Decisions.Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ManualChangesAreNotOverwritten(bool beforeApply)
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var lib = await scope.Library.CreateLibraryAsync("ws", "Test", null);
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "Notes", "");
        var a = await scope.Library.AddChapterAsync(book.BookId, "Old", "WPF", agentInstanceId: "me");
        var service = Create(scope, JsonSerializer.Serialize(new { operations = new[] {
            new { kind = "archive", chapterId = a.ChapterId, reason = "过期" } } }));
        var plan = await service.PlanAsync(Job, "test", null, default);
        var id = plan.Changes.Single().Id;
        if (!beforeApply) Assert.AreEqual("ok", await service.DecideAsync("ws", "me", plan.Id, id, "apply", "user", default));
        await using var db = scope.Factory.CreateDbContext();
        (await db.Chapters.SingleAsync()).Content = "user edit";
        await db.SaveChangesAsync();
        Assert.AreEqual("conflict", await service.DecideAsync("ws", "me", plan.Id, id, beforeApply ? "apply" : "undo", "user", default));
        Assert.AreEqual("user edit", (await db.Chapters.AsNoTracking().SingleAsync()).Content);
    }

    [TestMethod]
    public async Task WorkerAppliesOnceAndPersistsTraceWithoutRawEvidence()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var service = Create(scope, """
            {"operations":[{"kind":"create","messageId":"m","title":"桌面","content":"WinUI","reason":"用户指示"}]}
            """);
        var first = await service.RunAsync(Job, "session-window", null, default);
        var replay = await service.RunAsync(Job, "session-window", null, default);
        Assert.AreEqual(1, first.Executed);
        Assert.AreEqual(0, replay.Executed);
        await using var db = scope.Factory.CreateDbContext();
        Assert.AreEqual(1, await db.Chapters.CountAsync());
        Assert.AreEqual(1, (await scope.Library.SearchChaptersFtsScopedAsync("ws", "WinUI", 10, default, "me")).Count);
        Assert.AreEqual(2, await db.DreamRuns.CountAsync(x => x.State == "completed"));
        Assert.IsTrue(await db.DreamSteps.AnyAsync(x => x.Stage == "断点恢复"));
        Assert.IsFalse(await db.DreamSteps.AnyAsync(x => x.Detail.Contains("WinUI")));
    }

    [TestMethod]
    public async Task DeepScanIncludesDuplicatesOutsideModelWindowAndExcludesOtherOwners()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var lib = await scope.Library.CreateLibraryAsync("ws", "Test", null);
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "Notes", "");
        await using var db = scope.Factory.CreateDbContext();
        for (var i = 0; i < 302; i++)
            db.Chapters.Add(new PuddingMemoryEngine.Entities.ChapterEntity { BookId = book.BookId,
                Title = $"item {i}", Content = i >= 300 ? "item 0" : $"item {i}", AgentInstanceId = i == 301 ? "other" : "me" });
        await db.SaveChangesAsync();
        var service = Create(scope, """{"operations":[]}""");
        var deep = Job with { Metadata = new Dictionary<string, string> { ["mode"] = "deep" } };
        var result = await service.RunAsync(deep, "bulk", null, default);
        var run = await db.DreamRuns.SingleAsync();
        Assert.AreEqual(301, run.Scanned);
        Assert.AreEqual(1, run.DuplicateCount);
        Assert.AreEqual(1, result.Merged);
        Assert.AreEqual(1, await db.Chapters.CountAsync(x => x.Status == "superseded"));
        Assert.AreEqual(24, (await db.DreamPlans.SingleAsync()).Scanned);
    }

    [TestMethod]
    public async Task CatalogArchivesLegacyReceiptsAndIndexesNumberedNotesOnce()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        await using var db = scope.Factory.CreateDbContext();
        var library = await MemoryCatalog.OwnerAsync(db, "ws", "me", default);
        var raw = new PuddingMemoryEngine.Entities.BookEntity { LibraryId = library.LibraryId, Title = "旧资料" };
        db.Books.Add(raw);
        var facts = new[] { "git diff --stat 本轮任务已完成", "用户明确要求：操作界面的标题长期使用简体中文", "根因：聊天界面缺少稳定的消息编号。解决方法：按消息编号去重再渲染到聊天界面。", "用户明确要求：操作界面的标题长期使用简体中文" };
        foreach (var text in facts)
            db.Chapters.Add(new PuddingMemoryEngine.Entities.ChapterEntity { BookId = raw.BookId, Title = "fact",
                Content = text, AgentInstanceId = "me", Importance = .7 });
        await db.SaveChangesAsync();
        Assert.AreEqual(0, await MemoryCatalog.OrganizeAsync(scope.Factory, default, "ws", "other"));
        Assert.AreEqual(4, await MemoryCatalog.OrganizeAsync(scope.Factory, default));
        Assert.AreEqual(0, await MemoryCatalog.OrganizeAsync(scope.Factory, default));
        Assert.AreEqual(4, await db.Chapters.CountAsync(c => c.Status == "material"));
        Assert.AreEqual(2, await db.Chapters.CountAsync(c => c.Status == "active" && c.Title.StartsWith("01.")));
        Assert.AreEqual(1, await db.Chapters.CountAsync(c => c.Status == "active" && c.Importance >= .7));
        Assert.AreEqual(2, await db.BookTreeMounts.CountAsync());
        Assert.AreEqual(2, (await db.DreamRuns.SingleAsync()).Applied);
        Assert.IsNotEmpty(await scope.Library.SearchChaptersFtsScopedAsync("ws", "界面", 10, default, "me"));
    }

    [TestMethod]
    public async Task PinnedAndNamedPagesStayWithTheirAgent()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var pins = new LibraryImportantMemoryService(scope.Factory);
        var first = await pins.WriteAsync("ws", "a", "界面始终使用简体中文");
        var second = await pins.WriteAsync("ws", "a", "界面始终使用繁体中文");
        Assert.IsTrue(first.Success);
        Assert.AreEqual(first.ChapterId, second.ChapterId);
        var input = new ExperiencePackage { Title = "团队规范", AgentInstanceId = "a", Content = "私有标记 maple", Importance = .95 };
        var lib = new MemoryLibraryConvenience(scope.Library);
        var a = await lib.UpsertExperienceAsync("ws", input);
        var b = await lib.UpsertExperienceAsync("ws", input with { AgentInstanceId = "b", Content = "私有标记 cherry" });
        Assert.AreNotEqual(a.Book.LibraryId, b.Book.LibraryId);
        StringAssert.Contains((await pins.ReadAsync("ws", "a"))!, "maple");
        StringAssert.Contains((await pins.ReadAsync("ws", "a"))!, "繁体中文");
        Assert.IsFalse((await pins.ReadAsync("ws", "b"))!.Contains("maple"));
        Assert.IsNull(await pins.ReadAsync("other", "a"));
        await scope.Library.UpdateChapterImportanceAsync(a.Chapter.ChapterId, .5);
        Assert.IsFalse((await pins.ReadAsync("ws", "a"))!.Contains("maple"));
        Assert.IsEmpty(await scope.Library.SearchChaptersFtsScopedAsync("ws", "maple", 10, default, "b"));
    }

    [TestMethod]
    public async Task AnonymousWritesUseScopedNumberedVolumesAndSkipLogs()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var library = new MemoryLibraryConvenience(scope.Library);
        var fact = new ExperiencePackage { AgentInstanceId = "me", Title = "fact", Content = "桌面界面应支持键盘导航" };
        var first = await library.UpsertExperienceAsync("ws", fact);
        Assert.AreEqual(first.Chapter.ChapterId, (await library.UpsertExperienceAsync("ws", fact)).Chapter.ChapterId);
        Assert.StartsWith("01.04.001.01 · ", first.Chapter.Title);
        Assert.IsTrue(first.Chapter.Importance < .7);
        for (var i = 1; i <= MemoryCatalog.VolumeSize; i++)
            await library.UpsertExperienceAsync("ws", fact with { Content = $"桌面界面第 {i} 项快捷操作" });
        await using var db = scope.Factory.CreateDbContext();
        Assert.AreEqual(2, await db.Books.CountAsync());
        Assert.AreEqual(1, await db.Chapters.CountAsync(c => c.Title.StartsWith("01.04.002.01")));
        Assert.AreEqual(0, await MemoryCatalog.OrganizeAsync(scope.Factory, default));
        Assert.IsNull(CatalogEntry.Extract("教训：必须先 (Get-Process PuddingAgent) 看一下进程"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => library.UpsertExperienceAsync("ws", fact with { Content = "git diff --stat" }));
    }

    [TestMethod]
    public async Task ExplicitFactsCanBeRecalledWithoutModelAccess()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var local = Job with { Metadata = new Dictionary<string, string> { ["mode"] = "session", ["localOnly"] = "true" } };
        var source = new Mock<IDreamEvidenceSource>();
        source.Setup(x => x.ReadAsync(local, It.IsAny<CancellationToken>())).ReturnsAsync(new DreamEvidence[] {
            new("1", "t", "请记住：桌面界面使用 WinUI"), new("2", "t", "git diff --stat"),
            new("3", "t", "记住：密码是示例"), new("4", "t", "今天给我查一下天气") });
        var service = new AutoDreamService(scope.Factory, new Mock<IMemoryLlmClient>(MockBehavior.Strict).Object,
            NullLogger<AutoDreamService>.Instance, source.Object);
        Assert.AreEqual(1, (await service.RunAsync(local, "local-facts", null, default)).Executed);
        Assert.AreEqual(1, (await scope.Library.SearchChaptersFtsScopedAsync("ws", "WinUI", 10, default, "me")).Count);
        Assert.IsEmpty(await scope.Library.SearchChaptersFtsScopedAsync("ws", "WinUI", 10, default, "other"));
    }

    [TestMethod]
    public async Task ExecutionReceiptsStayInHistoryButDoNotDisplaceKnowledge()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var lib = await scope.Library.CreateLibraryAsync("ws", "Test", null);
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "Notes", "");
        await scope.Library.AddChapterAsync(book.BookId, "终端执行: git diff", "[终端执行记录] WinUI", agentInstanceId: "me");
        var note = await scope.Library.AddChapterAsync(book.BookId, "UI", "WinUI", agentInstanceId: "me");
        var deep = Job with { Metadata = new Dictionary<string, string> { ["mode"] = "deep" } };
        await Create(scope, """{"operations":[]}""").RunAsync(deep, "filter", null, default);
        await using var db = scope.Factory.CreateDbContext();
        Assert.AreEqual(1, (await db.DreamRuns.SingleAsync()).Scanned);
        Assert.AreEqual(1, (await db.DreamPlans.SingleAsync()).Scanned);
        Assert.AreEqual(2, await db.Chapters.CountAsync());
        Assert.AreEqual(note.ChapterId, (await scope.Library.SearchChaptersFtsScopedAsync("ws", "WinUI", 10, default, "me")).Single().ChapterId);
    }

    [TestMethod]
    public async Task LocalScanMakesOneEdgeWithoutCallingAnyModel()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var lib = await scope.Library.CreateLibraryAsync("ws", "Local", null);
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "Notes", "");
        await scope.Library.AddChapterAsync(book.BookId, "first", "A", agentInstanceId: "me", sourceMessageId: "evidence");
        await scope.Library.AddChapterAsync(book.BookId, "next", "B", agentInstanceId: "me", sourceMessageId: "evidence");
        var deep = Job with { Metadata = new Dictionary<string, string> { ["mode"] = "deep", ["localOnly"] = "true" } };
        var service = Create(scope, "invalid");
        Assert.AreEqual(1, (await service.RunAsync(deep, "local", null, default)).Executed);
        Assert.AreEqual(0, (await service.RunAsync(deep, "again", null, default)).Executed);
        await using var db = scope.Factory.CreateDbContext();
        Assert.AreEqual(1, await db.ChapterRelations.CountAsync());
        Assert.IsTrue(await db.DreamPlans.AllAsync(x => x.InputChars == 0));
    }

    [TestMethod]
    public async Task InvalidModelOutputLeavesFailureTraceAndNoWrites()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var service = Create(scope, "broken response");
        await Assert.ThrowsAsync<JsonException>(() => service.RunAsync(Job, "bad", null, default));
        await using var db = scope.Factory.CreateDbContext();
        Assert.AreEqual("failed", (await db.DreamRuns.SingleAsync()).State);
        Assert.AreEqual(0, await db.Chapters.CountAsync());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RelateSuggestionSkipsEdgeThatAlreadyExistsInEitherDirection(bool forward)
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var lib = await scope.Library.CreateLibraryAsync("ws", "Test", null);
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "Notes", "");
        var a = await scope.Library.AddChapterAsync(book.BookId, "Old", "WPF", agentInstanceId: "me");
        var b = await scope.Library.AddChapterAsync(book.BookId, "New", "WinUI", agentInstanceId: "me");
        await scope.Library.CreateChapterRelationAsync(forward ? a.ChapterId : b.ChapterId,
            forward ? b.ChapterId : a.ChapterId, "related_to", "existing");
        var service = Create(scope, JsonSerializer.Serialize(new { operations = new[] {
            new { kind = "relate", chapterId = a.ChapterId, otherId = b.ChapterId, reason = "同类知识" } } }));
        var plan = await service.PlanAsync(Job, "existing-edge", null, default);
        Assert.AreEqual(0, plan.Changes.Count);
        Assert.AreEqual(1, plan.Rejected);
    }

    [TestMethod]
    public async Task LocalScanSkipsPairWhoseReverseEdgeAlreadyExists()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var lib = await scope.Library.CreateLibraryAsync("ws", "Local", null);
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "Notes", "");
        var first = await scope.Library.AddChapterAsync(book.BookId, "first", "A", agentInstanceId: "me", sourceMessageId: "evidence");
        var next = await scope.Library.AddChapterAsync(book.BookId, "next", "B", agentInstanceId: "me", sourceMessageId: "evidence");
        await using (var db = scope.Factory.CreateDbContext())
        {
            // 固定扫描顺序（UpdatedAt 降序）：first 在前 → 本地建议的方向是 first → next；己存边是反向。
            (await db.Chapters.SingleAsync(x => x.ChapterId == first.ChapterId)).UpdatedAt = 2_000;
            (await db.Chapters.SingleAsync(x => x.ChapterId == next.ChapterId)).UpdatedAt = 1_000;
            await db.SaveChangesAsync();
        }
        await scope.Library.CreateChapterRelationAsync(next.ChapterId, first.ChapterId, "related_to", "existing");
        var deep = Job with { Metadata = new Dictionary<string, string> { ["mode"] = "deep", ["localOnly"] = "true" } };
        var service = Create(scope, "invalid");
        Assert.AreEqual(0, (await service.RunAsync(deep, "local", null, default)).Executed);
        await using var db2 = scope.Factory.CreateDbContext();
        Assert.AreEqual(1, await db2.ChapterRelations.CountAsync());
        Assert.AreEqual(0, await db2.DreamChanges.CountAsync(x => x.Kind == "relate"));
    }

    [TestMethod]
    public async Task RelateApplyConflictsWhenReverseEdgeAppearsAfterPlanning()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var lib = await scope.Library.CreateLibraryAsync("ws", "Test", null);
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "Notes", "");
        var a = await scope.Library.AddChapterAsync(book.BookId, "Old", "WPF", agentInstanceId: "me");
        var b = await scope.Library.AddChapterAsync(book.BookId, "New", "WinUI", agentInstanceId: "me");
        var service = Create(scope, JsonSerializer.Serialize(new { operations = new[] {
            new { kind = "relate", chapterId = a.ChapterId, otherId = b.ChapterId, reason = "同类知识" } } }));
        var plan = await service.PlanAsync(Job, "late-edge", null, default);
        var id = plan.Changes.Single().Id;
        await scope.Library.CreateChapterRelationAsync(b.ChapterId, a.ChapterId, "related_to", "manual");
        Assert.AreEqual("conflict", await service.DecideAsync("ws", "me", plan.Id, id, "apply", "user", default));
        await using var db = scope.Factory.CreateDbContext();
        Assert.AreEqual(1, await db.ChapterRelations.CountAsync());
    }
}
