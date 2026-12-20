namespace PuddingMemoryEngineTests;

[TestClass]
[TestCategory("Component.PuddingMemoryEngine")]
public sealed class ChapterRelationWeightTests
{
    [TestMethod]
    public async Task CreateChapterRelation_ClampsWeight_OnInsertAndUpdate()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var lib = await scope.Library.CreateLibraryAsync("ws", "Test", null);
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "Notes", "");
        var a = await scope.Library.AddChapterAsync(book.BookId, "A", "x", agentInstanceId: "me");
        var b = await scope.Library.AddChapterAsync(book.BookId, "B", "y", agentInstanceId: "me");

        var created = await scope.Library.CreateChapterRelationAsync(a.ChapterId, b.ChapterId, "related_to", "d", 2.0);
        Assert.AreEqual(1.0, created.Weight, "insert path must clamp to 1.0");

        var updated = await scope.Library.CreateChapterRelationAsync(a.ChapterId, b.ChapterId, "related_to", "d", -0.5);
        Assert.AreEqual(0.0, updated.Weight, "update path must clamp to 0.0");
    }
}
