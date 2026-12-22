using PuddingEventing;

namespace PuddingEventingTests;

[TestClass, TestCategory("Component.PuddingEventing"), TestCategory("Domain.Governance")]
public sealed class TaskWakeWindowTests
{
    private static TaskWakeFact Fact(long sequence, long time, string kind = "task.completed",
        string? reason = null, string actor = "worker", int depth = 0) =>
        new(sequence, time, $"child-{sequence}", kind, reason, actor, depth);

    private static TaskWakePlan Plan(TaskWakeFact[] facts, long now = 5000, bool finished = true,
        long cursor = 0, int window = 5000) =>
        TaskWakeWindow.Plan(facts, "owner", cursor, now, window, 4, finished);

    [TestMethod]
    public void FourCompletions_OneDigestAtFiveSeconds_NoReplay()
    {
        TaskWakeFact[] facts = [Fact(1, 0), Fact(2, 200), Fact(3, 2100), Fact(4, 4999)];
        var early = Plan(facts, 4999);
        Assert.AreEqual(5000L, early.DueAtMs);
        Assert.IsEmpty(early.Items);
        Assert.AreEqual(0L, early.Cursor);
        var due = Plan(facts);
        Assert.AreEqual(4L, due.Cursor);
        CollectionAssert.AreEqual(facts, due.Items);
        Assert.IsEmpty(Plan(facts, cursor: due.Cursor).Items);
    }

    [TestMethod]
    public void RoutineFlowAndPartialCompletion_AdvanceWithoutWake()
    {
        TaskWakeFact[] facts = [Fact(1, 0, "task.ready"), Fact(2, 1, "task.assigned"),
            Fact(3, 2, "task.progressed"), Fact(4, 3, "gate.queued"), Fact(5, 4, "gate.rejected"),
            Fact(6, 5, "task.blocked", "agent_requested"), Fact(7, 6, "gate.passed"), Fact(8, 7)];
        var quiet = Plan(facts, 6000, false);
        Assert.IsEmpty(quiet.Items);
        Assert.IsNull(quiet.DueAtMs);
        Assert.AreEqual(8L, quiet.Cursor);
    }

    [TestMethod]
    public void ClarificationAndEscalation_RespectBoundaryAndFilterEchoAndDepth()
    {
        TaskWakeFact[] facts = [Fact(1, 0, actor: "owner"), Fact(2, 1, depth: 4),
            Fact(3, 10, "task.blocked", "needs_input"), Fact(4, 109, "gate.needs_human_choice"),
            Fact(5, 110, "task.failed")];
        var first = Plan(facts, 110, false, window: 100);
        CollectionAssert.AreEqual(facts[2..4], first.Items);
        Assert.AreEqual(4L, first.Cursor);
        var second = Plan(facts, 210, false, first.Cursor, 100);
        CollectionAssert.AreEqual(facts[4..], second.Items);
    }

    [TestMethod]
    public void CatchUp_OnlyFinalCompletionWindowRequestsSummary()
    {
        TaskWakeFact[] facts = [Fact(1, 0), Fact(2, 6000, "task.closed")];
        var old = Plan(facts, 12000);
        Assert.IsEmpty(old.Items);
        Assert.AreEqual(1L, old.Cursor);
        CollectionAssert.AreEqual(facts[1..], Plan(facts, 12000, cursor: old.Cursor).Items);
    }
}
