using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingHost.Services;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services.MessageGateway;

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
    [DataRow("success")]
    [DataRow("idle")]
    [DataRow("unrelated")]
    [DataRow("failed")]
    [DataRow("cancelled")]
    [DataRow("empty")]
    [DataRow("revoked")]
    [DataRow("legacy")]
    public async Task MainTurnListsOwnedContactsDeliversOnceAndReplaysAuthorizedReply(string outcome)
    {
        using var factory = new CustomWebApplicationFactory(services =>
        {
            foreach (var entry in services.Where(e => e.ServiceType == typeof(IHostedService) &&
                e.ImplementationType?.Name is "ChatExecutionWorker" or nameof(ConversationReplyProjectionWorker)).ToArray()) services.Remove(entry);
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
        var driver = outcome is "success" or "idle" ? "antigravity" : "dsh";
        File.WriteAllText(paths.SystemConfigFile("studio-cli.json"), JsonSerializer.Serialize(new[] {
            new StudioCliInstallation("default", "hub-dsh", "admin", driver, Executable: StudioCliCatalog.ResolveNodeExecutable()),
            new StudioCliInstallation("default", "鲸鲸", "admin", "dsh") }, JsonSerializerOptions.Web));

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
        Assert.Contains("cli:" + driver, active.Capabilities);
        Assert.AreEqual("busy", active.Status);
        Assert.IsNull(active.CurrentTask);
        var catalog = services.GetRequiredService<StudioCliCatalog>();
        var turn = new BridgeTurn(new("default", "hub-dsh", "admin", main, "cli:" + driver, catalog.Resolve("default", "hub-dsh", "admin").Revision), lease.TurnId,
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
        if (outcome == "success")
        {
            async Task<JsonElement> Peer(object args) => (await Call(worker, "hub_list_peers", args))
                .GetProperty("result").EnumerateArray().Single(p => p.GetProperty("identity").GetProperty("agentId").GetString() == "鲸鲸");
            var denied = await Call(worker, "hub_set_wait", new { waiting_for = "private" });
            Assert.AreEqual("Forbidden", denied.GetProperty("error").GetString());
            var invalid = await Call(worker, "hub_set_wait", new { waiting_for = "鲸鲸", clear_wait = true });
            Assert.AreEqual("InvalidRequest", invalid.GetProperty("error").GetString());
            Assert.IsFalse((await Call(worker, "hub_set_wait", new { waiting_for = "测试" }))
                .GetProperty("result").GetProperty("registered").GetBoolean());
            var pending = await Peer(new { });
            Assert.AreEqual("busy", pending.GetProperty("status").GetString());
            Assert.AreEqual("busy", pending.GetProperty("activity").GetString());
            await Peer(new { });
            StringAssert.Contains((await Peer(new { })).GetProperty("coordination_hint").GetString(), "停止轮询");
            var tracker = services.GetRequiredService<PuddingAgentHub.HubPeerActivity>();
            using var other = tracker.Open(new("default", "admin", "鲸鲸"));
            var otherPeers = new Dictionary<string, string?> { ["hub-dsh"] = "busy" };
            other.Observe(otherPeers, "hub-dsh");
            var ack = (await Call(worker, "hub_set_wait", new { waiting_for = "鲸鲸" })).GetProperty("result");
            Assert.IsTrue(ack.GetProperty("registered").GetBoolean());
            Assert.IsTrue(ack.GetProperty("wait_cycle").GetBoolean());
            var cycle = await Peer(new { });
            Assert.AreEqual("busy", cycle.GetProperty("status").GetString());
            Assert.AreEqual("waiting", cycle.GetProperty("activity").GetString());
            Assert.AreEqual("hub-dsh", cycle.GetProperty("waiting_for").GetString());
            Assert.IsTrue(cycle.GetProperty("waiting_for_you").GetBoolean());
            Assert.IsTrue(cycle.GetProperty("wait_cycle").GetBoolean());
            Assert.IsGreaterThanOrEqualTo(0, cycle.GetProperty("wait_seconds").GetInt32());
            StringAssert.Contains(cycle.GetProperty("coordination_hint").GetString(), "结束本轮");
            Assert.IsFalse((await Call(worker, "hub_set_wait", new { clear_wait = true }))
                .GetProperty("result").GetProperty("registered").GetBoolean());
            Assert.AreEqual("busy", other.Observe(otherPeers)["hub-dsh"].Activity);
        }
        var recipientTurn = turn with { Session = turn.Session with { AgentId = "鲸鲸", SessionId = destination } };
        var targetMailbox = new StudioCliPeerMailbox(recipientTurn, catalog, scopes, lease);
        var directory = await targetMailbox.ReadAsync(default);
        var inbound = (await targetMailbox.InboxAsync(directory.Contacts, 1, default)).Single();
        Assert.AreEqual(("hub-dsh", "agent_message", "hello"), (inbound.FromId, inbound.Kind, inbound.Text));
        File.Delete(paths.WorkspaceAgentRefFile("default", "测试"));
        Assert.AreEqual("Forbidden", (await Call(worker, "hub_send_message", new { operationId = "other", to = "测试", text = "hi" })).GetProperty("error").GetString());

        var leases = services.GetRequiredService<IExecutionLeaseStore>();
        var journal = services.GetRequiredService<IExecutionJournal>();
        if (outcome == "idle")
            await journal.CommitTerminalAsync(lease, TurnTerminal.Success("已发信", null), [], default);
        var peer = await leases.TryAcquireAsync("peer", TimeSpan.FromMinutes(1), default);
        Assert.IsNotNull(peer);
        Assert.AreEqual(destination, peer.ConversationId);
        await journal.StartRunAsync(peer, "snapshot", new("peer-start", "turn.started", 1, "default", peer.TurnId,
            peer.CommandId, peer.RunId, null, null, null, null, JsonSerializer.SerializeToElement(new { })), default);
        await journal.CommitTerminalAsync(peer, outcome switch
        {
            "failed" => TurnTerminal.Failure("cli.timeout", "private diagnostics"),
            "cancelled" => TurnTerminal.Cancelled,
            "empty" => TurnTerminal.Success("", null),
            _ => TurnTerminal.Success("回信", null)
        }, [], default);
        if (outcome == "revoked") File.Delete(paths.WorkspaceAgentRefFile("default", "鲸鲸"));
        if (outcome == "unrelated")
            await db.ConversationEvents.Where(e => e.EventId == sent + "-send")
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Payload, "{\"recipient\":\"other\"}"));
        if (outcome == "legacy")
            await services.GetRequiredService<ICliPeerReplyDelivery>().DeliverAsync(
                "default", "admin", "鲸鲸", "hub-dsh", sent, "回信", default);
        var projection = new ConversationReplyProjectionWorker(scopes, NullLogger<ConversationReplyProjectionWorker>.Instance);
        Assert.AreEqual(1, await projection.ProjectBatchAsync());
        // Replay after acceptance but before the source command was marked projected.
        await db.ChatExecutionCommands.Where(c => c.CommandId == peer.CommandId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ReplyProjectedAt, (long?)null));
        Assert.AreEqual(1, await projection.ProjectBatchAsync());
        var replyId = StudioCliPeerMailbox.ReplyId(sent);
        var rejected = outcome is "revoked" or "unrelated";
        Assert.AreEqual(rejected ? 0 : 1, await db.ChatMessages.CountAsync(m =>
            m.SessionId == main && m.MessageId == replyId));
        var queued = await db.ChatExecutionCommands.AsNoTracking().SingleOrDefaultAsync(c => c.UserMessageId == replyId);
        if (outcome is not ("success" or "idle"))
        {
            Assert.IsNull(queued);
            Assert.AreEqual(rejected ? 0 : 1, await db.ConversationEvents.CountAsync(e =>
                e.ConversationId == main && e.Type == "message.created" && e.CorrelationId == sent));
            return;
        }
        Assert.IsNotNull(queued);
        Assert.AreEqual((main, "hub-dsh", "admin", "pending"), (queued.SessionId, queued.AgentInstanceId, queued.UserId, queued.Status));
        var facts = JsonSerializer.Deserialize<Dictionary<string, string>>(queued.MetadataJson!)!;
        Assert.IsTrue(MessageDeliveryPolicy.IsReplyFollowUp(facts));
        Assert.AreEqual("false", facts[MessageFabricTurnMetadata.ReplyExpected]);
        Assert.AreEqual(sent, facts[MessageFabricTurnMetadata.ReplyToMessageId]);
        if (outcome != "idle")
        {
            var first = (await Call(worker, "hub_read_inbox", new { })).GetProperty("result");
            Assert.AreEqual("回信", first.EnumerateArray().Single().GetProperty("text").GetString());
            Assert.IsNull(await leases.TryAcquireAsync("other", TimeSpan.FromMinutes(1), default));
            await journal.CommitTerminalAsync(lease, TurnTerminal.Success("已发信", null), [], default);
        }
        var resumed = await leases.TryAcquireAsync("resume", TimeSpan.FromMinutes(1), default);
        Assert.IsNotNull(resumed);
        Assert.AreEqual(queued.CommandId, resumed.CommandId);
        // Run the real coordinator and hosted CLI against a local ACP stand-in. Only
        // the original outgoing request and its answer belong in this temporary turn.
        var cwd = Directory.CreateDirectory(Path.Combine(paths.RuntimeRoot, "cli-peer-work",
            ExternalToolRuntimeBridge.Key(resumed.CommandId)));
        File.WriteAllText(Path.Combine(cwd.FullName, "acp"), """
            const send = data => console.log(JSON.stringify({jsonrpc:'2.0', ...data}));
            require('node:readline').createInterface({input:process.stdin}).on('line', line => {
              const {method,id,params} = JSON.parse(line);
              if (method === 'initialize') return send({id,result:{protocolVersion:1}});
              if (method === 'session/new') return send({id,result:{sessionId:'fresh'}});
              if (method !== 'session/prompt') return;
              const text = params.prompt[0].text;
              const ok = ['hello','回信','不会自动回传','agent_reply'].every(x => text.includes(x))
                && !text.includes('联系同伴') && !text.includes('平台负责回传');
              send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
                content:{type:'text',text:ok ? '完成核验' : text}}}});
              send({id,result:{stopReason:'end_turn'}});
            });
            """);
        var result = await services.GetRequiredService<IExecutionRunCoordinator>().ExecuteAsync(resumed, default);
        Assert.AreEqual(TurnTerminalKind.Completed, result.Terminal.Kind, result.Terminal.ErrorMessage);
        Assert.AreEqual("完成核验", result.Terminal.Reply);
        Assert.AreEqual(1, await projection.ProjectBatchAsync());
        Assert.AreEqual(3, await db.ChatExecutionCommands.CountAsync());
        Assert.IsNull(await leases.TryAcquireAsync("echo", TimeSpan.FromMinutes(1), default));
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
