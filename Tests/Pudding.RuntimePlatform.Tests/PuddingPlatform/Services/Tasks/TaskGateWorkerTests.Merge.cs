using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    private async Task<TaskGatePolicy> MergeCardAsync(string id)
    {
        var card = await RelayPolicyAsync(id);
        card.Workflow!.MaxCost = card.Workflow.MaxRounds = 6;
        card.Workflow.Relay!.ExecutorPool = new("taskCrew", "coder");
        card.Workflow.Relay.VerifierPool = new("taskCrew", "verifier");
        card.Workflow.Relay.MergeBranch = "integration";
        return card;
    }

    [TestMethod]
    [DataRow("clean")]
    [DataRow("conflict")]
    [DataRow("gap")]
    [DataRow("approval")]
    [DataRow("dirty")]
    public async Task Crew_MergeOnlyRevalidatedRebaseAndUnlock(string scenario)
    {
        var card = await MergeCardAsync("one");
        if (scenario == "approval") card.ApproverId = "approver";
        await GitAsync(card.Worktree, "branch", "-M", "integration");
        await using var host = CrewHost();
        var service = host.GetRequiredService<SqliteTaskPipelineService>();
        var run = await PlanCrewAsync(host, card);
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run));
        await service.ReconcileRelayAsync(default);
        await ExecuteTurnAsync(host);
        await service.ReconcileRelayAsync(default);
        await TickAsync(card, service);
        await ExecuteTurnAsync(host);
        await TickAsync(card, service);
        await ReviewAsync();
        await using var db = _factory.CreateDbContext();
        db.WorkspaceTasks.Add(new() { TaskId = "next", WorkspaceId = "ws", Title = "next",
            Status = WorkspaceTaskStatus.Ready, Version = 1 });
        db.TaskDependencies.Add(new() { DependencyId = "edge", WorkspaceId = "ws", PredecessorTaskId = "one",
            SuccessorTaskId = "next", CreatedAtUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        Assert.AreNotEqual(TaskDependencyEvaluationState.Satisfied,
            (await TaskDependencyStore.EvaluateInContextAsync(db, "ws", "next", default))!.State);

        var upstream = scenario == "conflict" ? "Boundary.cs" : "upstream.txt";
        File.WriteAllText(Path.Combine(card.Worktree, upstream), "concurrent change");
        await GitAsync(card.Worktree, "add", upstream);
        await GitAsync(card.Worktree, "commit", "-m", "upstream");
        var tip = await GitAsync(card.Worktree, "rev-parse", "HEAD");
        if (scenario == "gap") _missingTest = "coverage_gap";
        if (scenario == "dirty") File.WriteAllText(Path.Combine(card.Worktree, "private.txt"), "keep");
        if (scenario == "approval")
        {
            await TickAsync(card, service);
            Assert.Contains("approval:", await StatesAsync());
            Assert.AreEqual(2, _calls);
            Assert.AreEqual(tip, await GitAsync(card.Worktree, "rev-parse", "HEAD"));
            var gate = (await db.WorkspaceTasks.SingleAsync(t => t.TaskId == "one")).CurrentGateRunId!;
            Assert.IsTrue(await TaskGateQueue.DecideAsync(db, "ws", "one", gate, "approver", true, default));
        }
        await TickAsync(card, service);
        var final = (await service.GetRunAsync(run))!;
        if (scenario == "dirty")
        {
            Assert.Contains("attention:merge_target_dirty", await StatesAsync());
            Assert.AreEqual(tip, await GitAsync(card.Worktree, "rev-parse", "HEAD"));
            Assert.AreEqual("keep", File.ReadAllText(Path.Combine(card.Worktree, "private.txt")));
            Assert.IsEmpty(final.Handoffs);
            return;
        }
        if (scenario is "conflict" or "gap")
        {
            Assert.Contains("returned:" + (scenario == "conflict" ? "merge_conflict" : "coverage_gap"), await StatesAsync());
            Assert.AreEqual(tip, await GitAsync(card.Worktree, "rev-parse", "HEAD"));
            Assert.IsEmpty(final.Handoffs);
            Assert.Contains("coder-one", final.Nodes.Last().LastVerificationSummary!);
            return;
        }
        Assert.AreEqual(TaskPipelineRunStatus.Completed, final.Status, await StatesAsync());
        Assert.AreEqual(4, _calls);
        Assert.AreEqual(tip, await GitAsync(card.Worktree, "rev-parse", "HEAD^"));
        Assert.IsTrue(File.Exists(Path.Combine(card.Worktree, "Boundary.cs")));
        Assert.IsTrue(File.Exists(Path.Combine(card.Worktree, "upstream.txt")));
        Assert.AreEqual(TaskDependencyEvaluationState.Satisfied,
            (await TaskDependencyStore.EvaluateInContextAsync(db, "ws", "next", default))!.State);
        await TickAsync(card, service);
        Assert.AreEqual(1, await db.TaskEvents.CountAsync(e => e.EventType == TaskEventType.TaskCompleted));
        Assert.IsTrue(final.Nodes.All(n => !Directory.Exists(n.WorkingDirectoryPath)));
    }
}
