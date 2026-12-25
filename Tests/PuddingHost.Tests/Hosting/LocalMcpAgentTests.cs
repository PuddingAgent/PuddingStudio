using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PuddingCode.Runtime;
using PuddingHost.Hosting;
using PuddingMcpHub;
using PuddingMcpServer.Contracts;
using PuddingMemoryEngine.Data;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;

namespace PuddingHost.Tests.Hosting;

[Collection("Pudding application host composition")]
public sealed class LocalMcpAgentTests : IAsyncLifetime
{
    private const string Ws = "test-ws", Owner = "test-owner";
    private const string TaskId = "1234567890abcdef1234567890abcdef";
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly HttpClient client = new();
    private Microsoft.AspNetCore.Builder.WebApplication app = null!;
    private AsyncServiceScope scope;
    private IHostedService listener = null!;
    private PlatformDbContext db = null!;
    private BindingIssue binding = null!;
    private int sequence;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(root, "config"));
        await File.WriteAllTextAsync(Path.Combine(root, "config", "system.json"),
            """{"Pudding":{"LocalMcp":{"Port":0}}}""");
        var builder = PuddingApplicationHost.CreateBuilder([], new PuddingHostOptions
        {
            Mode = PuddingHostMode.Console, DataRoot = root, Urls = ["http://127.0.0.1:0"]
        });
        builder.Services.AddSingleton<IWorkspaceCliInstallations>(new LocalTools());
        app = PuddingApplicationHost.Build(builder);
        scope = app.Services.CreateAsyncScope();
        db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        await db.Database.EnsureCreatedAsync();
        await using var memory = await app.Services.GetRequiredService<IDbContextFactory<MemoryLibraryDbContext>>().CreateDbContextAsync();
        await memory.Database.EnsureCreatedAsync();
        db.Teams.Add(new() { Id = 73, Name = "test", TeamId = "test" });
        db.AppUsers.Add(new() { UserId = Owner, UserType = UserType.Admin });
        db.Workspaces.Add(new() { WorkspaceId = Ws, Name = "Test", Slug = "test", TeamEntityId = 73 });
        db.WorkspaceTasks.Add(new() { WorkspaceId = Ws, TaskId = TaskId, Title = "test" });
        db.WorkspaceTasks.Add(new() { WorkspaceId = "other", TaskId = new string('a', 32), Title = "foreign" });
        await db.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<AgentTemplateFileService>().CreateTemplateAsync(
            new("general-assistant", "Developer", null, "Service", "private-template-prompt", null,
                "provider", "default", 8192, null, ["cap-manage-tasks"], [], true, 1));
        var address = app.Services.GetRequiredService<ILocalHubAddress>();
        listener = Assert.IsAssignableFrom<IHostedService>(address);
        await listener.StartAsync(default);
        client.BaseAddress = address.BaseAddress;
        binding = app.Services.GetRequiredService<ExternalAgentBindingStore>()
            .Create(Ws, Owner, new(AllowedHubPermissions: [McpPermissionGroups.AgentManage]));
        client.DefaultRequestHeaders.Authorization = new("Bearer", binding.TokenOnce);
        using var init = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "initialize" });
        client.DefaultRequestHeaders.Add("Mcp-Session-Id", init.Headers.GetValues("Mcp-Session-Id").Single());
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        if (listener != null) await listener.StopAsync(default);
        await scope.DisposeAsync();
        if (app != null) await app.DisposeAsync();
        Serilog.Log.CloseAndFlush();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
    }

    private async Task<JsonElement> Call(string name, object arguments, string? error = null)
    {
        using var response = await client.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0", id = Interlocked.Increment(ref sequence) + 1, method = "tools/call",
            @params = new { name = "hub_agent_" + name, arguments }
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(binding.TokenOnce, body);
        Assert.DoesNotContain("private-template-prompt", body);
        Assert.DoesNotContain("installation-private", body);
        var rpc = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.True(rpc.TryGetProperty("result", out var result), body);
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.True(result.GetProperty("isError").GetBoolean() == (error != null), name + " " + text);
        if (error == null) return JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal(error, text);
        return default;
    }

    [Fact]
    public async Task Resident_ProfileGrantStateAndReplay_AreIndependentOfTaskPermissions()
    {
        var input = new { displayName = "lead", operationId = "new", allowManage = true };
        var lead = await Call("create", input);
        var targetAgentId = lead.GetProperty("agentId").GetString()!;
        Assert.True(lead.GetProperty("allowManage").GetBoolean());
        Assert.Equal(targetAgentId, (await Call("create", input)).GetProperty("agentId").GetString());
        await Call("create", input with { displayName = "duplicate" }, "OperationConflict");
        Assert.Single((await Call("list", new { })).EnumerateArray());
        var edit = new { targetAgentId, displayName = "pilot", description = "review", modelId = "m2",
            providerId = "p2", allowManage = false, operationId = "edit" };
        var updated = await Call("update", edit);
        Assert.False(updated.GetProperty("allowManage").GetBoolean());
        Assert.Equal("p2", updated.GetProperty("providerId").GetString());
        Assert.Equal("m2", updated.GetProperty("modelId").GetString());
        await Call("update", edit with { modelId = "other" }, "OperationConflict");
        await Call("reclaim", new { targetAgentId, operationId = "edit" }, "OperationConflict");
        await Call("reclaim", new { targetAgentId, operationId = "no" }, "Forbidden");
        await States(targetAgentId);
        var cli = await Call("create", new { displayName = "cli", type = "cli", providerId = "codex", operationId = "cli" });
        Assert.Equal("codex", cli.GetProperty("providerId").GetString());
        var audit = await db.RuntimeActivities.Where(a => a.Component == "studio.hub").ToListAsync();
        Assert.Contains(audit, a => a.Operation == "hub_agent_update" && a.Summary!.Contains(targetAgentId));
        Assert.DoesNotContain("review", JsonSerializer.Serialize(audit));
        Assert.DoesNotContain(binding.TokenOnce, JsonSerializer.Serialize(audit));
    }

    private async Task States(string targetAgentId)
    {
        var pause = new { targetAgentId, state = "pause", reason = "maintenance", operationId = "pause" };
        Assert.Equal("paused", (await Call("set_state", pause)).GetProperty("status").GetString());
        Assert.Equal("frozen", (await Call("set_state", pause with { state = "freeze", operationId = "f" })).GetProperty("status").GetString());
        Assert.True((await Call("set_state", pause with { state = "resume", operationId = "r" })).GetProperty("isFrozen").GetBoolean());
        Assert.Equal("active", (await Call("set_state", pause with { state = "unfreeze", operationId = "uf" })).GetProperty("status").GetString());
        Assert.True((await Call("set_state", pause)).GetProperty("isEnabled").GetBoolean());
    }

    [Fact]
    public async Task TaskTeam_ApiAndCli_AreScopedAndReclaimIsTerminal()
    {
        var input = new { taskId = TaskId, displayName = "worker", providerId = "api1", modelId = "m1",
            description = "test", operationId = "spawn" };
        var worker = await Call("create", input);
        Assert.Equal("api1", worker.GetProperty("providerId").GetString());
        Assert.Equal("test", worker.GetProperty("description").GetString());
        Assert.Equal("TaskBound", worker.GetProperty("lifecycle").GetString());
        var targetAgentId = worker.GetProperty("agentId").GetString()!;
        await States(targetAgentId);
        await Call("update", new { targetAgentId, allowManage = true, operationId = "grant" }, "Forbidden");
        var cli = await Call("create", new { taskId = TaskId, type = "cli", providerId = "codex",
            displayName = "builder", operationId = "cli" });
        var updated = await Call("update", new { targetAgentId = cli.GetProperty("agentId").GetString(),
            modelId = "cli-model", operationId = "cli-edit" });
        Assert.Equal("cli-model", updated.GetProperty("modelId").GetString());
        Assert.Equal("cli", updated.GetProperty("type").GetString());
        var reclaim = new { targetAgentId, operationId = "stop" };
        var saved = await Call("reclaim", reclaim);
        Assert.Equal("reclaimed", saved.GetProperty("status").GetString());
        Assert.Equal(saved.GetProperty("reclaimedAtUtc").GetString(),
            (await Call("reclaim", reclaim)).GetProperty("reclaimedAtUtc").GetString());
        await Call("set_state", new { targetAgentId, state = "resume", reason = "retry", operationId = "revive" }, "Forbidden");
        var list = await Call("list", new { taskId = TaskId });
        Assert.Equal(2, list.GetArrayLength());
        Assert.Contains(list.EnumerateArray(), a => a.GetProperty("status").GetString() == "reclaimed");
        Assert.Equal(1, await db.EventOutbox.CountAsync(e => e.Kind == "agent.reclaimed"));
    }

    [Fact]
    public async Task WorkspaceManagerCannotDelegateAdminGrantsAndFrozenWorkspaceBlocksReplay()
    {
        (await db.AppUsers.SingleAsync(u => u.UserId == Owner)).UserType = UserType.SimpleUser;
        var ws = await db.Workspaces.SingleAsync(w => w.WorkspaceId == Ws);
        db.WorkspaceMembers.Add(new() { Workspace = ws, User = await db.AppUsers.SingleAsync(u => u.UserId == Owner),
            AccessLevel = WorkspaceAccessPolicy.Manage });
        await db.SaveChangesAsync();
        var input = new { displayName = "new", operationId = "resident" };
        var resident = await Call("create", input);
        Assert.False(resident.GetProperty("allowManage").GetBoolean());
        var targetAgentId = resident.GetProperty("agentId").GetString();
        await Call("create", new { displayName = "admin", allowManage = true, operationId = "grant" }, "Forbidden");
        await Call("update", new { targetAgentId, allowManage = true, operationId = "grant" }, "Forbidden");
        ws.IsFrozen = true;
        await db.SaveChangesAsync();
        await Call("create", input, "Forbidden");
        await Call("list", new { }, "Forbidden");
    }

    [Fact]
    public async Task ExistingCredentialsAreOmittedAndTaskListIncludesOnlyItsResidentOwner()
    {
        var files = app.Services.GetRequiredService<WorkspaceAgentFileService>();
        var lead = await files.CreateAgentAsync(Ws, new("owner", "Bearer private-value", null,
            null, null, null, null, null, "sk-not-a-real-model"));
        await Call("create", new { displayName = "unrelated", operationId = "other" });
        (await db.WorkspaceTasks.SingleAsync(t => t.WorkspaceId == Ws)).PreferredAgentId = lead.AgentId;
        await db.SaveChangesAsync();
        var item = Assert.Single((await Call("list", new { taskId = TaskId })).EnumerateArray());
        Assert.Equal(lead.AgentId, item.GetProperty("agentId").GetString());
        Assert.Null(item.GetProperty("description").GetString());
        Assert.Null(item.GetProperty("modelId").GetString());
    }

    [Fact]
    public async Task ForeignAgentTaskAndUngrantableCliAreRejected()
    {
        var outside = await app.Services.GetRequiredService<WorkspaceAgentFileService>().CreateAgentAsync("other",
            new("private", null, null, null, null, null, null, null, null));
        await Call("update", new { targetAgentId = outside.AgentId, displayName = "edit", operationId = "op" }, "Forbidden");
        await Call("list", new { taskId = new string('a', 32) }, "TaskNotFound");
        await Call("create", new { taskId = new string('a', 32), displayName = "foreign", operationId = "op" }, "TaskNotFound");
        await Call("create", new { type = "cli", providerId = "unknown", displayName = "cli", operationId = "op" }, "Forbidden");
        await Call("create", new { taskId = TaskId, displayName = "bad", allowManage = true, operationId = "op" }, "Forbidden");
        Assert.Empty((await Call("list", new { })).EnumerateArray());
        app.Services.GetRequiredService<ExternalAgentBindingStore>().Update(Ws, Owner, binding.Binding.AgentId, new(AllowedHubPermissions: []));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/local-hub/v1/tools/hub_agent_create", new { })).StatusCode);
    }

    private sealed class LocalTools : IWorkspaceCliInstallations
    {
        public IReadOnlyList<CliInstallationOption> List(string ws, string actor) =>
            ws == Ws && actor == Owner ? [new("installation-private", "Local", "codex", [])] : [];
        public void Require(string ws, string actor, string id) => Assert.Equal(id, Assert.Single(List(ws, actor)).InstallationId);
        public Task<IReadOnlyDictionary<string, string>> ListModelsAsync(string w, string a, string id, CancellationToken ct, bool refresh = false) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string>> ListModelsForSourceAsync(string w, string a, bool e, string? id, string? driver, CancellationToken ct, bool refresh = false) => throw new NotSupportedException();
        public Task<IReadOnlyList<CliToolOption>> DiscoverAsync(string w, string a, bool e, CancellationToken ct) => throw new NotSupportedException();
        public (string, Action?) EnableLocal(string w, string a, string driver) => throw new NotSupportedException();
    }
}
