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
}
