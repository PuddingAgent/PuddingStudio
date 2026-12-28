using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.CompilerServices;
using System.Text.Json;
using PuddingCode.Abstractions;
using PuddingCode.Runtime;
using PuddingCode.Core;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Execution;
using PuddingPlatform.Services.AgentChat;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class ExecutionLeaseStoreRecoveryTests
{
    private SqliteConnection _connection = null!;
    private ServiceProvider _provider = null!;
    private SqliteExecutionLeaseStore _store = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContext<PlatformDbContext>(options => options.UseSqlite(_connection));
        _provider = services.BuildServiceProvider();

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        await db.Database.EnsureCreatedAsync();

        _store = new SqliteExecutionLeaseStore(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SqliteExecutionLeaseStore>.Instance);
    }

    [TestCleanup]
    public async Task CleanupAsync()
    {
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [TestMethod]
    public async Task ChatExecutionRecovery_OnlyOriginalAcquisitionGetsPermit()
    {
        await SeedPendingAsync("recover", 1);
        var first = await _store.TryAcquireAsync("worker", TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.IsNotNull(first);
        Assert.AreEqual(1, first.AttemptCount);
        Assert.AreEqual(TimeSpan.FromSeconds(10), new ChatExecutionOptions(3, 1).CreateRecovery(first)?.Backoff);
        Assert.AreEqual(TimeSpan.FromSeconds(15), new ChatExecutionOptions(3, 60).CreateRecovery(first)?.Backoff);
        await _store.ReleaseAsync(first, RunStatus.LeaseLost, CancellationToken.None);
        var next = await _store.TryAcquireAsync("worker", TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.IsNotNull(next);
        Assert.AreEqual(2, next.AttemptCount);
        Assert.IsNull(new ChatExecutionOptions().CreateRecovery(next));
    }

    [TestMethod]
    [DataRow("system")]
    [DataRow("agent")]
    public async Task Acquire_PrefersHumanInputOverOlderInternalWork(string senderKind)
    {
        await SeedPendingAsync("background", 1, FabricMetadata(senderKind));
        await SeedPendingAsync("human", 2);

        var lease = await _store.TryAcquireAsync("worker", TimeSpan.FromMinutes(2), CancellationToken.None);

        Assert.AreEqual("human", lease?.CommandId);
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        Assert.AreEqual("pending", (await db.ChatExecutionCommands.SingleAsync(c => c.CommandId == "background")).Status);
        // Priority never creates a second active run, nor cancels/drops internal work.
        Assert.IsNull(await _store.TryAcquireAsync("other-worker", TimeSpan.FromMinutes(2), CancellationToken.None));
        await _store.ReleaseAsync(lease!, RunStatus.Succeeded, CancellationToken.None);
        Assert.AreEqual("background", (await _store.TryAcquireAsync("worker", TimeSpan.FromMinutes(2), CancellationToken.None))?.CommandId);
    }

    [TestMethod]
    public async Task Acquire_QueuedOwnerDigestYieldsToGreeting_ThenResumes()
    {
        const string digest = "task-wake-42-12";
        await SeedPendingAsync(digest, 1, """{"source":"task.owner_digest","task_id":"42"}""");
        await SeedPendingAsync("greeting", 2);

        var first = await _store.TryAcquireAsync("worker", TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.AreEqual("greeting", first?.CommandId);
        Assert.IsNull(await _store.TryAcquireAsync("other", TimeSpan.FromMinutes(2), CancellationToken.None));
        await _store.ReleaseAsync(first!, RunStatus.Succeeded, CancellationToken.None);
        Assert.AreEqual(digest, (await _store.TryAcquireAsync("worker", TimeSpan.FromMinutes(2), CancellationToken.None))?.CommandId);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("not-json")]
    [DataRow("{\"source\":\"task.owner_digest\"}")]
    [DataRow("{}")]
    [DataRow("{\"message_fabric_from_kind\":\"system\"}")]
    [DataRow("{\"message_fabric_ingress\":\"true\",\"message_fabric_from_kind\":\"user\"}")]
    public async Task Acquire_PreservesForegroundFifoAndUnknownMetadata(string? metadata)
    {
        await SeedPendingAsync("first", 1, metadata);
        await SeedPendingAsync("second", 2);
        Assert.AreEqual("first", (await _store.TryAcquireAsync("worker", TimeSpan.FromMinutes(2), CancellationToken.None))?.CommandId);
    }

    [TestMethod]
    public async Task Acquire_PreservesBackgroundFifoAcrossUnblockedConversations()
    {
        await SeedPendingAsync("background", 1, FabricMetadata("system"), "other-conversation");
        await SeedPendingAsync("human", 2);
        Assert.AreEqual("background", (await _store.TryAcquireAsync("worker", TimeSpan.FromMinutes(2), CancellationToken.None))?.CommandId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Acquire_ActiveBackgroundIsNotPreempted_ButRecoveredBackgroundYieldsToHuman(bool expired)
    {
        var active = await SeedRunningExecutionAsync(expired);
        await using (var scope = _provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var command = await db.ChatExecutionCommands.SingleAsync();
            command.MetadataJson = FabricMetadata("system");
            await db.SaveChangesAsync();
        }
        await SeedPendingAsync("human", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1);
        if (!expired)
        {
            Assert.IsNull(await _store.TryAcquireAsync("worker", TimeSpan.FromMinutes(2), CancellationToken.None));
            await _store.ReleaseAsync(active, RunStatus.LeaseLost, CancellationToken.None);
        }
        Assert.AreEqual("human", (await _store.TryAcquireAsync("worker", TimeSpan.FromMinutes(2), CancellationToken.None))?.CommandId);
    }

    private static string FabricMetadata(string senderKind) => System.Text.Json.JsonSerializer.Serialize(
        new Dictionary<string, string>
        {
            [MessageFabricTurnMetadata.IsIngress] = "true",
            [MessageFabricTurnMetadata.FromKind] = senderKind,
        });

    private async Task SeedPendingAsync(string id, long createdAt, string? metadata = null, string conversation = "conversation-1")
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        db.ChatExecutionCommands.Add(new ChatExecutionCommandEntity
        {
            BatchId = id, CommandId = id, WorkspaceId = "default", SessionId = conversation,
            ClientRequestId = id,
            MessageId = id + "-assistant", UserMessageId = id + "-user", TurnId = id + "-turn",
            AgentInstanceId = "agent-1", Status = "pending", CreatedAt = createdAt, MetadataJson = metadata,
        });
        await db.SaveChangesAsync();
    }

    [TestMethod]
    [DataRow("worker-1", true, true, true)]
    [DataRow("different-worker", true, true, false)]
    [DataRow("worker-1", false, true, false)]
    [DataRow("worker-1", true, false, false)]
    public async Task ExclusiveStartup_OnlyReconcilesOrphanedCliPeerTurns(
        string worker, bool cli, bool peer, bool recover)
    {
        var old = await SeedRunningExecutionAsync(expired: false);
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var command = await db.ChatExecutionCommands.SingleAsync();
        if (cli) command.ExecutionProviderJson = "{}";
        if (peer) command.UserMessageId = "fabric-turn-message:inbound";
        await db.SaveChangesAsync();
        Assert.IsNull(await _store.TryAcquireAsync(worker, TimeSpan.FromMinutes(2), default));
        Assert.AreEqual(recover ? 1 : 0,
            await SqliteExecutionLeaseStore.ExpirePriorCliLeasesAsync(db, worker, default));
        Assert.AreEqual(0, await SqliteExecutionLeaseStore.ExpirePriorCliLeasesAsync(db, worker, default));
        var next = await _store.TryAcquireAsync(worker, TimeSpan.FromMinutes(2), default);
        if (!recover) { Assert.IsNull(next); return; }
        Assert.IsNotNull(next);
        Assert.AreEqual(old.TurnId, next.TurnId);
        Assert.AreEqual(old.CommandId, next.CommandId);
        Assert.AreNotEqual(old.RunId, next.RunId);
        Assert.AreEqual("lease_lost", (await db.ExecutionRuns.AsNoTracking().SingleAsync(r => r.RunId == old.RunId)).Status);
    }

    [TestMethod]
    public async Task Release_RestoresCommandAndTurnForRetryInOneOperation()
    {
        var lease = await SeedRunningExecutionAsync(expired: false);

        await _store.ReleaseAsync(lease, RunStatus.LeaseLost, CancellationToken.None);

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var command = await db.ChatExecutionCommands.AsNoTracking().SingleAsync();
        var turn = await db.ConversationTurns.AsNoTracking().SingleAsync();
        var run = await db.ExecutionRuns.AsNoTracking().SingleAsync();

        Assert.AreEqual("pending", command.Status);
        Assert.IsNull(command.LeaseOwner);
        Assert.IsNull(command.LeaseUntil);
        Assert.AreEqual("accepted", turn.Status);
        Assert.IsNull(turn.TerminalSequence);
        Assert.AreEqual("lease_lost", run.Status);
        Assert.IsNotNull(run.CompletedAt);
    }

    [TestMethod]
    public async Task Acquire_ReclaimsExpiredRunAndRestoresTurnBeforeRetry()
    {
        var expiredLease = await SeedRunningExecutionAsync(expired: true);

        var nextLease = await _store.TryAcquireAsync(
            "worker-2",
            TimeSpan.FromMinutes(2),
            CancellationToken.None);

        Assert.IsNotNull(nextLease);
        Assert.AreEqual(expiredLease.CommandId, nextLease.CommandId);
        Assert.AreEqual("worker-2", nextLease.WorkerId);

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var command = await db.ChatExecutionCommands.AsNoTracking().SingleAsync();
        var turn = await db.ConversationTurns.AsNoTracking().SingleAsync();
        var runs = await db.ExecutionRuns.AsNoTracking()
            .OrderBy(run => run.FencingToken)
            .ToListAsync();

        Assert.AreEqual("leased", command.Status);
        Assert.AreEqual("worker-2", command.LeaseOwner);
        Assert.AreEqual(2, command.AttemptCount);
        Assert.AreEqual("accepted", turn.Status);
        Assert.AreEqual(2, runs.Count);
        Assert.AreEqual("lease_lost", runs[0].Status);
        Assert.IsNotNull(runs[0].CompletedAt);
        Assert.AreEqual("leased", runs[1].Status);
    }

    [TestMethod]
    public async Task RecoveredLease_PendingCancellation_ClosesBeforeRuntimeAndAcknowledgesAfterCommit()
    {
        var expiredLease = await SeedRunningExecutionAsync(expired: true);
        await using (var scope = _provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            db.ControlMessages.Add(new ControlMessageEntity
            {
                ControlId = "cancel-1", Sequence = 2,
                ConversationId = expiredLease.ConversationId, TurnId = expiredLease.TurnId,
                Kind = nameof(ControlMessageKind.CancelRequested), Payload = "user_cancelled",
                Status = "pending", CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            });
            await db.SaveChangesAsync();
        }

        var lease = await _store.TryAcquireAsync("worker-2", TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.IsNotNull(lease);
        var scopes = _provider.GetRequiredService<IServiceScopeFactory>();
        var journal = new SqliteExecutionJournal(scopes, new NoopSignal(), NullLogger<SqliteExecutionJournal>.Instance);
        var inbox = new SqliteControlInbox(scopes, NullLogger<SqliteControlInbox>.Instance);
        // Null execution dependencies deliberately prove cancellation precedes command/profile/LLM/tool work.
        var coordinator = new ExecutionRunCoordinator(_store, journal, null!, null!, null!, null!, null!,
            inbox, null!, null!, NullLogger<ExecutionRunCoordinator>.Instance);
        var outcome = await coordinator.ExecuteAsync(lease, CancellationToken.None);

        Assert.AreEqual(TurnTerminalKind.Cancelled, outcome.Terminal.Kind);
        await using var verify = _provider.CreateAsyncScope();
        var state = verify.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var command = await state.ChatExecutionCommands.AsNoTracking().SingleAsync();
        var turn = await state.ConversationTurns.AsNoTracking().SingleAsync();
        var control = await state.ControlMessages.AsNoTracking().SingleAsync();
        var runs = await state.ExecutionRuns.AsNoTracking().OrderBy(r => r.FencingToken).ToListAsync();
        Assert.AreEqual("cancelled", command.Status);
        Assert.AreEqual("cancelled", turn.Status);
        Assert.AreEqual(outcome.TerminalSequence, turn.TerminalSequence);
        Assert.AreEqual("lease_lost", runs[0].Status);
        Assert.AreEqual("cancelled", runs[1].Status);
        Assert.AreEqual("acknowledged", control.Status);
        Assert.AreEqual(lease.RunId, control.ConsumedByRunId);
        CollectionAssert.AreEqual(new[] { ConversationEventTypes.TurnCancelled },
            await state.ConversationEvents.Select(e => e.Type).ToArrayAsync());
        Assert.IsNull(await _store.TryAcquireAsync("worker-3", TimeSpan.FromMinutes(2), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            journal.CommitTerminalAsync(lease, TurnTerminal.Cancelled, [], CancellationToken.None));
    }

    private sealed class NoopSignal : ICommittedEventSignal
    {
        public void Signal(string conversationId, long committedThroughSequence) { }
        public ValueTask WaitForChangeAsync(string conversationId, long knownHead, CancellationToken ct) => ValueTask.CompletedTask;
    }

    [TestMethod]
    [DataRow("cancelled", true)]
    [DataRow("throw", true)]
    [DataRow("end", true)]
    [DataRow("completed", true)]
    [DataRow("cancelled", false)]
    public async Task RuntimeShutdown_RetainsOutputAndRecoversWithoutCancellationTerminal(string streamEnd, bool stopHost)
    {
        await SeedRunningExecutionAsync(expired: true);
        var lease = await _store.TryAcquireAsync("worker-2", TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.IsNotNull(lease);
        using var stopping = new CancellationTokenSource();
        var scopes = _provider.GetRequiredService<IServiceScopeFactory>();
        var journal = new SqliteExecutionJournal(scopes, new NoopSignal(), NullLogger<SqliteExecutionJournal>.Instance);
        var inbox = new SqliteControlInbox(scopes, NullLogger<SqliteControlInbox>.Instance);
        var fixture = new ExecutionInputs(lease);
        var coordinator = new ExecutionRunCoordinator(_store, journal,
            new EndingExecutor(streamEnd, stopHost ? stopping.Cancel : () => { }),
            fixture, fixture, fixture, fixture, inbox, null!, fixture, NullLogger<ExecutionRunCoordinator>.Instance);

        var outcome = await coordinator.ExecuteAsync(lease, stopping.Token);

        await using (var scope = _provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var command = await db.ChatExecutionCommands.AsNoTracking().SingleAsync();
            var turn = await db.ConversationTurns.AsNoTracking().SingleAsync();
            var run = await db.ExecutionRuns.AsNoTracking().SingleAsync(r => r.RunId == lease.RunId);
            var events = await db.ConversationEvents.AsNoTracking().OrderBy(e => e.Sequence).ToListAsync();
            Assert.IsTrue(events.Any(e => e.Type == ConversationEventTypes.MessageContentAppended
                && e.Payload.Contains("partial reply")), "Already produced output must survive shutdown.");
            Assert.AreEqual(stopHost ? "pending" : "cancelled", command.Status);
            Assert.AreEqual(stopHost ? "accepted" : "cancelled", turn.Status);
            Assert.AreEqual(stopHost ? "lease_lost" : "cancelled", run.Status);
            if (stopHost)
            {
                Assert.AreEqual(0L, outcome.TerminalSequence);
                Assert.IsNull(turn.TerminalSequence);
                Assert.IsFalse(events.Any(e => e.Type is ConversationEventTypes.TurnCancelled
                    or ConversationEventTypes.TurnFailed or ConversationEventTypes.TurnCompleted));
            }
            else
            {
                Assert.AreEqual(TurnTerminalKind.Cancelled, outcome.Terminal.Kind);
                Assert.AreEqual(1, events.Count(e => e.Type == ConversationEventTypes.TurnCancelled));
            }
        }
        var recovered = await _store.TryAcquireAsync("worker-3", TimeSpan.FromMinutes(2), CancellationToken.None);
        if (stopHost)
        {
            Assert.IsNotNull(recovered);
            Assert.AreEqual(lease.CommandId, recovered.CommandId);
            Assert.AreEqual(lease.TurnId, recovered.TurnId);
        }
        else Assert.IsNull(recovered);
    }

    private sealed class EndingExecutor(string ending, Action stop) : ITurnExecutor
    {
        public async IAsyncEnumerable<TurnExecutionEvent> ExecuteAsync(
            TurnExecutionContext context, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new("partial", ConversationEventTypes.MessageContentAppended, 1,
                JsonSerializer.SerializeToElement(new { delta = "partial reply" }), IsTerminal: false, TerminalInfo: null);
            stop();
            if (ending == "throw") ct.ThrowIfCancellationRequested();
            if (ending == "end") yield break;
            var terminal = ending == "completed" ? TurnTerminalInfo.Success("partial reply", null) : TurnTerminalInfo.Cancelled();
            yield return new("terminal", ending == "completed" ? ConversationEventTypes.TurnCompleted : ConversationEventTypes.TurnCancelled,
                1, JsonSerializer.SerializeToElement(new { }), IsTerminal: true, TerminalInfo: terminal);
        }
    }

    private sealed class ExecutionInputs(ExecutionLease lease) : IAgentRuntimeProfileResolver,
        IAgentExecutionSnapshotFactory, IChatMessageRepository, IExecutionCommandReader, ILlmConfigService
    {
        public Task<AgentRuntimeProfile> ResolveAsync(string workspaceId, string agentId, CancellationToken ct = default)
            => Task.FromResult(new AgentRuntimeProfile { WorkspaceId = workspaceId, AgentId = agentId, DisplayName = "Test" });
        public Task<AgentExecutionSnapshot> CreateAsync(AgentRuntimeProfile profile, AgentExecutionSnapshot? previousSnapshot, CancellationToken ct)
            => Task.FromResult(new AgentExecutionSnapshot("snapshot", lease.WorkspaceId, "agent-1", 1, "hash",
                null, null, null, null, "provider", "profile", "model", null, null, null, null, null,
                10, 10, TimeSpan.FromMinutes(5), DateTimeOffset.UtcNow));
        public Task<AgentExecutionSnapshot?> FindByIdAsync(string snapshotId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ChatMessageRow?> GetByMessageIdAsync(string messageId, CancellationToken ct = default) => Task.FromResult<ChatMessageRow?>(null);
        public Task<IReadOnlyList<ChatMessageRow>> GetMessagesCursorAsync(string sessionId, long? beforeId = null, int limit = 50, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> AnyBySessionIdAsync(string sessionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ExecutionCommandRecord?> GetAsync(string commandId, CancellationToken ct = default)
            => Task.FromResult<ExecutionCommandRecord?>(new ExecutionCommandRecord
            {
                CommandId = commandId, TraceId = lease.TraceId, WorkspaceId = lease.WorkspaceId,
                ConversationId = lease.ConversationId, TurnId = lease.TurnId, AgentInstanceId = "agent-1",
                AssistantMessageId = "assistant-message-1", UserMessageId = "user-message-1", Status = CommandStatus.Leased,
            });
        public Task<ExecutionCommandRecord?> FindByTurnIdAsync(string conversationId, string turnId, CancellationToken ct = default) => throw new NotSupportedException();
        public IReadOnlyList<LlmProviderInfo> GetEnabledProviders() => [];
        public IReadOnlyList<LlmModelInfo> GetAllModels() => [];
        public LlmConfig? Resolve(string providerId, string modelId) => null;
        public LlmProfileInfo? ResolveProfile(string profileId) => null;
        public LlmConfig? GetMemoryConfig() => null;
        public LlmConfig? GetEmbeddingConfig() => null;
        public LlmProviderStrategy? GetProviderStrategy(string providerId) => null;
        public LlmProviderStrategy? GetModelStrategy(string providerId, string modelId) => null;
        public void Reload(object config) => throw new NotSupportedException();
    }

    [TestMethod]
    public async Task Release_WithSucceededOutcome_MarksRunSucceededAndDoesNotRequeue()
    {
        var lease = await SeedRunningExecutionAsync(expired: false);

        await _store.ReleaseAsync(lease, RunStatus.Succeeded, CancellationToken.None);

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var command = await db.ChatExecutionCommands.AsNoTracking().SingleAsync();
        var turn = await db.ConversationTurns.AsNoTracking().SingleAsync();
        var run = await db.ExecutionRuns.AsNoTracking().SingleAsync();

        // AC1：正常完成（调用方声明 Succeeded）不得被贴成 lease_lost。
        Assert.AreNotEqual("lease_lost", run.Status);
        Assert.AreEqual("succeeded", run.Status);
        Assert.IsNotNull(run.CompletedAt);
        Assert.AreEqual("succeeded", command.Status);
        Assert.IsNull(command.LeaseOwner);
        Assert.IsNull(command.LeaseUntil);
        Assert.IsNotNull(command.CompletedAt);
        // 优雅释放不得把 Turn 退回 accepted（否则同一 Turn 会被重复执行）。
        Assert.AreEqual("running", turn.Status);
    }

    [TestMethod]
    public async Task Renew_FailsForExpiredRun_AndReclaimKeepsLeaseLost()
    {
        var expiredLease = await SeedRunningExecutionAsync(expired: true);

        var renewed = await _store.RenewAsync(
            expiredLease, TimeSpan.FromMinutes(2), CancellationToken.None);

        Assert.IsFalse(renewed);

        var nextLease = await _store.TryAcquireAsync(
            "worker-2", TimeSpan.FromMinutes(2), CancellationToken.None);

        Assert.IsNotNull(nextLease);

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var runs = await db.ExecutionRuns.AsNoTracking()
            .OrderBy(run => run.FencingToken)
            .ToListAsync();

        // AC1：真正丢失/过期回收的路径仍然写 lease_lost。
        Assert.AreEqual(2, runs.Count);
        Assert.AreEqual("lease_lost", runs[0].Status);
        Assert.IsNotNull(runs[0].CompletedAt);
    }

    [TestMethod]
    public async Task Acquire_ReplayedAttempt_ReusesExistingRunRowWithoutDuplicate()
    {
        await SeedReplayedAttemptAsync();

        var lease = await _store.TryAcquireAsync(
            "worker-2", TimeSpan.FromMinutes(2), CancellationToken.None);

        Assert.IsNotNull(lease);
        Assert.AreEqual("command-1", lease.CommandId);
        Assert.AreEqual("run-1", lease.RunId);

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var runs = await db.ExecutionRuns.AsNoTracking().ToListAsync();
        var command = await db.ChatExecutionCommands.AsNoTracking().SingleAsync();

        // AC2：同一 (command_id, attempt) 只产生一行 run，且不抛 SqliteException。
        Assert.AreEqual(1, runs.Count);
        Assert.AreEqual("run-1", runs[0].RunId);
        Assert.AreEqual(1, runs[0].Attempt);
        Assert.AreEqual(lease.FencingToken, runs[0].FencingToken);
        Assert.AreEqual("leased", runs[0].Status);
        Assert.AreEqual("worker-2", runs[0].WorkerId);
        Assert.IsNull(runs[0].CompletedAt);
        Assert.AreEqual("leased", command.Status);
        Assert.AreEqual(1, command.AttemptCount);
    }

    /// <summary>
    /// attempt_count(=0) 落后于既有 run 行(attempt=1)：回收/重放会把命令退回 pending 但不回退
    /// attempt_count，旧实现此时直接 INSERT 会撞 (command_id, attempt) 唯一键并抛异常。
    /// </summary>
    private async Task SeedReplayedAttemptAsync()
    {
        const string commandId = "command-1";
        const string conversationId = "conversation-1";
        const string turnId = "turn-1";
        var now = DateTimeOffset.UtcNow;
        var nowMs = now.ToUnixTimeMilliseconds();

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        db.ChatExecutionCommands.Add(new ChatExecutionCommandEntity
        {
            BatchId = "batch-1",
            CommandId = commandId,
            WorkspaceId = "default",
            SessionId = conversationId,
            MessageId = "assistant-message-1",
            UserMessageId = "user-message-1",
            TurnId = turnId,
            AgentInstanceId = "agent-1",
            Status = "pending",
            AttemptCount = 0,
            CreatedAt = nowMs,
        });
        db.ExecutionRuns.Add(new ExecutionRunEntity
        {
            RunId = "run-1",
            CommandId = commandId,
            ConversationId = conversationId,
            TurnId = turnId,
            Attempt = 1,
            WorkerId = "worker-1",
            Status = "lease_lost",
            LeaseUntil = now.AddMinutes(-1).ToUnixTimeMilliseconds(),
            StartedAt = nowMs,
            CompletedAt = nowMs,
            TerminalSequence = 7,
        });
        await db.SaveChangesAsync();
    }

    private async Task<ExecutionLease> SeedRunningExecutionAsync(bool expired)
    {
        const string commandId = "command-1";
        const string conversationId = "conversation-1";
        const string turnId = "turn-1";
        const string runId = "run-1";
        const string workerId = "worker-1";
        var now = DateTimeOffset.UtcNow;
        var leaseUntil = expired ? now.AddMinutes(-1) : now.AddMinutes(2);
        var nowMs = now.ToUnixTimeMilliseconds();

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        db.ChatExecutionCommands.Add(new ChatExecutionCommandEntity
        {
            BatchId = "batch-1",
            CommandId = commandId,
            WorkspaceId = "default",
            SessionId = conversationId,
            MessageId = "assistant-message-1",
            UserMessageId = "user-message-1",
            TurnId = turnId,
            AgentInstanceId = "agent-1",
            Status = "running",
            LeaseOwner = workerId,
            LeaseUntil = leaseUntil.ToUnixTimeMilliseconds(),
            AttemptCount = 1,
            CreatedAt = nowMs,
        });
        db.ConversationTurns.Add(new ConversationTurnEntity
        {
            ConversationId = conversationId,
            TurnId = turnId,
            CommandId = commandId,
            WorkspaceId = "default",
            Status = "running",
            AcceptedSequence = 1,
            CreatedAt = nowMs,
        });
        var run = new ExecutionRunEntity
        {
            RunId = runId,
            CommandId = commandId,
            ConversationId = conversationId,
            TurnId = turnId,
            Attempt = 1,
            WorkerId = workerId,
            Status = "running",
            LeaseUntil = leaseUntil.ToUnixTimeMilliseconds(),
            StartedAt = nowMs,
        };
        db.ExecutionRuns.Add(run);
        db.ConversationHeads.Add(new ConversationHeadEntity
        {
            ConversationId = conversationId,
            HeadSequence = 1,
        });
        await db.SaveChangesAsync();

        return new ExecutionLease(
            commandId,
            workerId,
            "default",
            conversationId,
            turnId,
            runId,
            run.FencingToken,
            leaseUntil)
        {
            TraceId = null,
        };
    }
}
