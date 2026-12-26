using PuddingCode.Runtime;

namespace PuddingCoreTests;

[TestClass, TestCategory("Component.PuddingCore")]
public sealed class PeerSteerPlannerTests
{
    [TestMethod]
    [DataRow("api", "turn", false, "queued_for_next_round")]
    [DataRow("api", null, false, "not_running")]
    [DataRow("cli:codex", "turn", true, "queued_for_tool_piggyback")]
    [DataRow("cli:dsh", "turn", false, "queued_in_inbox")]
    [DataRow("cli:antigravity", null, false, "queued_in_inbox")]
    [DataRow("mcp", "turn", true, "rejected_by_policy")]
    public void PlansOnlySupportedDelivery(string kind, string? turn, bool live, string expected)
    {
        var target = new PeerSteerTarget("w", "a", "s", turn, kind, live);
        Assert.AreEqual(expected, PeerSteerPlanner.Plan(target, "看这里", "soft", ["a.md"]));
        Assert.AreEqual("rejected_by_policy", PeerSteerPlanner.Plan(target, "x", "hard", null));
        Assert.AreEqual("rejected_by_policy", PeerSteerPlanner.Plan(target, new string('字', 700), "soft", null));
    }
}
