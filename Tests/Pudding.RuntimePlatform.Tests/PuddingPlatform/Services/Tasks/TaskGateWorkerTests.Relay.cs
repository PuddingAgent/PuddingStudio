using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Execution;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Events;
using PuddingRuntime.Services.Pipelines;
using PuddingWorkspaceIsolation;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    private readonly List<SubAgentInvocationRequest> _writers = [];
    private readonly List<LlmInvocationRequest> _planners = [];

    private async Task<TaskGatePolicy> RelayPolicyAsync(string task = "one")
    {
        var card = await CardAsync(task, workflow: true);
        card.Workflow!.Relay = new()
        {
            PlannerId = "planner-id", WriterModel = "model-a", WriterProvider = "provider-a",
            TaskCapabilities = ["plan", "file_read", "list_dir", "file_patch", "file_write", "review"],
            ExecutorCapabilities = new()
            {
                ["planner-id"] = ["plan"], ["writer"] = ["file_read", "list_dir", "file_patch", "file_write"],
                ["reviewer"] = ["review"]
            }
        };
        return card;
    }

    private ServiceProvider RelayHost(bool weak = false, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<TaskGateOptions>>(this);
        services.AddSingleton<IDbContextFactory<PlatformDbContext>>(_factory);
        services.AddScoped(_ => _factory.CreateDbContext());
        services.AddScoped<IConversationAcceptanceStore, ConversationAcceptanceStore>();
        services.AddSingleton<ICommittedEventSignal, CommittedEventSignal>();
        services.AddSingleton<IWorkflowNodeTurnQueue, WorkflowNodeTurnQueue>();
        services.AddSingleton<IExecutionControlService, ExecutionControlService>();
        var agents = new Mock<IWorkspaceAgentQueryService>();
        agents.Setup(a => a.ListAgentsAsync("ws", It.IsAny<CancellationToken>())).ReturnsAsync(
            [new() { AgentId = "planner-id", Name = "same", IsEnabled = true },
             new() { AgentId = "other", Name = "same", IsEnabled = true }]);
        services.AddSingleton(agents.Object);
        var profiles = new Mock<IAgentRuntimeProfileResolver>(MockBehavior.Strict);
        profiles.Setup(x => x.ResolveAsync("ws", "planner-id", It.IsAny<CancellationToken>())).ReturnsAsync(new AgentRuntimeProfile
        {
            WorkspaceId = "ws", AgentId = "planner-id", DisplayName = "same", MainSessionId = "private-chat",
            SystemPrompt = "planner-role", PreferredProviderId = "provider-a", PreferredModelId = "model-a",
            LlmConfig = new() { ModelId = "model-a" }
        });
        services.AddScoped(_ => profiles.Object);
        var model = new Mock<ILlmInvocationService>(MockBehavior.Strict);
        model.Setup(x => x.InvokeAsync(It.IsAny<LlmInvocationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((LlmInvocationRequest request, CancellationToken _) =>
            {
                if (request.Profile?.ProfileId == "workflow.verifier")
                    return new LlmInvocationResult { Success = true, ReplyText = Sign(request.Messages.Single().Content!) };
                _planners.Add(request);
                return new LlmInvocationResult { Success = true,
                    ReplyText = """{"scope":"planner-marker","tests":"boundary","rollback":"revert"}""" };
            });
        services.AddSingleton(model.Object);
        var config = new Mock<ILlmConfigService>();
        config.Setup(c => c.GetAllModels()).Returns([]);
        config.Setup(c => c.Resolve("provider-a", "model-a")).Returns(new LlmConfig { ModelId = "model-a" });
        services.AddSingleton(config.Object);
        var writer = new Mock<ISubAgentInvocationService>();
        writer.Setup(x => x.InvokeAsync(It.IsAny<SubAgentInvocationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SubAgentInvocationRequest request, CancellationToken _) =>
            {
                _writers.Add(request);
                File.WriteAllText(Path.Combine(request.WorkingDirectory!, "Boundary.cs"), $$"""
                    using Microsoft.VisualStudio.TestTools.UnitTesting;
                    namespace Sample;
                    [TestClass] public class Boundary {
                      static bool OK(int x) => x < 10;
                      [TestMethod] public void Rejects() => Assert.IsFalse(OK({{(weak && _writers.Count == 1 ? 11 : 10)}}), "boundary violation");
                    }
                    """);
                return new SubAgentInvocationResult { Status = "completed", Reply = "writer-private",
                    SubSessionId = "child", RunId = "author-" + _writers.Count };
            });
        services.AddSingleton(writer.Object);
        services.AddSingleton<RuntimeTaskPipelineNodeAgentRunner>();
        services.AddSingleton<MessageFabricNodeAdapter>();
        services.AddSingleton(sp => new SqliteTaskPipelineService(_factory, new WorkspaceIsolationManager(),
            sp.GetRequiredService<RuntimeTaskPipelineNodeAgentRunner>(), NullLogger<SqliteTaskPipelineService>.Instance,
            workspaceRootResolver: _ => _root.FullName, controls: sp.GetRequiredService<IExecutionControlService>(),
            gates: this, relay: sp.GetRequiredService<MessageFabricNodeAdapter>()));
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private async Task ExecuteTurnAsync(ServiceProvider host)
    {
        var scopes = host.GetRequiredService<IServiceScopeFactory>();
        var signal = host.GetRequiredService<ICommittedEventSignal>();
        var leases = new SqliteExecutionLeaseStore(scopes, NullLogger<SqliteExecutionLeaseStore>.Instance);
        var lease = await leases.TryAcquireAsync("worker", TimeSpan.FromMinutes(1), default);
        Assert.IsNotNull(lease);
        var bridge = new BuiltInApiRuntimeBridgeFactory(Mock.Of<IRuntimeAgentDispatcher>(),
            NullLogger<TurnExecutorAdapter>.Instance, new(), host.GetRequiredService<RuntimeTaskPipelineNodeAgentRunner>());
        var journal = new SqliteExecutionJournal(scopes, signal, NullLogger<SqliteExecutionJournal>.Instance);
        var snapshots = new Mock<IAgentExecutionSnapshotFactory>();
        snapshots.Setup(s => s.CreateAsync(It.IsAny<AgentRuntimeProfile>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentExecutionSnapshot("snap", "ws", "agent", 1, "hash", "Agent", null, null,
                null, "provider-a", "profile", "model-a", null, null, null, null, null, 10, 20, null,
                DateTimeOffset.UtcNow, ["text"], null));
        var coordinator = new ExecutionRunCoordinator(leases, journal, new TurnExecutorAdapter(_parallelCrew ? new CrewBridges(this, host, bridge) : bridge),
            Mock.Of<IAgentRuntimeProfileResolver>(), snapshots.Object, new ChatMessageRepository(_factory),
            new ExecutionCommandReader(_factory), new SqliteControlInbox(scopes, NullLogger<SqliteControlInbox>.Instance),
            Mock.Of<IAudioArtifactLocalFileResolver>(), host.GetRequiredService<ILlmConfigService>(),
            NullLogger<ExecutionRunCoordinator>.Instance);
        var outcome = await coordinator.ExecuteAsync(lease, default);
        Assert.AreEqual(TurnTerminalKind.Completed, outcome.Terminal.Kind, outcome.Terminal.ErrorMessage);
    }

    private static Task<TaskPipelineRunRecord> StartRelayAsync(SqliteTaskPipelineService service, string id = "one")
        => service.StartRunAsync(new() { WorkspaceId = "ws", TaskId = id, GraphId = "authoritative-single", RequestId = id });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WorkflowRelay_RestartAfterAck_ThreeRoles_SettlesOnce(bool weak)
    {
        _real = weak;
        var card = await RelayPolicyAsync();
        await using var db = _factory.CreateDbContext();
        string run;
        await using (var first = RelayHost(weak))
        {
            var service = first.GetRequiredService<SqliteTaskPipelineService>();
            run = (await StartRelayAsync(service)).RunId;
            Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run));
            Assert.AreEqual(6, await db.Database.SqlQueryRaw<int>("SELECT count(*) Value FROM workflow_subscriptions").SingleAsync());
            Assert.IsFalse(await db.RoomMessages.AnyAsync());
            await service.ReconcileRelayAsync(default);
            var delivery = await db.MessageDeliveries.AsNoTracking().SingleAsync();
            Assert.AreEqual("planner-id", delivery.TargetId);
            Assert.AreEqual("delivered", delivery.Status);
            Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>("SELECT count(*) Value FROM workflow_receipts WHERE kind='message.delivered'").SingleAsync());
        }

        await SqliteTaskPipelineService.RecoverInterruptedNodesAsync(db, long.MaxValue, default);
        await using var host = RelayHost(weak);
        var active = host.GetRequiredService<SqliteTaskPipelineService>();
        await active.ReconcileRelayAsync(default);
        Assert.IsFalse(await active.ExecuteNextReadyNodeAsync(run));
        var spare = await active.SeedIssueToCommitTemplateAsync("ws");
        var probe = await active.StartRunAsync(new() { WorkspaceId = "ws", GraphId = spare.GraphId });
        Assert.Contains(probe.RunId, await SqliteTaskPipelineService.ListDispatchSlotsAsync(db, 1, default, 1));
        await active.CancelRunAsync(probe.RunId);
        Assert.AreEqual(1, await db.ChatExecutionCommands.CountAsync());
        Assert.AreEqual(PipelineNodeLifecycleStatus.Running, (await active.GetRunAsync(run))!.Nodes[0].Status);
        await ExecuteTurnAsync(host);
        await Task.WhenAll(active.ReconcileRelayAsync(default), active.ReconcileRelayAsync(default));
        var planner = _planners.Single();
        Assert.AreNotEqual("private-chat", planner.SessionId);
        Assert.AreEqual("planner-id", planner.AgentInstanceId);
        Assert.IsEmpty(planner.Tools);
        Assert.AreEqual("planner-role", planner.Messages[0].Content);
        for (var i = 0; i < (weak ? 2 : 1); i++)
        {
            Assert.IsTrue(await active.ExecuteNextReadyNodeAsync(run));
            await active.ReconcileRelayAsync(default);
            await ExecuteTurnAsync(host);
            await active.ReconcileRelayAsync(default);
            var node = (await active.GetRunAsync(run))!.Nodes.Last();
            Assert.AreEqual(PipelineNodeLifecycleStatus.Verifying, node.Status, node.LastVerificationSummary);
            Assert.Contains("planner-marker", _writers[i].Task);
            Assert.IsFalse(_writers[i].CapabilityPolicy!.AllowShellExecution);
            Assert.IsFalse(_writers[i].CapabilityPolicy!.AllowNetworkAccess);
            if (i == 1)
            {
                Assert.AreEqual(_writers[0].ParentAgentInstanceId, _writers[1].ParentAgentInstanceId);
                Assert.Contains("mutation_survived", _writers[1].Task);
                Assert.Contains("trxHash", _writers[1].ParentContextSnapshot!);
            }
            await TickAsync(card);
        }
        Assert.Contains("review:", await StatesAsync());
        await ReviewAsync();
        // Restart with an already completed review, then with the committed handoff waiting for projection.
        await using var recovery = RelayHost(weak);
        await TickAsync(card);
        var recovered = recovery.GetRequiredService<SqliteTaskPipelineService>();
        Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>(
            "SELECT count(*) Value FROM workflow_projections WHERE projected IS NULL AND outcome='passed'").SingleAsync());
        Assert.DoesNotContain("writer-private", JsonSerializer.Serialize(_inputs.Single()));
        await recovered.ReconcileRelayAsync(default);
        await recovered.ReconcileRelayAsync(default);
        var final = (await recovered.GetRunAsync(run))!;
        Assert.AreEqual(TaskPipelineRunStatus.Completed, final.Status, await StatesAsync());
        Assert.HasCount(1, final.Handoffs);
        Assert.AreEqual(1, await db.TaskEvents.CountAsync(e => e.EventType == TaskEventType.TaskCompleted));
        Assert.AreEqual(weak ? 3 : 2, await db.ChatExecutionCommands.CountAsync());
        Assert.AreEqual(1, await db.MessageDeliveries.CountAsync());
        var reply = await db.RoomMessages.AsNoTracking().SingleAsync(m => m.ReplyToMessageId != null);
        Assert.AreEqual("planner-id", reply.FromId);
        Assert.AreEqual((await db.MessageDeliveries.SingleAsync()).MessageId, reply.ReplyToMessageId);
        Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>(
            "SELECT count(*) Value FROM workflow_receipts WHERE kind='message.replied'").SingleAsync());
        Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("SELECT count(*) Value FROM workflow_subscriptions").SingleAsync());
        Assert.AreEqual(weak ? 2 : 1, await db.Database.SqlQueryRaw<int>("SELECT count(*) Value FROM workflow_projections WHERE projected IS NOT NULL").SingleAsync());
        Assert.AreEqual(weak ? 2 : 1, await db.Database.SqlQueryRaw<int>("SELECT count(*) Value FROM workflow_dispatches WHERE mode='perRequest' AND state='applied'").SingleAsync());
        Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("SELECT count(*) Value FROM workflow_dispatches WHERE request IS NOT NULL").SingleAsync());
    }
}
