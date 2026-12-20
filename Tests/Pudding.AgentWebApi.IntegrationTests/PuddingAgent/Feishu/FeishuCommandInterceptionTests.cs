using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingAgent.Services;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingController.Services;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services;

namespace PuddingAgent.IntegrationTests.Feishu;

[TestClass]
[TestCategory("Component.PuddingAgent")]
public sealed class FeishuCommandInterceptionTests
{
    private const string WorkspaceId = "default";
    private const string AgentId = "fake-command-agent";
    private const string ChannelId = AgentId;
    private const string ConversationId = "fake-command-main";
    private const string ConnectorId = "feishu:fake-command-agent";
    private const string SenderOpenId = "ou_command_sender";

    [TestMethod]
    [DataRow(true, true, true)]
    [DataRow(false, true, true)]
    [DataRow(true, false, true)]
    [DataRow(true, true, false)]
    public async Task Yolo_RequiresPrivateVerifiedSenderBindingAndFeishuCommandGrant(
        bool whitelisted, bool bound, bool direct)
    {
        var context = await CreateContextAsync(
            whitelisted,
            request => new SystemCommandResult(
                request.ConversationId,
                request.ClientMessageId,
                request.ResponseMessageId,
                request.CommandText,
                request.IsPrivilegedUser
                    ? "YOLO enabled by Pudding."
                    : "Permission denied by Pudding.",
                request.IsPrivilegedUser ? "Yolo" : "Normal"), bind: bound);
        try
        {
            var result = await context.Gateway.AcceptAsync(
                CreateEnvelope("om_yolo", "/yolo") with { Metadata = new() {
                    ["feishu_verified_private_user"] = direct ? "true" : "false", ["feishu_tenant"] = "company" } });

            Assert.HasCount(1, context.Handler.Requests);
            Assert.AreEqual(
                whitelisted && bound && direct,
                context.Handler.Requests.Single().IsPrivilegedUser);
            Assert.HasCount(1, context.Messages.Envelopes);
            var reply = context.Messages.Envelopes.Single();
            Assert.HasCount(1, reply.To);
            Assert.AreEqual(MessageEndpointKinds.Connector, reply.To.Single().Kind);
            Assert.AreEqual(ConnectorId, reply.To.Single().Id);
            Assert.AreEqual("om_yolo", reply.ReplyToMessageId);
            Assert.AreEqual(
                "true",
                reply.Metadata[MessageGatewayMetadata.IsGatewayCommand]);
            Assert.AreEqual("/yolo", reply.Metadata[MessageGatewayMetadata.GatewayCommand]);
            Assert.HasCount(1, result.DeliveryIds);
            Assert.IsFalse(context.Messages.Envelopes.Any(message =>
                message.To.Any(target => target.Kind == MessageEndpointKinds.Agent)));
        }
        finally
        {
            context.Dispose();
        }
    }

    [TestMethod]
    public async Task CommandResult_ReachesAgentOnlyWhenHandlerExplicitlyRequestsForwarding()
    {
        var context = await CreateContextAsync(
            whitelisted: true,
            request => new SystemCommandResult(
                request.ConversationId,
                request.ClientMessageId,
                request.ResponseMessageId,
                request.CommandText,
                "Pudding prepared an Agent task.",
                "Normal",
                ForwardToAgent: true,
                AgentMessage: "processed command result for agent"));
        try
        {
            await context.Gateway.AcceptAsync(
                CreateEnvelope("om_forward", "/memory"));

            Assert.HasCount(1, context.Messages.Envelopes);
            var forwarded = context.Messages.Envelopes.Single();
            Assert.HasCount(1, forwarded.To);
            Assert.AreEqual(MessageEndpointKinds.Agent, forwarded.To.Single().Kind);
            Assert.AreEqual(AgentId, forwarded.To.Single().Id);
            Assert.AreEqual("processed command result for agent", forwarded.Content);
            Assert.IsFalse(context.Messages.Envelopes.Any(message =>
                message.To.Any(target => target.Kind == MessageEndpointKinds.Connector)));
        }
        finally
        {
            context.Dispose();
        }
    }

