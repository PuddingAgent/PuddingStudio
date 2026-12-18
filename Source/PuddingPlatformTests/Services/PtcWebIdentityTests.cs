using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Conversation;
using PuddingPlatform.Services.Execution;
using PuddingRuntime.Services;

namespace PuddingPlatformTests.Services;

public sealed partial class ExecutionRunCoordinatorBudgetBindingTests
{
    [TestMethod, DataRow(true, true), DataRow(false, true), DataRow(true, false)]
    public async Task PtcWebUserAttestationRequiresValidReceiptAndCurrentBinding(bool enabled, bool validReceipt)
    {
        await using var host = await CoordinatorHost.CreateAsync(false);
        using var scope = host.Provider.CreateScope();
        var scopes = host.Provider.GetRequiredService<IServiceScopeFactory>();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var factory = host.Provider.GetRequiredService<IDbContextFactory<PlatformDbContext>>();
        var root = Directory.CreateTempSubdirectory("PuddingPtc-Web-");
        try
        {
            db.Workspaces.Add(new() { WorkspaceId = "ws-1", Name = "test", Slug = "ws-1",
                Team = new TeamEntity { TeamId = "team", Name = "test" } });
            db.AppUsers.Add(new AppUserEntity { UserId = "actor-1", Username = "tester",
                Email = "test@example.invalid", PasswordHash = "unused", UserType = UserType.Admin });
            await db.SaveChangesAsync();
            var trust = new ChannelDevelopmentTrust(PuddingDataPaths.FromRoot(root.FullName),
                new EphemeralDataProtectionProvider(), factory);
            var source = new ChannelSender(ChannelDevelopmentTrust.Web, "pudding", "ws-1", "actor-1", false);
            var receipt = trust.Issue(new("ws-1", "agent-1", "conv-1", "input", "actor-1", "actor-1", source));
            if (enabled) await trust.SaveAsync("ws-1", "agent-1", ChannelDevelopmentTrust.Web,
                new ChannelTrustSettings("verified", []), default);

            var signal = new CommittedEventSignal();
            var handler = new SubmitTurnHandler(new ConversationAcceptanceStore(db, signal,
                NullLogger<ConversationAcceptanceStore>.Instance), Mock.Of<IVisualArtifactLocalFileResolver>(),
                NullLogger<SubmitTurnHandler>.Instance);
            await handler.HandleAsync(new SubmitTurnCommand("conv-1", "ws-1", "actor-1", "request", "input",
                new RecipientRequest { Type = "agent", AgentIds = ["agent-1"] },
                [new ContentPart { Type = "text", Text = "hello" }],
                new Dictionary<string, string> { [ChannelDevelopmentTrust.WebIngress] = "true",
                    [ChannelDevelopmentTrust.Receipt] = validReceipt ? receipt : "invalid" }), default);
            var leases = new SqliteExecutionLeaseStore(scopes, NullLogger<SqliteExecutionLeaseStore>.Instance);
            var lease = await leases.TryAcquireAsync("worker", TimeSpan.FromMinutes(1), default);
            Assert.IsNotNull(lease);
            var runtime = new Mock<IRuntimeAgentDispatcher>(MockBehavior.Strict);
            RuntimeDispatchRequest? captured = null;
            runtime.Setup(s => s.DispatchStreamAsync(It.IsAny<RuntimeDispatchRequest>(), It.IsAny<CancellationToken>()))
                .Callback<RuntimeDispatchRequest, CancellationToken>((r, _) => captured = r)
                .Returns(Reply());
            var coordinator = new ExecutionRunCoordinator(leases, new SqliteExecutionJournal(scopes, signal,
                NullLogger<SqliteExecutionJournal>.Instance), new TurnExecutorAdapter(runtime.Object,
                NullLogger<TurnExecutorAdapter>.Instance), new FakeProfileResolver(), new FakeSnapshotFactory(),
                new ChatMessageRepository(factory), scope.ServiceProvider.GetRequiredService<IExecutionCommandReader>(),
                new SqliteControlInbox(scopes, NullLogger<SqliteControlInbox>.Instance), new FakeAudioResolver(),
                new FakeLlmConfigService(), NullLogger<ExecutionRunCoordinator>.Instance, channelTrust: trust);
            var outcome = await coordinator.ExecuteAsync(lease, default);
            Assert.AreEqual(TurnTerminalKind.Completed, outcome.Terminal.Kind, outcome.Terminal.ErrorMessage);
            Assert.IsNotNull(captured);
            bool allowed = enabled && validReceipt;
            Assert.AreEqual(allowed ? "actor-1" : null, captured.ExecutionIdentity?.VerifiedWebUserId);
            if (allowed) Assert.IsNull(captured.Origin);
            else Assert.IsTrue(captured.Origin?.IsUnboundChannelSender);
        }
        finally { root.Delete(recursive: true); }

        static async IAsyncEnumerable<ServerSentEventFrame> Reply()
        {
            await Task.Yield();
            yield return ServerSentEventFrame.Json("delta", new { delta = "visible" });
            yield return ServerSentEventFrame.Json("done", new { reply = "visible" });
        }
    }

