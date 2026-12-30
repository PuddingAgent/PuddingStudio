using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Execution;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Pipelines;
using PuddingWorkspaceIsolation;

namespace PuddingPlatformTests.Services;

public sealed partial class ExecutionRunCoordinatorBudgetBindingTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WorkflowDispatch_ExecutesOnceAndReturnsOnlyCommittedNodeEvidence(bool restart)
    {
        var directory = Directory.CreateTempSubdirectory("workflow-ledger-");
        try
        {
            var services = new ServiceCollection();
            var file = Path.Combine(directory.FullName, "workspace.db");
            services.AddDbContextFactory<PlatformDbContext>(o => o.UseSqlite($"Data Source={file};Pooling=False"));
            services.AddLogging();
            services.AddScoped<IConversationAcceptanceStore, ConversationAcceptanceStore>();
            services.AddSingleton<ICommittedEventSignal, CommittedEventSignal>();
            await using var provider = services.BuildServiceProvider();
            var factory = provider.GetRequiredService<IDbContextFactory<PlatformDbContext>>();
            await using var db = factory.CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            db.WorkspaceTasks.Add(new() { WorkspaceId = "ws-1", TaskId = "task-1", Title = "验证交接" });
            await db.SaveChangesAsync();
            await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
            // The canonical workflow completion path also reads the task gate ledger.
            await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
            var scope = provider.GetRequiredService<IServiceScopeFactory>();
            var signal = provider.GetRequiredService<ICommittedEventSignal>();
            var queue = new WorkflowNodeTurnQueue(scope, factory, signal);
            var native = new Mock<ISubAgentInvocationService>(MockBehavior.Strict);
            native.Setup(x => x.InvokeAsync(It.Is<SubAgentInvocationRequest>(r => r.WorkspaceId == "ws-1" &&
                r.WorkingDirectory != null && r.Task.Contains("verify-fixture") && r.LlmProfile.ModelId == "model-a"),
                It.IsAny<CancellationToken>())).ReturnsAsync(new SubAgentInvocationResult { Status = "completed",
                    Reply = "workflow-visible", SubSessionId = "actual-child", RunId = "actual-run",
                    Usage = new TokenUsageDto { PromptTokens = 5, CompletionTokens = 2, TotalTokens = 7 } });
            var config = new Mock<ILlmConfigService>();
            config.Setup(c => c.GetAllModels()).Returns([]);
            config.Setup(c => c.Resolve("provider-a", "model-a")).Returns(new LlmConfig { ModelId = "model-a" });
            var runner = new RuntimeTaskPipelineNodeAgentRunner(native.Object, config.Object,
                NullLogger<RuntimeTaskPipelineNodeAgentRunner>.Instance, turnQueue: queue);
            var service = new SqliteTaskPipelineService(factory, new WorkspaceIsolationManager(), runner,
                NullLogger<SqliteTaskPipelineService>.Instance, workspaceRootResolver: _ => directory.FullName);
            await service.SaveDefinitionFromDslAsync(new() { WorkspaceId = "ws-1", Language = "yaml", Source = """
                graphId: acceptance
                title: verify-fixture
                nodes:
                  - nodeId: worker
                    title: verify-fixture
                    kind: subAgent
                    completionGate:
                      requireL1Pass: false
                      l2Checker:
                        enabled: false
                edges: []
                """ });
            var run = await service.StartRunAsync(new() { WorkspaceId = "ws-1", GraphId = "acceptance",
                DefaultNodeRouteKey = "provider-a/model-a", Actor = "actor-1", TaskId = "task-1" });
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = deadline.Token;
            var leases = new SqliteExecutionLeaseStore(scope, NullLogger<SqliteExecutionLeaseStore>.Instance);
            async Task<ExecutionLease> AcquireAsync(Task<bool> dispatch)
            {
                while (true)
                {
                    var acquired = await leases.TryAcquireAsync("worker", TimeSpan.FromMinutes(1), ct);
                    if (acquired != null) return acquired;
                    if (dispatch.IsCompleted) Assert.Fail("No canonical command: " + await dispatch + " " +
                        (await service.GetRunAsync(run.RunId, ct))?.Nodes.Single().LastVerificationSummary);
                    await Task.Delay(30, ct);
                }
            }
            var bridge = new BuiltInApiRuntimeBridgeFactory(Mock.Of<IRuntimeAgentDispatcher>(),
                NullLogger<TurnExecutorAdapter>.Instance, new(), runner);
            var journal = new SqliteExecutionJournal(scope, signal, NullLogger<SqliteExecutionJournal>.Instance);
            var coordinator = new ExecutionRunCoordinator(leases, journal, new TurnExecutorAdapter(bridge),
                new FakeProfileResolver(), new FakeSnapshotFactory(), new ChatMessageRepository(factory),
                new ExecutionCommandReader(factory), new SqliteControlInbox(scope, NullLogger<SqliteControlInbox>.Instance),
                new FakeAudioResolver(), config.Object, NullLogger<ExecutionRunCoordinator>.Instance);
            if (restart)
            {
                // Stop the pipeline waiter before it can persist the first loop's result.
                using var host = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var interrupted = service.ExecuteNextReadyNodeAsync(run.RunId, host.Token);
                var old = await AcquireAsync(interrupted);
                host.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => interrupted);
                await SqliteTaskPipelineService.RecoverInterruptedNodesAsync(db, long.MaxValue, ct);
                var waiting = (await service.GetRunAsync(run.RunId, ct))!.Nodes.Single();
                Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHumanInput, waiting.Status);
                Assert.AreEqual(0, waiting.VerificationLoopCount);
                Assert.IsNotNull(waiting.LastQuestionForHuman);

                // The old worker is correctly fenced after recovery. Its failed command is immutable.
                Assert.AreEqual(TurnTerminalKind.Failed, (await coordinator.ExecuteAsync(old, ct)).Terminal.Kind);
                var note = await service.SendMessageToNodeAgentAsync(run.RunId, "worker", "核对中", false, ct: ct);
                Assert.AreEqual(waiting.Attempt, note.Nodes.Single().Attempt);
                Assert.AreEqual(TaskPipelineRunStatus.AwaitingHumanInput, note.Status);
                var resumed = await service.SendMessageToNodeAgentAsync(run.RunId, "worker", "继续验证", true, ct: ct);
                var ready = resumed.Nodes.Single();
                Assert.AreEqual(waiting.Attempt + 1, ready.Attempt);
                Assert.AreEqual(PipelineNodeLifecycleStatus.Ready, ready.Status);
                Assert.IsNull(ready.LastQuestionForHuman);
                Assert.AreEqual(waiting.WorkingDirectoryPath, ready.WorkingDirectoryPath);
                Assert.IsFalse(await queue.TryStartAsync(old.CommandId, old.RunId, ct));
            }
            var dispatch = service.ExecuteNextReadyNodeAsync(run.RunId, ct);
            var lease = await AcquireAsync(dispatch);
            var outcome = await coordinator.ExecuteAsync(lease, ct);
            Assert.IsTrue(await dispatch);
            Assert.AreEqual(TurnTerminalKind.Completed, outcome.Terminal.Kind, outcome.Terminal.ErrorMessage);
            var node = (await service.GetRunAsync(run.RunId, ct))!.Nodes.Single();
            Assert.AreEqual("actual-child", node.ActualSubSessionId);
            Assert.AreEqual("actual-run", node.ActiveSubAgentRunId);
            var command = await db.ChatExecutionCommands.AsNoTracking().SingleAsync(c => c.CommandId == lease.CommandId, ct);
            var invocation = JsonSerializer.Deserialize<WorkflowNodeInvocation>(command.WorkflowNodeJson!)!;
            if (restart)
            {
                var failed = await db.ChatExecutionCommands.AsNoTracking().SingleAsync(c => c.Status == "failed", ct);
                Assert.AreNotEqual(failed.ClientRequestId, invocation.OperationId);
                Assert.AreEqual(2, invocation.Request.Attempt);
                Assert.IsTrue(invocation.Request.ConversationHistory.Any(m => m.Content == "继续验证"));
            }
            var replay = await queue.SubmitAsync(invocation, ct);
            Assert.AreEqual("workflow-visible", replay.Reply);
            native.Verify(x => x.InvokeAsync(It.IsAny<SubAgentInvocationRequest>(), It.IsAny<CancellationToken>()), Times.Once);
            var rows = await db.ConversationEvents.OrderBy(e => e.Sequence).ToListAsync(ct);
            using var started = JsonDocument.Parse(rows.Single(r => r.Type == ConversationEventTypes.TurnStarted &&
                r.CommandId == lease.CommandId).Payload);
            Assert.AreEqual("WorkflowNode", started.RootElement.GetProperty("invocationOrigin").GetProperty("kind").GetString());
            Assert.AreEqual("task-1", started.RootElement.GetProperty("taskId").GetString());
            Assert.HasCount(1, rows.Where(r => r.Type == ConversationEventTypes.UsageRecorded).ToList());
            var eventStore = new ConversationEventStore(scope, signal, NullLogger<ConversationEventStore>.Instance,
                PuddingPlatform.Services.Mobile.ApprovalGrants.ProjectAsync);
            var recorder = new TokenUsageRecorder(scope, new TokenUsageNormalizer(), NullLogger<TokenUsageRecorder>.Instance);
            var projector = new ConversationProjector(scope, factory, eventStore,
                new ChatTranscriptWriter(scope, NullLogger<ChatTranscriptWriter>.Instance),
                new ConversationReadModelProjectionStore(NullLogger<ConversationReadModelProjectionStore>.Instance),
                NullLogger<ConversationProjector>.Instance, recorder);
            var projected = await projector.ProjectAsync(lease.ConversationId, ct);
            Assert.IsNull(projected.Error);
            await projector.ProjectAsync(lease.ConversationId, ct);
            Assert.AreEqual(0, await db.TokenUsageEvents.CountAsync(ct), "The parent must not book the child's aggregate again.");
            var facts = await db.EventOutbox.Where(e => e.StreamId == "ws-1").OrderBy(e => e.Sequence).ToListAsync(ct);
            CollectionAssert.AreEqual(rows.Select(r => r.EventId).ToArray(), facts.Select(f => f.BusinessRef).ToArray());
            foreach (var (row, fact) in rows.Zip(facts))
            {
                Assert.AreEqual(row.Type, fact.Kind);
                Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(row.Payload))), fact.PayloadHash);
                Assert.AreEqual($"conversation/{row.ConversationId}/{row.Sequence}", fact.PayloadRef);
            }
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public async Task Acceptance_OutboxFailureRollsBackInputAndCommandBeforeRetry()
    {
        await using var host = await CoordinatorHost.CreateAsync(false);
        var factory = host.Provider.GetRequiredService<IDbContextFactory<PlatformDbContext>>();
        var request = new SubmitTurnRequest
        {
            ClientRequestId = "retry-request", ClientMessageId = "retry-input",
            Recipients = new RecipientRequest { Type = "agent", AgentIds = ["worker"] },
            Content = [new ContentPart { Type = "text", Text = "hello" }]
        };
        async Task<AcceptanceResult> SubmitAsync()
        {
            await using var db = factory.CreateDbContext();
            var store = new ConversationAcceptanceStore(db, new CommittedEventSignal(), NullLogger<ConversationAcceptanceStore>.Instance);
            return await store.AcceptBatchAsync(request, "ws-1", "conv-1", "owner", default);
        }
        await using var read = factory.CreateDbContext();
        await read.Database.ExecuteSqlRawAsync("CREATE TRIGGER block_accept BEFORE INSERT ON event_outbox BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        await Assert.ThrowsExactlyAsync<SqliteException>(() => SubmitAsync());
        Assert.AreEqual(0, await read.ChatMessages.CountAsync());
        Assert.AreEqual(0, await read.ChatExecutionCommands.CountAsync());
        Assert.AreEqual(0, await read.AcceptanceBatches.CountAsync());
        Assert.AreEqual(0, await read.ConversationEvents.CountAsync());
        Assert.AreEqual(0, await read.EventOutbox.CountAsync());
        await read.Database.ExecuteSqlRawAsync("DROP TRIGGER block_accept");
        var accepted = await SubmitAsync();
        var replay = await SubmitAsync();
        Assert.AreEqual(accepted.CommandIds.Single(), replay.CommandIds.Single());
        Assert.AreEqual(1, await read.EventOutbox.CountAsync());
    }

    [TestMethod]
    public async Task UsageRetryAndFailedOutboxAppend_PreserveLedgerAndWorkspaceCursor()
    {
        await using var host = await CoordinatorHost.CreateAsync(false);
        var command = await host.SeedAsync("usage-test", null);
        var scope = host.Provider.GetRequiredService<IServiceScopeFactory>();
        var signal = new CommittedEventSignal();
        var journal = new SqliteExecutionJournal(scope, signal, NullLogger<SqliteExecutionJournal>.Instance);
        using var reader = host.Provider.CreateScope();
        var db = reader.ServiceProvider.GetRequiredService<PlatformDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO conversation_heads(conversation_id,head_sequence) VALUES ('conv-1',{command.Sequence})");
        var leases = new SqliteExecutionLeaseStore(scope, NullLogger<SqliteExecutionLeaseStore>.Instance);
        var lease = await leases.TryAcquireAsync("worker", TimeSpan.FromMinutes(1), default);
        Assert.IsNotNull(lease);
        NewConversationEvent Event(string type, string producer, int tokens) => new(Guid.NewGuid().ToString("N"),
            type, 1, lease.WorkspaceId, lease.TurnId, lease.CommandId, lease.RunId, null, null, null, producer,
            JsonSerializer.SerializeToElement(new { tokens }));
        await journal.StartRunAsync(lease, "snapshot", Event(ConversationEventTypes.TurnStarted, "start", 0), default);
        var usage = Event(ConversationEventTypes.UsageRecorded, "call-1", 5);
        await journal.AppendOutputAsync(lease, [usage], default);
        var replay = await journal.AppendOutputAsync(lease, [usage with { EventId = "retry" }], default);
        Assert.AreEqual(0, replay.Count);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => journal.AppendOutputAsync(lease,
            [Event(usage.Type, "call-2", 5), Event(usage.Type, "call-1", 7)], default));
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_fact BEFORE INSERT ON event_outbox BEGIN SELECT RAISE(ABORT,'fixture failure'); END;");
        await Assert.ThrowsExactlyAsync<SqliteException>(() => journal.AppendOutputAsync(lease, [Event(usage.Type, "call-2", 5)], default));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_fact");
        await journal.AppendOutputAsync(lease, [Event(usage.Type, "call-2", 5)], default);
        Assert.AreEqual(4, await db.ConversationEvents.CountAsync());
        CollectionAssert.AreEqual(new long[]{1,2,3}, await db.EventOutbox.OrderBy(r=>r.Sequence).Select(r=>r.Sequence).ToArrayAsync());
        Assert.AreEqual(command.Sequence + 3L, await db.ConversationHeads.Select(h=>h.HeadSequence).SingleAsync());
    }
}
