using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Services;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ContextWindowManagerTests
{
    private sealed class HistoryClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public async Task HistoryExpiry_ReleasesIdentitiesAndRechecksRenewalAndActivity()
    {
        var clock = new HistoryClock();
        var sessions = new AgentSessionManager();
        var compaction = new CompactionCoordinator();
        var manager = new ContextWindowManager(sessions, new InMemoryRuntimeSessionStore(),
            new ExecutionControlRegistry(), new ExecutionJournal(), NullLogger<ContextWindowManager>.Instance,
            compactionCoordinator: compaction, clock: clock);
        var message = new ChatMessage(ChatRole.User, "durable");
        void Populate(string id)
        {
            manager.GetOrCreateHistory(id).Add(message);
            manager.RegisterDurableCheckpoint(id, message, "db-" + id);
            manager.TouchHistoryAccess(id, TimeSpan.FromMinutes(1));
        }
        bool HasIdentity(string id) => manager.ResolveDurableSpan(id, [message]).AllResolved;
        for (var i = 0; i < 1000; i++)
            Populate($"s{i}");
        foreach (var id in new[] { "busy", "waiting", "protected", "renewed", "compacting", "unwritten" })
            Populate(id);
        manager.MarkSessionExecuting("busy");
        sessions.MarkWaitingEvent("waiting");
        await using var lease = await compaction.AcquireAsync("compacting");
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.IsTrue(manager.ExpiredHistoryIds().Contains("renewed"));
        manager.TouchHistoryAccess("renewed", TimeSpan.FromMinutes(1));
        Assert.IsFalse(manager.EvictExpiredHistory("renewed", requireDurable: false));
        Assert.IsFalse(manager.EvictExpiredHistory("unwritten", requireDurable: true));
        manager.CleanupExpiredSessions("protected");
        for (var i = 0; i < 1000; i++)
        {
            Assert.IsFalse(HasIdentity($"s{i}"));
            Assert.IsEmpty(manager.GetOrCreateHistory($"s{i}"));
        }
        foreach (var id in new[] { "busy", "waiting", "protected", "renewed", "compacting" })
            Assert.IsTrue(HasIdentity(id), id);
        Assert.IsTrue(manager.TryMarkMessageDispatched("busy", "id"));
        manager.InvalidateHistory("busy");
        Assert.IsFalse(HasIdentity("busy"));
        Assert.IsFalse(manager.TryMarkMessageDispatched("busy", "id"));
    }

    [TestMethod]
    public void TerminalExpiry_ClearsIdentityEvenWithoutHistoryAccessTimestamp()
    {
        var sessions = new AgentSessionManager();
        var manager = new ContextWindowManager(sessions, new InMemoryRuntimeSessionStore(),
            new ExecutionControlRegistry(), new ExecutionJournal(), NullLogger<ContextWindowManager>.Instance);
        var message = new ChatMessage(ChatRole.User, "checkpoint");
        sessions.GetOrCreate("s", "test", TimeSpan.FromTicks(1));
        manager.RegisterDurableCheckpoint("s", message, "m");
        manager.TryMarkMessageDispatched("s", "id");
        Assert.IsTrue(SpinWait.SpinUntil(() => DateTimeOffset.UtcNow - sessions.Get("s")!.LastActiveAt
            > TimeSpan.FromTicks(1), TimeSpan.FromSeconds(1)));
        manager.CleanupExpiredSessions("other");
        Assert.IsNull(sessions.Get("s"));
        Assert.IsFalse(manager.ResolveDurableSpan("s", [message]).AllResolved);
        Assert.IsTrue(manager.TryMarkMessageDispatched("s", "id"));
    }

    [TestMethod]
    public async Task WarmHydration_PreservesRenderedUserAndAppendsNewCanonicalMessage()
    {
        const string sessionId = "warm-prefix";
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, sessionId, messageCount: 2, charsPerMessage: 0);
        var manager = CreateManager(null, new TestMemoryDbContextFactory(options));
        var persisted = await manager.BuildContextFromDbAsync(sessionId, 8000, CancellationToken.None);
        var history = manager.GetOrCreateHistory(sessionId);
        var user = persisted[0] with { Content = "rendered envelope and fence" };
        Assert.IsNotNull(user.SourceContentHash);
        history.Add(new(ChatRole.System, "system"));
        history.Add(user);
        history.Add(persisted[1] with { ReasoningContent = "model-only reasoning" });
        db.Messages.Add(new MessageEntity
        {
            MessageId = "new-user", SessionId = sessionId, Sequence = 3,
            Role = "user", ContentType = "text", Content = "new canonical correction", CreatedAt = 999999,
        });
        await db.SaveChangesAsync();

        var outcome = await manager.TryHydrateStreamHistoryFromDbAsync(sessionId, history, 8000, CancellationToken.None);

        Assert.IsTrue(outcome.Succeeded);
        Assert.IsFalse(outcome.ReplacedHistory);
        Assert.AreEqual("warm_prefix_extended", outcome.Source);
        Assert.AreSame(user, history[1]);
        Assert.AreEqual("model-only reasoning", history[2].ReasoningContent);
        Assert.AreEqual("new canonical correction", history[^1].Content);
        Assert.AreEqual(4, history.Count);
    }

    [TestMethod]
    public void TrimHistory_Removes_Orphan_Tool_Messages_From_Context()
    {
        var manager = CreateManager();
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
        };

        for (var i = 0; i < 41; i++)
            history.Add(new ChatMessage(ChatRole.User, $"user-{i}"));

        history.Add(new ChatMessage(ChatRole.Tool, "orphan tool result", ToolCallId: "call-orphan"));

        manager.TrimHistory(history, maxTokenBudget: 8000);

        Assert.IsFalse(
            history.Any(m => m.Role == ChatRole.Tool),
            "Orphan tool messages must not be sent to OpenAI-compatible providers without a preceding assistant tool_call.");
    }

    [TestMethod]
    public async Task TrimHistoryAsync_AutoCompacts_When_ContextHealthRequiresIt()
    {
        var compaction = new FakeContextCompactionService(shouldAutoCompact: true);
        var manager = CreateManager(compaction);
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
            new(ChatRole.User, "user"),
            new(ChatRole.Assistant, "assistant"),
        };

        await manager.TrimHistoryAsync(
            "session-1",
            history,
            maxTokenBudget: 8000,
            preferDbContextWindow: false,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None);

        Assert.AreEqual(1, compaction.CompactCalls.Count);
        Assert.AreEqual("workspace-1", compaction.CompactCalls[0].WorkspaceId);
        Assert.AreEqual("session-1", compaction.CompactCalls[0].SessionId);
        Assert.AreEqual("agent-1", compaction.CompactCalls[0].AgentId);
        Assert.AreEqual(ContextCompactionMode.Auto, compaction.CompactCalls[0].Mode);
        Assert.AreEqual(ContextCompactionLevel.Full, compaction.CompactCalls[0].Level);
    }

    [TestMethod]
    public async Task TrimHistoryAsync_PassesAgentTemplateId_ToCompactionRequest()
    {
        var compaction = new FakeContextCompactionService(shouldAutoCompact: true);
        var manager = CreateManager(compaction);
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
            new(ChatRole.User, "user"),
            new(ChatRole.Assistant, "assistant"),
        };

        await manager.TrimHistoryAsync(
            "session-1",
            history,
            maxTokenBudget: 8000,
            preferDbContextWindow: false,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None,
            agentTemplateId: "template-1");

        Assert.AreEqual(1, compaction.CompactCalls.Count);
        Assert.AreEqual("template-1", compaction.CompactCalls[0].AgentTemplateId);
    }

    [TestMethod]
    public async Task TrimHistoryAsync_PassesPreCompactionFacts_ToCompactionRequest()
    {
        var compaction = new FakeContextCompactionService(shouldAutoCompact: true);
        var flush = new FakePreCompactionFlushService(
        [
            "项目路径：E:/github/AgentNetworkPlan/PuddingAgent",
            "用户偏好：每个原子任务 commit 后立即 push",
        ]);
        var manager = CreateManager(compaction, preCompactionFlushService: flush);
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
            new(ChatRole.User, "user"),
            new(ChatRole.Assistant, "assistant"),
        };

        await manager.TrimHistoryAsync(
            "session-1",
            history,
            maxTokenBudget: 8000,
            preferDbContextWindow: false,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None,
            agentTemplateId: "template-1");

        Assert.AreEqual(1, compaction.CompactCalls.Count);
        Assert.IsNotNull(compaction.CompactCalls[0].PreCompactionFacts);
        Assert.AreEqual(2, compaction.CompactCalls[0].PreCompactionFacts!.Count);
        StringAssert.Contains(compaction.CompactCalls[0].PreCompactionFacts![0], "项目路径");
        Assert.IsNotNull(flush.LastRequest);
        Assert.AreEqual("template-1", flush.LastRequest!.AgentTemplateId);
    }

    [TestMethod]
    public async Task TrimHistoryAsync_EmitsAutoCompactionEvents_BeforeAndAfterCompaction()
    {
        var emitter = new RecordingCompactionEventEmitter(yieldBeforeRecord: true);
        var compaction = new FakeContextCompactionService(shouldAutoCompact: true)
        {
            OnCompact = () => emitter.Events.Count,
        };
        var manager = CreateManager(compaction, compactionEventEmitter: emitter);
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
            new(ChatRole.User, "user"),
            new(ChatRole.Assistant, "assistant"),
        };

        await manager.TrimHistoryAsync(
            "session-1",
            history,
            maxTokenBudget: 8000,
            preferDbContextWindow: false,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None);

        Assert.AreEqual(0, compaction.EventCountAtCompact,
            "Only the compaction service may announce admitted work, not its caller.");
        CollectionAssert.AreEqual(
            new[]
            {
                SseEventTypes.ContextCompactionCompleted,
            },
            emitter.Events.Select(e => e.EventType).ToArray());
    }

    [TestMethod]
    public async Task TrimHistoryAsync_FailedCompaction_EmitsFailedEventWithCompactionId()
    {
        // 失败事件必须携带与 started 相同的 compactionId：
        // 否则前端无法把 failed 关联到已点亮的压缩 turn，孤儿 started 会永久冒充“运行中”。
        var compaction = new FakeContextCompactionService(shouldAutoCompact: true)
        {
            ThrowOnCompact = new InvalidOperationException("compact exploded"),
        };
        var emitter = new RecordingCompactionEventEmitter();
        var manager = CreateManager(compaction, compactionEventEmitter: emitter);
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
            new(ChatRole.User, "user"),
            new(ChatRole.Assistant, "assistant"),
        };

        await manager.TrimHistoryAsync(
            "session-1",
            history,
            maxTokenBudget: 8000,
            preferDbContextWindow: false,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None);

        // TryAutoCompactAsync 内部吞掉异常并发出 failed 终态，TrimHistoryAsync 本身不抛。
        CollectionAssert.AreEqual(
            new[]
            {
                SseEventTypes.ContextCompactionFailed,
            },
            emitter.Events.Select(e => e.EventType).ToArray());

        var failedPayload = System.Text.Json.JsonSerializer.SerializeToElement(
            emitter.Events.Single(e => e.EventType == SseEventTypes.ContextCompactionFailed).Payload);

        var startedId = compaction.CompactCalls.Single().CompactionId;
        Assert.IsFalse(string.IsNullOrWhiteSpace(startedId), "started event must carry a compactionId.");

        Assert.IsTrue(
            failedPayload.TryGetProperty("compactionId", out var failedIdElement),
            "failed event payload must contain compactionId so the frontend can close the running compaction turn.");
        StringAssert.Contains(failedPayload.GetRawText(), "compact exploded");
        Assert.AreEqual(
            startedId,
            failedIdElement.GetString(),
            "started/failed 必须携带同一 compactionId，前端才能按 id 清除运行态。");
    }

    [TestMethod]
    public async Task TrimHistoryAsync_RecordsAutoCompactionTelemetry()
    {
        var telemetry = new RecordingTelemetrySink();
        var compaction = new FakeContextCompactionService(shouldAutoCompact: true);
        var manager = CreateManager(compaction, telemetrySink: telemetry);
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
            new(ChatRole.User, "user"),
            new(ChatRole.Assistant, "assistant"),
        };

        await manager.TrimHistoryAsync(
            "session-1",
            history,
            maxTokenBudget: 8000,
            preferDbContextWindow: false,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None);

        Assert.IsTrue(telemetry.Metrics.Any(m =>
            m.Category == TelemetryMetricCategories.Context
            && m.Name == "context.auto_compaction.health"
            && m.Status == TelemetryMetricStatuses.Recorded
            && m.Trace.SessionId == "session-1"));
        Assert.IsTrue(telemetry.Metrics.Any(m =>
            m.Name == "context.auto_compaction"
            && m.Status == TelemetryMetricStatuses.Started));
        Assert.IsTrue(telemetry.Metrics.Any(m =>
            m.Name == "context.auto_compaction"
            && m.Status == TelemetryMetricStatuses.Succeeded
            && m.CountValue == 10));
    }

    [TestMethod]
    public async Task TrimHistoryAsync_DoesNotAutoCompact_When_ContextHealthDoesNotRequireIt()
    {
        var compaction = new FakeContextCompactionService(shouldAutoCompact: false);
        var manager = CreateManager(compaction);
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
            new(ChatRole.User, "user"),
        };

        await manager.TrimHistoryAsync(
            "session-1",
            history,
            maxTokenBudget: 8000,
            preferDbContextWindow: false,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None);

        Assert.AreEqual(0, compaction.CompactCalls.Count);
    }

    [TestMethod]
    public async Task TrimHistoryAsync_Uses_Runtime_Context_Budget_For_AutoCompaction_Health()
    {
        var compaction = new FakeContextCompactionService(
            usedTokens: 9000,
            defaultContextWindowTokens: 8192);
        var manager = CreateManager(compaction);
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
            new(ChatRole.User, "user"),
            new(ChatRole.Assistant, "assistant"),
        };

        await manager.TrimHistoryAsync(
            "session-1",
            history,
            maxTokenBudget: 128_000,
            preferDbContextWindow: false,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None);

        Assert.AreEqual(0, compaction.CompactCalls.Count,
            "Auto compaction must evaluate health with the runtime context budget, not the fixed 8192-token fallback.");
        Assert.AreEqual(128_000, compaction.LastContextWindowTokens);
    }

    [TestMethod]
    public async Task PostTurnThresholdUsesRegisteredWindowAndConfiguredRatio()
    {
        var compaction = new FakeContextCompactionService(usedTokens: 65_000, defaultContextWindowTokens: 100_000);
        var manager = CreateManager(compaction);
        await manager.TrimHistoryAsync("s", [new(ChatRole.User, "task")], 100_000, false, "ws", "agent",
            CancellationToken.None, isBackground: true, autoTriggerRatio: .65);
        Assert.AreEqual(1, compaction.CompactCalls.Count);
        Assert.IsTrue(compaction.CompactCalls[0].IsBackground);
        await manager.TrimHistoryAsync("s2", [new(ChatRole.User, "task")], 200_000, false, "ws", "agent",
            CancellationToken.None, isBackground: true, autoTriggerRatio: .65);
        Assert.AreEqual(1, compaction.CompactCalls.Count, "Larger registered window must raise the absolute trigger.");
    }

        [TestMethod]
    public async Task TrimHistoryAsync_ReturnsFalse_After_InjectingWorkSummaryPrompt()
    {
        // 应注入提示词并返回 false，等待 Agent 生成工作总结
        var compaction = new FakeContextCompactionService(shouldAutoCompact: true);
        var emitter = new RecordingCompactionEventEmitter();
        var notifier = new AgentCompactionNotifier(NullLogger<AgentCompactionNotifier>.Instance);
        var manager = CreateManager(compaction, compactionNotifier: notifier, compactionEventEmitter: emitter);
        var sessionId = "session-ws-1";
        var history = manager.GetOrCreateHistory(sessionId);
        history.Add(new ChatMessage(ChatRole.System, "system"));
        history.Add(new ChatMessage(ChatRole.User, "user"));
        history.Add(new ChatMessage(ChatRole.Assistant, "assistant"));

        await manager.TrimHistoryAsync(
            sessionId,
            history,
            maxTokenBudget: 8000,
            preferDbContextWindow: false,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None);

        // CompactAsync 不应该被调用（还在等待 Agent 生成工作总结）
        Assert.AreEqual(0, compaction.CompactCalls.Count,
            "After injecting work summary prompt, compaction should NOT proceed yet.");

        // 历史中应该有注入的系统提示词
        Assert.IsTrue(
            history.Any(m => m.Role == ChatRole.System && m.Content?.Contains("会话压缩即将触发") == true),
            "Work summary prompt should be injected into history.");
        Assert.AreEqual(0, emitter.Events.Count,
            "Waiting for an agent work summary must not emit a started event that has no matching completion.");
    }

    [TestMethod]
    public async Task TrimHistoryAsync_ProceedsWithoutSummary_After_MaxRetries()
    {
        // 模拟重试耗尽后强制压缩
        var compaction = new FakeContextCompactionService(shouldAutoCompact: true);
        var notifier = new AgentCompactionNotifier(NullLogger<AgentCompactionNotifier>.Instance);
        var options = new ContextCompactionOptions
        {
            MaxWorkSummaryRetries = 2,
            MaxWaitForWorkSummarySeconds = 999 // 用重试次数而非超时触发
        };
        var manager = CreateManager(compaction, compactionNotifier: notifier, compactionOptions: options);
        var sessionId = "session-ws-retry";
        var history = manager.GetOrCreateHistory(sessionId);
        history.Add(new ChatMessage(ChatRole.System, "system"));
        history.Add(new ChatMessage(ChatRole.User, "user"));
        history.Add(new ChatMessage(ChatRole.Assistant, "assistant"));

        // 第 1 次：注入提示词，return false
        await manager.TrimHistoryAsync(sessionId, history, 8000, false, "ws", "ag", CancellationToken.None);
        Assert.AreEqual(0, compaction.CompactCalls.Count, "Retry 1: should wait.");

        // 第 2 次：再次注入，return false
        await manager.TrimHistoryAsync(sessionId, history, 8000, false, "ws", "ag", CancellationToken.None);
        Assert.AreEqual(0, compaction.CompactCalls.Count, "Retry 2: should wait.");

        // 第 3 次：达到 maxRetries=2，强制执行压缩
        await manager.TrimHistoryAsync(sessionId, history, 8000, false, "ws", "ag", CancellationToken.None);
        Assert.AreEqual(1, compaction.CompactCalls.Count, "Retry 3: max retries reached, should compact.");
        Assert.IsNull(compaction.CompactCalls[0].AgentWorkSummary,
            "Compaction should proceed without work summary when retries exhausted.");
    }

    [TestMethod]
    public async Task TrimHistoryAsync_CompactsImmediately_WhenWorkSummaryFound()
    {
        // 历史中已包含工作总结，跳过注入直接压缩
        var compaction = new FakeContextCompactionService(shouldAutoCompact: true);
        var notifier = new AgentCompactionNotifier(NullLogger<AgentCompactionNotifier>.Instance);
        var manager = CreateManager(compaction, compactionNotifier: notifier);
        var sessionId = "session-ws-found";

        // 通过 manager 的内部历史，确保 ExtractAgentWorkSummaryFromHistory 能读到
        var history = manager.GetOrCreateHistory(sessionId);
        history.Add(new ChatMessage(ChatRole.System, "system"));
        history.Add(new ChatMessage(ChatRole.User, "user"));
        history.Add(new ChatMessage(ChatRole.Assistant, "assistant"));

        // 第 1 次：没有工作总结 → 注入提示词，return false
        await manager.TrimHistoryAsync(sessionId, history, 8000, false, "ws", "ag", CancellationToken.None);
        Assert.AreEqual(0, compaction.CompactCalls.Count);

        // 模拟 Agent 响应了工作总结（添加到 manager 的内部历史）
        history.Add(new ChatMessage(ChatRole.Assistant,
            "## 当前工作目标\n帮用户修 bug。\n## 已完成的工作\n修复了时序问题。\n## 关键信息记录\n路径：/src。\n## 未完成的工作\n无。\n## 下一步建议\n提交代码。"));

        // 第 2 次调用：提取到工作总结，立即压缩
        await manager.TrimHistoryAsync(sessionId, history, 8000, false, "ws", "ag", CancellationToken.None);

        Assert.AreEqual(1, compaction.CompactCalls.Count, "Should compact once work summary is found.");
        Assert.IsNotNull(compaction.CompactCalls[0].AgentWorkSummary,
            "AgentWorkSummary should be passed to CompactAsync.");
    }

    [TestMethod]
    public async Task TrimHistoryAsync_Hydrates_Compaction_Summary_After_AutoCompaction()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        const int messageCount = 24;
        await SeedMessagesAsync(db, "session-1", messageCount, charsPerMessage: 900);

        var dbFactory = new TestMemoryDbContextFactory(options);
        var usageSnapshots = new ContextUsageSnapshotStore();
        usageSnapshots.RecordProviderUsage(
            "session-1",
            new TokenUsageDto
            {
                PromptTokens = 2_200,
                CompletionTokens = 50,
                TotalTokens = 2_250,
                ContextWindowTokens = 2_500,
            });

        var compaction = new ContextCompactionService(
            new ConversationMemoryFactory(dbFactory),
            new FixedSummaryGenerator("## 当前工作状态\n自动压缩摘要已生成。"),
            NullLogger<ContextCompactionService>.Instance,
            contextUsageSnapshotStore: usageSnapshots);
        var manager = CreateManager(compaction, dbFactory);
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system prompt"),
        };
        for (var i = 1; i <= messageCount; i++)
            history.Add(new ChatMessage(i % 2 == 0 ? ChatRole.Assistant : ChatRole.User, $"message {i}"));

        await manager.TrimHistoryAsync(
            "session-1",
            history,
            maxTokenBudget: 2_500,
            preferDbContextWindow: false,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None);

        Assert.IsTrue(
            history.Any(m => m.Content?.Contains("自动压缩摘要已生成", StringComparison.Ordinal) == true),
            "Auto compaction must replace compacted in-memory history with the persisted compact summary.");
    }

    [TestMethod]
    public async Task BuildContextFromDbAsync_Maps_Agent_Role_To_Assistant()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-agent-role", messageCount: 2, charsPerMessage: 0);

        var manager = CreateManager(null, new TestMemoryDbContextFactory(options));

        var history = await manager.BuildContextFromDbAsync("session-agent-role");

        Assert.AreEqual(ChatRole.Assistant, history[1].Role,
            "Persisted agent transcript rows must be restored as assistant messages for LLM context.");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task BuildContextFromDbAsync_ImportsCanonicalTurnsBeforeColdHydration(bool currentHasTurnId)
    {
        const string sessionId = "cold1234-session";
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        db.Sessions.Add(new SessionEntity
        {
            SessionId = sessionId,
            WorkspaceId = "workspace-1",
            AgentId = "agent-1",
            Status = "active",
            CreatedAt = 1,
            LastActivityAt = 100,
            MessageCount = 2,
        });
        db.Messages.AddRange(
            new MessageEntity
            {
                MessageId = "chat-cold1234-100",
                SessionId = sessionId,
                Sequence = 1,
                Role = "user",
                ContentType = "text",
                Content = "旧指令：继续审查 Git 权限。",
                Source = "chat_transcript",
                CreatedAt = 100,
            },
            new MessageEntity
            {
                MessageId = "summary-stale",
                SessionId = sessionId,
                Sequence = 2,
                Role = "system",
                ContentType = ContextWindowConstants.CompactSummaryContentType,
                Content = "旧摘要：当前工作是 Git 权限审查。",
                Source = "context_compaction",
                CreatedAt = 101,
            });
        await db.SaveChangesAsync();

        var canonicalStore = new InMemoryCompactionChatMessageStore(
        [
            new ChatMessageRow
            {
                Id = 101,
                MessageId = "assistant-previous",
                TurnId = "turn-previous",
                SessionId = sessionId,
                WorkspaceId = "workspace-1",
                AgentInstanceId = "agent-1",
                Role = "agent",
                Content = string.Empty,
                ContentPartsJson = ContentPartsEnvelope.Encode(
                    [new LlmImagePart("artifact-canonical-history")]),
                CreatedAt = 200,
            },
            new ChatMessageRow
            {
                Id = 102,
                MessageId = "user-current",
                TurnId = currentHasTurnId ? "turn-current" : null,
                SessionId = sessionId,
                WorkspaceId = "workspace-1",
                AgentInstanceId = "agent-1",
                Role = "user",
                Content = "本轮前一条指令：先看任务看板，再推进全部任务。",
                CreatedAt = 201,
            },
            new ChatMessageRow
            {
                Id = 103,
                MessageId = "empty-projection-checkpoint",
                TurnId = "turn-empty",
                SessionId = sessionId,
                WorkspaceId = "workspace-1",
                AgentInstanceId = "agent-1",
                Role = "agent",
                Content = string.Empty,
                ContentPartsJson = null,
                CreatedAt = 202,
            },
        ]);
        var dbFactory = new TestMemoryDbContextFactory(options);
        var manager = CreateManager(
            compactionService: null,
            memoryDbFactory: dbFactory,
            canonicalMessageStore: canonicalStore);

        var history = new List<ChatMessage>();
        await manager.TryHydrateStreamHistoryFromDbAsync(
            sessionId,
            history,
            maxTokenBudget: 8_000,
            CancellationToken.None,
            currentMessageId: "user-current",
            currentTurnId: "turn-current");
        history.Add(new ChatMessage(ChatRole.User, "本轮前一条指令：先看任务看板，再推进全部任务。"));
        var latestUser = history.Last(message => message.Role == ChatRole.User);

        Assert.AreEqual("本轮前一条指令：先看任务看板，再推进全部任务。", latestUser.Content,
            "The accepted current instruction must be appended through the explicit current-turn path.");
        Assert.AreEqual(1, history.Count(message =>
            message.Role == ChatRole.User
            && message.Content == "本轮前一条指令：先看任务看板，再推进全部任务。"),
            "Cold hydration must mirror the current row durably without duplicating it in provider history.");
        Assert.IsTrue(history.Any(message =>
            message.ContentParts?.OfType<LlmImagePart>().Any(part =>
                part.ArtifactId == "artifact-canonical-history") == true),
            "Canonical typed-parts rows must survive cold hydration even when their text projection is empty.");
        CollectionAssert.AreEqual(new long[] { 100 }, canonicalStore.AfterIds.ToArray());

        var secondHydration = await manager.BuildContextFromDbAsync(
            sessionId,
            currentMessageId: "user-current",
            currentTurnId: "turn-current");
        Assert.IsFalse(secondHydration.Any(message =>
            message.Role == ChatRole.User
            && message.Content == "本轮前一条指令：先看任务看板，再推进全部任务。"),
            "The accepted current row must stay excluded from historical hydration on repeated reads.");
        CollectionAssert.AreEqual(new long[] { 100, 103 }, canonicalStore.AfterIds.ToArray(),
            "The durable high-water mark must advance past non-semantic rows instead of rescanning them on every hydration.");

        await using var assertDb = await dbFactory.CreateDbContextAsync();
        Assert.AreEqual(1, await assertDb.Messages.CountAsync(message =>
            message.MessageId == "chat-cold1234-101"));
        Assert.AreEqual(1, await assertDb.Messages.CountAsync(message =>
            message.MessageId == "chat-cold1234-102"));
        Assert.AreEqual((currentHasTurnId ? "turn-current" : "") + "\nuser-current", await assertDb.Messages
            .Where(message => message.MessageId == "chat-cold1234-102")
            .Select(message => message.Metadata)
            .SingleAsync());
        StringAssert.Contains((await assertDb.Sessions.SingleAsync()).Metadata!,
            "\"canonicalChatTranscriptHighWatermark\":103");
    }

    [TestMethod]
    public async Task TrimHistoryAsync_DoesNotReplaceCompletedLiveTurnWithPreProjectionDbSnapshot()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "live1234-session", messageCount: 4, charsPerMessage: 32);

        var manager = CreateManager(
            compactionService: null,
            memoryDbFactory: new TestMemoryDbContextFactory(options));
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
            new(ChatRole.User, "previous user"),
            new(ChatRole.Assistant, "previous assistant"),
            new(ChatRole.User, $"[CURRENT USER TURN input_sha256={new string('a', 64)}]current instruction[/CURRENT USER TURN input_sha256={new string('a', 64)}]"),
            new(ChatRole.Assistant, "live assistant result that is not projected yet"),
        };

        await manager.TrimHistoryAsync(
            "live1234-session",
            history,
            maxTokenBudget: 8_000,
            preferDbContextWindow: true,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None,
            currentMessageId: "user-current",
            currentTurnId: "turn-current");

        Assert.AreEqual("live assistant result that is not projected yet", history[^1].Content,
            "Post-loop trimming must not overwrite the completed in-memory turn with a DB snapshot taken before assistant projection.");
        Assert.IsTrue(history.Any(message => message.Content?.Contains("CURRENT USER TURN", StringComparison.Ordinal) == true));
    }

    [TestMethod]
    public async Task TrimHistoryAsync_AfterAutoCompaction_MergesPersistedSummaryWithLiveCurrentTurn()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "merge123-session", messageCount: 4, charsPerMessage: 32);

        var manager = CreateManager(
            new FakeContextCompactionService(shouldAutoCompact: true),
            new TestMemoryDbContextFactory(options));
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
            new(ChatRole.User, "older live user"),
            new(ChatRole.Assistant, "older live assistant"),
            new(ChatRole.User, $"[CURRENT USER TURN input_sha256={new string('b', 64)}]current instruction[/CURRENT USER TURN input_sha256={new string('b', 64)}]"),
            new(ChatRole.Assistant, "live assistant result"),
        };

        await manager.TrimHistoryAsync(
            "merge123-session",
            history,
            maxTokenBudget: 8_000,
            preferDbContextWindow: true,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None,
            currentMessageId: "user-current",
            currentTurnId: "turn-current");

        CollectionAssert.AreEqual(
            new[]
            {
                $"[CURRENT USER TURN input_sha256={new string('b', 64)}]current instruction[/CURRENT USER TURN input_sha256={new string('b', 64)}]",
                "live assistant result",
            },
            history.TakeLast(2).Select(message => message.Content).ToArray(),
            "A successful compaction DB refresh must retain the live current turn that Platform has not projected yet.");
    }

    [TestMethod]
    public async Task TrimHistoryAsync_AfterAutoCompaction_DoesNotPromoteUnfencedHistoricalUserToCurrentTurn()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "fence123-session", messageCount: 4, charsPerMessage: 32);

        var manager = CreateManager(
            new FakeContextCompactionService(shouldAutoCompact: true),
            new TestMemoryDbContextFactory(options));
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "system"),
            new(ChatRole.User, "historical user without a current-turn fence"),
            new(ChatRole.Assistant, "historical assistant tail"),
        };

        await manager.TrimHistoryAsync(
            "fence123-session",
            history,
            maxTokenBudget: 8_000,
            preferDbContextWindow: true,
            workspaceId: "workspace-1",
            agentId: "agent-1",
            CancellationToken.None,
            currentMessageId: "user-current",
            currentTurnId: "turn-current");

        Assert.IsFalse(history.Any(message =>
                message.Content == "historical user without a current-turn fence"
                || message.Content == "historical assistant tail"),
            "An incomplete live projection must fail closed instead of relabeling the last historical user as the accepted current turn.");
    }

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_FailsClosedWhenCanonicalSyncFails()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "fail1234-session", messageCount: 4, charsPerMessage: 32);

        var manager = CreateManager(
            compactionService: null,
            memoryDbFactory: new TestMemoryDbContextFactory(options),
            canonicalMessageStore: new ThrowingCompactionChatMessageStore());
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "newer in-memory instruction"),
            new(ChatRole.Assistant, "newer in-memory answer"),
        };

        await manager.TryHydrateStreamHistoryFromDbAsync(
            "fail1234-session",
            history,
            maxTokenBudget: 8_000,
            CancellationToken.None,
            currentMessageId: "user-current",
            currentTurnId: "turn-current");

        CollectionAssert.AreEqual(
            new[] { "newer in-memory instruction", "newer in-memory answer" },
            history.Select(message => message.Content).ToArray(),
            "A canonical sync failure must never replace live history with a known-stale memory DB snapshot.");
    }

    [TestMethod]
    public async Task BuildContextFromDbAsync_DoesNotHydrate_ThinkingJson_As_ReasoningContent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-thinking-json", messageCount: 2, charsPerMessage: 0);

        var assistantRow = await db.Messages.SingleAsync(m => m.MessageId == "msg-2");
        assistantRow.ThinkingJson = """[{"text":"stale hidden reasoning from an older task"}]""";
        await db.SaveChangesAsync();

        var manager = CreateManager(null, new TestMemoryDbContextFactory(options));

        var history = await manager.BuildContextFromDbAsync("session-thinking-json");

        Assert.IsNull(history[1].ReasoningContent,
            "Persisted ThinkingJson is UI/diagnostic data and must not re-enter later LLM prompts as reasoning_content.");
    }

    [TestMethod]
    public async Task BuildContextFromJsonlAsync_DoesNotHydrate_ThinkingJson_As_ReasoningContent()
    {
        var jsonlRoot = CreateTempJsonlRoot();
        try
        {
            var writer = new JsonlSessionWriter(jsonlRoot);
            // thinking 事件帧：Content 为空 → IsJsonlMessageEntry 过滤，不进入 chat history。
            writer.WriteEventLine(
                "session-jsonl-thinking",
                "thinking",
                """{"delta":"The","messageId":"jsonl-a2"}""",
                sequenceNum: 1,
                "2026-08-19T00:00:00Z");
            writer.Enqueue("session-jsonl-thinking", new JsonlEntry
            {
                Type = "user",
                MessageId = "jsonl-u1",
                SessionId = "session-jsonl-thinking",
                Role = "user",
                ContentType = "text",
                Content = "继续优化缓存命中率",
                BranchType = "MAIN",
                CreatedAt = 10,
            });
            writer.Enqueue("session-jsonl-thinking", new JsonlEntry
            {
                Type = "assistant",
                MessageId = "jsonl-a1",
                SessionId = "session-jsonl-thinking",
                Role = "assistant",
                ContentType = "text",
                Content = "好的，我来处理。",
                ThinkingJson = """[{"text":"stale hidden reasoning from an older task"}]""",
                BranchType = "MAIN",
                CreatedAt = 11,
            });

            var manager = CreateManager(null, jsonlReader: new JsonlSessionReader(jsonlRoot));

            var history = await manager.BuildContextFromJsonlAsync(
                "session-jsonl-thinking",
                maxTokenBudget: 8000,
                CancellationToken.None);

            var assistant = history.Single(m => m.Content == "好的，我来处理。");
            Assert.IsNull(assistant.ReasoningContent,
                "JSONL 冷启动路径的 ThinkingJson 是 UI/diagnostic 数据，不得作为 reasoning_content 回灌 LLM 提示词。");
            Assert.IsFalse(
                history.Any(m => m.Content?.Contains("stale hidden reasoning", StringComparison.Ordinal) == true),
                "thinking 事件帧与 ThinkingJson 内容都不得进入 chat history。");
        }
        finally
        {
            Directory.Delete(jsonlRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task BuildContextFromDbAsync_Filters_RuntimeFuse_AssistantMessages()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Sessions.Add(new SessionEntity
        {
            SessionId = "session-fuse-history",
            WorkspaceId = "workspace-1",
            AgentId = "agent-1",
            Status = "Active",
            CreatedAt = 1,
            LastActivityAt = 1,
        });
        db.Messages.AddRange(
            new MessageEntity
            {
                MessageId = "msg-1",
                SessionId = "session-fuse-history",
                Sequence = 1,
                Role = "user",
                ContentType = "text",
                Content = "开始提交",
                CreatedAt = 1,
            },
            new MessageEntity
            {
                MessageId = "msg-2",
                SessionId = "session-fuse-history",
                Sequence = 2,
                Role = "assistant",
                ContentType = "text",
                Content = "Session fuse triggered. Session: session-fuse-history State: Faulted Errors in window: 5 Action: stopped agent output, blocked further tool calls. Recovery: Send /resume to clear error counters and continue this session.",
                CreatedAt = 2,
            },
            new MessageEntity
            {
                MessageId = "msg-3",
                SessionId = "session-fuse-history",
                Sequence = 3,
                Role = "assistant",
                ContentType = "text",
                Content = "后续正常回复",
                CreatedAt = 3,
            });
        await db.SaveChangesAsync();

        var manager = CreateManager(null, new TestMemoryDbContextFactory(options));

        var history = await manager.BuildContextFromDbAsync("session-fuse-history");

                Assert.IsFalse(history.Any(m => m.Content?.StartsWith("Session fuse triggered.", StringComparison.Ordinal) == true),
            "Runtime fuse/control messages are UI diagnostics and must not be sent back to the LLM as assistant history.");
        Assert.IsTrue(history.Any(m => m.Content == "后续正常回复"));
    }

    [TestMethod]
    public async Task BuildContextFromDbAsync_TierFill_KeepsNewestTurns_WhenBudgetIsTight()
    {
        // 3 轮（user+agent），每条约 300 字符 ≈ 100 tokens；预算 100 只够 T0 + 保底部分 T1。
        // Tier 化填充应保留最新轮（T0：user3/agent3）、裁掉最旧轮（user1/agent1）——
        // 与旧逻辑「从旧到新累加、超预算丢弃最新」方向相反。
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedTieredMessagesAsync(db, "session-tier-tight", [
            ("user", "user1:" + new string('x', 294)),
            ("agent", "agent1:" + new string('x', 294)),
            ("user", "user2:" + new string('x', 294)),
            ("agent", "agent2:" + new string('x', 294)),
            ("user", "user3:" + new string('x', 294)),
            ("agent", "agent3:" + new string('x', 294)),
        ]);

        var manager = CreateManager(null, new TestMemoryDbContextFactory(options));
        var history = await manager.BuildContextFromDbAsync("session-tier-tight", maxTokenBudget: 100);

        Assert.AreEqual(3, history.Count, "T0 两条 + T1 保底一条");
        Assert.IsTrue(history.Any(m => m.Content?.StartsWith("user3:", StringComparison.Ordinal) == true), "最新轮 user3 必须保留");
        Assert.IsTrue(history.Any(m => m.Content?.StartsWith("agent3:", StringComparison.Ordinal) == true), "最新轮 agent3 必须保留");
        Assert.IsFalse(history.Any(m => m.Content?.StartsWith("user1:", StringComparison.Ordinal) == true), "最旧轮 user1 必须被裁");
        Assert.IsFalse(history.Any(m => m.Content?.StartsWith("agent1:", StringComparison.Ordinal) == true), "最旧轮 agent1 必须被裁");

        // 输出仍按 Sequence 升序（旧→新），而非按 tier 分组排列。
        StringAssert.StartsWith(history[0].Content, "agent2:");
        StringAssert.StartsWith(history[1].Content, "user3:");
        StringAssert.StartsWith(history[2].Content, "agent3:");
    }

    [TestMethod]
    public async Task BuildContextFromDbAsync_TierFill_PreservesSequenceOrder_WhenWithinBudget()
    {
        // 预算充足时，新逻辑输出与旧逻辑一致的「按 Sequence 升序」全量消息。
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedTieredMessagesAsync(db, "session-tier-order", [
            ("user", "user1:" + new string('x', 27)),
            ("agent", "agent1:" + new string('x', 27)),
            ("user", "user2:" + new string('x', 27)),
            ("agent", "agent2:" + new string('x', 27)),
            ("user", "user3:" + new string('x', 27)),
            ("agent", "agent3:" + new string('x', 27)),
        ]);

        var manager = CreateManager(null, new TestMemoryDbContextFactory(options));
        var history = await manager.BuildContextFromDbAsync("session-tier-order", maxTokenBudget: 1_000_000);

        Assert.AreEqual(6, history.Count);
        var expected = new[] { "user1:", "agent1:", "user2:", "agent2:", "user3:", "agent3:" };
        for (var i = 0; i < expected.Length; i++)
            StringAssert.StartsWith(history[i].Content, expected[i]);
    }

    [TestMethod]
    public async Task BuildContextFromDbAsync_TierFill_KeepsLargeLatestTurn_OverSmallColdTurns()
    {
        // 最近轮（T0）消息巨大（≈300 tokens/条），更冷轮消息很小（≈10 tokens/条）。
        // 预算 645：T0（≈602）+ T1 全部（≈40）刚好容纳；T2（最冷轮）即使消息小也被裁。
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedTieredMessagesAsync(db, "session-tier-large-latest", [
            ("user", "turn0-user:" + new string('x', 21)),
            ("agent", "turn0-agent:" + new string('x', 21)),
            ("user", "turn1-user:" + new string('x', 21)),
            ("agent", "turn1-agent:" + new string('x', 21)),
            ("user", "turn2-user:" + new string('x', 21)),
            ("agent", "turn2-agent:" + new string('x', 21)),
            ("user", "turn3-user:" + new string('x', 894)),
            ("agent", "turn3-agent:" + new string('x', 893)),
        ]);

        var manager = CreateManager(null, new TestMemoryDbContextFactory(options));
        var history = await manager.BuildContextFromDbAsync("session-tier-large-latest", maxTokenBudget: 645);

        Assert.IsTrue(history.Any(m => m.Content?.StartsWith("turn3-user:", StringComparison.Ordinal) == true), "T0 大消息 turn3-user 必须全保真");
        Assert.IsTrue(history.Any(m => m.Content?.StartsWith("turn3-agent:", StringComparison.Ordinal) == true), "T0 大消息 turn3-agent 必须全保真");
        Assert.IsFalse(history.Any(m => m.Content?.StartsWith("turn0-", StringComparison.Ordinal) == true), "最冷轮 turn0 必须被裁");
    }

    [TestMethod]
    public void TrimHistory_TierFill_CutsColdestTurns_First()
    {
        var manager = CreateManager();
        var history = new List<ChatMessage> { new(ChatRole.System, "system") };
        for (var turn = 0; turn < 5; turn++)
        {
            history.Add(new ChatMessage(ChatRole.User, $"turn{turn}-user"));
            for (var j = 0; j < 9; j++)
                history.Add(new ChatMessage(ChatRole.Assistant, $"turn{turn}-a{j}"));
        }

        // maxTokenBudget=100_000 → maxMessages=40；51 条 > 41，触发 Tier 化裁剪 10 条。
        manager.TrimHistory(history, maxTokenBudget: 100_000);

        Assert.AreEqual(41, history.Count, "system + 40 条非 system");
        Assert.AreEqual(ChatRole.System, history[0].Role, "system 消息必须保留在首位");
        Assert.IsFalse(history.Any(m => m.Content?.StartsWith("turn0-", StringComparison.Ordinal) == true), "最冷轮 turn0 必须先被裁");
        Assert.IsTrue(history.Any(m => m.Content == "turn4-user"), "最近轮 turn4 必须保留");
        Assert.IsTrue(history.Any(m => m.Content == "turn4-a8"), "最近轮最后一条必须保留");
    }

    [TestMethod]
    public void TrimHistory_TierFill_KeepsRecentTurns_WhenHistoryIsLarge()
    {
        var manager = CreateManager();
        var history = new List<ChatMessage> { new(ChatRole.System, "system") };
        // 10 轮 × 8 条 = 80 条非 system；maxMessages=40 → 裁 40 条，仅保留最近 5 轮（T0+T1）。
        for (var turn = 0; turn < 10; turn++)
        {
            history.Add(new ChatMessage(ChatRole.User, $"turn{turn}-user"));
            for (var j = 0; j < 7; j++)
                history.Add(new ChatMessage(ChatRole.Assistant, $"turn{turn}-a{j}"));
        }

        manager.TrimHistory(history, maxTokenBudget: 100_000);

        Assert.AreEqual(41, history.Count);
        Assert.IsFalse(history.Any(m => m.Content?.StartsWith("turn0-", StringComparison.Ordinal) == true), "最早的轮必须被裁");
        Assert.IsFalse(history.Any(m => m.Content?.StartsWith("turn1-", StringComparison.Ordinal) == true));
        Assert.IsFalse(history.Any(m => m.Content?.StartsWith("turn2-", StringComparison.Ordinal) == true));
        Assert.IsFalse(history.Any(m => m.Content?.StartsWith("turn3-", StringComparison.Ordinal) == true));
        Assert.IsFalse(history.Any(m => m.Content?.StartsWith("turn4-", StringComparison.Ordinal) == true));
        Assert.IsTrue(history.Any(m => m.Content == "turn5-user"), "保底后的最近轮必须保留");
        Assert.IsTrue(history.Any(m => m.Content == "turn9-a6"), "最后一条必须保留");
    }

    [TestMethod]
    public void ExtractQueryHits_NullOrWhitespace_ReturnsEmpty()
    {
        Assert.AreEqual(0, ContextWindowManager.ExtractQueryHits(null).Count);
        Assert.AreEqual(0, ContextWindowManager.ExtractQueryHits(string.Empty).Count);
        Assert.AreEqual(0, ContextWindowManager.ExtractQueryHits("   ").Count);
    }

    [TestMethod]
    public void ExtractQueryHits_FiltersNumericAndSymbolTokens_KeepsMeaningfulOnes()
    {
        var hits = ContextWindowManager.ExtractQueryHits("Token 优化 缓存 命中率 123 !!!");

        // "123"（纯数字）与 "!!!"（纯符号）无检索语义 → 过滤；其余小写保留。
        CollectionAssert.AreEquivalent(new[] { "token", "优化", "缓存", "命中率" }, hits.ToList());
    }

    [TestMethod]
    public void ExtractQueryHits_NoValidToken_FallsBackToWholeQuery()
    {
        var numeric = ContextWindowManager.ExtractQueryHits("12345");
        CollectionAssert.AreEqual(new[] { "12345" }, numeric.ToList());

        var symbols = ContextWindowManager.ExtractQueryHits("!!!??");
        CollectionAssert.AreEqual(new[] { "!!!??" }, symbols.ToList());
    }

    [TestMethod]
    public void ExtractQueryHits_DeduplicatesTokens_IgnoreCase()
    {
        var hits = ContextWindowManager.ExtractQueryHits("Token token TOKEN 优化");

        CollectionAssert.AreEquivalent(new[] { "token", "优化" }, hits.ToList());
    }

    [TestMethod]
    public void TrimHistory_QueryHit_PromotesMatchedOldTurn_OverUnmatched()
    {
        var manager = CreateManager();
        var history = new List<ChatMessage> { new(ChatRole.System, "system") };
        history.AddRange(CreateTenTurnHistory(hitTurn0: true));

        // 80 条非 system；maxMessages=40 → 裁 40 条。
        // turn0 整轮正文都含 "缓存命中率" → query 命中后整轮晋升 T1，免于 T2 裁剪。
        manager.TrimHistory(history, maxTokenBudget: 100_000, query: "缓存命中率 优化");

        Assert.AreEqual(41, history.Count);
        Assert.IsTrue(history.Any(m => m.Content?.StartsWith("turn0-", StringComparison.Ordinal) == true),
            "query 命中的旧轮必须晋升保留");
    }

    [TestMethod]
    public void TrimHistory_QueryNull_BehavesLikeBefore_AndCutsColdestTurn()
    {
        var manager = CreateManager();
        var history = new List<ChatMessage> { new(ChatRole.System, "system") };
        history.AddRange(CreateTenTurnHistory(hitTurn0: true));

        // query 默认 null（旧调用方式）：命中判定关闭，turn0 照常被裁 → 与改造前一致。
        manager.TrimHistory(history, maxTokenBudget: 100_000);

        Assert.AreEqual(41, history.Count);
        Assert.IsFalse(history.Any(m => m.Content?.StartsWith("turn0-", StringComparison.Ordinal) == true),
            "query=null 时旧轮照常被裁（回归）");
        Assert.IsTrue(history.Any(m => m.Content == "turn6-user"), "保底后的最近轮必须保留");
    }

    [TestMethod]
    public async Task BuildContextFromDbAsync_QueryHit_PromotesColdTurn_WhenBudgetIsTight()
    {
        // 5 轮（user+agent），每条约 100~101 tokens；预算 704：
        // T0(turn4)=201 + T1(turn2/turn3)=402 → 603，T2 内只够 1 条（Sequence 降序 → turn1-agent）。
        // 无 query：turn0（T2 最冷）全裁，turn1-agent（Sequence 较新）抢到 T2 名额。
        // query 命中 turn0-user → 晋升进 T1（T0+T1=703 ≤ 704）→ turn0-user 保留，turn1 全裁；turn0-agent 未命中仍被裁。
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedTieredMessagesAsync(db, "session-query-hit", [
            ("user", "turn0-user 缓存命中率 " + new string('x', 285)),
            ("agent", "turn0-agent " + new string('x', 291)),
            ("user", "turn1-user " + new string('x', 291)),
            ("agent", "turn1-agent " + new string('x', 291)),
            ("user", "turn2-user " + new string('x', 291)),
            ("agent", "turn2-agent " + new string('x', 291)),
            ("user", "turn3-user " + new string('x', 291)),
            ("agent", "turn3-agent " + new string('x', 291)),
            ("user", "turn4-user " + new string('x', 291)),
            ("agent", "turn4-agent " + new string('x', 291)),
        ]);

        var manager = CreateManager(null, new TestMemoryDbContextFactory(options));

        // 1) 无 query：turn0（最冷 T2）被裁，turn1-agent（Sequence 较新）抢到 T2 名额
        var baseline = await manager.BuildContextFromDbAsync("session-query-hit", maxTokenBudget: 704);
        Assert.IsFalse(baseline.Any(m => m.Content?.StartsWith("turn0-", StringComparison.Ordinal) == true),
            "无 query 时 turn0 必须被裁");
        Assert.IsTrue(baseline.Any(m => m.Content?.StartsWith("turn1-agent", StringComparison.Ordinal) == true),
            "无 query 时 turn1-agent 抢到 T2 名额");

        // 2) query 命中 turn0-user → 晋升 T1，turn0-user 保留；turn1 未命中且预算紧张 → 全裁
        var promoted = await manager.BuildContextFromDbAsync("session-query-hit", maxTokenBudget: 704, query: "缓存命中率 提升");
        Assert.IsTrue(promoted.Any(m => m.Content?.StartsWith("turn0-user", StringComparison.Ordinal) == true),
            "query 命中后 turn0-user 必须晋升保留");
        Assert.IsFalse(promoted.Any(m => m.Content?.StartsWith("turn1-", StringComparison.Ordinal) == true),
            "query 未命中的 turn1 在预算紧张时必须被裁");
        Assert.IsFalse(promoted.Any(m => m.Content?.StartsWith("turn0-agent", StringComparison.Ordinal) == true),
            "turn0-agent 未命中不得晋升，预算紧张时仍被裁");
    }

    /// <summary>
    /// 构造 10 轮 × 8 条（user + 7 assistant）历史；hitTurn0=true 时 turn0 整轮正文含 "缓存命中率"。
    /// </summary>
    private static List<ChatMessage> CreateTenTurnHistory(bool hitTurn0)
    {
        var history = new List<ChatMessage>();
        if (hitTurn0)
        {
            history.Add(new ChatMessage(ChatRole.User, "turn0-user 缓存命中率"));
            for (var j = 0; j < 7; j++)
                history.Add(new ChatMessage(ChatRole.Assistant, $"turn0-缓存命中率-a{j}"));
        }
        else
        {
            history.Add(new ChatMessage(ChatRole.User, "turn0-user"));
            for (var j = 0; j < 7; j++)
                history.Add(new ChatMessage(ChatRole.Assistant, $"turn0-a{j}"));
        }

        for (var turn = 1; turn < 10; turn++)
        {
            history.Add(new ChatMessage(ChatRole.User, $"turn{turn}-user"));
            for (var j = 0; j < 7; j++)
                history.Add(new ChatMessage(ChatRole.Assistant, $"turn{turn}-a{j}"));
        }

        return history;
    }


    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_Keeps_InMemoryHistory_When_PersistedContextIsShorter()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-short-db", messageCount: 2, charsPerMessage: 0);

        var manager = CreateManager(null, new TestMemoryDbContextFactory(options));
        var history = manager.GetOrCreateHistory("session-short-db");
        history.Add(new ChatMessage(ChatRole.System, "system"));
        history.Add(new ChatMessage(ChatRole.User, "memory-user-1"));
        history.Add(new ChatMessage(ChatRole.Assistant, "memory-assistant-1"));
        history.Add(new ChatMessage(ChatRole.User, "memory-user-2"));
        history.Add(new ChatMessage(ChatRole.Assistant, "memory-assistant-2"));

        await manager.TryHydrateStreamHistoryFromDbAsync(
            "session-short-db",
            history,
            maxTokenBudget: 8000,
            CancellationToken.None);

        Assert.IsTrue(history.Any(m => m.Content == "memory-assistant-2"),
            "Streaming hydration must not overwrite a richer in-memory session with a shorter persisted snapshot.");
    }

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_RepairsIncompleteInMemoryToolRound_BeforeKeepingRicherHistory()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-corrupt-memory", messageCount: 2, charsPerMessage: 0);

        var manager = CreateManager(null, new TestMemoryDbContextFactory(options));
        var history = manager.GetOrCreateHistory("session-corrupt-memory");
        history.Add(new ChatMessage(ChatRole.System, "system"));
        history.Add(new ChatMessage(ChatRole.User, "memory-user-1"));
        history.Add(new ChatMessage(ChatRole.Assistant, "memory-assistant-1"));
        history.Add(new ChatMessage(ChatRole.User, "memory-user-2"));
        history.Add(new ChatMessage(
            ChatRole.Assistant,
            null,
            ToolCalls:
            [
                new ToolCall("call-1", "first", "{}"),
                new ToolCall("call-2", "second", "{}"),
            ]));
        history.Add(new ChatMessage(ChatRole.Tool, "partial", ToolCallId: "call-1"));

        await manager.TryHydrateStreamHistoryFromDbAsync(
            "session-corrupt-memory",
            history,
            maxTokenBudget: 8000,
            CancellationToken.None);

        Assert.IsTrue(history.Any(message => message.Content == "memory-user-2"));
        Assert.IsFalse(history.Any(message => message.Role == ChatRole.Tool));
        Assert.IsFalse(history.Any(message => message.ToolCalls is { Count: > 0 }));
    }

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_UsesJsonl_When_DbSnapshotIsStale()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-jsonl-fresh", messageCount: 2, charsPerMessage: 0);

        var jsonlRoot = CreateTempJsonlRoot();
        try
        {
            var writer = new JsonlSessionWriter(jsonlRoot);
            writer.WriteEventLine("session-jsonl-fresh", "delta", """{"delta":"event frames are not chat history"}""", 1, "2026-06-27T00:00:00Z");
            writer.Enqueue("session-jsonl-fresh", new JsonlEntry
            {
                Type = "user",
                MessageId = "jsonl-user-1",
                SessionId = "session-jsonl-fresh",
                Role = "user",
                ContentType = "text",
                Content = "fresh token_alpha=red-tea-17",
                BranchType = "MAIN",
                CreatedAt = 10,
            });
            writer.Enqueue("session-jsonl-fresh", new JsonlEntry
            {
                Type = "assistant",
                MessageId = "jsonl-assistant-1",
                SessionId = "session-jsonl-fresh",
                Role = "assistant",
                ContentType = "text",
                Content = "alpha=red-tea-17",
                BranchType = "MAIN",
                CreatedAt = 11,
            });

            var manager = CreateManager(
                null,
                new TestMemoryDbContextFactory(options),
                jsonlReader: new JsonlSessionReader(jsonlRoot));
            var history = manager.GetOrCreateHistory("session-jsonl-fresh");

            await manager.TryHydrateStreamHistoryFromDbAsync(
                "session-jsonl-fresh",
                history,
                maxTokenBudget: 8000,
                CancellationToken.None);

            Assert.IsTrue(history.Any(m => m.Content == "fresh token_alpha=red-tea-17"),
                "Fresh JSONL chat messages must win over a stale memory DB snapshot.");
            Assert.IsFalse(history.Any(m => m.Content?.Contains("event frames are not chat history", StringComparison.Ordinal) == true),
                "Session event frames written to the JSONL file must not be treated as LLM chat history.");
        }
        finally
        {
            Directory.Delete(jsonlRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_KeepsDb_When_DbSnapshotIsNewerThanJsonl()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-db-fresh", messageCount: 2, charsPerMessage: 0);
        db.Messages.Add(new MessageEntity
        {
            MessageId = "summary-newer",
            SessionId = "session-db-fresh",
            Sequence = 3,
            Role = "assistant",
            ContentType = "compact_summary",
            Content = "fresh compact summary",
            CreatedAt = 20,
        });
        await db.SaveChangesAsync();

        var jsonlRoot = CreateTempJsonlRoot();
        try
        {
            var writer = new JsonlSessionWriter(jsonlRoot);
            writer.Enqueue("session-db-fresh", new JsonlEntry
            {
                Type = "user",
                MessageId = "jsonl-old-user",
                SessionId = "session-db-fresh",
                Role = "user",
                ContentType = "text",
                Content = "older raw jsonl message",
                BranchType = "MAIN",
                CreatedAt = 10,
            });

            var manager = CreateManager(
                null,
                new TestMemoryDbContextFactory(options),
                jsonlReader: new JsonlSessionReader(jsonlRoot));
            var history = manager.GetOrCreateHistory("session-db-fresh");

            await manager.TryHydrateStreamHistoryFromDbAsync(
                "session-db-fresh",
                history,
                maxTokenBudget: 8000,
                CancellationToken.None);

            Assert.IsTrue(history.Any(m => m.Content == "fresh compact summary"),
                "A newer DB compact summary must keep precedence over older raw JSONL history (summary CreatedAt drives DB snapshot freshness).");
            Assert.IsFalse(history.Any(m => m.Content == "older raw jsonl message"));
            Assert.IsTrue(history.Single(m => m.Content == "fresh compact summary").IsContextSummary);
        }
        finally
        {
            Directory.Delete(jsonlRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_RespectsMaxHydrationTokenBudget()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var jsonlRoot = CreateTempJsonlRoot();
        try
        {
            // 6 条 × 30000 字符 ≈ 60000 估算 token（1 token ≈ 3 字符），
            // 远超 MaxHydrationTokenBudget=2000；重水合必须只保留最近少量原文。
            var writer = new JsonlSessionWriter(jsonlRoot);
            for (var i = 1; i <= 6; i++)
            {
                writer.Enqueue("session-budget", new JsonlEntry
                {
                    Type = "user",
                    MessageId = $"jsonl-{i}",
                    SessionId = "session-budget",
                    Role = "user",
                    ContentType = "text",
                    Content = $"budget message {i} " + new string('x', 30_000),
                    BranchType = "MAIN",
                    CreatedAt = i,
                });
            }

            var manager = CreateManager(
                null,
                new TestMemoryDbContextFactory(options),
                jsonlReader: new JsonlSessionReader(jsonlRoot),
                compactionOptions: new ContextCompactionOptions { MaxHydrationTokenBudget = 2000 });
            var history = manager.GetOrCreateHistory("session-budget");

            await manager.TryHydrateStreamHistoryFromDbAsync(
                "session-budget",
                history,
                maxTokenBudget: 1_000_000,
                CancellationToken.None);

            var estimatedTokens = history.Sum(m => Math.Max(1, (m.Content ?? string.Empty).Length / 3));
            Assert.IsTrue(
                estimatedTokens <= 2000 + 3 * 30_000 / 3,
                $"Hydration must respect MaxHydrationTokenBudget modulo the MinMessagesBeforeTokenBreak protective window (estimated={estimatedTokens}).");
            Assert.IsTrue(history.Count <= 3,
                "Budget-constrained hydration should retain only the most recent messages.");
            Assert.IsTrue(history.Any(m => m.Content?.Contains("budget message 6", StringComparison.Ordinal) == true),
                "The newest message must always survive budget eviction.");
        }
        finally
        {
            Directory.Delete(jsonlRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_ZeroHydrationBudget_DisablesCap()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var jsonlRoot = CreateTempJsonlRoot();
        try
        {
            var writer = new JsonlSessionWriter(jsonlRoot);
            for (var i = 1; i <= 6; i++)
            {
                writer.Enqueue("session-nocap", new JsonlEntry
                {
                    Type = "user",
                    MessageId = $"jsonl-{i}",
                    SessionId = "session-nocap",
                    Role = "user",
                    ContentType = "text",
                    Content = $"nocap message {i} " + new string('x', 30_000),
                    BranchType = "MAIN",
                    CreatedAt = i,
                });
            }

            var manager = CreateManager(
                null,
                new TestMemoryDbContextFactory(options),
                jsonlReader: new JsonlSessionReader(jsonlRoot),
                compactionOptions: new ContextCompactionOptions { MaxHydrationTokenBudget = 0 });
            var history = manager.GetOrCreateHistory("session-nocap");

            await manager.TryHydrateStreamHistoryFromDbAsync(
                "session-nocap",
                history,
                maxTokenBudget: 1_000_000,
                CancellationToken.None);

            Assert.AreEqual(6, history.Count,
                "MaxHydrationTokenBudget=0 must disable the cap (legacy full-window replay).");
        }
        finally
        {
            Directory.Delete(jsonlRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_AppendsSummaryChain_AfterRawOnJsonlWin()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-merge", messageCount: 2, charsPerMessage: 0);

        // 活动摘要链：两条 compact_summary（模拟两代），其中旧代已被新一代标记 CompactedBy。
        db.Messages.Add(new MessageEntity
        {
            MessageId = "summary-gen1",
            SessionId = "session-merge",
            Sequence = 90,
            Role = "system",
            ContentType = "compact_summary",
            Content = "generation one summary",
            CreatedAt = 15,
            CompactedBy = "summary-gen2",
        });
        db.Messages.Add(new MessageEntity
        {
            MessageId = "summary-gen2",
            SessionId = "session-merge",
            Sequence = 91,
            Role = "system",
            ContentType = "compact_summary",
            Content = "generation two summary",
            CreatedAt = 16,
        });
        await db.SaveChangesAsync();

        var jsonlRoot = CreateTempJsonlRoot();
        try
        {
            var writer = new JsonlSessionWriter(jsonlRoot);
            writer.Enqueue("session-merge", new JsonlEntry
            {
                Type = "user",
                MessageId = "jsonl-newest",
                SessionId = "session-merge",
                Role = "user",
                ContentType = "text",
                Content = "newest raw message",
                BranchType = "MAIN",
                CreatedAt = 20,
            });

            var manager = CreateManager(
                null,
                new TestMemoryDbContextFactory(options),
                jsonlReader: new JsonlSessionReader(jsonlRoot));
            var history = manager.GetOrCreateHistory("session-merge");

            await manager.TryHydrateStreamHistoryFromDbAsync(
                "session-merge",
                history,
                maxTokenBudget: 8000,
                CancellationToken.None);

            Assert.IsTrue(history.Any(m => m.Content == "newest raw message"),
                "Newest JSONL raw message must hydrate.");
            Assert.IsTrue(history.Any(m => m.Content == "generation two summary"),
                "Active (latest) compact summary must be appended on JSONL win.");
            Assert.IsFalse(history.Any(m => m.Content == "generation one summary"),
                "Summaries already covered by a newer generation must not be appended.");
            var summaryIndex = history.FindIndex(m => m.Content == "generation two summary");
            Assert.IsTrue(history[summaryIndex].IsContextSummary);
            Assert.AreEqual(ChatRole.Assistant, history[summaryIndex].Role);
            var rawIndex = history.FindIndex(m => m.Content == "newest raw message");
            Assert.IsTrue(summaryIndex > rawIndex,
                "Summary chain appends after raw messages (Sequence-order compatible).");
        }
        finally
        {
            Directory.Delete(jsonlRoot, recursive: true);
        }
    }


    [TestMethod]
    public void TryMarkMessageDispatched_FirstCall_ReturnsTrue()
    {
        var manager = CreateManager();
        var result = manager.TryMarkMessageDispatched("session-1", "msg-1");
        Assert.IsTrue(result, "First dispatch of a message should return true.");
    }

    [TestMethod]
    public void TryMarkMessageDispatched_DuplicateCall_ReturnsFalse()
    {
        var manager = CreateManager();
        manager.TryMarkMessageDispatched("session-1", "msg-1");
        var result = manager.TryMarkMessageDispatched("session-1", "msg-1");
        Assert.IsFalse(result, "Duplicate message dispatch should return false.");
    }

    [TestMethod]
    public void TryMarkMessageDispatched_DifferentSessions_Independent()
    {
        var manager = CreateManager();
        Assert.IsTrue(manager.TryMarkMessageDispatched("session-1", "msg-1"));
        Assert.IsTrue(manager.TryMarkMessageDispatched("session-2", "msg-1"),
            "Same message ID in different sessions should not collide.");
    }

    [TestMethod]
    public void TryMarkMessageDispatched_NullOrEmptyMessageId_ReturnsTrue()
    {
        var manager = CreateManager();
        Assert.IsTrue(manager.TryMarkMessageDispatched("session-1", null!),
            "Null message ID should bypass dedup.");
        Assert.IsTrue(manager.TryMarkMessageDispatched("session-1", ""),
            "Empty message ID should bypass dedup.");
        Assert.IsTrue(manager.TryMarkMessageDispatched("session-1", "   "),
            "Whitespace message ID should bypass dedup.");
    }

    [TestMethod]
    public void UnmarkMessageDispatched_AllowsRetry()
    {
        var manager = CreateManager();
        Assert.IsTrue(manager.TryMarkMessageDispatched("session-1", "msg-1"));
        manager.UnmarkMessageDispatched("session-1", "msg-1");
        Assert.IsTrue(manager.TryMarkMessageDispatched("session-1", "msg-1"),
            "After unmark, the message should be dispatchable again.");
    }

    [TestMethod]
    public void UnmarkMessageDispatched_NonExistentSession_DoesNotThrow()
    {
        var manager = CreateManager();
        manager.UnmarkMessageDispatched("nonexistent", "msg-1");
        // Should not throw
    }

    [TestMethod]
    public void TryMarkMessageDispatched_DifferentMessages_SameSession()
    {
        var manager = CreateManager();
        Assert.IsTrue(manager.TryMarkMessageDispatched("session-1", "msg-1"));
        Assert.IsTrue(manager.TryMarkMessageDispatched("session-1", "msg-2"),
            "Different messages in the same session should both be allowed.");
        }

    // ── History Pruning (Batch2-4) ──

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_PrunesHeartbeatAndSystemMessages_WhenPruningEnabled()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Sessions.Add(new SessionEntity
        {
            SessionId = "session-prune-heartbeat",
            WorkspaceId = "workspace-1",
            AgentId = "agent-1",
            Status = "Active",
            CreatedAt = 1,
            LastActivityAt = 1,
        });
        db.Messages.Add(new MessageEntity { MessageId = "msg-1", SessionId = "session-prune-heartbeat", Sequence = 1, Role = "user", ContentType = "text", Content = "real user question", CreatedAt = 1 });
        db.Messages.Add(new MessageEntity { MessageId = "msg-2", SessionId = "session-prune-heartbeat", Sequence = 2, Role = "agent", ContentType = "text", Content = "[HEARTBEAT] ping", CreatedAt = 2 });
        db.Messages.Add(new MessageEntity { MessageId = "msg-3", SessionId = "session-prune-heartbeat", Sequence = 3, Role = "user", ContentType = "text", Content = "[SYSTEM] auto notification", CreatedAt = 3 });
        db.Messages.Add(new MessageEntity { MessageId = "msg-4", SessionId = "session-prune-heartbeat", Sequence = 4, Role = "agent", ContentType = "text", Content = "real assistant answer", CreatedAt = 4 });
        db.Messages.Add(new MessageEntity { MessageId = "msg-5", SessionId = "session-prune-heartbeat", Sequence = 5, Role = "tool", ContentType = "text", Content = "tool result", CreatedAt = 5 });
        await db.SaveChangesAsync();

        var compactionOpts = new ContextCompactionOptions { EnableHistoryPruning = true, HistoryPruningMaxMessages = 50 };
        var manager = CreateManager(null, new TestMemoryDbContextFactory(options), compactionOptions: compactionOpts);
        var history = manager.GetOrCreateHistory("session-prune-heartbeat");

        await manager.TryHydrateStreamHistoryFromDbAsync("session-prune-heartbeat", history, maxTokenBudget: 8000, CancellationToken.None);

        Assert.IsTrue(history.Any(m => m.Content == "real user question"), "Real user message should survive pruning");
        Assert.IsTrue(history.Any(m => m.Content == "real assistant answer"), "Real assistant message should survive pruning");
        Assert.IsFalse(history.Any(m => m.Content?.StartsWith("[HEARTBEAT]", StringComparison.OrdinalIgnoreCase) == true), "HEARTBEAT messages must be pruned");
        Assert.IsFalse(history.Any(m => m.Content?.StartsWith("[SYSTEM]", StringComparison.OrdinalIgnoreCase) == true), "SYSTEM messages must be pruned");
        Assert.IsFalse(history.Any(m => m.Role == ChatRole.Tool), "Tool messages must be pruned");
    }

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_PreservesFullTextAndIdentity_WithDefaultPruning()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Sessions.Add(new SessionEntity
        {
            SessionId = "session-prune-long",
            WorkspaceId = "workspace-1",
            AgentId = "agent-1",
            Status = "Active",
            CreatedAt = 1,
            LastActivityAt = 1,
        });
        var longContent = new string('A', 2500);
        db.Messages.Add(new MessageEntity { MessageId = "msg-1", SessionId = "session-prune-long", Sequence = 1, Role = "user", ContentType = "text", Content = longContent, CreatedAt = 1 });
        await db.SaveChangesAsync();

        var compactionOpts = new ContextCompactionOptions();
        var manager = CreateManager(null, new TestMemoryDbContextFactory(options), compactionOptions: compactionOpts);
        var history = manager.GetOrCreateHistory("session-prune-long");

        await manager.TryHydrateStreamHistoryFromDbAsync("session-prune-long", history, maxTokenBudget: 8000, CancellationToken.None);

        Assert.AreEqual(1, history.Count);
        var content = history[0].Content!;
        Assert.AreEqual(longContent, content, "Only a committed semantic summary may replace the original text.");
        Assert.IsTrue(manager.ResolveDurableSpan("session-prune-long", history).AllResolved);
        Assert.AreEqual("msg-1", manager.CaptureCompactionSources("session-prune-long", history)[0].DurableMessageId);
        Assert.IsNotNull(history[0].SourceContentHash);
    }

    [TestMethod]
    public void PruneHydratedHistory_PreservesCompleteToolBatchAndImageOnlyMessage()
    {
        var call = new ChatMessage(ChatRole.Assistant, null,
            ToolCalls: [new("call-a", "read", "{}"), new("call-b", "read", "{}")], ReasoningContent: "reason");
        var resultA = new ChatMessage(ChatRole.Tool, "a", ToolCallId: "call-a");
        var resultB = new ChatMessage(ChatRole.Tool, "b", ToolCallId: "call-b");
        var image = new ChatMessage(ChatRole.User, null, ContentParts: [new LlmImagePart("image-1")])
        { SourceContentHash = "image-source", SourceMessageId = "canonical-image" };
        var pruned = ContextWindowManager.PruneHydratedHistory(
            [new(ChatRole.User, "older text"), call, resultA, resultB, image], 2);
        CollectionAssert.AreEqual(new[] { call, resultA, resultB, image }, pruned.ToArray());
        Assert.AreSame(call, pruned[0]);
        Assert.AreSame(image, pruned[^1]);
        Assert.IsFalse(LlmMessageSequenceNormalizer.Normalize(pruned).Changed);
    }

    [TestMethod]
    public async Task DefaultPruning_PreservesDistinctIdsForDuplicateTextAndAttachments_AcrossWarmHydration()
    {
        const string session = "pruning-identities";
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using (var db = new MemoryDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            await SeedMessagesAsync(db, session, 10, 0);
            foreach (var row in await db.Messages.ToListAsync())
                row.Content = "identical content";
            var image = await db.Messages.OrderBy(m => m.Sequence).FirstAsync();
            image.Content = "";
            image.AttachmentsJson = ContentPartsEnvelope.Encode([new LlmImagePart("image-1")]);
            await db.SaveChangesAsync();
        }
        var manager = CreateManager(null, new TestMemoryDbContextFactory(options), compactionOptions: new());
        var history = manager.GetOrCreateHistory(session);
        await manager.TryHydrateStreamHistoryFromDbAsync(session, history, 100_000, CancellationToken.None);
        var before = history.ToArray();
        Assert.AreEqual(10, history.Count);
        Assert.IsInstanceOfType<LlmImagePart>(history[0].ContentParts![0]);
        var identities = manager.ResolveDurableSpan(session, history);
        Assert.IsTrue(identities.AllResolved);
        Assert.AreEqual(10, identities.MessageIds.Distinct().Count());
        await manager.TryHydrateStreamHistoryFromDbAsync(session, history, 100_000, CancellationToken.None);
        Assert.IsTrue(manager.ResolveDurableSpan(session, history).AllResolved);
        for (var i = 0; i < history.Count; i++) Assert.AreSame(before[i], history[i]);
    }

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_RespectsHistoryPruningMaxMessages_WhenPruningEnabled()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Sessions.Add(new SessionEntity
        {
            SessionId = "session-prune-limit",
            WorkspaceId = "workspace-1",
            AgentId = "agent-1",
            Status = "Active",
            CreatedAt = 1,
            LastActivityAt = 1,
        });
        for (var i = 1; i <= 20; i++)
        {
            db.Messages.Add(new MessageEntity { MessageId = $"msg-{i}", SessionId = "session-prune-limit", Sequence = i, Role = i % 2 == 0 ? "agent" : "user", ContentType = "text", Content = $"message {i}", CreatedAt = i });
        }
        await db.SaveChangesAsync();

        var compactionOpts = new ContextCompactionOptions { EnableHistoryPruning = true, HistoryPruningMaxMessages = 5 };
        var manager = CreateManager(null, new TestMemoryDbContextFactory(options), compactionOptions: compactionOpts);
        var history = manager.GetOrCreateHistory("session-prune-limit");

        await manager.TryHydrateStreamHistoryFromDbAsync("session-prune-limit", history, maxTokenBudget: 8000, CancellationToken.None);

        Assert.AreEqual(5, history.Count, "Only 5 most recent messages should survive");
        Assert.AreEqual("message 20", history[4].Content, "Most recent message should be preserved");
        Assert.AreEqual("message 16", history[0].Content, "The 5th-from-last message should be the oldest survivor");
    }

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_NoPruning_WhenPruningDisabled()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Sessions.Add(new SessionEntity
        {
            SessionId = "session-no-prune",
            WorkspaceId = "workspace-1",
            AgentId = "agent-1",
            Status = "Active",
            CreatedAt = 1,
            LastActivityAt = 1,
        });
        db.Messages.Add(new MessageEntity { MessageId = "msg-1", SessionId = "session-no-prune", Sequence = 1, Role = "user", ContentType = "text", Content = "real user question", CreatedAt = 1 });
        db.Messages.Add(new MessageEntity { MessageId = "msg-2", SessionId = "session-no-prune", Sequence = 2, Role = "agent", ContentType = "text", Content = "[HEARTBEAT] ping", CreatedAt = 2 });
        db.Messages.Add(new MessageEntity { MessageId = "msg-3", SessionId = "session-no-prune", Sequence = 3, Role = "user", ContentType = "text", Content = "[SYSTEM] auto notification", CreatedAt = 3 });
        db.Messages.Add(new MessageEntity { MessageId = "msg-4", SessionId = "session-no-prune", Sequence = 4, Role = "agent", ContentType = "text", Content = "real assistant answer", CreatedAt = 4 });
        await db.SaveChangesAsync();

        var compactionOpts = new ContextCompactionOptions { EnableHistoryPruning = false, HistoryPruningMaxMessages = 50 };
        var manager = CreateManager(null, new TestMemoryDbContextFactory(options), compactionOptions: compactionOpts);
        var history = manager.GetOrCreateHistory("session-no-prune");

        await manager.TryHydrateStreamHistoryFromDbAsync("session-no-prune", history, maxTokenBudget: 8000, CancellationToken.None);

        Assert.IsTrue(history.Any(m => m.Content?.StartsWith("[HEARTBEAT]", StringComparison.OrdinalIgnoreCase) == true), "HEARTBEAT should survive when pruning is disabled");
        Assert.IsTrue(history.Any(m => m.Content?.StartsWith("[SYSTEM]", StringComparison.OrdinalIgnoreCase) == true), "SYSTEM should survive when pruning is disabled");
    }

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_NoPruning_WhenOptionsIsNull()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Sessions.Add(new SessionEntity
        {
            SessionId = "session-null-opts",
            WorkspaceId = "workspace-1",
            AgentId = "agent-1",
            Status = "Active",
            CreatedAt = 1,
            LastActivityAt = 1,
        });
        db.Messages.Add(new MessageEntity { MessageId = "msg-1", SessionId = "session-null-opts", Sequence = 1, Role = "user", ContentType = "text", Content = "real user question", CreatedAt = 1 });
        db.Messages.Add(new MessageEntity { MessageId = "msg-2", SessionId = "session-null-opts", Sequence = 2, Role = "agent", ContentType = "text", Content = "[HEARTBEAT] ping", CreatedAt = 2 });
        db.Messages.Add(new MessageEntity { MessageId = "msg-3", SessionId = "session-null-opts", Sequence = 3, Role = "user", ContentType = "text", Content = "[SYSTEM] auto notification", CreatedAt = 3 });
        db.Messages.Add(new MessageEntity { MessageId = "msg-4", SessionId = "session-null-opts", Sequence = 4, Role = "agent", ContentType = "text", Content = "real assistant answer", CreatedAt = 4 });
        await db.SaveChangesAsync();

        var manager = CreateManager(null, new TestMemoryDbContextFactory(options), compactionOptions: null);
        var history = manager.GetOrCreateHistory("session-null-opts");

        await manager.TryHydrateStreamHistoryFromDbAsync("session-null-opts", history, maxTokenBudget: 8000, CancellationToken.None);

        Assert.IsTrue(history.Any(m => m.Content?.StartsWith("[HEARTBEAT]", StringComparison.OrdinalIgnoreCase) == true), "HEARTBEAT should survive when options is null");
        Assert.IsTrue(history.Any(m => m.Content?.StartsWith("[SYSTEM]", StringComparison.OrdinalIgnoreCase) == true), "SYSTEM should survive when options is null");
    }

    [TestMethod]
    public async Task TryHydrateStreamHistoryFromDbAsync_CustomMaxMessages_TakesEffect()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Sessions.Add(new SessionEntity
        {
            SessionId = "session-custom-max",
            WorkspaceId = "workspace-1",
            AgentId = "agent-1",
            Status = "Active",
            CreatedAt = 1,
            LastActivityAt = 1,
        });
        for (var i = 1; i <= 15; i++)
        {
            db.Messages.Add(new MessageEntity { MessageId = $"msg-{i}", SessionId = "session-custom-max", Sequence = i, Role = i % 2 == 0 ? "agent" : "user", ContentType = "text", Content = $"message {i}", CreatedAt = i });
        }
        await db.SaveChangesAsync();

        var compactionOpts = new ContextCompactionOptions { EnableHistoryPruning = true, HistoryPruningMaxMessages = 3 };
        var manager = CreateManager(null, new TestMemoryDbContextFactory(options), compactionOptions: compactionOpts);
        var history = manager.GetOrCreateHistory("session-custom-max");

        await manager.TryHydrateStreamHistoryFromDbAsync("session-custom-max", history, maxTokenBudget: 8000, CancellationToken.None);

        Assert.AreEqual(3, history.Count, "Custom HistoryPruningMaxMessages=3 should leave exactly 3 messages");
    }

    private static ContextWindowManager CreateManager()
        => CreateManager(compactionService: null);

        private static ContextWindowManager CreateManager(
        IContextCompactionService? compactionService,
        IDbContextFactory<MemoryDbContext>? memoryDbFactory = null,
        JsonlSessionReader? jsonlReader = null,
        AgentCompactionNotifier? compactionNotifier = null,
        ContextCompactionOptions? compactionOptions = null,
        ISessionCompactionEventEmitter? compactionEventEmitter = null,
        ITelemetryMetricSink? telemetrySink = null,
        IPreCompactionFlushService? preCompactionFlushService = null,
        ICompactionChatMessageStore? canonicalMessageStore = null,
        CompactionCoordinator? compactionCoordinator = null)
        => new(
            new AgentSessionManager(NullLogger<AgentSessionManager>.Instance),
            new InMemoryRuntimeSessionStore(),
            new ExecutionControlRegistry(),
            new ExecutionJournal(),
            NullLogger<ContextWindowManager>.Instance,
            memoryDbFactory: memoryDbFactory is null ? null : new ConversationMemoryFactory(memoryDbFactory),
            jsonlReader: jsonlReader,
            compactionService: compactionService,
            compactionNotifier: compactionNotifier,
            compactionOptions: compactionOptions,
            compactionEventEmitter: compactionEventEmitter,
            telemetrySink: telemetrySink,
            preCompactionFlushService: preCompactionFlushService,
            canonicalMessageStore: canonicalMessageStore
                ?? (memoryDbFactory is null ? null : EmptyCompactionChatMessageStore.Instance),
            compactionCoordinator: compactionCoordinator);

    private static string CreateTempJsonlRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), "pudding-jsonl-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task SeedMessagesAsync(
        MemoryDbContext db,
        string sessionId,
        int messageCount,
        int charsPerMessage)
    {
        db.Sessions.Add(new SessionEntity
        {
            SessionId = sessionId,
            WorkspaceId = "workspace-1",
            AgentId = "agent-1",
            Status = "Active",
            CreatedAt = 1,
            LastActivityAt = 1,
        });

        for (var i = 1; i <= messageCount; i++)
        {
            db.Messages.Add(new MessageEntity
            {
                MessageId = $"msg-{i}",
                SessionId = sessionId,
                Sequence = i,
                Role = i % 2 == 0 ? "agent" : "user",
                ContentType = "text",
                Content = $"message {i} " + new string('x', charsPerMessage),
                CreatedAt = i,
            });
                }

        await db.SaveChangesAsync();
    }

    /// <summary>
    /// 按显式 (Role, Content) 序列播种消息（Sequence=1..N，CreatedAt=Sequence）。
    /// Role 用 "user"/"agent"，与 <see cref="SeedMessagesAsync"/> 保持一致。
    /// </summary>
    private static async Task SeedTieredMessagesAsync(
        MemoryDbContext db,
        string sessionId,
        IReadOnlyList<(string Role, string Content)> messages)
    {
        db.Sessions.Add(new SessionEntity
        {
            SessionId = sessionId,
            WorkspaceId = "workspace-1",
            AgentId = "agent-1",
            Status = "Active",
            CreatedAt = 1,
            LastActivityAt = 1,
        });

        for (var i = 0; i < messages.Count; i++)
        {
            var sequence = i + 1L;
            db.Messages.Add(new MessageEntity
            {
                MessageId = $"msg-{sequence}",
                SessionId = sessionId,
                Sequence = sequence,
                Role = messages[i].Role,
                ContentType = "text",
                Content = messages[i].Content,
                CreatedAt = sequence,
            });
        }

        await db.SaveChangesAsync();
    }

    private static DbContextOptions<MemoryDbContext> CreateOptions(SqliteConnection connection) =>
        new DbContextOptionsBuilder<MemoryDbContext>()
            .UseSqlite(connection)
            .Options;

    private sealed class FakePreCompactionFlushService(IReadOnlyList<string> facts) : IPreCompactionFlushService
    {
        public PreCompactionFlushRequest? LastRequest { get; private set; }

        public Task<PreCompactionFlushResult> FlushAsync(
            PreCompactionFlushRequest request,
            CancellationToken ct = default)
        {
            LastRequest = request;
            var content = facts.Count > 0 ? string.Join(" | ", facts) : null;
            return Task.FromResult(new PreCompactionFlushResult(facts.Count, 1, content, facts));
        }
    }

    private sealed class FakeContextCompactionService(bool shouldAutoCompact) : IContextCompactionService
    {
        private readonly int? _usedTokens = null;
        private readonly int _defaultContextWindowTokens = 8192;

        public FakeContextCompactionService(int usedTokens, int defaultContextWindowTokens)
            : this(shouldAutoCompact: false)
        {
            _usedTokens = usedTokens;
            _defaultContextWindowTokens = defaultContextWindowTokens;
        }

        public List<ContextCompactionRequest> CompactCalls { get; } = [];
        public int? LastContextWindowTokens { get; private set; }
        public Func<int>? OnCompact { get; init; }
        public Exception? ThrowOnCompact { get; init; }
        public int? EventCountAtCompact { get; private set; }

                public Task<ContextHealthSnapshot> GetHealthAsync(
            string sessionId,
            CancellationToken ct = default,
            int? contextWindowTokens = null,
            int? maxOutputTokens = null,
            int? maxInputTokens = null,
            int toolCount = 0)
        {
            LastContextWindowTokens = contextWindowTokens;
            if (_usedTokens is not null)
            {
                return Task.FromResult(new ContextHealthEvaluator().Evaluate(
                    sessionId,
                    _usedTokens.Value,
                    contextWindowTokens ?? _defaultContextWindowTokens,
                    maxOutputTokens ?? 2048));
            }

            return Task.FromResult(new ContextHealthSnapshot(
                sessionId,
                UsedTokens: shouldAutoCompact ? 9000 : 1000,
                ContextWindowTokens: contextWindowTokens ?? _defaultContextWindowTokens,
                EffectiveWindowTokens: shouldAutoCompact ? 6144 : 5000,
                RemainingTokens: shouldAutoCompact ? 0 : 5000,
                UsageRatio: shouldAutoCompact ? 1.1 : 0.1,
                State: shouldAutoCompact ? ContextHealthState.Critical : ContextHealthState.Healthy,
                ShouldSuggestCompact: shouldAutoCompact,
                ShouldAutoCompact: shouldAutoCompact,
                ShouldBlockSend: false));
        }

        public Task<ContextCompactionResult> CompactAsync(
            ContextCompactionRequest request,
            CancellationToken ct = default)
        {
            CompactCalls.Add(request);
            if (ThrowOnCompact is not null)
                throw ThrowOnCompact;

            EventCountAtCompact = OnCompact?.Invoke();
            return Task.FromResult(new ContextCompactionResult(
                request.SessionId,
                SummaryMessageId: "summary-1",
                request.Mode,
                request.Level,
                BeforeTokens: 9000,
                AfterTokens: 1000,
                CompactedMessageCount: 10,
                SummaryPreview: "summary",
                SummaryMarkdown: "summary"));
        }
    }

    private sealed class TestMemoryDbContextFactory(DbContextOptions<MemoryDbContext> options) : IDbContextFactory<MemoryDbContext>
    {
        public MemoryDbContext CreateDbContext() => new(options);

        public Task<MemoryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class InMemoryCompactionChatMessageStore(IReadOnlyList<ChatMessageRow> rows)
        : ICompactionChatMessageStore
    {
        public List<long> AfterIds { get; } = [];

        public Task<IReadOnlyList<ChatMessageRow>> GetForSessionAfterIdAsync(
            string sessionId,
            long afterId,
            int limit,
            CancellationToken ct = default)
        {
            AfterIds.Add(afterId);
            IReadOnlyList<ChatMessageRow> result = rows
                .Where(row => row.SessionId == sessionId && row.Id > afterId)
                .OrderBy(row => row.Id)
                .Take(limit)
                .ToList();
            return Task.FromResult(result);
        }

        public Task<IReadOnlyList<ChatMessageRow>> GetRecentForSessionAsync(
            string sessionId,
            int limit,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ChatMessageRow>>(rows
                .Where(row => row.SessionId == sessionId)
                .OrderByDescending(row => row.Id)
                .Take(limit)
                .OrderBy(row => row.Id)
                .ToList());

        public Task<int> GetCountForSessionAsync(string sessionId, CancellationToken ct = default)
            => Task.FromResult(rows.Count(row => row.SessionId == sessionId));
    }

    private sealed class EmptyCompactionChatMessageStore : ICompactionChatMessageStore
    {
        public static EmptyCompactionChatMessageStore Instance { get; } = new();

        public Task<IReadOnlyList<ChatMessageRow>> GetForSessionAfterIdAsync(
            string sessionId,
            long afterId,
            int limit,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ChatMessageRow>>([]);

        public Task<IReadOnlyList<ChatMessageRow>> GetRecentForSessionAsync(
            string sessionId,
            int limit,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ChatMessageRow>>([]);

        public Task<int> GetCountForSessionAsync(string sessionId, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    private sealed class ThrowingCompactionChatMessageStore : ICompactionChatMessageStore
    {
        public Task<IReadOnlyList<ChatMessageRow>> GetForSessionAfterIdAsync(
            string sessionId,
            long afterId,
            int limit,
            CancellationToken ct = default)
            => throw new InvalidOperationException("canonical store unavailable");

        public Task<IReadOnlyList<ChatMessageRow>> GetRecentForSessionAsync(
            string sessionId,
            int limit,
            CancellationToken ct = default)
            => throw new InvalidOperationException("canonical store unavailable");

        public Task<int> GetCountForSessionAsync(string sessionId, CancellationToken ct = default)
            => throw new InvalidOperationException("canonical store unavailable");
    }

    private sealed class FixedSummaryGenerator(string summary) : IContextCompactionSummaryGenerator
    {
        public Task<string> GenerateSummaryAsync(
            ContextCompactionSummaryRequest request,
            CancellationToken ct = default) =>
            Task.FromResult(summary);
    }

        private sealed class RecordingCompactionEventEmitter(bool yieldBeforeRecord = false) : ISessionCompactionEventEmitter
    {
        public List<(string SessionId, string WorkspaceId, string EventType, object Payload, string? TraceId)> Events { get; } = [];

        public async Task EmitAsync(
            string sessionId,
            string workspaceId,
            string eventType,
            object payload,
            string? traceId,
            CancellationToken ct = default)
        {
            if (yieldBeforeRecord)
                await Task.Yield();

            Events.Add((sessionId, workspaceId, eventType, payload, traceId));
        }
    }

    private sealed class RecordingTelemetrySink : ITelemetryMetricSink
    {
        public List<TelemetryMetric> Metrics { get; } = [];

        public Task RecordAsync(TelemetryMetric metric, CancellationToken ct = default)
        {
            Metrics.Add(metric);
            return Task.CompletedTask;
        }
    }
}
