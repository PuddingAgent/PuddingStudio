using PuddingPipelineDsl;
using PuddingPipelineRouting;

namespace PuddingPipelineRoutingTests;

[TestClass]
[TestCategory("Component.PuddingPipelineRouting")]
[TestCategory("Domain.Governance")]
public sealed class PipelinePortRouterTests
{
    private static readonly Dictionary<string, PipelineEdgeDecision> Empty = [];
    private static readonly Dictionary<string, int> NoRetries = [];

    private static PipelineEdgeSpec Edge(string from, string port, string to, int retries = 0) => new()
    {
        EdgeId = $"{from}-{port}-{to}", FromNodeId = from, ToNodeId = to, SourcePort = port,
        IsLoopback = retries > 0, MaxRetries = retries
    };

    private static PipelinePortRouter Router(params PipelineEdgeSpec[] edges) => new(new()
    {
        GraphId = "routing", Title = "Routing",
        Nodes = edges.SelectMany(e => new[] { e.FromNodeId, e.ToNodeId }).Distinct()
            .Select(id => new PipelineNodeSpec { NodeId = id, Title = id }).ToArray(),
        Edges = edges
    });

    [TestMethod]
    [DataRow("failed", false)]
    [DataRow("completed", true)]
    public void WorkflowJoinRequiresAnAcceptedPortFromEachPredecessor(string secondPort, bool canAudit)
    {
        var router = new PipelinePortRouter(new()
        {
            GraphId = "all", Title = "all",
            Nodes = new[] { "a", "b", "audit" }.Select(id => new PipelineNodeSpec
                { NodeId = id, Title = id, Kind = PipelineNodeKinds.Workflow }).ToArray(),
            Edges = [Edge("a","completed","audit"), Edge("b","completed","audit")]
        });
        var pending = new HashSet<string> { "audit" };
        var first = router.Settle("a", "completed", Empty, pending, NoRetries);
        Assert.IsEmpty(first.ReadyNodes);
        var result = router.Settle("b", secondPort, first.EdgeDecisions, pending, NoRetries);
        Assert.AreEqual(canAudit, result.ReadyNodes.Contains("audit"));
        Assert.AreEqual(!canAudit, result.SkippedNodes.Contains("audit"));
    }

    [TestMethod]
    public void DiamondWaitsForSelectedBranchAndPropagatesSkips()
    {
        var router = Router(Edge("judge", "true", "a"), Edge("judge", "false", "b"), Edge("b", "completed", "c"),
            Edge("a", "completed", "join"), Edge("c", "completed", "join"));
        var first = router.Settle("judge", "true", Empty, new HashSet<string> { "a", "b", "c", "join" }, NoRetries);
        CollectionAssert.AreEqual(new[] { "a" }, first.ReadyNodes.ToArray());
        CollectionAssert.AreEquivalent(new[] { "b", "c" }, first.SkippedNodes.ToArray());
        Assert.AreEqual(PipelineEdgeDecision.Pruned, first.EdgeDecisions["c-completed-join"]);
        var second = router.Settle("a", "completed", first.EdgeDecisions, new HashSet<string> { "join" }, NoRetries);
        CollectionAssert.AreEqual(new[] { "join" }, second.ReadyNodes.ToArray());
    }

    [TestMethod]
    public void TwoSourcePortsOnTheSameJoinAreDecidedSeparatelyAndReplayIsIdle()
    {
        var router = Router(Edge("judge", "true", "end"), Edge("judge", "false", "end"));
        var pending = new HashSet<string> { "end" };
        var first = router.Settle("judge", "FALSE", Empty, pending, NoRetries);
        Assert.AreEqual(PipelineEdgeDecision.Taken, first.EdgeDecisions["judge-false-end"]);
        Assert.AreEqual(PipelineEdgeDecision.Pruned, first.EdgeDecisions["judge-true-end"]);
        CollectionAssert.AreEqual(new[] { "end" }, first.ReadyNodes.ToArray());
        var replay = router.Settle("judge", "false", first.EdgeDecisions, pending, NoRetries);
        Assert.IsEmpty(replay.EdgeDecisions);
        Assert.IsEmpty(replay.ReadyNodes);
        Assert.ThrowsExactly<InvalidOperationException>(() => router.Settle("judge", "true", first.EdgeDecisions, pending, NoRetries));
    }

    [TestMethod]
    public void UnmatchedBranchesSkipJoinButLeaveUnresolvedIndependentInputsPending()
    {
        var router = Router(Edge("judge", "true", "a"), Edge("judge", "false", "a"), Edge("a", "completed", "b"),
            Edge("b", "completed", "join"), Edge("other", "completed", "join"));
        var first = router.Settle("judge", "uncertain", Empty, new HashSet<string> { "a", "b", "join" }, NoRetries);
        CollectionAssert.AreEquivalent(new[] { "a", "b" }, first.SkippedNodes.ToArray());
        Assert.IsEmpty(first.ReadyNodes);
        Assert.IsTrue(router.IsEntry("other"));
        Assert.IsFalse(router.IsEntry("join"));
    }