    [TestMethod]
    [DataRow("verified", false)]
    [DataRow("restricted", true)]
    public async Task CreateAgent_WebChatTrustMode_PersistsTrustFileAndControlsGuestExecution(
        string trustMode,
        bool expectGuestDenial)
    {
        await using var host = await CoordinatorHost.CreateAsync(false);
        using var scope = host.Provider.CreateScope();
        var scopes = host.Provider.GetRequiredService<IServiceScopeFactory>();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var factory = host.Provider.GetRequiredService<IDbContextFactory<PlatformDbContext>>();
        var root = Directory.CreateTempSubdirectory("PuddingAgentTrust-");
        try
        {
            db.Workspaces.Add(new()
            {
                WorkspaceId = "ws-1",
                Name = "test",
                Slug = "ws-1",
                Team = new TeamEntity { TeamId = "team", Name = "test" },
            });
            db.AppUsers.Add(new AppUserEntity
            {
                UserId = "actor-1",
                Username = "tester",
                Email = "test@example.invalid",
                PasswordHash = "unused",
                UserType = UserType.Admin,
            });
            await db.SaveChangesAsync();

            var paths = PuddingDataPaths.FromRoot(root.FullName);
            var trust = new ChannelDevelopmentTrust(paths, new EphemeralDataProtectionProvider(), factory);
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var agents = new WorkspaceAgentFileService(
                paths,
                templates,
                avatars.Catalog,
                CreateMemoryLibraryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance,
                channelTrust: trust);

            var created = await agents.CreateAgentAsync(
                "ws-1",
                new CreateWorkspaceAgentRequest(
                    Name: "新助手",
                    Description: "渠道信任测试",
                    DisplayName: null,
                    AvatarId: null,
                    AvatarUrl: null,
                    SourceTemplateId: null,
                    SystemPromptOverride: null,
                    PreferredProviderId: null,
                    PreferredModelId: null,
                    WebChatTrustMode: trustMode),
                ct: default,
                actorId: "actor-1",
                canEnableLocalCli: true);

            // 验证 channel-trust 文件已精确落盘到 {sha256([ws, agent, "web-chat"])}.json
            var expectedHash = Convert.ToHexStringLower(
                SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { "ws-1", created.AgentId, ChannelDevelopmentTrust.Web })));
            var trustFile = paths.SystemConfigFile(Path.Combine("channel-trust", expectedHash + ".json"));
            Assert.IsTrue(File.Exists(trustFile), $"Expected trust file at {trustFile}");

            var savedSettings = await trust.ReadAsync("ws-1", created.AgentId, ChannelDevelopmentTrust.Web, default);
            Assert.AreEqual(trustMode, savedSettings.Mode);
            Assert.AreEqual(0, savedSettings.Bindings.Count);

