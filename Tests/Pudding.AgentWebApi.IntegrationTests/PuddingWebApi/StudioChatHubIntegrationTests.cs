using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingHost.Services;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;

namespace PuddingWebApiTests;

[TestClass, DoNotParallelize]
[TestCategory("Component.PuddingWebApi")]
public sealed class StudioChatHubIntegrationTests
{
    [TestMethod]
    public async Task MainChatModelIsScopedToTheAgentAndCanReturnToTheToolDefault()
    {
        using var factory = new CustomWebApplicationFactory();
        factory.RegisterWorkspaceTestAdmin();
        using var client = factory.CreateClient();
        JwtHelper.SetBearerToken(client);
        var paths = factory.Services.GetRequiredService<PuddingDataPaths>();
        File.WriteAllText(paths.SystemConfigFile("studio-cli.json"), JsonSerializer.Serialize(new[] {
            new StudioCliInstallation("default", null, "admin", "dsh", InstallationId: "desk") }, JsonSerializerOptions.Web));
        const string agents = "/api/workspaces/default/agents";
        async Task<string> Create(string name, string? installation)
        {
            var response = await client.PostAsJsonAsync(agents, new { name, cliInstallationId = installation,
                preferredProviderId = "provider", preferredModelId = "api-original", isEnabled = true });
            response.EnsureSuccessStatusCode();
            return agents + "/" + (await response.Content.ReadFromJsonAsync<WorkspaceAgentDto>())!.AgentId;
        }
        var cli = await Create("本机助手", "desk");
        var other = await Create("另一位助手", "desk");
        var choices = await client.GetFromJsonAsync<Dictionary<string, string>>(cli + "/cli-models");
        Assert.IsTrue(choices!.ContainsKey("deepseek-flash"));
        var edit = new { name = "本机助手", isEnabled = true, cliModelId = "deepseek-v4-pro" };
        var saved = await client.PutAsJsonAsync(cli, edit);
        saved.EnsureSuccessStatusCode();
        Assert.AreEqual("dsh", (await saved.Content.ReadFromJsonAsync<WorkspaceAgentDto>())!.CliDriver);
        (await client.PutAsJsonAsync(cli, new { name = "已改名", isEnabled = true })).EnsureSuccessStatusCode();
        var loaded = await client.GetFromJsonAsync<WorkspaceAgentDto>(cli);
        Assert.AreEqual("deepseek-v4-pro", loaded!.CliModelId);
        Assert.AreEqual("api-original", loaded.PreferredModelId);
        var roster = await factory.Services.GetRequiredService<IAgentRosterProvider>()
            .ListAgentsAsync("default", "default", true, false, default);
        var capabilities = roster.Single(a => a.AgentId == loaded.AgentId).Capabilities;
        Assert.Contains("cli:dsh", capabilities);
        Assert.Contains("cli-model:deepseek-v4-pro", capabilities);
        Assert.DoesNotContain("model:api-original", capabilities);
        Assert.IsNull((await client.GetFromJsonAsync<WorkspaceAgentDto>(other))!.CliModelId);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(cli, edit with { cliModelId = "bad\nid" })).StatusCode);
        (await client.PutAsJsonAsync(cli, edit with { cliModelId = "" })).EnsureSuccessStatusCode();
        Assert.IsNull((await client.GetFromJsonAsync<WorkspaceAgentDto>(cli))!.CliModelId);

        var api = await Create("接口助手", null);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(api, edit)).StatusCode);
        var forbiddenModels = await client.GetAsync(api + "/cli-models");
        Assert.AreEqual(HttpStatusCode.Forbidden, forbiddenModels.StatusCode);
        var forbiddenBody = await forbiddenModels.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsFalse(string.IsNullOrWhiteSpace(forbiddenBody.GetProperty("message").GetString()));
        (await client.PutAsJsonAsync(api, new { name = "接口助手", isEnabled = true,
            preferredProviderId = "second", preferredModelId = "vendor/chat" })).EnsureSuccessStatusCode();
        var changed = await client.GetFromJsonAsync<WorkspaceAgentDto>(api);
        Assert.AreEqual(("second", "vendor/chat"), (changed!.PreferredProviderId, changed.PreferredModelId));

        // Workspace/source-level cli-models enumeration (used before agent creation)
        var byInstall = await client.GetFromJsonAsync<Dictionary<string, string>>(agents + "/cli-models?installationId=desk");
        Assert.IsTrue(byInstall!.ContainsKey("deepseek-flash"));
        var byDriver = await client.GetFromJsonAsync<Dictionary<string, string>>(agents + "/cli-models?driver=dsh&refresh=true");
        Assert.IsTrue(byDriver!.ContainsKey("deepseek-v4-pro"));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync(agents + "/cli-models")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync(agents + "/cli-models?installationId=unknown")).StatusCode);

        // Creating a CLI agent with an explicit cliModelId persists and returns it; invalid or non-CLI cliModelId is rejected
        var createdWithModelResp = await client.PostAsJsonAsync(agents, new
        {
            name = "带模型助手",
            cliInstallationId = "desk",
            cliModelId = "deepseek-v4-pro",
            isEnabled = true,
        });
        createdWithModelResp.EnsureSuccessStatusCode();
        var createdWithModel = await createdWithModelResp.Content.ReadFromJsonAsync<WorkspaceAgentDto>();
        Assert.AreEqual("deepseek-v4-pro", createdWithModel!.CliModelId);
        Assert.AreEqual("dsh", createdWithModel.CliDriver);
        var reloaded = await client.GetFromJsonAsync<WorkspaceAgentDto>(agents + "/" + createdWithModel.AgentId);
        Assert.AreEqual("deepseek-v4-pro", reloaded!.CliModelId);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(agents, new
        {
            name = "非法模型名",
            cliInstallationId = "desk",
            cliModelId = "bad\nid",
            isEnabled = true,
        })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(agents, new
        {
            name = "内置不能带CLI模型",
            cliModelId = "deepseek-v4-pro",
            isEnabled = true,
        })).StatusCode);
    }

    [TestMethod]
    public async Task MainTurnListsOwnedContactsDeliversOnceAndReplaysAuthorizedReply()
    {
        using var factory = new CustomWebApplicationFactory(services =>
        {
            foreach (var entry in services.Where(e => e.ServiceType == typeof(IHostedService) &&
                e.ImplementationType?.Name == "ChatExecutionWorker").ToArray()) services.Remove(entry);
        });
        factory.RegisterWorkspaceTestAdmin();
        using var serviceScope = factory.Services.CreateScope();
        var services = serviceScope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var repo = services.GetRequiredService<ISessionRepository>();
        async Task<string> Agent(string id, string actor, string workspace = "default")
        {
            var session = await repo.EnsureMainAsync(workspace, "agent", id, "global:general-assistant", actor, id);
            void Write(string path, object value)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
            }
            Write(paths.WorkspaceAgentRefFile(workspace, id), new WorkspaceAgentRef { WorkspaceId = workspace, AgentInstanceId = id });
            Write(Path.Combine(paths.AgentInstanceRoot(id), "manifest.json"), new AgentInstanceManifest { WorkspaceId = workspace,
                AgentInstanceId = id, DisplayName = id, MainSessionId = session.SessionId, TemplateId = "global:general-assistant" });
            return session.SessionId;
        }
        var main = await Agent("hub-dsh", "admin");
        var destination = await Agent("鲸鲸", "admin");
        await Agent("测试", "admin");
        await Agent("private", "other-actor");
        await Agent("foreign", "admin", "other-workspace");
        File.WriteAllText(paths.SystemConfigFile("studio-cli.json"), JsonSerializer.Serialize(new[] {
            new StudioCliInstallation("default", "hub-dsh", "admin", "dsh") }, JsonSerializerOptions.Web));

        var acceptance = await services.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new(main, "default", "admin",
            "request", "message", new RecipientRequest { Type = "agent", AgentIds = ["hub-dsh"] },
            [new ContentPart { Type = "text", Text = "联系同伴" }], null), default);
        var lease = (await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(1), default))!;
        Assert.AreEqual(acceptance.TurnIds.Single(), lease.TurnId);
        await services.GetRequiredService<IExecutionJournal>().StartRunAsync(lease, "snapshot", new("started", "turn.started", 1,
            "default", lease.TurnId, lease.CommandId, lease.RunId, null, null, null, null, JsonSerializer.SerializeToElement(new { })), default);
        var roster = await services.GetRequiredService<IAgentRosterProvider>()
            .ListAgentsAsync("default", "default", true, false, default);
        var active = roster.Single(a => a.AgentId == "hub-dsh");
        Assert.Contains("cli:dsh", active.Capabilities);
        Assert.AreEqual("busy", active.Status);
        Assert.IsNull(active.CurrentTask);
        var catalog = services.GetRequiredService<StudioCliCatalog>();
        var turn = new BridgeTurn(new("default", "hub-dsh", "admin", main, "cli:dsh", catalog.Resolve("default", "hub-dsh", "admin").Revision), lease.TurnId,
            lease.CommandId, lease.RunId, new BridgeOrigin.UserChat());
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var mailbox = new StudioCliPeerMailbox(turn, catalog, scopes, lease);
        await using var mount = await new StudioChatHubTurn(turn, paths, scopes, mailbox, lease,
            services.GetRequiredService<PuddingAgentHub.HubPairRateLimit>())
            .OpenAsync("助手", DateTimeOffset.UtcNow.AddMinutes(1), default);
        Assert.AreEqual(Path.Combine(paths.RuntimeRoot, "cli-main-work"), Path.GetDirectoryName(mount.Session.Scope.WorkingDirectory));
        var start = new ProcessStartInfo("node") { RedirectStandardInput = true, RedirectStandardOutput = true,
            UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardInputEncoding = new System.Text.UTF8Encoding(false) };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Tools", "StudioCliAgents", "pudding-hub.mjs"));
        start.ArgumentList.Add("mcp");
        start.ArgumentList.Add(mount.PipeName);
        using var worker = Process.Start(start)!;
        Assert.IsTrue((await Call(worker, "hub_list_peers", new { })).TryGetProperty("error", out _));
        using var job = mount.Clients.BindWorker(worker);
        var peers = (await Call(worker, "hub_list_peers", new { })).GetProperty("result").EnumerateArray()
            .Select(p => p.GetProperty("identity").GetProperty("agentId").GetString()).ToArray();
        CollectionAssert.IsSubsetOf(new[] { "鲸鲸", "测试" }, peers);
        Assert.DoesNotContain("private", peers);
        Assert.DoesNotContain("foreign", peers);
        foreach (var target in new[] { "private", "foreign" })
            Assert.AreEqual("Forbidden", (await Call(worker, "hub_send_message", new { operationId = "op", to = target, text = "hi" })).GetProperty("error").GetString());
        var send = new { operationId = "op", to = "鲸鲸", text = "hello" };
        var sent = (await Call(worker, "hub_send_message", send)).GetProperty("result").GetProperty("messageId").GetString()!;
        Assert.AreEqual(sent, (await Call(worker, "hub_send_message", send)).GetProperty("result").GetProperty("messageId").GetString());
        var db = services.GetRequiredService<PlatformDbContext>();
        Assert.AreEqual(1, await db.ChatExecutionCommands.CountAsync(c => c.SessionId == destination && c.UserMessageId == sent));
        var recipientTurn = turn with { Session = turn.Session with { AgentId = "鲸鲸", SessionId = destination } };
        var targetMailbox = new StudioCliPeerMailbox(recipientTurn, catalog, scopes, lease);
        var directory = await targetMailbox.ReadAsync(default);
        var inbound = (await targetMailbox.InboxAsync(directory.Contacts, 1, default)).Single();
        Assert.AreEqual(("hub-dsh", "agent_message", "hello"), (inbound.FromId, inbound.Kind, inbound.Text));
        var delivery = services.GetRequiredService<ICliPeerReplyDelivery>();
        await delivery.DeliverAsync("default", "admin", "鲸鲸", "hub-dsh", sent, "回信", default);
        await delivery.DeliverAsync("default", "admin", "鲸鲸", "hub-dsh", sent, "回信", default);
        var first = (await Call(worker, "hub_read_inbox", new { })).GetProperty("result");
        Assert.AreEqual("回信", first.EnumerateArray().Single().GetProperty("text").GetString());
        Assert.AreEqual(1, await db.ConversationEvents.CountAsync(e => e.ConversationId == main &&
            e.Type == "message.created" && e.CorrelationId == sent));
        File.Delete(paths.WorkspaceAgentRefFile("default", "测试"));
        Assert.AreEqual("Forbidden", (await Call(worker, "hub_send_message", new { operationId = "other", to = "测试", text = "hi" })).GetProperty("error").GetString());
    }

    private static async Task<JsonElement> Call(Process worker, string command, object arguments)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1,
            method = "tools/call", @params = new { name = command, arguments } }));
        var response = JsonSerializer.Deserialize<JsonElement>((await worker.StandardOutput.ReadLineAsync(timeout.Token))!)
            .GetProperty("result");
        var text = response.GetProperty("content")[0].GetProperty("text").GetString()!;
        return response.TryGetProperty("isError", out _) ? JsonSerializer.SerializeToElement(new { error = text })
            : JsonSerializer.SerializeToElement(new { result = JsonSerializer.Deserialize<JsonElement>(text) });
    }
}
