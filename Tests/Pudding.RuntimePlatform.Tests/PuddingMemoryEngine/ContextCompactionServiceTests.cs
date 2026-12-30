using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;
using PuddingRuntime.Services;

namespace PuddingMemoryEngineTests;

[TestClass]
[TestCategory("Component.PuddingMemoryEngine")]
public sealed class ContextCompactionServiceTests
{
    private static IReadOnlyList<ChatMessage> Messages(int count)
    {
        var messages = new List<ChatMessage>();
        for (var i = 0; i < count; i++)
            messages.Add(new ChatMessage(ChatRole.User, $"message {i} " + new string('x', 200)));
        return messages;
    }
    [TestMethod]
    public void ContextHealthEvaluator_ReturnsCriticalWhenUsageExceedsCriticalThreshold()
    {
        var evaluator = new ContextHealthEvaluator();

        var health = evaluator.Evaluate(
            sessionId: "session-1",
            usedTokens: 160_000,
            contextWindowTokens: 200_000,
            maxOutputTokens: 20_000);

        Assert.AreEqual(ContextHealthState.Critical, health.State);
        Assert.AreEqual(180_000, health.EffectiveWindowTokens);
        Assert.AreEqual(20_000, health.RemainingTokens);
        Assert.IsTrue(health.ShouldAutoCompact);
        Assert.IsFalse(health.ShouldBlockSend);
    }

    [TestMethod]
    public async Task GetHealthAsync_UsesLatestOutboundContextUsageSnapshot_WhenAvailable()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-usage", messageCount: 2);

