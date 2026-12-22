using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers.Api;

/// <summary>WM-1 收藏视图 HTTP 控制器：CRUD、属主鉴权与错误码 → HTTP 状态映射。</summary>
[TestClass]
[TestCategory("Component.PuddingPlatform")]
[DoNotParallelize]
public sealed class TaskSavedViewControllerTests
{
    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private TaskSavedViewController _controller = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-saved-view-api-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        _controller = new TaskSavedViewController(new TaskSavedViewStore(_factory, TimeProvider.System));
        WithUser("alice");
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

    private void WithUser(string? ownerId)
    {
        var claims = ownerId is null
            ? Array.Empty<Claim>()
            : [new Claim(ClaimTypes.NameIdentifier, ownerId)];
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
            },
        };
    }

    private static T Payload<T>(ActionResult<T> result)
    {
        var obj = Assert.IsInstanceOfType<ObjectResult>(result.Result);
        return Assert.IsInstanceOfType<T>(obj.Value);
    }

    private static string? ReadCode(object? payload)
        => payload?.GetType().GetProperty("code")?.GetValue(payload)?.ToString();

    [TestMethod]
    public async Task Create_ThenGetListPatchDelete_RoundTrips()
    {
        var created = await _controller.Create(
            "ws",
            new CreateTaskSavedViewDto
            {
                Name = "我的缺陷",
                FilterJson = """{"workItemKind":"defect"}""",
            },
            CancellationToken.None);
        Assert.IsInstanceOfType<CreatedAtActionResult>(created.Result);
        var dto = Payload(created);
        Assert.AreEqual("alice", dto.OwnerId);
        Assert.AreEqual("我的缺陷", dto.Name);
        Assert.AreEqual(1, dto.SortOrder);

        var fetched = await _controller.Get("ws", dto.ViewId, CancellationToken.None);
        Assert.AreEqual(dto.ViewId, Payload(fetched).ViewId);

        var list = await _controller.List("ws", null, CancellationToken.None);
        var items = Assert.IsInstanceOfType<IReadOnlyList<TaskSavedViewDto>>(((OkObjectResult)list.Result!).Value);
        Assert.AreEqual(1, items.Count);

        var listWithSelf = await _controller.List("ws", "alice", CancellationToken.None);
        Assert.AreEqual(1, Assert.IsInstanceOfType<IReadOnlyList<TaskSavedViewDto>>(((OkObjectResult)listWithSelf.Result!).Value).Count);

        var patched = await _controller.Patch(
            "ws",
            dto.ViewId,
            new PatchTaskSavedViewDto { Name = "缺陷视图", SortOrder = 5 },
            CancellationToken.None);
        var patchedDto = Payload(patched);
        Assert.AreEqual("缺陷视图", patchedDto.Name);
        Assert.AreEqual(5, patchedDto.SortOrder);

        Assert.IsInstanceOfType<NoContentResult>(
            await _controller.Delete("ws", dto.ViewId, CancellationToken.None));
        var second = await _controller.Delete("ws", dto.ViewId, CancellationToken.None);
        var notFound = Assert.IsInstanceOfType<NotFoundObjectResult>(second);
        Assert.AreEqual(TaskSavedViewRules.NotFound, ReadCode(notFound.Value));
    }

    [TestMethod]
    public async Task CrossOwner_ListGetCreatePatchDelete_AreForbidden()
    {
        var aliceView = Payload(await _controller.Create(
            "ws",
            new CreateTaskSavedViewDto { Name = "alice 私有", FilterJson = "{}" },
            CancellationToken.None));

        WithUser("bob");

        Assert.IsInstanceOfType<ForbidResult>(
            (await _controller.List("ws", "alice", CancellationToken.None)).Result);
        Assert.IsInstanceOfType<ForbidResult>(
            (await _controller.Get("ws", aliceView.ViewId, CancellationToken.None)).Result);
        Assert.IsInstanceOfType<ForbidResult>(
            (await _controller.Create("ws", new CreateTaskSavedViewDto
            {
                OwnerId = "alice",
                Name = "冒充",
                FilterJson = "{}",
            }, CancellationToken.None)).Result);
        Assert.IsInstanceOfType<ForbidResult>(
            (await _controller.Patch("ws", aliceView.ViewId, new PatchTaskSavedViewDto { Name = "篡改" }, CancellationToken.None)).Result);
        Assert.IsInstanceOfType<ForbidResult>(
            await _controller.Delete("ws", aliceView.ViewId, CancellationToken.None));

        // 确认未被篡改或删除
        WithUser("alice");
        var reread = Payload(await _controller.Get("ws", aliceView.ViewId, CancellationToken.None));
        Assert.AreEqual("alice 私有", reread.Name);
    }

    [TestMethod]
    public async Task InvalidInput_Returns422_AndUnknownGetReturns404()
    {
        var badJson = await _controller.Create(
            "ws",
            new CreateTaskSavedViewDto { Name = "v", FilterJson = "{bad" },
            CancellationToken.None);
        var unprocessable = Assert.IsInstanceOfType<UnprocessableEntityObjectResult>(badJson.Result);
        Assert.AreEqual(TaskSavedViewRules.FilterInvalidJson, ReadCode(unprocessable.Value));

        WithUser(new string('a', TaskSavedViewRules.MaxOwnerIdLength + 1));
        var tooLongOwnerList = await _controller.List("ws", null, CancellationToken.None);
        var tooLongResult = Assert.IsInstanceOfType<UnprocessableEntityObjectResult>(tooLongOwnerList.Result);
        Assert.AreEqual(TaskSavedViewRules.OwnerTooLong, ReadCode(tooLongResult.Value));

        WithUser(null);
        var missingOwnerCreate = await _controller.Create(
            "ws",
            new CreateTaskSavedViewDto { Name = "v", FilterJson = "{}" },
            CancellationToken.None);
        var missingCreateResult = Assert.IsInstanceOfType<UnprocessableEntityObjectResult>(missingOwnerCreate.Result);
        Assert.AreEqual(TaskSavedViewRules.OwnerRequired, ReadCode(missingCreateResult.Value));

        var missingOwnerList = await _controller.List("ws", null, CancellationToken.None);
        var missingListResult = Assert.IsInstanceOfType<UnprocessableEntityObjectResult>(missingOwnerList.Result);
        Assert.AreEqual(TaskSavedViewRules.OwnerRequired, ReadCode(missingListResult.Value));

        WithUser("alice");
        var missing = await _controller.Get("ws", "missing", CancellationToken.None);
        var notFound = Assert.IsInstanceOfType<NotFoundObjectResult>(missing.Result);
        Assert.AreEqual(TaskSavedViewRules.NotFound, ReadCode(notFound.Value));

        var missingPatch = await _controller.Patch(
            "ws",
            "missing",
            new PatchTaskSavedViewDto { Name = "x" },
            CancellationToken.None);
        Assert.IsInstanceOfType<NotFoundObjectResult>(missingPatch.Result);
    }
}
