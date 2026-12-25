using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Agents;
using PuddingRuntime.Services.AgentTools;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskCrewAgentServiceTests
{
    private static readonly ManageAgentsArgs ListResidents = new() { Action = "list_resident" };
    private static readonly ManageAgentsArgs CreateResident = new()
    {
        Action = "create_resident", OperationId = "add", DisplayName = "Reviewer",
        Description = "Check", ProviderId = "p1", ModelId = "m1", TemplateId = "dev"
    };

    // Resident creation also provisions a memory library. Keep the real templates, manifests and SQLite ledger.
    private ServiceProvider WithMemoryLibrary()
    {
        var services = new ServiceCollection().AddSingleton(Mock.Of<IMemoryLibraryAdminService>()).BuildServiceProvider();
        var paths = PuddingDataPaths.FromRoot(_root);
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
    public async Task ResidentPatchTogglesBothGrantsAndPreservesUnrelatedSettings()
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
