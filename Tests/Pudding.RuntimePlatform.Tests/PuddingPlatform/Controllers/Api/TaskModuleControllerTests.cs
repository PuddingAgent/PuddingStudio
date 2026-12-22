using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers.Api;

/// <summary>WM-1 模块目录 HTTP 控制器：错误码 → HTTP 状态映射与 ClearParent 语义回归。</summary>
[TestClass]
[TestCategory("Component.PuddingPlatform")]
[DoNotParallelize]
public sealed class TaskModuleControllerTests
{
    private string _root = null!;
    private TaskModuleStore _store = null!;
    private TaskModuleController _controller = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-module-api-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        var factory = new PlatformDbContextFactory(options);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        _store = new TaskModuleStore(factory, TimeProvider.System);
        _controller = new TaskModuleController(_store);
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
        Assert.IsInstanceOfType<ObjectResult>(result.Result);
        return Assert.IsInstanceOfType<T>(((ObjectResult)result.Result!).Value);
    }

    [TestMethod]
    public async Task Create_ThenList_ReturnsCreatedModule()
    {
        var created = await _controller.Create(
            "ws",
            new CreateTaskModuleDto { Name = "任务管理", DefaultWriteScopes = ["Source/A"] },
            CancellationToken.None);

        Assert.IsInstanceOfType<CreatedAtActionResult>(created.Result);
        var dto = Payload(created);
        Assert.AreEqual("任务管理", dto.Name);
        Assert.AreEqual("ws", dto.WorkspaceId);
        Assert.IsNull(dto.ParentModuleId);
        Assert.AreEqual(1, dto.SortOrder);
        CollectionAssert.AreEqual(new[] { "Source/A" }, dto.DefaultWriteScopes.ToArray());

        var list = await _controller.List("ws", CancellationToken.None);
        var items = Assert.IsInstanceOfType<IReadOnlyList<TaskModuleDto>>(((OkObjectResult)list.Result!).Value);
        Assert.AreEqual(1, items.Count);
        Assert.AreEqual(dto.ModuleId, items[0].ModuleId);
    }

    [TestMethod]
    public async Task Create_BlankName_MapsTo422WithStableCode()
    {
        var result = await _controller.Create("ws", new CreateTaskModuleDto { Name = "  " }, CancellationToken.None);

        var problem = result.Result as ObjectResult;
        Assert.AreEqual(422, problem?.StatusCode);
        Assert.AreEqual(TaskModuleRules.NameRequired, ReadCode(problem!.Value));
    }

    [TestMethod]
    public async Task Create_MissingParent_MapsTo404WithCode()
    {
        var result = await _controller.Create(
            "ws",
            new CreateTaskModuleDto { Name = "子模块", ParentModuleId = "nope" },
            CancellationToken.None);

        var problem = result.Result as ObjectResult;
        Assert.AreEqual(404, problem?.StatusCode);
        Assert.AreEqual(TaskModuleRules.ParentNotFound, ReadCode(problem!.Value));
    }

    [TestMethod]
    public async Task Patch_ReparentCycle_MapsTo422_AndConflictBodyRejected()
    {
        var root = Payload(await _controller.Create("ws", new CreateTaskModuleDto { Name = "root" }));
        var child = Payload(await _controller.Create(
            "ws",
            new CreateTaskModuleDto { Name = "child", ParentModuleId = root.ModuleId }));

        var cycle = await _controller.Patch(
            "ws",
            root.ModuleId,
            new PatchTaskModuleDto { ParentModuleId = child.ModuleId },
            CancellationToken.None);
        var problem = cycle.Result as ObjectResult;
        Assert.AreEqual(422, problem?.StatusCode);
        Assert.AreEqual(TaskModuleRules.Cycle, ReadCode(problem!.Value));

        var conflict = await _controller.Patch(
            "ws",
            root.ModuleId,
            new PatchTaskModuleDto { ClearParent = true, ParentModuleId = child.ModuleId },
            CancellationToken.None);
        Assert.IsInstanceOfType<BadRequestObjectResult>(conflict.Result);
    }

    [TestMethod]
    public async Task Patch_ClearParent_PromotesToRoot_AndUnknownIs404()
    {
        var root = Payload(await _controller.Create("ws", new CreateTaskModuleDto { Name = "root" }));
        var child = Payload(await _controller.Create(
            "ws",
            new CreateTaskModuleDto { Name = "child", ParentModuleId = root.ModuleId }));

        var promoted = Payload(await _controller.Patch(
            "ws",
            child.ModuleId,
            new PatchTaskModuleDto { ClearParent = true },
            CancellationToken.None));
        Assert.IsNull(promoted.ParentModuleId);

        var missing = await _controller.Patch("ws", "nope", new PatchTaskModuleDto { Name = "x" }, CancellationToken.None);
        var problem = missing.Result as ObjectResult;
        Assert.AreEqual(404, problem?.StatusCode);
        Assert.AreEqual(TaskModuleRules.NotFound, ReadCode(problem!.Value));
    }

    [TestMethod]
    public async Task Delete_HasChildren_422_Leaf204_Missing404()
    {
        var root = Payload(await _controller.Create("ws", new CreateTaskModuleDto { Name = "root" }));
        var leaf = Payload(await _controller.Create(
            "ws",
            new CreateTaskModuleDto { Name = "leaf", ParentModuleId = root.ModuleId }));

        var blocked = await _controller.Delete("ws", root.ModuleId, CancellationToken.None);
        var problem = blocked as ObjectResult;
        Assert.AreEqual(422, problem?.StatusCode);
        Assert.AreEqual(TaskModuleRules.HasChildren, ReadCode(problem!.Value));

        Assert.IsInstanceOfType<NoContentResult>(await _controller.Delete("ws", leaf.ModuleId, CancellationToken.None));
        var missing = await _controller.Delete("ws", leaf.ModuleId, CancellationToken.None);
        var notFound = missing as ObjectResult;
        Assert.AreEqual(404, notFound?.StatusCode);
    }

    private static string? ReadCode(object? payload)
        => payload?.GetType().GetProperty("code")?.GetValue(payload)?.ToString();
}