    [TestMethod]
    public async Task Compact_IsInterceptedAndRepliesToFeishuWithoutAgentDelivery()
    {
        var context = await CreateContextAsync(
            whitelisted: true,
            request => new SystemCommandResult(
                request.ConversationId,
                request.ClientMessageId,
                request.ResponseMessageId,
                request.CommandText,
                "Context compaction completed. Future messages will continue in the successor conversation.",
                "Normal"), bind: true);
        try
        {
            await context.Gateway.AcceptAsync(
                CreateEnvelope("om_compact", "/compact") with { Metadata = new() {
                    ["feishu_verified_private_user"] = "true", ["feishu_tenant"] = "company" } });

            Assert.HasCount(1, context.Handler.Requests);
            var request = context.Handler.Requests.Single();
            Assert.AreEqual("/compact", request.CommandText);
            Assert.IsTrue(request.IsPrivilegedUser);
            Assert.AreEqual("feishu", request.SourceChannel);
            Assert.AreEqual(SenderOpenId, request.ExternalUserId);

            Assert.HasCount(1, context.Messages.Envelopes);
            var reply = context.Messages.Envelopes.Single();
            Assert.AreEqual(MessageEndpointKinds.Connector, reply.To.Single().Kind);
            Assert.AreEqual(ConnectorId, reply.To.Single().Id);
            Assert.AreEqual("om_compact", reply.ReplyToMessageId);
            StringAssert.Contains(reply.Content, "compaction completed");
            Assert.IsFalse(context.Messages.Envelopes.Any(message =>
                message.To.Any(target => target.Kind == MessageEndpointKinds.Agent)));
        }
        finally
        {
            context.Dispose();
        }
    }

    [TestMethod]
    public async Task WhoAmI_PassesSenderOpenIdAndRepliesWithoutPrivilegeOrAgentDelivery()
    {
        var context = await CreateContextAsync(
            whitelisted: false,
            request => new SystemCommandResult(
                request.ConversationId,
                request.ClientMessageId,
                request.ResponseMessageId,
                request.CommandText,
                $"Your Feishu user ID (open_id) is `{request.ExternalUserId}`.",
                "Normal"));
        try
        {
            await context.Gateway.AcceptAsync(
                CreateEnvelope("om_whoami", "/whoami"));

            Assert.HasCount(1, context.Handler.Requests);
            var request = context.Handler.Requests.Single();
            Assert.IsFalse(request.IsPrivilegedUser);
            Assert.AreEqual("feishu", request.SourceChannel);
            Assert.AreEqual(SenderOpenId, request.ExternalUserId);

            Assert.HasCount(1, context.Messages.Envelopes);
            var reply = context.Messages.Envelopes.Single();
            Assert.AreEqual(MessageEndpointKinds.Connector, reply.To.Single().Kind);
            StringAssert.Contains(reply.Content, SenderOpenId);
            Assert.IsFalse(context.Messages.Envelopes.Any(message =>
                message.To.Any(target => target.Kind == MessageEndpointKinds.Agent)));
        }
        finally
        {
            context.Dispose();
        }
    }

    [TestMethod]
    public async Task Status_IsInterceptedForNonWhitelistedUser_AndRepliesWithoutAgentDelivery()
    {
        var context = await CreateContextAsync(
            whitelisted: false,
            request => new SystemCommandResult(
                request.ConversationId,
                request.ClientMessageId,
                request.ResponseMessageId,
                request.CommandText,
                "**Pudding status**\n- Context: 968.6k remaining / 1000.0k effective",
                "Normal"));
        try
        {
            await context.Gateway.AcceptAsync(
                CreateEnvelope("om_status", "/status"));

            Assert.HasCount(1, context.Handler.Requests);
            var request = context.Handler.Requests.Single();
            Assert.AreEqual("/status", request.CommandText);
            Assert.IsFalse(request.IsPrivilegedUser);
            Assert.AreEqual("feishu", request.SourceChannel);

            Assert.HasCount(1, context.Messages.Envelopes);
            var reply = context.Messages.Envelopes.Single();
            Assert.AreEqual(MessageEndpointKinds.Connector, reply.To.Single().Kind);
            Assert.AreEqual("om_status", reply.ReplyToMessageId);
            StringAssert.Contains(reply.Content, "Pudding status");
            Assert.IsFalse(context.Messages.Envelopes.Any(message =>
                message.To.Any(target => target.Kind == MessageEndpointKinds.Agent)));
        }
        finally
        {
            context.Dispose();
        }
    }

