using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Services.ExecutionBudgets;
using PuddingPlatform.Services.Pipelines;
using PuddingWorkspaceIsolation;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    private SqliteTaskPipelineService Pipeline(bool weak)
    {
        var runner = new Mock<ITaskPipelineNodeAgentRunner>(MockBehavior.Strict);
        runner.Setup(r => r.RunNodeTurnAsync(It.IsAny<PipelineNodeAgentTurnRequest>(), It.IsAny<CancellationToken>()))
            .Returns((PipelineNodeAgentTurnRequest request, CancellationToken ct) =>
            {
                var text = $$"""
                    using Microsoft.VisualStudio.TestTools.UnitTesting;
                    namespace Sample;
                    [TestClass] public class Boundary {
                      static bool OK(int x) => x < 10;
                      [TestMethod] public void Rejects() => Assert.IsFalse(OK({{(weak && request.Attempt == 1 ? 11 : 10)}}), "boundary violation");
                    }
                    """;
                File.WriteAllText(Path.Combine(request.WorkingDirectoryPath, "Boundary.cs"), text);
                return Task.FromResult(new PipelineNodeAgentTurnResult
                {
                    Succeeded = true, Reply = "self-reported pass", SubAgentRunId = $"writer-{request.Attempt}",
                    Usage = new() { PromptTokens = 18, CompletionTokens = 6 }
                });
            });
        return new(_factory, new WorkspaceIsolationManager(), runner.Object, NullLogger<SqliteTaskPipelineService>.Instance,
            workspaceRootResolver: _ => _root.FullName, gates: this);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WorkflowSingle_OneSlot_OfflineRestart_OneHandoffAndOneSettlement(bool weak)
    {
        // Execute the generated .NET boundary test and its mutant for both revisions of the repair path.
        _real = weak;
        var policy = await CardAsync(workflow: true);
        var service = Pipeline(weak);
        var request = new StartPipelineRunRequest
        {
            WorkspaceId = "ws", TaskId = policy.TaskId, GraphId = "authoritative-single", RequestId = "click"
        };
        var run = await service.StartRunAsync(request);
        Assert.AreEqual(1, service.ExecutionLimit);
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
        var node = (await service.GetRunAsync(run.RunId))!.Nodes.Single();
        Assert.AreEqual(PipelineNodeLifecycleStatus.Verifying, node.Status, node.LastVerificationSummary);
        Assert.AreNotEqual(policy.Worktree, node.WorkingDirectoryPath);
        Assert.IsFalse(File.Exists(Path.Combine(policy.Worktree, "Boundary.cs")));
        await using var db = _factory.CreateDbContext();
        var task = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
        Assert.IsNotNull(task.CurrentGateRunId);
        Assert.AreEqual(task.CurrentGateRunId, node.LastVerificationSummary);
        await SqliteTaskPipelineService.RecoverInterruptedNodesAsync(db, long.MaxValue, default);
        service = Pipeline(weak);
        Assert.AreEqual(run.RunId, (await service.StartRunAsync(request)).RunId);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Verifying, (await service.GetRunAsync(run.RunId))!.Nodes.Single().Status);
        var probe = await service.SeedIssueToCommitTemplateAsync("ws");
        var ready = await service.StartRunAsync(new() { WorkspaceId = "ws", GraphId = probe.GraphId });
        Assert.Contains(ready.RunId, await SqliteTaskPipelineService.ListDispatchSlotsAsync(db, 1, default, 1));
        var claim = await PuddingPlatform.Services.Tasks.TaskGateQueue.ClaimAsync(db, policy, 1, default, 1);
        Assert.IsNotNull(claim);
        Assert.IsEmpty(await SqliteTaskPipelineService.ListDispatchSlotsAsync(db, 1, default, 1));
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(ready.RunId));
        await db.Database.ExecuteSqlRawAsync("UPDATE gate_runs SET lease_until_utc=datetime('now','-1 second')");
        await service.CancelRunAsync(ready.RunId);
        await TickAsync(policy);
        if (weak)
        {
            Assert.AreEqual("returned:mutation_survived", await StatesAsync());
            var returned = (await service.GetRunAsync(run.RunId))!.Nodes.Single();
            Assert.AreEqual(2, returned.Attempt);
            Assert.AreEqual(PipelineNodeLifecycleStatus.Ready, returned.Status);
            Assert.Contains("trxHash", returned.LastVerificationSummary);
            Assert.IsEmpty((await service.GetRunAsync(run.RunId))!.Handoffs);
            Assert.IsFalse(await db.TaskDispatchOutbox.AnyAsync());
            Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
            await TickAsync(policy);
        }
        Assert.Contains("review:", await StatesAsync());
        await ReviewAsync();
        await Task.WhenAll(TickAsync(policy), TickAsync(policy));
        await TickAsync(policy);
        var completed = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
        Assert.AreEqual(WorkspaceTaskStatus.Completed, completed.Status, await StatesAsync());
        Assert.IsNotNull(completed.CompletionReceiptId);
        Assert.AreEqual(1, await db.TaskEvents.CountAsync(e => e.EventType == TaskEventType.TaskCompleted));
        Assert.AreEqual(1, await db.ReviewJobs.CountAsync());
        Assert.HasCount(1, _inputs);
        var final = (await Pipeline(weak).GetRunAsync(run.RunId))!;
        Assert.AreEqual(TaskPipelineRunStatus.Completed, final.Status);
        Assert.AreEqual(completed.CurrentGateRunId, final.Handoffs.Single().HandoffId);
        var budget = await new ExecutionBudgetStore(_factory).ReadAsync(new("task:one"));
        Assert.AreEqual(weak ? 2 : 1, budget.Calls);
        Assert.AreEqual((decimal)budget.Calls, budget.Cost);
        Assert.AreEqual(0, budget.ActiveAttempts);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WorkflowSingle_StaleOrCancelledWaitCannotSettle(bool cancel)
    {
        var policy = await CardAsync(workflow: true);
        var service = Pipeline(false);
        var run = await service.StartRunAsync(new() { WorkspaceId = "ws", TaskId = "one", GraphId = "authoritative-single" });
        await service.ExecuteNextReadyNodeAsync(run.RunId);
        await using var db = _factory.CreateDbContext();
        var before = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
        Assert.IsNotNull(before.CurrentGateRunId);
        if (cancel) await service.CancelRunAsync(run.RunId);
        else await db.Database.ExecuteSqlRawAsync("UPDATE workspace_tasks SET description='new requirements'");
        await TickAsync(policy);
        var after = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
        Assert.IsNull(after.CurrentGateRunId);
        Assert.IsNull(after.CompletionReceiptId);
        Assert.IsGreaterThan(before.DeliveryRevision, after.DeliveryRevision);
        Assert.AreEqual(cancel ? TaskPipelineRunStatus.Cancelled : TaskPipelineRunStatus.Failed,
            (await service.GetRunAsync(run.RunId))!.Status);
        Assert.IsEmpty((await service.GetRunAsync(run.RunId))!.Handoffs);
    }

    [TestMethod]
    [DataRow("rounds")]
    [DataRow("attempts")]
    [DataRow("cost")]
    [DataRow("deadline")]
    public async Task WorkflowSingle_BudgetExhaustionStopsRepair(string limit)
    {
        var policy = await CardAsync(workflow: true);
        var limits = policy.Workflow!;
        if (limit == "rounds") limits.MaxRounds = 1;
        if (limit == "attempts") limits.MaxAttempts = 1;
        if (limit == "cost") limits.MaxCost = 1;
        var service = Pipeline(true);
        var run = await service.StartRunAsync(new() { WorkspaceId = "ws", TaskId = "one", GraphId = "authoritative-single" });
        await service.ExecuteNextReadyNodeAsync(run.RunId);
        await using var db = _factory.CreateDbContext();
        if (limit == "deadline") await db.Database.ExecuteSqlRawAsync("UPDATE gate_runs SET deadline_utc=datetime('now','-1 second')");
        await TickAsync(policy);
        Assert.AreEqual(WorkspaceTaskStatus.Blocked, (await db.WorkspaceTasks.SingleAsync()).Status, await StatesAsync());
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(run.RunId));
        Assert.IsEmpty((await service.GetRunAsync(run.RunId))!.Handoffs);
        Assert.AreEqual(1, (await new ExecutionBudgetStore(_factory).ReadAsync(new("task:one"))).Calls);
    }
}
