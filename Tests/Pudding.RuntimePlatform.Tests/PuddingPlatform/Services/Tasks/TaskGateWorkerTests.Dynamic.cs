using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    [TestMethod]
    public async Task DynamicReview_ConsumesUnconfiguredDeliveryAndReturnsMissingEvidence()
    {
        await PostCardAsync();
        await QueuePostAsync("approver");
        _policies.Clear();
        using var worker = RecoveryWorker(null);
        await worker.ScanAsync(default);
        await using var db = _factory.CreateDbContext();
        var row = await db.WorkspaceTasks.SingleAsync(x => x.TaskId == "one");
        Assert.AreEqual(WorkspaceTaskStatus.Blocked, row.Status);
        Assert.AreEqual("task.checklist_incomplete", row.BlockerKind);
        Assert.Contains("testSpec", row.BlockerReason!);
        Assert.IsNull(row.CurrentGateRunId);
        Assert.IsNull(row.CompletionReceiptId);
        Assert.IsEmpty(await TaskGateQueue.CandidatesAsync(db, [], default));
    }

    [TestMethod]
    [DataRow("passed")]
    [DataRow("rejected")]
    public async Task DynamicReview_BindsSessionAndHandsOffExactlyOnce(string decision)
    {
        var path = await EvidenceCardAsync();
        await using var db = _factory.CreateDbContext();
        var task = await db.WorkspaceTasks.SingleAsync(x => x.TaskId == "card");
        task.ActiveAssignmentId = "a-card";
        task.Status = WorkspaceTaskStatus.InProgress;
        db.TaskAssignmentAttempts.Add(new() { AttemptId = "a-card", TaskId = "card", WorkspaceId = "ws",
            AgentId = "writer", Status = AssignmentAttemptStatus.InProgress, ActiveAtUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        await BindAsync(new() { TaskId = "card", Worktree = path });
        (await db.TaskExecutionBindings.SingleAsync()).SessionId = "secret-chat-a-card";
        await db.SaveChangesAsync();
        await PlanAsync();
        var manager = new WorkspaceTaskAdminService(_factory);
        var hook = new TaskChecklistReminderHook(manager);
        var context = new AgentLoopContext { WorkspaceId = "ws", AgentInstanceId = "writer", SessionId = "secret-chat-a-card",
            AgentTemplateId = "test", UserMessage = "test", MaxRounds = 1 };
        var before = new SkillResult { Success = true, Output = "{}" };
        var after = await hook.OnToolResultTransformingAsync(context, 1, "task_comment", "{}", before);
        Assert.Contains("headCommit", after.Output);
        Assert.IsNull(await manager.ReminderAsync("ws", "writer", "foreign", default));
        await ImplementAsync(path);
        await ChangeAsync(new() { ExpectedVersion = 5, ReviewerId = "reviewer" }, action: "request_review");
        using var worker = RecoveryWorker(null);
        await worker.ScanAsync(default);
        await worker.ScanAsync(default);
        await db.Entry(task).ReloadAsync();
        Assert.AreEqual(WorkspaceTaskStatus.NeedsReview, task.Status, task.BlockerReason);
        Assert.IsNull(task.ActiveAssignmentId);
        Assert.IsNull(task.CurrentGateRunId);
        Assert.IsNull(task.CompletionReceiptId);
        var view = await ChangeAsync(new(), "reviewer", "checklist_get");
        Assert.DoesNotContain("secret-chat", view.GetRawText());
        var review = view.GetProperty("steps")[4].GetProperty("evidence").GetProperty("reviewId").GetString();
        var sign = new TaskEvidenceInput { ExpectedVersion = task.Version, Decision = decision, ReviewId = review, Summary = "边界检查" };
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => ChangeAsync(sign, "other", "verify_signoff"));
        var result = await ChangeAsync(sign, "reviewer", "verify_signoff");
        Assert.AreEqual(decision == "passed", result.GetProperty("readyToMerge").GetBoolean());
        var status = await db.Database.SqlQuery<string>($"SELECT status AS Value FROM gate_runs WHERE gate_run_id={review}").SingleAsync();
        Assert.AreEqual(decision == "passed" ? "ready_to_merge" : "returned", status);
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => ChangeAsync(sign, "reviewer", "verify_signoff"));
    }
}
