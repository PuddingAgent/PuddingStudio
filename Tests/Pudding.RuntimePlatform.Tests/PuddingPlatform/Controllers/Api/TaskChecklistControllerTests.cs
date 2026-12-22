using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers.Api;

/// <summary>WM-1 结构化验收清单 HTTP 控制器：错误码 → HTTP 状态映射与基础 CRUD。</summary>
[TestClass]
[TestCategory("Component.PuddingPlatform")]
[DoNotParallelize]
public sealed class TaskChecklistControllerTests
{
    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private TaskChecklistController _controller = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-checklist-api-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        _controller = new TaskChecklistController(new TaskChecklistStore(_factory, TimeProvider.System));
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

    private async Task SeedTaskAsync(string workspaceId, string taskId, string workItemKind = "task")
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.WorkspaceTasks.Add(new WorkspaceTaskEntity
        {
            TaskId = taskId,
            WorkspaceId = workspaceId,
            Title = "t",
            WorkItemKind = workItemKind,
            Status = 0,
            Priority = 0,
            ExecutionWindow = 0,
            SortOrder = 1,
            Version = 1,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static T Payload<T>(ActionResult<T> result)
    {
        Assert.IsInstanceOfType<ObjectResult>(result.Result);
        return Assert.IsInstanceOfType<T>(((ObjectResult)result.Result!).Value);
    }

    private static int? StatusOf<T>(ActionResult<T> result)
        => (result.Result as ObjectResult)?.StatusCode;

    private static string? ReadCode(object? payload)
        => payload?.GetType().GetProperty("code")?.GetValue(payload)?.ToString();

    [TestMethod]
    public async Task Create_ThenList_ReturnsCreatedItem()
    {
        await SeedTaskAsync("ws", "t1");

        var created = await _controller.Create(
            "ws",
            "t1",
            new CreateTaskChecklistItemDto { Title = "编译与测试全绿", CheckKind = "command_exit_zero" },
            CancellationToken.None);
        var dto = Payload(created);

        Assert.AreEqual(201, StatusOf(created));
        Assert.AreEqual("编译与测试全绿", dto.Title);
        Assert.AreEqual("command_exit_zero", dto.CheckKind);
        Assert.AreEqual("pending", dto.Status);
        Assert.AreEqual(1, dto.SortOrder);

        var list = await _controller.List("ws", "t1", CancellationToken.None);
        var items = Assert.IsInstanceOfType<IReadOnlyList<TaskChecklistItemDto>>(((OkObjectResult)list.Result!).Value);
        Assert.AreEqual(1, items.Count);
    }

    [TestMethod]
    public async Task Create_MissingTask_Returns404_AndInvalidTitleReturns422()
    {
        var missing = await _controller.Create(
            "ws",
            "missing",
            new CreateTaskChecklistItemDto { Title = "条目" },
            CancellationToken.None);
        Assert.AreEqual(404, StatusOf(missing));
        Assert.AreEqual(TaskChecklistRules.TaskNotFound, ReadCode(((ObjectResult)missing.Result!).Value));

        await SeedTaskAsync("ws", "t1");
        var invalid = await _controller.Create(
            "ws",
            "t1",
            new CreateTaskChecklistItemDto { Title = "  " },
            CancellationToken.None);
        Assert.AreEqual(422, StatusOf(invalid));
        Assert.AreEqual(TaskChecklistRules.TitleRequired, ReadCode(((ObjectResult)invalid.Result!).Value));
    }

    [TestMethod]
    public async Task Patch_UpdatesTitle_AndUnknownItemReturns404()
    {
        await SeedTaskAsync("ws", "t1");
        var created = Payload(await _controller.Create(
            "ws", "t1", new CreateTaskChecklistItemDto { Title = "原标题" }, CancellationToken.None));

        var patched = await _controller.Patch(
            "ws",
            "t1",
            created.ItemId,
            new PatchTaskChecklistItemDto { Title = "改过标题", CheckKind = "independent_review" },
            CancellationToken.None);
        var dto = Payload(patched);
        Assert.AreEqual("改过标题", dto.Title);
        Assert.AreEqual("independent_review", dto.CheckKind);

        var missing = await _controller.Patch(
            "ws",
            "t1",
            "missing",
            new PatchTaskChecklistItemDto { Title = "x" },
            CancellationToken.None);
        Assert.AreEqual(404, StatusOf(missing));
        Assert.AreEqual(TaskChecklistRules.ItemNotFound, ReadCode(((ObjectResult)missing.Result!).Value));
    }

    [TestMethod]
    public async Task Delete_Returns204_Then404()
    {
        await SeedTaskAsync("ws", "t1");
        var created = Payload(await _controller.Create(
            "ws", "t1", new CreateTaskChecklistItemDto { Title = "待删" }, CancellationToken.None));

        Assert.IsInstanceOfType<NoContentResult>(
            await _controller.Delete("ws", "t1", created.ItemId, CancellationToken.None));
        var second = await _controller.Delete("ws", "t1", created.ItemId, CancellationToken.None);
        var notFound = Assert.IsInstanceOfType<NotFoundObjectResult>(second);
        Assert.AreEqual(TaskChecklistRules.ItemNotFound, ReadCode(notFound.Value));
    }

    [TestMethod]
    public async Task SetStatus_PassedThenInvalid_Returns200And422()
    {
        await SeedTaskAsync("ws", "t1");
        var created = Payload(await _controller.Create(
            "ws", "t1", new CreateTaskChecklistItemDto { Title = "回归可变异取红", CheckKind = "auto_test" }, CancellationToken.None));

        var passed = await _controller.SetStatus(
            "ws",
            "t1",
            created.ItemId,
            new SetTaskChecklistStatusDto { Status = "passed", EvidenceRef = "commit:abc", VerifiedBy = "verifier" },
            CancellationToken.None);
        var dto = Payload(passed);
        Assert.AreEqual("passed", dto.Status);
        Assert.AreEqual("commit:abc", dto.EvidenceRef);
        Assert.IsNotNull(dto.VerifiedAtUtc);

        var invalid = await _controller.SetStatus(
            "ws",
            "t1",
            created.ItemId,
            new SetTaskChecklistStatusDto { Status = "done" },
            CancellationToken.None);
        Assert.AreEqual(422, StatusOf(invalid));
        Assert.AreEqual(TaskChecklistRules.StatusInvalid, ReadCode(((ObjectResult)invalid.Result!).Value));
    }

    [TestMethod]
    public async Task SeedDefaults_GeneratesKindTemplates_ThenIdempotent()
    {
        await SeedTaskAsync("ws", "d1", workItemKind: "defect");

        var seeded = await _controller.SeedDefaults("ws", "d1", CancellationToken.None);
        var items = Assert.IsInstanceOfType<IReadOnlyList<TaskChecklistItemDto>>(
            ((OkObjectResult)seeded.Result!).Value);
        Assert.AreEqual(3, items.Count);
        Assert.AreEqual("auto_test", items[0].CheckKind);

        var again = await _controller.SeedDefaults("ws", "d1", CancellationToken.None);
        var itemsAgain = Assert.IsInstanceOfType<IReadOnlyList<TaskChecklistItemDto>>(
            ((OkObjectResult)again.Result!).Value);
        CollectionAssert.AreEqual(
            items.Select(i => i.ItemId).ToArray(),
            itemsAgain.Select(i => i.ItemId).ToArray());
    }
}
