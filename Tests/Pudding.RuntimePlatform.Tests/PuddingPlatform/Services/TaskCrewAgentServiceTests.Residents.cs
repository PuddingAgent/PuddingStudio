using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.MessageFabric;
using PuddingRuntime.Services.AgentTools;
using PuddingRuntime.Services.Tools;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskCrewAgentServiceTests
{
    private static readonly ManageAgentsArgs ListResidents = new() { Action = "list_resident" };
    private static readonly ManageAgentsArgs CreateResident = new()
    {
        Action = "create_resident", OperationId = "add", DisplayName = "Reviewer",
        Description = "Check", ProviderId = "p1", ModelId = "m1", TemplateId = "dev"
    };

    private static ISessionRepository ResidentSessions()
    {
        var records = new ConcurrentDictionary<string, SessionRecord>();
        var sessions = new Mock<ISessionRepository>(MockBehavior.Strict);
        sessions.Setup(s => s.EnsureMainAsync("ws", "agent", It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string ws, string kind, string id, string template, string owner, string? title, CancellationToken _) =>
                records.GetOrAdd(id, _ => new SessionRecord
                {
                    SessionId = Guid.NewGuid().ToString("N"), WorkspaceId = ws, ChannelId = "admin",
                    AgentTemplateId = template, OwnerUserId = owner, SessionRole = SessionRole.Main,
                    PrincipalKind = kind, PrincipalId = id, AgentInstanceId = id, Title = title
                }));
        sessions.Setup(s => s.FindMainAsync("ws", "agent", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string id, CancellationToken _) => records.GetValueOrDefault(id));
        sessions.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => records.Values.SingleOrDefault(s => s.SessionId == id));
        return sessions.Object;
    }

    // Keep the real file writer, session resolver, message router and SQLite stores.
    private ServiceProvider WithMemoryLibrary(ISessionRepository? sessions = null, IAgentMainSessionBinder? binder = null)
    {
        var paths = PuddingDataPaths.FromRoot(_root);
        var services = new ServiceCollection().AddSingleton(Mock.Of<IMemoryLibraryAdminService>())
            .AddSingleton(sessions ?? ResidentSessions())
            .AddSingleton<IAgentMainSessionBinder>(_ => binder ?? _files)
            .AddSingleton(sp => new AgentMainSessionResolver(sp.GetRequiredService<ISessionRepository>(), _files,
                new SessionRedirectStore(paths), NullLogger<AgentMainSessionResolver>.Instance))
            .AddScoped(_ => _factory.CreateDbContext())
            .AddScoped<IMessageSystem>(sp => new MessageSystem(new MessageRouter(),
                new MessageFabricStore(sp.GetRequiredService<PlatformDbContext>()), Mock.Of<IInternalEventBus>(),
                new WorkspaceRoomParticipantProvider(_files))).BuildServiceProvider(validateScopes: true);
        var templates = new AgentTemplateFileService(paths, _avatar.Catalog, NullLogger<AgentTemplateFileService>.Instance);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        _files = new(paths, templates, _avatar.Catalog, scopes, NullLogger<WorkspaceAgentFileService>.Instance,
            cliInstallations: new Installations());
        _service = new(_files, scopes, _factory, _controls, _trees, NullLogger<TaskCrewAgentService>.Instance);
        _executor = new(_service);
        return services;
    }

    private async Task SeedResident(AgentInstanceManifest agent)
    {
        var paths = PuddingDataPaths.FromRoot(_root);
        await AtomicFileWriter.WriteJsonAsync(paths.WorkspaceAgentRefFile(agent.WorkspaceId, agent.AgentInstanceId),
            new WorkspaceAgentRef { AgentInstanceId = agent.AgentInstanceId, WorkspaceId = agent.WorkspaceId, IsEnabled = true },
            JsonSerializerOptions.Web);
        await AtomicFileWriter.WriteJsonAsync(Path.Combine(paths.AgentInstanceRoot(agent.AgentInstanceId), "manifest.json"),
            agent, JsonSerializerOptions.Web);
    }

    private async Task<JsonElement> Listed(string id) =>
        (await Call(ListResidents)).GetProperty("agents").EnumerateArray().Single(a => a.GetProperty("agent_id").GetString() == id);

    [TestMethod]
    public async Task ResidentCreateBindsMainAndQueuesDirectMessageWithoutOpeningChat()
    {
        using var services = WithMemoryLibrary();
        var created = (await Call(CreateResident with { TemplateId = null })).GetProperty("agent");
        var id = created.GetProperty("agent_id").GetString()!;
        var saved = (await _service.ReadCallerAsync("ws", id, default))!;
        Assert.IsFalse(string.IsNullOrWhiteSpace(saved.MainSessionId), "Missing main session in resident manifest");
        var main = await services.GetRequiredService<ISessionRepository>().GetAsync(saved.MainSessionId!);
        Assert.IsNotNull(main);
        Assert.AreEqual(id, main.AgentInstanceId);
        Assert.AreEqual("user", main.OwnerUserId);
        Assert.AreEqual("general-assistant", main.AgentTemplateId);
        Assert.AreEqual(saved.TemplateId, main.AgentTemplateId);
        Assert.AreEqual(created.GetProperty("revision").GetString(), (await Listed(id)).GetProperty("revision").GetString());
        var roster = await new WorkspaceAgentRosterProvider(_files).ListAgentsAsync("ws", "default", true, false, default);
        Assert.IsTrue(roster.Single(a => a.AgentId == id).CanReceiveMessages);

        var result = await new SendMessageTool(services.GetRequiredService<IServiceScopeFactory>()).ExecuteAsync(new()
        {
            ToolCallId = "send", ArgumentsJson = JsonSerializer.Serialize(new { to = $"agent:{id}", intent = "inform", content = "hello" }),
            Context = new() { WorkspaceId = "ws", AgentInstanceId = "lead", SessionId = "private" }
        });
        Assert.IsTrue(result.Success, result.Error);
        await using var db = await _factory.CreateDbContextAsync();
        var delivery = await db.MessageDeliveries.SingleAsync();
        Assert.AreEqual(id, delivery.TargetId);
        Assert.AreEqual(MessageDeliveryStatuses.Queued, delivery.Status);
        Assert.AreEqual(MessageDeliveryHandlingModes.Notify, delivery.HandlingMode);
    }

    [TestMethod]
    public async Task ResidentReplayRepairsMissingBindingAndLeavesValidMainUntouched()
    {
        using var services = WithMemoryLibrary();
        var id = (await Call(CreateResident)).GetProperty("agent").GetProperty("agent_id").GetString()!;
        var saved = (await _service.ReadCallerAsync("ws", id, default))!;
        Assert.IsNotNull(saved.MainSessionId);
        await SeedResident(saved with { MainSessionId = null });
        var replay = await Call(CreateResident);
        Assert.IsTrue(replay.GetProperty("idempotent_replay").GetBoolean());
        Assert.AreEqual(saved.MainSessionId, (await _service.ReadCallerAsync("ws", id, default))!.MainSessionId);
        var revision = replay.GetProperty("agent").GetProperty("revision").GetString();
        var sessions = services.GetRequiredService<ISessionRepository>();
        using var readOnly = WithMemoryLibrary(sessions, new Mock<IAgentMainSessionBinder>(MockBehavior.Strict).Object);
        var again = (await Call(CreateResident)).GetProperty("agent");
        Assert.AreEqual(revision, again.GetProperty("revision").GetString());
        Mock.Get(sessions).Verify(s => s.EnsureMainAsync(
            "ws", "agent", id, "dev", "user", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        await Call(new() { Action = "set_resident_state", TargetAgentId = id, State = "pause" });
        await Reject(CreateResident, CrewError.OperationConflict);
        Assert.IsFalse((await Listed(id)).GetProperty("is_enabled").GetBoolean());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ResidentBindingFailureReportsIdAndRetryCompletesSameAgent(bool failWrite)
    {
        var sessions = ResidentSessions();
        var broken = new Mock<ISessionRepository>();
        broken.Setup(s => s.EnsureMainAsync("ws", "agent", It.IsAny<string>(), "dev", It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("private detail"));
        var writer = new Mock<IAgentMainSessionBinder>();
        writer.Setup(b => b.SetAgentMainSessionAsync("ws", It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("private detail"));
        using var failed = WithMemoryLibrary(failWrite ? sessions : broken.Object, failWrite ? writer.Object : null);
        var request = Heartbeat("create", CreateResident);
        var result = await new ManageAgentsTool(_service).ExecuteAsync(request);
        Assert.IsFalse(result.Success, "Binding failure must fail create_resident");
        Assert.DoesNotContain("private detail", result.Error!);
        var error = JsonSerializer.Deserialize<JsonElement>(result.Error!).GetProperty("error");
        Assert.AreEqual("MainSessionBindingFailed", error.GetProperty("code").GetString());
        var id = error.GetProperty("agent_id").GetString()!;
        Assert.IsNull((await _service.ReadCallerAsync("ws", id, default))!.MainSessionId);
        var original = await sessions.FindMainAsync("ws", "agent", id);
        Assert.AreEqual(failWrite, original is not null);

        using var restored = WithMemoryLibrary(sessions);
        var retry = await new ManageAgentsTool(_service).ExecuteAsync(request);
        Assert.IsTrue(retry.Success, retry.Error);
        var replay = JsonSerializer.Deserialize<JsonElement>(retry.Output!);
        Assert.IsTrue(replay.GetProperty("idempotent_replay").GetBoolean());
        Assert.AreEqual(id, replay.GetProperty("agent").GetProperty("agent_id").GetString());
        var bound = (await _service.ReadCallerAsync("ws", id, default))!.MainSessionId;
        Assert.IsNotNull(bound);
        if (original != null) Assert.AreEqual(original.SessionId, bound);
        Assert.AreEqual(2, (await Call(ListResidents)).GetProperty("agents").GetArrayLength());
    }

    [TestMethod]
    public async Task ResidentCreateReplaysWithoutDuplicatingOrGranting()
    {
        using var services = WithMemoryLibrary();
        var first = await Call(CreateResident);
        Assert.IsFalse(first.GetProperty("idempotent_replay").GetBoolean());
        var agent = first.GetProperty("agent");
        Assert.AreEqual("Reviewer", agent.GetProperty("display_name").GetString());
        Assert.AreEqual("Check", agent.GetProperty("description").GetString());
        Assert.AreEqual("p1", agent.GetProperty("provider_id").GetString());
        Assert.AreEqual("m1", agent.GetProperty("model_id").GetString());
        Assert.AreEqual("dev", agent.GetProperty("template_id").GetString());
        Assert.IsFalse(agent.GetProperty("allow_manage").GetBoolean());
        _executor = new(_service);
        var replay = await Call(CreateResident);
        Assert.IsTrue(replay.GetProperty("idempotent_replay").GetBoolean());
        Assert.AreEqual(agent.GetProperty("agent_id").GetString(), replay.GetProperty("agent").GetProperty("agent_id").GetString());
        await Reject(CreateResident with { ModelId = "changed" }, CrewError.OperationConflict);
        Assert.AreEqual(2, (await Call(ListResidents)).GetProperty("agents").GetArrayLength());
    }

    [TestMethod]
    public async Task ResidentIdempotencyIsScopedToCallerAndSurvivesParallelRequests()
    {
        using var services = WithMemoryLibrary();
        async Task<string?> Attempt()
        {
            try { return (await Call(CreateResident)).GetProperty("agent").GetProperty("agent_id").GetString(); }
            catch (CrewException ex) when (ex.Code == CrewError.OperationConflict) { return null; }
        }
        var ids = await Task.WhenAll(Attempt(), Attempt());
        var id = ids.Where(i => i != null).Distinct().Single();
        Assert.AreEqual(id, (await Call(CreateResident)).GetProperty("agent").GetProperty("agent_id").GetString());
        await Call(new() { Action = "update_resident", TargetAgentId = id, AllowManage = true });
        var other = await Call(CreateResident, id!);
        Assert.IsFalse(other.GetProperty("idempotent_replay").GetBoolean());
        Assert.AreNotEqual(id, other.GetProperty("agent").GetProperty("agent_id").GetString());
        Assert.AreEqual(3, (await Call(ListResidents)).GetProperty("agents").GetArrayLength());
    }

    [TestMethod]
    public async Task ResidentPatchTogglesOnlyAgentAdministrationAndPreservesBoardAccess()
    {
        await SeedResident(new()
        {
            AgentInstanceId = "other", WorkspaceId = "ws", SystemPrompt = "private prompt", ChannelIds = ["channel"],
            Capabilities = new() { AllowedToolIds = ["cap-read-file"], AllowTools = true }
        });
        var edit = new ManageAgentsArgs
        {
            Action = "update_resident", TargetAgentId = "other", DisplayName = "Reviewer", Description = "Check",
            ProviderId = "p2", ModelId = "m2", AllowManage = true
        };
        var result = await Call(edit);
        Assert.IsTrue(result.GetProperty("allow_manage").GetBoolean());
        Assert.AreEqual("Reviewer", result.GetProperty("display_name").GetString());
        Assert.AreEqual("Check", result.GetProperty("description").GetString());
        Assert.AreEqual("p2", result.GetProperty("provider_id").GetString());
        Assert.AreEqual("m2", result.GetProperty("model_id").GetString());
        Assert.IsTrue(await ((IAgentManagementGrantChecker)_service).HasGrantAsync("ws", "other", IAgentManagementGrantChecker.Tasks, default));
        await Call(ListResidents, "other");
        var revoke = new ManageAgentsArgs { Action = "update_resident", TargetAgentId = "other", AllowManage = false };
        Assert.IsFalse((await Call(revoke)).GetProperty("allow_manage").GetBoolean());
        Assert.IsTrue(await ((IAgentManagementGrantChecker)_service).HasGrantAsync("ws", "other", IAgentManagementGrantChecker.Tasks, default));
        await Reject(ListResidents, CrewError.Forbidden, "other");
        var saved = (await _service.ReadCallerAsync("ws", "other", default))!;
        CollectionAssert.AreEqual(new[] { "cap-read-file" }, saved.Capabilities.AllowedToolIds);
        Assert.AreEqual("private prompt", saved.SystemPrompt);
        CollectionAssert.AreEqual(new[] { "channel" }, saved.ChannelIds);
    }

    [TestMethod]
    public async Task ResidentPauseResumeAndRevisionFencedArchive()
    {
        using var services = WithMemoryLibrary();
        var id = (await Call(CreateResident)).GetProperty("agent").GetProperty("agent_id").GetString()!;
        var state = new ManageAgentsArgs { Action = "set_resident_state", TargetAgentId = id, State = "pause" };
        await Call(state);
        Assert.IsFalse((await Listed(id)).GetProperty("is_enabled").GetBoolean());
        await Call(state with { State = "resume" });
        var current = await Listed(id);
        Assert.IsTrue(current.GetProperty("is_enabled").GetBoolean());
        var archive = new ManageAgentsArgs { Action = "archive_resident", TargetAgentId = id };
        await Reject(archive with { ExpectedRevision = 0 }, CrewError.OperationConflict);
        var revision = current.GetProperty("revision").GetString();
        var request = JsonSerializer.Deserialize<ManageAgentsArgs>(
            $$"""{"action":"archive_resident","target_agent_id":"{{id}}","expected_revision":"{{revision}}"}""",
            ManageAgentsActionExecutor.Wire)!;
        var archived = await Call(request);
        Assert.IsTrue(archived.GetProperty("is_frozen").GetBoolean());
        Assert.IsFalse(archived.GetProperty("is_enabled").GetBoolean());
        await Reject(state with { State = "resume" }, CrewError.Forbidden);
        Assert.AreEqual(1, (await Call(ListResidents)).GetProperty("agents").GetArrayLength());
        await SeedResident(new() { WorkspaceId = "ws", AgentInstanceId = "another" });
        Assert.IsTrue((await Call(archive with { TargetAgentId = "another" })).GetProperty("is_frozen").GetBoolean());
    }

    [TestMethod]
    public async Task ResidentWritesRejectSelfForeignCrewAndDrainingTargets()
    {
        var worker = await FirstWorker();
        await SeedResident(new() { WorkspaceId = "outside", AgentInstanceId = "foreign" });
        // A reference forged in the current workspace must not authorize a foreign manifest.
        await AtomicFileWriter.WriteJsonAsync(PuddingDataPaths.FromRoot(_root).WorkspaceAgentRefFile("ws", "foreign"),
            new WorkspaceAgentRef { AgentInstanceId = "foreign", WorkspaceId = "ws", IsEnabled = true }, JsonSerializerOptions.Web);
        await SeedResident(new() { WorkspaceId = "ws", AgentInstanceId = "busy" });
        await SeedResident(new() { WorkspaceId = "ws", AgentInstanceId = "user" });
        Assert.IsTrue(_files.TryDrainCrew("busy"));
        try
        {
            foreach (var id in new[] { "lead", "user", "foreign", "busy", worker })
            {
                await Reject(new() { Action = "update_resident", TargetAgentId = id, DisplayName = "x" }, CrewError.Forbidden);
                await Reject(new() { Action = "set_resident_state", TargetAgentId = id, State = "pause" }, CrewError.Forbidden);
                await Reject(new() { Action = "archive_resident", TargetAgentId = id }, CrewError.Forbidden);
            }
            await Reject(new() { Action = "update_resident", TargetAgentId = worker, AllowManage = true }, CrewError.Forbidden);
            await Reject(ListResidents, CrewError.Forbidden, worker);
            var list = (await Call(ListResidents)).GetRawText();
            Assert.DoesNotContain(worker, list);
            Assert.DoesNotContain("foreign", list);
        }
        finally { _files.EndDrainCrew("busy"); }
    }

    [TestMethod]
    public async Task ResidentViewRedactsSensitiveTextAndEnforcesCliOwnership()
    {
        await SeedResident(new()
        {
            WorkspaceId = "ws", AgentInstanceId = "cli", CliBinding = new("local", "user"),
            DisplayName = "apiKey=example", Description = "token=example", CliModelId = "m",
            SystemPrompt = "private", ChannelIds = ["private"], MainSessionId = "private"
        });
        await SeedResident(new() { WorkspaceId = "ws", AgentInstanceId = "old", ReclaimedAtUtc = DateTimeOffset.UtcNow });
        await SeedResident(new() { WorkspaceId = "ws", AgentInstanceId = "path", Description = @"C:\private\cli.exe" });
        var list = await Call(ListResidents);
        foreach (var secret in new[] { "private", "local", "example", "apiKey", "token", "old", "cli_binding", "channel_ids" })
            Assert.DoesNotContain(secret, list.GetRawText());
        var cli = await Listed("cli");
        Assert.IsTrue(cli.GetProperty("is_cli").GetBoolean());
        Assert.AreEqual("codex", cli.GetProperty("provider_id").GetString());
        Assert.AreEqual("cli", cli.GetProperty("display_name").GetString());
        var edit = new ManageAgentsArgs { Action = "update_resident", TargetAgentId = "cli", ModelId = "cli-model" };
        await Reject(edit with { ProviderId = "wrong" }, CrewError.InvalidRequest);
        var updated = await Call(edit);
        Assert.AreEqual("cli-model", updated.GetProperty("model_id").GetString());
        foreach (var args in new[] { edit, new ManageAgentsArgs { Action = "archive_resident", TargetAgentId = "cli" } })
            Assert.AreEqual(CrewError.Forbidden, (await Assert.ThrowsExactlyAsync<CrewException>(
                () => _executor.ExecuteAsync(args, "ws", "lead", default, "wrong-user"))).Code);
    }

    [TestMethod]
    public async Task ResidentApiToolBindsSnakeCaseAndRejectsSensitiveOrInvalidProfiles()
    {
        using var services = WithMemoryLibrary();
        var result = await new ManageAgentsTool(_service).ExecuteAsync(new()
        {
            ToolCallId = "call",
            ArgumentsJson = """{"action":"create_resident","display_name":"Helper","operation_id":"new","template_id":"dev","provider_id":"api","model_id":"m"}""",
            Context = new() { WorkspaceId = "ws", AgentInstanceId = "lead", SessionId = "s", PermissionEvidence = new("call", "allowed") }
        });
        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("Helper", JsonSerializer.Deserialize<JsonElement>(result.Output!).GetProperty("agent").GetProperty("display_name").GetString());
        await Reject(CreateResident with { Description = "token=value" }, CrewError.InvalidRequest);
        await Reject(CreateResident with { TemplateId = "../dev" }, CrewError.InvalidRequest);
        await Reject(CreateResident with { TemplateId = "missing" }, CrewError.InvalidRequest);
        await Call(CreateResident);
    }
}