    private static async Task<TestContext> CreateContextAsync(
        bool whitelisted,
        Func<SystemCommandRequest, SystemCommandResult> resultFactory, bool bind = false)
    {
        var dataRoot = Path.Combine(
            Path.GetTempPath(),
            "pudding-feishu-command-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataRoot);
        var paths = PuddingDataPaths.FromRoot(dataRoot);
        await WriteManifestAsync(paths, whitelisted);

        var sessions = new InMemorySessionRepository(paths);
        await sessions.CreateAsync(new SessionRecord
        {
            SessionId = ConversationId,
            WorkspaceId = WorkspaceId,
            AgentTemplateId = "general-assistant",
            AgentInstanceId = AgentId,
            ChannelId = "admin",
            OwnerUserId = "admin",
            SessionType = SessionType.ServiceSession,
            SessionRole = SessionRole.Main,
            PrincipalKind = "agent",
            PrincipalId = AgentId,
            Status = SessionStatus.Active,
        });

        var messages = new RecordingMessageSystem();
        var handler = new RecordingSystemCommandHandler(resultFactory);
        var services = new ServiceCollection();
        services.AddSingleton<IMessageSystem>(messages);
        services.AddSingleton<ISystemCommandHandler>(handler);
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton(paths);
        services.AddSingleton<ISessionRepository>(sessions);
        services.AddSingleton<ChannelDevelopmentTrust>();
        services.AddDbContextFactory<PlatformDbContext>(o => o.UseSqlite($"Data Source={Path.Combine(dataRoot, "trust.db")};Pooling=false"));
        var provider = services.BuildServiceProvider();
        if (bind)
        {
            await using var db = provider.GetRequiredService<IDbContextFactory<PlatformDbContext>>().CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            db.AppUsers.Add(new() { UserId = "developer", Username = "developer", Email = "dev@example.invalid",
                PasswordHash = "fixture", UserType = UserType.Admin });
            await db.SaveChangesAsync();
            await provider.GetRequiredService<ChannelDevelopmentTrust>().SaveAsync(WorkspaceId, AgentId, ChannelId,
                new("verified", [new("cli_fake_command", "company", SenderOpenId, "developer")]), default);
        }
        var gateway = new MessageGatewayIngress(
            new AgentManifestCatalog(paths),
            new ChannelConfigurationFileService(
                paths,
                new FakeWorkspaceAgentCatalog(),
                new UnexpectedAgentChannelBinder(),
                NullLogger<ChannelConfigurationFileService>.Instance),
            sessions,
            new UnexpectedMainSessionBinder(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MessageGatewayIngress>.Instance);
        return new TestContext(dataRoot, provider, gateway, messages, handler);
    }

    private static PuddingIngressEnvelope CreateEnvelope(
        string messageId,
        string text) =>
        new()
        {
            ConnectorId = ConnectorId,
            WorkspaceId = WorkspaceId,
            AgentId = AgentId,
            ChannelId = ChannelId,
            ChannelType = "feishu",
            UserExternalId = SenderOpenId,
            MessageText = text,
            MessageType = "chat",
            ExternalConversationId = "oc_command_chat",
            ExternalMessageId = messageId,
            CorrelationId = "oc_command_chat",
        };

    private static async Task WriteManifestAsync(
        PuddingDataPaths paths,
        bool whitelisted)
    {
        var root = paths.AgentInstanceRoot(AgentId);
        Directory.CreateDirectory(root);
        var manifest = new AgentInstanceManifest
        {
            AgentInstanceId = AgentId,
            TemplateId = "general-assistant",
            WorkspaceId = WorkspaceId,
            DisplayName = "Fake Command Agent",
            MainSessionId = ConversationId,
            IsEnabled = true,
            ChannelIds = [ChannelId],
        };
        var channel = new ChannelInstanceManifest
        {
            ChannelId = ChannelId,
            WorkspaceId = WorkspaceId,
            ProviderId = ChannelProviderKinds.Feishu,
            Name = "Fake Command Channel",
            IsEnabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Feishu = new FeishuChannelSettings
            {
                AppId = "cli_fake_command",
                AppSecret = "fake-command-secret",
                PrivilegedUserOpenIds = whitelisted ? [SenderOpenId] : [],
            },
        };
        await File.WriteAllTextAsync(
            Path.Combine(root, "manifest.json"),
            JsonSerializer.Serialize(
                manifest,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Directory.CreateDirectory(paths.ChannelRoot(ChannelId));
        await File.WriteAllTextAsync(
            paths.ChannelManifestFile(ChannelId),
            JsonSerializer.Serialize(
                channel,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private sealed class RecordingMessageSystem : IMessageSystem
    {
        public List<MessageEnvelope> Envelopes { get; } = [];

        public Task<MessageSendResult> SendAsync(
            MessageEnvelope envelope,
            CancellationToken ct = default)
        {
            Envelopes.Add(envelope);
            return Task.FromResult(new MessageSendResult
            {
                MessageId = envelope.MessageId,
                RoomId = envelope.RoomId,
                DeliveryIds = [$"delivery-{Envelopes.Count}"],
            });
        }
    }

    private sealed class RecordingSystemCommandHandler(
        Func<SystemCommandRequest, SystemCommandResult> resultFactory)
        : ISystemCommandHandler
    {
        public List<SystemCommandRequest> Requests { get; } = [];

        public Task<SystemCommandResult> HandleAsync(
            SystemCommandRequest request,
            CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(resultFactory(request));
        }
    }

    private sealed class UnexpectedMainSessionBinder : IAgentMainSessionBinder
    {
        public Task<WorkspaceAgentDto> SetAgentMainSessionAsync(
            string workspaceId,
            string agentId,
            string mainSessionId,
            CancellationToken ct = default)
            => throw new AssertFailedException(
                "The configured fake main session should be reused.");
    }

    private sealed class UnexpectedAgentChannelBinder : IAgentChannelBinder
    {
        public Task SetChannelBindingAsync(
            string workspaceId,
            string channelId,
            string? agentId,
            CancellationToken ct = default)
            => throw new AssertFailedException(
                "Runtime channel reads must not mutate Agent bindings.");
    }

    private sealed class FakeWorkspaceAgentCatalog : IWorkspaceAgentCatalog
    {
        public Task<IReadOnlyList<WorkspaceAgentDto>> ListAgentsAsync(
            string workspaceId,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<WorkspaceAgentDto>>(
            [
                new WorkspaceAgentDto(
                    AgentId,
                    AgentId,
                    null,
                    "Fake Command Agent",
                    null,
                    null,
                    "general-assistant",
                    ConversationId,
                    null,
                    null,
                    null,
                    true,
                    false,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    ChannelIds: [ChannelId]),
            ]);
    }

    private sealed record TestContext(
        string DataRoot,
        ServiceProvider Provider,
        MessageGatewayIngress Gateway,
        RecordingMessageSystem Messages,
        RecordingSystemCommandHandler Handler) : IDisposable
    {
        public void Dispose()
        {
            Provider.Dispose();
            if (Directory.Exists(DataRoot))
                Directory.Delete(DataRoot, recursive: true);
        }
    }
}
