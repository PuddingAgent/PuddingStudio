using System.Text;
using PuddingConversationReadModel;

namespace PuddingConversationReadModelTests;

[TestClass, TestCategory("Component.PuddingConversationReadModel")]
public sealed class AgentPeekTests
{
    [TestMethod]
    public void SnapshotIsUtf8BoundedAndDeltaNeverRepeatsTheBody()
    {
        var snapshot = new AgentPeekSnapshot("main_agent", "cli:codex", "running", 31)
        {
            ProgressSummary = string.Concat(Enumerable.Repeat("中文🍮", 100)),
            Recent = Enumerable.Range(1, 31).Select(i => new AgentPeekStep(i, "completed", "read")).ToArray()
        };
        var summary = snapshot.Project(AgentPeekQuery.Parse(null, null, null));
        Assert.IsNull(summary.Recent);
        Assert.IsTrue(Encoding.UTF8.GetByteCount(summary.ProgressSummary!) <= 512);
        Assert.IsTrue(snapshot.ProgressSummary.EndsWith(summary.ProgressSummary!, StringComparison.Ordinal));
        Assert.HasCount(20, snapshot.Project(AgentPeekQuery.Parse("recent", null, 100)).Recent!);
        var delta = snapshot.Project(AgentPeekQuery.Parse("delta", 30, null));
        Assert.AreEqual(31L, delta.Recent!.Single().Seq);
        Assert.IsNull(delta.ProgressSummary);
        var same = snapshot.Project(AgentPeekQuery.Parse("delta", 31, null)).ToJson();
        Assert.IsTrue(same.GetProperty("unchanged").GetBoolean());
        Assert.IsFalse(same.TryGetProperty("recent", out _));
        Assert.ThrowsExactly<ArgumentException>(() => AgentPeekQuery.Parse("delta", null, null));
    }
}
