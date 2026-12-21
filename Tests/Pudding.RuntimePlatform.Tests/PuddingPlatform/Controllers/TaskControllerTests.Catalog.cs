using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers;

public sealed partial class TaskControllerTests
{
    private async Task<TaskCatalogPageDto> CatalogAsync(string scope = "all", string? q = null,
        string? executor = null, string? outcome = null, int limit = 50, string? cursor = null,
        string? priority = null, bool onlyBlocked = false, bool onlyAutoDispatch = false)
    {
        var result = await CreateController().Catalog(WorkspaceId, scope, q, executor, outcome, priority, limit, cursor,
            onlyBlocked: onlyBlocked, onlyAutoDispatch: onlyAutoDispatch);
        return Assert.IsInstanceOfType<TaskCatalogPageDto>(Assert.IsInstanceOfType<OkObjectResult>(result.Result).Value);
    }

    private static TaskEventEntity CatalogEvent(string id, long sequence, TaskEventType kind,
        string? code = null, string? assignment = null) => new()
    {
        EventId = Guid.NewGuid().ToString("N"), WorkspaceId = WorkspaceId, TaskId = id, Sequence = sequence,
        EventType = kind, DecisionCode = code, AssignmentId = assignment, CreatedAtUtc = DateTimeOffset.UtcNow
    };

    [TestMethod]
    public async Task Catalog_FullWorkspaceSearch_CombinesExecutorAndArchivedResultBeyondFirst300()
    {
        await using var db = await InboxDatabase();
        var target = Card("fe94fe4201234", WorkspaceTaskStatus.Archived);
        target.Title = "周报交付";
        target.ProgressSummary = "生成了 Report.PDF";
        target.UpdatedAtUtc = DateTimeOffset.UtcNow.AddDays(-7);
        var other = Card("other");
        other.WorkspaceId = "other-workspace";
        other.Title = target.Title;
        db.WorkspaceTasks.AddRange(target, other);
        for (var i = 0; i < 301; i++) db.WorkspaceTasks.Add(Card($"new{i}"));
        db.WorkspaceAgents.Add(new WorkspaceAgentEntity
        {
            WorkspaceEntityId = db.Workspaces.Single(w => w.WorkspaceId == WorkspaceId).Id, AgentId = "agent-b", DisplayName = "小林", Name = "Lin"
        });
        db.TaskAssignmentAttempts.Add(new TaskAssignmentAttemptEntity
        {
            WorkspaceId = WorkspaceId, TaskId = target.TaskId, AttemptId = "a1", AgentId = "agent-b",
            Status = AssignmentAttemptStatus.Completed, ReleasedAtUtc = DateTimeOffset.UtcNow
        });
        db.TaskEvents.AddRange(CatalogEvent(target.TaskId, 1, TaskEventType.TaskAccepted, assignment: "a1"),
            CatalogEvent(target.TaskId, 2, TaskEventType.TaskCompleted, "acceptance_verified"),
            CatalogEvent(target.TaskId, 3, TaskEventType.TaskArchived));
        await db.SaveChangesAsync();

        var first = await CatalogAsync();
        Assert.AreEqual(302, first.Counts.All);
        Assert.HasCount(50, first.Items);
        Assert.IsFalse(first.Items.Any(t => t.TaskId == target.TaskId));
        foreach (var term in new[] { "周报", "#FE94FE42", "report.pdf", "agent-b", "小林", "验收通过", "小林 周报 验收通过" })
        {
            var results = await CatalogAsync(q: term);
            Assert.AreEqual(1, results.Counts.All, term);
            Assert.AreEqual(target.TaskId, results.Items.Single().TaskId);
        }
        var match = await CatalogAsync("ended", executor: "agent-b", outcome: "验收通过");
        Assert.AreEqual("验收通过", match.Items.Single().EndOutcome);
        Assert.AreEqual("agent-b", match.Items.Single().ExecutionView!.LastExecution!.AgentId);
        Assert.AreEqual(0, (await CatalogAsync(executor: target.PreferredAgentId)).Counts.All);
        Assert.AreEqual(0, (await CatalogAsync(executor: "agent-b", outcome: "已关闭")).Counts.All);
        Assert.AreEqual(0, (await CatalogAsync(q: "not-an-executor")).Counts.All);
    }

    [TestMethod]
    public async Task Catalog_SameFilter_AllBucketsAndCountsIgnorePageAndUseStableTies()
    {
        await using var db = await InboxDatabase();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 78; i++)
        {
            var task = Card($"match{i:D2}", i switch
            {
                0 => WorkspaceTaskStatus.NeedsReview, 1 => WorkspaceTaskStatus.Failed,
                2 => WorkspaceTaskStatus.Blocked, 70 => WorkspaceTaskStatus.Cancelled,
                71 => WorkspaceTaskStatus.Closed, 72 => WorkspaceTaskStatus.Archived,
                >= 73 => WorkspaceTaskStatus.Completed, _ => WorkspaceTaskStatus.Ready
            });
            task.UpdatedAtUtc = now;
            db.WorkspaceTasks.Add(task);
        }
        var p1 = Card("match-extra");
        p1.Priority = TaskPriority.P1;
        db.WorkspaceTasks.AddRange(p1, Card("outside"));
        db.TaskEvents.AddRange(CatalogEvent("match71", 1, TaskEventType.TaskClosed, "closed: 方案撤回"),
            CatalogEvent("match72", 1, TaskEventType.TaskClosed, "discussion_resolved"));
        await db.SaveChangesAsync();

