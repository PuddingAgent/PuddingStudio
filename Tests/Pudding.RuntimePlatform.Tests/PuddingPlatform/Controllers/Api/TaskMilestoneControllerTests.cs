using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers.Api;

/// <summary>WM-1 排期 / 里程碑 HTTP 控制器：错误码 → HTTP 状态映射与基础 CRUD。</summary>
[TestClass]
[TestCategory("Component.PuddingPlatform")]
[DoNotParallelize]
public sealed class TaskMilestoneControllerTests
{
    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private TaskMilestoneController _controller = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-milestone-api-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        _controller = new TaskMilestoneController(new TaskMilestoneStore(_factory, TimeProvider.System));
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

    private static T Payload<T>(ActionResult<T> result)
    {
        var obj = Assert.IsInstanceOfType<ObjectResult>(result.Result);
        return Assert.IsInstanceOfType<T>(obj.Value);
    }

    private static string? ReadCode(object? payload)
        => payload?.GetType().GetProperty("code")?.GetValue(payload)?.ToString();

    [TestMethod]
    public async Task Create_ThenGet_ReturnsCreatedMilestone()
    {
        var created = await _controller.Create(
            "ws",
            new CreateTaskMilestoneDto { Title = "2027 Q1 迭代", Description = "首批需求" },
            CancellationToken.None);

        Assert.IsInstanceOfType<CreatedAtActionResult>(created.Result);
        var dto = Payload(created);
        Assert.AreEqual("2027 Q1 迭代", dto.Title);
        Assert.AreEqual("active", dto.Status);
        Assert.AreEqual(1, dto.SortOrder);

        var fetched = await _controller.Get("ws", dto.MilestoneId, CancellationToken.None);
        Assert.AreEqual(dto.MilestoneId, Payload(fetched).MilestoneId);
    }

    [TestMethod]
    public async Task Create_InvalidTitle_Returns422_AndUnknownGetReturns404()
    {
        var invalid = await _controller.Create(
            "ws",
            new CreateTaskMilestoneDto { Title = "  " },
            CancellationToken.None);
        var badRequest = Assert.IsInstanceOfType<UnprocessableEntityObjectResult>(invalid.Result);
        Assert.AreEqual(TaskMilestoneRules.TitleRequired, ReadCode(badRequest.Value));

        var missing = await _controller.Get("ws", "missing", CancellationToken.None);
        var notFound = Assert.IsInstanceOfType<NotFoundObjectResult>(missing.Result);
        Assert.AreEqual(TaskMilestoneRules.NotFound, ReadCode(notFound.Value));
    }

    [TestMethod]
    public async Task Patch_UpdatesStatus_AndRejectsConflictingDateFlags()
    {
        var created = Payload(await _controller.Create(
            "ws",
            new CreateTaskMilestoneDto { Title = "v1" },
            CancellationToken.None));

        var patched = await _controller.Patch(
            "ws",
            created.MilestoneId,
            new PatchTaskMilestoneDto { Status = "completed", Title = "v1 完成" },
            CancellationToken.None);
        var dto = Payload(patched);
        Assert.AreEqual("completed", dto.Status);
        Assert.AreEqual("v1 完成", dto.Title);

        var conflict = await _controller.Patch(
            "ws",
            created.MilestoneId,
            new PatchTaskMilestoneDto
            {
                TargetDateUtc = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
                ClearTargetDate = true,
            },
            CancellationToken.None);
        Assert.IsInstanceOfType<UnprocessableEntityObjectResult>(conflict.Result);

        var missing = await _controller.Patch(
            "ws",
            "missing",
            new PatchTaskMilestoneDto { Title = "x" },
            CancellationToken.None);
        var notFound = Assert.IsInstanceOfType<NotFoundObjectResult>(missing.Result);
        Assert.AreEqual(TaskMilestoneRules.NotFound, ReadCode(notFound.Value));
    }

