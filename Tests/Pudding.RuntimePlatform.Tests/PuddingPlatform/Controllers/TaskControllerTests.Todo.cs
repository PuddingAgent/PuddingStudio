using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers;

public sealed partial class TaskControllerTests
{
    [TestMethod]
    [DataRow(WorkspaceTaskStatus.Backlog)]
    [DataRow(WorkspaceTaskStatus.Ready)]
    public async Task CompleteTodo_RecordsNoReceipt_UndoRestoresOnlyThatVersion(WorkspaceTaskStatus status)
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.Add(Card("card", status));
        await db.SaveChangesAsync();
        var api = CreateController(userId: "owner");
        var snapshot = await DeliveryAsync();
        Assert.IsTrue(snapshot.CanCompleteTodo);
        Assert.IsFalse(snapshot.CanStopExecution);
        AssertError(await api.StopExecution(WorkspaceId, "card", new() { ExpectedVersion = 1 }, default), 409);
        Assert.AreEqual("card", (await CatalogAsync(q: "待办")).Items.Single().TaskId);
        var result = AssertOkDto(await api.CompleteTodo(WorkspaceId, "card", new() { ExpectedVersion = 1 }));
        Assert.AreEqual("Completed", result.Status);
        Assert.AreEqual("todo_completed", result.CloseDecision);
        Assert.AreEqual("已办结", result.EndOutcome);
        Assert.IsFalse(result.HistoricalUnverified);
        Assert.IsNull(result.CurrentGateRunId);
        Assert.AreEqual(2, result.Version);
        Assert.IsNull((await _store.GetTaskAsync(WorkspaceId, "card"))!.CompletionReceiptId);
        var delivery = await DeliveryAsync();
        Assert.IsNull(delivery.VerificationId);
        Assert.IsNull(delivery.Signature);
        Assert.IsFalse(delivery.CanCompleteTodo);
        Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>(
            "SELECT (SELECT COUNT(*) FROM gate_runs)+(SELECT COUNT(*) FROM task_acceptance_evidence) AS Value").SingleAsync());
        var row = (await CatalogAsync(outcome: "已办结")).Items.Single();
        Assert.AreEqual(result.CloseDecision, row.CloseDecision);
        Assert.IsFalse(row.HistoricalUnverified);
        Assert.IsEmpty((await CatalogAsync(outcome: "验收通过")).Items);
        AssertError(await api.CompleteTodo(WorkspaceId, "card", new() { ExpectedVersion = 1 }), 409);
        AssertError(await api.UndoCompleteTodo(WorkspaceId, "card", new() { ExpectedVersion = 1 }), 409);
        var undone = AssertOkDto(await api.UndoCompleteTodo(WorkspaceId, "card", new() { ExpectedVersion = 2 }));
        Assert.AreEqual(status.ToString(), undone.Status);
        Assert.AreEqual(3, undone.Version);
        Assert.IsNull(undone.CloseDecision);
        Assert.IsNull(undone.CompletedAtUtc);
        Assert.IsTrue((await DeliveryAsync()).CanCompleteTodo);
        var log = await db.TaskEvents.OrderBy(e => e.Sequence).ToListAsync();
        Assert.HasCount(2, log);
        Assert.AreEqual("todo_completed", log[0].DecisionCode);
        Assert.AreEqual("owner", log[0].ActorId);
        Assert.IsNull(log[0].CorrelationId);
        Assert.AreEqual("todo_reopened", log[1].DecisionCode);
        // A previous undo record cannot authorize an unrelated raw status update.
        var raw = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlAsync($"""
            UPDATE workspace_tasks SET status={(int)WorkspaceTaskStatus.Completed},version=version+1,
                completed_at_utc=datetime('now'),updated_by='owner' WHERE task_id='card'
            """));
        StringAssert.Contains(raw.Message, "completion_requires_gate");
    }

    [TestMethod]
    [DataRow("active", "todo.active_execution", true)]
    [DataRow("waiting", "todo.active_execution", true)]
    [DataRow("assignment", "todo.execution_history", false)]
    [DataRow("workflow", "todo.execution_history", false)]
    [DataRow("packs", "todo.verification_required", false)]
    [DataRow("criteria", "todo.verification_required", false)]
    [DataRow("downstream", "todo.downstream_dependency", false)]
    public async Task CompleteTodo_RejectionAndStopMatrix(string scenario, string code, bool stop)
    {
        await using var db = await InboxDatabase();
        var task = Card("card");
        if (scenario == "active") task.ActiveAssignmentId = "attempt";
        if (scenario == "packs") task.VerificationRulePackIdsJson = """["review"]""";
        if (scenario == "criteria") task.AcceptanceCriteria = "运行回归测试";
        if (scenario == "assignment")
            db.TaskAssignmentAttempts.Add(new()
            {
                WorkspaceId = WorkspaceId, TaskId = "card", AttemptId = "old", AgentId = "worker",
                Status = PuddingPlatform.Data.Entities.AssignmentAttemptStatus.Completed, ReleasedAtUtc = DateTimeOffset.UtcNow
            });
        db.WorkspaceTasks.Add(task);
        await db.SaveChangesAsync();
        if (scenario == "downstream")
            await new TaskDependencyStore(_dbFactory, TimeProvider.System).AddAsync(
                WorkspaceId, "card", (await CreateTaskAsync()).TaskId);
        if (scenario is "workflow" or "waiting")
            await AddRunAsync("card", (int)(scenario == "workflow"
                ? TaskPipelineRunStatus.Completed : TaskPipelineRunStatus.AwaitingHumanInput));
        var snapshot = await DeliveryAsync();
        Assert.IsFalse(snapshot.CanCompleteTodo);
        Assert.AreEqual(stop, snapshot.CanStopExecution);
        var denied = await CreateController(userId: "owner").CompleteTodo(WorkspaceId, "card", new() { ExpectedVersion = 1 });
        Assert.AreEqual(code, AssertError(denied, 409).Code);
        var unchanged = await _store.GetTaskAsync(WorkspaceId, "card");
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, unchanged!.Status);
        Assert.AreEqual(1, unchanged.Version);
        Assert.IsFalse(await db.TaskEvents.AnyAsync(e => e.EventType == TaskEventType.TaskCompleted));
    }

    [TestMethod]
    public async Task CompleteTodo_UndoCannotRewindAnotherUsersActionOrVerifiedCompletion()
    {
        await using var db = await InboxDatabase();
        var task = await CreateTaskAsync();
        var api = CreateController(userId: "owner");
        var done = AssertOkDto(await api.CompleteTodo(WorkspaceId, task.TaskId, new() { ExpectedVersion = 1 }));
        var other = CreateController(userId: "other");
        AssertError(await other.UndoCompleteTodo(WorkspaceId, task.TaskId, new() { ExpectedVersion = done.Version }), 409);
        var verified = await Services.Tasks.VerifiedTaskFixture.CompleteAsync(_dbFactory, (await CreateTaskAsync()).TaskId);
        AssertError(await api.UndoCompleteTodo(WorkspaceId, verified.TaskId, new() { ExpectedVersion = verified.Version }), 409);
        Assert.AreEqual(verified.CompletionReceiptId, (await _store.GetTaskAsync(WorkspaceId, verified.TaskId))!.CompletionReceiptId);
    }

    [TestMethod]
    public async Task CompleteTodo_RequiresWriteAccess_ArchivePreservesDecision()
    {
        var task = await CreateTaskAsync();
        var api = CreateController(userId: "owner");
        var denied = await CreateController(userId: "other").CompleteTodo(WorkspaceId, task.TaskId, new() { ExpectedVersion = 1 });
        Assert.IsInstanceOfType<ForbidResult>(denied.Result);
        var done = AssertOkDto(await api.CompleteTodo(WorkspaceId, task.TaskId, new() { ExpectedVersion = 1 }));
        var archived = AssertOkDto(await api.Archive(WorkspaceId, task.TaskId, new() { ExpectedVersion = done.Version }));
        Assert.AreEqual("已办结", archived.EndOutcome);
        Assert.AreEqual("todo_completed", archived.CloseDecision);
        AssertError(await api.UndoCompleteTodo(WorkspaceId, task.TaskId, new() { ExpectedVersion = archived.Version }), 409);
    }
}
