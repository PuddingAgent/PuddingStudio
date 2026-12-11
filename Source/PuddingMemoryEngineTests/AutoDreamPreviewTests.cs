using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingMemoryEngine.Services;

namespace PuddingMemoryEngineTests;

[TestClass]
public sealed class AutoDreamPreviewTests
{
    [TestMethod]
    public async Task PreviewReadsWorkspaceSnapshotWithoutWritingAnyBook()
    {
        var library = new Mock<IMemoryLibrary>(MockBehavior.Strict);
        IReadOnlyList<BookRecord> books = [
            new("book-a", "library", "Archived book", "", "archived", 1, 0, null, 0, 0),
            new("book-b", "library", "Active book", "", "active", 1, 0, null, 0, 0),
        ];
        library.Setup(l => l.ListBooksScopedAsync("workspace", 100, It.IsAny<CancellationToken>())).ReturnsAsync(books);
        library.Setup(l => l.ListChaptersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ChapterRecord>());
        var llm = new Mock<IMemoryLlmClient>(MockBehavior.Strict);
        llm.Setup(l => l.ChatWithConfigAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MemoryLlmConfig>(),
            null, It.IsAny<CancellationToken>())).ReturnsAsync("""
            {"operations":[{"kind":"merge","sourceBookId":"book-b","bookId":"book-b"},
              {"kind":"archive","bookId":"unknown"},{"kind":"delete","bookId":"book-b"},
              {"kind":"archive","bookId":"book-b"},{"kind":"delete","bookId":"book-a"}]}
            """);
        var orchestrator = new SubconsciousOrchestrator(library.Object, null!, llm.Object, null!,
            NullLogger<SubconsciousOrchestrator>.Instance, null!, null!, new Mock<IAgentSkillEvolutionStore>().Object, null!);
        var preview = await orchestrator.PreviewAutoDreamAsync("workspace");
        Assert.AreEqual(5, preview.Suggested);
        CollectionAssert.AreEqual(new[] { "archive", "delete" }, preview.Changes.Select(c => c.Kind).ToArray());
        Assert.AreEqual("Active book", preview.Changes[0].Title);
        Assert.AreEqual("archived", preview.Changes[1].CurrentStatus);
    }
}
