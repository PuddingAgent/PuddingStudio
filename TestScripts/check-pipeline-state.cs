#:project ../Source/PuddingPipelineRouting/PuddingPipelineRouting.csproj

using System.Diagnostics;
using PuddingPipelineDsl;
using PuddingPipelineRouting;
using Node = PuddingPipelinePolicy.Contracts.PipelineNodeLifecycleStatus;
using Run = PuddingCode.Pipelines.TaskPipelineRunStatus;

// Run independently of EF, SQLite, the platform and its test host.
var statuses = Enum.GetValues<Node>();
var priority = new Dictionary<Node, Run>
{
    [Node.Running] = Run.Active,
    [Node.Ready] = Run.Active,
    [Node.Claimed] = Run.Active,
    [Node.Verifying] = Run.Active,
    [Node.Deferred] = Run.Active,
    [Node.AwaitingHumanInput] = Run.AwaitingHumanInput,
    [Node.AwaitingStartApproval] = Run.AwaitingApproval,
    [Node.AwaitingHandoffApproval] = Run.AwaitingApproval,
    [Node.Paused] = Run.Paused,
    [Node.Failed] = Run.Failed
};
var timer = Stopwatch.StartNew();
var checks = 0;
VerifyStatus([]);
foreach (var target in statuses)
foreach (var port in new[] { "failed", "FAILED", "completed", null })
foreach (var taken in new[] { true, false })
{
    var graph = new PipelineGraphDocument
    {
        GraphId = "test",
        Title = "Failure routing",
        Edges = [new() { EdgeId = "e", FromNodeId = "a", ToNodeId = "b", SourcePort = port }]
    };
    var nodes = new Dictionary<string, Node> { ["a"] = Node.Failed, ["b"] = target };
    HashSet<string> selected = taken ? ["e"] : [];
    bool expected = taken && target == Node.Completed && port is "failed" or "FAILED";
    if (TaskPipelineStateMachine.IsFailureHandled(graph, nodes, selected) != expected)
        throw new InvalidOperationException($"Unexpected route for target={target}, port={port}, taken={taken}");
    checks++;
}
Console.WriteLine($"{checks} pipeline state checks passed in {timer.Elapsed.TotalMilliseconds:F2} ms.");

void VerifyStatus(Node[] states)
{
    var expected = states.All(s => s is Node.Completed or Node.Skipped)
        ? Run.Completed
        : priority.Where(p => states.Contains(p.Key)).Select(p => p.Value).FirstOrDefault(Run.Active);
    var actual = TaskPipelineStateMachine.Resolve(states);
    if (actual != expected)
        throw new InvalidOperationException($"{string.Join(", ", states)} produced {actual}, expected {expected}");
    checks++;
    if (states.Length < 3)
        foreach (var status in statuses)
            VerifyStatus([.. states, status]);
}
