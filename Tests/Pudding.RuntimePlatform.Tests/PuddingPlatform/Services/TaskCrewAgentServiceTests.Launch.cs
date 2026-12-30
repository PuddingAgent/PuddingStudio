using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PuddingChatScope;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskCrewAgentServiceTests
{
    private async Task<(TaskController Controller, TaskLaunchService Launcher, IScopedChatSessionService Chats,
        TaskCommandService Commands, ServiceProvider Provider)> LaunchFixtureAsync(ChatGrant grant = ChatGrant.Write,
        bool templateEnabled = true, IWorkAdmissionFence? fence = null, Func<Task>? beforeGrant = null,
        IScopedChatSessionService? chatsOverride = null)
    {
        await using var db = _factory.CreateDbContext();
        await PuddingPlatform.Services.Eventing.EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        var paths = PuddingDataPaths.FromRoot(_root);
        var templates = new AgentTemplateFileService(paths, _avatar.Catalog, NullLogger<AgentTemplateFileService>.Instance);
        await templates.CreateTemplateAsync(new("general-assistant", "通用助手", null, "Service", "code", null,
            "provider", "default", 8192, null, [], [], templateEnabled, 1));
        var sessions = new Mock<ISessionRepository>(MockBehavior.Strict);
        var records = new Dictionary<string, SessionRecord>();
        sessions.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => records.GetValueOrDefault(id));
        sessions.Setup(x => x.EnsureTaskChatAsync(It.IsAny<SessionRecord>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SessionRecord item, CancellationToken _) => records[item.SessionId] = item);
        var grants = new Mock<IScopedChatGrants>();
        grants.Setup(g => g.GetAsync("ws", "user", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string _, string _, CancellationToken _) =>
            {
                if (beforeGrant != null) await beforeGrant();
                return grant;
            });
        var chats = new ScopedChatSessionService(sessions.Object, new AgentMainSessionResolver(sessions.Object, _files,
            new SessionRedirectStore(paths), NullLogger<AgentMainSessionResolver>.Instance), _files, grants.Object);
        var store = new SqliteWorkspaceTaskStore(_factory);
        var commands = new TaskCommandService(store, _factory, agents: _files);
        var provider = new ServiceCollection().AddSingleton<IDbContextFactory<PlatformDbContext>>(_factory)
            .AddSingleton<ITaskStore>(store).AddSingleton<TaskDispatchOutboxStore>()
            .AddScoped(_ => _factory.CreateDbContext())
            .AddSingleton<ITaskCrewAgentService>(_service).AddSingleton<IScopedChatSessionService>(chats)
            .AddSingleton<ICommittedEventSignal, CommittedEventSignal>()
            .AddScoped<IConversationAcceptanceStore>(sp => new ConversationAcceptanceStore(
                sp.GetRequiredService<PlatformDbContext>(), sp.GetRequiredService<ICommittedEventSignal>(),
                NullLogger<ConversationAcceptanceStore>.Instance))
            .AddScoped<IMessageSystem>(sp => new MessageSystem(new MessageRouter(),
                new MessageFabricStore(sp.GetRequiredService<PlatformDbContext>()), Mock.Of<IInternalEventBus>(),
                new WorkspaceRoomParticipantProvider(_files, factory: _factory))).BuildServiceProvider(true);
        var processor = new TaskDispatchProcessor(provider.GetRequiredService<IServiceScopeFactory>(),
            fence ?? new ManualAlwaysAllowFence(), TimeProvider.System, Options.Create(new TaskDispatcherOptions()),
            NullLogger<TaskDispatcher>.Instance);
        var service = new TaskLaunchService(store, commands, new TaskChecklistStore(_factory, TimeProvider.System),
            _service, chatsOverride ?? chats, processor, _factory, NullLogger<TaskLaunchService>.Instance);
        var controller = new TaskController(store, commands, _factory, agents: _files)
        {
            ControllerContext = new() { HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user")], "test"))
            } }
        };
        return (controller, service, chatsOverride ?? chats, commands, provider);
    }

    [TestMethod]
    public async Task Launch_UsesSelectedResidentSettingsAndRouteInIsolatedOwner()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var request = System.Text.Json.JsonSerializer.Deserialize<LaunchTaskDto>("""
            {"title":"检查资料","cloneFromAgentId":"lead","requiredProviderId":"chosen",
             "requiredModelId":"model-v2","requiredCapabilityIds":["cap-read-file"]}
            """, System.Text.Json.JsonSerializerOptions.Web)!;
        var response = await f.Controller.Launch("ws", request, f.Launcher);
        var receipt = (TaskLaunchDto)((ObjectResult)response.Result!).Value!;
        var owner = await _service.ReadCallerAsync("ws", receipt.AgentId, default);
        Assert.IsNotNull(owner);
        Assert.AreEqual("dev", owner.TemplateId);
        Assert.AreEqual("chosen", owner.PreferredProviderId);
        Assert.AreEqual("model-v2", owner.PreferredModelId);
        Assert.IsNull(owner.MainSessionId);
        Assert.AreNotEqual("lead", receipt.AgentId);
        Assert.AreEqual(receipt.AgentId, receipt.Task.PreferredAgentId);
        Assert.AreEqual("chosen", receipt.Task.RequiredProviderId);
        Assert.AreEqual("model-v2", receipt.Task.RequiredModelId);
        CollectionAssert.AreEqual(new[] { "cap-read-file" }, receipt.Task.RequiredCapabilityIds.ToArray());
        Assert.IsFalse(receipt.Task.AutoDispatchEnabled);
        Assert.AreEqual("model", (await _service.ReadCallerAsync("ws", "lead", default))!.PreferredModelId);
    }

    [TestMethod]
    public async Task Launch_DoesNotGrantMissingCapabilityOrDispatchIncompatibleOwner()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => f.Launcher.LaunchAsync(new()
        {
            WorkspaceId = "ws", Title = "能力不匹配", RequiredCapabilityIds = ["cap-unknown"]
        }, "user", null, default));
        await using var db = _factory.CreateDbContext();
        Assert.IsFalse(await db.TaskDispatchOutbox.AnyAsync());
    }

    [TestMethod]
    public async Task OwnerProfile_OnlyOnDetail_AndUnreadableManifestDoesNotBreakTask()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var receipt = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "检查资料" }, "user", null, default);
        var id = receipt.Task.TaskId;
        async Task<TaskDto> ReadAsync() => (TaskDto)((OkObjectResult)(await f.Controller.Get("ws", id)).Result!).Value!;
        var profile = (await ReadAsync()).OwnerProfile;
        Assert.IsNotNull(profile);
        Assert.AreEqual(receipt.AgentId, profile.AgentId);
        Assert.AreEqual("TaskBound", profile.Lifecycle);
        Assert.AreEqual("通用助手", profile.SourceTemplateName);
        Assert.AreEqual("general-assistant", profile.SourceTemplateId);
        Assert.AreEqual("provider", profile.ProviderId);
        Assert.AreEqual("default", profile.ModelId);
        Assert.IsFalse(profile.IsReclaimed);
        Assert.IsFalse(profile.IsFrozen);
        var page = (TaskPageDto)((OkObjectResult)(await f.Controller.List("ws", null, null, null, null)).Result!).Value!;
        Assert.IsNull(page.Items.Single(t => t.TaskId == id).OwnerProfile);
        Assert.DoesNotContain("ownerProfile", System.Text.Json.JsonSerializer.Serialize(page, System.Text.Json.JsonSerializerOptions.Web));
        Assert.IsNull(await _files.ReadTaskOwnerAsync("ws", _task, profile.AgentId, default));
        Assert.IsNull(await _files.ReadTaskOwnerAsync("elsewhere", id, profile.AgentId, default));
        var root = PuddingDataPaths.FromRoot(_root).AgentInstanceRoot(receipt.AgentId);
        var path = Path.Combine(root, "manifest.json");
        var data = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        var key = data.Single(p => p.Key.Equals("capabilities", StringComparison.OrdinalIgnoreCase)).Key;
        data[key] = null;
        await File.WriteAllTextAsync(path, data.ToJsonString());
        Assert.IsNull((await ReadAsync()).OwnerProfile);
        await File.WriteAllTextAsync(path, "{");
        Assert.IsNull((await ReadAsync()).OwnerProfile);
    }

    [TestMethod]
    public async Task OwnerProfile_CliAndResident_ExposeOnlyDisplayFields()
    {
        var result = await Call(Spawn with
        {
            Workers = [new() { Name = "Plan", RoleTag = "planner", CliDriver = "codex", ModelId = "x" }]
        });
        var id = result.GetProperty("spawned")[0].GetProperty("agent_id").GetString()!;
        var cli = await _files.ReadTaskOwnerAsync("ws", _task, id, default);
        Assert.IsNotNull(cli);
        Assert.AreEqual("codex", cli.SourceTemplateName);
        Assert.AreEqual("x", cli.ModelId);
        Assert.DoesNotContain("local", System.Text.Json.JsonSerializer.Serialize(cli));
        var resident = await _files.ReadTaskOwnerAsync("ws", _task, "lead", default);
        Assert.IsNotNull(resident);
        Assert.AreEqual("Resident", resident.Lifecycle);
        Assert.AreEqual("Developer", resident.SourceTemplateName);
        CollectionAssert.Contains(resident.Capabilities, "读取文件");
        Assert.DoesNotContain("private", System.Text.Json.JsonSerializer.Serialize(resident));
    }

    [TestMethod]
    public async Task Launch_CreatesOneOwnerScopedChatAndBoundDelivery_WithChecklist()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var result = await f.Controller.Launch("ws", new()
        {
            Title = "修复表单", WorkItemKind = "defect", DefectSeverity = "major", WriteScopes = ["src/ui/**"],
            Description = "保存失败", ChecklistItems = [" 保存后可读取 ", "保存后可读取"]
        }, f.Launcher);
        var response = (TaskLaunchDto)((CreatedAtActionResult)result.Result!).Value!;
        Assert.AreEqual("sent", response.DispatchStatus);
        Assert.AreEqual("Assigned", response.Task.Status);
        Assert.AreEqual("defect", response.Task.WorkItemKind);
        Assert.AreEqual("major", response.Task.DefectSeverity);
        Assert.AreEqual("保存失败", response.Task.Description);
        Assert.AreEqual(response.AgentId, response.Task.PreferredAgentId);
        Assert.AreEqual(response.AssignmentId, response.Task.ActiveAssignmentId);
        var id = response.Task.TaskId;
        var owner = (await _service.ReadCallerAsync("ws", response.AgentId, default))!;
        Assert.AreEqual("TaskBound", owner.Lifecycle);
        Assert.AreEqual(id, owner.BoundTaskId);
        Assert.AreEqual("user", owner.Crew!.OwnerId);
        Assert.IsNull(owner.MainSessionId);
        Assert.IsFalse((await _files.ListAgentsAsync("ws")).Any(a => a.AgentId == response.AgentId));
        var key = new ScopedSessionKey("ws", "user", SessionScope.TaskBound, response.AgentId, id);
        Assert.AreEqual(key.TaskSessionId(), response.SessionId);
        Assert.IsTrue(await f.Chats.CanAccessAsync(key, response.SessionId, ChatOperation.Submit));
        Assert.IsFalse(await f.Chats.CanAccessAsync(key with { TaskId = _task }, response.SessionId, ChatOperation.Open));
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual("保存后可读取", (await db.TaskChecklistItems.SingleAsync()).Title);
        Assert.AreEqual(response.AgentId, (await db.TaskAssignmentAttempts.SingleAsync()).AgentId);
        Assert.AreEqual(id, (await db.TaskExecutionBindings.SingleAsync()).TaskId);
        var payload = (await db.TaskDispatchOutbox.SingleAsync()).EnvelopePayload;
        var envelope = TaskDispatchSerialization.Deserialize(payload);
        StringAssert.Contains(envelope.Description!, "复现");
        StringAssert.Contains(envelope.Description!, "保存后可读取");
        CollectionAssert.AreEqual(new[] { TaskEventType.TaskCreated, TaskEventType.TaskReady,
            TaskEventType.TaskReserved, TaskEventType.TaskAssigned },
            await db.TaskEvents.Where(e => e.TaskId == id).OrderBy(e => e.Sequence).Select(e => e.EventType).ToArrayAsync());
    }

    [TestMethod]
    public async Task Launch_WriterConflictDefersOnlyThisDelivery_WithoutBurningRetry()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var task = new LaunchTaskDto { Title = "修复缺陷", WorkItemKind = "defect", WriteScopes = ["src"] };
        var first = Assert.IsInstanceOfType<CreatedAtActionResult>((await f.Controller.Launch("ws", task, f.Launcher)).Result);
        var second = await f.Controller.Launch("ws", task with { WriteScopes = ["src/component"] }, f.Launcher);
        var pending = Assert.IsInstanceOfType<AcceptedAtActionResult>(second.Result);
        var receipt = (TaskLaunchDto)pending.Value!;
        Assert.AreNotEqual(((TaskLaunchDto)first.Value!).SessionId, receipt.SessionId);
        Assert.AreEqual("Reserved", receipt.Task.Status);
        Assert.AreEqual("pending", receipt.DispatchStatus);
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual(0, (await db.TaskDispatchOutbox.SingleAsync(o => o.AssignmentId == receipt.AssignmentId)).AttemptCount);
        Assert.AreEqual(1, await db.TaskExecutionBindings.CountAsync());
        Assert.AreEqual(2 * TaskChecklistRules.DefaultTemplatesFor(task.WorkItemKind).Count, await db.TaskChecklistItems.CountAsync());
    }

    [TestMethod]
    public async Task Launch_LeavesOtherAssignmentsPending_AndCrewScopesClassifySplitAtAssignment()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var module = await new TaskModuleStore(_factory, TimeProvider.System)
            .CreateAsync("ws", "源码", defaultWriteScopes: ["src"]);
        var store = new SqliteWorkspaceTaskStore(_factory);
        var child = await store.CreateTaskAsync(new() { WorkspaceId = "ws", Title = "子卡" });
        child = await store.SetParentTaskIdAsync(child.TaskId, _task, child.Version);
        child = await f.Commands.PatchAsync("ws", child.TaskId, child.Version, null, null, null, null, null,
            null, null, null, null, status: WorkspaceTaskStatus.Ready);
        child = await f.Commands.ApplyCommandAsync("ws", child.TaskId, TaskCommand.Assign, child.Version, await FirstWorker());
        Assert.AreEqual(module.ModuleId, child.ModuleId);
        var launched = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "独立任务" }, "user", null, default);
        Assert.AreEqual("sent", launched.DispatchStatus);
        var pending = await new TaskDispatchOutboxStore(_factory).PeekPendingOutboxAsync(DateTimeOffset.UtcNow);
        Assert.AreEqual(child.ActiveAssignmentId, pending.Single().AssignmentId);
    }

    [TestMethod]
    public async Task Launch_RejectsInvalidInputBeforeCreation_AndUnwindsUnwritableChat()
    {
        var f = await LaunchFixtureAsync(ChatGrant.Read);
        await using var provider = f.Provider;
        await using var db = _factory.CreateDbContext();
        var bad = await f.Controller.Launch("ws", new() { Title = "非法", ChecklistItems = [" "] }, f.Launcher);
        Assert.AreEqual(422, ((ObjectResult)bad.Result!).StatusCode);
        Assert.AreEqual(1, await db.WorkspaceTasks.CountAsync());
        var denied = await f.Controller.Launch("ws", new() { Title = "无权" }, f.Launcher);
        Assert.AreEqual(409, ((ObjectResult)denied.Result!).StatusCode);
        var cancelled = await db.WorkspaceTasks.SingleAsync(t => t.TaskId != _task);
        Assert.AreEqual(WorkspaceTaskStatus.Cancelled, cancelled.Status);
        Assert.IsFalse(await db.TaskDispatchOutbox.AnyAsync());
        Assert.IsFalse(await db.TaskAssignmentAttempts.AnyAsync());
        Assert.IsNotNull((await _service.ListAsync("ws", cancelled.TaskId, true, default)).Single().ReclaimedAtUtc);
    }

    [TestMethod]
    public async Task Launch_TerminalReconciliationFreezesOwnerAndPreservesHistoryOnly()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var receipt = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "结单" }, "user", null, default);
        var id = receipt.Task.TaskId;
        var key = new ScopedSessionKey("ws", "user", SessionScope.TaskBound, receipt.AgentId, id);
        var worker = new TaskCrewReclaimer(_factory, _service, NullLogger<TaskCrewReclaimer>.Instance, _commits);
        using (worker)
        {
            await worker.ProcessOnceAsync(default);
            Assert.IsTrue(await f.Chats.CanAccessAsync(key, receipt.SessionId, ChatOperation.Submit));
            var stopped = await f.Commands.StopAsync("ws", id, receipt.Task.Version, "user", default);
            await f.Commands.ApplyCommandAsync("ws", id, TaskCommand.Close, stopped.Version,
                updatedBy: "user", reason: "已确认");
            await worker.ProcessOnceAsync(default);
            await worker.ProcessOnceAsync(default);
        }
        var owner = (await _service.ReadCallerAsync("ws", receipt.AgentId, default))!;
        Assert.IsTrue(owner.IsFrozen);
        Assert.IsNotNull(owner.ReclaimedAtUtc);
        var detail = (TaskDto)((OkObjectResult)(await f.Controller.Get("ws", id)).Result!).Value!;
        Assert.IsTrue(detail.OwnerProfile?.IsReclaimed);
        Assert.IsTrue(detail.OwnerProfile.IsFrozen);
        Assert.AreEqual(receipt.AgentId, detail.OwnerProfile.AgentId);
        Assert.IsFalse(owner.IsEnabled);
        Assert.IsTrue((await f.Chats.EnsureSessionAsync(key, receipt.SessionId))!.ReadOnly);
        Assert.IsTrue(await f.Chats.CanAccessAsync(key, receipt.SessionId, ChatOperation.History));
        Assert.IsFalse(await f.Chats.CanAccessAsync(key, receipt.SessionId, ChatOperation.Submit));
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual(1, await db.EventOutbox.CountAsync(e => e.Kind == "agent.reclaimed"));
    }
}
