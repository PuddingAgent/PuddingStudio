using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers;

public sealed partial class TaskControllerTests
{
    private async Task<TaskCatalogPageDto> CatalogAsync(string scope = "all", string? q = null,
        string? executor = null, string? outcome = null, int limit = 50, string? cursor = null,
        string? priority = null, bool onlyBlocked = false, bool onlyAutoDispatch = false,
        string? preferred = null, string? bucket = null, string? status = null, string? pendingFor = null,
        string? branch = null, string? workflow = null, DateTimeOffset? from = null, DateTimeOffset? before = null,
        string? sortBy = null)
    {
        var result = await CreateController(userId: pendingFor).Catalog(WorkspaceId, scope, q, executor, outcome,
            priority, limit, cursor, onlyBlocked: onlyBlocked, onlyAutoDispatch: onlyAutoDispatch,
            preferredAgentId: preferred, boardBucket: bucket, status: status, onlyPendingForMe: pendingFor != null,
            branch: branch, workflow: workflow, updatedFromUtc: from, updatedBeforeUtc: before, sortBy: sortBy);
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

        var first = await CatalogAsync(sortBy: "updatedAt");
        Assert.AreEqual(302, first.Counts.All);
        Assert.HasCount(50, first.Items);
        Assert.IsFalse(first.Items.Any(t => t.TaskId == target.TaskId));
        foreach (var term in new[] { "周报", "#FE94FE42", "report.pdf", "agent-b", "小林", "历史未核验", "小林 周报 历史未核验" })
        {
            var results = await CatalogAsync(q: term);
            Assert.AreEqual(1, results.Counts.All, term);
            Assert.AreEqual(target.TaskId, results.Items.Single().TaskId);
        }
        var match = await CatalogAsync("ended", executor: "agent-b", outcome: "历史未核验");
        Assert.AreEqual("历史未核验", match.Items.Single().EndOutcome);
        Assert.AreEqual("agent-b", match.Items.Single().ExecutionView!.LastExecution!.AgentId);
        Assert.AreEqual(0, (await CatalogAsync(executor: target.PreferredAgentId)).Counts.All);
        Assert.AreEqual(0, (await CatalogAsync(preferred: "agent-b")).Counts.All);
        Assert.AreEqual(target.TaskId, (await CatalogAsync(executor: "agent-b", preferred: target.PreferredAgentId,
            status: "Archived", priority: "p2")).Items.Single().TaskId);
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
                >= 73 => WorkspaceTaskStatus.Closed, _ => WorkspaceTaskStatus.Ready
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
    public async Task Catalog_DrillDownUsesExecutionBucketBeforeCountsAndCursor()
    {
        await using var db = await InboxDatabase();
        for (var i = 0; i < 55; i++) db.WorkspaceTasks.Add(Card($"new{i}"));
        var first = Card("first");
        var second = Card("second", WorkspaceTaskStatus.NeedsReview);
        first.UpdatedAtUtc = second.UpdatedAtUtc = DateTimeOffset.UtcNow.AddDays(-1);
        db.WorkspaceTasks.AddRange(first, second, Card("ended", WorkspaceTaskStatus.Closed),
            Card("stale", WorkspaceTaskStatus.InProgress));
        await db.SaveChangesAsync();
        await NodeAsync(db, "first", "pending", "approve", PipelineNodeLifecycleStatus.AwaitingStartApproval);

        var totals = (await CatalogAsync()).Counts.Board;
        Assert.AreEqual(new TaskBoardCounts(2, 1, 0, 55), totals);
        var page = await CatalogAsync("active", bucket: "waiting", limit: 1);
        Assert.AreEqual(new TaskCatalogCounts(2, 0, 2, new TaskBoardCounts(2, 0, 0, 0)), page.Counts);
        Assert.AreEqual("first", page.Items.Single().TaskId);
        Assert.IsNotNull(page.NextCursor);
        var next = await CatalogAsync("active", bucket: "waiting", limit: 1, cursor: page.NextCursor);
        Assert.AreEqual("second", next.Items.Single().TaskId);
        Assert.AreEqual(page.Counts, next.Counts);
        Assert.IsNull(next.NextCursor);
        Assert.AreEqual("first", (await CatalogAsync(bucket: "waiting", status: "Backlog")).Items.Single().TaskId);
        Assert.AreEqual("stale", (await CatalogAsync(bucket: "attention", status: "InProgress")).Items.Single().TaskId);
        Assert.AreEqual(totals.Running, (await CatalogAsync(bucket: "running")).Counts.All);
        Assert.AreEqual(totals.Ready, (await CatalogAsync(bucket: "ready")).Counts.All);
    }

    [TestMethod]
    public async Task Catalog_LiveAssignmentAndParallelApprovalComposeAcrossAllDimensions()
    {
        await using var db = await InboxDatabase();
        var now = DateTimeOffset.UtcNow;
        var live = Card("live");
        live.PreferredAgentId = "preferred";
        db.WorkspaceTasks.Add(live);
        await db.SaveChangesAsync();
        await SeedActiveAssignmentAsync(live.TaskId, "actual");
        db.TaskExecutionBindings.Add(new TaskExecutionBindingEntity {
            TaskId = live.TaskId, AssignmentId = "attempt-seed", DeliveryId = "d1",
            Branch = "feat/live", ExecutionId = "run", SessionId = "session", StartedAtUtc = now
        });
        db.ChatExecutionCommands.Add(new() { WorkspaceId = WorkspaceId, CommandId = "cmd", SessionId = "session",
            TurnId = "turn", AgentInstanceId = "actual", Status = "running", AttemptCount = 1 });
        db.ExecutionRuns.Add(new() { CommandId = "cmd", RunId = "run", ConversationId = "session", Attempt = 1,
            Status = "running", StartedAt = now.ToUnixTimeMilliseconds(), LeaseUntil = now.AddMinutes(1).ToUnixTimeMilliseconds() });
        await db.SaveChangesAsync();
        await NodeAsync(db, live.TaskId, "parallel", "approve", PipelineNodeLifecycleStatus.AwaitingStartApproval);

        var page = await CatalogAsync("active", q: "live", executor: "actual", preferred: "preferred", priority: "p2",
            status: "InProgress", bucket: "running", branch: "feat/live", workflow: "parallel", pendingFor: "owner",
            from: now.AddDays(-1), before: now.AddDays(1));
        Assert.IsTrue(page.IsComplete);
        Assert.AreEqual(new TaskBoardCounts(0, 0, 1, 0), page.Counts.Board);
        Assert.AreEqual(live.TaskId, page.Items.Single().TaskId);
        Assert.IsEmpty((await CatalogAsync(bucket: "waiting")).Items);
        Assert.IsEmpty((await CatalogAsync(executor: "preferred")).Items);
    }

    [TestMethod]
    public async Task Catalog_PersonalRequestsMatchInboxNotWaitingOrOtherActors()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.AddRange(Card("mine", WorkspaceTaskStatus.Blocked, "needs_input"),
            Card("theirs", WorkspaceTaskStatus.Blocked, "needs_input", "other"),
            Card("review", WorkspaceTaskStatus.NeedsReview), Card("pipeline"));
        await db.SaveChangesAsync();
        await NodeAsync(db, "pipeline", "r", "approve", PipelineNodeLifecycleStatus.AwaitingStartApproval);
        await NodeAsync(db, "pipeline", "r", "reply", PipelineNodeLifecycleStatus.AwaitingHumanInput);

        var mine = await CatalogAsync(pendingFor: "owner");
        Assert.IsTrue(mine.IsComplete);
        Assert.AreEqual(new TaskBoardCounts(1, 1, 0, 0), mine.Counts.Board);
        CollectionAssert.AreEquivalent((await InboxAsync()).Items.Select(t => t.TaskId).ToArray(),
            mine.Items.Select(t => t.TaskId).ToArray());
        Assert.AreEqual("mine", (await CatalogAsync(onlyBlocked: true, pendingFor: "owner")).Items.Single().TaskId);
        Assert.AreEqual("theirs", (await CatalogAsync(pendingFor: "other")).Items.Single().TaskId);
        Assert.IsEmpty((await CatalogAsync(pendingFor: "unknown")).Items);
        Assert.IsInstanceOfType<ForbidResult>((await CreateController().Catalog(WorkspaceId, onlyPendingForMe: true)).Result);
    }

