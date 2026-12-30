using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.MessageFabric;
using PuddingHost.Services;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services;

[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class WorkspaceAgentMainSessionEnsureTests
{
    private const string WorkspaceId = "default";
    private string _root = null!;
    private AvatarCatalogTestFixture _avatars = null!;
    private PlatformDbContextFactory _dbFactory = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(
            Path.GetTempPath(),
            "pudding-agent-main-session-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _avatars = new AvatarCatalogTestFixture();

        var dbPath = Path.Combine(_root, "platform.db");
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=10")
            .Options;
        _dbFactory = new PlatformDbContextFactory(options);
        await using var db = await _dbFactory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _avatars?.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public async Task CreateEndpoint_AutoEnsuresMainSession_EntersHubPeersAndAcceptsMessageAndTaskDispatch()
    {
        var sessions = new InMemoryTestSessionRepository();
        using var harness = BuildHarness(sessions);

        var controller = new WorkspaceAgentApiController(
            harness.Files,
            Mock.Of<IAgentAccessLevelService>(),
            NullLogger<WorkspaceAgentApiController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, "admin"),
                        new Claim(ClaimTypes.Name, "admin"),
                        new Claim(ClaimTypes.Role, "admin"),
                    ], "test")),
                },
            },
        };

        var action = await controller.Create(
            WorkspaceId,
            new CreateWorkspaceAgentRequest(
                Name: "E2E-549 节点验证助手",
                Description: "API 新建常驻智能体",
                DisplayName: "E2E-549 节点验证助手",
                AvatarId: null,
                AvatarUrl: null,
                SourceTemplateId: null,
                SystemPromptOverride: null,
                PreferredProviderId: "deepseek",
                PreferredModelId: "deepseek-flash"),
            CancellationToken.None);

        var createdResult = action.Result as CreatedAtActionResult;
        Assert.IsNotNull(createdResult, "POST /agents should return 201 Created");
        var created = createdResult.Value as WorkspaceAgentDto;
        Assert.IsNotNull(created);
        Assert.IsFalse(string.IsNullOrWhiteSpace(created.MainSessionId),
            "POST /agents must automatically bind MainSessionId on creation.");

        // 1. 落盘真源与读回一致
        var manifestPath = Path.Combine(harness.Paths.AgentInstanceRoot(created.AgentId), "manifest.json");
        var persisted = JsonSerializer.Deserialize<AgentInstanceManifest>(
            await File.ReadAllTextAsync(manifestPath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.IsNotNull(persisted);
        Assert.AreEqual(created.MainSessionId, persisted.MainSessionId);
        Assert.AreEqual(created.MainSessionId, (await harness.Files.GetAgentAsync(WorkspaceId, created.AgentId))!.MainSessionId);
        Assert.AreEqual(created.MainSessionId, (await harness.Files.ListAgentsAsync(WorkspaceId)).Single().MainSessionId);

        // 2. ISessionRepository 主会话记录对齐 TaskCrewAgentService.Residents
        var main = await sessions.GetAsync(created.MainSessionId!);
        Assert.IsNotNull(main);
        Assert.AreEqual(WorkspaceId, main.WorkspaceId);
        Assert.AreEqual(SessionRole.Main, main.SessionRole);
        Assert.AreEqual(SessionType.ServiceSession, main.SessionType);
        Assert.AreEqual("agent", main.PrincipalKind);
        Assert.AreEqual(created.AgentId, main.PrincipalId);
        Assert.AreEqual(created.AgentId, main.AgentInstanceId);
        Assert.AreEqual("admin", main.OwnerUserId);
        Assert.AreEqual("general-assistant", main.AgentTemplateId);

        // 3. 无需先开 Web Chat，立即可进 hub_list_peers（StudioCliCatalog.ContactAsync）与花名册/房间
        var catalog = new StudioCliCatalog(harness.Paths, NullLogger<StudioCliCatalog>.Instance);
        var contact = await catalog.ContactAsync(WorkspaceId, "admin", created.AgentId, harness.Resolver, CancellationToken.None);
        Assert.IsNotNull(contact, "Newly created API agent must be discoverable as a hub peer immediately.");
        Assert.AreEqual("api", contact.Driver);

        var roster = await new WorkspaceAgentRosterProvider(harness.Files)
            .ListAgentsAsync(WorkspaceId, "default", includeBusy: true, includeFrozen: false, CancellationToken.None);
        Assert.IsTrue(roster.Single(a => a.AgentId == created.AgentId).CanReceiveMessages);

        var participants = await harness.Participants.GetParticipantsAsync(WorkspaceId, "default");
        Assert.IsTrue(participants.Any(p => p.EndpointId == created.AgentId && p.CanReceive));

        // 4. Message Fabric 直发消息直接入队
        var sendResult = await harness.Messages.SendAsync(new MessageEnvelope
        {
            MessageId = "msg-549-direct",
            RoomId = "default",
            From = new MessageAddress { Kind = MessageEndpointKinds.User, Id = "admin", WorkspaceId = WorkspaceId },
            To = [new MessageAddress { Kind = MessageEndpointKinds.Agent, Id = created.AgentId, WorkspaceId = WorkspaceId }],
            Audience = MessageAudiences.Direct,
            Visibility = MessageVisibilities.Private,
            ContentType = MessageContentTypes.Text,
            Content = "ping",
        });
        Assert.HasCount(1, sendResult.DeliveryIds);

        // 5. TaskDispatcher 派单直接成功推进 Reserved -> Assigned（不再报 MessageTargetUnavailableException 或滞留）
        var task = await CreateReadyTaskAsync(harness.TaskStore);
        await harness.Commands.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.RunNow, task.Version, agentId: created.AgentId, updatedBy: "admin");
        var processed = await harness.Dispatcher.ProcessOnceAsync(CancellationToken.None);
        Assert.AreEqual(1, processed);

        var dispatched = await harness.TaskStore.GetTaskAsync(WorkspaceId, task.TaskId);
        Assert.IsNotNull(dispatched);
        Assert.AreEqual(WorkspaceTaskStatus.Assigned, dispatched.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(dispatched.ActiveAssignmentId));

        await using var db = await _dbFactory.CreateDbContextAsync();
        var deliveries = await db.MessageDeliveries
            .Where(d => d.TargetId == created.AgentId && d.Status == MessageDeliveryStatuses.Queued)
            .ToListAsync();
        Assert.HasCount(2, deliveries, "Both direct message and task dispatch delivery must be queued.");
    }

    [TestMethod]
    public async Task CreateAgentAsync_WithoutActor_DefaultsOwnerToSingleUser_AndResolvesForAdmin()
    {
        var sessions = new InMemoryTestSessionRepository();
        using var harness = BuildHarness(sessions);

        var created = await harness.Files.CreateAgentAsync(
            WorkspaceId,
            new CreateWorkspaceAgentRequest(
                Name: "Bootstrap 默认助手",
                Description: null,
                DisplayName: "Bootstrap 默认助手",
                AvatarId: null,
                AvatarUrl: null,
                SourceTemplateId: "global:general-assistant",
                SystemPromptOverride: null,
                PreferredProviderId: null,
                PreferredModelId: null),
            CancellationToken.None,
            actorId: null);

        Assert.IsFalse(string.IsNullOrWhiteSpace(created.MainSessionId));
        var session = await sessions.GetAsync(created.MainSessionId!);
        Assert.IsNotNull(session);
        Assert.AreEqual("single-user", session.OwnerUserId);

        var resolved = await harness.Resolver.ResolveAsync(WorkspaceId, "admin", created.AgentId);
        Assert.IsNotNull(resolved);
        Assert.AreEqual(created.MainSessionId, resolved.SessionId);

        var catalog = new StudioCliCatalog(harness.Paths, NullLogger<StudioCliCatalog>.Instance);
        var contact = await catalog.ContactAsync(WorkspaceId, "admin", created.AgentId, harness.Resolver, CancellationToken.None);
        Assert.IsNotNull(contact);
    }

    [TestMethod]
    [DataRow("throw")]
    [DataRow("wrong-role")]
    [DataRow("wrong-agent")]
    [DataRow("wrong-owner")]
    public async Task CreateAgentAsync_WhenEnsureMainFailsOrReturnsInvalidSession_RollsBackCleanly(string failureMode)
    {
        var brokenSessions = new Mock<ISessionRepository>(MockBehavior.Strict);
        var setup = brokenSessions.Setup(s => s.EnsureMainAsync(
            WorkspaceId,
            "agent",
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()));

        if (failureMode == "throw")
        {
            setup.ThrowsAsync(new IOException("session storage unavailable"));
        }
        else
        {
            setup.ReturnsAsync((string ws, string kind, string id, string template, string owner, string? _, CancellationToken _) =>
                new SessionRecord
                {
                    SessionId = "bad-session",
                    WorkspaceId = ws,
                    AgentTemplateId = template,
                    AgentInstanceId = failureMode == "wrong-agent" ? "other-agent" : id,
                    OwnerUserId = failureMode == "wrong-owner" ? "someone-else" : owner,
                    SessionType = SessionType.ServiceSession,
                    SessionRole = failureMode == "wrong-role" ? SessionRole.Task : SessionRole.Main,
                    PrincipalKind = kind,
                    PrincipalId = failureMode == "wrong-agent" ? "other-agent" : id,
                    ChannelId = "admin",
                    Status = SessionStatus.Active,
                });
        }

        var nodeBindings = new Mock<INodeBindings>();
        var nodeId = Guid.NewGuid().ToString("D");
        using var harness = BuildHarness(brokenSessions.Object, nodeBindings.Object);

        await Assert.ThrowsAsync<Exception>(() => harness.Files.CreateAgentAsync(
            WorkspaceId,
            new CreateWorkspaceAgentRequest(
                Name: "Will Fail",
                Description: null,
                DisplayName: null,
                AvatarId: null,
                AvatarUrl: null,
                SourceTemplateId: null,
                SystemPromptOverride: null,
                PreferredProviderId: null,
                PreferredModelId: null,
                NodeBinding: nodeId),
            CancellationToken.None,
            actorId: "admin",
            canBindNode: true));

        Assert.IsEmpty(await harness.Files.ListAgentsAsync(WorkspaceId),
            "Failed main session binding must roll back the workspace agent cleanly.");
        nodeBindings.Verify(b => b.BindNew(WorkspaceId, It.IsAny<string>(), nodeId, true), Times.Once);
        nodeBindings.Verify(b => b.Release(WorkspaceId, It.IsAny<string>()), Times.Once);
        var agentsDir = Path.Combine(harness.Paths.WorkspaceRoot(WorkspaceId), "agents");
        Assert.IsTrue(!Directory.Exists(agentsDir) || Directory.GetDirectories(agentsDir).Length == 0);
    }

    [TestMethod]
    public async Task EnsureResidentMainSessionAsync_LazilyHealsLegacyResident_ReusesExistingWorkspaceMain_AndSkipsIneligible()
    {
        var sessions = new InMemoryTestSessionRepository();
        using var harness = BuildHarness(sessions);

        // Case A: 存量无 MainSessionId 的常驻智能体
        await SeedAgentAsync(harness.Paths, new AgentInstanceManifest
        {
            WorkspaceId = WorkspaceId,
            AgentInstanceId = "legacy-resident",
            TemplateId = "general-assistant",
            DisplayName = "Legacy",
            IsEnabled = true,
            IsFrozen = false,
            MainSessionId = null,
        });

        var healed = await harness.Files.EnsureResidentMainSessionAsync(WorkspaceId, "legacy-resident", actorId: null);
        Assert.IsFalse(string.IsNullOrWhiteSpace(healed));
        Assert.AreEqual(healed, (await harness.Files.GetAgentAsync(WorkspaceId, "legacy-resident"))!.MainSessionId);
        Assert.AreEqual(1, sessions.EnsureMainCallCount);

        // Case B: 已存在其他成员创建的工作区主会话，manifest 丢失绑定时直接复用，不新建第二个会话
        await SeedAgentAsync(harness.Paths, new AgentInstanceManifest
        {
            WorkspaceId = WorkspaceId,
            AgentInstanceId = "writer-owned-resident",
            TemplateId = "general-assistant",
            DisplayName = "Writer Owned",
            IsEnabled = true,
            IsFrozen = false,
            MainSessionId = null,
        });
        var existingByWriter = await sessions.EnsureMainAsync(
            WorkspaceId, "agent", "writer-owned-resident", "general-assistant", "writer", null);
        var callsBeforeReuse = sessions.EnsureMainCallCount;

        var reused = await harness.Files.EnsureResidentMainSessionAsync(WorkspaceId, "writer-owned-resident", actorId: null);
        Assert.AreEqual(existingByWriter.SessionId, reused);
        Assert.AreEqual(callsBeforeReuse, sessions.EnsureMainCallCount,
            "Lazy ensure must reuse an existing workspace main session instead of creating a duplicate.");

        // Case C: 停用 / 冻结 / TaskBound 不得创建主会话
        foreach (var manifest in new[]
        {
            new AgentInstanceManifest
            {
                WorkspaceId = WorkspaceId, AgentInstanceId = "disabled-resident", TemplateId = "general-assistant",
                IsEnabled = false, IsFrozen = false, MainSessionId = null,
            },
            new AgentInstanceManifest
            {
                WorkspaceId = WorkspaceId, AgentInstanceId = "frozen-resident", TemplateId = "general-assistant",
                IsEnabled = true, IsFrozen = true, MainSessionId = null,
            },
            new AgentInstanceManifest
            {
                WorkspaceId = WorkspaceId, AgentInstanceId = "crew-worker", TemplateId = "general-assistant",
                Lifecycle = "TaskBound", BoundTaskId = "t-1", IsEnabled = true, IsFrozen = false, MainSessionId = null,
            },
        })
        {
            await SeedAgentAsync(harness.Paths, manifest);
            var skipped = await harness.Files.EnsureResidentMainSessionAsync(WorkspaceId, manifest.AgentInstanceId, actorId: null);
            Assert.IsNull(skipped, $"Ineligible agent '{manifest.AgentInstanceId}' must not get a main session.");
        }

        Assert.AreEqual(callsBeforeReuse, sessions.EnsureMainCallCount);
    }

    [TestMethod]
    public async Task TaskDispatcher_LazilyEnsuresMainSessionForLegacyResidentAgent_AndDelivers()
    {
        var sessions = new InMemoryTestSessionRepository();
        using var harness = BuildHarness(sessions);

        const string legacyAgentId = "default.agent.legacy549";
        await SeedAgentAsync(harness.Paths, new AgentInstanceManifest
        {
            WorkspaceId = WorkspaceId,
            AgentInstanceId = legacyAgentId,
            TemplateId = "general-assistant",
            DisplayName = "Legacy Agent",
            IsEnabled = true,
            IsFrozen = false,
            MainSessionId = null,
        });

        var before = await harness.Files.GetAgentAsync(WorkspaceId, legacyAgentId);
        Assert.IsNotNull(before);
        Assert.IsNull(before.MainSessionId);
        Assert.IsFalse(WorkspaceRoomParticipantResolver.CanReceiveMessages(before));

        var task = await CreateReadyTaskAsync(harness.TaskStore);
        await harness.Commands.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.RunNow, task.Version, agentId: legacyAgentId, updatedBy: "admin");

        var processed = await harness.Dispatcher.ProcessOnceAsync(CancellationToken.None);
        Assert.AreEqual(1, processed);

        var afterTask = await harness.TaskStore.GetTaskAsync(WorkspaceId, task.TaskId);
        Assert.IsNotNull(afterTask);
        Assert.AreEqual(WorkspaceTaskStatus.Assigned, afterTask.Status,
            "Legacy resident agent without MainSessionId must be lazily healed before dispatch and advance to Assigned.");

        var afterAgent = await harness.Files.GetAgentAsync(WorkspaceId, legacyAgentId);
        Assert.IsNotNull(afterAgent);
        Assert.IsFalse(string.IsNullOrWhiteSpace(afterAgent.MainSessionId));
        Assert.IsTrue(WorkspaceRoomParticipantResolver.CanReceiveMessages(afterAgent));

        var persistedSession = await sessions.FindMainAsync(WorkspaceId, "agent", legacyAgentId);
        Assert.IsNotNull(persistedSession);
        Assert.AreEqual(persistedSession.SessionId, afterAgent.MainSessionId);

        await using var db = await _dbFactory.CreateDbContextAsync();
        var delivery = await db.MessageDeliveries.SingleAsync(d => d.TargetId == legacyAgentId);
        Assert.AreEqual(MessageDeliveryStatuses.Queued, delivery.Status);
    }

    private Harness BuildHarness(ISessionRepository sessions, INodeBindings? nodeBindings = null)
    {
        var paths = PuddingDataPaths.FromRoot(_root);
        var templates = new AgentTemplateFileService(paths, _avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);

        WorkspaceAgentFileService files = null!;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(paths);
        services.AddSingleton<IDbContextFactory<PlatformDbContext>>(_dbFactory);
        services.AddSingleton(Mock.Of<IMemoryLibraryAdminService>());
        services.AddSingleton(sessions);
        services.AddSingleton<WorkspaceAgentFileService>(_ => files);
        services.AddSingleton<IWorkspaceAgentCatalog>(_ => files);
        services.AddSingleton<IAgentMainSessionBinder>(_ => files);
        services.AddSingleton(sp => new AgentMainSessionResolver(
            sp.GetRequiredService<ISessionRepository>(),
            sp.GetRequiredService<IWorkspaceAgentCatalog>(),
            new SessionRedirectStore(paths),
            NullLogger<AgentMainSessionResolver>.Instance));
        services.AddSingleton(sp => new WorkspaceRoomParticipantProvider(sp.GetRequiredService<IWorkspaceAgentCatalog>()));
        services.AddScoped(_ => _dbFactory.CreateDbContext());
        services.AddScoped<IMessageSystem>(sp => new MessageSystem(
            new MessageRouter(),
            new MessageFabricStore(sp.GetRequiredService<PlatformDbContext>()),
            Mock.Of<IInternalEventBus>(),
            sp.GetRequiredService<WorkspaceRoomParticipantProvider>()));
        services.AddSingleton<TaskDispatchOutboxStore>();
        services.AddSingleton<SqliteWorkspaceTaskStore>();
        services.AddSingleton<ITaskStore>(sp => sp.GetRequiredService<SqliteWorkspaceTaskStore>());
        services.AddSingleton<TaskCommandService>();
        services.AddSingleton<IWorkAdmissionFence, AllowAllFence>();
        services.AddSingleton(TimeProvider.System);
        services.Configure<TaskDispatcherOptions>(_ => { });
        services.AddSingleton<TaskDispatchProcessor>();
        services.AddSingleton<TaskDispatcher>();

        var provider = services.BuildServiceProvider(validateScopes: true);
        files = new WorkspaceAgentFileService(
            paths,
            templates,
            _avatars.Catalog,
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WorkspaceAgentFileService>.Instance,
            nodes: nodeBindings);

        return new Harness(provider, paths, files);
    }

    private static async Task SeedAgentAsync(PuddingDataPaths paths, AgentInstanceManifest manifest)
    {
        var instanceRoot = paths.AgentInstanceRoot(manifest.AgentInstanceId);
        Directory.CreateDirectory(instanceRoot);
        await AtomicFileWriter.WriteJsonAsync(
            Path.Combine(instanceRoot, "manifest.json"),
            manifest,
            JsonSerializerOptions.Web);

        var refPath = paths.WorkspaceAgentRefFile(manifest.WorkspaceId, manifest.AgentInstanceId);
        Directory.CreateDirectory(Path.GetDirectoryName(refPath)!);
        await AtomicFileWriter.WriteJsonAsync(
            refPath,
            new WorkspaceAgentRef
            {
                WorkspaceId = manifest.WorkspaceId,
                AgentInstanceId = manifest.AgentInstanceId,
                AgentPath = Path.GetRelativePath(Path.GetDirectoryName(refPath)!, instanceRoot),
                IsEnabled = true,
            },
            JsonSerializerOptions.Web);
    }

    private async Task<WorkspaceTask> CreateReadyTaskAsync(ITaskStore store)
    {
        var created = await store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId,
            Title = "Probe #549",
            Description = "Verify dispatch to newly created resident agent",
            Priority = TaskPriority.P1,
            CreatedBy = "admin",
        });
        await using var db = await _dbFactory.CreateDbContextAsync();
        var entity = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == created.TaskId);
        entity.Status = WorkspaceTaskStatus.Ready;
        await db.SaveChangesAsync();
        return (await store.GetTaskAsync(WorkspaceId, created.TaskId))!;
    }

    private sealed class Harness(ServiceProvider provider, PuddingDataPaths paths, WorkspaceAgentFileService files) : IDisposable
    {
        public PuddingDataPaths Paths { get; } = paths;
        public WorkspaceAgentFileService Files { get; } = files;
        public AgentMainSessionResolver Resolver => provider.GetRequiredService<AgentMainSessionResolver>();
        public WorkspaceRoomParticipantProvider Participants => provider.GetRequiredService<WorkspaceRoomParticipantProvider>();
        public IMessageSystem Messages => provider.CreateScope().ServiceProvider.GetRequiredService<IMessageSystem>();
        public ITaskStore TaskStore => provider.GetRequiredService<ITaskStore>();
        public TaskCommandService Commands => provider.GetRequiredService<TaskCommandService>();
        public TaskDispatcher Dispatcher => provider.GetRequiredService<TaskDispatcher>();

        public void Dispose() => provider.Dispose();
    }

    private sealed class AllowAllFence : IWorkAdmissionFence
    {
        public Task<WorkAdmissionDecision> EvaluateAsync(WorkAdmissionFenceInput input, CancellationToken ct = default)
            => Task.FromResult(WorkAdmissionDecision.Allow(DecisionCode.AllowedUserDirect, reason: "allowed"));
    }

    private sealed class InMemoryTestSessionRepository : ISessionRepository
    {
        private readonly ConcurrentDictionary<string, SessionRecord> _byId = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<(string WorkspaceId, string Kind, string PrincipalId), SessionRecord> _mains = new();
        private int _ensureMainCallCount;

        public int EnsureMainCallCount => Volatile.Read(ref _ensureMainCallCount);

        public Task<SessionRecord> EnsureMainAsync(
            string workspaceId,
            string principalKind,
            string principalId,
            string templateId,
            string ownerUserId,
            string? title,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _ensureMainCallCount);
            var record = _mains.GetOrAdd((workspaceId, principalKind, principalId), _ =>
            {
                var created = new SessionRecord
                {
                    SessionId = Guid.NewGuid().ToString("N"),
                    WorkspaceId = workspaceId,
                    AgentTemplateId = templateId,
                    AgentInstanceId = principalKind == "agent" ? principalId : null,
                    OwnerUserId = ownerUserId,
                    SessionType = SessionType.ServiceSession,
                    SessionRole = SessionRole.Main,
                    ChannelId = "admin",
                    PrincipalKind = principalKind,
                    PrincipalId = principalId,
                    Status = SessionStatus.Active,
                    Title = string.IsNullOrWhiteSpace(title) ? "主线" : title.Trim(),
                };
                _byId[created.SessionId] = created;
                return created;
            });
            return Task.FromResult(record);
        }

        public Task<SessionRecord?> GetAsync(string sessionId, CancellationToken ct = default)
            => Task.FromResult(_byId.GetValueOrDefault(sessionId));

        public Task<SessionRecord?> FindMainAsync(string workspaceId, string principalKind, string principalId, CancellationToken ct = default)
            => Task.FromResult(_mains.GetValueOrDefault((workspaceId, principalKind, principalId)));

        public Task<SessionRecord> CreateAsync(SessionRecord record, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SessionRecord?> FindActiveAsync(string channelId, string ownerUserId, string workspaceId, string agentTemplateId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SessionRecord> RebindMainAsync(string workspaceId, string principalKind, string principalId, string successorSessionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SessionRecord>> QueryAsync(string? channelId = null, string? userId = null, string? workspaceId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpdateAsync(SessionRecord record, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(string sessionId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
