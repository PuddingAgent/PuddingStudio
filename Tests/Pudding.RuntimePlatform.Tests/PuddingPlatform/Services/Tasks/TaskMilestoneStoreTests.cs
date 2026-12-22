using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>WM-1 排期 / 里程碑（workspace_task_milestones）存储约束测试。</summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class TaskMilestoneStoreTests
{
    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private TaskMilestoneStore _store = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-milestone-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        _store = new TaskMilestoneStore(_factory, TimeProvider.System);
    }

    [TestCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [TestMethod]
    public async Task Create_AppendsSortOrder_DefaultsActive_AndListIsSorted()
    {
        var first = await _store.CreateAsync("ws", "v1.0");
        var second = await _store.CreateAsync("ws", "v1.1", description: "迭代二", targetDateUtc: new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));

        Assert.AreEqual(1, first.SortOrder);
        Assert.AreEqual("active", first.Status);
        Assert.AreEqual(2, second.SortOrder);
        Assert.AreEqual("迭代二", second.Description);
        Assert.IsNotNull(second.TargetDateUtc);

        var list = await _store.ListAsync("ws");
        CollectionAssert.AreEqual(new[] { "v1.0", "v1.1" }, list.Select(i => i.Title).ToArray());
    }

    [TestMethod]
    public async Task Create_InvalidInput_ThrowsStableCodes()
    {
        var empty = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "  "));
        Assert.AreEqual(TaskMilestoneRules.TitleRequired, empty.Message);

        var tooLong = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", new string('x', TaskMilestoneRules.MaxTitleLength + 1)));
        Assert.AreEqual(TaskMilestoneRules.TitleTooLong, tooLong.Message);

        var descTooLong = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "标题", description: new string('x', TaskMilestoneRules.MaxDescriptionLength + 1)));
        Assert.AreEqual(TaskMilestoneRules.DescriptionTooLong, descTooLong.Message);

        var badStatus = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "标题", status: "closed"));
        Assert.AreEqual(TaskMilestoneRules.StatusInvalid, badStatus.Message);
    }

    [TestMethod]
    public async Task Update_IsPartial_AndClearTargetDateWorks()
    {
        var target = new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var created = await _store.CreateAsync("ws", "v2.0", targetDateUtc: target);

        var renamed = await _store.UpdateAsync("ws", created.MilestoneId, title: "v2.0 正式版");
        Assert.AreEqual("v2.0 正式版", renamed.Title);
        Assert.AreEqual(target, renamed.TargetDateUtc);
        Assert.AreEqual("active", renamed.Status);

        var completed = await _store.UpdateAsync("ws", created.MilestoneId, status: "completed", clearTargetDate: true);
        Assert.AreEqual("completed", completed.Status);
        Assert.IsNull(completed.TargetDateUtc);
    }

    [TestMethod]
    public async Task Update_UnknownMilestone_ThrowsNotFound()
    {
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.UpdateAsync("ws", "missing", title: "x"));
        Assert.AreEqual(TaskMilestoneRules.NotFound, ex.Message);
    }

    [TestMethod]
    public async Task Delete_ReturnsTrueOnce_ThenFalse()
    {
        var created = await _store.CreateAsync("ws", "待删");
        Assert.IsTrue(await _store.DeleteAsync("ws", created.MilestoneId));
        Assert.IsFalse(await _store.DeleteAsync("ws", created.MilestoneId));
        Assert.AreEqual(0, (await _store.ListAsync("ws")).Count);
    }

    [TestMethod]
    public async Task Delete_WithAttachedTask_ThrowsHasTasks()
    {
        var milestone = await _store.CreateAsync("ws", "有任务的里程碑");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.WorkspaceTasks.Add(new PuddingPlatform.Data.Entities.WorkspaceTaskEntity
            {
                TaskId = "task-in-milestone",
                WorkspaceId = "ws",
                Title = "t",
                Status = 0,
                Priority = 0,
                ExecutionWindow = 0,
                SortOrder = 1,
                Version = 1,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                MilestoneId = milestone.MilestoneId,
            });
            await db.SaveChangesAsync();
        }

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.DeleteAsync("ws", milestone.MilestoneId));
        Assert.AreEqual(TaskMilestoneRules.HasTasks, ex.Message);
    }

    [TestMethod]
    public async Task List_IsIsolatedByWorkspace()
    {
        await _store.CreateAsync("ws-a", "A-1");
        await _store.CreateAsync("ws-b", "B-1");

        Assert.AreEqual("A-1", (await _store.ListAsync("ws-a")).Single().Title);
        Assert.AreEqual("B-1", (await _store.ListAsync("ws-b")).Single().Title);
    }

    [TestMethod]
    public async Task Progress_AggregatesByStatus_AndUnknownMilestoneIsNull()
    {
        var milestone = await _store.CreateAsync("ws", "v1.0");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.WorkspaceTasks.AddRange(
                NewTask("t-completed", WorkspaceTaskStatus.Completed, DateTimeOffset.UtcNow, milestone.MilestoneId),
                NewTask("t-archived-done", WorkspaceTaskStatus.Archived, DateTimeOffset.UtcNow, milestone.MilestoneId),
                NewTask("t-inprogress", WorkspaceTaskStatus.InProgress, null, milestone.MilestoneId),
                NewTask("t-backlog", WorkspaceTaskStatus.Backlog, null, milestone.MilestoneId),
                NewTask("t-failed", WorkspaceTaskStatus.Failed, null, milestone.MilestoneId),
                NewTask("t-archived-open", WorkspaceTaskStatus.Archived, null, milestone.MilestoneId),
                NewTask("t-no-milestone", WorkspaceTaskStatus.Completed, DateTimeOffset.UtcNow, null));
            await db.SaveChangesAsync();
        }

        var progress = await _store.GetProgressAsync("ws", milestone.MilestoneId);
        Assert.IsNotNull(progress);
        Assert.AreEqual(6, progress!.TotalTasks);
        Assert.AreEqual(2, progress.CompletedTasks, "Completed + 带 CompletedAtUtc 的 Archived 计入完成。");
        Assert.AreEqual(2, progress.OpenTasks);
        Assert.AreEqual(2, progress.OtherTerminalTasks, "Failed + 未完成的 Archived 计入其他终态。");
        Assert.AreEqual(33, progress.PercentComplete);
        Assert.AreEqual(1, progress.StatusCounts["Completed"]);
        Assert.AreEqual(2, progress.StatusCounts["Archived"]);
        Assert.AreEqual(1, progress.StatusCounts["InProgress"]);
        Assert.AreEqual(1, progress.StatusCounts["Backlog"]);
        Assert.AreEqual(1, progress.StatusCounts["Failed"]);

        var empty = await _store.CreateAsync("ws", "空里程碑");
        var emptyProgress = await _store.GetProgressAsync("ws", empty.MilestoneId);
        Assert.AreEqual(0, emptyProgress!.TotalTasks);
        Assert.AreEqual(0, emptyProgress.PercentComplete);

        Assert.IsNull(await _store.GetProgressAsync("ws", "missing"));
    }

    private static PuddingPlatform.Data.Entities.WorkspaceTaskEntity NewTask(
        string id, WorkspaceTaskStatus status, DateTimeOffset? completedAtUtc, string? milestoneId) => new()
    {
        TaskId = id,
        WorkspaceId = "ws",
        Title = id,
        Status = status,
        Priority = TaskPriority.P3,
        ExecutionWindow = TaskExecutionWindow.Inherit,
        SortOrder = 1,
        Version = 1,
        CreatedAtUtc = DateTimeOffset.UtcNow,
        UpdatedAtUtc = DateTimeOffset.UtcNow,
        CompletedAtUtc = completedAtUtc,
        MilestoneId = milestoneId,
    };
}
