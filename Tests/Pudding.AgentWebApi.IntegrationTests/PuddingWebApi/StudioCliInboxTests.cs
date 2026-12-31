using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Services;
using PuddingCode.Tasks;
using PuddingHost.Services;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.MessageGateway;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.Messaging;

namespace PuddingWebApiTests;

[TestClass, DoNotParallelize]
[TestCategory("Component.PuddingWebApi")]
public sealed class StudioCliInboxTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task InboxExcludesDirectMessagesToOtherRecipientsAndScopesDelegatedReplies(bool delegated)
    {
        using var factory = new CustomWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var self = new CliPeer("codex", "Codex", "codex");
        var peer = new CliPeer("agy", "Agy", "antigravity");
        var outsider = new CliPeer("unrelated", "Unrelated", "api");
        var turn = new BridgeTurn(new("default", self.Id, "admin", "main", "cli:codex", "rev"),
            "current", "command", "run", delegated ? new BridgeOrigin.AgentDelegation("parent") : new BridgeOrigin.UserChat());
        var lease = new ExecutionLease("command", "worker", "default", "main", turn.TurnId, "run", 1,
            DateTimeOffset.UtcNow.AddMinutes(1)) { TraceId = null };
        var mailbox = new StudioCliPeerMailbox(turn, services.GetRequiredService<StudioCliCatalog>(),
            services.GetRequiredService<IServiceScopeFactory>(), lease);

        void Add(string id, string text, CliPeer from, CliPeer to, bool reply = false,
            string session = "main", string workspace = "default", string actor = "admin")
        {
            var envelope = StudioCliPeerMailbox.Envelope(workspace, session, id, from, to, text, reply);
            db.ChatMessages.Add(new()
            {
                WorkspaceId = workspace, SessionId = session, UserId = actor, AgentInstanceId = self.Id,
                MessageId = id, Content = AgentContextEnvelopeRenderer.RenderForAgent(envelope)
            });
        }

        var direct = StudioCliPeerMailbox.MessageId("sibling-turn");
        var current = StudioCliPeerMailbox.ReplyId(StudioCliPeerMailbox.MessageId(turn.TurnId));
        var old = StudioCliPeerMailbox.ReplyId("old-request");
        var misdirected = StudioCliPeerMailbox.MessageId("misdirected");
        Add(direct, "peer-direct", peer, self);
        Add(current, "current-reply", peer, self, reply: true);
        var more = new[] { "second", "third" }.Select(op =>
            StudioCliPeerMailbox.ReplyId(StudioCliPeerMailbox.MessageId(turn.TurnId, op))).ToArray();
        if (!delegated)
            foreach (var id in more) Add(id, "another-reply", peer, self, reply: true);
        Add(old, "old-reply", peer, self, reply: true);
        Add(misdirected, "wrong-recipient", peer, outsider);
        Add(StudioCliPeerMailbox.MessageId("stranger"), "not-a-contact", outsider, self);
        Add(StudioCliPeerMailbox.MessageId("elsewhere"), "other-session", peer, self, session: "other");
        Add(StudioCliPeerMailbox.MessageId("other-workspace"), "other-workspace", peer, self, workspace: "other");
        Add(StudioCliPeerMailbox.MessageId("other-actor"), "other-actor", peer, self, actor: "other");
        if (delegated)
        {
            Add(StudioCliPeerMailbox.ReplyId("wrong-kind"), "disguised-direct", peer, self);
            Add(StudioCliPeerMailbox.MessageId("mislabeled"), "disguised-reply", peer, self, reply: true);
        }
        Add("non-cli", "ordinary-message", peer, self);
        await db.SaveChangesAsync();

        var inbox = await mailbox.InboxAsync([peer], 50, default);
        var ids = inbox.Select(m => m.MessageId).ToArray();
        Assert.DoesNotContain(misdirected, ids, "A contact's DM to another recipient must stay private.");
        CollectionAssert.AreEqual(delegated ? new[] { direct, current } : new[] { direct, current, more[0], more[1], old }, ids,
            $"Inbox returned: {string.Join(", ", inbox.Select(m => m.Text))}");
        var replies = await mailbox.InboxAsync([peer], 50, default, repliesOnly: true);
        CollectionAssert.AreEqual(delegated ? new[] { current } : new[] { current, more[0], more[1], old },
            replies.Select(m => m.MessageId).ToArray());
    }

    [TestMethod]
    [DataRow("ask", true, true)]
    [DataRow("inform", true, false)]
    [DataRow("ask", false, false)]
    public async Task SendMessageToCliUsesVerifiedSourceAndSkipsStaleApiModel(
        string intent, bool verified, bool execute)
    {
        using var factory = new CustomWebApplicationFactory();
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var db = services.GetRequiredService<PlatformDbContext>();
        void Write(string path, object value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
        }
        async Task<string> Agent(string id, bool cli)
        {
            var main = await services.GetRequiredService<ISessionRepository>().EnsureMainAsync(
                "default", "agent", id, "global:general-assistant", "admin", id);
            Write(paths.WorkspaceAgentRefFile("default", id), new WorkspaceAgentRef { WorkspaceId = "default", AgentInstanceId = id });
            Write(Path.Combine(paths.AgentInstanceRoot(id), "manifest.json"), new AgentInstanceManifest
            {
                AgentInstanceId = id, WorkspaceId = "default", MainSessionId = main.SessionId, DisplayName = id,
                TemplateId = "global:general-assistant", PreferredProviderId = "removed", PreferredModelId = "missing",
                CliBinding = cli ? new("desk", "admin") : null
            });
            return main.SessionId;
        }
        var origin = await Agent("sender", false);
        var target = await Agent("cli", true);
        Write(paths.SystemConfigFile("studio-cli.json"),
            new[] { new StudioCliInstallation("default", null, "admin", "antigravity", InstallationId: "desk") });
        var trust = services.GetRequiredService<ChannelDevelopmentTrust>();
        await trust.SaveAsync("default", "sender", "web-chat", new("verified", []), default);
        var proof = trust.Issue(new("default", "sender", origin, "original", "admin", "admin",
            new("web-chat", "pudding", "default", "admin", false)));
        await services.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new(origin, "default", "admin",
            "request", "original", new RecipientRequest { Type = "agent", AgentIds = ["sender"] },
            [new ContentPart { Type = "text", Text = "发消息" }],
            new Dictionary<string, string> { [ChannelDevelopmentTrust.Receipt] = verified ? proof : "fake" }), default);
        var commandId = await db.ChatExecutionCommands.Select(c => c.CommandId).SingleAsync();
        var envelope = new MessageEnvelope
        {
            From = new() { Kind = "agent", Id = "sender", WorkspaceId = "default" },
            To = [new() { Kind = "agent", Id = "cli" }], ConversationId = origin, CausationId = commandId,
            RoomId = "default", Audience = MessageAudiences.Direct, Visibility = MessageVisibilities.Private, Content = "hello",
            Metadata = new Dictionary<string, string> { ["source"] = "agent_tool", ["tool"] = "send_message",
                ["intent"] = intent, ["requires_response"] = intent == "ask" ? "true" : "false", ["actor"] = "admin" }
        };
        var plan = await new MessageRouter().RouteAsync(envelope, [
            new() { ParticipantId = "cli", RoomId = "default", Kind = "agent", EndpointId = "cli" }
        ]);
        await new MessageFabricStore(db).PersistRouteAsync("default", plan, default);
        var delivery = plan.Deliveries.Single();
        var evt = new InternalEvent { Type = "message.deliver", WorkspaceId = "default", AgentId = "cli",
            SessionId = origin, Payload = new MessageDeliverEventPayload
            {
                WorkspaceId = "default", RoomId = "default", MessageId = plan.MessageId,
                DeliveryId = delivery.DeliveryId, From = envelope.From, Target = delivery.Target,
                HandlingMode = delivery.HandlingMode, Content = envelope.Content, Metadata = envelope.Metadata
            } };
        var dispatcher = services.GetRequiredService<MessageDeliveryDispatcher>();
        await dispatcher.HandleAsync(evt);
        await dispatcher.HandleAsync(evt);
        var commands = await db.ChatExecutionCommands.AsNoTracking().Where(c => c.SessionId == target).ToListAsync();
        Assert.HasCount(execute ? 1 : 0, commands);
        if (execute)
        {
            var command = commands.Single();
            Assert.AreEqual("admin", command.UserId);
            StringAssert.Contains(command.ExecutionProviderJson, "cli:antigravity");
            StringAssert.Contains(command.MetadataJson, "sender");
        }
        Assert.AreEqual(verified ? 1 : 0, await db.ChatMessages.CountAsync(m => m.SessionId == target && m.Content.Contains("hello")));
        Assert.AreEqual(verified ? 1 : 0, await db.ConversationEvents.CountAsync(e => e.ConversationId == origin &&
            e.Type == "message.created" && e.CorrelationId == plan.MessageId));
        Assert.AreEqual(1, await db.ChatExecutionCommands.CountAsync(c => c.SessionId == origin));
        if (!execute) return;

        // The received result can inform a new decision to contact the same peer.
        // Neither the CLI account nor the user's trust proof is copied onto this turn.
        var facts = new Dictionary<string, string>
        {
            ["source"] = "conversation_reply_projection", ["intent"] = "agent_reply",
            ["reply_to_message_id"] = plan.MessageId, [MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = "true",
            [MessageFabricTurnMetadata.IsIngress] = "true", [MessageFabricTurnMetadata.FromKind] = "agent",
            [MessageFabricTurnMetadata.FromId] = "cli", [MessageFabricTurnMetadata.ReplyToMessageId] = plan.MessageId,
            [MessageFabricTurnMetadata.CausationId] = commandId,
        };
        var peer = MessagePrincipalIdentity.FromSender("agent", "cli");
        // The dispatcher advanced the conversation head in its own DI scope.
        db.ChangeTracker.Clear();
        await services.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new SubmitTurnCommand(
            origin, "default", peer, "follow-up", "received-result",
            new RecipientRequest { Type = "agent", AgentIds = ["sender"] },
            [new ContentPart { Type = "text", Text = "result" }], facts) { IsTrustedMessageFabricIngress = true }, default);
        var follow = await db.ChatExecutionCommands.SingleAsync(c => c.UserMessageId == "received-result");
        Assert.AreEqual(peer, follow.UserId);
        var resolver = services.GetRequiredService<ICliInboxRouteResolver>();
        var next = new MessageInboxItem
        {
            WorkspaceId = "default", From = envelope.From, Target = delivery.Target, ConversationId = origin,
            CausationId = follow.CommandId, DeliveryId = "next", MessageId = "next", Content = "thanks", Status = "queued",
        };
        Assert.AreEqual(target, (await resolver.ResolveAsync(next, default))?.SessionId);
        facts[MessageFabricTurnMetadata.ReplyToMessageId] = "unrelated-request";
        follow.MetadataJson = JsonSerializer.Serialize(facts);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await resolver.ResolveAsync(next, default));
    }

    [TestMethod]
    [DataRow("ask", true)]
    [DataRow("request_review", true)]
    [DataRow("inform", false)]
    public async Task HeartbeatTurnSendMessageToCliDeliversUnderVerifiedOwner(string intent, bool execute)
    {
        using var factory = new CustomWebApplicationFactory();
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var db = services.GetRequiredService<PlatformDbContext>();
        SeedTestLlmProvider(services);
        var origin = await SeedAgentAsync(services, paths, "default", "sender", "admin", cli: false);
        var target = await SeedAgentAsync(services, paths, "default", "cli", "admin", cli: true);
        WriteJson(paths.SystemConfigFile("studio-cli.json"),
            new[] { new StudioCliInstallation("default", null, "admin", "antigravity", InstallationId: "desk") });

        var dispatcher = services.GetRequiredService<MessageDeliveryDispatcher>();
        var hbCommand = await DispatchHeartbeatAsync(db, dispatcher, "default", "sender", origin);
        Assert.AreEqual(MessagePrincipalIdentity.FromSender(MessageEndpointKinds.System, "heartbeat"), hbCommand.UserId);

        var envelope = new MessageEnvelope
        {
            From = new() { Kind = MessageEndpointKinds.Agent, Id = "sender", WorkspaceId = "default" },
            To = [new() { Kind = MessageEndpointKinds.Agent, Id = "cli", WorkspaceId = "default" }],
            ConversationId = origin,
            CausationId = hbCommand.CommandId,
            RoomId = "default",
            Audience = MessageAudiences.Direct,
            Visibility = MessageVisibilities.Private,
            Content = "heartbeat hello",
            Metadata = new Dictionary<string, string>
            {
                ["source"] = "agent_tool",
                ["tool"] = "send_message",
                ["intent"] = intent,
                ["requires_response"] = execute ? "true" : "false",
            },
        };
        var plan = await new MessageRouter().RouteAsync(envelope, [
            new() { ParticipantId = "cli", RoomId = "default", Kind = MessageEndpointKinds.Agent, EndpointId = "cli" }
        ]);
        await new MessageFabricStore(db).PersistRouteAsync("default", plan, default);
        var delivery = plan.Deliveries.Single();
        var evt = new InternalEvent
        {
            Type = "message.deliver",
            WorkspaceId = "default",
            AgentId = "cli",
            SessionId = origin,
            Payload = new MessageDeliverEventPayload
            {
                WorkspaceId = "default",
                RoomId = "default",
                MessageId = plan.MessageId,
                DeliveryId = delivery.DeliveryId,
                From = envelope.From,
                Target = delivery.Target,
                HandlingMode = delivery.HandlingMode,
                Content = envelope.Content,
                Metadata = envelope.Metadata,
            },
        };

        await dispatcher.HandleAsync(evt);
        await dispatcher.HandleAsync(evt);

        db.ChangeTracker.Clear();
        var storedDelivery = await db.MessageDeliveries.AsNoTracking()
            .SingleAsync(d => d.DeliveryId == delivery.DeliveryId);
        Assert.AreEqual(MessageDeliveryStatuses.Delivered, storedDelivery.Status);

        var commands = await db.ChatExecutionCommands.AsNoTracking().Where(c => c.SessionId == target).ToListAsync();
        Assert.HasCount(execute ? 1 : 0, commands);
        if (execute)
        {
            var command = commands.Single();
            Assert.AreEqual("admin", command.UserId);
            StringAssert.Contains(command.ExecutionProviderJson, "cli:antigravity");
            StringAssert.Contains(command.MetadataJson, "sender");
        }
        Assert.AreEqual(1, await db.ChatMessages.CountAsync(m => m.SessionId == target && m.Content.Contains("heartbeat hello")));
        Assert.AreEqual(1, await db.ConversationEvents.CountAsync(e => e.ConversationId == origin &&
            e.Type == "message.created" && e.CorrelationId == plan.MessageId));

        if (!execute) return;

        // Reply follow-up initiated from a heartbeat turn should also unwind to the verified heartbeat root.
        var followFacts = new Dictionary<string, string>
        {
            ["source"] = "conversation_reply_projection",
            ["intent"] = "agent_reply",
            ["reply_to_message_id"] = plan.MessageId,
            [MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = "true",
            [MessageFabricTurnMetadata.IsIngress] = "true",
            [MessageFabricTurnMetadata.FromKind] = MessageEndpointKinds.Agent,
            [MessageFabricTurnMetadata.FromId] = "cli",
            [MessageFabricTurnMetadata.ReplyToMessageId] = plan.MessageId,
            [MessageFabricTurnMetadata.CausationId] = hbCommand.CommandId,
        };
        var peer = MessagePrincipalIdentity.FromSender(MessageEndpointKinds.Agent, "cli");
        await services.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new SubmitTurnCommand(
            origin, "default", peer, "hb-follow-up", "hb-received-result",
            new RecipientRequest { Type = "agent", AgentIds = ["sender"] },
            [new ContentPart { Type = "text", Text = "peer reply" }], followFacts)
            { IsTrustedMessageFabricIngress = true }, default);
        var follow = await db.ChatExecutionCommands.SingleAsync(c => c.UserMessageId == "hb-received-result");
        var resolver = services.GetRequiredService<ICliInboxRouteResolver>();
        var next = new MessageInboxItem
        {
            WorkspaceId = "default",
            From = envelope.From,
            Target = delivery.Target,
            ConversationId = origin,
            CausationId = follow.CommandId,
            DeliveryId = "hb-next",
            MessageId = "hb-next",
            Content = "follow up",
            Status = "queued",
        };
        var followRoute = await resolver.ResolveAsync(next, default);
        Assert.IsNotNull(followRoute);
        Assert.AreEqual("admin", followRoute.ActorId);
        Assert.AreEqual(target, followRoute.SessionId);
    }

    [TestMethod]
    public async Task HeartbeatTurnSendMessageToCliRejectsSpoofingCrossWorkspaceAndForeignOwnership()
    {
        using var factory = new CustomWebApplicationFactory();
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var db = services.GetRequiredService<PlatformDbContext>();
        SeedTestLlmProvider(services);

        var origin = await SeedAgentAsync(services, paths, "default", "sender", "admin", cli: false);
        await SeedAgentAsync(services, paths, "default", "cli", "admin", cli: true);
        await SeedAgentAsync(services, paths, "default", "api-peer", "admin", cli: false);
        await SeedAgentAsync(services, paths, "other-ws", "cli-other-ws", "admin", cli: true);
        var bobOrigin = await SeedAgentAsync(services, paths, "default", "bob-sender", "bob", cli: false);
        WriteJson(paths.SystemConfigFile("studio-cli.json"), new[]
        {
            new StudioCliInstallation("default", null, "admin", "antigravity", InstallationId: "desk"),
            new StudioCliInstallation("other-ws", null, "admin", "antigravity", InstallationId: "desk"),
        });

        var dispatcher = services.GetRequiredService<MessageDeliveryDispatcher>();
        var resolver = services.GetRequiredService<ICliInboxRouteResolver>();
        var hbCommand = await DispatchHeartbeatAsync(db, dispatcher, "default", "sender", origin);

        MessageInboxItem ItemFor(string senderId, string targetId, string conversationId, string causationId) => new()
        {
            WorkspaceId = "default",
            From = new() { Kind = MessageEndpointKinds.Agent, Id = senderId, WorkspaceId = "default" },
            Target = new() { Kind = MessageEndpointKinds.Agent, Id = targetId, WorkspaceId = "default" },
            ConversationId = conversationId,
            CausationId = causationId,
            DeliveryId = Guid.NewGuid().ToString("N"),
            MessageId = Guid.NewGuid().ToString("N"),
            Content = "check",
            Status = "queued",
        };

        // 0) Built-in API target is unaffected (returns null so normal API routing continues).
        Assert.IsNull(await resolver.ResolveAsync(ItemFor("sender", "api-peer", origin, hbCommand.CommandId), default));

        // 1) Cross-workspace CLI target must be rejected.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-other-ws", origin, hbCommand.CommandId), default));

        // 2) Same-workspace sender owned by a different user ("bob") cannot use admin's CLI binding via heartbeat.
        var bobHbCommand = await DispatchHeartbeatAsync(db, dispatcher, "default", "bob-sender", bobOrigin);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("bob-sender", "cli", bobOrigin, bobHbCommand.CommandId), default));

        // 3) Arbitrary non-heartbeat fabric:* principal (e.g. external user or another system id) must be rejected.
        var submit = services.GetRequiredService<ISubmitTurnHandler>();
        var fakeSystemUser = MessagePrincipalIdentity.FromSender(MessageEndpointKinds.System, "other-system");
        await submit.HandleAsync(new SubmitTurnCommand(
            origin, "default", fakeSystemUser, "fake-sys-req", "fake-sys-msg",
            new RecipientRequest { Type = "agent", AgentIds = ["sender"] },
            [new ContentPart { Type = "text", Text = "spoof" }],
            new Dictionary<string, string>
            {
                [MessageFabricTurnMetadata.IsIngress] = "true",
                [MessageFabricTurnMetadata.FromKind] = MessageEndpointKinds.System,
                [MessageFabricTurnMetadata.FromId] = "heartbeat",
            }) { IsTrustedMessageFabricIngress = true }, default);
        var fakeSystemCmd = await db.ChatExecutionCommands.SingleAsync(c => c.UserMessageId == "fake-sys-msg");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli", origin, fakeSystemCmd.CommandId), default));

        // 4) Stranger user account attempting to spoof heartbeat metadata (even via normal SubmitTurn) must be rejected.
        await submit.HandleAsync(new SubmitTurnCommand(
            origin, "default", "stranger", "stranger-req", "stranger-msg",
            new RecipientRequest { Type = "agent", AgentIds = ["sender"] },
            [new ContentPart { Type = "text", Text = "spoof" }],
            new Dictionary<string, string>
            {
                [MessageFabricTurnMetadata.IsIngress] = "true",
                [MessageFabricTurnMetadata.FromKind] = MessageEndpointKinds.System,
                [MessageFabricTurnMetadata.FromId] = "heartbeat",
            }), default);
        var strangerCmd = await db.ChatExecutionCommands.SingleAsync(c => c.UserMessageId == "stranger-msg");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli", origin, strangerCmd.CommandId), default));

        // 5) Command carrying HeartbeatPrincipal but with forged metadata / no matching durable delivery must be rejected.
        var hbPrincipal = MessagePrincipalIdentity.FromSender(MessageEndpointKinds.System, "heartbeat");
        await submit.HandleAsync(new SubmitTurnCommand(
            origin, "default", hbPrincipal, "forged-hb-req", "forged-hb-msg",
            new RecipientRequest { Type = "agent", AgentIds = ["sender"] },
            [new ContentPart { Type = "text", Text = "forged" }],
            new Dictionary<string, string>
            {
                [MessageFabricTurnMetadata.IsIngress] = "true",
                [MessageFabricTurnMetadata.FromKind] = MessageEndpointKinds.System,
                [MessageFabricTurnMetadata.FromId] = "heartbeat",
                [MessageFabricTurnMetadata.MessageId] = "missing-msg",
                [MessageFabricTurnMetadata.DeliveryId] = "missing-dlv",
            }) { IsTrustedMessageFabricIngress = true }, default);
        var forgedHbCmd = await db.ChatExecutionCommands.SingleAsync(c => c.UserMessageId == "forged-hb-msg");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli", origin, forgedHbCmd.CommandId), default));

        // 6) Tampering with persisted heartbeat metadata (e.g. wrong from_id) must be rejected.
        var trackedHb = await db.ChatExecutionCommands.SingleAsync(c => c.CommandId == hbCommand.CommandId);
        var originalMetaJson = trackedHb.MetadataJson;
        var tamperedMeta = JsonSerializer.Deserialize<Dictionary<string, string>>(originalMetaJson!)!;
        tamperedMeta[MessageFabricTurnMetadata.FromId] = "not-heartbeat";
        trackedHb.MetadataJson = JsonSerializer.Serialize(tamperedMeta);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli", origin, hbCommand.CommandId), default));
        trackedHb.MetadataJson = originalMetaJson;
        await db.SaveChangesAsync();

        // 7) Tampering with durable delivery state (e.g. non-delivered heartbeat row) must be rejected even with intact command metadata.
        var hbMeta = JsonSerializer.Deserialize<Dictionary<string, string>>(originalMetaJson!)!;
        var hbDeliveryId = hbMeta[MessageFabricTurnMetadata.DeliveryId];
        var trackedHbDelivery = await db.MessageDeliveries.SingleAsync(d => d.DeliveryId == hbDeliveryId);
        var originalStatus = trackedHbDelivery.Status;
        trackedHbDelivery.Status = MessageDeliveryStatuses.DeadLetter;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli", origin, hbCommand.CommandId), default));
        trackedHbDelivery.Status = originalStatus;
        await db.SaveChangesAsync();

        // 8) Disabling the CLI binding owner account must revoke heartbeat routing immediately.
        var adminUser = await db.AppUsers.SingleAsync(u => u.UserId == "admin");
        adminUser.IsEnabled = false;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli", origin, hbCommand.CommandId), default));
        adminUser.IsEnabled = true;
        await db.SaveChangesAsync();

        // Sanity: once restored, genuine heartbeat resolves cleanly again.
        var restoredRoute = await resolver.ResolveAsync(ItemFor("sender", "cli", origin, hbCommand.CommandId), default);
        Assert.IsNotNull(restoredRoute);
        Assert.AreEqual("admin", restoredRoute.ActorId);
    }

    [TestMethod]
    [DataRow("ask", true)]
    [DataRow("delegate", true)]
    [DataRow("request_review", true)]
    [DataRow("inform", false)]
    public async Task AgentReplyTurnSendMessageToOtherCliPeerDeliversUnderVerifiedOwner(string intent, bool execute)
    {
        using var factory = new CustomWebApplicationFactory();
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var db = services.GetRequiredService<PlatformDbContext>();
        SeedTestLlmProvider(services);

        var origin = await SeedAgentAsync(services, paths, "default", "sender", "admin", cli: false);
        await SeedAgentAsync(services, paths, "default", "peer-a", "admin", cli: true);
        var target = await SeedAgentAsync(services, paths, "default", "cli-b", "admin", cli: true);
        WriteJson(paths.SystemConfigFile("studio-cli.json"),
            new[] { new StudioCliInstallation("default", null, "admin", "antigravity", InstallationId: "desk") });

        var dispatcher = services.GetRequiredService<MessageDeliveryDispatcher>();
        var replyCommand = await DispatchAgentReplyAsync(db, dispatcher, "default", "peer-a", "sender", origin, "orig-req-1");
        Assert.AreEqual(MessagePrincipalIdentity.FromSender(MessageEndpointKinds.Agent, "peer-a"), replyCommand.UserId);

        var envelope = new MessageEnvelope
        {
            From = new() { Kind = MessageEndpointKinds.Agent, Id = "sender", WorkspaceId = "default" },
            To = [new() { Kind = MessageEndpointKinds.Agent, Id = "cli-b", WorkspaceId = "default" }],
            ConversationId = origin,
            CausationId = replyCommand.CommandId,
            RoomId = "default",
            Audience = MessageAudiences.Direct,
            Visibility = MessageVisibilities.Private,
            Content = "agent-reply dispatch to cli-b",
            Metadata = new Dictionary<string, string>
            {
                ["source"] = "agent_tool",
                ["tool"] = "send_message",
                ["intent"] = intent,
                ["requires_response"] = execute ? "true" : "false",
            },
        };
        var plan = await new MessageRouter().RouteAsync(envelope, [
            new() { ParticipantId = "cli-b", RoomId = "default", Kind = MessageEndpointKinds.Agent, EndpointId = "cli-b" }
        ]);
        await new MessageFabricStore(db).PersistRouteAsync("default", plan, default);
        var delivery = plan.Deliveries.Single();
        var evt = new InternalEvent
        {
            Type = "message.deliver",
            WorkspaceId = "default",
            AgentId = "cli-b",
            SessionId = origin,
            Payload = new MessageDeliverEventPayload
            {
                WorkspaceId = "default",
                RoomId = "default",
                MessageId = plan.MessageId,
                DeliveryId = delivery.DeliveryId,
                From = envelope.From,
                Target = delivery.Target,
                HandlingMode = delivery.HandlingMode,
                Content = envelope.Content,
                Metadata = envelope.Metadata,
            },
        };

        await dispatcher.HandleAsync(evt);
        await dispatcher.HandleAsync(evt);

        db.ChangeTracker.Clear();
        var storedDelivery = await db.MessageDeliveries.AsNoTracking()
            .SingleAsync(d => d.DeliveryId == delivery.DeliveryId);
        Assert.AreEqual(MessageDeliveryStatuses.Delivered, storedDelivery.Status);

        var commands = await db.ChatExecutionCommands.AsNoTracking().Where(c => c.SessionId == target).ToListAsync();
        Assert.HasCount(execute ? 1 : 0, commands);
        if (execute)
        {
            var command = commands.Single();
            Assert.AreEqual("admin", command.UserId);
            StringAssert.Contains(command.ExecutionProviderJson, "cli:antigravity");
            StringAssert.Contains(command.MetadataJson, "sender");
        }
        Assert.AreEqual(1, await db.ChatMessages.CountAsync(m => m.SessionId == target && m.Content.Contains("agent-reply dispatch to cli-b")));
        Assert.AreEqual(1, await db.ConversationEvents.CountAsync(e => e.ConversationId == origin &&
            e.Type == "message.created" && e.CorrelationId == plan.MessageId));

        if (!execute) return;

        // Multi-hop: cli-b replies back to sender; sender's follow-up back to cli-b unwinds to the verified agent_reply root.
        var followFacts = new Dictionary<string, string>
        {
            ["source"] = "conversation_reply_projection",
            ["intent"] = "agent_reply",
            ["reply_to_message_id"] = plan.MessageId,
            [MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = "true",
            [MessageFabricTurnMetadata.IsIngress] = "true",
            [MessageFabricTurnMetadata.FromKind] = MessageEndpointKinds.Agent,
            [MessageFabricTurnMetadata.FromId] = "cli-b",
            [MessageFabricTurnMetadata.ReplyToMessageId] = plan.MessageId,
            [MessageFabricTurnMetadata.CausationId] = replyCommand.CommandId,
        };
        var peerB = MessagePrincipalIdentity.FromSender(MessageEndpointKinds.Agent, "cli-b");
        await services.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new SubmitTurnCommand(
            origin, "default", peerB, "peer-follow-up", "peer-received-result",
            new RecipientRequest { Type = "agent", AgentIds = ["sender"] },
            [new ContentPart { Type = "text", Text = "cli-b reply" }], followFacts)
            { IsTrustedMessageFabricIngress = true }, default);
        var follow = await db.ChatExecutionCommands.SingleAsync(c => c.UserMessageId == "peer-received-result");
        var resolver = services.GetRequiredService<ICliInboxRouteResolver>();
        var next = new MessageInboxItem
        {
            WorkspaceId = "default",
            From = envelope.From,
            Target = delivery.Target,
            ConversationId = origin,
            CausationId = follow.CommandId,
            DeliveryId = "peer-next",
            MessageId = "peer-next",
            Content = "follow up to cli-b",
            Status = "queued",
        };
        var followRoute = await resolver.ResolveAsync(next, default);
        Assert.IsNotNull(followRoute);
        Assert.AreEqual("admin", followRoute.ActorId);
        Assert.AreEqual(target, followRoute.SessionId);
    }

    [TestMethod]
    public async Task AgentReplyTurnSendMessageToCliRejectsSpoofingCrossWorkspaceAndForeignOwnership()
    {
        using var factory = new CustomWebApplicationFactory();
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var db = services.GetRequiredService<PlatformDbContext>();
        SeedTestLlmProvider(services);

        var origin = await SeedAgentAsync(services, paths, "default", "sender", "admin", cli: false);
        await SeedAgentAsync(services, paths, "default", "peer-a", "admin", cli: false);
        await SeedAgentAsync(services, paths, "default", "cli-b", "admin", cli: true);
        await SeedAgentAsync(services, paths, "default", "api-peer", "admin", cli: false);
        await SeedAgentAsync(services, paths, "other-ws", "cli-other-ws", "admin", cli: true);
        await SeedAgentAsync(services, paths, "other-ws", "peer-other-ws", "admin", cli: false);
        var bobOrigin = await SeedAgentAsync(services, paths, "default", "bob-sender", "bob", cli: false);
        await SeedAgentAsync(services, paths, "default", "bob-peer", "bob", cli: false);
        WriteJson(paths.SystemConfigFile("studio-cli.json"), new[]
        {
            new StudioCliInstallation("default", null, "admin", "antigravity", InstallationId: "desk"),
            new StudioCliInstallation("other-ws", null, "admin", "antigravity", InstallationId: "desk"),
        });

        var dispatcher = services.GetRequiredService<MessageDeliveryDispatcher>();
        var resolver = services.GetRequiredService<ICliInboxRouteResolver>();
        var submit = services.GetRequiredService<ISubmitTurnHandler>();
        var replyCommand = await DispatchAgentReplyAsync(db, dispatcher, "default", "peer-a", "sender", origin, "orig-1");

        MessageInboxItem ItemFor(string senderId, string targetId, string conversationId, string causationId) => new()
        {
            WorkspaceId = "default",
            From = new() { Kind = MessageEndpointKinds.Agent, Id = senderId, WorkspaceId = "default" },
            Target = new() { Kind = MessageEndpointKinds.Agent, Id = targetId, WorkspaceId = "default" },
            ConversationId = conversationId,
            CausationId = causationId,
            DeliveryId = Guid.NewGuid().ToString("N"),
            MessageId = Guid.NewGuid().ToString("N"),
            Content = "check",
            Status = "queued",
        };

        // 0) Built-in API target is unaffected (returns null so normal API routing continues).
        Assert.IsNull(await resolver.ResolveAsync(ItemFor("sender", "api-peer", origin, replyCommand.CommandId), default));

        // 1) Cross-workspace CLI target must be rejected.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-other-ws", origin, replyCommand.CommandId), default));

        // 2) Foreign sender owner ("bob-sender") receiving bob-peer reply cannot use admin's CLI binding.
        var bobReplyCommand = await DispatchAgentReplyAsync(db, dispatcher, "default", "bob-peer", "bob-sender", bobOrigin, "bob-orig");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("bob-sender", "cli-b", bobOrigin, bobReplyCommand.CommandId), default));

        // 3) Foreign peer owner ("bob-peer") replying to admin's sender must be rejected (source peer owner != target CLI owner).
        var foreignPeerReply = await DispatchAgentReplyAsync(db, dispatcher, "default", "bob-peer", "sender", origin, "foreign-peer-orig");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, foreignPeerReply.CommandId), default));

        // 4) Unregistered peer or peer registered only in another workspace must be rejected.
        var unregisteredPeerReply = await DispatchAgentReplyAsync(db, dispatcher, "default", "ghost-peer", "sender", origin, "ghost-orig");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, unregisteredPeerReply.CommandId), default));
        var crossWsPeerReply = await DispatchAgentReplyAsync(db, dispatcher, "default", "peer-other-ws", "sender", origin, "xws-orig");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, crossWsPeerReply.CommandId), default));

        // 5) Stranger user account attempting to spoof agent_reply metadata must be rejected.
        await submit.HandleAsync(new SubmitTurnCommand(
            origin, "default", "stranger", "stranger-ar-req", "stranger-ar-msg",
            new RecipientRequest { Type = "agent", AgentIds = ["sender"] },
            [new ContentPart { Type = "text", Text = "spoof" }],
            new Dictionary<string, string>
            {
                ["source"] = "conversation_reply_projection",
                ["intent"] = "agent_reply",
                ["reply_to_message_id"] = "orig-1",
                [MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = "true",
                [MessageFabricTurnMetadata.IsIngress] = "true",
                [MessageFabricTurnMetadata.FromKind] = MessageEndpointKinds.Agent,
                [MessageFabricTurnMetadata.FromId] = "peer-a",
            }), default);
        var strangerCmd = await db.ChatExecutionCommands.SingleAsync(c => c.UserMessageId == "stranger-ar-msg");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, strangerCmd.CommandId), default));

        // 6) No fabric:* wildcard: non-agent fabric principal or mismatched peer principal must be rejected.
        var userFabricPrincipal = MessagePrincipalIdentity.FromSender(MessageEndpointKinds.User, "external-user");
        await submit.HandleAsync(new SubmitTurnCommand(
            origin, "default", userFabricPrincipal, "fabric-user-req", "fabric-user-msg",
            new RecipientRequest { Type = "agent", AgentIds = ["sender"] },
            [new ContentPart { Type = "text", Text = "spoof" }],
            new Dictionary<string, string>
            {
                ["source"] = "conversation_reply_projection",
                ["intent"] = "agent_reply",
                ["reply_to_message_id"] = "orig-1",
                [MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = "true",
                [MessageFabricTurnMetadata.IsIngress] = "true",
                [MessageFabricTurnMetadata.FromKind] = MessageEndpointKinds.Agent,
                [MessageFabricTurnMetadata.FromId] = "peer-a",
            }) { IsTrustedMessageFabricIngress = true }, default);
        var userFabricCmd = await db.ChatExecutionCommands.SingleAsync(c => c.UserMessageId == "fabric-user-msg");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, userFabricCmd.CommandId), default));

        var wrongPeerPrincipal = MessagePrincipalIdentity.FromSender(MessageEndpointKinds.Agent, "api-peer");
        await submit.HandleAsync(new SubmitTurnCommand(
            origin, "default", wrongPeerPrincipal, "wrong-peer-req", "wrong-peer-msg",
            new RecipientRequest { Type = "agent", AgentIds = ["sender"] },
            [new ContentPart { Type = "text", Text = "spoof" }],
            new Dictionary<string, string>
            {
                ["source"] = "conversation_reply_projection",
                ["intent"] = "agent_reply",
                ["reply_to_message_id"] = "orig-1",
                [MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = "true",
                [MessageFabricTurnMetadata.IsIngress] = "true",
                [MessageFabricTurnMetadata.FromKind] = MessageEndpointKinds.Agent,
                [MessageFabricTurnMetadata.FromId] = "peer-a",
            }) { IsTrustedMessageFabricIngress = true }, default);
        var wrongPeerCmd = await db.ChatExecutionCommands.SingleAsync(c => c.UserMessageId == "wrong-peer-msg");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, wrongPeerCmd.CommandId), default));

        // 7) Forged metadata with matching peer principal but missing durable delivery / mismatched StableMessageFabricId must be rejected.
        var peerAPrincipal = MessagePrincipalIdentity.FromSender(MessageEndpointKinds.Agent, "peer-a");
        await submit.HandleAsync(new SubmitTurnCommand(
            origin, "default", peerAPrincipal, "forged-ar-req", "forged-ar-msg",
            new RecipientRequest { Type = "agent", AgentIds = ["sender"] },
            [new ContentPart { Type = "text", Text = "forged" }],
            new Dictionary<string, string>
            {
                ["source"] = "conversation_reply_projection",
                ["intent"] = "agent_reply",
                ["reply_to_message_id"] = "orig-1",
                [MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = "true",
                [MessageFabricTurnMetadata.IsIngress] = "true",
                [MessageFabricTurnMetadata.FromKind] = MessageEndpointKinds.Agent,
                [MessageFabricTurnMetadata.FromId] = "peer-a",
                [MessageFabricTurnMetadata.MessageId] = "missing-msg",
                [MessageFabricTurnMetadata.DeliveryId] = "missing-dlv",
            }) { IsTrustedMessageFabricIngress = true }, default);
        var forgedCmd = await db.ChatExecutionCommands.SingleAsync(c => c.UserMessageId == "forged-ar-msg");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, forgedCmd.CommandId), default));

        // 7b) Real durable delivery exists, but StableMessageFabricId (UserMessageId) does not match -> rejected.
        var trackedReply = await db.ChatExecutionCommands.SingleAsync(c => c.CommandId == replyCommand.CommandId);
        var originalUserMsgId = trackedReply.UserMessageId;
        trackedReply.UserMessageId = "tampered-user-msg-id";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, replyCommand.CommandId), default));
        trackedReply.UserMessageId = originalUserMsgId;
        await db.SaveChangesAsync();

        // 8) Non-reply agent_message turn must be rejected even if command metadata is forged as agent_reply (DB room_messages still says ask).
        var ordinaryEnvelope = new MessageEnvelope
        {
            From = new() { Kind = MessageEndpointKinds.Agent, Id = "peer-a", WorkspaceId = "default" },
            To = [new() { Kind = MessageEndpointKinds.Agent, Id = "sender", WorkspaceId = "default" }],
            RoomId = "default",
            Audience = MessageAudiences.Direct,
            Visibility = MessageVisibilities.Private,
            Content = "ordinary ask",
            Metadata = new Dictionary<string, string>
            {
                ["source"] = "agent_tool",
                ["tool"] = "send_message",
                ["intent"] = "ask",
                ["requires_response"] = "true",
            },
        };
        var ordinaryPlan = await new MessageRouter().RouteAsync(ordinaryEnvelope, [
            new() { ParticipantId = "sender", RoomId = "default", Kind = MessageEndpointKinds.Agent, EndpointId = "sender" }
        ]);
        await new MessageFabricStore(db).PersistRouteAsync("default", ordinaryPlan, default);
        var ordinaryDelivery = ordinaryPlan.Deliveries.Single();
        await dispatcher.HandleAsync(new InternalEvent
        {
            Type = "message.deliver",
            WorkspaceId = "default",
            AgentId = "sender",
            SessionId = origin,
            Payload = new MessageDeliverEventPayload
            {
                WorkspaceId = "default",
                RoomId = "default",
                MessageId = ordinaryPlan.MessageId,
                DeliveryId = ordinaryDelivery.DeliveryId,
                From = ordinaryEnvelope.From,
                Target = ordinaryDelivery.Target,
                HandlingMode = ordinaryDelivery.HandlingMode,
                Content = ordinaryEnvelope.Content,
                Metadata = ordinaryEnvelope.Metadata,
            },
        });
        db.ChangeTracker.Clear();
        var ordinaryCmd = await db.ChatExecutionCommands
            .SingleAsync(c => c.SessionId == origin && c.MetadataJson != null && c.MetadataJson.Contains(ordinaryDelivery.DeliveryId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, ordinaryCmd.CommandId), default));
        var spoofedMeta = JsonSerializer.Deserialize<Dictionary<string, string>>(ordinaryCmd.MetadataJson!)!;
        spoofedMeta["source"] = "conversation_reply_projection";
        spoofedMeta["intent"] = "agent_reply";
        spoofedMeta["reply_to_message_id"] = "fake-orig";
        spoofedMeta[MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = "true";
        ordinaryCmd.MetadataJson = JsonSerializer.Serialize(spoofedMeta);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, ordinaryCmd.CommandId), default));

        // 9) Tampering with durable delivery status (non-delivered) must be rejected.
        var replyMeta = JsonSerializer.Deserialize<Dictionary<string, string>>(replyCommand.MetadataJson!)!;
        var replyDeliveryId = replyMeta[MessageFabricTurnMetadata.DeliveryId];
        var trackedDelivery = await db.MessageDeliveries.SingleAsync(d => d.DeliveryId == replyDeliveryId);
        var originalStatus = trackedDelivery.Status;
        trackedDelivery.Status = MessageDeliveryStatuses.DeadLetter;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, replyCommand.CommandId), default));
        trackedDelivery.Status = originalStatus;
        await db.SaveChangesAsync();

        // 10) Disabling CLI binding owner or downgrading non-admin owner from Write to Read must revoke immediately.
        var adminUser = await db.AppUsers.SingleAsync(u => u.UserId == "admin");
        adminUser.IsEnabled = false;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, replyCommand.CommandId), default));
        adminUser.IsEnabled = true;
        await db.SaveChangesAsync();

        var defaultWs = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        var memberUser = new PuddingPlatform.Data.Entities.AppUserEntity
        {
            UserId = "member",
            Username = "member",
            Email = "member@example.test",
            UserType = PuddingPlatform.Data.Entities.UserType.SimpleUser,
            IsEnabled = true,
        };
        db.AppUsers.Add(memberUser);
        await db.SaveChangesAsync();
        var membership = new PuddingPlatform.Data.Entities.WorkspaceMemberEntity
        {
            WorkspaceEntityId = defaultWs.Id,
            UserEntityId = memberUser.Id,
            AccessLevel = PuddingPlatform.Data.Entities.WorkspaceAccessPolicy.Write,
        };
        db.WorkspaceMembers.Add(membership);
        await db.SaveChangesAsync();

        var memberOrigin = await SeedAgentAsync(services, paths, "default", "member-sender", "member", cli: false);
        await SeedAgentAsync(services, paths, "default", "member-peer", "member", cli: false);
        await SeedAgentAsync(services, paths, "default", "member-cli", "member", cli: true);
        WriteJson(paths.SystemConfigFile("studio-cli.json"), new[]
        {
            new StudioCliInstallation("default", null, "admin", "antigravity", InstallationId: "desk"),
            new StudioCliInstallation("other-ws", null, "admin", "antigravity", InstallationId: "desk"),
            new StudioCliInstallation("default", null, "member", "antigravity", InstallationId: "desk"),
        });
        var memberReply = await DispatchAgentReplyAsync(db, dispatcher, "default", "member-peer", "member-sender", memberOrigin, "m-orig");
        var memberRoute = await resolver.ResolveAsync(ItemFor("member-sender", "member-cli", memberOrigin, memberReply.CommandId), default);
        Assert.IsNotNull(memberRoute);
        Assert.AreEqual("member", memberRoute.ActorId);

        var trackedMembership = await db.WorkspaceMembers
            .SingleAsync(m => m.WorkspaceEntityId == defaultWs.Id && m.UserEntityId == memberUser.Id);
        trackedMembership.AccessLevel = PuddingPlatform.Data.Entities.WorkspaceAccessPolicy.ReadOnly;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await resolver.ResolveAsync(ItemFor("member-sender", "member-cli", memberOrigin, memberReply.CommandId), default));

        // Sanity: genuine admin agent_reply route resolves cleanly again.
        var restoredRoute = await resolver.ResolveAsync(ItemFor("sender", "cli-b", origin, replyCommand.CommandId), default);
        Assert.IsNotNull(restoredRoute);
        Assert.AreEqual("admin", restoredRoute.ActorId);
    }

    private static void WriteJson(string path, object value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
    }

    private static void SeedTestLlmProvider(IServiceProvider services)
    {
        services.GetRequiredService<ILlmConfigService>().Reload(new PuddingLlmProvidersConfig
        {
            Providers =
            [
                new PuddingLlmProviderConfig
                {
                    ProviderId = "test-provider",
                    Name = "Test Provider",
                    BaseUrl = "https://api.example.test/v1",
                    ApiKey = "test-key",
                    IsEnabled = true,
                    Models =
                    [
                        new PuddingLlmModelConfig
                        {
                            ModelId = "test-model",
                            Name = "test-model",
                            Protocol = "openai",
                            IsDefault = true,
                        },
                    ],
                },
            ],
        });
    }

    [TestMethod]
    [DataRow("admin", true)]
    [DataRow("other", false)]
    public async Task WorkspaceMessage_CliUsesAuthenticatedSenderOnly(string sender, bool valid)
    {
        using var factory = new CustomWebApplicationFactory();
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var target = await SeedAgentAsync(services, paths, "default", "cli", "admin", cli: true);
        WriteJson(paths.SystemConfigFile("studio-cli.json"),
            new[] { new StudioCliInstallation("default", null, "admin", "antigravity", InstallationId: "desk") });
        await VerifyUserDeliveryAsync(services, target, new MessageEnvelope
        {
            RoomId = "default", Audience = MessageAudiences.Direct, Visibility = MessageVisibilities.Private,
            From = new() { Kind = MessageEndpointKinds.User, Id = sender, WorkspaceId = "default" },
            To = [new() { Kind = MessageEndpointKinds.Agent, Id = "cli", WorkspaceId = "default" }],
            Content = "hello",
            Metadata = new Dictionary<string, string>
            {
                ["source"] = "workspace_message_api", ["actor"] = "admin",
                [MessageFabricTurnMetadata.CliDiscussionTaskId] = "forged", ["taskId"] = "forged", ["commentId"] = "c1"
            },
        }, valid);
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public async Task TaskDiscussionInvite_CliUsesVerifiedOwnerAndSkipsStaleApiModel(bool modelOnly, bool valid)
    {
        using var factory = new CustomWebApplicationFactory();
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var target = await SeedAgentAsync(services, paths, "default", "cli", "admin", cli: true);
        if (modelOnly)
        {
            WriteJson(Path.Combine(paths.AgentInstanceRoot("cli"), "manifest.json"), new AgentInstanceManifest
            {
                AgentInstanceId = "cli", WorkspaceId = "default", MainSessionId = target,
                TemplateId = "global:general-assistant", CliModelId = "cli-model",
            });
        }
        var install = modelOnly
            ? new StudioCliInstallation("default", "cli", "admin", "antigravity")
            : new StudioCliInstallation("default", null, "admin", "antigravity", InstallationId: "desk");
        WriteJson(paths.SystemConfigFile("studio-cli.json"), new[] { install });

        db.WorkspaceTasks.Add(new() { WorkspaceId = "default", TaskId = "t1", Title = "讨论" });
        const string original = "    请帮忙核对\r\n\r\n```text\r\n用户消息原文是：\r\n```\r\n";
        db.TaskComments.Add(new()
        {
            WorkspaceId = "default", TaskId = "t1", CommentId = "c1", AuthorId = "admin",
            AuthorKind = TaskCommentAuthorKind.User, Content = original,
        });
        db.TaskPostDetails.Add(new() { CommentId = "c1", Mention = "cli" });
        await db.SaveChangesAsync();
        var envelope = await TaskDiscussionService.ReadInvitationAsync(db, "default", "t1", "c1", "admin", default);
        Assert.IsNotNull(envelope);
        Assert.AreEqual("task_discussion", envelope.Metadata["message_type"]);
        Assert.AreEqual(
            "用户admin在《讨论》给你发送了一条消息。请用 manage_tasks(action=comments, task_id=t1) 阅读，" +
            "用 manage_tasks(action=comment, task_id=t1, reply_to=c1, content=答复) 在原任务下回复。\n" +
            "用户消息原文是：\n\n" + original, envelope.Content);
        Assert.IsNull(await TaskDiscussionService.ReadInvitationAsync(db, "default", "t1", "c1", "other", default));
        if (!valid) envelope = envelope with { Content = "tampered" };
        await VerifyUserDeliveryAsync(services, target, envelope, valid);
    }

    [TestMethod]
    [DataRow("antigravity", TurnTerminalKind.Completed, false)]
    [DataRow("dsh", TurnTerminalKind.Completed, false)]
    [DataRow("dsh", TurnTerminalKind.Completed, true)]
    [DataRow("dsh", TurnTerminalKind.Failed, false)]
    [DataRow("dsh", TurnTerminalKind.Cancelled, false)]
    public async Task TaskDiscussionInvite_OnlySuccessfulStillInvitedCliRepliesOnce(
        string driver, TurnTerminalKind terminal, bool changeRecipient)
    {
        var executor = new DiscussionExecutor(terminal);
        using var factory = new CustomWebApplicationFactory(s =>
        {
            if (driver == "dsh") s.AddSingleton<ITurnExecutor>(executor);
            s.Remove(s.Single(d => d.ImplementationType == typeof(ConversationReplyProjectionWorker)));
        });
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var paths = services.GetRequiredService<PuddingDataPaths>();
        await SeedAgentAsync(services, paths, "default", "cli", "admin", cli: true);
        WriteJson(paths.SystemConfigFile("studio-cli.json"), new[]
        {
            new StudioCliInstallation("default", null, "admin", driver,
                Executable: StudioCliCatalog.ResolveNodeExecutable(), InstallationId: "desk")
        });
        var taskId = Guid.NewGuid().ToString("N");
        db.WorkspaceTasks.Add(new() { WorkspaceId = "default", TaskId = taskId, Title = "测试讨论" });
        await db.SaveChangesAsync();

        using var client = factory.CreateClient();
        JwtHelper.SetBearerToken(client);
        var url = $"/api/workspaces/default/tasks/{taskId}/discussion";
        const string original = "  @DSH 助手 请在这里回复一条消息。\n\n    保留缩进  ";
        using var form = new MultipartFormDataContent
        {
            { new StringContent(original), "content" },
            { new StringContent("cli"), "mention" }
        };
        using var published = await client.PostAsync(url, form);
        Assert.IsTrue(published.IsSuccessStatusCode, await published.Content.ReadAsStringAsync());
        var post = await published.Content.ReadFromJsonAsync<TaskPost>();
        Assert.AreEqual("cli", post!.Mention);
        Assert.AreEqual(original, post.Content);
        var delivery = new TaskCompletionSource<InternalEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = services.GetRequiredService<IInternalEventBus>().SubscribeAsync("message.deliver",
            evt => { delivery.TrySetResult(evt); return Task.CompletedTask; });
        using var invited = await client.PostAsync($"{url}/{post.CommentId}/invite", null);
        Assert.IsTrue(invited.IsSuccessStatusCode, await invited.Content.ReadAsStringAsync());
        var evt = await delivery.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await services.GetRequiredService<MessageDeliveryDispatcher>().HandleAsync(evt);
        var row = await db.MessageDeliveries.AsNoTracking().SingleAsync(d => d.MessageId == post.CommentId);
        Assert.AreEqual(MessageDeliveryStatuses.Delivered, row.Status, row.LastError);

        var lease = await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(1), default);
        Assert.IsNotNull(lease);
        if (driver == "antigravity")
        {
            // M4: even with a configured project and a full assignment grant this must launch in discussion scratch.
            var file = Path.Combine(paths.AgentInstanceRoot("cli"), "manifest.json");
            var manifest = JsonSerializer.Deserialize<AgentInstanceManifest>(File.ReadAllText(file), JsonSerializerOptions.Web)!;
            WriteJson(file, manifest with { CliTaskExecutionMode = "worktree", CliAllowDelegationNativeTools = true });
            services.GetRequiredService<IWorkspaceProjectRootCache>().Set("default", AppContext.BaseDirectory);
            // Exercise the real bridge and hosted process with a local ACP stand-in, never a live account.
            var cwd = Directory.CreateDirectory(Path.Combine(paths.RuntimeRoot, "cli-discussion-work",
                ExternalToolRuntimeBridge.Key(lease.CommandId)));
            File.WriteAllText(Path.Combine(cwd.FullName, "acp"), DiscussionAcp);
        }
        var outcome = await services.GetRequiredService<IExecutionRunCoordinator>().ExecuteAsync(lease, default);
        Assert.AreEqual(terminal, outcome.Terminal.Kind, outcome.Terminal.ErrorMessage);
        if (driver == "dsh")
        {
            Assert.AreEqual(new BridgeOrigin.TaskDiscussion(post.CommentId), executor.Context!.InvocationOrigin);
            Assert.AreEqual(taskId, executor.Context.AcceptedTaskId);
            Assert.IsFalse(executor.Context.IsCliMainSession);
            StringAssert.Contains(executor.Context.MessageText, "用户admin在《测试讨论》给你发送了一条消息。");
            StringAssert.EndsWith(executor.Context.MessageText, "用户消息原文是：\n\n" + original);
            StringAssert.Contains(executor.Context.MessageText, $"manage_tasks(action=comments, task_id={taskId})");
            StringAssert.Contains(executor.Context.MessageText, $"reply_to={post.CommentId}");
        }
        if (changeRecipient)
            await db.TaskPostDetails.Where(d => d.CommentId == post.CommentId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Mention, "someone-else"));
        var worker = new ConversationReplyProjectionWorker(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ConversationReplyProjectionWorker>.Instance);
        Assert.AreEqual(1, await worker.ProjectBatchAsync());
        // Simulate a restart between saving the comment and marking the command projected.
        await db.ChatExecutionCommands.Where(c => c.CommandId == lease.CommandId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ReplyProjectedAt, (long?)null));
        Assert.AreEqual(1, await worker.ProjectBatchAsync());
        var page = await client.GetFromJsonAsync<TaskPostPage>(url);
        if (terminal != TurnTerminalKind.Completed || changeRecipient)
        {
            Assert.HasCount(1, page!.Items);
            return;
        }
        Assert.HasCount(2, page!.Items);
        var reply = page.Items.Last();
        Assert.AreEqual("agent", reply.AuthorKind);
        Assert.AreEqual("cli", reply.AuthorId);
        Assert.AreEqual(post.CommentId, reply.ReplyTo);
        Assert.AreEqual("这是回复", reply.Content);
        Assert.IsNull(reply.Mention);
        if (driver == "antigravity")
        {
            var audit = await db.ConversationEvents.Where(e => e.TurnId == lease.TurnId && e.Type == "cli.hub.call")
                .Select(e => e.Payload).ToListAsync();
            Assert.IsFalse(await db.ConversationEvents.AnyAsync(e => e.TurnId == lease.TurnId && e.Type == "cli.tool.decision"));
            Assert.IsTrue(audit.Any(p => p.Contains("manage_tasks") && p.Contains("TaskCommentDenied")));
            Assert.IsFalse(audit.Any(p => p.Contains(taskId) || p.Contains(post.CommentId) || p.Contains("这是回复")));
        }
    }

    private const string DiscussionAcp = AcpHubFixture.Discovery + """
        let denied;
        const assert = require('node:assert/strict');
        const {createInterface} = require('node:readline');
        const send = obj => console.log(JSON.stringify({jsonrpc:'2.0', ...obj}));
        let mount;
        createInterface({input:process.stdin}).on('line', async line => {
          const {method, id, params} = JSON.parse(line);
          if (method === 'initialize') return send({id, result:{protocolVersion:1}});
          if (!method && id === 100) {
            assert.equal(JSON.parse(line).result.outcome.optionId, 'reject_once');
            return denied();
          }
          if (method === 'session/new' && process.argv.includes('--sandbox')) {
            assert.equal(params.mcpServers.length, 1);
            [mount] = params.mcpServers;
            discoverHub(params.mcpServers);
            return send({id, result:{sessionId:'fresh'}});
          }
          if (method !== 'session/prompt') throw Error(method);
          const prompt = params.prompt[0].text;
          await new Promise(resolve => {
            denied = resolve;
            send({id:100,method:'session/request_permission',params:{sessionId:'fresh',
              options:['allow_once','reject_once'].map(kind=>({kind,optionId:kind})),
              toolCall:{toolCallId:'probe',name:'read_file',rawInput:{Path:'sample.cs'}}}});
          });
          const original = '  @DSH 助手 请在这里回复一条消息。\n\n    保留缩进  ';
          if (!prompt.includes('用户admin在《测试讨论》给你发送了一条消息。') ||
              !prompt.includes('用户消息原文是：\n\n' + original) ||
              /任务讨论邀请|仅参与讨论，未指派执行|task_comment|hub_send_message|公开历史交接/.test(prompt)) throw Error('unexpected prompt');
          const [,task_id,reply_to] = prompt.match(/action=comment, task_id=(\w+), reply_to=(\w+)/);
          const spawnHub = args => require('node:child_process').spawn(mount.command, args, {windowsHide:true});
          let hub = spawnHub(mount.args);
          let lines = createInterface({input:hub.stdout})[Symbol.asyncIterator]();
          async function request(method, params) {
            hub.stdin.write(JSON.stringify({jsonrpc:'2.0',id:1,method,params})+'\n');
            return JSON.parse((await lines.next()).value).result;
          }
          async function call(args) {
            const result = await request('tools/call',{name:'manage_tasks',arguments:{task_id,...args}});
            const text = result.content[0].text;
            return result.isError ? text : JSON.parse(text);
          }
          try {
            assert.deepEqual((await request('tools/list')).tools.map(t=>t.name), ['manage_tasks','ask_user_question']);
            const read = {action:'comments'};
            const write = {action:'comment',reply_to,content:'这是回复'};
            const page = await call(read);
            assert.equal(page.items[0].comment_id, reply_to);
            assert.equal(page.items[0].content, original);
            assert.equal(await call({...read,task_id:'other'}), 'Forbidden');
            assert.equal(await call({...read,workspace_id:'other'}), 'InvalidRequest');
            for (const action of ['assign','create','update','close'])
              assert.equal(await call({action}), 'InvalidRequest');
            assert.equal(await call({...write,task_id:'other'}), 'TaskOutsideTurn');
            assert.equal(await call({...write,reply_to:'other'}), 'TaskCommentDenied');
            assert.equal(await call({...write,content:' '}), 'InvalidRequest');
            const posted = await call(write);
            assert.equal(posted.reply_to, reply_to);
            assert.equal(posted.author_id, 'cli');
            assert.ok(posted.comment_id);
            assert.equal((await call(write)).comment_id, posted.comment_id);
            assert.equal(await call({...write,content:'第二条'}), 'OperationConflict');
            assert.equal((await call(read)).items.at(-1).comment_id, posted.comment_id);
          } finally { hub.stdin.end(); }
          // Changing the MCP discovery flag cannot grant the other Hub commands.
          hub = spawnHub([...mount.args.slice(0,-1), '--assigned-tasks']);
          lines = createInterface({input:hub.stdout})[Symbol.asyncIterator]();
          try {
            for (const name of ['hub_read_inbox','hub_list_peers','hub_send_message','hub_set_wait','hub_board_get','hub_board_put','task_get','task_comment']) {
              const result = await request('tools/call',{name,arguments:{}});
              assert.equal(result.content[0].text, name === 'task_comment' ? 'TaskCommentDenied' : 'Forbidden');
            }
          } finally { hub.stdin.end(); }
          send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
            content:{type:'text',text:'已回复，不应重复发布'}}}});
          send({id,result:{stopReason:'end_turn'}});
        });
        """;

    private sealed class DiscussionExecutor(TurnTerminalKind terminal) : ITurnExecutor
    {
        public TurnExecutionContext? Context { get; private set; }

        public async IAsyncEnumerable<TurnExecutionEvent> ExecuteAsync(TurnExecutionContext context,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Context = context;
            await Task.Yield();
            var info = terminal switch
            {
                TurnTerminalKind.Failed => TurnTerminalInfo.Failure("cli.unavailable", "private diagnostic"),
                TurnTerminalKind.Cancelled => TurnTerminalInfo.Cancelled(),
                _ => TurnTerminalInfo.Success("这是回复", null)
            };
            yield return new("done", "turn." + terminal.ToString().ToLowerInvariant(), 1,
                JsonSerializer.SerializeToElement(new { }), true, info);
        }
    }

    private static CustomWebApplicationFactory TaskDeliveryFactory(ITurnExecutor? executor = null)
    {
        var factory = new CustomWebApplicationFactory(s =>
        {
            // Control the boundary between publishing the message and committing its binding.
            s.Remove(s.Single(d => d.ImplementationType == typeof(TaskDispatcher)));
            if (executor != null) s.AddSingleton(executor);
        });
        factory.RegisterWorkspaceTestAdmin();
        return factory;
    }

    private static async Task<string> SeedTaskRecipientAsync(IServiceProvider services, bool direct = false)
    {
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var session = await SeedAgentAsync(services, paths, "default", "cli", "admin", cli: true);
        if (direct)
            WriteJson(Path.Combine(paths.AgentInstanceRoot("cli"), "manifest.json"), new AgentInstanceManifest
            {
                AgentInstanceId = "cli", WorkspaceId = "default", MainSessionId = session,
                TemplateId = "global:general-assistant", CliModelId = "cli-model",
            });
        WriteJson(paths.SystemConfigFile("studio-cli.json"), new[] { direct
            ? new StudioCliInstallation("default", "cli", "admin", "antigravity")
            : new StudioCliInstallation("default", null, "admin", "antigravity", InstallationId: "desk") });
        return session;
    }

    private static async Task<WorkspaceTask> ReserveTaskAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<PlatformDbContext>();
        var id = Guid.NewGuid().ToString("N");
        db.WorkspaceTasks.Add(new()
        {
            WorkspaceId = "default", TaskId = id, Title = "核实派单 " + id, Status = WorkspaceTaskStatus.Ready
        });
        await db.SaveChangesAsync();
        return await services.GetRequiredService<TaskCommandService>()
            .ApplyCommandAsync("default", id, TaskCommand.Assign, 1, "cli", updatedBy: "admin");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TaskAssignment_CliDeliversIndependentSystemTurnsOnce(bool direct)
    {
        var executor = new DiscussionExecutor(TurnTerminalKind.Completed);
        using var factory = TaskDeliveryFactory(executor);
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var session = await SeedTaskRecipientAsync(services, direct);
        var dispatcher = services.GetRequiredService<MessageDeliveryDispatcher>();
        using var sender = ActivatorUtilities.CreateInstance<TaskDispatcher>(services);
        var deliveries = new List<InternalEvent>();
        using var subscription = services.GetRequiredService<IInternalEventBus>().SubscribeAsync("message.deliver",
            evt => { deliveries.Add(evt); return Task.CompletedTask; });
        var first = await ReserveTaskAsync(services);
        var second = await ReserveTaskAsync(services);
        Assert.AreEqual(2, await sender.ProcessOnceAsync(default));
        Assert.HasCount(2, deliveries);
        // An unrelated delivery in the same room must not scoop up a task as a batch extra.
        var extras = await new MessageFabricStore(db).ClaimBatchAsync(new MessageClaimRequest
        {
            WorkspaceId = "default", RoomId = "default", ExecutionId = "other-background-delivery",
            Endpoint = new() { Kind = MessageEndpointKinds.Agent, Id = "cli", WorkspaceId = "default" }
        }, 9);
        Assert.IsEmpty(extras);
        foreach (var evt in deliveries)
        {
            var payload = (MessageDeliverEventPayload)evt.Payload!;
            await dispatcher.HandleAsync(evt);
            await dispatcher.HandleAsync(evt);
            var row = await db.MessageDeliveries.AsNoTracking().SingleAsync(d => d.DeliveryId == payload.DeliveryId);
            Assert.AreEqual(MessageDeliveryStatuses.Delivered, row.Status, row.LastError);
            Assert.AreEqual(1, row.AttemptCount);
        }
        var commands = await db.ChatExecutionCommands.AsNoTracking().Where(c => c.SessionId == session).ToListAsync();
        Assert.HasCount(2, commands);
        foreach (var task in new[] { first, second })
        {
            var command = commands.Single(c => c.MetadataJson!.Contains(task.TaskId));
            Assert.AreEqual("admin", command.UserId);
            StringAssert.Contains(command.ExecutionProviderJson, "cli:antigravity");
            var facts = JsonSerializer.Deserialize<Dictionary<string, string>>(command.MetadataJson!)!;
            Assert.AreEqual(MessageEndpointKinds.System, facts[MessageFabricTurnMetadata.FromKind]);
            Assert.AreEqual(TaskInstructionEnvelope.FromSystemId, facts[MessageFabricTurnMetadata.FromId]);
            Assert.AreEqual(task.TaskId, facts["task_id"]);
            Assert.AreEqual(task.ActiveAssignmentId, facts["assignment_id"]);
            Assert.AreEqual(task.ActiveAssignmentId, facts[MessageFabricTurnMetadata.CliAssignmentId]);
            Assert.AreEqual("3", facts["expected_version"]);
            Assert.IsFalse(facts.ContainsKey(MessageFabricTurnMetadata.CliDiscussionTaskId));
        }
        var lease = await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(1), default);
        Assert.IsNotNull(lease);
        var outcome = await services.GetRequiredService<IExecutionRunCoordinator>().ExecuteAsync(lease, default);
        Assert.AreEqual(TurnTerminalKind.Completed, outcome.Terminal.Kind, outcome.Terminal.ErrorMessage);
        Assert.IsInstanceOfType<BridgeOrigin.TaskAssignment>(executor.Context!.InvocationOrigin);
        var accepted = new[] { first, second }.Single(t => t.TaskId == executor.Context.AcceptedTaskId);
        Assert.AreEqual(new BridgeOrigin.TaskAssignment(accepted.ActiveAssignmentId!), executor.Context.InvocationOrigin);
        Assert.IsFalse(executor.Context.IsCliMainSession);
        StringAssert.Contains(executor.Context.MessageText, "核实派单");
    }

    private static async Task<(InternalEvent Event, long OutboxId, string DeliveryId)> PublishTaskAsync(
        IServiceProvider services, string change = "")
    {
        var task = await ReserveTaskAsync(services);
        var db = services.GetRequiredService<PlatformDbContext>();
        var outbox = await db.TaskDispatchOutbox.AsNoTracking().SingleAsync(o => o.TaskId == task.TaskId);
        var instruction = TaskDispatchSerialization.Deserialize(outbox.EnvelopePayload);
        var envelope = (instruction with { ExpectedVersion = task.Version + 1 }).ToMessageEnvelope();
        envelope = change switch
        {
            "message" => envelope with { MessageId = "task-" + Guid.NewGuid().ToString("N") },
            "sender" => envelope with { From = envelope.From with { Id = "other-system" } },
            "content" => envelope with { Content = "unauthorized instruction" },
            "metadata" => envelope with { Metadata = new Dictionary<string, string>(envelope.Metadata) { ["actor"] = "admin" } },
            "key" => envelope with { Metadata = new Dictionary<string, string>(envelope.Metadata) { ["dispatch_idempotency_key"] = "other" } },
            "canonical" => envelope with { Metadata = new Dictionary<string, string>(envelope.Metadata)
                { [MessageDeliveryPolicy.CanonicalTurnMetadataKey] = "true" } },
            _ => envelope
        };
        var published = new TaskCompletionSource<InternalEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = services.GetRequiredService<IInternalEventBus>().SubscribeAsync("message.deliver",
            evt => { published.TrySetResult(evt); return Task.CompletedTask; });
        var sent = await services.GetRequiredService<IMessageSystem>().SendAsync(envelope);
        return (await published.Task.WaitAsync(TimeSpan.FromSeconds(5)), outbox.Id, sent.DeliveryIds.Single());
    }

    [TestMethod]
    public async Task TaskAssignment_RetriesBeforeBindingAndDeduplicatesAfterAcceptance()
    {
        using var factory = TaskDeliveryFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        await SeedTaskRecipientAsync(services);
        var db = services.GetRequiredService<PlatformDbContext>();
        var dispatcher = services.GetRequiredService<MessageDeliveryDispatcher>();
        var (evt, outbox, id) = await PublishTaskAsync(services);
        var delivery = db.MessageDeliveries.AsNoTracking().Where(d => d.DeliveryId == id);
        await dispatcher.HandleAsync(evt);
        Assert.AreEqual(MessageDeliveryStatuses.Retrying, (await delivery.SingleAsync()).Status);
        Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync());
        await services.GetRequiredService<TaskDispatchOutboxStore>().CompleteDispatchAsync(outbox, id);
        await delivery.ExecuteUpdateAsync(s => s.SetProperty(d => d.AvailableAt, (long?)null));
        await dispatcher.HandleAsync(evt);
        Assert.AreEqual(MessageDeliveryStatuses.Delivered, (await delivery.SingleAsync()).Status);
        var command = await db.ChatExecutionCommands.AsNoTracking().SingleAsync();
        // Simulate losing the ACK after SubmitTurn committed its command.
        await delivery.ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, MessageDeliveryStatuses.Retrying)
            .SetProperty(d => d.AckAt, (long?)null));
        await dispatcher.HandleAsync(evt);
        var replay = await delivery.SingleAsync();
        Assert.AreEqual(3, replay.AttemptCount);
        Assert.AreEqual(MessageDeliveryStatuses.Delivered, replay.Status, replay.LastError);
        Assert.AreEqual(command.CommandId, (await db.ChatExecutionCommands.AsNoTracking().SingleAsync()).CommandId);
    }

    [TestMethod]
    [DataRow("message")]
    [DataRow("sender")]
    [DataRow("content")]
    [DataRow("metadata")]
    [DataRow("canonical")]
    [DataRow("key")]
    [DataRow("released")]
    [DataRow("reassigned")]
    [DataRow("cancelled")]
    [DataRow("foreign-workspace")]
    [DataRow("foreign-attempt")]
    [DataRow("stale-version")]
    [DataRow("terminal-task")]
    [DataRow("foreign-target")]
    [DataRow("unbound")]
    [DataRow("dead-outbox")]
    [DataRow("frozen")]
    [DataRow("reclaimed")]
    [DataRow("disabled")]
    [DataRow("foreign-owner")]
    public async Task TaskAssignment_RejectsUnverifiedDelivery(string change)
    {
        using var factory = TaskDeliveryFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var paths = services.GetRequiredService<PuddingDataPaths>();
        await SeedTaskRecipientAsync(services);
        var (evt, outbox, id) = await PublishTaskAsync(services, change);
        await services.GetRequiredService<TaskDispatchOutboxStore>().CompleteDispatchAsync(outbox, id);
        switch (change)
        {
            case "released":
                await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.ReleasedAtUtc, DateTimeOffset.UtcNow));
                break;
            case "reassigned":
                await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.ActiveAssignmentId, "new-assignment"));
                break;
            case "cancelled":
                await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AssignmentAttemptStatus.Cancelled));
                break;
            case "foreign-workspace":
                await db.RoomMessages.ExecuteUpdateAsync(s => s.SetProperty(m => m.WorkspaceId, "other"));
                break;
            case "foreign-attempt":
                await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.WorkspaceId, "other"));
                break;
            case "stale-version":
                await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Version, t => t.Version + 1));
                break;
            case "terminal-task":
                await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkspaceTaskStatus.Cancelled));
                break;
            case "foreign-target":
                await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.AgentId, "other-agent"));
                break;
            case "unbound":
                await db.TaskExecutionBindings.ExecuteUpdateAsync(s => s.SetProperty(b => b.DeliveryId, "other-delivery"));
                break;
            case "dead-outbox":
                await db.TaskDispatchOutbox.ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, TaskDispatchOutboxStatuses.Dead));
                break;
            case "frozen" or "reclaimed" or "disabled" or "foreign-owner":
                var file = Path.Combine(paths.AgentInstanceRoot("cli"), "manifest.json");
                var manifest = JsonSerializer.Deserialize<AgentInstanceManifest>(File.ReadAllText(file), JsonSerializerOptions.Web)!;
                WriteJson(file, manifest with
                {
                    IsFrozen = change == "frozen", IsEnabled = change != "disabled",
                    ReclaimedAtUtc = change == "reclaimed" ? DateTimeOffset.UtcNow : null,
                    CliBinding = change == "foreign-owner" ? new("desk", "other") : manifest.CliBinding
                });
                break;
        }
        var delivery = db.MessageDeliveries.AsNoTracking().Where(d => d.DeliveryId == id);
        await delivery.ExecuteUpdateAsync(s => s.SetProperty(d => d.AttemptCount, 2));
        await services.GetRequiredService<MessageDeliveryDispatcher>().HandleAsync(evt);
        var row = await delivery.SingleAsync();
        Assert.AreEqual(MessageDeliveryStatuses.DeadLetter, row.Status, change + ": " + row.LastError);
        Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync(), change);
    }

    [TestMethod]
    public async Task TaskAssignment_PreviousAttemptCannotUseNewGrantToSameAgent()
    {
        using var factory = TaskDeliveryFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        await SeedTaskRecipientAsync(services);
        var (_, outbox, id) = await PublishTaskAsync(services);
        await services.GetRequiredService<TaskDispatchOutboxStore>().CompleteDispatchAsync(outbox, id);
        var current = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
        var previous = Guid.NewGuid().ToString("N");
        var board = new TaskDiscussionService(services.GetRequiredService<IDbContextFactory<PlatformDbContext>>());
        await services.GetRequiredService<ITaskDiscussion>().SetPeerAccessAsync(
            "default", current.TaskId, "cli", "manager", true, default);
        Assert.IsNull((await board.GetPeerCardAsync("default", current.TaskId, "cli", current.TaskId, default, previous)).Card);
        Assert.IsNull(await services.GetRequiredService<TaskAgentCommandService>().ClaimPeerAsync("default", "cli",
            current.TaskId, current.Version, "session", "run", null, null, default, previous));
        await Assert.ThrowsAsync<TaskStoreException>(() => board.PostPeerAsync(
            "default", current.TaskId, "cli", "stale", "comment", default, previous));
        Assert.IsFalse(await db.TaskComments.AnyAsync());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TaskAssignment_IsolatedCliCanClaimOnlyLiveAssignment(bool releasedBeforeExecution)
    {
        using var factory = TaskDeliveryFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var session = await SeedTaskRecipientAsync(services);
        WriteJson(paths.SystemConfigFile("studio-cli.json"), new[]
        {
            new StudioCliInstallation("default", null, "admin", "antigravity",
                Executable: StudioCliCatalog.ResolveNodeExecutable(), InstallationId: "desk")
        });
        var (evt, outbox, id) = await PublishTaskAsync(services);
        // 单卡提交验收需要验收标准（gate 契约），种卡时补上。
        await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.AcceptanceCriteria, "确认交付"));
        await services.GetRequiredService<TaskDispatchOutboxStore>().CompleteDispatchAsync(outbox, id);
        await services.GetRequiredService<MessageDeliveryDispatcher>().HandleAsync(evt);
        var lease = await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(1), default);
        Assert.IsNotNull(lease);
        if (releasedBeforeExecution)
            await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.ReleasedAtUtc, DateTimeOffset.UtcNow));
        // Local ACP stand-in uses the real hosted bridge, MCP process, pipe and task services.
        db.RuntimeActivities.Add(new()
        {
            ActivityId = Guid.NewGuid().ToString("N"), TraceId = "probe-transport", WorkspaceId = "default",
            SessionId = session, Component = "llm_gateway", Status = "failed", ErrorCode = "transport.connect_failed",
            StartedAtUtc = DateTimeOffset.UtcNow.ToString("O"), ErrorMessage = "Bearer private-test-value"
        });
        await db.SaveChangesAsync();
        var cwd = Directory.CreateDirectory(Path.Combine(paths.RuntimeRoot, "cli-assignment-work",
            ExternalToolRuntimeBridge.Key(lease.CommandId)));
        File.WriteAllText(Path.Combine(cwd.FullName, "acp"), AssignmentAcp);
        var outcome = await services.GetRequiredService<IExecutionRunCoordinator>().ExecuteAsync(lease, default);
        var binding = await db.TaskExecutionBindings.AsNoTracking().SingleAsync();
        if (releasedBeforeExecution)
        {
            Assert.AreEqual(TurnTerminalKind.Failed, outcome.Terminal.Kind);
            Assert.IsNull(binding.ExecutionId);
            Assert.IsFalse(await db.ConversationEvents.AnyAsync(e => e.Type == "cli.hub.call"));
            return;
        }
        Assert.AreEqual(TurnTerminalKind.Completed, outcome.Terminal.Kind, outcome.Terminal.ErrorMessage);
        Assert.AreEqual(lease.RunId, binding.ExecutionId);
        Assert.AreEqual(session, binding.SessionId);
        var task = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
        Assert.AreEqual(WorkspaceTaskStatus.InProgress, task.Status);
        Assert.IsNotNull(task.CurrentGateRunId, "单卡提交验收应排队 gate run");
        Assert.IsTrue(await db.TaskComments.AsNoTracking().AnyAsync(c => c.Content == "已认领"));
        Assert.IsFalse(await db.ConversationEvents.AnyAsync(e => e.Type == "cli.hub.call" &&
            e.Payload.Contains("task_read_diagnostics")), "诊断查询和拒绝都不能追加审计事件");
    }

    [TestMethod]
    public void TaskAssignment_ModeAndTimeoutRespectExplicitLimits()
    {
        var agent = new AgentInstanceManifest();
        Assert.AreEqual(CliTaskExecutionMode.None, TaskAssignmentGuardrailContext.Resolve(agent));
        agent = agent with { CliAllowDelegationReadOnly = true };
        Assert.AreEqual(CliTaskExecutionMode.ReadOnly, TaskAssignmentGuardrailContext.Resolve(agent));
        agent = agent with { CliAllowDelegationNativeTools = true };
        Assert.AreEqual(CliTaskExecutionMode.Worktree, TaskAssignmentGuardrailContext.Resolve(agent));
        Assert.AreEqual(CliTaskExecutionMode.Worktree, TaskAssignmentGuardrailContext.Resolve(new() { Lifecycle = "TaskBound" }));
        foreach (var mode in new[] { "none", "", "invalid" })
            Assert.AreEqual(CliTaskExecutionMode.None, TaskAssignmentGuardrailContext.Resolve(agent with { CliTaskExecutionMode = mode }));
        Assert.AreEqual(CliTaskExecutionMode.ReadOnly, TaskAssignmentGuardrailContext.Resolve(agent with { CliTaskExecutionMode = "readonly" }));
        var origin = new BridgeOrigin.TaskAssignment("grant");
        Assert.AreEqual(600, StudioRuntimeBridgeFactory.TimeoutFor(origin, null).TotalSeconds);
        Assert.AreEqual(600, StudioRuntimeBridgeFactory.TimeoutFor(origin, 900).TotalSeconds);
        Assert.AreEqual(30, StudioRuntimeBridgeFactory.TimeoutFor(origin, 30).TotalSeconds);
        Assert.AreEqual(180, StudioRuntimeBridgeFactory.TimeoutFor(new BridgeOrigin.TaskDiscussion("c"), null).TotalSeconds);
    }

    private static string? InspectTask(string root, string category, string? path = null, string? command = null,
        bool write = true, string[][]? scopes = null) =>
        TaskAssignmentGuardrailContext.Evaluate(new(root, write, () => ValueTask.CompletedTask)
            { TaskMode = write ? CliTaskExecutionMode.Worktree : CliTaskExecutionMode.ReadOnly },
            new(category, "test", path, command, root), scopes ?? []);

    [TestMethod]
    public void TaskAssignment_M1RejectsMainAndSiblingCheckouts()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var tree = root.CreateSubdirectory("task").FullName;
            Assert.IsNull(InspectTask(tree, "write", "local.cs"));
            Assert.IsNotNull(InspectTask(tree, "write", Path.Combine(root.FullName, "main.cs")));
            Assert.IsNotNull(InspectTask(tree, "write", Path.Combine(root.FullName, "task2", "new.cs")));
            Assert.IsNotNull(InspectTask(tree, "write", Path.Combine(Path.GetPathRoot(tree)!, "Windows", "new.cs")));
            Assert.IsNotNull(InspectTask(tree, "read", "../main.cs"));
            Assert.IsNotNull(InspectTask(tree, "write"));
            Assert.IsNotNull(InspectTask(tree, "write", "."));
            Assert.IsNotNull(InspectTask(tree, "write", "file.cs:stream"));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task TaskAssignment_RejectsLinkedAncestorOfNewFile()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var tree = root.CreateSubdirectory("task").FullName;
            var link = Path.Combine(tree, "redirect");
            var target = root.CreateSubdirectory("other").FullName;
            if (OperatingSystem.IsWindows())
                await RunLocalAsync(tree, StudioCliCatalog.ResolveNodeExecutable(), "-e",
                    "require('node:fs').symlinkSync(process.argv[1],'redirect','junction')", target);
            else Directory.CreateSymbolicLink(link, target);
            try
            {
                Assert.IsTrue(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
                Assert.IsNotNull(InspectTask(tree, "write", "redirect/new/file.cs"));
                Assert.IsNotNull(InspectTask(tree, "list", "redirect"));
            }
            finally { Directory.Delete(link); }
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void TaskAssignment_M2CredentialsBlockedForEveryCategory()
    {
        var root = Path.GetTempPath();
        Assert.IsNull(InspectTask(root, "read", "ToolPackages/security.json"));
        foreach (var path in new[] { "config/security.json", "CONFIG/llm.providers.json", "config/search.providers.json",
            "config/studio-cli.json", "src/.ssh/id_rsa", ".ssh", "cli-session-bindings/data", "pudding_platform.db",
            "cache.sqlite-wal", ".env", ".git/config", @"config\.\security.json" })
        {
            foreach (var category in new[] { "read", "list", "write" })
                Assert.IsNotNull(InspectTask(root, category, path), category + " " + path);
            Assert.IsNotNull(InspectTask(root, "shell", command: "cat " + path), path);
        }
    }

    [TestMethod]
    public void TaskAssignment_CommandsAndScopesFailClosed()
    {
        var root = Path.GetTempPath();
        string[][] scopes = [["src/**", "Tests"], ["src/one", "Tests/a.cs"]];
        Assert.IsNull(InspectTask(root, "write", "src/one/file.cs", scopes: scopes));
        Assert.IsNull(InspectTask(root, "write", "Tests/a.cs", scopes: scopes));
        Assert.IsNull(InspectTask(root, "read", "other/file.cs", scopes: scopes));
        foreach (var path in new[] { "src/one2/file.cs", "Tests/a.csx", "src/one/../two.cs", "other/file.cs" })
            Assert.IsNotNull(InspectTask(root, "write", path, scopes: scopes), path);
        foreach (var command in new[] { "git push", "git -C D:/main push", "git reset --hard", "git checkout main",
            "git status && git push", "git status\nshutdown /s", "format C:", "diskpart", "rm -rf /", "shutdown /r",
            "Get-Content $env:API_KEY", "cat ../file", "cat file > other", "git add other.cs", "dotnet test ../main.csproj",
            "dotnet build -o D:/other", "dotnet test --logger trx", "echo > file", "rg --pre secret", "" })
            Assert.IsNotNull(InspectTask(root, "shell", command: command, scopes: scopes), command);
        foreach (var command in new[] { "git status", "git log --oneline", "git diff", "Get-Content src/file.cs", "rg Foo src/file.cs" })
            Assert.IsNull(InspectTask(root, "shell", command: command, write: false), command);
        foreach (var command in new[] { "git add src/one/file.cs", "git commit -m \"fix tests\"", "npm test",
            "dotnet build", "dotnet test --no-build", "dotnet test Tests/a.csproj --no-restore" })
        {
            Assert.IsNull(InspectTask(root, "shell", command: command, scopes: scopes), command);
            Assert.IsNotNull(InspectTask(root, "shell", command: command, write: false), command);
        }
        Assert.IsNotNull(InspectTask(root, "write", "ok.cs", write: false));
        Assert.IsNotNull(InspectTask(root, "network", "ok.cs"));
    }

    private static async Task RunLocalAsync(string directory, string file, params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo(file)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.AreEqual(0, process.ExitCode, await error + await output);
    }

    [TestMethod]
    public async Task TaskAssignment_NoWritableDshWithoutUnrestrictedIndependentCheckout()
    {
        using var factory = TaskDeliveryFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var session = await SeedTaskRecipientAsync(services);
        var db = services.GetRequiredService<PlatformDbContext>();
        var task = await ReserveTaskAsync(services);
        var project = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(paths.AgentInstanceRoot("cli"), "manifest.json");
            var agent = JsonSerializer.Deserialize<AgentInstanceManifest>(File.ReadAllText(file), JsonSerializerOptions.Web)!
                with { CliTaskExecutionMode = "worktree" };
            WriteJson(file, agent);
            WriteJson(paths.SystemConfigFile("studio-cli.json"), new[]
                { new StudioCliInstallation("default", null, "admin", "dsh", InstallationId: "desk") });
            var catalog = services.GetRequiredService<StudioCliCatalog>();
            var binding = catalog.Resolve("default", "cli", "admin");
            var turn = new BridgeTurn(new("default", "cli", "admin", session, binding.ProviderId, binding.Revision),
                "turn", "cmd", "run", new BridgeOrigin.TaskAssignment(task.ActiveAssignmentId!), task.TaskId);
            var lease = new ExecutionLease("cmd", "worker", "default", session, turn.TurnId, "run", 1,
                DateTimeOffset.UtcNow.AddMinutes(1)) { TraceId = null };
            var mailbox = new StudioCliPeerMailbox(turn, catalog, services.GetRequiredService<IServiceScopeFactory>(), lease);
            async Task<CliTaskExecutionMode> Effective(string? root)
            {
                services.GetRequiredService<IWorkspaceProjectRootCache>().Set("default", root);
                var context = new TaskAssignmentGuardrailContext(turn, root, mailbox);
                await using var area = await context.AcquireAsync(services, agent, paths, "cmd", default);
                Assert.IsFalse(area.IsolatedWorktree);
                return area.TaskMode;
            }
            Assert.AreEqual(CliTaskExecutionMode.None, await Effective(null));
            Assert.AreEqual(CliTaskExecutionMode.None, await Effective(paths.RuntimeRoot));
            Assert.AreEqual(CliTaskExecutionMode.ReadOnly, await Effective(project.FullName));
            project.CreateSubdirectory(".git");
            var plan = JsonSerializer.Serialize(new TaskWritePlan(null, ["src"], null, null), JsonSerializerOptions.Web);
            await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.WritePlanJson, plan));
            Assert.AreEqual(CliTaskExecutionMode.ReadOnly, await Effective(project.FullName));
        }
        finally { project.Delete(true); }
    }

    [TestMethod]
    public async Task Friction_CodexHub_ChecksThreadBeforeInput_ReloadsOnceAndFailsClosed()
    {
        await RunLocalAsync(Path.Combine(AppContext.BaseDirectory, "Tools", "StudioCliAgents"),
            StudioCliCatalog.ResolveNodeExecutable(), "--input-type=module", "-e", """
            import assert from 'node:assert/strict';
            import {ensureHubReady,openCodexTransport,codexTurn} from './codex-turn.mjs';
            import {mkdtempSync,writeFileSync,unlinkSync,rmdirSync} from 'node:fs';
            import {tmpdir} from 'node:os';
            import {join} from 'node:path';
            const signal = new AbortController().signal;
            const status = tools => ({data:[{name:'puddinghub',tools:Object.fromEntries(tools.map(t=>[t,{}]))}]});
            const ready = status(['hub_whoami','hub_read_inbox','hub_list_peers','hub_set_wait','hub_send_message','ask_user_question',
              'hub_peek_peer','hub_steer_peer',
              'hub_board_get','hub_board_put','hub_subscribe','hub_unsubscribe','hub_list_subscriptions']);
            const empty = status(['send_message']);
            const waits = [], calls = [];
            const clock = {wait: async ms => waits.push(ms)};
            const rpc = {call: async (method,params) => {
              calls.push(method);
              if (method === 'config/mcpServer/reload') return {};
              assert.equal(params.serverName,'puddinghub');
              assert.equal(params.threadId,'bound');
              return ready;
            }};
            await ensureHubReady(rpc,'bound',{},signal,clock);
            assert.deepEqual(calls,['mcpServerStatus/list']);
            assert.deepEqual(waits,[]);
            calls.length = 0;
            await assert.rejects(ensureHubReady(rpc,'bound',{manageTasks:true},signal,clock), /cli.hub_unavailable/);
            assert.deepEqual(waits,[100,200,300]);
            assert.equal(calls.filter(m=>m==='config/mcpServer/reload').length,1);
            await ensureHubReady({call:async()=>status(['task_get','task_comments','task_claim','task_comment','task_submit_verification','manage_tasks','task_read_diagnostics','publish_artifact','ask_user_question'])},
              'bound',{taskAssignment:true},signal,{wait:()=>assert.fail()});
            await ensureHubReady({call:async()=>status(['manage_tasks','ask_user_question'])},
              'bound',{taskDiscussion:true},signal,{wait:()=>assert.fail()});
            const {hubToolNames,acpHubTools} = await import('./pudding-hub.mjs');
            assert.deepEqual(hubToolNames({taskDiscussion:true}).sort(), ['ask_user_question','manage_tasks']);
            for (const mode of [{},{assignedTasks:true},{taskDiscussion:true},{manageTasks:true},{manageAgents:true}]) {
              assert.ok(!hubToolNames(mode).includes('task_read_diagnostics'));
              assert.ok(!acpHubTools(mode).has('puddinghub/task_read_diagnostics'));
            }
            assert.ok(acpHubTools({taskAssignment:true}).has('puddinghub/task_read_diagnostics'));
            for (const mode of [{taskAssignment:true},{assignedTasks:true}])
              assert.ok(acpHubTools(mode).has('puddinghub/publish_artifact'));
            for (const mode of [{},{taskDiscussion:true},{manageTasks:true}])
              assert.ok(!hubToolNames(mode).includes('publish_artifact'));
            await assert.rejects(ensureHubReady({call:()=>new Promise(()=>{})},'bound',{},signal,{timeoutMs:10}),
              /cli.hub_unavailable/);
            const cancel = new AbortController();
            cancel.abort();
            await assert.rejects(ensureHubReady(rpc,'bound',{},cancel.signal),{name:'AbortError'});

            const cwd = mkdtempSync(join(tmpdir(),'hub-guard-'));
            const id = '00000000-0000-0000-0000-000000000001';
            const path = join(cwd,'rollout-'+id+'.jsonl');
            writeFileSync(path,'');
            try {
              for (const mode of ['start','resume','unavailable','disabled']) {
                let reloaded = false, sent = 0, probes = 0, closed = false;
                const open = args => openCodexTransport(args, async ({onEvent}) => ({
                  close(){closed=true;},
                  async call(method,params) {
                    if (method==='thread/start'||method==='thread/resume') return {thread:{id,path}};
                    if (method==='mcpServerStatus/list') {
                      probes++;
                      assert.equal(params.threadId,id);
                      if (mode==='resume' && !reloaded) throw Error('not ready');
                      return mode==='unavailable' || !reloaded ? empty : ready;
                    }
                    if (method==='config/mcpServer/reload') {
                      assert.equal(reloaded,false);
                      reloaded = true;
                      return {};
                    }
                    assert.equal(method,'turn/start');
                    assert.equal(reloaded,mode!=='disabled');
                    sent++;
                    onEvent('item/completed',{threadId:id,item:{type:'agentMessage',text:'ok'}});
                    onEvent('turn/completed',{threadId:id,turn:{id:'turn',status:'completed'}});
                  }
                }));
                const result = codexTurn({cwd,tools:[],signal,hubPipe:mode==='disabled'?null:'pudding-hub-'+'a'.repeat(40),
                  session:mode==='resume'?{handle:id,stateDirectory:cwd}:null},'test',open);
                if (mode==='unavailable') await assert.rejects(result,/cli.hub_unavailable/);
                else await result;
                assert.equal(sent,mode==='unavailable'?0:1);
                assert.equal(probes,mode==='disabled'?0:mode==='unavailable'?4:2);
                assert.ok(closed);
              }
            } finally {unlinkSync(path);rmdirSync(cwd);}
            """);
    }

    [TestMethod]
    public async Task TaskAssignment_CodexAndDshPoliciesCannotInheritFull()
    {
        await RunLocalAsync(Path.Combine(AppContext.BaseDirectory, "Tools", "StudioCliAgents"),
            StudioCliCatalog.ResolveNodeExecutable(), "--input-type=module", "-e", """
            import assert from 'node:assert/strict';
            import {codexPolicy, codexTurn} from './codex-turn.mjs';
            import {mkdtempSync,writeFileSync,unlinkSync,rmdirSync} from 'node:fs';
            import {tmpdir} from 'node:os';
            import {join} from 'node:path';
            import {dshPermissionArgs} from './providers.mjs';
            for (const level of ['none', 'readonly', 'worktree']) {
              const opts = {taskAssignment:true,peerReply:true,permissionMode:'task-'+level,
                peerNativeTools:level==='worktree',peerReadOnly:level==='readonly'};
              const sandbox = level==='worktree' ? 'workspace-write' : 'read-only';
              const policy = codexPolicy(opts);
              assert.equal(policy.sandbox, sandbox);
              assert.equal(policy.approvalPolicy, level==='none'?'never':'untrusted');
              assert.equal(policy.disableShell, level==='none');
              assert.deepEqual(dshPermissionArgs(opts), ['--permission-mode',sandbox,'--approval-policy','never']);
              assert.equal(codexPolicy({...opts, permissionMode:'full'}).sandbox, 'read-only');
              assert.equal(dshPermissionArgs({...opts,peerNativeTools:false})[1], 'read-only');
              assert.equal(dshPermissionArgs({...opts,permissionMode:'full'})[1], 'read-only');
              const cwd = mkdtempSync(join(tmpdir(),'codex-assignment-'));
              const handle = '00000000-0000-0000-0000-000000000001';
              const path = join(cwd,'rollout-'+handle+'.jsonl');
              writeFileSync(path,'');
              try {
                const reviews = [];
                await codexTurn({...opts, cwd, tools:[], signal:new AbortController().signal,
                  session:{handle,stateDirectory:cwd,taskAssignment:true},
                  requestTool:async (id,tool,args)=>{
                    assert.equal(tool,'studio_native_tool');
                    reviews.push(args);
                    return {allowed:args.category==='shell' ? args.command==='git status' : args.path===join(cwd,'ok.cs')};
                  }}, 'test', async ({onEvent,onRequest})=>({
                    close(){},
                    async call(method,params) {
                      if (method==='thread/resume') {
                        assert.equal(params.sandbox,sandbox);
                        assert.equal(params.approvalPolicy,policy.approvalPolicy);
                        assert.equal(params.config['features.shell_tool'],level!=='none');
                        assert.equal(params.config['features.apps'],false);
                        assert.equal(params.config['features.plugins'],false);
                        return {thread:{id:handle,path}};
                      }
                      assert.equal(method,'turn/start');
                      const base = {threadId:handle};
                      const shell = await onRequest('item/commandExecution/requestApproval',
                        {...base,itemId:'shell',cwd,command:['pwsh','-Command','git status']});
                      assert.equal(shell.decision,level==='none'?'decline':'accept');
                      const wrapped = await onRequest('item/commandExecution/requestApproval',
                        {...base,itemId:'wrapped',cwd,command:String.raw`"C:\\Users\\test\\AppData\\Local\\Microsoft\\WindowsApps\\pwsh.exe" -NoProfile -Command 'git status'`});
                      assert.equal(wrapped.decision,level==='none'?'decline':'accept');
                      assert.equal(reviews.at(-1).command,'git status');
                      const file = await onRequest('item/fileChange/requestApproval',{...base,itemId:'write',path:'ok.cs'});
                      assert.equal(file.decision,level==='worktree'?'accept':'decline');
                      onEvent('item/started',{...base,item:{id:'move',type:'fileChange',
                        changes:[{path:'ok.cs',kind:{movePath:'forbidden.cs'}}]}});
                      const move = await onRequest('item/fileChange/requestApproval',{...base,itemId:'move'});
                      assert.equal(move.decision,'decline');
                      if (level==='worktree') assert.equal(reviews.at(-1).path,join(cwd,'forbidden.cs'));
                      onEvent('item/completed',{...base,item:{type:'agentMessage',text:'ok'}});
                      onEvent('turn/completed',{...base,turn:{id:'turn',status:'completed'}});
                    }
                  }));
                assert.equal(reviews[0].command,'git status');
              } finally { unlinkSync(path); rmdirSync(cwd); }
            }
            """);
    }

    [TestMethod]
    [DataRow("readonly", "")]
    [DataRow("worktree", "reassign")]
    [DataRow("worktree", "release")]
    [DataRow("worktree", "emergency")]
    [DataRow("worktree", "downgrade")]
    [DataRow("worktree", "module")]
    [DataRow("worktree", "account")]
    [DataRow("worktree", "full")]
    [DataRow("worktree", "fullTemporary")]
    public async Task TaskAssignment_M3LiveNativeReviewAndAudit(string mode, string revoke)
    {
        using var factory = TaskDeliveryFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var paths = services.GetRequiredService<PuddingDataPaths>();
        await SeedTaskRecipientAsync(services);
        var file = Path.Combine(paths.AgentInstanceRoot("cli"), "manifest.json");
        var manifest = JsonSerializer.Deserialize<AgentInstanceManifest>(File.ReadAllText(file), JsonSerializerOptions.Web)!;
        WriteJson(file, manifest with { CliTaskExecutionMode = mode });
        WriteJson(paths.SystemConfigFile("studio-cli.json"), new[]
        {
            new StudioCliInstallation("default", null, "admin", "antigravity",
                Executable: StudioCliCatalog.ResolveNodeExecutable(), InstallationId: "desk")
        });
        var root = Directory.CreateTempSubdirectory("assignment-");
        try
        {
            var project = root.CreateSubdirectory("repo").FullName;
            var ready = Path.Combine(root.FullName, "ready");
            var resume = Path.Combine(root.FullName, "resume");
            await File.WriteAllTextAsync(Path.Combine(project, "acp"),
                "const probe = " + JsonSerializer.Serialize(new { mode, project, ready, resume }) + ";\n" + ReviewAcp);
            await File.WriteAllTextAsync(Path.Combine(project, "sample.cs"), "sample");
            if (mode == "worktree")
            {
                await RunLocalAsync(project, "git", "init", "-q");
                await RunLocalAsync(project, "git", "config", "core.longpaths", "true");
                await RunLocalAsync(project, "git", "add", "acp", "sample.cs");
                await RunLocalAsync(project, "git", "-c", "user.name=test", "-c", "user.email=test@example.invalid",
                    "-c", "commit.gpgSign=false", "commit", "-qm", "base");
            }
            services.GetRequiredService<IWorkspaceProjectRootCache>().Set("default", project);
            var (evt, outbox, id) = await PublishTaskAsync(services);
            await services.GetRequiredService<TaskDispatchOutboxStore>().CompleteDispatchAsync(outbox, id);
            await services.GetRequiredService<MessageDeliveryDispatcher>().HandleAsync(evt);
            var lease = await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(2), default);
            Assert.IsNotNull(lease);
            var card = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
            var plan = JsonSerializer.Serialize(new TaskWritePlan(null, ["sample.cs"], null, null), JsonSerializerOptions.Web);
            await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.WritePlanJson, plan));
            var run = services.GetRequiredService<IExecutionRunCoordinator>().ExecuteAsync(lease, default);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!run.IsCompleted && !File.Exists(ready)) await Task.Delay(30, wait.Token);
            if (!run.IsCompleted)
            {
                switch (revoke)
                {
                    case "full":
                    case "fullTemporary":
                        services.GetRequiredService<IAgentAccessLevelService>().Set("cli", AgentAccessLevel.Full,
                            revoke == "full" ? null : AgentAccessLevelService.TemporaryGrantDuration);
                        break;
                    case "release":
                        await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.ReleasedAtUtc, DateTimeOffset.UtcNow));
                        break;
                    case "reassign":
                        await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.AgentId, "other"));
                        break;
                    case "emergency":
                        services.GetRequiredService<IRuntimeControlService>().SetMode(RuntimeExecutionMode.EmergencyStopping, "test");
                        break;
                    case "module":
                        db.TaskModules.Add(new() { WorkspaceId = "default", ModuleId = "restricted", Name = "scope",
                            DefaultWriteScopesJson = """["other"]""" });
                        await db.SaveChangesAsync();
                        await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.ModuleId, "restricted"));
                        break;
                    case "account":
                        await db.AppUsers.Where(u => u.UserId == "admin").ExecuteUpdateAsync(s => s.SetProperty(u => u.IsEnabled, false));
                        break;
                    case "downgrade":
                        WriteJson(file, manifest with { CliTaskExecutionMode = "none" });
                        break;
                }
                await File.WriteAllTextAsync(resume, "go");
            }
            var outcome = await run.WaitAsync(TimeSpan.FromSeconds(30));
            var entries = await db.ConversationEvents.AsNoTracking()
                .Where(e => e.TurnId == lease.TurnId && e.Type == "cli.tool.decision")
                .OrderBy(e => e.Sequence).Select(e => e.Payload).ToListAsync();
            Assert.AreEqual(TurnTerminalKind.Completed, outcome.Terminal.Kind, outcome.Terminal.ErrorMessage + string.Join("\n", entries));
            Assert.IsTrue(File.Exists(ready));
            var area = File.ReadAllText(ready);
            Assert.AreEqual("sample", File.ReadAllText(Path.Combine(project, "sample.cs")));
            Assert.AreEqual(mode == "worktree" ? "changed" : "sample", File.ReadAllText(Path.Combine(area, "sample.cs")));
            var decisions = entries.Select(p => JsonSerializer.Deserialize<JsonElement>(p)).ToArray();
            foreach (var item in decisions)
            {
                Assert.AreEqual("TaskAssignment", item.GetProperty("origin").GetString());
                Assert.AreEqual(card.TaskId, item.GetProperty("taskId").GetString());
                Assert.AreEqual(card.ActiveAssignmentId, item.GetProperty("assignmentId").GetString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(item.GetProperty("reason").GetString()));
                Assert.IsTrue(item.TryGetProperty("targetPath", out _));
                Assert.IsTrue(item.TryGetProperty("category", out _));
                Assert.IsTrue(item.TryGetProperty("toolName", out _));
            }
            var granted = revoke is "full" or "fullTemporary";
            Assert.AreEqual("auto", decisions[4].GetProperty("accessMode").GetString());
            Assert.AreEqual("git status", decisions[4].GetProperty("command").GetString());
            Assert.AreEqual("None", decisions[4].GetProperty("gate").GetString());
            if (granted) Assert.AreEqual(revoke, decisions[^1].GetProperty("accessMode").GetString());
            CollectionAssert.AreEqual(new[] { "allow_once", "deny", "deny", "deny", "allow_once",
                mode == "worktree" ? "allow_once" : "deny", granted ? "allow_once" : "deny",
                granted || revoke is "" or "module" ? "allow_once" : "deny" },
                decisions.Select(d => d.GetProperty("decision").GetString()).ToArray(), string.Join("\n", entries));
            var activity = await db.ConversationEvents.AsNoTracking().Where(e => e.TurnId == lease.TurnId)
                .Select(e => new { e.Type, e.Payload }).ToListAsync();
            Assert.IsFalse(activity.Any(e => e.Type is "approval.requested" or "approval.resolved"));
            Assert.IsTrue(activity.Any(e => e.Type == BridgeEventTypes.ThinkingDelta),
                string.Join(", ", activity.Select(e => e.Type)));
        }
        finally
        {
            // Git marks object files read-only on Windows.
            foreach (var item in root.EnumerateFiles("*", SearchOption.AllDirectories)) item.IsReadOnly = false;
            root.Delete(true);
        }
    }

    private static async Task<string> RunLocalOutputAsync(string directory, string file, params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo(file)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.AreEqual(0, process.ExitCode, await error + await output);
        return (await output).Trim();
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TaskAssignment_ResidentWorktreeLifecycle_RetainsModifiedAndCleansEmpty(bool modify)
    {
        using var factory = TaskDeliveryFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var paths = services.GetRequiredService<PuddingDataPaths>();
        await SeedTaskRecipientAsync(services);
        var file = Path.Combine(paths.AgentInstanceRoot("cli"), "manifest.json");
        var manifest = JsonSerializer.Deserialize<AgentInstanceManifest>(File.ReadAllText(file), JsonSerializerOptions.Web)!;
        WriteJson(file, manifest with { CliTaskExecutionMode = "worktree" });
        WriteJson(paths.SystemConfigFile("studio-cli.json"), new[]
        {
            new StudioCliInstallation("default", null, "admin", "antigravity",
                Executable: StudioCliCatalog.ResolveNodeExecutable(), InstallationId: "desk")
        });
        var root = Directory.CreateTempSubdirectory("resident-wt-");
        try
        {
            var project = root.CreateSubdirectory("repo").FullName;
            var capture = Path.Combine(root.FullName, "capture.json");
            string[] docs = ["code_map.md", "a.md", "b.md", "c.md"];
            await File.WriteAllTextAsync(Path.Combine(project, "acp"),
                "const probe = " + JsonSerializer.Serialize(new { modify, project, capture, docs }) + ";\n" + ResidentLifecycleAcp);
            await File.WriteAllTextAsync(Path.Combine(project, "sample.cs"), "original");
            var source = Directory.CreateDirectory(Path.Combine(project, "Source"));
            foreach (var doc in docs)
                await File.WriteAllTextAsync(Path.Combine(source.FullName, doc), doc);
            await RunLocalAsync(project, "git", "init", "-q");
            await RunLocalAsync(project, "git", "config", "core.longpaths", "true");
            await RunLocalAsync(project, "git", "add", "acp", "sample.cs", "Source");
            await RunLocalAsync(project, "git", "-c", "user.name=test", "-c", "user.email=test@example.invalid",
                "-c", "commit.gpgSign=false", "commit", "-qm", "base");
            services.GetRequiredService<IWorkspaceProjectRootCache>().Set("default", project);

            var (evt, outbox, id) = await PublishTaskAsync(services);
            await services.GetRequiredService<TaskDispatchOutboxStore>().CompleteDispatchAsync(outbox, id);
            await services.GetRequiredService<MessageDeliveryDispatcher>().HandleAsync(evt);
            var lease = await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(2), default);
            Assert.IsNotNull(lease);
            var card = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
            var expectedBranch = TaskCrewWorktrees.BuildTaskBranchName(card.TaskId, card.ActiveAssignmentId!);

            var outcome = await services.GetRequiredService<IExecutionRunCoordinator>().ExecuteAsync(lease, default);
            Assert.AreEqual(TurnTerminalKind.Completed, outcome.Terminal.Kind, outcome.Terminal.ErrorMessage);
            Assert.IsTrue(File.Exists(capture));
            var info = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(capture));
            var worktreeDir = info.GetProperty("cwd").GetString()!;
            var promptBranch = info.GetProperty("branch").GetString()!;
            Assert.AreNotEqual(Path.GetFullPath(project), Path.GetFullPath(worktreeDir));
            Assert.AreEqual(expectedBranch, promptBranch);

            var reads = (await db.ConversationEvents.AsNoTracking()
                .Where(e => e.TurnId == lease.TurnId && e.Type == BridgeEventTypes.ToolCallFinished)
                .OrderBy(e => e.Sequence).Select(e => e.Payload).ToListAsync())
                .Select(p => JsonSerializer.Deserialize<JsonElement>(p))
                .Where(p => p.GetProperty("name").GetString() == "read_file").ToArray();
            CollectionAssert.AreEqual(docs, reads.Select(p => p.GetProperty("output").GetString()).ToArray());
            foreach (var read in reads)
            {
                Assert.AreEqual(0, read.GetProperty("durationMs").GetInt32());
                Assert.AreEqual(0, read.GetProperty("exitCode").GetInt32());
            }

            var binding = await db.TaskExecutionBindings.AsNoTracking().SingleAsync();
            Assert.AreEqual(worktreeDir, binding.Worktree);
            Assert.AreEqual(expectedBranch, binding.Branch);
            // Main repo stays clean in both modes.
            Assert.AreEqual("original", await File.ReadAllTextAsync(Path.Combine(project, "sample.cs")));
            Assert.AreEqual("", await RunLocalOutputAsync(project, "git", "status", "--porcelain"));

            if (modify)
            {
                Assert.IsTrue(Directory.Exists(worktreeDir), "Modified worktree must remain after turn exit.");
                Assert.AreEqual("modified-by-resident", await File.ReadAllTextAsync(Path.Combine(worktreeDir, "sample.cs")));
                Assert.AreEqual(expectedBranch,
                    await RunLocalOutputAsync(project, "git", "branch", "--list", expectedBranch, "--format=%(refname:short)"));
            }
            else
            {
                Assert.IsTrue(Directory.Exists(worktreeDir), "Clean slot should stay warm.");
                Assert.AreEqual("", await RunLocalOutputAsync(worktreeDir, "git", "branch", "--show-current"));
                Assert.AreEqual("", await RunLocalOutputAsync(worktreeDir, "git", "status", "--porcelain"));
                Assert.AreEqual("", await RunLocalOutputAsync(project, "git", "branch", "--list", expectedBranch));
                Assert.Contains(worktreeDir.Replace('\\', '/'),
                    (await RunLocalOutputAsync(project, "git", "worktree", "list", "--porcelain")).Replace('\\', '/'),
                    StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            foreach (var item in root.EnumerateFiles("*", SearchOption.AllDirectories)) item.IsReadOnly = false;
            root.Delete(true);
        }
    }

    [TestMethod]
    public async Task TaskAssignment_NonGitProjectDegradesToReadOnlyAndCorruptGitFailsClosed()
    {
        using var factory = TaskDeliveryFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var session = await SeedTaskRecipientAsync(services);
        var task = await ReserveTaskAsync(services);
        var file = Path.Combine(paths.AgentInstanceRoot("cli"), "manifest.json");
        var agent = JsonSerializer.Deserialize<AgentInstanceManifest>(File.ReadAllText(file), JsonSerializerOptions.Web)!
            with { CliTaskExecutionMode = "worktree" };
        WriteJson(file, agent);
        var catalog = services.GetRequiredService<StudioCliCatalog>();
        var binding = catalog.Resolve("default", "cli", "admin");
        var turn = new BridgeTurn(new("default", "cli", "admin", session, binding.ProviderId, binding.Revision),
            "turn", "cmd", "run", new BridgeOrigin.TaskAssignment(task.ActiveAssignmentId!), task.TaskId);
        var lease = new ExecutionLease("cmd", "worker", "default", session, turn.TurnId, "run", 1,
            DateTimeOffset.UtcNow.AddMinutes(1)) { TraceId = null };
        var mailbox = new StudioCliPeerMailbox(turn, catalog, services.GetRequiredService<IServiceScopeFactory>(), lease);

        var root = Directory.CreateTempSubdirectory("nongit-");
        try
        {
            // 1) Plain non-Git project directory degrades to ReadOnly (no writable host fallback).
            var plain = root.CreateSubdirectory("plain").FullName;
            await File.WriteAllTextAsync(Path.Combine(plain, "readme.md"), "hello");
            services.GetRequiredService<IWorkspaceProjectRootCache>().Set("default", plain);
            var ctx1 = new TaskAssignmentGuardrailContext(turn, plain, mailbox);
            await using (var area = await ctx1.AcquireAsync(services, agent, paths, "cmd1", default))
            {
                Assert.AreEqual(CliTaskExecutionMode.ReadOnly, area.TaskMode);
                Assert.IsFalse(area.IsolatedWorktree);
                Assert.IsNull(area.Branch);
                Assert.IsNull(TaskAssignmentGuardrailContext.Evaluate(area, new("read", "read_file", "readme.md", null, area.Directory), []));
                Assert.IsNotNull(TaskAssignmentGuardrailContext.Evaluate(area, new("write", "edit_file", "readme.md", null, area.Directory), []));
            }

            // 2) Corrupt/empty .git directory fails closed instead of falling back to writable directory.
            var corrupt = root.CreateSubdirectory("corrupt").FullName;
            Directory.CreateDirectory(Path.Combine(corrupt, ".git"));
            services.GetRequiredService<IWorkspaceProjectRootCache>().Set("default", corrupt);
            var ctx2 = new TaskAssignmentGuardrailContext(turn, corrupt, mailbox);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ctx2.AcquireAsync(services, agent, paths, "cmd2", default));
        }
        finally
        {
            foreach (var item in root.EnumerateFiles("*", SearchOption.AllDirectories)) item.IsReadOnly = false;
            root.Delete(true);
        }
    }

    [TestMethod]
    public async Task TaskAssignment_CrewCliEntersTaskAssignmentWithScopesWorktreeAndReclaim()
    {
        using var factory = TaskDeliveryFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var paths = services.GetRequiredService<PuddingDataPaths>();
        WriteJson(paths.SystemConfigFile("studio-cli.json"), new[]
        {
            new StudioCliInstallation("default", null, "admin", "antigravity",
                Executable: StudioCliCatalog.ResolveNodeExecutable(), InstallationId: "desk")
        });

        var root = Directory.CreateTempSubdirectory("crew-cli-");
        try
        {
            var project = root.CreateSubdirectory("repo").FullName;
            var capture = Path.Combine(root.FullName, "crew-capture.json");
            Directory.CreateDirectory(Path.Combine(project, "src"));
            await File.WriteAllTextAsync(Path.Combine(project, "acp"),
                "const probe = " + JsonSerializer.Serialize(new { project, capture }) + ";\n" + CrewAssignmentAcp);
            await File.WriteAllTextAsync(Path.Combine(project, "src", "work.cs"), "before");
            await File.WriteAllTextAsync(Path.Combine(project, "outside.cs"), "keep");
            await RunLocalAsync(project, "git", "init", "-q");
            await RunLocalAsync(project, "git", "config", "core.longpaths", "true");
            await RunLocalAsync(project, "git", "add", "acp", "src/work.cs", "outside.cs");
            await RunLocalAsync(project, "git", "-c", "user.name=test", "-c", "user.email=test@example.invalid",
                "-c", "commit.gpgSign=false", "commit", "-qm", "base");
            services.GetRequiredService<IWorkspaceProjectRootCache>().Set("default", project);

            using var screenshot = new SkiaSharp.SKBitmap(80, 32);
            screenshot.Erase(SkiaSharp.SKColors.RoyalBlue);
            using var picture = SkiaSharp.SKImage.FromBitmap(screenshot);
            using var png = picture.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            using var input = new MemoryStream(png.ToArray());
            var artifact = await services.GetRequiredService<VisionArtifactStorageService>()
                .SaveAsync("default", input, "image/png");
            var pictureLink = $"/api/workspaces/default/vision-artifacts/{artifact.ArtifactId}";

            // Create parent task and spawn a CLI crew worker with explicit Crew.WriteScopes = ["src"].
            var taskId = Guid.NewGuid().ToString("N");
            db.WorkspaceTasks.Add(new()
            {
                WorkspaceId = "default", TaskId = taskId, Title = "施工队卡 " + taskId, Description = $"![预期]({pictureLink})",
                Status = WorkspaceTaskStatus.Ready, AcceptanceCriteria = "验证施工队交付"
            });
            await db.SaveChangesAsync();

            var crewService = services.GetRequiredService<ITaskCrewAgentService>();
            var principal = new CrewPrincipal("default", "lead", "admin");
            var spawned = await crewService.SpawnAsync(principal, taskId, "spawn-cli-crew", [new CrewWorker
            {
                Name = "CliCoder", RoleTag = "coder", CliDriver = "antigravity", WriteScopes = ["src"]
            }], default);
            var crewId = spawned.Spawned.Single().AgentId;
            StringAssert.StartsWith(crewId, "crew.");

            // Assign task to crew.* and dispatch via real TaskDispatcher + MessageDeliveryDispatcher.
            var assigned = await services.GetRequiredService<TaskCommandService>()
                .ApplyCommandAsync("default", taskId, TaskCommand.Assign, 1, crewId, updatedBy: "admin");
            using var sender = ActivatorUtilities.CreateInstance<TaskDispatcher>(services);
            // PublishAsync dispatches subscribers on the thread pool after persisting the event.
            var deliveries = new System.Collections.Concurrent.ConcurrentQueue<InternalEvent>();
            var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sub = await services.GetRequiredService<IInternalEventBus>().SubscribeAsync("message.deliver",
                evt => { deliveries.Enqueue(evt); delivered.TrySetResult(); return Task.CompletedTask; });
            Assert.AreEqual(1, await sender.ProcessOnceAsync(default));
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.HasCount(1, deliveries);
            var dispatcher = services.GetRequiredService<MessageDeliveryDispatcher>();
            await dispatcher.HandleAsync(deliveries.Single());

            db.ChangeTracker.Clear();
            var deliveryRow = await db.MessageDeliveries.AsNoTracking().SingleAsync();
            Assert.AreEqual(MessageDeliveryStatuses.Delivered, deliveryRow.Status, deliveryRow.LastError);
            var cmd = await db.ChatExecutionCommands.AsNoTracking().SingleAsync();
            Assert.AreEqual("admin", cmd.UserId);
            StringAssert.Contains(cmd.ExecutionProviderJson, "cli:antigravity");
            var facts = JsonSerializer.Deserialize<Dictionary<string, string>>(cmd.MetadataJson!)!;
            Assert.AreEqual(assigned.ActiveAssignmentId, facts[MessageFabricTurnMetadata.CliAssignmentId]);

            // Execute the crew CLI turn end-to-end.
            var lease = await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(2), default);
            Assert.IsNotNull(lease);
            var outcome = await services.GetRequiredService<IExecutionRunCoordinator>().ExecuteAsync(lease, default);
            Assert.AreEqual(TurnTerminalKind.Completed, outcome.Terminal.Kind, outcome.Terminal.ErrorMessage);

            var expectedBranch = TaskCrewWorktrees.BuildTaskBranchName(taskId, assigned.ActiveAssignmentId!);
            var info = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(capture));
            var worktreeDir = info.GetProperty("cwd").GetString()!;
            Assert.AreNotEqual(Path.GetFullPath(project), Path.GetFullPath(worktreeDir));
            Assert.AreEqual(expectedBranch, info.GetProperty("branch").GetString());

            // Verify single-card tools worked and backfilled worktree/branch.
            db.ChangeTracker.Clear();
            var binding = await db.TaskExecutionBindings.AsNoTracking().SingleAsync();
            Assert.AreEqual(worktreeDir, binding.Worktree);
            Assert.AreEqual(expectedBranch, binding.Branch);
            // A background sweep must not reclaim an assignment before its task is terminal.
            await services.GetRequiredService<TaskCrewWorktrees>().ReclaimClosedAsync(default);
            Assert.IsTrue(Directory.Exists(worktreeDir));
            var replies = await db.TaskComments.AsNoTracking().Where(c => c.AuthorId == crewId).Select(c => c.Content).ToListAsync();
            Assert.HasCount(2, replies);
            Assert.IsTrue(replies.All(c => c.Contains("](/api/workspaces/default/vision-artifacts/vision-")));
            Assert.IsTrue(replies.Any(c => c.StartsWith("施工队已完成 ![图 1](") && c.EndsWith(" 请复核")));

            // Verify Crew.WriteScopes enforced: outside.cs denied, src/work.cs allowed.
            var decisions = (await db.ConversationEvents.AsNoTracking()
                .Where(e => e.TurnId == lease.TurnId && e.Type == "cli.tool.decision")
                .OrderBy(e => e.Sequence).Select(e => e.Payload).ToListAsync())
                .Select(p => JsonSerializer.Deserialize<JsonElement>(p)).ToArray();
            Assert.IsTrue(decisions.Any(d => d.GetProperty("targetPath").GetString() == "outside.cs" &&
                d.GetProperty("decision").GetString() == "deny"), "Write outside Crew.WriteScopes must be denied.");
            Assert.IsTrue(decisions.Any(d => d.GetProperty("targetPath").GetString() == "src/work.cs" &&
                d.GetProperty("decision").GetString() == "allow_once"), "Write inside Crew.WriteScopes must be allowed.");

            // Verify worktree + branch retained after turn exit and main repo untouched.
            Assert.IsTrue(Directory.Exists(worktreeDir));
            Assert.AreEqual("before", await File.ReadAllTextAsync(Path.Combine(project, "src", "work.cs")));
            Assert.AreEqual("", await RunLocalOutputAsync(project, "git", "status", "--porcelain"));
            Assert.AreEqual("crew-updated", await RunLocalOutputAsync(project, "git", "show", expectedBranch + ":src/work.cs"));

            // Verify FleetStatusReader sees the crew's worktree/branch and Reclaim path has zero regression:
            // dirty file blocks reclaim (WorktreeBusy); once clean, reclaim removes checkout and retains committed branch.
            var draft = Path.Combine(worktreeDir, "uncommitted.txt");
            await File.WriteAllTextAsync(draft, "wip");
            var blocked = await crewService.ReclaimAsync(principal, null, [crewId], "check-dirty", force: true, default);
            Assert.HasCount(1, blocked.Skipped);
            Assert.AreEqual("WorktreeBusy", blocked.Skipped[0].Reason);
            Assert.IsTrue(File.Exists(draft));

            File.Delete(draft);
            var reclaimed = await crewService.ReclaimAsync(principal, null, [crewId], "done", force: false, default);
            Assert.IsEmpty(reclaimed.Skipped);
            Assert.HasCount(1, reclaimed.Reclaimed);
            Assert.AreEqual(1, reclaimed.Reclaimed[0].ReleasedWorktrees);
            Assert.IsTrue(Directory.Exists(worktreeDir));
            Assert.AreEqual("", await RunLocalOutputAsync(worktreeDir, "git", "branch", "--show-current"));
            Assert.AreEqual("", await RunLocalOutputAsync(worktreeDir, "git", "status", "--porcelain"));
            Assert.AreEqual("crew-updated", await RunLocalOutputAsync(project, "git", "show", expectedBranch + ":src/work.cs"));
        }
        finally
        {
            foreach (var item in root.EnumerateFiles("*", SearchOption.AllDirectories)) item.IsReadOnly = false;
            root.Delete(true);
        }
    }

    [TestMethod]
    [DataRow("unbound")]
    [DataRow("content")]
    [DataRow("reclaimed")]
    [DataRow("foreign-owner")]
    public async Task TaskAssignment_CrewCliRejectsSpoofedOrUnboundDelivery(string change)
    {
        using var factory = TaskDeliveryFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var paths = services.GetRequiredService<PuddingDataPaths>();
        WriteJson(paths.SystemConfigFile("studio-cli.json"), new[]
        {
            new StudioCliInstallation("default", null, "admin", "antigravity",
                Executable: StudioCliCatalog.ResolveNodeExecutable(), InstallationId: "desk")
        });
        var taskId = Guid.NewGuid().ToString("N");
        db.WorkspaceTasks.Add(new() { WorkspaceId = "default", TaskId = taskId, Title = "校验施工队 " + taskId, Status = WorkspaceTaskStatus.Ready });
        await db.SaveChangesAsync();
        var crewService = services.GetRequiredService<ITaskCrewAgentService>();
        var spawned = await crewService.SpawnAsync(new("default", "lead", "admin"), taskId, "spawn-sec", [new CrewWorker
        {
            Name = "SecCoder", RoleTag = "coder", CliDriver = "antigravity", WriteScopes = ["src"]
        }], default);
        var crewId = spawned.Spawned.Single().AgentId;
        var assigned = await services.GetRequiredService<TaskCommandService>()
            .ApplyCommandAsync("default", taskId, TaskCommand.Assign, 1, crewId, updatedBy: "admin");
        var outbox = await db.TaskDispatchOutbox.AsNoTracking().SingleAsync(o => o.TaskId == taskId);
        var instruction = TaskDispatchSerialization.Deserialize(outbox.EnvelopePayload);
        var envelope = (instruction with { ExpectedVersion = assigned.Version + 1 }).ToMessageEnvelope();
        if (change == "content")
            envelope = envelope with { Content = "tampered crew instruction" };
        var published = new TaskCompletionSource<InternalEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = services.GetRequiredService<IInternalEventBus>().SubscribeAsync("message.deliver",
            evt => { published.TrySetResult(evt); return Task.CompletedTask; });
        var sent = await services.GetRequiredService<IMessageSystem>().SendAsync(envelope);
        var evt = await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var deliveryId = sent.DeliveryIds.Single();
        if (change != "unbound")
            await services.GetRequiredService<TaskDispatchOutboxStore>().CompleteDispatchAsync(outbox.Id, deliveryId);
        if (change is "reclaimed" or "foreign-owner")
        {
            var file = Path.Combine(paths.AgentInstanceRoot(crewId), "manifest.json");
            var manifest = JsonSerializer.Deserialize<AgentInstanceManifest>(File.ReadAllText(file), JsonSerializerOptions.Web)!;
            WriteJson(file, manifest with
            {
                ReclaimedAtUtc = change == "reclaimed" ? DateTimeOffset.UtcNow : null,
                CliBinding = change == "foreign-owner" ? new("desk", "other") : manifest.CliBinding
            });
        }
        var delivery = db.MessageDeliveries.AsNoTracking().Where(d => d.DeliveryId == deliveryId);
        await delivery.ExecuteUpdateAsync(s => s.SetProperty(d => d.AttemptCount, 2));
        await services.GetRequiredService<MessageDeliveryDispatcher>().HandleAsync(evt);
        var row = await delivery.SingleAsync();
        Assert.AreEqual(MessageDeliveryStatuses.DeadLetter, row.Status, change + ": " + row.LastError);
        Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync(), change);
    }

    private const string ResidentLifecycleAcp = AcpHubFixture.Discovery + """
        const assert = require('node:assert/strict');
        const fs = require('node:fs');
        const docs = probe.docs.map(file => require('node:path').resolve('Source',file));
        // Check the new checkout at process entry, before discovery or any permission round trip.
        for (const path of docs) assert.ok(fs.existsSync(path));
        const {createInterface} = require('node:readline');
        const send = obj => console.log(JSON.stringify({jsonrpc:'2.0', ...obj}));
        const options = ['allow_once','reject_once'].map(kind=>({kind,optionId:kind}));
        let next = 100, done, mount;
        async function review(name, rawInput, toolCallId) {
          const id = ++next;
          send({id,method:'session/request_permission',params:{sessionId:'fresh',options,
            toolCall:{toolCallId:toolCallId ?? 'review-'+id,name,rawInput}}});
          return await new Promise(resolve=>{done=resolve});
        }
        createInterface({input:process.stdin}).on('line',async line=>{
          const {method,id,params,result} = JSON.parse(line);
          if (!method) return done(result.outcome.optionId);
          if (method==='initialize') return send({id,result:{protocolVersion:1}});
          if (method==='session/new') {
            [mount] = params.mcpServers;
            discoverHub(params.mcpServers);
            return send({id,result:{sessionId:'fresh'}});
          }
          assert.equal(method,'session/prompt');
          const prompt = params.prompt[0].text;
          const [,taskId] = prompt.match(/核实派单 ([0-9a-f]{32})/);
          const [,branch] = prompt.match(/分支 (pudding\/task\/[0-9a-f]{8}-[0-9a-f]{6})/);
          assert.ok(prompt.includes('目录 ' + process.cwd()));
          const hub = require('node:child_process').spawn(mount.command, mount.args, {windowsHide:true});
          const lines = createInterface({input:hub.stdout})[Symbol.asyncIterator]();
          async function call(name, args) {
            assert.equal(await review('call_mcp_tool',{ServerName:mount.name,ToolName:name}), 'allow_once');
            hub.stdin.write(JSON.stringify({jsonrpc:'2.0',id:1,method:'tools/call',params:{name,arguments:args}})+'\n');
            const res = JSON.parse((await lines.next()).value).result;
            const text = res.content[0].text;
            return res.isError ? text : JSON.parse(text);
          }
          try {
            const card = await call('task_get',{taskId});
            const claim = await call('task_claim',{taskId,expectedVersion:card.version,worktree:process.cwd(),branch});
            assert.equal(claim.taskId, taskId);
          } finally { hub.stdin.end(); }
          assert.equal(await review('call_mcp_tool',{ServerName:'other',ToolName:'task_get'}), 'reject_once');
          assert.equal(await review('call_mcp_tool',{ServerName:mount.name,ToolName:'hub_send_message'}), 'reject_once');
          const emit = update => send({method:'session/update',params:{sessionId:'fresh',update}});
          for (const [index,Path] of docs.entries()) {
            const toolCallId = 'doc-' + index;
            emit({sessionUpdate:'tool_call',toolCallId,name:'read_file',kind:'read',rawInput:{Path}});
            assert.equal(await review('read_file',{Path},toolCallId), 'allow_once');
            emit({sessionUpdate:'tool_call_update',toolCallId,status:'completed',
              rawOutput:fs.readFileSync(Path,'utf8'),durationMs:0});
          }
          assert.equal(await review('read_file',{Path:'sample.cs'}), 'allow_once');
          if (probe.modify) {
            assert.equal(await review('edit_file',{Path:'sample.cs'}), 'allow_once');
            fs.writeFileSync('sample.cs','modified-by-resident');
          }
          fs.writeFileSync(probe.capture, JSON.stringify({cwd:process.cwd(), branch}));
          send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
            content:{type:'text',text:'完成'}}}});
          send({id,result:{stopReason:'end_turn'}});
        });
        """;

    private const string CrewAssignmentAcp = AcpHubFixture.Discovery + """
        const assert = require('node:assert/strict');
        const fs = require('node:fs');
        const cp = require('node:child_process');
        const {createInterface} = require('node:readline');
        const send = obj => console.log(JSON.stringify({jsonrpc:'2.0', ...obj}));
        const options = ['allow_once','reject_once'].map(kind=>({kind,optionId:kind}));
        let next = 100, done, mount;
        async function review(name, rawInput) {
          const id = ++next;
          send({id,method:'session/request_permission',params:{sessionId:'fresh',options,
            toolCall:{toolCallId:'review-'+id,name,rawInput}}});
          return await new Promise(resolve=>{done=resolve});
        }
        createInterface({input:process.stdin}).on('line',async line=>{
          const {method,id,params,result} = JSON.parse(line);
          if (!method) return done(result.outcome.optionId);
          if (method==='initialize') return send({id,result:{protocolVersion:1,agentCapabilities:{promptCapabilities:{image:true}}}});
          if (method==='session/new') {
            assert.equal(params.mcpServers.length, 1);
            [mount] = params.mcpServers;
            assert.ok(mount.args.includes('--task-assignment'));
            discoverHub(params.mcpServers);
            return send({id,result:{sessionId:'fresh'}});
          }
          assert.equal(method,'session/prompt');
          const prompt = params.prompt[0].text;
          const image = params.prompt[1];
          assert.equal(image.type, 'image');
          assert.equal(image.mimeType, 'image/png');
          assert.equal(Buffer.from(image.data,'base64').readUInt32BE(0),0x89504e47);
          assert.match(prompt, /这是系统派单/);
          assert.match(prompt, /独立 Git 工作树/);
          const [,taskId] = prompt.match(/施工队卡 ([0-9a-f]{32})/);
          const [,branch] = prompt.match(/分支 (pudding\/task\/[0-9a-f]{8}-[0-9a-f]{6})/);
          const other = '0'.repeat(32);
          async function runHub(args, check) {
            const hub = cp.spawn(mount.command, args, {windowsHide:true});
            const lines = createInterface({input:hub.stdout})[Symbol.asyncIterator]();
            async function request(method, params) {
              hub.stdin.write(JSON.stringify({jsonrpc:'2.0',id:1,method,params})+'\n');
              return JSON.parse((await lines.next()).value).result;
            }
            async function call(name, args) {
              const res = await request('tools/call',{name,arguments:args});
              const text = res.content[0].text;
              return res.isError ? text : JSON.parse(text);
            }
            try { await check(request, call); } finally { hub.stdin.end(); }
          }
          await runHub(mount.args, async (request, call) => {
            assert.deepEqual((await request('tools/list')).tools.map(t=>t.name), ['task_get','task_comments','task_claim','task_comment','task_submit_verification','manage_tasks','task_read_diagnostics','publish_artifact','ask_user_question']);
            assert.ok(Array.isArray((await call('task_read_diagnostics',{limit:1})).entries));
            const card = await call('task_get',{taskId});
            assert.equal(card.taskId, taskId);
            assert.equal(await call('task_get',{taskId:other}), 'TaskOutsideTurn');
            const claim = await call('task_claim',{taskId,expectedVersion:card.version,worktree:process.cwd(),branch});
            assert.equal(claim.taskId, taskId);
            assert.equal(await call('publish_artifact',{path:'src/work.cs',task_id:other}), 'TaskOutsideTurn');
            assert.equal(await call('publish_artifact',{path:'../outside.cs'}), 'InvalidRequest');
            const artifact = await call('publish_artifact',{path:'src/work.cs',platform:'report'});
            assert.equal(artifact.task_id,taskId);
            assert.equal(artifact.commit_sha,cp.execFileSync('git',['rev-parse','HEAD'],{encoding:'utf8'}).trim());
            assert.equal(artifact.sha256,require('node:crypto').createHash('sha256').update('before').digest('hex'));
            fs.writeFileSync('src/screenshot.png', Buffer.from(image.data,'base64'));
            const images = ['src/screenshot.png'];
            const args = {taskId,operationId:'crew-done',content:'施工队已完成 {{image:1}} 请复核',images};
            const posted = await call('task_comment', args);
            assert.ok(posted.commentId);
            assert.equal((await call('task_comment',args)).commentId,posted.commentId);
            const progress = await call('manage_tasks',{action:'comment',task_id:taskId,content:'附图',images});
            assert.ok(progress.comment_id);
            assert.equal(await call('task_comments',{taskId:other}), 'TaskOutsideTurn');
            for (const name of ['task_comments','task_get']) {
              const res = await request('tools/call',{name,arguments:{taskId}});
              assert.equal(res.content[1].type, 'image');
              assert.equal(res.content[1].data, image.data);
              assert.ok(!res.content[0].text.includes(image.data));
            }
            fs.unlinkSync('src/screenshot.png');
          });
          await runHub([...mount.args.slice(0,-1),'--manage-tasks'], async (_, call) => {
            assert.equal(await call('hub_send_message',{to:'lead',text:'nope'}), 'Forbidden');
            assert.equal(await call('manage_tasks',{}), 'Forbidden');
          });
          assert.equal(await review('edit_file',{Path:'outside.cs'}), 'reject_once');
          assert.equal(await review('edit_file',{Path:'src/work.cs'}), 'allow_once');
          fs.writeFileSync('src/work.cs','crew-updated');
          assert.equal(await review('run_command',{CommandLine:'git add src/work.cs'}), 'allow_once');
          cp.execFileSync('git', ['add', 'src/work.cs']);
          assert.equal(await review('run_command',{CommandLine:'git commit -m "crew work"'}), 'allow_once');
          cp.execFileSync('git', ['-c','user.name=crew','-c','user.email=crew@example.invalid','-c','commit.gpgSign=false','commit','-qm','crew work']);
          fs.writeFileSync(probe.capture, JSON.stringify({cwd:process.cwd(), branch}));
          send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
            content:{type:'text',text:'施工队完成'}}}});
          send({id,result:{stopReason:'end_turn'}});
        });
        """;

    private const string ReviewAcp = AcpHubFixture.Discovery + """
        const assert = require('node:assert/strict');
        const fs = require('node:fs');
        const send = obj => console.log(JSON.stringify({jsonrpc:'2.0', ...obj}));
        const write = probe.mode === 'worktree';
        const options = ['allow_once','reject_once'].map(kind=>({kind,optionId:kind}));
        let next = 100, done;
        async function review(name, rawInput) {
          const id = ++next;
          send({id,method:'session/request_permission',params:{sessionId:'fresh',options,
            toolCall:{toolCallId:'review-'+id,name,rawInput}}});
          return await new Promise(resolve=>{done=resolve});
        }
        require('node:readline').createInterface({input:process.stdin}).on('line',async line=>{
          const {method,id,params,result} = JSON.parse(line);
          if (!method) return done(result.outcome.optionId);
          if (method==='initialize') return send({id,result:{protocolVersion:1}});
          if (method==='session/new') {
            assert.equal(process.argv.includes('--sandbox'), !write);
            assert.equal(process.cwd()===probe.project, !write);
            assert.equal(params.mcpServers.length,1);
            assert.ok(params.mcpServers[0].args.includes('--task-assignment'));
            discoverHub(params.mcpServers);
            return send({id,result:{sessionId:'fresh'}});
          }
          assert.equal(method,'session/prompt');
          const prompt = params.prompt[0].text;
          assert.match(prompt, write ? /独立 Git 工作树/ : /只读查看/);
          assert.doesNotMatch(prompt,/本轮没有本机工具|公开历史交接|hub_send_message/);
          if (write) assert.match(prompt,/分支 pudding\/task/);
          await review('read_file',{Path:'sample.cs'});
          await review('read_file',{Path:'config/security.json'});
          await review('edit_file',{Path:'other.cs'});
          await review('run_command',{CommandLine:'git push'});
          await review('run_command',{CommandLine:'git status'});
          if (await review('edit_file',{Path:'sample.cs'})==='allow_once') fs.writeFileSync('sample.cs','changed');
          fs.writeFileSync(probe.ready,process.cwd());
          while (!fs.existsSync(probe.resume)) await new Promise(resolve=>setTimeout(resolve,20));
          await review('edit_file',{Path:'sample.cs'});
          await review('run_command',{CommandLine:'git status'});
          send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
            content:{type:'text',text:'已核对'}}}});
          send({id,result:{stopReason:'end_turn'}});
        });
        """;

    private const string AssignmentAcp = AcpHubFixture.Discovery + """
        const assert = require('node:assert/strict');
        const {createInterface} = require('node:readline');
        const send = obj => console.log(JSON.stringify({jsonrpc:'2.0', ...obj}));
        let mount;
        createInterface({input:process.stdin}).on('line', async line => {
          const {method, id, params} = JSON.parse(line);
          if (method === 'initialize') return send({id, result:{protocolVersion:1}});
          if (method === 'session/new') {
            assert.ok(process.argv.includes('--sandbox'));
            assert.equal(params.mcpServers.length, 1);
            [mount] = params.mcpServers;
            discoverHub(params.mcpServers);
            return send({id, result:{sessionId:'fresh'}});
          }
          if (method !== 'session/prompt') throw Error(method);
          const prompt = params.prompt[0].text;
          assert.match(prompt, /这是系统派单/);
          assert.match(prompt, /没有本机工具和私聊权限/);
          assert.doesNotMatch(prompt, /公开历史交接|hub_send_message/);
          const [,taskId] = prompt.match(/核实派单 ([0-9a-f]{32})/);
          const other = '0'.repeat(32);
          async function run(args, check) {
            const hub = require('node:child_process').spawn(mount.command, args, {windowsHide:true});
            const lines = createInterface({input:hub.stdout})[Symbol.asyncIterator]();
            async function request(method, params) {
              hub.stdin.write(JSON.stringify({jsonrpc:'2.0',id:1,method,params})+'\n');
              return JSON.parse((await lines.next()).value).result;
            }
            async function call(name, args) {
              const result = await request('tools/call',{name,arguments:args});
              const text = result.content[0].text;
              return result.isError ? text : JSON.parse(text);
            }
            try { await check(request, call); } finally { hub.stdin.end(); }
          }
          await run(mount.args, async (request,call) => {
            const tools = (await request('tools/list')).tools;
            assert.deepEqual(tools.map(t=>t.name), ['task_get','task_comments','task_claim','task_comment','task_submit_verification','manage_tasks','task_read_diagnostics','publish_artifact','ask_user_question']);
            const manage = args => call('manage_tasks',{action:'comment',task_id:taskId,content:'进度',...args});
            assert.equal(await manage({action:'update'}), 'Forbidden');
            assert.equal(await manage({task_id:other}), 'TaskOutsideTurn');
            assert.equal(await manage({agent_id:'spoof'}), 'InvalidRequest');
            assert.equal(await manage({deliverable:true}), 'TaskNotFoundOrNotYours');
            assert.equal(tools.find(t=>t.name==='task_read_diagnostics').annotations.readOnlyHint,true);
            assert.match(prompt,/task_read_diagnostics/);
            assert.equal(await call('task_read_diagnostics',{workspaceId:'other'}),'Forbidden');
            assert.equal(await call('task_read_diagnostics',{limit:0}),'InvalidRequest');
            const card = await call('task_get',{taskId});
            assert.equal(card.taskId, taskId);
            assert.equal(card.accessMode, 'assignee');
            assert.equal(card.peerAccessGranted, false);
            assert.deepEqual(card.allowedActions, ['get','comments','comment','claim']);
            const expectedVersion = card.version;
            assert.equal(await call('task_get',{taskId:other}), 'TaskOutsideTurn');
            assert.equal(await call('task_claim',{taskId:other,expectedVersion}), 'TaskOutsideTurn');
            const claim = await call('task_claim',{taskId,expectedVersion});
            assert.equal(claim.taskId, taskId);
            assert.equal((await call('task_claim',{taskId,expectedVersion})).version, claim.version);
            assert.deepEqual((await call('task_get',{taskId})).allowedActions, ['get','comments','comment','submit_verification']);
            const page = await call('task_read_diagnostics',{traceId:'probe-transport'});
            assert.equal(page.entries.length,1);
            assert.equal(page.entries[0].errorCode,'transport.connect_failed');
            assert.equal(page.truncated,false);
            assert.doesNotMatch(JSON.stringify(page),/private-test-value/);
            const comment = {taskId,operationId:'message',content:'已认领',deliverable:true};
            assert.equal(await call('task_comment',{...comment,taskId:other}), 'TaskOutsideTurn');
            const evidence = await manage({deliverable:true});
            assert.ok(evidence.comment_id && evidence.deliverable);
            const posted = await call('task_comment',comment);
            assert.ok(posted.commentId);
            // 评论上限 4000 -> 16000：5000 字可通过，超过 16000 仍被拒。
            assert.ok((await call('task_comment',{taskId,operationId:'long',content:'x'.repeat(5000)})).commentId);
            assert.equal(await call('task_comment',{taskId,operationId:'too-long',content:'y'.repeat(16001)}), 'InvalidRequest');
            // 单卡提交验收：绑当前指派 + 期望版本 + 本执行者在本卡发出的交付留言。
            assert.equal(await call('task_submit_verification',{taskId:other,expectedVersion:claim.version,resultSummary:'完成',deliverableId:posted.commentId}), 'TaskOutsideTurn');
            assert.equal(await call('task_submit_verification',{taskId,expectedVersion:claim.version,resultSummary:'完成',deliverableId:'nonexistent'}), 'InvalidRequest');
            assert.equal(await call('task_submit_verification',{taskId,expectedVersion:claim.version,resultSummary:'',deliverableId:posted.commentId}), 'InvalidRequest');
            assert.equal(await call('task_submit_verification',{taskId,expectedVersion:claim.version+1,resultSummary:'完成',deliverableId:posted.commentId}), 'OperationConflict');
            const submitted = await call('task_submit_verification',{taskId,expectedVersion:claim.version,resultSummary:'完成',deliverableId:posted.commentId});
            assert.ok(submitted.gateRunId);
          });
          await run([...mount.args.slice(0,-1),'--manage-tasks'], async (_,call) => {
            for(const name of ['hub_read_inbox','hub_list_peers','hub_send_message','hub_set_wait','manage_tasks'])
              assert.equal(await call(name,{}), 'Forbidden');
          });
          send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
            content:{type:'text',text:'已认领'}}}});
          send({id,result:{stopReason:'end_turn'}});
        });
        """;

    private static async Task VerifyUserDeliveryAsync(IServiceProvider services, string target, MessageEnvelope envelope, bool valid)
    {
        var db = services.GetRequiredService<PlatformDbContext>();
        Assert.IsNotNull(envelope.RoomId);
        var plan = await new MessageRouter().RouteAsync(envelope, [
            new() { ParticipantId = "cli", RoomId = envelope.RoomId, Kind = "agent", EndpointId = "cli" }
        ]);
        await new MessageFabricStore(db).PersistRouteAsync("default", plan, default);
        var delivery = plan.Deliveries.Single();
        await db.MessageDeliveries.Where(d => d.DeliveryId == delivery.DeliveryId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.AttemptCount, 2));
        var evt = new InternalEvent
        {
            Type = "message.deliver", WorkspaceId = "default", AgentId = "cli", SessionId = envelope.ConversationId,
            Payload = new MessageDeliverEventPayload
            {
                WorkspaceId = "default", RoomId = envelope.RoomId, MessageId = envelope.MessageId,
                DeliveryId = delivery.DeliveryId, From = envelope.From, Target = delivery.Target,
                HandlingMode = delivery.HandlingMode, Content = envelope.Content, Metadata = envelope.Metadata,
            },
        };
        var dispatcher = services.GetRequiredService<MessageDeliveryDispatcher>();
        await dispatcher.HandleAsync(evt);
        await dispatcher.HandleAsync(evt);
        var row = await db.MessageDeliveries.AsNoTracking().SingleAsync(d => d.DeliveryId == delivery.DeliveryId);
        Assert.AreEqual(3, row.AttemptCount);
        Assert.AreEqual(valid ? MessageDeliveryStatuses.Delivered : MessageDeliveryStatuses.DeadLetter, row.Status, row.LastError);
        var commands = await db.ChatExecutionCommands.AsNoTracking().Where(c => c.SessionId == target).ToListAsync();
        Assert.HasCount(valid ? 1 : 0, commands);
        if (valid)
        {
            var command = commands.Single();
            Assert.AreEqual("admin", command.UserId);
            StringAssert.Contains(command.ExecutionProviderJson, "cli:antigravity");
            var metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(command.MetadataJson!)!;
            Assert.AreEqual(envelope.Metadata["source"], metadata["source"]);
            Assert.IsFalse(metadata.ContainsKey("actor"));
            Assert.AreEqual(envelope.Metadata["source"] == "task_discussion",
                metadata.ContainsKey(MessageFabricTurnMetadata.CliDiscussionTaskId));
        }
    }

    private static async Task<string> SeedAgentAsync(
        IServiceProvider services, PuddingDataPaths paths, string workspace, string id, string owner, bool cli)
    {
        var main = await services.GetRequiredService<ISessionRepository>().EnsureMainAsync(
            workspace, "agent", id, "global:general-assistant", owner, id);
        WriteJson(paths.WorkspaceAgentRefFile(workspace, id),
            new WorkspaceAgentRef { WorkspaceId = workspace, AgentInstanceId = id });
        WriteJson(Path.Combine(paths.AgentInstanceRoot(id), "manifest.json"), new AgentInstanceManifest
        {
            AgentInstanceId = id,
            WorkspaceId = workspace,
            MainSessionId = main.SessionId,
            DisplayName = id,
            TemplateId = "global:general-assistant",
            PreferredProviderId = cli ? "removed" : "test-provider",
            PreferredModelId = cli ? "missing" : "test-model",
            CliBinding = cli ? new("desk", owner) : null,
            Capabilities = cli ? new() { AllowedToolIds = ["cap-manage-tasks"] } : new(),
        });
        return main.SessionId;
    }

    private static async Task<PuddingPlatform.Data.Entities.ChatExecutionCommandEntity> DispatchHeartbeatAsync(
        PlatformDbContext db, MessageDeliveryDispatcher dispatcher, string workspace, string agentId, string sessionId)
    {
        var hbEnvelope = new MessageEnvelope
        {
            From = new() { Kind = MessageEndpointKinds.System, Id = "heartbeat", WorkspaceId = workspace },
            To = [new() { Kind = MessageEndpointKinds.Agent, Id = agentId, WorkspaceId = workspace }],
            RoomId = workspace,
            Audience = MessageAudiences.Direct,
            Visibility = MessageVisibilities.Public,
            ContentType = MessageContentTypes.Heartbeat,
            Content = "── 系统心跳 ──\n\n检查协作待办",
            Metadata = new Dictionary<string, string>
            {
                ["source"] = "heartbeat",
                ["agent_id"] = agentId,
            },
        };
        var plan = await new MessageRouter().RouteAsync(hbEnvelope, [
            new() { ParticipantId = agentId, RoomId = workspace, Kind = MessageEndpointKinds.Agent, EndpointId = agentId }
        ]);
        await new MessageFabricStore(db).PersistRouteAsync(workspace, plan, default);
        var delivery = plan.Deliveries.Single();
        await dispatcher.HandleAsync(new InternalEvent
        {
            Type = "message.deliver",
            WorkspaceId = workspace,
            AgentId = agentId,
            SessionId = sessionId,
            Payload = new MessageDeliverEventPayload
            {
                WorkspaceId = workspace,
                RoomId = workspace,
                MessageId = plan.MessageId,
                DeliveryId = delivery.DeliveryId,
                From = hbEnvelope.From,
                Target = delivery.Target,
                HandlingMode = delivery.HandlingMode,
                Content = hbEnvelope.Content,
                Metadata = hbEnvelope.Metadata,
            },
        });
        db.ChangeTracker.Clear();
        return await db.ChatExecutionCommands.AsNoTracking()
            .SingleAsync(c => c.WorkspaceId == workspace && c.SessionId == sessionId && c.AgentInstanceId == agentId);
    }

    private static async Task<PuddingPlatform.Data.Entities.ChatExecutionCommandEntity> DispatchAgentReplyAsync(
        PlatformDbContext db, MessageDeliveryDispatcher dispatcher, string workspace,
        string peerAgentId, string recipientAgentId, string recipientSessionId, string replyToMessageId)
    {
        var replyEnvelope = new MessageEnvelope
        {
            From = new() { Kind = MessageEndpointKinds.Agent, Id = peerAgentId, WorkspaceId = workspace },
            To = [new() { Kind = MessageEndpointKinds.Agent, Id = recipientAgentId, WorkspaceId = workspace }],
            RoomId = workspace,
            ConversationId = recipientSessionId,
            ReplyToMessageId = replyToMessageId,
            Audience = MessageAudiences.Direct,
            Visibility = MessageVisibilities.Public,
            ContentType = MessageContentTypes.Text,
            Content = "peer reply payload",
            Metadata = new Dictionary<string, string>
            {
                ["source"] = "conversation_reply_projection",
                ["intent"] = MessageIntents.AgentReply,
                ["message_type"] = MessageIntents.AgentReply,
                ["requires_response"] = "false",
                [MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = "true",
                ["reply_to_message_id"] = replyToMessageId,
            },
        };
        var plan = await new MessageRouter().RouteAsync(replyEnvelope, [
            new() { ParticipantId = recipientAgentId, RoomId = workspace, Kind = MessageEndpointKinds.Agent, EndpointId = recipientAgentId }
        ]);
        await new MessageFabricStore(db).PersistRouteAsync(workspace, plan, default);
        var delivery = plan.Deliveries.Single();
        await dispatcher.HandleAsync(new InternalEvent
        {
            Type = "message.deliver",
            WorkspaceId = workspace,
            AgentId = recipientAgentId,
            SessionId = recipientSessionId,
            Payload = new MessageDeliverEventPayload
            {
                WorkspaceId = workspace,
                RoomId = workspace,
                MessageId = plan.MessageId,
                DeliveryId = delivery.DeliveryId,
                From = replyEnvelope.From,
                Target = delivery.Target,
                HandlingMode = delivery.HandlingMode,
                ReplyToMessageId = replyEnvelope.ReplyToMessageId,
                Content = replyEnvelope.Content,
                Metadata = replyEnvelope.Metadata,
            },
        });
        db.ChangeTracker.Clear();
        return await db.ChatExecutionCommands.AsNoTracking()
            .SingleAsync(c => c.WorkspaceId == workspace
                && c.SessionId == recipientSessionId
                && c.AgentInstanceId == recipientAgentId
                && c.MetadataJson != null
                && c.MetadataJson.Contains(delivery.DeliveryId));
    }
}