    [TestMethod]
    public async Task Catalog_UnresolvedInboxOwnershipCannotReportCompleteEmptyResults()
    {
        // No eligible workspace writer. The inbox cannot establish who owns the request.
        await using var db = await _dbFactory.CreateDbContextAsync();
        db.WorkspaceTasks.Add(Card("pending", WorkspaceTaskStatus.Blocked, "needs_input"));
        await db.SaveChangesAsync();
        var page = await CatalogAsync(pendingFor: "owner");
        Assert.IsEmpty(page.Items);
        Assert.IsFalse(page.IsComplete);
        Assert.IsTrue((await CatalogAsync()).IsComplete);
    }

    [TestMethod]
    public async Task Catalog_BranchAndWorkflowIncludeBindingsAndOlderNodesAndUseLiteralValues()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.AddRange(Card("direct"), Card("workflow"), Card("elsewhere"));
        db.TaskExecutionBindings.Add(new TaskExecutionBindingEntity {
            TaskId = "direct", AssignmentId = "a1", DeliveryId = "d1", Branch = "feat/a_b"
        });
        await db.SaveChangesAsync();
        await NodeAsync(db, "workflow", "old", "build", PipelineNodeLifecycleStatus.Completed);
        await NodeAsync(db, "workflow", "new", "check", PipelineNodeLifecycleStatus.Completed, 2);
        await NodeAsync(db, "elsewhere", "other", "build", PipelineNodeLifecycleStatus.Completed);
        await db.Database.ExecuteSqlRawAsync("UPDATE pipeline_node_runs SET git_branch_name='feat/a_b' WHERE node_id='build'");
        await db.Database.ExecuteSqlRawAsync("UPDATE pipeline_runs SET workspace_id='foreign' WHERE run_id='other'");

