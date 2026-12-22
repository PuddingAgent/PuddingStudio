using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers.Api;

/// <summary>WM-1 彩色标签 HTTP 控制器：错误码 → HTTP 状态映射与任务贴标替换语义。</summary>
[TestClass]
[TestCategory("Component.PuddingPlatform")]
[DoNotParallelize]
public sealed class TaskLabelControllerTests
{
    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private TaskLabelController _controller = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-label-api-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        _controller = new TaskLabelController(new TaskLabelStore(_factory, TimeProvider.System));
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

    private async Task SeedTaskAsync(string workspaceId, string taskId)
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.WorkspaceTasks.Add(new WorkspaceTaskEntity
        {
            TaskId = taskId,
            WorkspaceId = workspaceId,
            Title = "t",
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

    private static string? ReadCode(object? payload)
        => payload?.GetType().GetProperty("code")?.GetValue(payload)?.ToString();

    [TestMethod]
    public async Task Create_ThenList_ReturnsCreatedLabel()
    {
        var created = await _controller.Create(
            "ws",
            new CreateTaskLabelDto { Name = "安全红线", ColorToken = "red" },
            CancellationToken.None);

        Assert.IsInstanceOfType<CreatedAtActionResult>(created.Result);
        var dto = Payload(created);
        Assert.AreEqual("安全红线", dto.Name);
        Assert.AreEqual("red", dto.ColorToken);
        Assert.AreEqual(1, dto.SortOrder);

        var list = await _controller.List("ws", CancellationToken.None);
        var items = Assert.IsInstanceOfType<IReadOnlyList<TaskLabelDto>>(((OkObjectResult)list.Result!).Value);
        Assert.AreEqual(1, items.Count);
        Assert.AreEqual(dto.LabelId, items[0].LabelId);
    }

    [TestMethod]
    public async Task Create_DuplicateName_409BlankNameOrBadColor_422()
    {
        await _controller.Create("ws", new CreateTaskLabelDto { Name = "Frontend" }, CancellationToken.None);

        var dup = await _controller.Create("ws", new CreateTaskLabelDto { Name = "frontend" }, CancellationToken.None);
        var dupProblem = dup.Result as ObjectResult;
        Assert.AreEqual(409, dupProblem?.StatusCode);
        Assert.AreEqual(TaskLabelRules.NameDuplicate, ReadCode(dupProblem!.Value));

        var blank = await _controller.Create("ws", new CreateTaskLabelDto { Name = "  " }, CancellationToken.None);
        var blankProblem = blank.Result as ObjectResult;
        Assert.AreEqual(422, blankProblem?.StatusCode);
        Assert.AreEqual(TaskLabelRules.NameRequired, ReadCode(blankProblem!.Value));

        var badColor = await _controller.Create(
            "ws",
            new CreateTaskLabelDto { Name = "X", ColorToken = "neon" },
            CancellationToken.None);
        var colorProblem = badColor.Result as ObjectResult;
        Assert.AreEqual(422, colorProblem?.StatusCode);
        Assert.AreEqual(TaskLabelRules.ColorInvalid, ReadCode(colorProblem!.Value));
    }

    [TestMethod]
    public async Task Patch_UpdatesAndUnknownIs404()
    {
        var created = Payload(await _controller.Create("ws", new CreateTaskLabelDto { Name = "A" }));

        var patched = Payload(await _controller.Patch(
            "ws",
            created.LabelId,
            new PatchTaskLabelDto { Name = "A2", ColorToken = "purple" },
            CancellationToken.None));
        Assert.AreEqual("A2", patched.Name);
        Assert.AreEqual("purple", patched.ColorToken);

        var missing = await _controller.Patch("ws", "nope", new PatchTaskLabelDto { Name = "x" }, CancellationToken.None);
        var problem = missing.Result as ObjectResult;
        Assert.AreEqual(404, problem?.StatusCode);
        Assert.AreEqual(TaskLabelRules.NotFound, ReadCode(problem!.Value));
    }

    [TestMethod]
    public async Task Delete_204_Then404()
    {
        var created = Payload(await _controller.Create("ws", new CreateTaskLabelDto { Name = "A" }));

        Assert.IsInstanceOfType<NoContentResult>(await _controller.Delete("ws", created.LabelId, CancellationToken.None));
        var missing = await _controller.Delete("ws", created.LabelId, CancellationToken.None) as ObjectResult;
        Assert.AreEqual(404, missing?.StatusCode);
    }

    [TestMethod]
    public async Task SetForTask_MissingTask404_MissingLabel404_ThenReplaces()
    {
        await SeedTaskAsync("ws", "task-1");
        var a = Payload(await _controller.Create("ws", new CreateTaskLabelDto { Name = "A" }));
        var b = Payload(await _controller.Create("ws", new CreateTaskLabelDto { Name = "B" }));

        var noTask = await _controller.SetForTask(
            "ws",
            "no-task",
            new SetTaskLabelsDto { LabelIds = [a.LabelId] },
            CancellationToken.None);
        var noTaskProblem = noTask.Result as ObjectResult;
        Assert.AreEqual(404, noTaskProblem?.StatusCode);
        Assert.AreEqual(TaskLabelRules.TaskNotFound, ReadCode(noTaskProblem!.Value));

        var noLabel = await _controller.SetForTask(
            "ws",
            "task-1",
            new SetTaskLabelsDto { LabelIds = [a.LabelId, "nope"] },
            CancellationToken.None);
        var noLabelProblem = noLabel.Result as ObjectResult;
        Assert.AreEqual(404, noLabelProblem?.StatusCode);
        Assert.AreEqual(TaskLabelRules.NotFound, ReadCode(noLabelProblem!.Value));

        var set = Payload(await _controller.SetForTask(
            "ws",
            "task-1",
            new SetTaskLabelsDto { LabelIds = [b.LabelId] },
            CancellationToken.None));
        Assert.AreEqual(1, set.Count);
        Assert.AreEqual("B", set[0].Name);

        var listed = await _controller.ListForTask("ws", "task-1", CancellationToken.None);
        var items = Assert.IsInstanceOfType<IReadOnlyList<TaskLabelDto>>(((OkObjectResult)listed.Result!).Value);
        Assert.AreEqual(1, items.Count);
        Assert.AreEqual("B", items[0].Name);
    }
}
