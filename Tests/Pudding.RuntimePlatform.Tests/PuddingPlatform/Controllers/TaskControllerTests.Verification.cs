using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers;

public sealed partial class TaskControllerTests
{
    [TestMethod]
    public async Task WithdrawAssignment_RequiresWriteAccessAndExactAssignment_ReturnsUnassignedReadyCard()
    {
        var task = await CreateTaskAsync();
        var assigned = await _service.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Assign,
            task.Version, agentId: "worker", skipDispatch: true);
        var api = CreateController(userId: "owner");
        var current = AssertOkDto(await api.Get(WorkspaceId, task.TaskId, default));
        Assert.IsEmpty(current.AllowedTransitions);
        var request = new CommandDto { ExpectedVersion = assigned.Version, ExpectedAssignmentId = assigned.ActiveAssignmentId };
        var denied = await CreateController(userId: "other").WithdrawAssignment(WorkspaceId, task.TaskId, request, default);
        Assert.IsInstanceOfType<ForbidResult>(denied.Result);
        AssertError(await api.WithdrawAssignment(WorkspaceId, task.TaskId, request with { ExpectedAssignmentId = null }, default), 409);
        var result = AssertOkDto(await api.WithdrawAssignment(WorkspaceId, task.TaskId, request, default));
        Assert.AreEqual("Ready", result.Status);
        Assert.IsNull(result.ActiveAssignmentId);
        Assert.DoesNotContain("Reserved", result.AllowedTransitions);
        AssertError(await api.WithdrawAssignment(WorkspaceId, task.TaskId, request, default), 409);
    }

    [TestMethod]
    public async Task SubmitVerification_OnlyOwnedLatestDelivery_ConcurrentRetryAndRevisionChange()
    {
        var task = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId, Title = "周报", AcceptanceCriteria = "文件存在\n核对数字"
        });
        var id = task.TaskId;
        await SetStatusAsync(id, WorkspaceTaskStatus.Ready);
        var api = CreateController(userId: "owner");
        var cmd = new CommandDto { ExpectedVersion = task.Version };
        var user = CreateController(userId: "other");
        Assert.IsInstanceOfType<ForbidResult>((await user.SubmitVerification(WorkspaceId, id, cmd, default)).Result);
        async Task Reject(string error, CommandDto request)
        {
            var result = await api.SubmitVerification(WorkspaceId, id, request, default);
            var response = Assert.IsInstanceOfType<ObjectResult>(result.Result);
            Assert.AreEqual(409, response.StatusCode);
            Assert.AreEqual(error, Assert.IsInstanceOfType<TaskErrorResponse>(response.Value).Code);
        }
        await Reject("completion_requires_gate", cmd);
        var discussion = new TaskDiscussionService(_dbFactory);
        Task<TaskPost> Post(string taskId, bool delivery) => discussion.WriteAsync(WorkspaceId, taskId,
            TaskCommentAuthorKind.User, "owner", new TaskPostDraft("周报", Deliverable: delivery), default);
        var other = await CreateTaskAsync();
        var foreign = await Post(other.TaskId, true);
        var first = await Post(id, true);
        await Reject("completion_requires_gate", cmd with { DeliverableId = foreign.CommentId });
        await Reject("task.version_conflict", cmd with { ExpectedVersion = 999 });
        var detail = AssertOkDto(await api.Get(WorkspaceId, id, default));
        Assert.IsTrue(detail.CanSubmitVerification);
        Assert.DoesNotContain("Completed", detail.AllowedTransitions);
        async Task<TaskVerificationSubmission> Submit()
        {
            var controller = CreateController(userId: "owner");
            var result = await controller.SubmitVerification(WorkspaceId, id, cmd, default);
            var response = Assert.IsInstanceOfType<AcceptedResult>(result.Result);
            Assert.AreEqual(202, response.StatusCode);
            return Assert.IsInstanceOfType<TaskVerificationSubmission>(response.Value);
        }
        var submissions = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(Submit)));
        var original = submissions[0];
        Assert.HasCount(1, submissions.Select(s => s.GateRunId).Distinct().ToArray());
        Assert.AreEqual("queued", original.Status);
        Assert.IsFalse(AssertOkDto(await api.Get(WorkspaceId, id, default)).CanSubmitVerification);
        await Post(id, false);
        Assert.AreEqual(original, await Submit());
        await using var db = await _dbFactory.CreateDbContextAsync();
        Assert.AreEqual(1, await db.EventOutbox.CountAsync(e => e.BusinessRef == id && e.Kind == "task.deliverable.posted"));
        Assert.AreEqual(2, await db.Database.SqlQueryRaw<int>(
            "SELECT json_array_length(required_checks_json) AS Value FROM gate_runs").SingleAsync());
        var denied = await api.Patch(WorkspaceId, id, new() { Status = "Completed", ExpectedVersion = 1 }, default);
        Assert.AreEqual("completion_requires_gate", AssertError(denied, 409).Code);
        await Post(id, true);
        var changedDelivery = await _store.GetTaskAsync(WorkspaceId, id);
        Assert.IsNull(changedDelivery!.CurrentGateRunId);
        Assert.AreEqual(original.DeliveryRevision + 1, changedDelivery.DeliveryRevision);
        await Reject("completion_requires_gate", cmd with { DeliverableId = first.CommentId });
        var revised = await Submit();
        Assert.AreEqual(original.DeliveryRevision + 1, revised.DeliveryRevision);
        Assert.AreNotEqual(original.GateRunId, revised.GateRunId);
        Assert.AreEqual("superseded", await db.Database.SqlQuery<string>($"""
            SELECT status AS Value FROM gate_runs WHERE gate_run_id={original.GateRunId}
            """).SingleAsync());
        await _store.UpdateTaskAsync(new UpdateTaskRequest { TaskId = id, ExpectedVersion = 1, AcceptanceCriteria = "新标准" });
        cmd = cmd with { ExpectedVersion = 2 };
        var changed = await Submit();
        Assert.AreEqual(revised.DeliveryRevision + 1, changed.DeliveryRevision);
        Assert.AreNotEqual(revised.GateRunId, changed.GateRunId);
        Assert.AreEqual(WorkspaceTaskStatus.Ready, (await _store.GetTaskAsync(WorkspaceId, id))!.Status);
        Assert.IsFalse(await db.TaskEvents.AnyAsync(e => e.EventType == TaskEventType.TaskCompleted));
    }

    [TestMethod]
    public async Task Storage_RejectsDirectCompletedInsertAndUpdateAndForeignReceipt()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Ready);
        await using var db = await _dbFactory.CreateDbContextAsync();
        var done = (int)WorkspaceTaskStatus.Completed;
        var insert = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlAsync($"""
            INSERT INTO workspace_tasks(task_id,workspace_id,title,status,priority,execution_window,sort_order,
                version,created_at_utc,updated_at_utc)
            SELECT 'forged',workspace_id,title,{done},priority,execution_window,sort_order,version,
                   created_at_utc,updated_at_utc FROM workspace_tasks
            """));
        StringAssert.Contains(insert.Message, "completion_requires_gate");
        var update = await Assert.ThrowsAsync<SqliteException>(() =>
            db.Database.ExecuteSqlAsync($"UPDATE workspace_tasks SET status={done} WHERE task_id={task.TaskId}"));
        StringAssert.Contains(update.Message, "completion_requires_gate");
        var other = await CreateTaskAsync();
        var completed = await Services.Tasks.VerifiedTaskFixture.CompleteAsync(_dbFactory, other.TaskId);
        var copy = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlAsync($"""
            UPDATE workspace_tasks SET status={done},current_gate_run_id={completed.CurrentGateRunId},
                completion_receipt_id={completed.CompletionReceiptId},completed_at_utc=datetime('now')
            WHERE task_id={task.TaskId}
            """));
        StringAssert.Contains(copy.Message, "completion_requires_gate");
        Assert.AreEqual(WorkspaceTaskStatus.Ready, (await _store.GetTaskAsync(WorkspaceId, task.TaskId))!.Status);
    }

    [TestMethod]
    public async Task ResolveDiscussion_ClosesWithoutCompletionOrDependencyRelease()
    {
        var discussion = await CreateTaskAsync();
        var successor = await CreateTaskAsync();
        var store = new TaskDependencyStore(_dbFactory, TimeProvider.System);
        await store.AddAsync(WorkspaceId, discussion.TaskId, successor.TaskId);
        var api = CreateController(userId: "owner");
        var result = AssertOkDto(await api.ResolveDiscussion(WorkspaceId, discussion.TaskId,
            new() { ExpectedVersion = 1 }, default));
        Assert.AreEqual("Closed", result.Status);
        Assert.AreEqual("discussion_resolved", result.CloseDecision);
        Assert.IsNull(result.CompletedAtUtc);
        await using var db = await _dbFactory.CreateDbContextAsync();
        Assert.IsFalse(await db.TaskEvents.AnyAsync(e => e.EventType == TaskEventType.TaskCompleted));
        Assert.AreEqual(TaskDependencyEvaluationState.Broken,
            (await store.EvaluateAsync(WorkspaceId, successor.TaskId)).State);
    }
}