    [TestMethod]
    public async Task Delete_Returns204_Then404_AndListReturnsItems()
    {
        var created = Payload(await _controller.Create(
            "ws",
            new CreateTaskMilestoneDto { Title = "待删" },
            CancellationToken.None));

        var list = await _controller.List("ws", CancellationToken.None);
        var items = Assert.IsInstanceOfType<IReadOnlyList<TaskMilestoneDto>>(((OkObjectResult)list.Result!).Value);
        Assert.AreEqual(1, items.Count);

        Assert.IsInstanceOfType<NoContentResult>(
            await _controller.Delete("ws", created.MilestoneId, CancellationToken.None));
        var second = await _controller.Delete("ws", created.MilestoneId, CancellationToken.None);
        var notFound = Assert.IsInstanceOfType<NotFoundObjectResult>(second);
        Assert.AreEqual(TaskMilestoneRules.NotFound, ReadCode(notFound.Value));
    }

    [TestMethod]
    public async Task Delete_WithAssignedTask_Returns422HasTasks()
    {
        var created = Payload(await _controller.Create(
            "ws",
            new CreateTaskMilestoneDto { Title = "被任务引用" },
            CancellationToken.None));

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.WorkspaceTasks.Add(new PuddingPlatform.Data.Entities.WorkspaceTaskEntity
            {
                TaskId = "m-del-1", WorkspaceId = "ws", Title = "linked",
                Status = WorkspaceTaskStatus.Ready, Priority = TaskPriority.P3,
                ExecutionWindow = TaskExecutionWindow.Inherit, SortOrder = 1, Version = 1,
                CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow,
                MilestoneId = created.MilestoneId,
            });
            await db.SaveChangesAsync();
        }

        var result = await _controller.Delete("ws", created.MilestoneId, CancellationToken.None);
        var unprocessable = Assert.IsInstanceOfType<UnprocessableEntityObjectResult>(result);
        Assert.AreEqual(TaskMilestoneRules.HasTasks, ReadCode(unprocessable.Value));
    }

    [TestMethod]
    public async Task Progress_ReturnsAggregate_AndUnknownReturns404()
    {
        var created = Payload(await _controller.Create(
            "ws",
            new CreateTaskMilestoneDto { Title = "进度测试" },
            CancellationToken.None));

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.WorkspaceTasks.Add(new PuddingPlatform.Data.Entities.WorkspaceTaskEntity
            {
                TaskId = "p-1", WorkspaceId = "ws", Title = "done",
                Status = WorkspaceTaskStatus.Completed, Priority = TaskPriority.P3,
                ExecutionWindow = TaskExecutionWindow.Inherit, SortOrder = 1, Version = 1,
                CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow,
                CompletedAtUtc = DateTimeOffset.UtcNow, MilestoneId = created.MilestoneId,
            });
            db.WorkspaceTasks.Add(new PuddingPlatform.Data.Entities.WorkspaceTaskEntity
            {
                TaskId = "p-2", WorkspaceId = "ws", Title = "open",
                Status = WorkspaceTaskStatus.Ready, Priority = TaskPriority.P3,
                ExecutionWindow = TaskExecutionWindow.Inherit, SortOrder = 2, Version = 1,
                CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow,
                MilestoneId = created.MilestoneId,
            });
            await db.SaveChangesAsync();
        }

        var result = await _controller.GetProgress("ws", created.MilestoneId, CancellationToken.None);
        var progress = Payload(result);
        Assert.AreEqual(2, progress.TotalTasks);
        Assert.AreEqual(1, progress.CompletedTasks);
        Assert.AreEqual(1, progress.OpenTasks);
        Assert.AreEqual(50, progress.PercentComplete);

        var missing = await _controller.GetProgress("ws", "missing", CancellationToken.None);
        var notFound = Assert.IsInstanceOfType<NotFoundObjectResult>(missing.Result);
        Assert.AreEqual(TaskMilestoneRules.NotFound, ReadCode(notFound.Value));
    }
}