            // 外部渠道（钉钉/飞书）不受新建 web-chat 选项影响，保持默认 restricted
            Assert.AreEqual("restricted", (await trust.ReadAsync("ws-1", created.AgentId, ChannelDevelopmentTrust.DingTalk, default)).Mode);
            Assert.AreEqual("restricted", (await trust.ReadAsync("ws-1", created.AgentId, "feishu-default", default)).Mode);

            // 真实 ExecutionRunCoordinator 跑一轮 web-chat，验证非 guest / guest 拒绝路径与文案
            var source = new ChannelSender(ChannelDevelopmentTrust.Web, "pudding", "ws-1", "actor-1", false);
            var receipt = trust.Issue(new("ws-1", created.AgentId, "conv-1", "input", "actor-1", "actor-1", source));
            var signal = new CommittedEventSignal();
            var handler = new SubmitTurnHandler(
                new ConversationAcceptanceStore(db, signal, NullLogger<ConversationAcceptanceStore>.Instance),
                Mock.Of<IVisualArtifactLocalFileResolver>(),
                NullLogger<SubmitTurnHandler>.Instance);
            await handler.HandleAsync(new SubmitTurnCommand(
                "conv-1",
                "ws-1",
                "actor-1",
                "request",
                "input",
                new RecipientRequest { Type = "agent", AgentIds = [created.AgentId] },
                [new ContentPart { Type = "text", Text = "hello" }],
                new Dictionary<string, string>
                {
                    [ChannelDevelopmentTrust.WebIngress] = "true",
                    [ChannelDevelopmentTrust.Receipt] = receipt,
                }), default);

            var leases = new SqliteExecutionLeaseStore(scopes, NullLogger<SqliteExecutionLeaseStore>.Instance);
            var lease = await leases.TryAcquireAsync("worker", TimeSpan.FromMinutes(1), default);
            Assert.IsNotNull(lease);
            var runtime = new Mock<IRuntimeAgentDispatcher>(MockBehavior.Strict);
            RuntimeDispatchRequest? captured = null;
            runtime.Setup(s => s.DispatchStreamAsync(It.IsAny<RuntimeDispatchRequest>(), It.IsAny<CancellationToken>()))
                .Callback<RuntimeDispatchRequest, CancellationToken>((r, _) => captured = r)
                .Returns(Reply());
            var coordinator = new ExecutionRunCoordinator(
                leases,
                new SqliteExecutionJournal(scopes, signal, NullLogger<SqliteExecutionJournal>.Instance),
                new TurnExecutorAdapter(runtime.Object, NullLogger<TurnExecutorAdapter>.Instance),
                new FakeProfileResolver(),
                new FakeSnapshotFactory(),
                new ChatMessageRepository(factory),
                scope.ServiceProvider.GetRequiredService<IExecutionCommandReader>(),
                new SqliteControlInbox(scopes, NullLogger<SqliteControlInbox>.Instance),
                new FakeAudioResolver(),
                new FakeLlmConfigService(),
                NullLogger<ExecutionRunCoordinator>.Instance,
                channelTrust: trust);

            var outcome = await coordinator.ExecuteAsync(lease, default);
            Assert.AreEqual(TurnTerminalKind.Completed, outcome.Terminal.Kind, outcome.Terminal.ErrorMessage);
            Assert.IsNotNull(captured);

            if (!expectGuestDenial)
            {
                Assert.AreEqual("actor-1", captured.ExecutionIdentity?.VerifiedWebUserId);
                Assert.IsNull(captured.Origin);
                Assert.IsFalse(AgentExecutionService.DenyGuestToolCall(captured.Origin, "search_tools", out _, created.AgentId));
            }
            else
            {
                Assert.IsNull(captured.ExecutionIdentity?.VerifiedWebUserId);
                Assert.IsTrue(captured.Origin?.IsUnboundChannelSender);
                Assert.IsTrue(AgentExecutionService.DenyGuestToolCall(captured.Origin, "search_tools", out var denial, created.AgentId));
                Assert.IsFalse(denial.Success);
                StringAssert.Contains(denial.Error, created.AgentId);
                StringAssert.Contains(denial.Error, "受限");
                StringAssert.Contains(denial.Error, "工作区 → 渠道管理 → 渠道信任 → Chat 页面");
                StringAssert.Contains(denial.Error, "信任已登录且可写此工作区的用户");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }

