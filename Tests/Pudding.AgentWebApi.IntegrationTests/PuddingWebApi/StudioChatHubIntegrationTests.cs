using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingAgentHub;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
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
    [DataRow("coordination-peer")]
    [DataRow("coordination-board")]
    [DataRow("coordination-cancel")]
    [DataRow("coordination-revoke")]
    [DataRow("peek-steer")]
    public async Task MainTurnListsOwnedContactsDeliversOnceAndReplaysAuthorizedReply(string outcome)
    {
        using var factory = new CustomWebApplicationFactory(services =>
        {
            if (outcome == "peek-steer") services.AddSingleton(new HubPairRateLimit(2));
            foreach (var entry in services.Where(e => e.ServiceType == typeof(IHostedService) &&
                e.ImplementationType?.Name is "ChatExecutionWorker" or nameof(ConversationReplyProjectionWorker)
                    or nameof(StudioHubEventWorker)).ToArray()) services.Remove(entry);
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
        var apiSession = await Agent("测试", "admin");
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
        if (outcome == "peek-steer")
        {
            await VerifyPeerSteeringAsync(services, worker, lease, apiSession);
            return;
        }
        if (outcome == "coordination-peer")
        {
            var watches = services.GetRequiredService<HubEventSubscriptions>();
            var owner = new HubSubscriber(new("default", "admin", "鲸鲸"), destination, "past", "cli:dsh", "rev");
            var sleeping = await watches.SubscribeAsync(owner, "peer_idle", "hub-dsh", null, 60, default);
            var status = (await Call(worker, "hub_list_peers", new { })).GetProperty("result").EnumerateArray()
                .Single(p => p.GetProperty("identity").GetProperty("agentId").GetString() == "鲸鲸");
            Assert.AreEqual("idle", status.GetProperty("status").GetString());
            Assert.AreEqual("subscribed", status.GetProperty("activity").GetString());
            Assert.IsTrue(status.GetProperty("subscribed_for_you").GetBoolean());
            Assert.IsFalse((await Call(worker, "hub_unsubscribe", new { subscription_id = sleeping.Id }))
                .GetProperty("result").GetProperty("removed").GetBoolean());
            Assert.IsTrue(await watches.CancelAsync(owner.Who, sleeping.Id, default));
        }
        foreach (var target in new[] { "private", "foreign" })
            Assert.AreEqual("Forbidden", (await Call(worker, "hub_send_message", new { operationId = "op", to = target, text = "hi" })).GetProperty("error").GetString());
        var send = new { operationId = "op", to = "鲸鲸", text = "hello" };
        var sent = (await Call(worker, "hub_send_message", send)).GetProperty("result").GetProperty("messageId").GetString()!;
        Assert.AreEqual(sent, (await Call(worker, "hub_send_message", send)).GetProperty("result").GetProperty("messageId").GetString());
        var db = services.GetRequiredService<PlatformDbContext>();
        Assert.AreEqual(1, await db.ChatExecutionCommands.CountAsync(c => c.SessionId == destination && c.UserMessageId == sent));
        if (outcome.StartsWith("coordination-", StringComparison.Ordinal))
        {
            await VerifyCoordinationAsync(services, outcome, worker, lease, destination);
            return;
        }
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
        File.WriteAllText(Path.Combine(cwd.FullName, "acp"), AcpHubFixture.Discovery + """
            const send = data => console.log(JSON.stringify({jsonrpc:'2.0', ...data}));
            require('node:readline').createInterface({input:process.stdin}).on('line', line => {
              const {method,id,params} = JSON.parse(line);
              if (method === 'initialize') return send({id,result:{protocolVersion:1}});
              if (method === 'session/new') {
                discoverHub(params.mcpServers);
                return send({id,result:{sessionId:'fresh'}});
              }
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

    private static async Task VerifyPeerSteeringAsync(IServiceProvider sp, Process worker, ExecutionLease cli, string apiSession)
    {
        var journal = sp.GetRequiredService<IExecutionJournal>();
        await journal.AppendOutputAsync(cli, [new("read", BridgeEventTypes.ToolCallStarted, 1, "default", cli.TurnId,
            cli.CommandId, cli.RunId, null, null, null, null, JsonSerializer.SerializeToElement(new
            { name = "file_read", category = "read", arguments = "private-argument", toolCallId = "c" }))], default);
        await sp.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new(apiSession, "default", "admin",
            "api-request", "api-message", new RecipientRequest { Type = "agent", AgentIds = ["测试"] },
            [new ContentPart { Type = "text", Text = "private-question" }], null), default);
        var api = (await sp.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("api", TimeSpan.FromMinutes(1), default))!;
        await journal.StartRunAsync(api, "api-snapshot", new("api-start", "turn.started", 1,
            "default", api.TurnId, api.CommandId, api.RunId, null, null, null, null, JsonSerializer.SerializeToElement(new { })), default);
        var turn = new BridgeTurn(new("default", "测试", "admin", apiSession, "builtin-api", "1"), api.TurnId,
            api.CommandId, api.RunId, new BridgeOrigin.UserChat());
        var scopes = sp.GetRequiredService<IServiceScopeFactory>();
        var mailbox = new StudioCliPeerMailbox(turn, sp.GetRequiredService<StudioCliCatalog>(), scopes, api);
        var peerTurn = new StudioChatHubTurn(turn, sp.GetRequiredService<PuddingDataPaths>(), scopes, mailbox, api,
            sp.GetRequiredService<HubPairRateLimit>());
        var context = new ToolExecutionContext
        {
            WorkspaceId = "default", AgentInstanceId = "测试", SessionId = apiSession,
            CapabilityPolicy = new CapabilityPolicy { AllowedToolNames = ["hub_peek_peer", "hub_steer_peer"] },
            ExecutionIdentity = new() { Kind = RuntimeExecutionKind.ConversationTurn, ConversationId = apiSession,
                TurnId = api.TurnId, CommandId = api.CommandId, RunId = api.RunId, TaskBoardUserId = "admin",
                TraceId = null, PeerTurn = peerTurn }
        };
        async Task<JsonElement> Invoke(IPuddingTool tool, object args)
        {
            var response = await tool.ExecuteAsync(new() { Context = context, ArgumentsJson = JsonSerializer.Serialize(args),
                ToolCallId = Guid.NewGuid().ToString("N") }, default);
            Assert.IsTrue(response.Success, response.Error);
            return JsonSerializer.Deserialize<JsonElement>(response.Output);
        }
        var registry = sp.GetRequiredService<IPuddingToolRegistry>();
        var peek = registry.GetTool("hub_peek_peer", context);
        Assert.IsNotNull(peek);
        var snapshot = await Invoke(peek, new { peer_id = "hub-dsh", detail_level = "recent" });
        Assert.AreEqual("cli:dsh", snapshot.GetProperty("runtime_kind").GetString());
        Assert.AreEqual("file_read", snapshot.GetProperty("current_action").GetString(), snapshot.ToString());
        Assert.DoesNotContain("private-argument", snapshot.ToString());
        var delta = await Invoke(peek, new { peer_id = "hub-dsh", detail_level = "delta",
            since_seq = snapshot.GetProperty("cursor_seq").GetInt64() });
        Assert.IsTrue(delta.GetProperty("unchanged").GetBoolean());
        Assert.AreEqual("Forbidden", (await Call(worker, "hub_peek_peer", new { peer_id = "private" })).GetProperty("error").GetString());
        var apiView = await Call(worker, "hub_peek_peer", new { peer_id = "测试" });
        Assert.DoesNotContain("private-question", apiView.ToString());
        Assert.AreEqual("api", apiView.GetProperty("result").GetProperty("runtime_kind").GetString());
        var request = new { peer_id = "测试", operation_id = "cli", message = "check", artifact_refs = new[] { "file.md" } };
        var receipt = await Call(worker, "hub_steer_peer", request);
        Assert.AreEqual("queued_for_next_round", receipt.GetProperty("result").GetProperty("status").GetString());
        Assert.AreEqual(receipt.ToString(), (await Call(worker, "hub_steer_peer", request)).ToString());
        var queue = sp.GetRequiredService<ISessionSteeringService>();
        var message = await queue.ConsumeNextAsync(apiSession, "测试", api.TurnId, 2);
        Assert.AreEqual(("peer_agent", "hub-dsh", "file.md", 80),
            (message!.SourceKind, message.SourceAgentId, message.ArtifactRefs!.Single(), message.Priority));
        Assert.IsNull(await queue.ConsumeNextAsync(apiSession, "测试", api.TurnId, 2));
        var steer = registry.GetTool("hub_steer_peer", context);
        Assert.IsNotNull(steer);
        var send = new { peer_id = "hub-dsh", operation_id = "api", message = "look here" };
        Assert.AreEqual("rejected_by_policy", (await Invoke(steer, new { send.peer_id, send.message,
            send.operation_id, steer_mode = "hard" })).GetProperty("status").GetString());
        Assert.AreEqual("queued_for_tool_piggyback", (await Invoke(steer, send)).GetProperty("status").GetString());
        var human = await sp.GetRequiredService<ICreateSteeringHandler>().HandleAsync(
            new(cli.ConversationId, cli.TurnId, "please stop", 100, "admin"), default);
        Assert.AreEqual("queued_for_tool_piggyback", human.Status);
        var piggyback = (await Call(worker, "hub_whoami", new { })).GetProperty("result");
        var messages = piggyback.GetProperty("pending_interjections");
        Assert.AreEqual("human", messages[0].GetProperty("source_kind").GetString());
        Assert.AreEqual("please stop", messages[0].GetProperty("message").GetString());
        Assert.AreEqual("look here", messages[1].GetProperty("message").GetString());
        Assert.IsFalse((await Call(worker, "hub_whoami", new { })).GetProperty("result").TryGetProperty("pending_interjections", out _));
        Assert.AreEqual("delivered", (await Invoke(steer, send)).GetProperty("status").GetString());
        Assert.AreEqual("queued_in_inbox", (await Invoke(steer, new { peer_id = "鲸鲸", operation_id = "later",
            message = "idle" })).GetProperty("status").GetString());
        var capped = await Call(worker, "hub_steer_peer", new { peer_id = "测试", operation_id = "more", message = "more" });
        Assert.AreEqual("RateLimited", capped.GetProperty("error").GetString(), capped.ToString());
        await journal.CommitTerminalAsync(api, TurnTerminal.Success("private-response", null), [], default);
        var ended = (await Call(worker, "hub_peek_peer", new { peer_id = "测试", detail_level = "delta",
            since_seq = apiView.GetProperty("result").GetProperty("cursor_seq").GetInt64() })).GetProperty("result");
        Assert.AreEqual("completed", ended.GetProperty("status").GetString());
        Assert.DoesNotContain("private-response", ended.ToString());
        Assert.AreEqual("turn.completed", ended.GetProperty("recent")[0].GetProperty("event").GetString());
    }

    private static async Task VerifyCoordinationAsync(IServiceProvider services, string outcome, Process worker,
        ExecutionLease lease, string destination)
    {
        async Task<JsonElement> Tool(string name, object args)
        {
            var reply = await Call(worker, name, args);
            Assert.IsTrue(reply.TryGetProperty("result", out var result), name + reply);
            return result;
        }
        var watches = services.GetRequiredService<HubEventSubscriptions>();
        var dispatcher = ActivatorUtilities.CreateInstance<StudioHubEventWorker>(services);
        var db = services.GetRequiredService<PlatformDbContext>();
        var journal = services.GetRequiredService<IExecutionJournal>();
        var post = new { operation_id = "unique", text = "我来构建" };
        var first = await Tool("hub_board_put", post);
        Assert.AreEqual("hub-dsh", first.GetProperty("author_id").GetString());
        Assert.AreEqual(first.ToString(), (await Tool("hub_board_put", post)).ToString());
        Assert.AreEqual("InvalidRequest", (await Call(worker, "hub_board_put", new { operation_id = "two",
            text = new string('字', 257) })).GetProperty("error").GetString());
        Assert.AreEqual("Forbidden", (await Call(worker, "hub_subscribe", new { @event = "peer_idle",
            peer_id = "private" })).GetProperty("error").GetString());
        Assert.IsFalse((await Tool("hub_subscribe", new { @event = "peer_idle", peer_id = "测试" }))
            .GetProperty("registered").GetBoolean());
        for (var i = 0; i < 5; i++)
        {
            var peer = (await Tool("hub_list_peers", new { })).EnumerateArray()
                .Single(p => p.GetProperty("identity").GetProperty("agentId").GetString() == "鲸鲸");
            if (i == 4) Assert.AreEqual(30, peer.GetProperty("retry_after_seconds").GetInt32());
        }
        StringAssert.Contains((await Call(worker, "hub_list_peers", new { })).GetProperty("error").GetString(), "RateLimited");
        var page = await Tool("hub_board_get", new { });
        Assert.AreEqual("我来构建", page.GetProperty("items")[0].GetProperty("text").GetString());
        if (outcome == "coordination-peer")
        {
            for (var i = 0; i < 4; i++) await Tool("hub_board_get", new { after = 1 });
            StringAssert.Contains((await Call(worker, "hub_board_get", new { })).GetProperty("error").GetString(), "RateLimited");
        }
        var temp = await Tool("hub_subscribe", new { @event = "board_updated" });
        var id = temp.GetProperty("subscription").GetProperty("subscription_id").GetString();
        Assert.IsTrue((await Tool("hub_unsubscribe", new { subscription_id = id })).GetProperty("removed").GetBoolean());
        var update = outcome == "coordination-board";
        // Post between reading the cursor and registering interest, before the turn is released.
        if (update)
        {
            var apiSession = await StudioCliPeerMailbox.MainSessionAsync(services, "default", "admin", "测试", default, false);
            var identity = new RuntimeExecutionIdentity { Kind = RuntimeExecutionKind.ConversationTurn, ConversationId = apiSession,
                TaskBoardUserId = "admin", RunId = "api", TraceId = null };
            var context = new ToolExecutionContext { WorkspaceId = "default", SessionId = apiSession,
                AgentInstanceId = "测试", ExecutionIdentity = identity };
            var api = services.GetRequiredService<StudioAnnouncementReadTool>();
            var read = await api.ExecuteAsync(new() { Context = context, ArgumentsJson = "{}", ToolCallId = "read" });
            Assert.IsTrue(read.Success, read.Output);
            Assert.AreEqual("我来构建", JsonSerializer.Deserialize<JsonElement>(read.Output).GetProperty("items")[0].GetProperty("text").GetString());
            var put = services.GetRequiredService<StudioAnnouncementWriteTool>();
            var call = new ToolExecutionRequest { Context = context, ToolCallId = "write",
                ArgumentsJson = """{"operation_id":"publish","text":"public-text"}""" };
            Assert.IsFalse((await put.ExecuteAsync(call with { Context = context with {
                ExecutionIdentity = identity with { TaskBoardRestricted = true } } })).Success);
            var published = await put.ExecuteAsync(call);
            Assert.IsTrue(published.Success, published.Output);
            var next = await Tool("hub_board_get", new { after = 1 });
            Assert.AreEqual("测试", next.GetProperty("items")[0].GetProperty("author_id").GetString());
        }
        var ack = update ? await Tool("hub_subscribe", new { @event = "board_updated", after = page.GetProperty("version").GetInt64() })
            : await Tool("hub_subscribe", new { @event = "peer_idle", peer_id = "鲸鲸" });
        Assert.IsTrue(ack.GetProperty("registered").GetBoolean());
        Assert.AreEqual(1, (await Tool("hub_list_subscriptions", new { })).GetArrayLength());
        var pending = (await watches.PendingAsync(default)).Single();
        await dispatcher.DispatchAsync(default);
        Assert.HasCount(1, await watches.PendingAsync(default));
        await journal.CommitTerminalAsync(lease, outcome == "coordination-cancel" ? TurnTerminal.Cancelled :
            TurnTerminal.Success("订阅后交接", null), [], default);
        if (!update)
        {
            await dispatcher.DispatchAsync(default);
            Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync(c => c.UserMessageId == pending.RequestId));
            var target = await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("peer", TimeSpan.FromMinutes(1), default);
            Assert.AreEqual(destination, target!.ConversationId);
            await journal.StartRunAsync(target, "snapshot", new("peer-start", "turn.started", 1, "default", target.TurnId,
                target.CommandId, target.RunId, null, null, null, null, JsonSerializer.SerializeToElement(new { })), default);
            await journal.CommitTerminalAsync(target, TurnTerminal.Success("完成", null), [], default);
            if (outcome == "coordination-revoke")
                File.Delete(services.GetRequiredService<PuddingDataPaths>().WorkspaceAgentRefFile("default", "鲸鲸"));
        }
        await dispatcher.DispatchAsync(default);
        await dispatcher.DispatchAsync(default);
        Assert.IsEmpty(await watches.PendingAsync(default));
        var wake = await db.ChatExecutionCommands.AsNoTracking().SingleOrDefaultAsync(c => c.UserMessageId == pending.RequestId);
        if (outcome is "coordination-cancel" or "coordination-revoke") Assert.IsNull(wake);
        else
        {
            Assert.IsNotNull(wake);
            Assert.AreEqual((lease.ConversationId, "hub-dsh", "admin", "pending"), (wake.SessionId, wake.AgentInstanceId, wake.UserId, wake.Status));
            StringAssert.Contains(wake.MetadataJson!, "hub.subscription");
            var message = await db.ChatMessages.SingleAsync(m => m.MessageId == pending.RequestId);
            Assert.DoesNotContain("public-text", message.Content);
        }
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
