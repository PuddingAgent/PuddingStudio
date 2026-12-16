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
}