        var usageStore = new ContextUsageSnapshotStore();
        usageStore.Set(new ContextUsageSnapshot
        {
            SessionId = "session-usage",
            UsedTokens = 90_000,
            Confidence = "estimated",
            Source = "llm_request",
            RecordedAt = DateTimeOffset.UtcNow,
        });
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("summary"),
            NullLogger<ContextCompactionService>.Instance,
            contextUsageSnapshotStore: usageStore);

        var health = await service.GetHealthAsync(
            "session-usage",
            contextWindowTokens: 130_000,
            maxOutputTokens: 20_000);

        Assert.AreEqual(90_000, health.UsedTokens);
        // 方案 §2.5：健康口径与出站硬门禁共享安全余量（此前健康口径不含该缓冲，
        // 同一次请求会出现「有效输入约 606,784 / 日志硬上限 605,760」两个数，诊断 §4.4）。
        var expectedEffective =
            130_000 - 20_000 - LlmRequestBudgetGuard.DefaultSafetyBufferTokens;
        Assert.AreEqual(expectedEffective, health.EffectiveWindowTokens);
        Assert.AreEqual(expectedEffective - 90_000, health.RemainingTokens);
        Assert.AreEqual(ContextHealthState.Critical, health.State);
        Assert.IsTrue(health.ShouldAutoCompact);
    }

    /// <summary>
    /// F1 尾款：健康快照必须**同时**给出两个口径 —— 「上一次主请求的 Provider 实测输入」与
    /// 「当前准备请求的预算估算」（<c>UsedTokens</c>）不得共用一个槽位随来源跳变（诊断 §4.1）。
    /// </summary>
    [TestMethod]
    public async Task GetHealthAsync_ExposesLastMeasuredMainRequest_SeparatelyFromPreparedEstimate()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-two-sources", messageCount: 2);

        var usageStore = new ContextUsageSnapshotStore();
        var prepared = usageStore.CaptureLlmRequest(
            "session-two-sources", Messages(4), tools: null, "test-model",
            LlmCallPurposes.Agent,
            invocationId: "session-two-sources:trace:1:agent",
            attemptId: "session-two-sources:trace:1:agent:a0");
        var measuredPrompt = prepared.RawEstimatedTokens * 2;
        usageStore.RecordProviderUsage(
            "session-two-sources",
            new TokenUsageDto
            {
                PromptTokens = measuredPrompt,
                CompletionTokens = 64,
                TotalTokens = measuredPrompt + 64,
            },
            purpose: LlmCallPurposes.Agent,
            invocationId: "session-two-sources:trace:1:agent",
            attemptId: "session-two-sources:trace:1:agent:a0");

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("summary"),
            NullLogger<ContextCompactionService>.Instance,
            contextUsageSnapshotStore: usageStore);

        var health = await service.GetHealthAsync(
            "session-two-sources",
            contextWindowTokens: 200_000,
            maxOutputTokens: 20_000);

        // 实测口径（主请求）
        Assert.AreEqual(measuredPrompt, health.LastMeasuredPromptTokens, "必须暴露主请求的实测输入");
        Assert.AreEqual(prepared.RawEstimatedTokens, health.LastMeasuredRawEstimatedTokens);
        Assert.AreEqual("session-two-sources:trace:1:agent", health.LastMeasuredInvocationId);
        Assert.IsFalse(string.IsNullOrWhiteSpace(health.LastMeasuredAtUtc));

        // 两者是不同口径：UsedTokens 来自准备快照（含 provider 覆盖后的值），实测输入单独成字段，
        // 且 Total 不得被当成实测输入（含 completion）。
        Assert.IsNotNull(health.ProviderPromptTokens);
        Assert.AreEqual(measuredPrompt, health.ProviderPromptTokens);
        Assert.AreNotEqual(measuredPrompt + 64, health.LastMeasuredPromptTokens, "Total 不得当作实测输入");
    }

    /// <summary>辅助调用（压缩/审批）不得污染「上次主请求实测输入」这一口径。</summary>
    [TestMethod]
    public async Task GetHealthAsync_AuxiliaryMeasurement_DoesNotPopulateMeasuredInput()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-aux-only", messageCount: 2);

        var usageStore = new ContextUsageSnapshotStore();
        var prepared = usageStore.CaptureLlmRequest(
            "session-aux-only", Messages(4), tools: null, "test-model");
        usageStore.RecordProviderUsage(
            "session-aux-only",
            new TokenUsageDto { PromptTokens = prepared.RawEstimatedTokens * 3, CompletionTokens = 1, TotalTokens = 2 },
            purpose: LlmCallPurposes.Compaction,
            invocationId: "session-aux-only:trace:1:compaction");

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("summary"),
            NullLogger<ContextCompactionService>.Instance,
            contextUsageSnapshotStore: usageStore);

        var health = await service.GetHealthAsync(
            "session-aux-only",
            contextWindowTokens: 200_000,
            maxOutputTokens: 20_000);

        Assert.IsNull(health.LastMeasuredPromptTokens, "辅助调用不得写入「上次主请求实测输入」");
        Assert.IsNull(health.LastMeasuredInvocationId);
    }

    [TestMethod]
    public async Task GetHealthAsync_LargeWindow_DoesNotCompactAtOldAbsoluteCap()    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-abscap", messageCount: 2);

        // Reproduce the 1M model incident: a 204942-token estimate must not hit a 128K cap.
        var usageStore = new ContextUsageSnapshotStore();
        usageStore.Set(new ContextUsageSnapshot
        {
            SessionId = "session-abscap",
            UsedTokens = 204_942,
            Confidence = "estimated",
            Source = "llm_request",
            RecordedAt = DateTimeOffset.UtcNow,
        });
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("summary"),
            NullLogger<ContextCompactionService>.Instance,
            contextUsageSnapshotStore: usageStore,
            options: new ContextCompactionOptions());

        var health = await service.GetHealthAsync(
            "session-abscap",
            contextWindowTokens: 1_000_000,
            maxOutputTokens: 384_000);

        // 登记能力 384K 被单轮请求上限收敛至 64K；健康水位预留实际申请量。
        Assert.AreEqual(
            1_000_000 - 64_000 - LlmRequestBudgetGuard.DefaultSafetyBufferTokens,
            health.EffectiveWindowTokens);
        Assert.AreEqual(
            LlmRequestBudgetGuard.DefaultSafetyBufferTokens,
            health.SafetyBufferTokens);
        // 容量给出了真实输出预算 ⇒ 来源可归因到「预留输出 + 安全余量」，不是回退值。
        Assert.AreEqual(64_000, health.RequestedOutputBudgetTokens);
        Assert.AreEqual(
            ContextEffectiveWindowSources.OutputReserveAndSafetyMargin,
            health.EffectiveWindowSource);
        Assert.AreEqual(ContextHealthState.Healthy, health.State);
        Assert.IsFalse(health.ShouldAutoCompact);
    }

    [TestMethod]
    public async Task GetHealthAsync_LargeWindow_StillCompactsAtRealPressure()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-abscap-off", messageCount: 2);

        var usageStore = new ContextUsageSnapshotStore();
        usageStore.Set(new ContextUsageSnapshot
        {
            SessionId = "session-abscap-off",
            UsedTokens = 800_000,
            Confidence = "estimated",
            Source = "llm_request",
            RecordedAt = DateTimeOffset.UtcNow,
        });
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("summary"),
            NullLogger<ContextCompactionService>.Instance,
            contextUsageSnapshotStore: usageStore,
            options: new ContextCompactionOptions());

        var health = await service.GetHealthAsync(
            "session-abscap-off",
            contextWindowTokens: 1_000_000,
            maxOutputTokens: 384_000);

        Assert.AreEqual(ContextHealthState.Critical, health.State);
        Assert.IsTrue(health.ShouldAutoCompact);
    }

    [TestMethod]
    public async Task GetHealthAsync_UsesProviderReportedUsage_WhenSnapshotIsUpdated()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-provider-usage", messageCount: 2);

        var usageStore = new ContextUsageSnapshotStore();
        var prepared = usageStore.CaptureLlmRequest(
            "session-provider-usage",
            [new ChatMessage(ChatRole.User, "short local estimate")],
            tools: null,
            modelId: null,
            purpose: LlmCallPurposes.Agent,
            invocationId: "session-provider-usage:trace:1:agent",
            attemptId: "session-provider-usage:trace:1:agent:a0");
        usageStore.RecordProviderUsage(
            "session-provider-usage",
            new TokenUsageDto
            {
                PromptTokens = 150_000,
                CompletionTokens = 25_000,
                TotalTokens = 175_000,
            },
            LlmCallPurposes.Agent,
            "session-provider-usage:trace:1:agent",
            "session-provider-usage:trace:1:agent:a0");

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("summary"),
            NullLogger<ContextCompactionService>.Instance,
            contextUsageSnapshotStore: usageStore);

        var health = await service.GetHealthAsync(
            "session-provider-usage",
            contextWindowTokens: 200_000,
            maxOutputTokens: 20_000);

        // R1 契约：两个口径分离 —— UsedTokens/UsageSource 仍描述「当前准备请求」，
        // Provider 报数单独给出（取自已配对的实测槽位）。
        Assert.AreEqual(prepared.UsedTokens, health.UsedTokens, "准备口径不得被 Provider Total 顶替");
        Assert.AreEqual(prepared.Source, health.UsageSource);
        Assert.AreEqual(prepared.Confidence, health.UsageConfidence);
        Assert.AreEqual(
            200_000 - 20_000 - LlmRequestBudgetGuard.DefaultSafetyBufferTokens - prepared.UsedTokens,
            health.RemainingTokens);
        Assert.AreEqual(150_000, health.ProviderPromptTokens);
        Assert.AreEqual(175_000, health.ProviderTotalTokens);
        Assert.AreEqual(150_000, health.LastMeasuredPromptTokens);
        Assert.AreEqual("session-provider-usage:trace:1:agent", health.LastMeasuredInvocationId);

        // 即便这条异常报数不参与后续校准，健康视图仍须展示它的原始值。
        Assert.AreEqual(
            1.0,
            usageStore.GetPromptCalibrationRatio("session-provider-usage", prepared.ModelId),
            "跨数量级的异常报数必须保留原校准系数");
    }

    [TestMethod]
    public void ContextHealthEvaluator_UsesExplicitProviderInputLimit()
    {
        var health = new ContextHealthEvaluator().Evaluate(
            sessionId: "session-qwen",
            usedTokens: 985_215,
            contextWindowTokens: 1_000_000,
            maxOutputTokens: 4_096,
            maxInputTokens: 983_616);

        Assert.AreEqual(983_616, health.EffectiveWindowTokens);
        Assert.AreEqual(0, health.RemainingTokens);
        Assert.AreEqual(ContextHealthState.Blocking, health.State);
        Assert.IsTrue(health.ShouldBlockSend);
    }

    [TestMethod]
    public async Task FullCompactAsync_WritesSummaryAndMarksOnlyOlderMessages()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-1", messageCount: 10);

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("## 用户目标\n保留早期关键决策。"),
            NullLogger<ContextCompactionService>.Instance);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-1",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));

        Assert.AreEqual(ContextCompactionMode.Manual, result.Mode);
        Assert.AreEqual(ContextCompactionLevel.Full, result.Level);
        Assert.AreEqual(4, result.CompactedMessageCount);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.SummaryMessageId));

        db.ChangeTracker.Clear();
        var messages = await db.Messages
            .AsNoTracking()
            .OrderBy(m => m.Sequence)
            .ToListAsync();
        var summary = messages.Single(m => m.MessageId == result.SummaryMessageId);
        Assert.AreEqual("system", summary.Role);
        Assert.AreEqual("compact_summary", summary.ContentType);
        Assert.AreEqual("context_compaction", summary.Source);
        StringAssert.Contains(summary.Content, "保留早期关键决策");

        var compacted = messages
            .Where(m => m.CompactedBy == result.SummaryMessageId)
            .OrderBy(m => m.Sequence)
            .ToList();
        CollectionAssert.AreEqual(new long[] { 1, 2, 3, 4 }, compacted.Select(m => m.Sequence).ToArray());

        var retained = messages
            .Where(m => m.ContentType == "text" && m.CompactedBy is null)
            .OrderBy(m => m.Sequence)
            .Select(m => m.Sequence)
            .ToArray();
        CollectionAssert.AreEqual(new long[] { 5, 6, 7, 8, 9, 10 }, retained);
    }

    [TestMethod]
    public async Task FullCompactAsync_EvictsOversizedToolOutputInRetentionWindow()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();

        // 模拟事故现场：保留窗口内一条数百 KB 的巨型 tool_output（grep 命中 minified JS bundle）
        var hugeToolOutput = new string('x', 200_000);
        await SeedMessagesAsync(db, "session-evict", messageCount: 10, lastMessageContent: hugeToolOutput);

        var generator = new CapturingSummaryGenerator();
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            generator,
            NullLogger<ContextCompactionService>.Instance,
            options: new ContextCompactionOptions()); // 默认 MaxVerbatimMessageBytes = 16KB

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-evict",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "test oversized tool_output eviction"));

        // 逐条保留数量逻辑不变：仍只压缩前 4 条（10 - RecentMessagesToKeep=6）
        Assert.AreEqual(4, result.CompactedMessageCount);

        db.ChangeTracker.Clear();
        var messages = await db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == "session-evict")
            .OrderBy(m => m.Sequence)
            .ToListAsync();

        // 保留窗口仍为 5..10（未被压缩标记，逐条保留数量逻辑不变）
        var retained = messages
            .Where(m => m.ContentType == "text" && m.CompactedBy is null)
            .Select(m => m.Sequence)
            .ToArray();
        CollectionAssert.AreEqual(new long[] { 5, 6, 7, 8, 9, 10 }, retained);

        // 巨型 tool_output 不再原样保留全文：截断为 头部摘要 + 截断标记
        var evicted = messages.Single(m => m.Sequence == 10);
        Assert.IsTrue(
            evicted.Content!.Length < 10_000,
            $"巨型 tool_output 应被截断而非原样保留（实际长度 {evicted.Content.Length}）。");
        StringAssert.Contains(evicted.Content, "截断标记");
        StringAssert.Contains(evicted.Content, "conversation_events");
        StringAssert.Contains(evicted.Content, "200000"); // 标记注明原始大小
        Assert.IsFalse(
            evicted.Content.Contains(new string('x', 100_000), StringComparison.Ordinal),
            "截断后的保留副本不应包含巨型原文。");

        // 被截断部分照常参与摘要侧处理：摘要生成器应收到完整原文
        Assert.IsNotNull(generator.LastRequest);
        var fullInput = generator.LastRequest!.Single(m => m.Sequence == 10).Content;
        Assert.AreEqual(hugeToolOutput, fullInput);
    }

    [TestMethod]
    public async Task FullCompactAsync_NormalSizedRecentMessages_StayVerbatim()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-normal", messageCount: 10, contentPaddingChars: 300);

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("## 用户目标\n保留早期关键决策。"),
            NullLogger<ContextCompactionService>.Instance,
            options: new ContextCompactionOptions()); // 默认阈值 16KB

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-normal",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "test normal messages verbatim"));

        Assert.AreEqual(4, result.CompactedMessageCount);

        db.ChangeTracker.Clear();
        var messages = await db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == "session-normal")
            .OrderBy(m => m.Sequence)
            .ToListAsync();

        // 尺寸正常的最近消息仍按原规则原样保留，内容不被改动
        var retained = messages
            .Where(m => m.ContentType == "text" && m.CompactedBy is null)
            .OrderBy(m => m.Sequence)
            .ToList();
        var expectedPadding = " " + new string('y', 300);
        CollectionAssert.AreEqual(
            new[] { 5, 6, 7, 8, 9, 10 }.Select(n => $"message {n}{expectedPadding}").ToArray(),
            retained.Select(m => m.Content).ToArray());
    }

    [TestMethod]
    public async Task FullCompactAsync_ZeroThreshold_FallsBackToLegacyVerbatimBehavior()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var hugeToolOutput = new string('x', 100_000);
        await SeedMessagesAsync(db, "session-legacy", messageCount: 10, lastMessageContent: hugeToolOutput, contentPaddingChars: 300);

        var generator = new CapturingSummaryGenerator();
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            generator,
            NullLogger<ContextCompactionService>.Instance,
            options: new ContextCompactionOptions { MaxVerbatimMessageBytes = 0 }); // 禁用驱逐 → 旧行为

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-legacy",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "test zero threshold legacy behavior"));

        Assert.AreEqual(4, result.CompactedMessageCount);

        db.ChangeTracker.Clear();
        var messages = await db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == "session-legacy")
            .OrderBy(m => m.Sequence)
            .ToListAsync();

        // 旧行为：巨型消息仍原样保留全文，内容不被截断
        var retainedGiant = messages.Single(m => m.Sequence == 10);
        Assert.AreEqual(hugeToolOutput, retainedGiant.Content);

        // 旧行为：摘要侧输入不出现完整原文克隆
        Assert.IsNotNull(generator.LastRequest);
        Assert.IsFalse(
            generator.LastRequest!.Any(m => m.Sequence == 10),
            "阈值=0 时不应把保留窗口消息注入摘要侧输入。");
    }

        private static async Task SeedMessagesAsync(
        MemoryDbContext db,
        string sessionId,
        int messageCount,
        string? lastMessageContent = null,
        int contentPaddingChars = 0)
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
            var padding = contentPaddingChars > 0 ? " " + new string('y', contentPaddingChars) : string.Empty;
            var content = i == messageCount && lastMessageContent is not null
                ? lastMessageContent
                : $"message {i}{padding}";
            db.Messages.Add(new MessageEntity
            {
                MessageId = $"msg-{i}",
                SessionId = sessionId,
                Sequence = i,
                Role = i % 2 == 0 ? "agent" : "user",
                ContentType = "text",
                Content = content,
                CreatedAt = i,
            });
        }

        await db.SaveChangesAsync();
    }

    private static DbContextOptions<MemoryDbContext> CreateOptions(SqliteConnection connection) =>
        new DbContextOptionsBuilder<MemoryDbContext>()
            .UseSqlite(connection)
            .Options;

    private sealed class TestMemoryDbContextFactory : IDbContextFactory<MemoryDbContext>
    {
        private readonly DbContextOptions<MemoryDbContext> _options;

        public TestMemoryDbContextFactory(DbContextOptions<MemoryDbContext> options)
        {
            _options = options;
        }

        public MemoryDbContext CreateDbContext() => new(_options);

        public Task<MemoryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

        [TestMethod]
    public async Task FullCompactAsync_SkipWhenSummaryIncreasesTokens_SkipsCompaction()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-skip", messageCount: 30);

        // Generate a summary that is deliberately longer than the input messages
        // Each seeded message is "message N" (~9 chars). 30 messages = ~270 chars.
        // Create a summary >1000 chars to exceed the token count of the input.
        var longSummary = new string('x', 2000);

        var compactionOptions = new ContextCompactionOptions
        {
            SkipWhenSummaryIncreasesTokens = true,
        };

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator(longSummary),
            NullLogger<ContextCompactionService>.Instance,
            options: compactionOptions);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-skip",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "test skip when summary increases tokens"));

        // Assert: compaction was skipped
        Assert.IsTrue(result.SkippedDueToTokenIncrease);
        Assert.AreEqual(0, result.CompactedMessageCount);
        Assert.AreEqual(string.Empty, result.SummaryMessageId);
        Assert.AreEqual(result.BeforeTokens, result.AfterTokens);

        // Verify no summary message was written to DB
        db.ChangeTracker.Clear();
        var messages = await db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == "session-skip")
            .ToListAsync();
        Assert.AreEqual(30, messages.Count(m => m.ContentType == "text"));
        Assert.AreEqual(0, messages.Count(m => m.ContentType == "compact_summary"));

        // Verify no messages were marked as compacted
        Assert.AreEqual(0, messages.Count(m => m.CompactedBy != null));
    }

    [TestMethod]
    public async Task FullCompactAsync_SkipWhenSummaryIncreasesTokens_Disabled_CompactsNormally()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-noskip", messageCount: 30);

        var longSummary = new string('x', 2000);

        var compactionOptions = new ContextCompactionOptions
        {
            SkipWhenSummaryIncreasesTokens = false, // explicitly disabled
        };

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator(longSummary),
            NullLogger<ContextCompactionService>.Instance,
            options: compactionOptions);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-noskip",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "test no-skip when disabled"));

        // Assert: compaction was NOT skipped
        Assert.IsFalse(result.SkippedDueToTokenIncrease);
        Assert.IsTrue(result.CompactedMessageCount > 0);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.SummaryMessageId));
    }

    [TestMethod]
    public async Task FullCompactAsync_SummaryShorterThanInput_CompactsNormally()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-good", messageCount: 30, contentPaddingChars: 300);

        // The complete checkpoint (summary plus provenance locator) must shrink the source.
        var shortSummary = "short summary";

        var compactionOptions = new ContextCompactionOptions
        {
            SkipWhenSummaryIncreasesTokens = true,
        };

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator(shortSummary),
            NullLogger<ContextCompactionService>.Instance,
            options: compactionOptions);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-good",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "test normal compaction"));

        // Assert: compaction was NOT skipped
        Assert.IsFalse(result.SkippedDueToTokenIncrease);
        Assert.IsTrue(result.CompactedMessageCount > 0);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.SummaryMessageId));
        Assert.IsTrue(result.AfterTokens < result.BeforeTokens);
    }

    [TestMethod]
    public async Task FullCompactAsync_PersistsCoverageManifest_WithZeroOmittedCount()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-manifest", messageCount: 10);

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("## 用户目标\n保留早期关键决策。"),
            NullLogger<ContextCompactionService>.Instance);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-manifest",
            AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual,
            Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));

        Assert.IsNotNull(result.Diagnostics);
        db.ChangeTracker.Clear();
        var manifest = await db.CompactionCoverageManifests
            .SingleAsync(m => m.SessionId == "session-manifest");
        Assert.AreEqual(result.Diagnostics.CompactionId, manifest.CompactionId);
        Assert.AreEqual("session-manifest", manifest.SessionId);
        Assert.AreEqual(0, manifest.SourceGeneration);
        Assert.AreEqual(1, manifest.TargetGeneration);
        Assert.AreEqual(4, manifest.CoveredCount);
        Assert.AreEqual(0, manifest.OmittedCount);
        Assert.AreEqual(0, manifest.DuplicateCount);
        Assert.AreEqual(result.SummaryMessageId, manifest.FinalSummaryId);
        Assert.IsFalse(string.IsNullOrWhiteSpace(manifest.FinalSummaryHash));
        Assert.IsFalse(manifest.Degraded);
        Assert.IsNull(manifest.FailureReason);
        Assert.IsFalse(string.IsNullOrWhiteSpace(manifest.Generator));
        Assert.IsTrue(manifest.RawUtf8BytesBefore > 0);
        Assert.IsTrue(manifest.TokensBefore > 0);

        var sourceIds = JsonSerializer.Deserialize<List<string>>(manifest.SourceMessageIds!);
        Assert.IsNotNull(sourceIds);
        CollectionAssert.AreEqual(new[] { "msg-1", "msg-2", "msg-3", "msg-4" }, sourceIds);

        var session = await db.Sessions.SingleAsync(s => s.SessionId == "session-manifest");
        Assert.AreEqual(1, session.CompactionGeneration);
    }

    [TestMethod]
    public async Task FullCompactAsync_IncrementsGeneration_AcrossSuccessiveCompactions()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-gen", messageCount: 10);

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("## 摘要\ngeneration"),
            NullLogger<ContextCompactionService>.Instance,
            compactionCoordinator: new CompactionCoordinator(cooldown: TimeSpan.Zero));

        var first = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1", SessionId: "session-gen", AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual, Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));
        Assert.AreEqual(4, first.CompactedMessageCount);

        // 追加 10 条新消息（Sequence 12..21，避开首次摘要的 Sequence 11），让第二次压缩有可压缩对象。
        for (var i = 12; i <= 21; i++)
        {
            db.Messages.Add(new MessageEntity
            {
                MessageId = $"msg-{i}",
                SessionId = "session-gen",
                Sequence = i,
                Role = i % 2 == 0 ? "agent" : "user",
                ContentType = "text",
                Content = $"message {i}",
                CreatedAt = i,
            });
        }
        await db.SaveChangesAsync();

        await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1", SessionId: "session-gen", AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual, Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));

        db.ChangeTracker.Clear();
        var manifests = await db.CompactionCoverageManifests
            .Where(m => m.SessionId == "session-gen")
            .OrderBy(m => m.TargetGeneration)
            .ToListAsync();
        Assert.AreEqual(2, manifests.Count);
        Assert.AreEqual(0, manifests[0].SourceGeneration);
        Assert.AreEqual(1, manifests[0].TargetGeneration);
        Assert.AreEqual(1, manifests[1].SourceGeneration);
        Assert.AreEqual(2, manifests[1].TargetGeneration);

        var session = await db.Sessions.SingleAsync(s => s.SessionId == "session-gen");
        Assert.AreEqual(2, session.CompactionGeneration);
    }

    [TestMethod]
    public async Task FullCompactAsync_SecondGeneration_AbsorbsPreviousSummaryIntoRollingChain()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-rolling", messageCount: 10);

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new FixedSummaryGenerator("## 摘要\nrolling"),
            NullLogger<ContextCompactionService>.Instance,
            compactionCoordinator: new CompactionCoordinator(cooldown: TimeSpan.Zero));

        await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1", SessionId: "session-rolling", AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual, Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));

        var firstSummary = await db.Messages
            .SingleAsync(m => m.SessionId == "session-rolling" && m.ContentType == "compact_summary");
        Assert.IsNull(firstSummary.CompactedBy, "Generation-1 summary must start active.");

        // 追加足量新消息（Sequence 12..25），让第二次压缩有超出保留窗口的可压缩对象。
        for (var i = 12; i <= 25; i++)
        {
            db.Messages.Add(new MessageEntity
            {
                MessageId = $"msg-{i}",
                SessionId = "session-rolling",
                Sequence = i,
                Role = i % 2 == 0 ? "agent" : "user",
                ContentType = "text",
                Content = $"message {i}",
                CreatedAt = i,
            });
        }
        await db.SaveChangesAsync();

        var second = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1", SessionId: "session-rolling", AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual, Level: ContextCompactionLevel.Full,
            Reason: "manual slash command"));

        db.ChangeTracker.Clear();

        // 滚动摘要链：旧代摘要进入第二代压缩输入（SourceMessageIds 含其 id）并被标记 CompactedBy；
        // 活动摘要链只剩最新一代，不再逐代堆积。
        var secondManifest = await db.CompactionCoverageManifests
            .SingleAsync(m => m.SessionId == "session-rolling" && m.TargetGeneration == 2);
        var sourceIds = JsonSerializer.Deserialize<List<string>>(secondManifest.SourceMessageIds!);
        Assert.IsNotNull(sourceIds);
        CollectionAssert.Contains(sourceIds, firstSummary.MessageId,
            "The previous-generation compact summary must feed the next generation (rolling chain).");

        var firstSummaryAfter = await db.Messages.SingleAsync(m => m.MessageId == firstSummary.MessageId);
        Assert.AreEqual(second.SummaryMessageId, firstSummaryAfter.CompactedBy,
            "The previous-generation summary must be marked compacted by the new summary.");

        var activeSummaries = await db.Messages
            .Where(m => m.SessionId == "session-rolling"
                && m.ContentType == "compact_summary"
                && m.CompactedBy == null)
            .ToListAsync();
        Assert.AreEqual(1, activeSummaries.Count,
            "Only the latest-generation summary must remain active after rolling-chain compaction.");
    }

    [TestMethod]
    public async Task FullCompactAsync_DoesNotWriteManifestOrCompactedBy_WhenSummaryGenerationFails()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-fail", messageCount: 10);

        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            new ThrowingSummaryGenerator(),
            NullLogger<ContextCompactionService>.Instance);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            service.CompactAsync(new ContextCompactionRequest(
                WorkspaceId: "workspace-1", SessionId: "session-fail", AgentId: "agent-1",
                Mode: ContextCompactionMode.Manual, Level: ContextCompactionLevel.Full,
                Reason: "manual slash command")));

        db.ChangeTracker.Clear();
        Assert.AreEqual(0, await db.CompactionCoverageManifests.CountAsync(m => m.SessionId == "session-fail"));
        Assert.AreEqual(0, await db.Messages.CountAsync(m => m.SessionId == "session-fail" && m.CompactedBy != null));
        var session = await db.Sessions.SingleAsync(s => s.SessionId == "session-fail");
        Assert.AreEqual(0, session.CompactionGeneration);
    }

    [TestMethod]
    public async Task FullCompactAsync_SummaryInput_ExcludesThinkingJson()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using var db = new MemoryDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedMessagesAsync(db, "session-thinking-input", messageCount: 10);

        // 给将被压缩的 agent 消息附加 ThinkingJson（UI/diagnostic 数据，模拟 DB 中遗留的历史 thinking）。
        var agentRows = await db.Messages
            .Where(m => m.SessionId == "session-thinking-input" && m.Role == "agent" && m.Sequence <= 4)
            .ToListAsync();
        foreach (var row in agentRows)
            row.ThinkingJson = """[{"text":"stale hidden reasoning from an older task"}]""";
        await db.SaveChangesAsync();

        var generator = new CapturingSummaryGenerator();
        var service = new ContextCompactionService(
            new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)),
            generator,
            NullLogger<ContextCompactionService>.Instance);

        var result = await service.CompactAsync(new ContextCompactionRequest(
            WorkspaceId: "workspace-1", SessionId: "session-thinking-input", AgentId: "agent-1",
            Mode: ContextCompactionMode.Manual, Level: ContextCompactionLevel.Full,
            Reason: "verify summary input excludes thinking"));

        Assert.AreEqual(4, result.CompactedMessageCount);

        // map/reduce 输入是 ContextCompactionMessage（仅 MessageId/Sequence/Role/Content，编译期无 ThinkingJson 字段）；
        // 运行时再断言 thinking 文本未进入摘要输入与最终摘要，防未来改动回灌。
        Assert.IsNotNull(generator.LastRequest, "摘要生成器应收到 summary 输入。");
        Assert.IsFalse(
            generator.LastRequest!.Any(m => m.Content.Contains("stale hidden reasoning", StringComparison.Ordinal)),
            "compact summary 生成输入不得包含 thinking 内容（只取 Content）。");
        Assert.IsFalse(
            result.SummaryMarkdown.Contains("stale hidden reasoning", StringComparison.Ordinal),
            "compact summary 输出不得包含 thinking 内容。");
    }

    [TestMethod]
    public async Task ExtractiveGenerator_FiltersNoiseMessages()
    {
        var generator = new ExtractiveContextCompactionSummaryGenerator();
        var messages = new List<ContextCompactionMessage>
        {
            new("m1", 1, "user", "请把上下文压缩管线修好，项目在 E:\\repo\\app。"),
            new("m2", 2, "agent", "Runtime mode is now Yolo mode; 这是一条系统噪声。"),
            new("m3", 3, "user", "/yolo"),
            new("m4", 4, "agent", $"{RuntimeDispatchMarkers.DuplicateMessagePlaceholder} 不要重复这条。"),
            new("m5", 5, "agent", "已完成 ContextCompactionService.cs:120 的重构。"),
        };

        var summary = await generator.GenerateSummaryAsync(
            new ContextCompactionSummaryRequest("workspace-1", "session-1", "agent-1", messages, "test"));

        StringAssert.Contains(summary, "E:\\repo\\app");
        StringAssert.Contains(summary, "ContextCompactionService.cs:120");
        Assert.IsFalse(summary.Contains("/yolo", StringComparison.OrdinalIgnoreCase), "不应包含 /yolo 噪声。");
        Assert.IsFalse(summary.Contains("duplicate message", StringComparison.OrdinalIgnoreCase), "不应包含 duplicate 占位噪声。");
        Assert.IsFalse(summary.Contains("Runtime mode is now Yolo", StringComparison.OrdinalIgnoreCase), "不应包含 Runtime mode 噪声。");
    }

    [TestMethod]
    public async Task ExtractiveGenerator_PreferenceAndMemoryNotesSections_DoNotShareSnippets()
    {
        var generator = new ExtractiveContextCompactionSummaryGenerator();
        var messages = new List<ContextCompactionMessage>();
        for (var i = 1; i <= 4; i++)
        {
            messages.Add(new ContextCompactionMessage(
                $"u{i}", i * 2 - 1, "user", $"用户偏好 {i}：希望输出使用中文，路径是 E:\\proj\\src\\File{i}.cs。"));
            messages.Add(new ContextCompactionMessage(
                $"a{i}", i * 2, "agent", $"好的，已按偏好处理消息 {i}。"));
        }

        var summary = await generator.GenerateSummaryAsync(
            new ContextCompactionSummaryRequest("workspace-1", "session-1", "agent-1", messages, "test"));

        var preferenceBullets = ExtractSectionBullets(summary, "## 保留的用户偏好和约束");
        var memoryNoteBullets = ExtractSectionBullets(summary, "## Memory Notes");

        Assert.IsTrue(preferenceBullets.Count > 0, "偏好章节应有摘录。");
        Assert.IsTrue(memoryNoteBullets.Count > 0, "Memory Notes 应有结构化事实。");
        var overlap = preferenceBullets.Intersect(memoryNoteBullets, StringComparer.Ordinal).ToList();
        Assert.AreEqual(0, overlap.Count, "偏好章节与 Memory Notes 不应重复同一批 snippets。");
        StringAssert.Contains(summary, "涉及文件");
    }

    [TestMethod]
    public async Task ExtractiveGenerator_ExtractsWindowsAbsolutePaths()
    {
        var generator = new ExtractiveContextCompactionSummaryGenerator();
        var messages = new List<ContextCompactionMessage>
        {
            new("m1", 1, "user", "问题在 E:\\github\\AgentNetworkPlan\\PuddingAgent\\Source\\PuddingRuntime\\Services\\ContextCompactionService.cs。"),
            new("m2", 2, "agent", "好的，我来检查该文件。"),
        };

        var summary = await generator.GenerateSummaryAsync(
            new ContextCompactionSummaryRequest("workspace-1", "session-1", "agent-1", messages, "test"));

        var locationSection = ExtractSectionText(summary, "## 涉及文件和代码位置");
        StringAssert.Contains(
            locationSection,
            "E:\\github\\AgentNetworkPlan\\PuddingAgent\\Source\\PuddingRuntime\\Services\\ContextCompactionService.cs");
    }

    private static List<string> ExtractSectionBullets(string summary, string sectionHeader)
    {
        var lines = summary.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var inSection = false;
        var bullets = new List<string>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                inSection = line.Equals(sectionHeader, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (inSection && line.StartsWith("- ", StringComparison.Ordinal))
                bullets.Add(line);
        }

        return bullets;
    }

    private static string ExtractSectionText(string summary, string sectionHeader)
    {
        var lines = summary.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var inSection = false;
        var sb = new System.Text.StringBuilder();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (line.Equals(sectionHeader, StringComparison.OrdinalIgnoreCase))
                {
                    inSection = true;
                    continue;
                }

                if (inSection)
                    break;
                continue;
            }

            if (inSection)
                sb.AppendLine(line);
        }

                return sb.ToString();
    }
    private sealed class ThrowingSummaryGenerator : IContextCompactionSummaryGenerator
    {
        public Task<string> GenerateSummaryAsync(
            ContextCompactionSummaryRequest request,
            CancellationToken ct = default) =>
            Task.FromException<string>(new InvalidOperationException("summary generation failed"));
    }

    private sealed class CapturingSummaryGenerator : IContextCompactionSummaryGenerator
    {
        public IReadOnlyList<ContextCompactionMessage>? LastRequest { get; private set; }

        public Task<string> GenerateSummaryAsync(
            ContextCompactionSummaryRequest request,
            CancellationToken ct = default)
        {
            LastRequest = request.Messages;
            return Task.FromResult("## 用户目标\n保留早期关键决策。");
        }
    }

    private sealed class FixedSummaryGenerator : IContextCompactionSummaryGenerator
    {
        private readonly string _summary;

        public FixedSummaryGenerator(string summary)
        {
            _summary = summary;
        }

        public Task<string> GenerateSummaryAsync(
            ContextCompactionSummaryRequest request,
            CancellationToken ct = default) =>
            Task.FromResult(_summary);
    }
}
