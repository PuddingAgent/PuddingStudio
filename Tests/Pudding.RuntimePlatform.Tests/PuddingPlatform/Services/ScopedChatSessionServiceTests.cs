using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingChatScope;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;

namespace PuddingPlatformTests.Services;

[TestClass, TestCategory("Component.PuddingPlatform")]
public sealed class ScopedChatSessionServiceTests
{
    private static readonly ScopedSessionKey Key = new("ws", "alice", SessionScope.TaskBound, "agent", "card");
    private readonly FakeSessionRepository _repo = new();
    private readonly Mock<IScopedChatGrants> _grants = new();
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("scope-");
    private readonly WorkspaceAgentDto[] _catalog =
    [
        new("agent", "Agent", null, null, null, null, "general", "main", null, null, null,
            true, false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
    ];
    private ScopedChatSessionService _service = null!;

    [TestInitialize]
    public void Setup()
    {
        _grants.Setup(g => g.GetAsync("ws", "alice", It.IsAny<string?>(), default)).ReturnsAsync(ChatGrant.Write);
        var catalog = new FakeWorkspaceAgentCatalog(_catalog);
        var main = new AgentMainSessionResolver(_repo, catalog, new SessionRedirectStore(
            PuddingDataPaths.FromRoot(_root.FullName)), NullLogger<AgentMainSessionResolver>.Instance);
        _service = new(_repo, main, catalog, _grants.Object);
        _repo.Add(TaskRecord() with
        {
            SessionId = "main", SessionRole = SessionRole.Main, PrincipalKind = "agent", PrincipalId = "agent",
            SessionType = SessionType.ServiceSession,
        });
    }

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    private static SessionRecord TaskRecord() => new()
    {
        SessionId = Key.TaskSessionId(), WorkspaceId = "ws", OwnerUserId = "alice", AgentInstanceId = "agent",
        PrincipalKind = "task-chat", PrincipalId = "card", SessionType = SessionType.TaskSession,
        SessionRole = SessionRole.Task, ChannelId = "task-chat", AgentTemplateId = "general",
    };

    [TestMethod]
    public async Task TwoWindows_SameAgent_ExplicitMismatchNeverCreatesOrRedirects()
    {
        var main = Key with { Scope = SessionScope.ResidentMain, TaskId = null };
        Assert.AreEqual("main", (await _service.EnsureSessionAsync(main))!.SessionId);
        Assert.IsNull(await _service.EnsureSessionAsync(Key, "main"));
        Assert.IsNull(await _service.EnsureSessionAsync(Key, Key.TaskSessionId()));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => _service.EnsureSessionAsync(Key));
        _repo.Add(TaskRecord());
        Assert.AreEqual(Key.TaskSessionId(), (await _service.EnsureSessionAsync(Key))!.SessionId);
        Assert.IsNull(await _service.EnsureSessionAsync(main, Key.TaskSessionId()));
        Assert.AreEqual("main", (await _service.EnsureSessionAsync(main))!.SessionId);
        Assert.IsNull(_repo.LastMainLookup);
    }

    [TestMethod]
    public async Task ACorruptWinnerIsNeverTrusted()
    {
        var persisted = TaskRecord();
        foreach (var invalid in new[]
        {
            persisted with { OwnerUserId = "bob" }, persisted with { WorkspaceId = "elsewhere" },
            persisted with { PrincipalId = "other" }, persisted with { AgentInstanceId = "other" },
            persisted with { PrincipalKind = "agent" }, persisted with { SessionRole = SessionRole.Main },
        })
        {
            _repo.Add(invalid);
            Assert.IsNull(await _service.EnsureSessionAsync(Key));
            Assert.IsFalse(await _service.CanAccessAsync(Key, persisted.SessionId, ChatOperation.History));
        }
    }

    [TestMethod]
    public async Task ScopedReadOnlyAndReclaimedCannotCreateOrContinueReceiving()
    {
        _grants.Setup(g => g.GetAsync("ws", "alice", "card", default)).ReturnsAsync(ChatGrant.Read);
        Assert.IsNull(await _service.EnsureSessionAsync(Key));
        _catalog[0] = _catalog[0] with { Lifecycle = "TaskBound", BoundTaskId = "card", ReclaimedAtUtc = DateTimeOffset.UtcNow };
        _grants.Setup(g => g.GetAsync("ws", "alice", "card", default)).ReturnsAsync(ChatGrant.Write);
        Assert.IsNull(await _service.EnsureSessionAsync(Key));
        _repo.Add(TaskRecord());
        Assert.IsTrue((await _service.EnsureSessionAsync(Key))!.ReadOnly);
        Assert.IsTrue(await _service.CanAccessAsync(Key, Key.TaskSessionId(), ChatOperation.History));
        foreach (var op in new[] { ChatOperation.Submit, ChatOperation.Approve, ChatOperation.Steer, ChatOperation.Cancel, ChatOperation.Subscribe })
            Assert.IsFalse(await _service.CanAccessAsync(Key, Key.TaskSessionId(), op), op.ToString());
    }

    [TestMethod]
    public async Task OwnerRequiresAnAuthenticatedStableClaimAndTargetMustMatch()
    {
        _repo.Add(TaskRecord());
        var access = new ScopedChatAccess(_repo, _service, new FakeWorkspaceAgentCatalog(_catalog));
        var http = new DefaultHttpContext();
        async Task<bool> Allowed(string agent = "agent") => await access.AllowsAsync(http, Key.TaskSessionId(),
            ChatOperation.Submit, default, "ws", agent);
        http.User = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "test"));
        Assert.IsFalse(await Allowed());
        http.User = new(new ClaimsIdentity([new Claim("sub", "alice")]));
        Assert.IsFalse(await Allowed());
        http.User = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim("sub", "eve")], "test"));
        Assert.IsFalse(await Allowed());
        http.User = new(new ClaimsIdentity([new Claim("sub", "alice")], "test"));
        Assert.IsTrue(await Allowed());
        Assert.IsFalse(await Allowed("wrong-agent"));
        http.Request.Headers["X-Task-Id"] = "other";
        Assert.IsFalse(await Allowed());
        Assert.IsFalse(await access.AllowsAsync(http, "main", ChatOperation.Submit, default));
    }
}
