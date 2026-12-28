using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingAgentRuntimeBridge;
using PuddingCode.Pipelines;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    private bool _parallelCrew;
    private string? _parentCardId;

    private async Task<string> SplitChildAsync(string name, string parent)
    {
        var store = new SqliteWorkspaceTaskStore(_factory);
        var scope = name == "one" ? "Boundary.cs" : "Second.cs";
        var child = await store.CreateTaskAsync(new()
        {
            WorkspaceId = "ws", Title = name, CreatedBy = "planner-id",
            AcceptanceCriteria = "reject overflow\ninclude boundary test",
            WritePlan = new(null, [scope], null, null)
        });
        var linked = await store.SetParentTaskIdAsync(child.TaskId, parent, child.Version, "planner-id");
        var commands = new TaskCommandService(store, _factory);
        await commands.PatchAsync("ws", child.TaskId, linked.Version, null, null, null, null, null,
            null, null, null, null, status: WorkspaceTaskStatus.Ready, updatedBy: "planner-id");
        return child.TaskId;
    }
    private int _arrivals;
    private readonly TaskCompletionSource _bothCoding = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Fake only the external provider at the runtime port. Leases, workflow admission, journal,
    // actual Git worktrees, test processes, review store and task completion use production code.
    private sealed class CrewBridges(TaskGateWorkerTests fixture, ServiceProvider host,
        BuiltInApiRuntimeBridgeFactory builtin) : IAgentRuntimeBridgeFactory<TurnExecutionContext>, IWorkflowNodeTurnExecutor
    {
        public IAgentRuntimeBridge Bind(TurnExecutionContext context) =>
            context.ExecutionProvider == RuntimeBridgeProviderBinding.BuiltIn ? builtin.Bind(context) :
                new WorkflowNodeRuntimeBridge(context, context.WorkflowNode!, this);

        public async Task<PipelineNodeAgentTurnResult> ExecuteAcceptedAsync(WorkflowNodeInvocation invocation,
            RuntimeExecutionIdentity execution, CancellationToken ct)
        {
            var request = invocation.Request;
            Assert.IsTrue(await host.GetRequiredService<IWorkflowNodeTurnQueue>().TryStartAsync(execution.CommandId!, execution.RunId, ct));
            Assert.IsEmpty(request.ConversationHistory);
            if (request.ExecutorMode == "crewVerifier")
            {
                Assert.AreEqual("cli:antigravity", invocation.ProviderId);
                Assert.DoesNotContain("private-writer", request.Prompt);
                return new() { Succeeded = true, Reply = fixture.Sign(request.Prompt) };
            }
            if (Interlocked.Increment(ref fixture._arrivals) == 2) fixture._bothCoding.TrySetResult();
            await fixture._bothCoding.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            var first = request.TaskId == fixture._policies[0].TaskId;
            Assert.AreEqual(first ? "cli:codex" : "cli:dsh", invocation.ProviderId);
            var name = first ? "Boundary" : "Second";
            File.WriteAllText(Path.Combine(request.WorkingDirectoryPath, name + ".cs"), $$"""
                using Microsoft.VisualStudio.TestTools.UnitTesting;
                namespace Sample;
                [TestClass] public class {{name}} {
                  static bool OK(int x) => x < 10;
                  [TestMethod] public void Rejects() => Assert.IsFalse(OK(10), "boundary violation");
                }
                """);
            return new() { Succeeded = true, Reply = "private-writer" };
        }
    }

    [TestMethod]
    public async Task Crew_ParallelCliBindings_IndependentSignatures_SerialMerge()
    {
        _parallelCrew = _real = true;
        var store = new SqliteWorkspaceTaskStore(_factory);
        _parentCardId = (await store.CreateTaskAsync(new() { WorkspaceId = "ws", Title = "parent",
            CreatedBy = "planner-id" })).TaskId;
        var a = await MergeCardAsync("one");
        var b = await MergeCardAsync("two");
        b.Worktree = a.Worktree;
        b.BaseCommit = a.BaseCommit;
        var check = b.Checks[0];
        check.Paths = ["Second.cs"];
        check.Tests = ["Sample.Second.Rejects"];
        check.Mutation!.File = check.Paths[0];
        check.Mutation.Test = check.Tests[0];
        await GitAsync(a.Worktree, "branch", "-M", "integration");
        await using var db = _factory.CreateDbContext();
        Assert.HasCount(2, await store.ListChildrenAsync("ws", _parentCardId));
        await using var host = CrewHost();
        var service = host.GetRequiredService<SqliteTaskPipelineService>();
        var one = await PlanCrewAsync(host, a);
        var two = await PlanCrewAsync(host, b);
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(one));
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(two));
        await service.ReconcileRelayAsync(default);
        var writers = await db.ChatExecutionCommands.Where(c => c.Status == "pending").ToListAsync();
        Assert.HasCount(2, writers);
        Assert.IsTrue(writers.All(c => c.ExecutionProviderJson != null));
        var nodes = new[] { (await service.GetRunAsync(one))!.Nodes.Last(), (await service.GetRunAsync(two))!.Nodes.Last() };
        Assert.AreNotEqual(nodes[0].WorkingDirectoryPath, nodes[1].WorkingDirectoryPath);
        Assert.AreNotEqual(nodes[0].GitBranchName, nodes[1].GitBranchName);
        await Task.WhenAll(ExecuteTurnAsync(host), ExecuteTurnAsync(host));
        await service.ReconcileRelayAsync(default);
        await Task.WhenAll(TickAsync(a, service), TickAsync(b, service));
        // One verifier on the parent. The second card must wait until the first signature settles.
        for (var i = 0; i < 2; i++)
        {
            if (i == 1) await Task.WhenAll(TickAsync(a, service), TickAsync(b, service));
            var pending = await db.ChatExecutionCommands.SingleAsync(c => c.Status == "pending");
            Assert.AreEqual("verifier-shared", pending.AgentInstanceId);
            await ExecuteTurnAsync(host);
            await Task.WhenAll(TickAsync(a, service), TickAsync(b, service));
        }
        Assert.AreEqual(2, await db.ChatExecutionCommands.CountAsync(c => c.AgentInstanceId == "verifier-shared"));
        await ReviewAsync();
        await Task.WhenAll(TickAsync(a, service), TickAsync(b, service));
        Assert.AreEqual(2, await db.WorkspaceTasks.CountAsync(t => t.Status == WorkspaceTaskStatus.Completed), await StatesAsync());
        Assert.AreEqual(2, await db.Database.SqlQueryRaw<int>(
            "SELECT count(*) Value FROM workflow_merges WHERE merged IS NOT NULL").SingleAsync());
        Assert.AreEqual(8, _calls);
        Assert.AreEqual(2, await db.MessageDeliveries.CountAsync());
        Assert.IsFalse(await db.RoomMessages.AnyAsync(m => m.FromId.StartsWith("coder-") || m.FromId.StartsWith("verifier-")));
        Assert.AreEqual("2", await GitAsync(a.Worktree, "rev-list", "--count", a.BaseCommit + "..HEAD"));
        Assert.IsTrue(File.Exists(Path.Combine(a.Worktree, "Boundary.cs")));
        Assert.IsTrue(File.Exists(Path.Combine(a.Worktree, "Second.cs")));
        await Task.WhenAll(TickAsync(a, service), TickAsync(b, service));
        Assert.IsTrue(nodes.All(n => !Directory.Exists(n.WorkingDirectoryPath)));
    }
}
