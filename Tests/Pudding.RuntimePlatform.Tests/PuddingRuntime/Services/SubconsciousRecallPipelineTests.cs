using System.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using PuddingCode.Agents;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingMemoryEngine.Services;
using PuddingRuntime.Services.Skills;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;
using PuddingRuntime.Services;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class SubconsciousRecallPipelineTests
{
    [TestMethod]
    public async Task RunAsync_PassesWorkspaceIdToMemoryRecall()
    {
        var recall = new RecordingMemoryRecallService();
        var llm = new StaticMemoryLlmClient("""{"need_recall":true,"relevant_ids":[1],"reason":"test"}""");
        var pipeline = new SubconsciousRecallPipeline(
            recall,
            llm,
            NullLogger<SubconsciousRecallPipeline>.Instance);

        var result = await pipeline.RunAsync(
            "继续 回顾 上次 讨论",
            workspaceId: "default",
            agentInstanceId: "agent-1",
            isFirstMessage: false,
            CancellationToken.None);

        Assert.AreEqual("default", recall.LastWorkspaceId);
        Assert.AreEqual("agent-1", recall.LastAgentInstanceId);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result));
    }

    [TestMethod]
    public async Task RunAsync_DropsCoveredHashes_BeforeInjectingAugmentContent()
    {
        // P1-2 T5：构造 covered hash 的 SearchHit → 不进注入内容（covered 过滤）。
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = CreateOptions(connection);
        await using (var db = new MemoryDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.CompactionCoverageManifests.Add(new CompactionCoverageManifestEntity
            {
                CompactionId = "compaction-t5",
                SessionId = "agent-1",
                SourceGeneration = 0,
                TargetGeneration = 1,
                SourceMessageIds = """["msg-covered"]""",
                SourceHashes = """["covered-hash"]""",
            });
            await db.SaveChangesAsync();
        }

        var recall = new RecordingMemoryRecallService(
            new RecalledMemory
            {
                Snippet = "被压缩覆盖的旧消息原文片段。",
                RelevanceScore = 0.95,
                Source = "chunk-vector",
                SourceId = "chunk:s-1:c-1",
                SourceMessageId = "msg-covered",
                CanonicalContentHash = "covered-hash",
            },
            new RecalledMemory
            {
                Snippet = "未覆盖的活跃消息片段。",
                RelevanceScore = 0.9,
                Source = "chunk-vector",
                SourceId = "chunk:s-1:c-2",
                SourceMessageId = "msg-active",
                CanonicalContentHash = "active-hash",
            });
        var llm = new StaticMemoryLlmClient("""{"need_recall":true,"relevant_ids":[1,2],"reason":"test"}""");
        var pipeline = new SubconsciousRecallPipeline(
            recall,
            llm,
            NullLogger<SubconsciousRecallPipeline>.Instance,
            memoryDbFactory: new ConversationMemoryFactory(new TestMemoryDbContextFactory(options)));

        var result = await pipeline.RunAsync(
            "继续 回顾 上次 讨论",
            workspaceId: "default",
            agentInstanceId: "agent-1",
            isFirstMessage: false,
            CancellationToken.None);

        Assert.IsFalse(string.IsNullOrWhiteSpace(result));
        StringAssert.Contains(result, "未覆盖的活跃消息片段。");
        Assert.DoesNotContain("被压缩覆盖的旧消息原文片段。", result!, "covered hash 片段不应进入注入内容。");
    }

    [TestMethod]
    public async Task RunAsync_DeduplicatesSameSourceHash_WithinOneRound()
    {
        // P1-2 T5：同一 source hash 的多个 chunk 同轮只注入 1 条（Score 高者优先）。
        var recall = new RecordingMemoryRecallService(
            new RecalledMemory
            {
                Snippet = "同一消息的第一块。",
                RelevanceScore = 0.95,
                Source = "chunk-vector",
                SourceId = "chunk:s-1:c-1",
                SourceMessageId = "msg-1",
                CanonicalContentHash = "same-hash",
            },
            new RecalledMemory
            {
                Snippet = "同一消息的第二块。",
                RelevanceScore = 0.6,
                Source = "chunk-vector",
                SourceId = "chunk:s-1:c-2",
                SourceMessageId = "msg-1",
                CanonicalContentHash = "same-hash",
            });
        var llm = new StaticMemoryLlmClient("""{"need_recall":true,"relevant_ids":[1,2],"reason":"test"}""");
        var pipeline = new SubconsciousRecallPipeline(
            recall,
            llm,
            NullLogger<SubconsciousRecallPipeline>.Instance);

        var result = await pipeline.RunAsync(
            "继续 回顾 上次 讨论",
            workspaceId: "default",
            agentInstanceId: "agent-1",
            isFirstMessage: false,
            CancellationToken.None);

        Assert.IsFalse(string.IsNullOrWhiteSpace(result));
        StringAssert.Contains(result, "同一消息的第一块。");
        Assert.DoesNotContain("同一消息的第二块。", result!, "同轮 hash 去重：同 source 只注入 1 条。");
    }

    [TestMethod]
    public async Task RunAsync_NoOpCompatible_WhenNoMemoryDbFactory()
    {
        // P1-2 T5：无 factory（_coverageFilter=null）时 covered 过滤 no-op——covered hash 片段仍注入、不抛异常。
        var recall = new RecordingMemoryRecallService(
            new RecalledMemory
            {
                Snippet = "covered 片段（无 factory 时不应被过滤）。",
                RelevanceScore = 0.9,
                Source = "chunk-vector",
                SourceId = "chunk:s-1:c-1",
                SourceMessageId = "msg-covered",
                CanonicalContentHash = "covered-hash",
            });
        var llm = new StaticMemoryLlmClient("""{"need_recall":true,"relevant_ids":[1],"reason":"test"}""");
        var pipeline = new SubconsciousRecallPipeline(
            recall,
            llm,
            NullLogger<SubconsciousRecallPipeline>.Instance);

        var result = await pipeline.RunAsync(
            "继续 回顾 上次 讨论",
            workspaceId: "default",
            agentInstanceId: "agent-1",
            isFirstMessage: false,
            CancellationToken.None);

        Assert.IsFalse(string.IsNullOrWhiteSpace(result));
        StringAssert.Contains(result, "covered 片段（无 factory 时不应被过滤）。");
    }

    private const string Query = "alpha beta gamma";
    private const string Answer = """{"need_recall":true,"relevant_ids":[2]}""";

    private static RecordingMemoryRecallService Scored(double score) => new(
        Enumerable.Range(1, 4).Select(i => new RecalledMemory
        {
            Snippet = $"candidate-{i}",
            RelevanceScore = score / i,
        }).ToArray());

    private static IConfiguration Settings(params (string Name, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(
            pair => "Subconscious:Recall:" + pair.Name, pair => (string?)pair.Value)).Build();

    private static SubconsciousRecallPipeline Create(RecordingMemoryRecallService recall,
        StaticMemoryLlmClient llm, IConfiguration? configuration = null, PuddingDataPaths? paths = null,
        ILogger<SubconsciousRecallPipeline>? logger = null) =>
        new(recall, llm, logger ?? NullLogger<SubconsciousRecallPipeline>.Instance,
            summaryStore: paths is null ? null : new SessionSummaryStore(paths),
            configuration: configuration, dataPaths: paths);

    [TestMethod]
    public async Task Heartbeat_BypassesBeforeStateAndCache()
    {
        var recall = Scored(0.6);
        var llm = new StaticMemoryLlmClient(Answer);
        var pipeline = Create(recall, llm);
        Task<string?> Beat() => pipeline.RunAsync(Query, "ws", "agent", false, default, "system", "heartbeat");

        Assert.IsNull(await Beat()); // 预热 JIT
        var sw = Stopwatch.StartNew();
        var result = await Beat();
        sw.Stop();
        Assert.IsNull(result);
        Console.WriteLine($"heartbeat short-circuit: {sw.Elapsed.TotalMilliseconds:F4} ms");
        Assert.IsLessThan(5d, sw.Elapsed.TotalMilliseconds);
        Assert.AreEqual(0, recall.Calls);
        Assert.AreEqual(0, llm.Calls);

        Assert.IsNotNull(await pipeline.RunAsync(Query, "ws", "agent", false, default, "user", "heartbeat"));
        Assert.IsNull(await Beat()); // 同正文已有缓存时依然短接
        Assert.AreEqual(1, recall.Calls);
        Assert.AreEqual(1, llm.Calls);
    }

    [TestMethod]
    public async Task Heartbeat_PreservesLastTopicEvenOnFirstTurn()
    {
        var recall = Scored(0.1);
        var llm = new StaticMemoryLlmClient(Answer);
        var pipeline = Create(recall, llm);
        Assert.IsNull(await pipeline.RunAsync(Query, "ws", "agent", false, default));
        const string next = "delta epsilon zeta";
        Assert.IsNull(await pipeline.RunAsync(next, "ws", "agent", true, default, "system", "heartbeat"));
        Assert.IsNotNull(await pipeline.RunAsync(next, "ws", "agent", false, default));
        Assert.AreEqual(2, recall.Calls);
        Assert.AreEqual(1, llm.Calls);
        StringAssert.Contains(llm.Prompt, "强制");
    }

    [TestMethod]
    public async Task AssembleAsync_PassesBothSourceFields()
    {
        using var temp = new SummaryRoot();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var recall = Scored(0.9);
        var memory = Mock.Of<IMemoryEngine>();
        var packages = new AgentSkillPackageRegistry();
        var skills = new SkillRuntime([], new SandboxExecutor(NullLogger<SandboxExecutor>.Instance),
            NullLogger<SkillRuntime>.Instance);
        var prompt = new SystemPromptBuilder(memory, skills, packages, NullLogger<SystemPromptBuilder>.Instance,
            new StartupEnvironmentInfo(), dataPaths: temp.Paths);
        var pipeline = new ContextPipeline(memory, skills, packages, prompt, cache, new ContextAssemblyStore(),
            NullLogger<ContextPipeline>.Instance, Mock.Of<IExecutionEnvironmentProvider>(),
            dataPaths: temp.Paths, subconsciousRecallPipeline: Create(recall, new StaticMemoryLlmClient(Answer)));
        var request = new ContextRequest
        {
            Template = new AgentTemplateDefinition
            {
                TemplateId = "tpl", Name = "Agent", TemplateType = AgentTemplateType.Task,
                SystemPrompt = "Test", Runtime = new RuntimeProfile { MaxContextTokens = 16000 }
            },
            WorkspaceId = "ws", AgentInstanceId = "agent", AgentTemplateId = "tpl", SessionId = "session",
            UserMessage = Query, InboundSourceKind = "system", InboundSourceId = "heartbeat",
        };
        await pipeline.AssembleAsync(request, default);
        Assert.AreEqual(0, recall.Calls);
        await pipeline.AssembleAsync(request with { InboundSourceId = "scheduler" }, default);
        Assert.AreEqual(1, recall.Calls);
    }

    [TestMethod]
    [DataRow("── 系统心跳 ──\n继续处理当前未完成的任务")]
    [DataRow("alpha beta!!")]
    [DataRow("【任务回执】本次执行的工作已经全部完成")]
    [DataRow("状态确认：当前任务已经进入待验收状态")]
    [DataRow("[pudding-message type=message id=previous from=system:status]\r\n收到")]
    [DataRow("""{"schema":"pudding-message","message_id":"previous","context":{"text":"知道了"}}""")]
    public async Task Shortcuts_PreserveTopicAndNoRecallCount(string text)
    {
        var recall = Scored(0.1);
        var llm = new StaticMemoryLlmClient(Answer);
        var pipeline = Create(recall, llm);
        for (var n = 0; n < 4; n++)
            Assert.IsNull(await pipeline.RunAsync(Query, "ws", "agent", false, default));

        foreach (var first in new[] { true, false })
            Assert.IsNull(await pipeline.RunAsync(text, "ws", "agent", first, default));
        Assert.AreEqual(4, recall.Calls);
        Assert.IsNull(await pipeline.RunAsync(Query, "ws", "agent", false, default));
        Assert.AreEqual(0, llm.Calls, "短接改写话题或增加未召回计数会提前触发强制召回");
        Assert.IsNotNull(await pipeline.RunAsync(Query, "ws", "agent", false, default));
        Assert.AreEqual(1, llm.Calls, "首轮短接不能清零原有计数");
    }

    [TestMethod]
    [DataRow(0.78, Query, 0, 3)]
    [DataRow(0.24, Query, 0, 0)]
    [DataRow(0.25, Query, 1, 1)]
    [DataRow(0.77, Query, 1, 1)]
    [DataRow(0.01, "上次", 0, 3)]
    [DataRow(0.01, "还记得吗", 0, 3)]
    [DataRow(0.01, """{"schema":"pudding-message","context":{"text":"继续"}}""", 0, 3)]
    public async Task Confidence_SelectsTopThreeSkipsOrJudges(double score, string text, int flashCalls, int count)
    {
        var recall = Scored(score);
        var llm = new StaticMemoryLlmClient(Answer);
        var pipeline = Create(recall, llm);
        var result = await pipeline.RunAsync(text, "ws", "agent", false, default);
        Assert.AreEqual(1, recall.Calls);
        Assert.IsFalse(string.IsNullOrWhiteSpace(recall.Query));
        Assert.AreEqual(flashCalls, llm.Calls);
        Assert.AreEqual(count, result?.Split("candidate-").Length - 1 ?? 0);
        if (count > 0) StringAssert.Contains(result!, "candidate-2");
        if (count == 3) StringAssert.Contains(result!, "candidate-3");
    }

    [TestMethod]
    public async Task Configuration_ChangesReceiptAndConfidenceGates()
    {
        var recall = Scored(0.6);
        var llm = new StaticMemoryLlmClient(Answer);
        var pipeline = Create(recall, llm, Settings(("HighThreshold", "0.55"), ("ReceiptPrefixes:0", "ACK:")));
        Assert.IsNull(await pipeline.RunAsync("ACK: " + Query, "ws", "agent", false, default));
        Assert.AreEqual(0, recall.Calls);
        Assert.IsNotNull(await pipeline.RunAsync(Query, "ws", "agent", false, default));
        var strict = Create(recall, llm, Settings(("LowThreshold", "0.65")));
        Assert.IsNull(await strict.RunAsync(Query, "ws", "agent", false, default));
        Assert.AreEqual(2, recall.Calls);
        Assert.AreEqual(0, llm.Calls);
    }

    [TestMethod]
    [DataRow(1.7, 0)]
    [DataRow(1.0, 1)]
    public async Task ProductionRrf_UsesFixedDualSourceCeiling(double weight, int calls)
    {
        var recall = Scored(weight / 61);
        recall.Stats = new RecallHitStats { LibraryHits = 4, VectorHits = weight > 1 ? 4 : 0 };
        var llm = new StaticMemoryLlmClient(Answer);
        Assert.IsNotNull(await Create(recall, llm).RunAsync(Query, "ws", "agent", false, default));
        Assert.AreEqual(calls, llm.Calls);
    }

    [TestMethod]
    public async Task Flash_StaticPrefixSurvivesTopicChange()
    {
        var llm = new StaticMemoryLlmClient(Answer);
        var pipeline = Create(Scored(0.5), llm);
        await pipeline.RunAsync(Query, "ws", "agent", false, default);
        var first = llm.Prompt;
        var question = first.IndexOf("## 用户当前问题", StringComparison.Ordinal);
        var rules = first.IndexOf("## 判断规则", StringComparison.Ordinal);
        var format = first.IndexOf("## 输出格式", StringComparison.Ordinal);
        var results = first.IndexOf("## 搜索结果", StringComparison.Ordinal);
        Assert.IsTrue(0 < rules && rules < format && format < question && question < results);
        StringAssert.Contains(first[..question], "relevant_ids");
        StringAssert.Contains(first[question..results], Query);
        StringAssert.Contains(first[results..], "candidate-1");

        await pipeline.RunAsync("delta epsilon zeta", "ws", "agent", false, default);
        Assert.AreEqual(2, llm.Calls);
        StringAssert.StartsWith(llm.Prompt, first[..question].TrimEnd());
        StringAssert.Contains(llm.Prompt, "强制");
    }

    [TestMethod]
    [DataRow("search", 0.9, 500, false)]
    [DataRow("flash", 0.65, 2000, true)]
    [DataRow("flash", 0.3, 100, false)]
    public async Task Budget_BoundsNonCooperativeWorkAndLogsTimeout(
        string stage, double score, int expectedMs, bool fallback)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recall = Scored(score);
        var llm = new StaticMemoryLlmClient(Answer);
        if (stage == "search") recall.Block = gate.Task;
        else llm.Block = gate.Task;
        var logger = new Mock<ILogger<SubconsciousRecallPipeline>>();
        var config = expectedMs == 100 ? Settings(("FlashTimeoutMs", "100")) : null;
        var pipeline = Create(recall, llm, config, logger: logger.Object);
        var sw = Stopwatch.StartNew();
        string? result;
        try
        {
            result = await pipeline.RunAsync(Query, "ws", "agent", false, default)
                .WaitAsync(TimeSpan.FromMilliseconds(expectedMs + 1500));
        }
        finally { gate.TrySetResult(); }
        sw.Stop();
        Assert.IsInRange(expectedMs - 30L, expectedMs + 1000L, sw.ElapsedMilliseconds);
        Assert.AreEqual(stage == "search" ? 0 : 1, llm.Calls);
        Assert.IsTrue((stage == "search" ? recall.Token : llm.Token).IsCancellationRequested);
        Assert.IsTrue(logger.Invocations.Any(i => i.Method.Name == "Log"
            && i.Arguments[2]?.ToString() == $"subconscious_recall.timeout stage={stage} budget_ms={expectedMs}"));
        if (fallback)
        {
            Assert.IsNotNull(result);
            StringAssert.Contains(result, "candidate-1");
            StringAssert.Contains(result, "candidate-2");
            Assert.DoesNotContain("candidate-3", result);
            Assert.AreNotEqual(recall.Token, llm.Token);
            Assert.IsFalse(recall.Token.IsCancellationRequested);
            // 超时产物不能污染 30 秒正常缓存。
            var retried = await pipeline.RunAsync(Query, "ws", "agent", false, default);
            Assert.IsNotNull(retried);
            Assert.DoesNotContain("candidate-1", retried);
            Assert.AreEqual(2, llm.Calls);
        }
        else Assert.IsNull(result);
    }

    [TestMethod]
    public async Task ProviderTimeout_UsesSameFlashFallback()
    {
        var llm = new StaticMemoryLlmClient(Answer) { Block = Task.FromException(new TimeoutException()) };
        var pipeline = Create(Scored(0.7), llm);
        var result = await pipeline.RunAsync(Query, "ws", "agent", false, default);
        Assert.IsNotNull(result);
        Assert.AreEqual(2, result.Split("candidate-").Length - 1);
    }

    [TestMethod]
    public async Task SearchTimeout_OnlyUsesCompletedHighScoringSummaries()
    {
        using var temp = new SummaryRoot();
        for (var i = 0; i < 3; i++)
            File.WriteAllText(Path.Combine(temp.Day, $"{i}.summary.md"), $"{Query} summary-{i}");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recall = Scored(0.9);
        recall.Block = gate.Task;
        var llm = new StaticMemoryLlmClient(Answer);
        var pipeline = Create(recall, llm, Settings(("SearchTimeoutMs", "250")), temp.Paths);
        try
        {
            var result = await pipeline.RunAsync(Query, "ws", "agent", false, default)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsNotNull(result);
            Assert.AreEqual(2, result.Split("summary-").Length - 1);
            Assert.DoesNotContain("candidate-", result);
            Assert.AreEqual(0, llm.Calls);
        }
        finally { gate.TrySetResult(); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CallerCancellation_Propagates(bool duringSearch)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recall = Scored(0.6);
        var llm = new StaticMemoryLlmClient(Answer);
        if (duringSearch) recall.Block = gate.Task;
        else llm.Block = gate.Task;
        var pipeline = Create(recall, llm);
        using var cts = new CancellationTokenSource();
        try
        {
            var pending = pipeline.RunAsync(Query, "ws", "agent", false, cts.Token);
            await (duringSearch ? recall.Started : llm.Started).Task.WaitAsync(TimeSpan.FromSeconds(2));
            await cts.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        }
        finally { gate.TrySetResult(); }
    }

    [TestMethod]
    public async Task DailySummary_ReusesFilesAcrossQueriesAndRefreshesOnDirectoryChange()
    {
        using var temp = new SummaryRoot();
        var file = Path.Combine(temp.Day, "01.summary.md");
        File.WriteAllText(file, "alpha beta gamma delta omega old-content");
        var pipeline = Create(Scored(0.01), new StaticMemoryLlmClient(Answer), paths: temp.Paths);
        var first = await pipeline.RunAsync(Query, "ws", "agent", false, default);
        StringAssert.Contains(first!, "old-content");

        // 换查询绕开结果缓存。持有独占句柄时若二次读取，文件会不可用。
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var second = await pipeline.RunAsync("alpha beta delta", "ws", "agent", false, default);
            StringAssert.Contains(second!, "old-content");
        }
        File.WriteAllText(file, "alpha beta omega new-content");
        Directory.SetLastWriteTimeUtc(temp.Day, Directory.GetLastWriteTimeUtc(temp.Day).AddSeconds(5));
        var third = await pipeline.RunAsync("alpha beta omega", "ws", "agent", false, default);
        StringAssert.Contains(third!, "new-content");
        Assert.DoesNotContain("old-content", third!);
    }

    private sealed class SummaryRoot : IDisposable
    {
        public PuddingDataPaths Paths { get; } =
            PuddingDataPaths.FromRoot(Directory.CreateTempSubdirectory("eff1-").FullName);
        public string Day => Directory.CreateDirectory(
            Paths.AgentInstanceSessionSummaryDayRoot("agent", "2026-12-24")).FullName;

        public void Dispose() => Directory.Delete(Paths.DataRoot, recursive: true);
    }

    private static DbContextOptions<MemoryDbContext> CreateOptions(SqliteConnection connection) =>
        new DbContextOptionsBuilder<MemoryDbContext>()
            .UseSqlite(connection)
            .Options;

    private sealed class RecordingMemoryRecallService : IMemoryRecallService
    {
        private readonly IReadOnlyList<RecalledMemory> _items;

        public RecordingMemoryRecallService(params RecalledMemory[] items)
        {
            // 无显式 items 时保留既有测试默认召回（Source=fact，无 hash，不触发 T5 过滤）。
            _items = items.Length > 0
                ? items
                : [new RecalledMemory
                {
                    Snippet = "用户上次讨论了 compact 后的 Session 切换和消息吞掉问题。",
                    RelevanceScore = 0.95,
                    Source = "fact",
                    SourceId = "fact-1",
                }];
        }

        public int Calls { get; private set; }
        public string? Query { get; private set; }
        public RecallHitStats Stats { get; set; } = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Block { get; set; }
        public CancellationToken Token { get; private set; }
        public string? LastWorkspaceId { get; private set; }
        public string? LastAgentInstanceId { get; private set; }

        public async Task<MemoryRecallResult> RecallAsync(
            string query,
            string workspaceId,
            string? agentInstanceId = null,
            IReadOnlyList<string>? recentContext = null,
            int topK = 10,
            CancellationToken ct = default)
        {
            Calls++;
            Query = query;
            LastWorkspaceId = workspaceId;
            LastAgentInstanceId = agentInstanceId;
            Token = ct;
            Started.TrySetResult();
            if (Block is not null) await Block;
            return new MemoryRecallResult { Items = _items, HitStats = Stats };
        }

        public Task<MemoryRecallStatus> GetStatusAsync(string workspaceId, CancellationToken ct = default)
            => Task.FromResult(new MemoryRecallStatus());
    }

    private sealed class StaticMemoryLlmClient(string response) : IMemoryLlmClient
    {
        public Task<MemoryClassification> ClassifyAsync(string messageText, CancellationToken ct = default)
            => Task.FromResult(new MemoryClassification(false, 0, 1, null, null));

        public Task<string?> SummarizeAsync(IReadOnlyList<string> memoryContents, CancellationToken ct = default)
            => Task.FromResult<string?>(null);

        public Task<MemoryQueryIntent?> ParseIntentAsync(string userMessage, CancellationToken ct = default)
            => Task.FromResult<MemoryQueryIntent?>(null);

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Block { get; set; }
        public int Calls { get; private set; }
        public string Prompt { get; private set; } = "";
        public CancellationToken Token { get; private set; }

        public async Task<string> ChatAsync(
            string systemPrompt,
            string userMessage,
            IReadOnlyList<object>? tools = null,
            CancellationToken ct = default)
        {
            Calls++;
            Prompt = userMessage;
            Token = ct;
            Started.TrySetResult();
            if (Block is not null) await Block;
            return response;
        }
    }

    private sealed class TestMemoryDbContextFactory(DbContextOptions<MemoryDbContext> options) : IDbContextFactory<MemoryDbContext>
    {
        public MemoryDbContext CreateDbContext() => new(options);

        public Task<MemoryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