        Assert.AreEqual(2, (await CatalogAsync(branch: "feat/a_b")).Counts.All);
        foreach (var workflow in new[] { "old", "demo", "g" })
            Assert.AreEqual("workflow", (await CatalogAsync(branch: "feat/a_b", workflow: workflow)).Items.Single().TaskId);
        Assert.AreEqual(0, (await CatalogAsync(branch: "feat/%")).Counts.All);
        Assert.AreEqual(0, (await CatalogAsync(workflow: "other")).Counts.All);
        Assert.AreEqual(0, (await CatalogAsync(workflow: "g' OR 1=1 --")).Counts.All);
    }

    [TestMethod]
    public async Task Catalog_UpdatedRangeIncludesStartExcludesNextDayAndComposesWithPreferred()
    {
        await using var db = await InboxDatabase();
        var start = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.FromHours(8));
        foreach (var hours in new[] { -1, 0, 1, 23, 24 })
        {
            var task = Card($"time{hours}");
            task.UpdatedAtUtc = start.AddHours(hours).ToUniversalTime();
            task.PreferredAgentId = hours == 1 ? "other" : "chosen";
            db.WorkspaceTasks.Add(task);
        }
        await db.SaveChangesAsync();
        var page = await CatalogAsync(q: "time", preferred: "chosen", from: start, before: start.AddDays(1), sortBy: "updatedAt");
        CollectionAssert.AreEqual(new[] { "time23", "time0" }, page.Items.Select(t => t.TaskId).ToArray());
        Assert.AreEqual(4, (await CatalogAsync(from: start)).Counts.All);
        Assert.AreEqual(1, (await CatalogAsync(before: start)).Counts.All);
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
        Assert.IsInstanceOfType<BadRequestObjectResult>((await controller.Catalog(WorkspaceId, boardBucket: "Todo")).Result);
        var now = DateTimeOffset.UtcNow;
        Assert.IsInstanceOfType<BadRequestObjectResult>((await controller.Catalog(WorkspaceId,
            updatedFromUtc: now, updatedBeforeUtc: now)).Result);
        var invalid = Assert.IsInstanceOfType<ObjectResult>((await controller.Catalog(WorkspaceId, status: "waiting")).Result);
        Assert.IsTrue(invalid.StatusCode is >= 400 and < 500);
    }
}