        var first = await CatalogAsync("active", "match", priority: "p2");
        Assert.IsTrue(first.IsComplete);
        Assert.AreEqual(new TaskCatalogCounts(70, 8, 78, new TaskBoardCounts(1, 2, 0, 67)), first.Counts);
        Assert.HasCount(50, first.Items);
        Assert.IsNotNull(first.NextCursor);
        var next = await CatalogAsync("active", "match", cursor: first.NextCursor, priority: "p2");
        Assert.AreEqual(first.Counts, next.Counts);
        Assert.HasCount(20, next.Items);
        Assert.IsNull(next.NextCursor);
        var ended = await CatalogAsync("ended", "match", priority: "p2");
        Assert.AreEqual(first.Counts, ended.Counts);
        Assert.HasCount(8, ended.Items);
        var all = await CatalogAsync("all", "match", priority: "p2", limit: 100);
        CollectionAssert.AreEqual(all.Items.Select(t => t.TaskId).ToArray(),
            first.Items.Concat(next.Items).Concat(ended.Items).Select(t => t.TaskId).ToArray());
        Assert.AreEqual("match71", (await CatalogAsync(q: "方案撤回")).Items.Single().TaskId);
        Assert.AreEqual("match72", (await CatalogAsync(q: "讨论结束")).Items.Single().TaskId);
        Assert.AreEqual("match70", (await CatalogAsync(outcome: "已取消")).Items.Single().TaskId);
        Assert.AreEqual("讨论已结束", (await CatalogAsync("ended")).Items.Single(t => t.TaskId == "match72").EndOutcome);
    }

    [TestMethod]
    public async Task Catalog_WorkspaceShortcutsFilterBeforePagingAndCounting()
    {
        await using var db = await InboxDatabase();
        for (var i = 0; i < 51; i++) db.WorkspaceTasks.Add(Card($"match{i}"));
        var blocked = Card("match-blocked", WorkspaceTaskStatus.Blocked);
        blocked.AutoDispatchEnabled = true;
        blocked.UpdatedAtUtc = DateTimeOffset.UtcNow.AddDays(-1);
        var auto = Card("match-auto");
        auto.AutoDispatchEnabled = true;
        db.WorkspaceTasks.AddRange(blocked, auto, Card("match-manual", WorkspaceTaskStatus.Blocked));
        await db.SaveChangesAsync();

        Assert.AreEqual(54, (await CatalogAsync()).Counts.All);
        Assert.AreEqual(2, (await CatalogAsync(onlyAutoDispatch: true)).Counts.Active);
        Assert.AreEqual(2, (await CatalogAsync(onlyBlocked: true)).Counts.Board.Attention);
        var filtered = await CatalogAsync("active", "match", priority: "p2", onlyBlocked: true, onlyAutoDispatch: true);
        Assert.AreEqual(new TaskCatalogCounts(1, 0, 1, new TaskBoardCounts(0, 1, 0, 0)), filtered.Counts);
        Assert.AreEqual(blocked.TaskId, filtered.Items.Single().TaskId);
        Assert.IsNull(filtered.NextCursor);
    }

    [TestMethod]
    public async Task Catalog_ReopenedCardDoesNotInheritEarlierConclusion()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.Add(Card("old", WorkspaceTaskStatus.Archived));
        db.TaskEvents.AddRange(CatalogEvent("old", 1, TaskEventType.TaskClosed, "discussion_resolved"),
            CatalogEvent("old", 2, TaskEventType.TaskReopened), CatalogEvent("old", 3, TaskEventType.TaskArchived));
        await db.SaveChangesAsync();
        Assert.AreEqual(0, (await CatalogAsync(q: "讨论已结束")).Counts.All);
        Assert.AreEqual("已归档", (await CatalogAsync()).Items.Single().EndOutcome);
    }

    [TestMethod]
    public async Task Catalog_ExecutionFailureCannotReportCompleteEmptySearch()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.Add(Card("card"));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE pipeline_node_attempts");
        Assert.IsFalse((await CatalogAsync(q: "missing")).IsComplete);
    }

    [TestMethod]
    public async Task Catalog_InvalidPagingAndScopeAreRejected()
    {
        var controller = CreateController();
        Assert.IsInstanceOfType<BadRequestObjectResult>((await controller.Catalog(WorkspaceId, "other")).Result);
        Assert.IsInstanceOfType<BadRequestObjectResult>((await controller.Catalog(WorkspaceId, cursor: "bad")).Result);
        Assert.IsInstanceOfType<BadRequestObjectResult>((await controller.Catalog(WorkspaceId, limit: 501)).Result);
    }
}
