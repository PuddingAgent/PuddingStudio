using PuddingMemoryEngine.Data;

namespace PuddingMemoryEngineTests;

[TestClass]
public sealed class DreamRecallTests
{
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
