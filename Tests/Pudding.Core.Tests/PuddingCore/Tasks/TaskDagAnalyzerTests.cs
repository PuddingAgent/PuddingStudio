using PuddingCode.Tasks;

namespace PuddingCoreTests.Tasks;

[TestClass]
public class TaskDagAnalyzerTests
{
    private static TaskDependency Edge(string a, string b, bool early = false) => new()
    {
        WorkspaceId = "ws", DependencyId = a + b, PredecessorTaskId = a, SuccessorTaskId = b,
        CreatedAtUtc = DateTimeOffset.UnixEpoch, Kind = "finish_to_start", AllowEarlyResearch = early
    };

    [TestMethod]
    public void MixedBranches_UnlockIndependently_AndJoinOnlyWhenAllDone()
    {
        var nodes = "ABCDE".Select(x => new TaskDagNode(x.ToString(), WorkspaceTaskStatus.Ready, "parent")).ToArray();
        TaskDependency[] edges = [Edge("C", "B"), Edge("B", "A"), Edge("D", "E")];
        TaskDagAnalysis Graph() => TaskDagAnalyzer.Analyze(nodes, edges, "parent");
        var result = Graph();
        CollectionAssert.AreEqual(new[] { 2, 1, 0, 0, 1 }, nodes.Select(n => result.Positions[n.TaskId].WaveIndex).ToArray());
        CollectionAssert.AreEqual(new[] { "C", "D" }, result.ReadyFrontier);
        CollectionAssert.AreEqual(result.ReadyFrontier, result.ForkJoin.EntryTaskIds);
        CollectionAssert.AreEqual(new[] { "A", "E" }, result.ForkJoin.TerminalTaskIds);
        CollectionAssert.AreEqual(new[] { "C", "B", "A" }, result.CriticalPath);
        nodes[3] = nodes[3] with { Status = WorkspaceTaskStatus.Completed };
        CollectionAssert.AreEqual(new[] { "C", "E" }, Graph().ReadyFrontier);
        nodes[4] = nodes[4] with { Status = WorkspaceTaskStatus.Completed };
        Assert.IsFalse(Graph().ForkJoin.AllJoined);
        Assert.AreEqual(1, Graph().ForkJoin.CompletedLeafCount);
        nodes = nodes.Select(n => n with { Status = WorkspaceTaskStatus.Completed }).ToArray();
        Assert.IsTrue(Graph().ForkJoin.AllJoined);
        CollectionAssert.AreEqual(new[] { "A", "C", "B", "A" }, TaskDagAnalyzer.FindCyclePath(edges, "A", "C"));
        Assert.IsNull(TaskDagAnalyzer.FindCyclePath(edges, "D", "B"));
    }

    [TestMethod]
    public void EarlyResearchRequiresEveryWaitingEdge_AndCannotOverrideBroken()
    {
        var a = new TaskDagNode("a", WorkspaceTaskStatus.Ready);
        var b = new TaskDagNode("b", WorkspaceTaskStatus.Ready);
        var c = new TaskDagNode("c", WorkspaceTaskStatus.Ready, "a", "research");
        TaskDagAnalysis Graph(bool early = true) => TaskDagAnalyzer.Analyze([a, b, c],
            [Edge("a", "c", true), Edge("b", "c", early)], "a");
        Assert.IsEmpty(Graph(false).ReadyFrontier);
        CollectionAssert.AreEqual(new[] { "c" }, Graph().ReadyFrontier);
        c = c with { CurrentStageKey = "implement" };
        Assert.AreEqual("waiting_dependency", Graph().Positions["c"].DagState);
        b = b with { Status = WorkspaceTaskStatus.Cancelled };
        Assert.AreEqual("dependency_broken", Graph().Positions["c"].DagState);
        CollectionAssert.AreEqual(new[] { "b" }, Graph().Positions["c"].BrokenByTaskIds);
        CollectionAssert.AreEqual(new[] { "a" }, Graph().Positions["c"].WaitingOnTaskIds);
    }
}
