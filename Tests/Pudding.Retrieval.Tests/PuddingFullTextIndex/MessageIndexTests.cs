using PuddingFullTextIndex;
using PuddingFullTextIndex.Contracts;
using PuddingFullTextIndex.Infrastructure.Search;

namespace PuddingFullTextIndexTests;

[TestClass]
[TestCategory("Component.PuddingFullTextIndex")]
[TestCategory("Domain.Retrieval")]
public sealed class MessageIndexTests
{
    [TestMethod]
    public async Task FiltersBeforeRanking_AndReplaysOnlyNewRevisionsAcrossReopens()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var options = new FullTextIndexOptions { IndexRootDirectory = root };
        List<MessageIndexChange> changes = [
            new(1, 10, 10, "重要记忆：Pudding_DB + (v1)"),
            new(2, 11, 21, "pudding_db\n记忆"),
            new(3, 12, 21, "记忆和 PUDDING_DB"),
            new(4, 13, 50, "记忆和 PUDDING_DB")
        ];
        long seen = -1;
        async IAsyncEnumerable<MessageIndexChange> Read(long revision,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            seen = revision;
            foreach (var c in changes.Where(c => c.Revision > revision)) yield return c;
        }
        try
        {
            using (var first = new LuceneSearchEngine(options))
            {
                var ids = await first.SearchMessagesAsync("ws", "记忆 pudding_DB", 10, 50, 2, Read, default);
                CollectionAssert.AreEqual(new long[] { 12, 11 }, ids.ToArray());
                Assert.AreEqual(0L, seen);
                Assert.AreEqual(10L, (await first.SearchMessagesAsync("ws", "_db + (v1)", 0, 50, 9, Read, default)).Single());
                Assert.AreEqual(4L, seen);
            }
            using var reopened = new LuceneSearchEngine(options);
            changes.Add(new(5, 12, 21, null));
            changes.Add(new(6, 11, 21, "🐱 revised"));
            Assert.AreEqual(10L, (await reopened.SearchMessagesAsync("ws", "忆", 0, 50, 9, Read, default)).Single());
            Assert.AreEqual(4L, seen);
            Assert.AreEqual(11L, (await reopened.SearchMessagesAsync("ws", "🐱", 0, 50, 9, Read, default)).Single());
            changes.Clear();
            Assert.IsEmpty(await reopened.SearchMessagesAsync("another", "记忆", 0, 50, 9, Read, default));
            Assert.AreEqual(0L, seen);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
