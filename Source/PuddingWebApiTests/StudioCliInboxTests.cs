using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingCliRuntime;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.MessageFabric;
using PuddingRuntime.Services.Messaging;

namespace PuddingWebApiTests;

[TestClass, DoNotParallelize]
public sealed class StudioCliInboxTests
{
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
        Assert.AreEqual(execute ? 1 : 0, commands.Count);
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
}
