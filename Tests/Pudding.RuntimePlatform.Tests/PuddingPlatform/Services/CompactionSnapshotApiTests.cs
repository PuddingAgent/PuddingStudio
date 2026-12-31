using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PuddingCode.Platform;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatformTests.Services;

[TestClass, TestCategory("Component.PuddingPlatform")]
public sealed class CompactionSnapshotApiTests
{
    private readonly Mock<ICompactionSnapshotReader> _reader = new();
    private readonly SessionEventsController _controller = new(null!, null!, null!, null!, null!, null!, null!,
        null!, null!, null!, null!, null!, null!, null!, null!, null!)
    {
        ControllerContext = new() { HttpContext = new DefaultHttpContext
        {
            User = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice")], "test")),
        }},
    };

    private Task<IActionResult> GetAsync(PlatformDbContext? db = null) =>
        _controller.GetCompactionSnapshot("source", "ws", "item", _reader.Object, db!, default);

    private void Grant(string workspace = "ws", string user = "alice") =>
        _controller.HttpContext.Features.Set(new AuthorizedWorkspace(workspace, user, WorkspaceAccessPolicy.ReadOnly, "viewer"));

    [TestMethod]
    public async Task DoesNotReadWithoutMatchingResourceGrant()
    {
        Assert.IsInstanceOfType<NotFoundResult>(await GetAsync());
        Grant("other");
        Assert.IsInstanceOfType<NotFoundResult>(await GetAsync());
        Grant(user: "other");
        Assert.IsInstanceOfType<NotFoundResult>(await GetAsync());
        _reader.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task EmptyOrInPlace_ReturnsOnlyStages_AndCorruptFilesDoNotExposeDetails()
    {
        Grant();
        var input = new CompactionSnapshotStage("first_input", DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new { nextSessionId = "source" }));
        _reader.SetupSequence(r => r.ReadAsync("ws", "source", "item", default))
            .ReturnsAsync([]).ReturnsAsync([input]).ThrowsAsync(new InvalidDataException("private file"));
        var empty = (OkObjectResult)await GetAsync();
        Assert.AreEqual(0, JsonSerializer.SerializeToElement(empty.Value).GetProperty("stages").GetArrayLength());
        Assert.IsInstanceOfType<OkObjectResult>(await GetAsync());
        Assert.AreEqual(503, ((StatusCodeResult)await GetAsync()).StatusCode);
    }

    [TestMethod]
    [DataRow("handoff", "other", false)]
    [DataRow("first_input", "other", false)]
    [DataRow("first_input", "ws", true)]
    public async Task ChecksLinkedSessionIndependently(string kind, string workspace, bool allowed)
    {
        Grant();
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var sessions = new Mock<ISessionRepository>();
        sessions.Setup(s => s.GetAsync("next", default)).ReturnsAsync(new SessionRecord
        {
            SessionId = "next", WorkspaceId = workspace, OwnerUserId = "alice", ChannelId = "admin", AgentTemplateId = "agent",
        });
        await using var services = new ServiceCollection().AddSingleton(sessions.Object).BuildServiceProvider();
        _controller.HttpContext.RequestServices = services;
        var stage = new CompactionSnapshotStage(kind, DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new { nextSessionId = "next" }));
        _reader.Setup(r => r.ReadAsync("ws", "source", "item", default)).ReturnsAsync([stage]);
        var result = await GetAsync(db);
        if (allowed) Assert.IsInstanceOfType<OkObjectResult>(result);
        else Assert.IsInstanceOfType<NotFoundResult>(result);
    }
}
