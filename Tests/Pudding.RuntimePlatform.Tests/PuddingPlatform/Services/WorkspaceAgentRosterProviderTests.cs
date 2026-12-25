using System.Text.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using PuddingChatScope;
using PuddingPlatform.Controllers.Api;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.MessageFabric;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class WorkspaceAgentRosterProviderTests
{
    [TestMethod]
    [DataRow(null, false, false)]
    [DataRow("   ", false, false)]
    [DataRow("main-1", true, false)]
    [DataRow("main-1", false, true)]
    public async Task RosterAndRoomAgreeOnMessageEligibility(string? mainSessionId, bool frozen, bool expected)
    {
        var agent = CreateAgent("agent-a", "Agent", "general", true, frozen) with { MainSessionId = mainSessionId };
        var catalog = new FakeWorkspaceAgentCatalog(agent);
        var roster = await new WorkspaceAgentRosterProvider(catalog).ListAgentsAsync("ws", "room", true, true, default);
        var room = await new WorkspaceRoomParticipantProvider(catalog).GetParticipantsAsync("ws", "room");

        Assert.AreEqual(expected, roster.Single().CanReceiveMessages);
        Assert.AreEqual(expected, room.Any(p => p.EndpointId == agent.AgentId && p.CanReceive));
    }

    [TestMethod]
    public async Task ListAgentsAsync_OnlyReportsTheBoundCliModelAndPreservesApiCapabilities()
    {
        var api = CreateAgent("api", "API", "general", true, false) with
        {
            PreferredProviderId = "provider-a",
            PreferredModelId = "api-model"
        };
        var cli = api with { AgentId = "cli", CliDriver = "codex", CliModelId = "  gpt-5  " };
        var provider = new WorkspaceAgentRosterProvider(new FakeWorkspaceAgentCatalog(
            api, cli, cli with { AgentId = "default", CliModelId = " " },
            cli with { AgentId = "missing", CliInstallationId = "local-123", CliDriver = null }));

        var agents = await provider.ListAgentsAsync("default", "room", true, false, CancellationToken.None);
        string[] Capabilities(string id) => agents.Single(a => a.AgentId == id).Capabilities.ToArray();
        CollectionAssert.AreEqual(new[] { "template:general", "cli:codex", "cli-model:gpt-5" }, Capabilities("cli"));
        CollectionAssert.AreEqual(new[] { "template:general", "cli:codex" }, Capabilities("default"));
        CollectionAssert.AreEqual(new[] { "template:general", "cli-model:gpt-5" }, Capabilities("missing"));
        CollectionAssert.AreEqual(new[] { "template:general", "provider:provider-a", "model:api-model" }, Capabilities("api"));
    }

    [TestMethod]
    public async Task ListAgentsAsync_ResolvesManifestAndDirectDriversOncePerActor()
    {
        var bound = CreateAgent("bound", "Bound", "general", true, false) with
        {
            CliInstallationId = "desk", CliActorId = "owner", CliModelId = "deepseek-flash",
            PreferredProviderId = "api", PreferredModelId = "api-model"
        };
        var direct = bound with { AgentId = "direct", CliInstallationId = null, CliActorId = null, CliModelId = null };
        var installations = new Mock<IWorkspaceCliInstallations>(MockBehavior.Strict);
        installations.Setup(i => i.List("ws", "owner")).Returns([new("desk", "Desk", "dsh", [])]);
        installations.Setup(i => i.List("ws", "admin")).Returns([new("desk", "Other", "codex", [], "direct")]);
        var provider = new WorkspaceAgentRosterProvider(
            new FakeWorkspaceAgentCatalog(bound, bound with { AgentId = "second" }, direct), installations: installations.Object);

        var agents = await provider.ListAgentsAsync("ws", "room", true, false, CancellationToken.None);
        Assert.HasCount(3, agents);
        foreach (var agent in agents.Where(a => a.AgentId != "direct"))
            CollectionAssert.AreEqual(new[] { "template:general", "cli:dsh", "cli-model:deepseek-flash" },
                agent.Capabilities.ToArray());
        CollectionAssert.AreEqual(new[] { "template:general", "cli:codex" },
            agents.Single(a => a.AgentId == "direct").Capabilities.ToArray());
        installations.Verify(i => i.List("ws", "owner"), Times.Once);
        installations.Verify(i => i.List("ws", "admin"), Times.Once);
    }

    [TestMethod]
    public async Task ListAgentsAsync_UnreadableInstallationListKeepsRosterWithoutInventingDriver()
    {
        var api = CreateAgent("api", "API", "general", true, false) with { PreferredModelId = "api-model" };
        var cli = api with { AgentId = "cli", CliInstallationId = "desk", CliModelId = "selected" };
        var installations = new Mock<IWorkspaceCliInstallations>(MockBehavior.Strict);
        installations.Setup(i => i.List("ws", "admin")).Throws(new InvalidDataException());
        var provider = new WorkspaceAgentRosterProvider(new FakeWorkspaceAgentCatalog(api, cli),
            installations: installations.Object);

        var agents = await provider.ListAgentsAsync("ws", "room", true, false, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "template:general", "cli-model:selected" },
            agents.Single(a => a.AgentId == "cli").Capabilities.ToArray());
        Assert.Contains("model:api-model", agents.Single(a => a.AgentId == "api").Capabilities);
        installations.Verify(i => i.List("ws", "admin"), Times.Once);
    }

    [TestMethod]
    public async Task ListAgentsAsync_UsesSidebarLifecycleAndOnlyTheCurrentTurnsTask()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var factory = new PlatformDbContextFactory(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(connection).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();

        var cli = CreateAgent("cli", "CLI", "general", true, false) with
        {
            MainSessionId = "main-cli", CliDriver = "codex"
        };
        var catalog = new FakeWorkspaceAgentCatalog(cli,
            cli with { AgentId = "frozen", IsFrozen = true },
            cli with { AgentId = "other", MainSessionId = null });
        var sessions = new FakeSessionRepository();
        sessions.Add(new SessionRecord
        {
            WorkspaceId = "ws", SessionId = "main-cli", SessionRole = SessionRole.Main,
            PrincipalKind = "agent", PrincipalId = "cli", AgentTemplateId = "general",
            OwnerUserId = "single-user", ChannelId = "local", Title = "Private chat title"
        });
        var resolver = new AgentMainSessionResolver(sessions, catalog,
            new SessionRedirectStore(PuddingDataPaths.FromRoot(Path.GetTempPath())),
            NullLogger<AgentMainSessionResolver>.Instance);
        var provider = new WorkspaceAgentRosterProvider(catalog, mainSessions: resolver, dbFactory: factory);
        Task<IReadOnlyList<AgentRosterItem>> List(bool includeBusy = true) =>
            provider.ListAgentsAsync("ws", "room", includeBusy, true, CancellationToken.None);

        const string card = "0123456789abcdef0123456789abcdef";
        Add(1, ConversationEventTypes.TurnStarted, taskId: card);
        Add(2, ConversationEventTypes.MessageContentAppended);
        Add(3, "control.steering.accepted");
        Add(4, ConversationEventTypes.TurnCompleted, workspace: "another");
        await db.SaveChangesAsync();
        var agents = await List();
        var active = agents.Single(a => a.AgentId == "cli");
        Assert.AreEqual("busy", active.Status);
        Assert.IsTrue(active.CanReceiveMessages);
        Assert.AreEqual(card, active.CurrentTask);
        Assert.AreEqual("frozen", agents.Single(a => a.AgentId == "frozen").Status);
        Assert.AreEqual("idle", agents.Single(a => a.AgentId == "other").Status);
        CollectionAssert.AreEquivalent(new[] { "other", "frozen" },
            (await List(false)).Select(a => a.AgentId).ToArray());

        Add(5, ConversationEventTypes.TurnCompleted);
        await db.SaveChangesAsync();
        var idle = (await List(false)).Single(a => a.AgentId == "cli");
        Assert.AreEqual("idle", idle.Status);
        Assert.IsNull(idle.CurrentTask);

        Add(6, ConversationEventTypes.TurnStarted, run: "new", turn: "next");
        await db.SaveChangesAsync();
        var unbound = (await List()).Single(a => a.AgentId == "cli");
        Assert.AreEqual("busy", unbound.Status);
        Assert.IsNull(unbound.CurrentTask);

        Add(7, ConversationEventTypes.TurnStarted, run: "stale", turn: "old", taskId: card, ageMinutes: 10);
        await db.SaveChangesAsync();
        var stale = (await List()).Single(a => a.AgentId == "cli");
        Assert.AreEqual("idle", stale.Status);
        Assert.IsNull(stale.CurrentTask);

        void Add(int sequence, string type, string run = "run", string turn = "turn",
            string? taskId = null, string workspace = "ws", int ageMinutes = 0)
        {
            var at = DateTimeOffset.UtcNow.AddMinutes(-ageMinutes).ToString("O");
            db.ConversationEvents.Add(new ConversationEventEntity
            {
                EventId = $"event-{sequence}", WorkspaceId = workspace, ConversationId = "main-cli",
                TurnId = turn, RunId = run, Sequence = sequence, Type = type,
                OccurredAt = at, CommittedAt = at, Payload = JsonSerializer.Serialize(new { taskId })
            });
        }
    }

    [TestMethod]
    public async Task ListAgentsAsync_MapsEnabledUnfrozenWorkspaceAgents()
    {
        var catalog = new RecordingWorkspaceAgentCatalog([
            CreateAgent("agent-a", "General Assistant", "general-assistant", isEnabled: true, isFrozen: false)
                with { MainSessionId = "main-a" },
            CreateAgent("agent-frozen", "Frozen Agent", "audit-agent", isEnabled: true, isFrozen: true),
            CreateAgent("agent-disabled", "Disabled Agent", "task-agent", isEnabled: false, isFrozen: false),
        ]);
        var provider = new WorkspaceAgentRosterProvider(catalog);

        var agents = await provider.ListAgentsAsync(
            "default",
            "room-default",
            includeBusy: true,
            includeFrozen: false,
            CancellationToken.None);

        Assert.AreEqual("default", catalog.LastWorkspaceId);
        Assert.HasCount(1, agents);

        var agent = agents[0];
        Assert.AreEqual("agent-a", agent.AgentId);
        Assert.AreEqual("General Assistant", agent.DisplayName);
        Assert.AreEqual("agent:agent-a", agent.Address);
        Assert.AreEqual("idle", agent.Status);
        Assert.IsTrue(agent.CanReceiveMessages);
        CollectionAssert.Contains(agent.Capabilities.ToArray(), "template:general-assistant");
    }

    [TestMethod]
    public async Task ListAgentsAsync_CanIncludeFrozenAgents()
    {
        var catalog = new RecordingWorkspaceAgentCatalog([
            CreateAgent("agent-frozen", "Frozen Agent", "audit-agent", isEnabled: true, isFrozen: true),
        ]);
        var provider = new WorkspaceAgentRosterProvider(catalog);

        var agents = await provider.ListAgentsAsync(
            "default",
            "room-default",
            includeBusy: true,
            includeFrozen: true,
            CancellationToken.None);

        Assert.HasCount(1, agents);
        Assert.AreEqual("frozen", agents[0].Status);
        Assert.IsFalse(agents[0].CanReceiveMessages);
    }

    [TestMethod]
    public async Task ListAgentsAsync_MapsDescription_AndTrimsBlankToNull()
    {
        var catalog = new RecordingWorkspaceAgentCatalog([
            CreateAgent("agent-desc", "Described", "general-assistant", isEnabled: true, isFrozen: false, description: "  负责资料整理  "),
            CreateAgent("agent-blank", "Blank", "general-assistant", isEnabled: true, isFrozen: false, description: "   "),
        ]);
        var provider = new WorkspaceAgentRosterProvider(catalog);

        var agents = await provider.ListAgentsAsync(
            "default",
            "room-default",
            includeBusy: true,
            includeFrozen: false,
            CancellationToken.None);

        Assert.AreEqual("负责资料整理", agents.Single(a => a.AgentId == "agent-desc").Description);
        Assert.IsNull(agents.Single(a => a.AgentId == "agent-blank").Description);
    }
    [TestMethod]
    public async Task RosterPageAndDirectLookup_OnlyShowAuthorizedLifecycle()
    {
        var root = Directory.CreateTempSubdirectory("scoped-roster-");
        try
        {
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            using var avatars = new AvatarCatalogTestFixture();
            using var services = new ServiceCollection().BuildServiceProvider();
            var files = new WorkspaceAgentFileService(paths, null!, avatars.Catalog,
                services.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkspaceAgentFileService>.Instance);
            async Task Seed(string agent, string? task = null, bool retired = false)
            {
                await AtomicFileWriter.WriteJsonAsync(paths.WorkspaceAgentRefFile("ws", agent),
                    new WorkspaceAgentRef { WorkspaceId = "ws", AgentInstanceId = agent, IsEnabled = true },
                    JsonSerializerOptions.Web);
                await AtomicFileWriter.WriteJsonAsync(Path.Combine(paths.AgentInstanceRoot(agent), "manifest.json"),
                    new AgentInstanceManifest
                    {
                        AgentInstanceId = agent, WorkspaceId = "ws", TemplateId = "general-assistant",
                        Lifecycle = task is null ? null : "TaskBound", BoundTaskId = task,
                        ReclaimedAtUtc = retired ? DateTimeOffset.UnixEpoch : null,
                    }, JsonSerializerOptions.Web);
            }

            for (int i = 0; i < 10; i++) await Seed($"resident-{i}");
            foreach (var task in new[] { "a", "b" })
                for (int i = 0; i < 3; i++) await Seed($"{task}-{i}", task);

            var grants = new Mock<IScopedChatGrants>();
            foreach (var task in new[] { "a", "b" })
                grants.Setup(g => g.GetAsync("ws", "alice", task, default)).ReturnsAsync(ChatGrant.Read);
            var controller = new WorkspaceAgentApiController(files, null!,
                NullLogger<WorkspaceAgentApiController>.Instance, grants: grants.Object);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "alice")], "test")),
                },
            };
            async Task<List<WorkspaceAgentDto>> List(string? task = null)
            {
                var response = await controller.List("ws", default, task is null ? null : "task", task);
                return (List<WorkspaceAgentDto>)((OkObjectResult)response.Result!).Value!;
            }

            var residents = await List();
            var a = await List("a");
            var b = await List("b");
            Assert.HasCount(10, residents);
            Assert.IsTrue(residents.All(x => x.Lifecycle == "Resident"));
            Assert.HasCount(3, a);
            Assert.IsTrue(a.All(x => x.BoundTaskId == "a"));
            Assert.HasCount(3, b);
            Assert.IsTrue(b.All(x => x.BoundTaskId == "b"));
            var roster = new WorkspaceAgentRosterProvider(new FakeWorkspaceAgentCatalog([..residents, ..a, ..b]));
            Assert.HasCount(10, await roster.ListAgentsAsync("ws", "room", true, true, default));
            Assert.IsNull(await files.GetAgentAsync("ws", "a-0"));
            Assert.IsInstanceOfType<NotFoundResult>((await controller.List("ws", default, "all")).Result);
            Assert.IsInstanceOfType<NotFoundResult>((await controller.List("ws", default, "task", "private")).Result);
            Assert.IsInstanceOfType<NotFoundResult>((await controller.Get("ws", "a-0", default, "task", "b")).Result);
            Assert.IsInstanceOfType<OkObjectResult>((await controller.Get("ws", "a-0", default, "task", "a")).Result);
            await Seed("a-0", "a", retired: true);
            Assert.HasCount(2, await List("a"));
            Assert.IsInstanceOfType<NotFoundResult>((await controller.Get("ws", "a-0", default, "task", "a")).Result);
        }
        finally { root.Delete(true); }
    }

    private static WorkspaceAgentDto CreateAgent(
        string agentId,
        string name,
        string sourceTemplateId,
        bool isEnabled,
        bool isFrozen,
        string? description = null) =>
        new(
            AgentId: agentId,
            Name: name,
            Description: description,
            DisplayName: name,
            AvatarId: null,
            AvatarUrl: null,
            SourceTemplateId: sourceTemplateId,
            MainSessionId: null,
            SystemPromptOverride: null,
            PreferredProviderId: null,
            PreferredModelId: null,
            IsEnabled: isEnabled,
            IsFrozen: isFrozen,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);

    private sealed class RecordingWorkspaceAgentCatalog(IReadOnlyList<WorkspaceAgentDto> agents) : IWorkspaceAgentCatalog
    {
        public string? LastWorkspaceId { get; private set; }

        public Task<IReadOnlyList<WorkspaceAgentDto>> ListAgentsAsync(string workspaceId, CancellationToken ct = default)
        {
            LastWorkspaceId = workspaceId;
            return Task.FromResult(agents);
        }
    }
}
