using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskStageTests
{
    private async Task SetScopes(params string[] scopes) =>
        await store.UpdateTaskAsync(new() { TaskId = id, ExpectedVersion = await Version(), UpdatedBy = User.Id,
            WritePlan = new(null, scopes, null, null) });

    [TestMethod]
    public async Task ReadOnlyUserCannotTakeOverDecision()
    {
        await Apply();
        await Start(0);
        await Deliver(0);
        await Fails("stage.operator_unavailable", () => Decide(0, actor: new("reader", true)), 403);
    }

    [TestMethod]
    [DataRow("passed", true, "reader", "plan")]
    [DataRow("rejected", true, "reader", "research")]
    [DataRow("rollback", true, "reader", "research")]
    [DataRow("passed", false, "writer", "plan")]
    public async Task DecisionSchedulesWithWritableOwner(string decision, bool revoke, string expectedUser, string key)
    {
        await Apply();
        await Start(0);
        var delivery = await Deliver(0);
        if (decision == "rollback")
        {
            await Decide(0);
            await Start(1);
            delivery = await Deliver(1);
        }
        var reviewer = new StageActor("reader", true);
        await using var db = factory.CreateDbContext();
        var members = await db.WorkspaceMembers.Include(m => m.User).ToListAsync();
        members.Single(m => m.User.UserId == reviewer.Id).AccessLevel = WorkspaceAccessPolicy.Write;
        if (revoke) members.Single(m => m.User.UserId == User.Id).AccessLevel = WorkspaceAccessPolicy.ReadOnly;
        await db.SaveChangesAsync();

        if (decision == "rollback")
            await Act(1, "stage_rollback", new() { ExpectedTaskVersion = await Version(), ExpectedVersion = delivery.Version,
                TargetStageKey = "research", Reason = "补充证据" }, reviewer);
        else await Decide(0, decision, "复核调研", reviewer);

        if (decision == "passed")
            Assert.AreEqual(User.Id, await db.Database.SqlQuery<string>(
                $"SELECT actor Value FROM task_stages WHERE id={delivery.StageId}").SingleAsync());
        var history = (await Room()).RecentTimeline;
        Assert.IsTrue(history.Any(e => e.GetRawText().Contains(delivery.DeliveryId!)));
        Assert.AreEqual(reviewer.Id, history.First().GetProperty("actorId").GetString());
        if (decision != "passed")
            Assert.AreEqual(User.Id, history.First().GetProperty("snapshot").GetProperty("owner").GetString());

        var run = new TaskCompletionSource<StageRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var execution = new Mock<IStageExecution>();
        execution.Setup(e => e.RunAsync(Ws, expectedUser, It.IsAny<WorkspaceTaskEntity>(), It.IsAny<TaskStage[]>(),
            It.Is<TaskStage>(s => s.StageKey == key), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(run.Task);
        using var worker = new StageAutonomousSchedulerWorker(factory, service, execution.Object,
            NullLogger<StageAutonomousSchedulerWorker>.Instance);
        using var stop = new CancellationTokenSource();
        try
        {
            await worker.ScanAsync(stop.Token);
            execution.VerifyAll();
            Assert.AreEqual("running", (await Room()).Stages.Single(s => s.StageKey == key).Status);
        }
        finally { stop.Cancel(); run.TrySetCanceled(); }
    }

    [TestMethod]
    public Task AutomaticPlanWaitsForScopeThenRequiresCurrentDecision() => WithHttp(async client =>
    {
        var template = StagePolicy.Defaults(Ws).Single(x => x.TemplateId == StagePolicy.Standard);
        template.Steps[1] = template.Steps[1] with { GateMode = "auto_gate", RequireHumanApproval = false };
        await settings.TemplateAsync(Ws, template.TemplateId, template, template.Version, default);
        await Apply();
        await Start(0);
        await Deliver(0);
        await Decide(0);
        await Start(1);
        var plan = await Deliver(1);
        Assert.AreEqual("waiting_human", plan.Status);
        Assert.AreEqual("write_scope_required", plan.WaitingReason);
        var room = await Room();
        Assert.AreEqual(plan.DeliveryId, room.PendingHumanStage!.DeliveryId);
        Assert.AreEqual("pending", room.Stages[2].Status);
        var execution = new Mock<IStageExecution>(MockBehavior.Strict);
        using var worker = new StageAutonomousSchedulerWorker(factory, service, execution.Object,
            NullLogger<StageAutonomousSchedulerWorker>.Instance);
        await worker.ScanAsync(default);
        execution.VerifyNoOtherCalls();
        await using var db = factory.CreateDbContext();
        Assert.IsFalse(await db.AgentExecutionReservations.AnyAsync(r => r.Status == "active"));
        var approve = new StageRequest { ExpectedTaskVersion = room.Task.Version, ExpectedVersion = plan.Version,
            Decision = "passed", DeliveryId = plan.DeliveryId };
        await Fails("stage.write_scope_required", () => Act(1, "stage_decide", approve), 409);
        (await client.PatchAsJsonAsync($"tasks/{id}", new { expectedVersion = room.Task.Version,
            writeScopes = new[] { "Source/Tasks" } })).EnsureSuccessStatusCode();
        await Fails("stage.version_conflict", () => Act(1, "stage_decide", approve), 409);
        await Fails("stage.version_conflict", () => Act(1, "stage_decide", approve with { ExpectedTaskVersion = null }), 409);
        room = await Room();
        await Act(1, "stage_decide", approve with { ExpectedTaskVersion = room.Task.Version });
        Assert.IsNull((await Room()).PendingHumanStage);
        Assert.AreEqual("running", (await Start(2)).Status);
    });

    [TestMethod]
    [DataRow("ready")]
    [DataRow("running")]
    [DataRow("failover")]
    [DataRow("rejected")]
    public async Task SkippedPlanReopensResearchIfScopeIsWithdrawn(string step)
    {
        await Apply("quick_fix_fast");
        await Start(0);
        var delivery = await Deliver(0);
        Assert.AreEqual("waiting_human", delivery.Status);
        await SetScopes("src");
        await Act(0, "stage_decide", new() { Decision = "passed", ExpectedTaskVersion = await Version(),
            ExpectedVersion = delivery.Version });
        var run = step == "ready" ? null : await Start(2);
        if (step == "rejected")
        {
            await Deliver(2);
            await Start(3, "b");
        }
        await SetScopes();
        if (step == "failover")
            Assert.IsTrue(await service.TryFailoverAsync(Ws, User.Id, run!, "rate_limited", default));
        var execution = new Mock<IStageExecution>(MockBehavior.Strict);
        if (step == "rejected")
            execution.Setup(e => e.RunAsync(Ws, User.Id, It.IsAny<WorkspaceTaskEntity>(), It.IsAny<TaskStage[]>(),
                It.Is<TaskStage>(s => s.StageKey == "verify"), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StageRequest { Decision = "rejected", Reason = "补充测试" });
        using var worker = new StageAutonomousSchedulerWorker(factory, service, execution.Object,
            NullLogger<StageAutonomousSchedulerWorker>.Instance);
        await worker.ScanAsync(default);
        execution.VerifyAll();
        execution.Verify(e => e.RunAsync(Ws, It.IsAny<string>(), It.IsAny<WorkspaceTaskEntity>(), It.IsAny<TaskStage[]>(),
            It.Is<TaskStage>(s => s.StageKey == "implement"), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        var room = await Room();
        Assert.AreEqual(delivery.DeliveryId, room.PendingHumanStage!.DeliveryId);
        Assert.AreEqual("pending", room.Stages[2].Status);
        Assert.AreEqual(step == "rejected" ? 2 : 1, room.Stages[2].Round);
        Assert.IsNull(room.Stages[2].RunId);
        Assert.AreEqual("pending", room.Stages[3].Status);
        await using var db = factory.CreateDbContext();
        Assert.IsFalse(await db.AgentExecutionReservations.AnyAsync(r => r.Status == "active"));
    }

    [TestMethod]
    public async Task AgentReviewCannotApproveUnscopedImplementation()
    {
        await Apply("quick_fix_fast");
        await Act(0, "edit", new() { ExpectedVersion = (await Room()).Stages[0].Version, GateMode = "agent_review" });
        await SetScopes("src");
        await Start(0);
        Assert.AreEqual("verifying", (await Deliver(0)).Status);
        await SetScopes();
        var review = await Decide(0, actor: new("b"));
        Assert.AreEqual("waiting_human", review.Status);
        await SetScopes("src");
        await Fails("stage.self_review_forbidden", () => Decide(0, actor: new("b")), 403);
        await Act(0, "stage_decide", new() { ExpectedTaskVersion = await Version(),
            ExpectedVersion = review.Version, Decision = "passed" });
        Assert.AreEqual("ready", (await Room()).Stages[2].Status);
    }

    [TestMethod]
    public Task CrossStepRollbackRequiresBothVersionsEvenWhenReady() => WithHttp(async client =>
    {
        await Apply();
        await Start(0);
        await Deliver(0);
        await Decide(0);
        var room = await Room();
        var plan = room.Stages[1];
        var url = $"tasks/{id}/stages/{plan.StageId}/rollback";
        var rollback = new StageRequest { TargetStageKey = "research", Reason = "补充证据", ExpectedTaskVersion = room.Task.Version };
        Assert.AreEqual(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(url, rollback)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(url, rollback with { ExpectedVersion = plan.Version - 1 })).StatusCode);
        Assert.AreEqual(room.Task.Version, await Version());
        (await client.PostAsJsonAsync(url, rollback with { ExpectedVersion = plan.Version })).EnsureSuccessStatusCode();
        Assert.AreEqual("ready", (await Room()).Stages[0].Status);
    });

    [TestMethod]
    public async Task RoomSnapshotRemainsConsistentWhenDecisionCommitsDuringFleetRead()
    {
        await Apply();
        await Start(0);
        var delivered = await Deliver(0);
        var version = await Version();
        var pool = new Mock<IStagePool>();
        pool.Setup(p => p.ListAsync(Ws, id, User.Id, default)).Returns(async () =>
        {
            await service.ActAsync(Ws, id, delivered.StageId, User, "stage_decide",
                new() { Decision = "passed", ExpectedVersion = delivered.Version }, default);
            return [];
        });
        var reader = new TaskStageService(factory, pool.Object, new(models, models));
        var room = await reader.RoomAsync(Ws, id, User.Id, default);
        Assert.AreEqual(version, room.Task.Version);
        Assert.AreEqual(delivered.Version, room.PendingHumanStage!.Version);
        var current = await Room();
        Assert.AreEqual(version + 1, current.Task.Version);
        Assert.AreEqual("ready", current.Stages[1].Status);
    }
}
