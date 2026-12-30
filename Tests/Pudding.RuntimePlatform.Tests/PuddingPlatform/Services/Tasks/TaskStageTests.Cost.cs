using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskStageTests
{
    [TestMethod]
    public async Task Budget_DailyUtcSoftWarningAndTaskHardLimitAreIndependent()
    {
        var limits = new WorkspaceCostLimits
        {
            Task = new() { HardTokens = 100 }, Daily = new() { SoftCost = 2, HardCost = 5 },
            Workspace = new() { SoftTokens = 1000 }
        };
        var options = new TaskCostOptions { Workspaces = { [Ws] = limits } };
        var guard = new TaskCostGuard(Mock.Of<IOptionsMonitor<TaskCostOptions>>(o => o.CurrentValue == options),
            NullLogger<TaskCostGuard>.Instance);
        service = new(factory, models, new(models, models), guard);
        await Apply();
        await using var db = factory.CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        var card = await db.WorkspaceTasks.AsNoTracking().SingleAsync(x => x.TaskId == id);
        void Usage(string key, DateTimeOffset time, decimal cost, long tokens, string ws = Ws) =>
            db.TokenUsageEvents.Add(new()
            {
                SourceId = key, SessionId = key, WorkspaceId = ws, SourceType = "chat_message",
                OccurredAtUtc = time, YearMonth = "2026-12", TotalTokens = tokens, TotalCost = cost
            });
        Usage("yesterday", now.AddDays(-1), 10m, 80);
        Usage("unrelated", now, 100m, 1000, "other");
        Usage("another task", now, 2, 50);
        await db.SaveChangesAsync();
        var warning = await guard.CheckAsync(db, card, now, default);
        Assert.IsNotNull(warning);
        Assert.IsFalse(warning.Pause, warning.Message);
        var stage = await Dispatch();
        Assert.AreEqual("running", stage.Status);
        Assert.AreEqual(1, await db.TaskEvents.CountAsync(e => e.DecisionCode!.StartsWith("task.budget_warning.")));
        Usage("stage-" + stage.RunId, now, 1, 100);
        await db.SaveChangesAsync();
        Assert.IsTrue(await service.CheckRunningBudgetAsync(Ws, stage, User.Id, default));
        var paused = await db.WorkspaceTasks.AsNoTracking().SingleAsync(x => x.TaskId == id);
        Assert.AreEqual(WorkspaceTaskStatus.Blocked, paused.Status);
        Assert.AreEqual(TaskCostGuard.Blocker, paused.BlockerKind);
        Assert.IsFalse(paused.AutoDispatchEnabled);
        Assert.IsFalse(await db.AgentExecutionReservations.AnyAsync(r => r.Status == "active"));
        Assert.AreEqual("ready", (await Room()).Stages[0].Status);
        var inbox = await (await StageInboxAsync()).ReadAsync(Ws, User.Id, false, default);
        Assert.IsTrue(inbox.Items.Single(row => row.TaskId == id).Requests
            .Any(r => r.Kind == "decision" && r.Reason == paused.BlockerReason));
        limits.Task.HardTokens = 200;
        Assert.AreEqual("running", (await Dispatch()).Status);
        Assert.IsNull((await Room()).Task.BlockerKind);
    }

    [TestMethod]
    public void CostGuard_CountsCacheOnceAndChecksEqualityAtBothThresholds()
    {
        var inclusive = new PuddingCliRuntime.CliUsage(30, 10, 15, 5, null, 30);
        Assert.AreEqual(40, TaskCostGuard.FromCli(inclusive).TotalTokens);
        Assert.AreEqual(60, TaskCostGuard.FromCli(inclusive with { InputIncludesCache = false }).TotalTokens);
        var budget = new CostThresholds { SoftTokens = 40, HardTokens = 60, SoftCost = 0.10m, HardCost = 1.20m };
        Assert.IsNull(budget.Check("scope", 39, 0.09m));
        Assert.IsFalse(budget.Check("scope", 40, 0)!.Pause);
        Assert.IsFalse(budget.Check("scope", 0, 0.10m)!.Pause);
        Assert.IsTrue(budget.Check("scope", 60, 0)!.Pause);
        Assert.IsTrue(budget.Check("scope", 0, 1.20m)!.Pause);
    }

    [TestMethod]
    public async Task CostRouting_PrefersAuthorizedSpecialistsAndKeepsRetryOrder()
    {
        await Apply();
        var chain = (await Room()).Stages;
        string[] allowed = ["pool_coding", "pool_reasoning", "pool_lightweight", "pool_reviewer"];
        TaskStage Step(int n) => chain[n] with { Config = chain[n].Config with { AllowedPoolIds = allowed } };
        Assert.AreEqual("pool_lightweight", StageModelRouter.ByPurpose(Step(0), "查卡和日志检索", false).First());
        Assert.AreEqual("pool_reasoning", StageModelRouter.ByPurpose(Step(0), "疑难根因", false).First());
        Assert.AreEqual("pool_reasoning", StageModelRouter.ByPurpose(Step(1), "架构", false).First());
        Assert.AreEqual("pool_reviewer", StageModelRouter.ByPurpose(Step(3), "验收", false).First());
        CollectionAssert.AreEqual(allowed, StageModelRouter.ByPurpose(Step(3), "重试", true).ToArray());
    }
}
