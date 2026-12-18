using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PuddingAgentHub.Contracts;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingHost.Services;
using PuddingPlatform.Data;

namespace PuddingWebApiTests;

[TestClass, DoNotParallelize]
public sealed class StudioPeerHubTests
{
    [TestMethod]
    public Task SingleRecipientCannotSendToAnotherCliAndGetsFanOutGuidance() => VerifyDelegationAsync(fanOut: false);

    [TestMethod]
    public Task FanOutListsDeliveredSiblingAndDeliversOneScopedRequest() => VerifyDelegationAsync(fanOut: true);

    private static async Task VerifyDelegationAsync(bool fanOut)
    {
        using var factory = new CustomWebApplicationFactory(services =>
        {
            foreach (var entry in services.Where(e => e.ServiceType == typeof(IHostedService) &&
                e.ImplementationType?.Name == "ChatExecutionWorker").ToArray()) services.Remove(entry);
        });
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var db = services.GetRequiredService<PlatformDbContext>();
        var sessions = services.GetRequiredService<ISessionRepository>();
        async Task<string> Agent(string id, string actor = "admin")
        {
            var main = await sessions.EnsureMainAsync("default", "agent", id, "global:general-assistant", actor, id);
            void Write(string file, object value)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
            }
            Write(paths.WorkspaceAgentRefFile("default", id), new WorkspaceAgentRef { WorkspaceId = "default", AgentInstanceId = id });
            Write(Path.Combine(paths.AgentInstanceRoot(id), "manifest.json"), new AgentInstanceManifest
            {
                WorkspaceId = "default", AgentInstanceId = id, DisplayName = id,
                MainSessionId = main.SessionId, TemplateId = "global:general-assistant"
            });
            return main.SessionId;
        }
        var origin = await Agent("requester");
        var main = await Agent("agy");
        var destination = await Agent("codex");
        await Agent("unrelated");
        await Agent("private", "other");
        var node = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        File.WriteAllText(paths.SystemConfigFile("studio-cli.json"), JsonSerializer.Serialize(new[] {
            new StudioCliInstallation("default", "agy", "admin", "antigravity", Executable: node),
            new StudioCliInstallation("default", "codex", "admin", "codex", Executable: node)
        }, JsonSerializerOptions.Web));
        db.RoomMessages.Add(new() { MessageId = "assignment", WorkspaceId = "default", ConversationId = origin,
            FromKind = "agent", FromId = "requester", CausationId = "parent" });
        string[] targets = fanOut ? ["agy", "codex", "private"] : ["agy"];
        foreach (var target in targets)
            db.MessageDeliveries.Add(new() { DeliveryId = "delivery-" + target, MessageId = "assignment",
                TargetKind = "agent", TargetId = target, Status = MessageDeliveryStatuses.Delivered });
        // Same requester and conversation, but a separate dispatch must not grant access.
        db.RoomMessages.Add(new() { MessageId = "other-assignment", WorkspaceId = "default", ConversationId = origin,
            FromKind = "agent", FromId = "requester", CausationId = "other-parent" });
        db.MessageDeliveries.Add(new() { DeliveryId = "other-delivery", MessageId = "other-assignment",
            TargetKind = "agent", TargetId = "unrelated", Status = MessageDeliveryStatuses.Delivered });
        await db.SaveChangesAsync();
        var facts = new Dictionary<string, string>
        {
            [MessageFabricTurnMetadata.IsIngress] = "true", [MessageFabricTurnMetadata.FromKind] = "agent",
            [MessageFabricTurnMetadata.FromId] = "requester", [MessageFabricTurnMetadata.MessageId] = "assignment",
            [MessageFabricTurnMetadata.ConversationId] = origin, [MessageFabricTurnMetadata.CausationId] = "parent"
        };
        var replies = services.GetRequiredService<ICliPeerReplyDelivery>();
        await replies.DeliverAsync("default", "admin", "codex", "agy", "old-request", "old-private-reply", default);
        await services.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new SubmitTurnCommand(main, "default",
            "admin", "request", "incoming", new RecipientRequest { Type = "agent", AgentIds = ["agy"] },
            [new ContentPart { Type = "text", Text = "check" }], facts) { IsTrustedMessageFabricIngress = true }, default);
        var lease = (await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(1), default))!;
        await services.GetRequiredService<IExecutionJournal>().StartRunAsync(lease, "snapshot", new("started", "turn.started", 1,
            "default", lease.TurnId, lease.CommandId, lease.RunId, null, null, null, null, JsonSerializer.SerializeToElement(new { })), default);
        var catalog = services.GetRequiredService<StudioCliCatalog>();
        var context = new TurnExecutionContext(main, "default", lease.TurnId, lease.CommandId, lease.RunId,
            "agy", null, "check", "admin", null, null, null, new() { ProviderId = "test", ProfileId = "test", ModelId = "test" },
            null, null, 20, null, null, null, new(default), null, null)
        {
            TraceId = null, CliLease = lease, ExecutionProvider = catalog.Resolve("default", "agy", "admin"),
            InvocationOrigin = new BridgeOrigin.AgentDelegation("parent")
        };
        var bridge = services.GetRequiredService<IAgentRuntimeBridgeFactory<TurnExecutionContext>>().Bind(context);
        Assert.AreEqual(BridgeCapabilities.None, bridge.Capabilities & (BridgeCapabilities.Approval | BridgeCapabilities.Tools));
        var folder = Directory.CreateDirectory(Path.Combine(paths.RuntimeRoot, "cli-peer-work",
            ExternalToolRuntimeBridge.Key(lease.CommandId))).FullName;
        // Node runs the local ACP fixture. The hosted worker, MCP subprocess, Windows Job,
        // named pipe, Hub authorization, journal and acceptance store are real.
        File.WriteAllText(Path.Combine(folder, "acp"), AcpFixture);
        var events = new List<BridgeEvent>();
        await foreach (var evt in bridge.ExecuteAsync(new(bridge.Turn, "check"), default)) events.Add(evt);
        var terminal = events.Last();
        Assert.AreEqual(BridgeEventTypes.TurnCompleted, terminal.Type, terminal.Payload.ToString());
        var result = JsonSerializer.Deserialize<JsonElement>(terminal.Payload.GetProperty("reply").GetString()!);
        Assert.AreEqual("agy", result.GetProperty("self").GetString());
        string[] expected = fanOut ? ["requester", "codex"] : ["requester"];
        CollectionAssert.AreEquivalent(expected, result.GetProperty("peerIds").EnumerateArray().Select(p => p.GetString()).ToArray());
        var peers = result.GetProperty("peers").EnumerateArray().ToArray();
        CollectionAssert.AreEquivalent(expected, peers.Select(p => p.GetProperty("identity").GetProperty("agentId").GetString()).ToArray());
        Assert.IsTrue(result.GetProperty("isolated").GetBoolean());
        Assert.AreEqual("Forbidden", result.GetProperty("selfSend").GetString());
        Assert.AreEqual("current_turn", result.GetProperty("peerScope").GetString());
        foreach (var peer in peers) Assert.AreEqual("current_turn", peer.GetProperty("peerScope").GetString());
        StringAssert.StartsWith(result.GetProperty("outside").GetString()!, "Forbidden");
        if (!fanOut)
        {
            var denial = result.GetProperty("sent").GetString()!;
            StringAssert.StartsWith(denial, "Forbidden");
            StringAssert.Contains(denial, "本轮联系人");
            StringAssert.Contains(denial, """["requester"]""");
            StringAssert.Contains(denial, "上游");
            StringAssert.Contains(denial, "一次扇出");
            StringAssert.Contains(denial, "send_message");
            StringAssert.Contains(denial, "intent=ask");
            StringAssert.Contains(denial, "to=agent:");
            Assert.AreEqual(1, result.GetProperty("remaining").GetInt32());
            Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync(c => c.SessionId == destination));
            return;
        }

        var sent = StudioCliPeerMailbox.MessageId(lease.TurnId);
        Assert.AreEqual(sent, result.GetProperty("sent").GetString());
        Assert.AreEqual(sent, result.GetProperty("retry").GetString());
        Assert.AreEqual("MessageBudgetExceeded", result.GetProperty("second").GetString());
        Assert.AreEqual(0, result.GetProperty("remaining").GetInt32());
        var child = await db.ChatExecutionCommands.AsNoTracking().SingleAsync(c => c.SessionId == destination);
        Assert.AreEqual(sent, child.UserMessageId);
        Assert.AreEqual("admin", child.UserId);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var mailbox = new StudioCliPeerMailbox(bridge.Turn, catalog, scopes, lease);
        var roster = await mailbox.ReadAsync(true, default);
        Assert.IsEmpty(roster.Replies);
        await replies.DeliverAsync("default", "admin", "codex", "agy", sent, "current-reply", default);
        Assert.AreEqual("current-reply", (await mailbox.InboxAsync(roster.Contacts, 50, default)).Single().Text);
        var forged = bridge.Turn with { Origin = new BridgeOrigin.AgentDelegation("wrong-parent") };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new StudioCliPeerMailbox(forged, catalog, scopes, lease).ReadAsync(true, default));

        // A direct relay keeps the original requester, and consumes a forwarding hop.
        var next = (await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("relay", TimeSpan.FromMinutes(1), default))!;
        Assert.AreEqual(child.CommandId, next.CommandId);
        var relay = new BridgeTurn(new("default", "codex", "admin", destination, "cli:codex",
            catalog.Resolve("default", "codex", "admin").Revision), next.TurnId, next.CommandId, next.RunId,
            new BridgeOrigin.AgentDelegation(lease.CommandId));
        var relayMailbox = new StudioCliPeerMailbox(relay, catalog, scopes, next);
        await using var mount = await new StudioChatHubTurn(relay, paths, scopes, relayMailbox, next,
            services.GetRequiredService<PuddingAgentHub.HubPairRateLimit>())
            .OpenAsync("助手", next.ExpiresAt, default, peerDirectory: folder);
        var session = mount.Session;
        CollectionAssert.AreEquivalent(new[] { "agy", "requester" }, session.Scope.PeerIds.ToArray());
        Assert.AreEqual(1, session.Scope.HopBudget);
        Assert.AreEqual(HubPermissions.Discover | HubPermissions.ReadInbox | HubPermissions.Send, session.Scope.Permissions);
        Assert.IsNull(session.PreviousPublicTurnId);
        Assert.IsNull(session.InboxSummary);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.ReadHistory(
            new(session.Scope.Principal, destination, null, next.TurnId), default));
    }

    private const string AcpFixture = """
        const { createInterface } = require('node:readline');
        const { spawn } = require('node:child_process');
        const send = data => console.log(JSON.stringify({jsonrpc:'2.0', ...data}));
        let mount;
        createInterface({input:process.stdin}).on('line', async line => {
          const {method, id, params} = JSON.parse(line);
          if (method === 'initialize') send({id,result:{protocolVersion:1}});
          if (method === 'session/new') {
            [mount] = params.mcpServers;
            send({id,result:{sessionId:'fresh'}});
          }
          if (method !== 'session/prompt') return;
          const hub = spawn(mount.command, mount.args, {windowsHide:true});
          const lines = createInterface({input:hub.stdout})[Symbol.asyncIterator]();
          async function call(name, args={}) {
            hub.stdin.write(JSON.stringify({jsonrpc:'2.0',id:1,method:'tools/call',params:{name,arguments:args}})+'\n');
            const {result} = JSON.parse((await lines.next()).value);
            return result.isError ? result.content[0].text : JSON.parse(result.content[0].text);
          }
          const prompt = params.prompt[0].text;
          async function sendTo(to, operationId='op') {
            const response = await call('hub_send_message',{operationId,to,text:'review'});
            return response.messageId ?? response;
          }
          const who = await call('hub_whoami');
          const result = {
            self:who.principal.agentId, peerIds:who.peerIds, peerScope:who.peerScope,
            peers:await call('hub_list_peers'),
            isolated:prompt.includes('平台负责回传') && prompt.includes('hub_send_message') &&
              !prompt.includes('old-private-reply') && !prompt.includes('公开历史交接') &&
              !prompt.includes('【本机工具范围】') && (await call('hub_read_inbox')).length === 0,
            selfSend:await sendTo(who.principal.agentId), outside:await sendTo('unrelated'),
            sent:await sendTo('codex'),
            remaining:(await call('hub_whoami')).messageBudget
          };
          if (who.peerIds.includes('codex')) {
            result.retry = await sendTo('codex');
            result.second = await sendTo('requester','second');
          }
          hub.stdin.end();
          send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
            content:{type:'text',text:JSON.stringify(result)}}}});
          send({id,result:{stopReason:'end_turn'}});
        });
        """;
}
