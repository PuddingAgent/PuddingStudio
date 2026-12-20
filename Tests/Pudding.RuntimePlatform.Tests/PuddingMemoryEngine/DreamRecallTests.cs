using PuddingMemoryEngine.Data;

namespace PuddingMemoryEngineTests;

[TestClass]
[TestCategory("Component.PuddingMemoryEngine")]
public sealed class DreamRecallTests
{
    [TestMethod]
    public async Task PartialIdentifierUsesScopedPrefixOnlyWhenExactSearchIsEmpty()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(enableFts5: true);
        var lib = scope.Library;
        var library = await lib.CreateLibraryAsync("ws", "library", null);
        var book = await lib.CreateBookAsync(library.LibraryId, "tools", "");
        var own = await lib.AddChapterAsync(book.BookId, "text-editor", "code_library", 1, agentInstanceId: "me");
        await lib.AddChapterAsync(book.BookId, "text-editor", "code_library", 2, agentInstanceId: "other");
        foreach (var term in new[] { "text-edit", "code_libra" })
        {
            var hits = await lib.SearchChaptersFtsScopedAsync("ws", term, agentInstanceId: "me");
            Assert.AreEqual(own.ChapterId, hits.Single().ChapterId);
            Assert.IsEmpty(await lib.SearchChaptersFtsScopedAsync("elsewhere", term, agentInstanceId: "me"));
            Assert.IsEmpty(await lib.SearchChaptersFtsScopedAsync("ws", term));
        }
        var exact = await lib.AddChapterAsync(book.BookId, "text-edit", "notes", 3, agentInstanceId: "me");
        var precise = await lib.SearchChaptersFtsScopedAsync("ws", "text-edit", agentInstanceId: "me");
        Assert.AreEqual(exact.ChapterId, precise.Single().ChapterId);
    }

    [TestMethod]
    public async Task DescendingRelevancePreservesFtsRankWhenMoreThanFivePagesMatch()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(enableFts5: true);
        var lib = scope.Library;
        var owner = await lib.CreateLibraryAsync("ws", "library", null);
        var volume = await lib.CreateBookAsync(owner.LibraryId, "science", "");
        for (int i = 0; i < 10; i++)
            await lib.AddChapterAsync(volume.BookId, "reference", $"quasar illustration {i}", i, agentInstanceId: "me");
        var exact = await lib.AddChapterAsync(volume.BookId, "quasar heliosphere", "quasar heliosphere", 11, agentInstanceId: "me");
        var hits = await lib.SearchChaptersFtsScopedAsync("ws", "quasar heliosphere", agentInstanceId: "me");
        Assert.AreEqual(11, hits.Count);
        Assert.AreEqual(exact.ChapterId, hits.OrderByDescending(x => x.Score).First().ChapterId);
        Assert.AreEqual(1d, hits.First().Score);
        Assert.IsTrue(hits.All(x => x.Score is >= 0 and <= 1));
        Assert.IsTrue(hits.First().Score > hits.Last().Score);
    }

    [TestMethod]
    public async Task BothRanksFilterByOwnerAndArchiveBeforeTopK()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(enableFts5: true);
        var lib = scope.Library;
        foreach (var (workspace, owner, archive) in new[]
                 { ("ws", "other", false), ("other", "me", false), ("ws", "me", true), ("ws", "me", false) })
        {
            var library = await lib.CreateLibraryAsync(workspace, Guid.NewGuid().ToString(), null);
            var book = await lib.CreateBookAsync(library.LibraryId, "Book", "Summary");
            var chapter = await lib.AddChapterAsync(book.BookId, "quasar", "quasar", agentInstanceId: owner);
            await lib.UpdateChapterEmbeddingAsync(chapter.ChapterId, VectorSimilarity.FloatsToBytes([1, 0]));
            if (archive) await lib.ArchiveBookAsync(book.BookId);
        }

        var text = await lib.SearchChaptersFtsScopedAsync("ws", "quasar", agentInstanceId: "me");
        var vector = await lib.SearchChaptersByVectorAsync([1, 0], workspaceId: "ws", agentInstanceId: "me");
        Assert.AreEqual(text.Single().ChapterId, vector.Single().ChapterId);
        Assert.IsEmpty(await lib.SearchChaptersFtsScopedAsync("ws", "quasar"));
        Assert.IsEmpty(await lib.SearchChaptersByVectorAsync([1, 0], workspaceId: "ws"));
        Assert.AreEqual(2, (await lib.SearchChaptersFtsScopedAsync("ws", "quasar", agentInstanceId: "me", includeHistory: true)).Count);
    }
}