    [TestMethod]
    public void LoopBudgetCountsTheReturnEdgeAndResetsOnlyItsForwardClosure()
    {
        var back = Edge("check", "uncertain", "fix", 2);
        var router = Router(Edge("fix", "completed", "check"), back, Edge("check", "true", "end"),
            Edge("side", "completed", "other"));
        var pending = new HashSet<string> { "end", "other" };
        Assert.IsTrue(router.IsEntry("fix"));
        var retry = router.Settle("check", "uncertain", Empty, pending, new Dictionary<string, int> { [back.EdgeId] = 1 });
        CollectionAssert.AreEqual(new[] { "fix" }, retry.RetryTargets.ToArray());
        CollectionAssert.AreEquivalent(new[] { "fix", "check", "end" }, retry.ResetNodes.ToArray());
        Assert.IsEmpty(retry.SkippedNodes);
        var exhausted = router.Settle("check", "uncertain", Empty, pending, new Dictionary<string, int> { [back.EdgeId] = 2 });
        CollectionAssert.AreEqual(new[] { back.EdgeId }, exhausted.ExhaustedEdges.ToArray());
        Assert.IsEmpty(exhausted.ResetNodes);
        var replay = router.Settle("check", "uncertain", exhausted.EdgeDecisions, pending, NoRetries);
        Assert.IsEmpty(replay.EdgeDecisions);
        Assert.IsEmpty(replay.ReadyNodes);
    }

    [TestMethod]
    public void LegacyRejectedAndExplicitFeedbackAreBoundedAndErrorExitsRemainForward()
    {
        var legacy = Edge("review", "rejected", "edit", 1) with { IsLoopback = false, SourcePort = null, Outcome = "rejected" };
        var feedback = Edge("review", "false", "edit", 1) with { IsLoopback = false, TargetPort = "feedback" };
        var router = Router(legacy, feedback, Edge("edit", "completed", "review"), Edge("review", "failed", "rescue"));
        var pending = new HashSet<string> { "rescue" };
        var failed = router.Settle("review", "failed", Empty, pending, NoRetries);
        CollectionAssert.AreEqual(new[] { "rescue" }, failed.ReadyNodes.ToArray());
        Assert.IsEmpty(failed.ResetNodes);
        Assert.AreEqual(PipelineEdgeDecision.Retry, router.Settle("review", "rejected", Empty, pending, NoRetries).EdgeDecisions[legacy.EdgeId]);
        Assert.AreEqual(PipelineEdgeDecision.Retry, router.Settle("review", "false", Empty, pending, NoRetries).EdgeDecisions[feedback.EdgeId]);
    }

    [TestMethod]
    public void SelectedFanoutStartsAllPendingTargetsWithoutStartingAnAlreadyActiveTarget()
    {
        var router = Router(Edge("root", "go", "left"), Edge("root", "go", "right"), Edge("root", "go", "active"));
        var result = router.Settle("root", "go", Empty, new HashSet<string> { "left", "right" }, NoRetries);
        CollectionAssert.AreEquivalent(new[] { "left", "right" }, result.ReadyNodes.ToArray());
        Assert.HasCount(3, result.EdgeDecisions);
    }

    [TestMethod]
    public void ExhaustionCannotDispatchAnotherExitOnTheSamePortEvenAfterReplay()
    {
        var limited = Edge("check", "redo", "start", 1);
        var router = Router(limited, Edge("check", "redo", "parallel"), Edge("check", "redo", "other", 3));
        var pending = new HashSet<string> { "parallel", "other" };
        var spent = new Dictionary<string, int> { [limited.EdgeId] = 1 };
        var first = router.Settle("check", "redo", Empty, pending, spent);
        Assert.HasCount(1, first.EdgeDecisions);
        var replay = router.Settle("check", "redo", first.EdgeDecisions, pending, spent);
        Assert.IsEmpty(replay.RetryTargets);
        Assert.IsEmpty(replay.ReadyNodes);
        Assert.IsEmpty(replay.EdgeDecisions);
    }

    [TestMethod]
    public void JoinReevaluatesWhenItsOtherInputIsPrunedLaterInTheSameTransition()
    {
        var router = Router(Edge("root", "left", "join"), Edge("root", "right", "unused"), Edge("unused", "completed", "join"));
        var plan = router.Settle("root", "left", Empty, new HashSet<string> { "unused", "join" }, NoRetries);
        CollectionAssert.AreEqual(new[] { "join" }, plan.ReadyNodes.ToArray());
        CollectionAssert.AreEqual(new[] { "unused" }, plan.SkippedNodes.ToArray());
    }
}