        static async IAsyncEnumerable<ServerSentEventFrame> Reply()
        {
            await Task.Yield();
            yield return ServerSentEventFrame.Json("delta", new { delta = "visible" });
            yield return ServerSentEventFrame.Json("done", new { reply = "visible" });
        }
    }

    [TestMethod]
    public async Task CreateAgent_WebChatTrustMode_EnforcesAdminGateValidationAndLegacyDefault()
    {
        await using var host = await CoordinatorHost.CreateAsync(false);
        var factory = host.Provider.GetRequiredService<IDbContextFactory<PlatformDbContext>>();
        var root = Directory.CreateTempSubdirectory("PuddingAgentTrustGate-");
        try
        {
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            var trust = new ChannelDevelopmentTrust(paths, new EphemeralDataProtectionProvider(), factory);
            using var avatars = new AvatarCatalogTestFixture();
            var templates = new AgentTemplateFileService(paths, avatars.Catalog, NullLogger<AgentTemplateFileService>.Instance);
            var agents = new WorkspaceAgentFileService(
                paths,
                templates,
                avatars.Catalog,
                CreateMemoryLibraryScopeFactory(),
                NullLogger<WorkspaceAgentFileService>.Instance,
                channelTrust: trust);

            // 1. 缺省不传 WebChatTrustMode：不写文件，保持既有默认 restricted 语义
            var legacy = await agents.CreateAgentAsync(
                "ws-1",
                new CreateWorkspaceAgentRequest("旧调用", null, null, null, null, null, null, null, null));
            var legacyHash = Convert.ToHexStringLower(
                SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { "ws-1", legacy.AgentId, ChannelDevelopmentTrust.Web })));
            Assert.IsFalse(File.Exists(paths.SystemConfigFile(Path.Combine("channel-trust", legacyHash + ".json"))));
            Assert.AreEqual("restricted", (await trust.ReadAsync("ws-1", legacy.AgentId, ChannelDevelopmentTrust.Web, default)).Mode);

            // 2. 非管理员尝试开启 verified：拒绝且不留下 Agent
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => agents.CreateAgentAsync(
                "ws-1",
                new CreateWorkspaceAgentRequest("普通成员", null, null, null, null, null, null, null, null, WebChatTrustMode: "verified"),
                actorId: "member-1",
                canEnableLocalCli: false));
            Assert.AreEqual(1, (await agents.ListAgentsAsync("ws-1")).Count);

            // 3. 非管理员显式选择 restricted：允许并落盘 restricted
            var restrictedAgent = await agents.CreateAgentAsync(
                "ws-1",
                new CreateWorkspaceAgentRequest("普通成员受限", null, null, null, null, null, null, null, null, WebChatTrustMode: "restricted"),
                actorId: "member-1",
                canEnableLocalCli: false);
            var restrictedHash = Convert.ToHexStringLower(
                SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { "ws-1", restrictedAgent.AgentId, ChannelDevelopmentTrust.Web })));
            Assert.IsTrue(File.Exists(paths.SystemConfigFile(Path.Combine("channel-trust", restrictedHash + ".json"))));
            Assert.AreEqual("restricted", (await trust.ReadAsync("ws-1", restrictedAgent.AgentId, ChannelDevelopmentTrust.Web, default)).Mode);

            // 4. 非法模式：抛出 ArgumentException
            await Assert.ThrowsAsync<ArgumentException>(() => agents.CreateAgentAsync(
                "ws-1",
                new CreateWorkspaceAgentRequest("非法模式", null, null, null, null, null, null, null, null, WebChatTrustMode: "invalid"),
                actorId: "admin-1",
                canEnableLocalCli: true));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static IServiceScopeFactory CreateMemoryLibraryScopeFactory()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<IMemoryLibraryAdminService>());
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }
}
