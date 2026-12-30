using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    private static TaskAdminCommandRequest ManagerCommand(string command) => new()
    {
        WorkspaceId = "ws", TaskId = "one", ActorId = "approver", Command = command,
        ExpectedVersion = 1, Reason = "保留交付并结束跟踪", ExpectedVerificationId = "not-a-receipt"
    };

    [TestMethod]
    public async Task MissingPolicy_AcceptExplainsRecovery_ThenOriginalSubmissionCanResume()
    {
        var policy = await CardAsync();
        _policies.Clear();
        _policies.Add(new() { WorkspaceId = "other", TaskId = "one" });
        _policies.Add(new() { WorkspaceId = "ws", TaskId = "other" });
        var manager = new WorkspaceTaskAdminService(_factory, gates: this);
        using var worker = RecoveryWorker(null);
        await worker.ScanAsync(default);
        await using var db = _factory.CreateDbContext();
        var id = (await db.WorkspaceTasks.AsNoTracking().SingleAsync()).CurrentGateRunId;
        var error = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            manager.ApplyCommandAsync(ManagerCommand("accept")));
        Assert.AreEqual(TaskErrorCode.CompletionRequiresGate, error.ErrorCode);
        StringAssert.Contains(error.Message, "尚未配置自动验收规则");
        StringAssert.Contains(error.Message, "关闭");
        Assert.DoesNotContain("仍有执行在运行", error.Message);
        var card = await manager.GetTaskAsync("ws", "one", includeVerification: true);
        Assert.AreEqual(error.Message, card!.VerificationHint);
        Assert.IsNull(card.VerificationId);
        Assert.AreEqual("queued:", await StatesAsync());
        Assert.AreEqual(0, _calls);

        _policies.Add(policy);
        Assert.IsNull((await manager.GetTaskAsync("ws", "one", includeVerification: true))!.VerificationHint);
        await worker.ScanAsync(default);
        Assert.AreEqual("review:", await StatesAsync());
        Assert.AreEqual(id, (await db.WorkspaceTasks.AsNoTracking().SingleAsync()).CurrentGateRunId);
    }

    [TestMethod]
    public async Task MissingPolicy_CloseStoppedAssignmentOnce_WithoutCompletionOrBlocked()
    {
        await CardAsync();
        _policies.Clear();
        var manager = new WorkspaceTaskAdminService(_factory, gates: this);
        var close = ManagerCommand("close");
        var error = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            manager.ApplyCommandAsync(close with { Reason = " " }));
        Assert.AreEqual(TaskErrorCode.TaskReasonRequired, error.ErrorCode);
        var stale = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            manager.ApplyCommandAsync(close with { ExpectedVersion = 2 }));
        Assert.AreEqual(TaskErrorCode.TaskVersionConflict, stale.ErrorCode);
        await manager.ApplyCommandAsync(close);
        await using var db = _factory.CreateDbContext();
        var task = await db.WorkspaceTasks.SingleAsync();
        Assert.AreEqual(WorkspaceTaskStatus.Closed, task.Status);
        Assert.AreEqual(2, task.Version);
        Assert.IsNull(task.ActiveAssignmentId);
        Assert.IsNull(task.CurrentGateRunId);
        Assert.IsNull(task.CompletionReceiptId);
        Assert.IsNull(task.CompletedAtUtc);
        var attempt = await db.TaskAssignmentAttempts.SingleAsync();
        Assert.IsNotNull(attempt.ReleasedAtUtc);
        Assert.AreEqual(AssignmentAttemptStatus.Cancelled, attempt.Status);
        var closed = await db.TaskEvents.SingleAsync();
        Assert.AreEqual(TaskEventType.TaskClosed, closed.EventType);
        Assert.AreEqual(attempt.AttemptId, closed.AssignmentId);
        Assert.AreEqual(await db.Database.SqlQueryRaw<string>("SELECT gate_run_id Value FROM gate_runs").SingleAsync(),
            closed.CorrelationId);
        StringAssert.Contains(closed.DecisionCode!, close.Reason!);
        Assert.AreEqual("superseded:delivery_changed", await StatesAsync());
        Assert.IsEmpty(await TaskGateQueue.CandidatesAsync(db, [], default));
        Assert.IsEmpty(await TaskGateStore.VerifiedDeliveriesAsync(db, "ws", ["one"], default));
    }

    [TestMethod]
    [DataRow("running")]
    [DataRow("unconfirmed")]
    [DataRow("configured")]
    [DataRow("duplicate")]
    [DataRow("leased")]
    [DataRow("requeued")]
    [DataRow("wrong-agent")]
    [DataRow("wrong-session")]
    [DataRow("approval")]
    [DataRow("retrying")]
    [DataRow("reservation")]
    [DataRow("cancel")]
    [DataRow("archive")]
    public async Task MissingPolicy_CloseOnlyAppliesToIdleUnclaimedGate(string mode)
    {
        var policy = await CardAsync(reserve: mode == "reservation");
        var manager = new WorkspaceTaskAdminService(_factory, gates: this);
        await using var db = _factory.CreateDbContext();
        if (mode == "running")
            await db.ExecutionRuns.ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "running")
                .SetProperty(r => r.CompletedAt, (long?)null));
        if (mode == "unconfirmed") await db.ExecutionRuns.ExecuteDeleteAsync();
        if (mode == "wrong-agent") await db.ChatExecutionCommands.ExecuteUpdateAsync(u =>
            u.SetProperty(c => c.AgentInstanceId, "other"));
        if (mode == "wrong-session") await db.ExecutionRuns.ExecuteUpdateAsync(u =>
            u.SetProperty(r => r.ConversationId, "other"));
        if (mode == "approval") await db.WorkspaceTasks.ExecuteUpdateAsync(u =>
            u.SetProperty(t => t.BlockerKind, "approval_required"));
        if (mode == "retrying") await db.ChatExecutionCommands.ExecuteUpdateAsync(u =>
            u.SetProperty(c => c.Status, "pending"));
        if (mode == "requeued") await db.Database.ExecuteSqlRawAsync("UPDATE gate_runs SET lease_generation=1");
        if (mode == "leased") Assert.IsNotNull(await TaskGateQueue.ClaimAsync(db, policy, 1, default));
        if (mode == "duplicate") _policies.Add(policy);
        else if (mode != "configured") _policies.Clear();
        var error = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            manager.ApplyCommandAsync(ManagerCommand(mode is "cancel" or "archive" ? mode : "close")));
        Assert.AreEqual(mode == "archive" ? TaskErrorCode.TaskInvalidTransition : TaskErrorCode.TaskStateConflict,
            error.ErrorCode);
        var task = await db.WorkspaceTasks.SingleAsync();
        Assert.AreEqual(WorkspaceTaskStatus.InProgress, task.Status);
        Assert.AreEqual("a-one", task.ActiveAssignmentId);
        Assert.IsNotNull(task.CurrentGateRunId);
        Assert.IsNull((await db.TaskAssignmentAttempts.SingleAsync()).ReleasedAtUtc);
        Assert.IsFalse(await db.TaskEvents.AnyAsync());
    }

    [TestMethod]
    public async Task MissingPolicy_PostAndDuplicatePolicy_ReportDifferentNextSteps()
    {
        var policy = await PostCardAsync();
        await QueuePostAsync();
        var manager = new WorkspaceTaskAdminService(_factory, gates: this);
        _policies.Clear();
        foreach (var duplicate in new[] { false, true })
        {
            if (duplicate) _policies.AddRange([policy, policy]);
            var error = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
                manager.ApplyCommandAsync(ManagerCommand("accept")));
            var delivery = await new TaskDeliveryReader(_factory, new(_factory, new(), gates: CurrentValue))
                .ReadAsync("ws", "one", "approver", true, false, default);
            var reason = duplicate ? "只保留一条" : "尚未配置自动验收规则";
            StringAssert.Contains(error.Message, reason);
            StringAssert.Contains(delivery.Gap!, reason);
            Assert.IsFalse(delivery.CanAccept);
            Assert.IsFalse(delivery.Checking);
            Assert.AreEqual("queued:", await StatesAsync());
        }
    }
}
