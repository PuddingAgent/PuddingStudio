using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Observability;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class AgentDiagnosticsToolTests
{
    [TestMethod]
    public async Task ContextHealth_ReturnsHealthSnapshotAlignedWithContract()
    {
        var resolver = new FakeContextCapacityResolver
        {
            Capacity = new ResolvedContextCapacity(200_000, 8_192, 128_000),
        };
        var compaction = new FakeContextCompactionService
        {
            Health = new ContextHealthSnapshot(
                "session-1", 50_000, 200_000, 180_000, 130_000, 0.277,
                ContextHealthState.Healthy, false, false, false),
        };
        var tool = CreateTool(resolver, compaction, out var provider);
        using (provider)
        {
            var result = await ExecuteAsync(
                tool,
                """{"action":"context_health"}""",
                sessionId: "session-1",
                workspaceId: "default",
                agentInstanceId: "agent-a");

            Assert.IsTrue(result.Success, result.Error);
            Assert.AreEqual("default", resolver.LastWorkspaceId);
            Assert.AreEqual("agent-a", resolver.LastAgentId);
            Assert.AreEqual("session-1", compaction.LastSessionId);
            Assert.AreEqual(200_000, compaction.LastContextWindowTokens);
            Assert.AreEqual(8_192, compaction.LastMaxOutputTokens);
            Assert.AreEqual(128_000, compaction.LastMaxInputTokens);

            using var doc = JsonDocument.Parse(result.Output);
            var root = doc.RootElement;
            Assert.AreEqual("session-1", root.GetProperty("sessionId").GetString());
            Assert.AreEqual("Healthy", root.GetProperty("state").GetString());
            Assert.AreEqual(50_000, root.GetProperty("usedTokens").GetInt32());
            Assert.AreEqual(200_000, root.GetProperty("contextWindowTokens").GetInt32());
            Assert.AreEqual(180_000, root.GetProperty("effectiveWindowTokens").GetInt32());
            Assert.AreEqual(130_000, root.GetProperty("remainingTokens").GetInt32());
            Assert.IsTrue(root.GetProperty("usageRatio").GetDouble() > 0.2);
        }
    }

    /// <summary>
    /// 2026-09-22 超限事故可见性回归：context_health 必须同时输出门禁比率（分母 = 有效输入窗口）
    /// 与门禁阈值常量，否则「usageRatio=0.609 看似宽松、gateRatio=1.0041 实际已超限」这类
    /// 观测盲点无法从诊断输出里看出。
    /// </summary>
    [TestMethod]
    public async Task ContextHealth_OutputCarriesGateRatioAndGateThresholds()
    {
        var resolver = new FakeContextCapacityResolver
        {
            Capacity = new ResolvedContextCapacity(200_000, 8_192, 128_000),
        };
        var compaction = new FakeContextCompactionService
        {
            Health = new ContextHealthSnapshot(
                "session-1", 609_305, 1_000_000, 606_784, 0, 0.609305,
                ContextHealthState.Blocking, true, true, true, GateRatio: 1.00415),
        };
        var tool = CreateTool(resolver, compaction, out var provider);
        using (provider)
        {
            var result = await ExecuteAsync(
                tool,
                """{"action":"context_health"}""",
                sessionId: "session-1",
                workspaceId: "default",
                agentInstanceId: "agent-a");

            Assert.IsTrue(result.Success, result.Error);
            using var doc = JsonDocument.Parse(result.Output);
            var root = doc.RootElement;

            Assert.AreEqual(0.609305, root.GetProperty("usageRatio").GetDouble(), 1e-6);
            Assert.AreEqual(1.00415, root.GetProperty("gateRatio").GetDouble(), 1e-6);
            Assert.IsGreaterThan(
                root.GetProperty("usageRatio").GetDouble(),
                root.GetProperty("gateRatio").GetDouble());

            var thresholds = root.GetProperty("gateThresholds");
            Assert.AreEqual(0.60, thresholds.GetProperty("warning").GetDouble(), 1e-9);
            Assert.AreEqual(0.75, thresholds.GetProperty("unhealthy").GetDouble(), 1e-9);
            Assert.AreEqual(
                ContextCompactionDefaults.TriggerRatio,
                thresholds.GetProperty("trigger").GetDouble(),
                1e-9);
            Assert.AreEqual(0.92, thresholds.GetProperty("blocking").GetDouble(), 1e-9);
        }
    }

    [TestMethod]
    public async Task ContextHealth_MissingAgentIdentity_ReturnsError()
    {
        var resolver = new FakeContextCapacityResolver();
        var compaction = new FakeContextCompactionService();
        var tool = CreateTool(resolver, compaction, out var provider);
        using (provider)
        {
            var result = await ExecuteAsync(
                tool,
                """{"action":"context_health"}""",
                sessionId: "session-1",
                workspaceId: null,
                agentInstanceId: null);

            using var doc = JsonDocument.Parse(result.Output);
            StringAssert.Contains(
                doc.RootElement.GetProperty("error").GetString()!,
                "session_id, workspace_id, and agent_instance_id are required");
            Assert.IsNull(resolver.LastWorkspaceId);
        }
    }

    [TestMethod]
    public async Task ContextHealth_UnresolvableCapacity_ReturnsError()
    {
        var resolver = new FakeContextCapacityResolver
        {
            Capacity = null,
        };
        var compaction = new FakeContextCompactionService();
        var tool = CreateTool(resolver, compaction, out var provider);
        using (provider)
        {
            var result = await ExecuteAsync(
                tool,
                """{"action":"context_health"}""",
                sessionId: "session-1",
                workspaceId: "default",
                agentInstanceId: "agent-a");

            using var doc = JsonDocument.Parse(result.Output);
            StringAssert.Contains(
                doc.RootElement.GetProperty("error").GetString()!,
                "Unable to resolve the context window capacity");
        }
    }

    [TestMethod]
    public async Task ContextHealth_MissingServices_ReturnsGracefulError()
    {
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: null,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        var result = await ExecuteAsync(
            tool,
            """{"action":"context_health"}""",
            sessionId: "session-1",
            workspaceId: "default",
            agentInstanceId: "agent-a");

        using var doc = JsonDocument.Parse(result.Output);
        StringAssert.Contains(
            doc.RootElement.GetProperty("error").GetString()!,
            "services are not available");
    }

    [TestMethod]
    public async Task Diagnose_PartialDataSources_ReportsUnknownWithCoverageAndSkipReasons()
    {
        // 只有上下文维度可解析：活动流、缓存、子代理全都不可用。
        // 契约：不得因此声称健康，且必须把「覆盖不完整」与「跳过了哪些检查」如实报出来。
        var resolver = new FakeContextCapacityResolver
        {
            Capacity = new ResolvedContextCapacity(200_000, 8_192, 128_000),
        };
        var compaction = new FakeContextCompactionService
        {
            Health = new ContextHealthSnapshot(
                "session-1", 50_000, 200_000, 180_000, 130_000, 0.277,
                ContextHealthState.Healthy, false, false, false),
        };
        var tool = CreateTool(resolver, compaction, out var provider);
        using (provider)
        {
            var result = await ExecuteAsync(tool, """{"action":"diagnose"}""");

            Assert.IsTrue(result.Success, result.Error);

            using var doc = JsonDocument.Parse(result.Output);
            var root = doc.RootElement;

            Assert.AreEqual("unknown", root.GetProperty("verdict").GetString());

            var coverage = root.GetProperty("coverage");
            Assert.AreEqual("partial", coverage.GetProperty("scope").GetString());
            Assert.AreEqual("available", coverage.GetProperty("context").GetString());
            Assert.AreEqual("unavailable", coverage.GetProperty("cache").GetString());
            Assert.AreEqual("unavailable", coverage.GetProperty("activity").GetString());
            Assert.AreEqual("unavailable", coverage.GetProperty("subagent").GetString());

            var codes = root.GetProperty("findings").EnumerateArray()
                .Select(f => f.GetProperty("code").GetString())
                .ToList();
            CollectionAssert.Contains(codes, "source.unavailable");
            CollectionAssert.Contains(codes, "coverage.partial");

            Assert.IsTrue(
                root.GetProperty("checks_skipped").GetArrayLength() > 0,
                "跳过的检查必须带原因，不能静默省略");

            // 观测窗口必须如实回报 unknown，而不是编造一个时间范围。
            Assert.AreEqual(
                "unknown",
                root.GetProperty("observation_window").GetProperty("window_start_utc").GetString());
        }
    }

    [TestMethod]
    public async Task Diagnose_UnknownActionMessageListsDiagnose()
    {
        var resolver = new FakeContextCapacityResolver();
        var compaction = new FakeContextCompactionService();
        var tool = CreateTool(resolver, compaction, out var provider);
        using (provider)
        {
            var result = await ExecuteAsync(tool, """{"action":"nope"}""");

            using var doc = JsonDocument.Parse(result.Output);
            StringAssert.Contains(
                doc.RootElement.GetProperty("error").GetString()!,
                "diagnose");
        }
    }

    // ── runtime_identity：部署核实（P2）────────────────────────────

    [TestMethod]
    public async Task RuntimeIdentity_ReportsLoadedAssembliesWithHashVerifiableOnDisk()
    {
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: null,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        var result = await ExecuteAsync(tool, """{"action":"runtime_identity"}""");

        Assert.IsTrue(result.Success, result.Error);

        using var doc = JsonDocument.Parse(result.Output);
        var root = doc.RootElement;

        Assert.AreEqual(Environment.ProcessId, root.GetProperty("process").GetProperty("pid").GetInt32());
        Assert.IsFalse(
            string.IsNullOrWhiteSpace(root.GetProperty("runtime").GetProperty("framework").GetString()));

        var runtimeAssembly = typeof(AgentDiagnosticsTool).Assembly;
        var runtimeEntry = root.GetProperty("assemblies").EnumerateArray()
            .Single(a => a.GetProperty("role").GetString() == "runtime");

        Assert.AreEqual(runtimeAssembly.GetName().Name, runtimeEntry.GetProperty("name").GetString());

        var location = runtimeEntry.GetProperty("location").GetString();
        Assert.AreEqual(runtimeAssembly.Location, location);

        // 哈希必须与磁盘字节一一对应，否则「核实部署到底加载了哪份产物」这句话没有意义。
        using var stream = File.OpenRead(location!);
        var expectedHash = Convert.ToHexString(SHA256.HashData(stream));
        var file = runtimeEntry.GetProperty("file");
        Assert.AreEqual(expectedHash, file.GetProperty("sha256").GetString());
        Assert.AreEqual(new FileInfo(location!).Length, file.GetProperty("bytes").GetInt64());

        // MVID / InformationalVersion 必须报出来，且 MVID 形状可判别（Guid "D" 格式）。
        var mvid = runtimeEntry.GetProperty("mvid").GetString();
        Assert.AreEqual(runtimeAssembly.ManifestModule.ModuleVersionId.ToString("D"), mvid);
        Assert.AreEqual(36, mvid!.Length);
        Assert.IsFalse(
            string.IsNullOrWhiteSpace(runtimeEntry.GetProperty("informationalVersion").GetString()));
    }

    [TestMethod]
    public async Task RuntimeIdentity_TargetFile_ReportsHashMatchingDiskBytes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pd-runtime-identity-{Guid.NewGuid():N}.bin");
        var payload = new byte[4096];
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i % 251);
        await File.WriteAllBytesAsync(path, payload);

        try
        {
            var services = new ServiceCollection();
            using var provider = services.BuildServiceProvider();
            var tool = new AgentDiagnosticsTool(
                activitySink: null,
                scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

            var result = await ExecuteAsync(
                tool,
                $$"""{"action":"runtime_identity","assembly_path":{{JsonSerializer.Serialize(path)}}}""");

            Assert.IsTrue(result.Success, result.Error);

            using var doc = JsonDocument.Parse(result.Output);
            var target = doc.RootElement.GetProperty("target");
            Assert.IsNull(
                target.GetProperty("error").GetString(),
                "an existing target file must not be reported as an error");

            var file = target.GetProperty("file");
            Assert.AreEqual(
                Convert.ToHexString(SHA256.HashData(payload)),
                file.GetProperty("sha256").GetString());
            Assert.AreEqual(payload.Length, file.GetProperty("bytes").GetInt64());
            Assert.IsTrue(
                string.Equals(
                    Path.GetFullPath(path),
                    file.GetProperty("path").GetString(),
                    StringComparison.OrdinalIgnoreCase),
                "the target must be reported with its on-disk full path");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task RuntimeIdentity_MissingTargetPath_ReportsErrorWithoutInventingIdentity()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pd-missing-{Guid.NewGuid():N}.bin");
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: null,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        var result = await ExecuteAsync(
            tool,
            $$"""{"action":"runtime_identity","assembly_path":{{JsonSerializer.Serialize(path)}}}""");

        Assert.IsTrue(result.Success, result.Error);

        using var doc = JsonDocument.Parse(result.Output);
        var target = doc.RootElement.GetProperty("target");
        Assert.AreEqual("file not found or unreadable", target.GetProperty("error").GetString());
        Assert.AreEqual(
            JsonValueKind.Null,
            target.GetProperty("file").ValueKind,
            "a missing file must not be described with invented size or hash");
    }

    [TestMethod]
    public async Task RuntimeIdentity_DoesNotEchoSecretsOrEnvironmentVariables()
    {
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: null,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        var result = await ExecuteAsync(tool, """{"action":"runtime_identity"}""");

        Assert.IsTrue(result.Success, result.Error);

        var scannable = RemoveExternallyAuthoredText(result.Output);

        // 阳性对照：剥离后必须仍是完整诊断输出。若这里退化成空对象，
        // 下面的循环会因为「什么都没扫到」而永久变绿——那才是真正的失控。
        StringAssert.Contains(scannable, "\"assemblies\"");
        StringAssert.Contains(scannable, "\"vocabulary\"");

        var lowered = scannable.ToLowerInvariant();
        foreach (var forbidden in new[] { "token", "secret", "password", "apikey", "api_key", "connectionstring" })
        {
            Assert.IsFalse(
                lowered.Contains(forbidden, StringComparison.Ordinal),
                $"runtime_identity must not echo '{forbidden}'");
        }
    }

    /// <summary>
    /// 去掉 git 提交主题后再做泄漏扫描。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 提交主题是**人写的自由文本**：一条叫「fix: rotate the apiKey」的提交会让这条断言
    /// 永久变红，而它并不表示诊断泄漏了任何秘密（该文本本来就在 git 历史里公开）。
    /// 实测触发点：HEAD 提交 <c>eee9503</c> 的主题含 "apiKey"，于是
    /// <c>freshness.headSubject</c> 把整条断言带红。
    /// </para>
    /// <para>
    /// 扫描对象应是**工具自己选择输出的运行时事实**——程序集路径、词表来源、环境变量名。
    /// <c>headSubject</c> 要留着（它是「部署的是哪一版」的直接证据），只把它排除在扫描之外。
    /// </para>
    /// </remarks>
    private static string RemoveExternallyAuthoredText(string json)
    {
        var node = JsonNode.Parse(json);
        if (node?["freshness"] is JsonObject freshness)
        {
            freshness.Remove("headSubject");
        }

        return node?.ToJsonString() ?? json;
    }

    [TestMethod]
    public async Task RuntimeIdentity_ReportsVocabularyResolutionInsteadOfLeavingItUnobservable()
    {
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: null,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        var result = await ExecuteAsync(tool, """{"action":"runtime_identity"}""");

        Assert.IsTrue(result.Success, result.Error);

        using var doc = JsonDocument.Parse(result.Output);
        var vocabulary = doc.RootElement.GetProperty("vocabulary");

        var source = vocabulary.GetProperty("assetSource").GetString();
        CollectionAssert.Contains(
            new[] { "environment", "beside-application", "none", "probe-failed" },
            source,
            "assetSource 必须是已知来源；未知值等于把「没配」和「配错」混成一团。");

        var models = vocabulary.GetProperty("models").EnumerateArray().ToArray();
        Assert.IsTrue(models.Length > 0, "至少要报告一份已登记词表的状态。");

        var directoryPresent = vocabulary.GetProperty("assetDirectoryPresent").GetBoolean();
        foreach (var model in models)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(model.GetProperty("identity").GetString()));

            var isExact = model.GetProperty("isExact");
            Assert.IsTrue(
                isExact.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "isExact 必须是布尔值——调用方要靠它决定「这个数字能不能用」。");

            var reason = model.GetProperty("fallbackReason").GetString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(reason));

            // 不变式：没有词表目录时原因只能是 NotConfigured。
            // 报成 AssetMissing 会让「没配置」看起来像「文件丢了」，而两者的修法完全不同。
            if (!directoryPresent)
            {
                Assert.AreEqual("NotConfigured", reason, "没有词表目录时不得报成「资源缺失」。");
            }
        }

        // 输出契约：不得回显资源路径（该路径含资源文件名，而本工具禁止回显 "token" 子串）。
        Assert.IsFalse(result.Output.Contains(".tokenizer.json", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task RuntimeIdentity_UnknownActionMessageListsRuntimeIdentity()
    {
        var resolver = new FakeContextCapacityResolver();
        var compaction = new FakeContextCompactionService();
        var tool = CreateTool(resolver, compaction, out var provider);
        using (provider)
        {
            var result = await ExecuteAsync(tool, """{"action":"nope"}""");

            StringAssert.Contains(result.Output, "runtime_identity");
        }
    }

    private static AgentDiagnosticsTool CreateTool(
        IContextCapacityResolver resolver,
        IContextCompactionService compaction,
        out ServiceProvider provider)
    {
        var services = new ServiceCollection();
        services.AddSingleton(resolver);
        services.AddSingleton(compaction);
        provider = services.BuildServiceProvider();
        return new AgentDiagnosticsTool(
            activitySink: null,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());
    }

    private static Task<ToolExecutionResult> ExecuteAsync(
        AgentDiagnosticsTool tool,
        string argumentsJson,
        string? sessionId = "session-1",
        string? workspaceId = "default",
        string? agentInstanceId = "agent-a")
        => tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-agent-diagnostics",
            ArgumentsJson = argumentsJson,
            Context = new ToolExecutionContext
            {
                SessionId = sessionId!,
                WorkspaceId = workspaceId!,
                AgentInstanceId = agentInstanceId!,
            },
        });

    private sealed class FakeContextCapacityResolver : IContextCapacityResolver
    {
        public ResolvedContextCapacity? Capacity { get; init; }
        public string? LastWorkspaceId { get; private set; }
        public string? LastAgentId { get; private set; }

        public Task<ResolvedContextCapacity?> ResolveAsync(
            string workspaceId,
            string agentId,
            CancellationToken ct = default)
        {
            LastWorkspaceId = workspaceId;
            LastAgentId = agentId;
            return Task.FromResult(Capacity);
        }
    }

    private sealed class FakeContextCompactionService : IContextCompactionService
    {
        public ContextHealthSnapshot? Health { get; init; }
        public string? LastSessionId { get; private set; }
        public int? LastContextWindowTokens { get; private set; }
        public int? LastMaxOutputTokens { get; private set; }
        public int? LastMaxInputTokens { get; private set; }

        public Task<ContextHealthSnapshot> GetHealthAsync(
            string sessionId,
            CancellationToken ct = default,
            int? contextWindowTokens = null,
            int? maxOutputTokens = null,
            int? maxInputTokens = null,
            int toolCount = 0)
        {
            LastSessionId = sessionId;
            LastContextWindowTokens = contextWindowTokens;
            LastMaxOutputTokens = maxOutputTokens;
            LastMaxInputTokens = maxInputTokens;
            return Task.FromResult(Health
                ?? new ContextHealthSnapshot(
                    sessionId, 0, contextWindowTokens ?? 200_000, 180_000, 180_000,
                    0, ContextHealthState.Healthy, false, false, false));
        }

        public Task<ContextCompactionResult> CompactAsync(
            ContextCompactionRequest request,
            CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    // ── tool_stats：统计口径不得被 limit 截断（2026-10-08 缺陷修复）────────────────

    [TestMethod]
    public async Task ToolStats_StatisticsCoverEveryMatchedActivity_NotJustTheFirstLimit()
    {
        var sink = new FakeActivitySink(
        [
            Activity("file_patch", RuntimeActivityStatuses.Succeeded, 10),
            Activity("file_patch", RuntimeActivityStatuses.Succeeded, 20),
            Activity("file_patch", RuntimeActivityStatuses.Failed, 30, "boom"),
            Activity("file_patch", RuntimeActivityStatuses.Failed, 40, "boom"),
            Activity("file_patch", RuntimeActivityStatuses.Succeeded, 50),
            Activity("file_patch", RuntimeActivityStatuses.Succeeded, 60),
        ]);

        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: sink,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        // limit=2：修复前这里只统计「最近 2 条」——total_calls 会报成 2，成功率/耗时同样被截断。
        var result = await ExecuteAsync(tool, """{"action":"tool_stats","tool_name":"file_patch","limit":2}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        var root = doc.RootElement;

        Assert.AreEqual(6, root.GetProperty("total_calls").GetInt32(),
            "统计必须覆盖样本内全部匹配活动；limit 只约束采样量，不得截断统计口径");
        Assert.AreEqual(4, root.GetProperty("success_count").GetInt32());
        Assert.AreEqual(2, root.GetProperty("failure_count").GetInt32());
        Assert.AreEqual(0.667, root.GetProperty("success_rate").GetDouble(), 0.001);
        Assert.AreEqual(1, root.GetProperty("common_errors").GetArrayLength(), "两条 boom 应聚成一条");
        Assert.AreEqual(2, root.GetProperty("common_errors")[0].GetProperty("count").GetInt32());

        var sample = root.GetProperty("sample");
        Assert.AreEqual(6, sample.GetProperty("activities_queried").GetInt32());
        Assert.AreEqual(6, sample.GetProperty("tool_activities_matched").GetInt32());
        Assert.IsFalse(sample.GetProperty("sample_truncated_by_sink_limit").GetBoolean(),
            "6 条活动远低于 sink 上限，不得报「已截断」");
    }

    [TestMethod]
    public async Task ToolStats_SampleBlockReportsSinkLimitAndStableErrorOrdering()
    {
        var activities = new List<RuntimeActivity>();
        for (var i = 0; i < 500; i++)
            activities.Add(Activity("search_grep", RuntimeActivityStatuses.Succeeded, 5));

        // 两条同计数的错误：稳定次序须按 message 字典序（alpha 在前），否则同一份数据每次查询顺序都可能漂移。
        activities.Add(Activity("search_grep", RuntimeActivityStatuses.Failed, 7, "zeta failure"));
        activities.Add(Activity("search_grep", RuntimeActivityStatuses.Failed, 9, "alpha failure"));
        var sink = new FakeActivitySink(activities);

        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: sink,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        var result = await ExecuteAsync(tool, """{"action":"tool_stats","tool_name":"search_grep","limit":200}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        var root = doc.RootElement;

        Assert.AreEqual(502, root.GetProperty("total_calls").GetInt32());

        var sample = root.GetProperty("sample");
        Assert.AreEqual(502, sample.GetProperty("activities_queried").GetInt32());
        Assert.AreEqual(500, sample.GetProperty("sample_limit_effective").GetInt32(),
            "sink 实现在查询层把 Limit 夹到 500，必须如实上报该上限");
        Assert.IsTrue(sample.GetProperty("sample_truncated_by_sink_limit").GetBoolean(),
            "样本数达到有效上限时必须标注已截断，否则统计看起来像全量");

        var errors = root.GetProperty("common_errors");
        Assert.AreEqual(2, errors.GetArrayLength());
        Assert.AreEqual("alpha failure", errors[0].GetProperty("message").GetString());
        Assert.AreEqual("zeta failure", errors[1].GetProperty("message").GetString());
    }

    [TestMethod]
    public async Task ToolStats_CommonErrors_TruncationIsExplicitInsteadOfSilent()
    {
        // 静默截断（与已修的 tool_names Take(30) 同一类）：旧实现直接 Take(5)、不给任何提示，
        // 调用方只看到 5 条就以为「只有 5 种错误」。实测整表 search_grep 有 16 种、file_read 13 种、
        // shell 11 种 —— 窗口积累到 5 种以上即发生无声丢弃。所以这是**潜在**缺陷，不是已发生事故。
        var manyErrors = Enumerable.Range(0, 7)
            .Select(i => Activity("search_grep", RuntimeActivityStatuses.Failed, 5, $"err-{i}"))
            .ToList();
        var fewErrors = new List<RuntimeActivity>
        {
            Activity("file_read", RuntimeActivityStatuses.Failed, 5, "only"),
            Activity("file_read", RuntimeActivityStatuses.Succeeded, 5),
        };

        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var many = await ExecuteAsync(
            new AgentDiagnosticsTool(activitySink: new FakeActivitySink(manyErrors), scopeFactory: scopeFactory),
            """{"action":"tool_stats","tool_name":"search_grep"}""");
        Assert.IsTrue(many.Success, many.Error);
        using var manyRoot = JsonDocument.Parse(many.Output);
        var manyStats = manyRoot.RootElement;

        Assert.AreEqual(5, manyStats.GetProperty("common_errors").GetArrayLength(),
            "明细仍只列前 5 条，避免输出膨胀");
        Assert.AreEqual(7, manyStats.GetProperty("common_errors_distinct_total").GetInt32(),
            "必须上报不同错误的总数，否则「只见到 5 种」会被读成「只有 5 种」");
        Assert.IsTrue(manyStats.GetProperty("common_errors_truncated").GetBoolean(),
            $"确实有 2 种被截掉时必须标注：{many.Output}");

        var few = await ExecuteAsync(
            new AgentDiagnosticsTool(activitySink: new FakeActivitySink(fewErrors), scopeFactory: scopeFactory),
            """{"action":"tool_stats","tool_name":"file_read"}""");
        Assert.IsTrue(few.Success, few.Error);
        using var fewRoot = JsonDocument.Parse(few.Output);
        var fewStats = fewRoot.RootElement;

        Assert.AreEqual(1, fewStats.GetProperty("common_errors").GetArrayLength());
        Assert.AreEqual(1, fewStats.GetProperty("common_errors_distinct_total").GetInt32());
        Assert.IsFalse(fewStats.GetProperty("common_errors_truncated").GetBoolean(),
            $"未超过上限时不得报「已截断」，否则标记本身失去信息量：{few.Output}");
    }

    [TestMethod]
    public async Task ToolStats_UnknownTool_HintScopesConclusionToWindow()
    {
        // 实测反例（2026-11-26）：send_message 刚成功发出一条消息，全表却查不到它的活动记录 ——
        // 该表并不覆盖所有工具。所以「0 命中」只能是窗口结论；旧文案 "Tool 'X' not found"
        // 会被读成「工具没注册」，我自己就据此误判过一次。
        var sink = new FakeActivitySink([Activity("file_patch", RuntimeActivityStatuses.Succeeded, 10)]);

        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: sink,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        var result = await ExecuteAsync(tool, """{"action":"tool_stats","tool_name":"send_message"}""");

        Assert.IsTrue(result.Success, result.Error);
        var text = result.Output;

        StringAssert.Contains(text, "not about the tool", $"0 命中必须被限定为窗口结论：{text}");
        StringAssert.Contains(text, "activities_in_window", $"须给出准确读法的键：{text}");
        Assert.IsFalse(text.Contains("total_activities_in_db"),
            $"该键的值是窗口内条数、名字却宣称库内总数（实测两键恒等），已删除，不得为兼容加回：{text}");
        Assert.IsFalse(text.Contains("Tool 'send_message' not found"),
            $"旧文案读起来像「工具不存在」，会把人引向错误结论：{text}");
    }

    // ── tool_stats 总览/排名模式（2026-10-08）────────────────────────────────

    [TestMethod]
    public async Task ToolStats_OverviewRanksByFailuresThenCallsAndSkipsUntaggedActivities()
    {
        var sink = new FakeActivitySink(
        [
            // code_outline：调用数最多但零失败
            Activity("code_outline", RuntimeActivityStatuses.Succeeded, 5),
            Activity("code_outline", RuntimeActivityStatuses.Succeeded, 6),
            Activity("code_outline", RuntimeActivityStatuses.Succeeded, 7),
            Activity("code_outline", RuntimeActivityStatuses.Succeeded, 8),
            Activity("code_outline", RuntimeActivityStatuses.Succeeded, 9),
            Activity("code_outline", RuntimeActivityStatuses.Succeeded, 10),
            // file_patch：调用数少但有失败
            Activity("file_patch", RuntimeActivityStatuses.Succeeded, 10),
            Activity("file_patch", RuntimeActivityStatuses.Succeeded, 20),
            Activity("file_patch", RuntimeActivityStatuses.Succeeded, 30),
            Activity("file_patch", RuntimeActivityStatuses.Failed, 40, "boom"),
            Activity("file_patch", RuntimeActivityStatuses.Failed, 50, "boom"),
            // search_grep：偶发一次
            Activity("search_grep", RuntimeActivityStatuses.Succeeded, 1),
            // 无 tool_name 元数据：不入排名，但必须如实计数
            UntaggedActivity(RuntimeActivityStatuses.Succeeded, 2),
        ]);

        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: sink,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        // 不传 tool_name ⇒ 总览模式
        var result = await ExecuteAsync(tool, """{"action":"tool_stats"}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        var root = doc.RootElement;

        Assert.AreEqual("overview", root.GetProperty("mode").GetString());

        var tools = root.GetProperty("tools");
        Assert.AreEqual(3, tools.GetArrayLength());
        Assert.AreEqual(3, root.GetProperty("tools_in_sample").GetInt32());

        // 第一排序键是失败数：失败 2 次的 file_patch 排在调用数最多（6）但零失败的 code_outline 之前
        Assert.AreEqual("file_patch", tools[0].GetProperty("tool_name").GetString());
        Assert.AreEqual(5, tools[0].GetProperty("total_calls").GetInt32());
        Assert.AreEqual(2, tools[0].GetProperty("failure_count").GetInt32());
        Assert.AreEqual(0.6, tools[0].GetProperty("success_rate").GetDouble(), 0.001);

        // 第二排序键是调用数（同为 0 失败时）
        Assert.AreEqual("code_outline", tools[1].GetProperty("tool_name").GetString());
        Assert.AreEqual(6, tools[1].GetProperty("total_calls").GetInt32());
        Assert.AreEqual("search_grep", tools[2].GetProperty("tool_name").GetString());

        Assert.AreEqual(1, root.GetProperty("activities_without_tool_name").GetInt32(),
            "无 tool_name 元数据的活动不得隐式归入某个工具，也不得被静默丢弃");
        Assert.AreEqual(13, root.GetProperty("sample").GetProperty("activities_queried").GetInt32());
    }

    [TestMethod]
    public async Task ToolStats_AsksTheSinkForTheToolRunnerComponentFirst()
    {
        var sink = new FakeActivitySink([
            Activity("browser_locate", RuntimeActivityStatuses.Failed, 12, "boom"),
        ]);

        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: sink,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        _ = await ExecuteAsync(tool, """{"action":"tool_stats"}""");

        // 回归：Component=null 时样本被 LLM/消息活动挤满，tool_name 一条也采不到（2026-10-19 实测 500/500）。
        Assert.AreEqual(
            RuntimeActivityComponents.ToolRunner,
            sink.LastQuery!.Component,
            "tool_stats 必须先按工具执行组件采样");
    }

    [TestMethod]
    public async Task ToolStats_OverviewAcceptsAllAliasAndHonoursLimit()
    {
        var sink = new FakeActivitySink(
        [
            Activity("file_patch", RuntimeActivityStatuses.Failed, 10, "boom"),
            Activity("search_grep", RuntimeActivityStatuses.Succeeded, 10),
            Activity("code_outline", RuntimeActivityStatuses.Succeeded, 10),
        ]);

        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: sink,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        var result = await ExecuteAsync(tool, """{"action":"tool_stats","tool_name":"all","limit":2}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        var root = doc.RootElement;

        Assert.AreEqual("overview", root.GetProperty("mode").GetString());
        Assert.AreEqual(2, root.GetProperty("tool_count_returned").GetInt32(),
            "limit 只约束返回的工具条数");
        Assert.AreEqual(3, root.GetProperty("tools_in_sample").GetInt32(),
            "limit 不得改变聚合口径：样本里仍是 3 个工具");
        Assert.AreEqual("file_patch", root.GetProperty("tools")[0].GetProperty("tool_name").GetString());
    }

    [TestMethod]
    public async Task ToolStats_ZeroHit_NameListIsScopedToWindowAndFlagsTruncation()
    {
        // 旧键 available_tool_names 的值是「窗口内记录到的 tool_name 去重」，名字却宣称「可用工具」——
        // 实测窗口里同时出现 write 与 file_write，而可调用 id 是 file_write，名单里的名字未必可调用。
        // 另外旧实现 Take(30) 静默截断：31 个名字时调用方只看到 30 个，没有任何提示。
        var manySink = new FakeActivitySink(
            Enumerable.Range(0, 31)
                .Select(i => Activity($"probe_tool_{i:D2}", RuntimeActivityStatuses.Succeeded, 1))
                .ToArray());
        var fewSink = new FakeActivitySink([Activity("file_read", RuntimeActivityStatuses.Succeeded, 1)]);

        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var many = await ExecuteAsync(
            new AgentDiagnosticsTool(activitySink: manySink, scopeFactory: scopeFactory),
            """{"action":"tool_stats","tool_name":"definitely_absent"}""");
        Assert.IsTrue(many.Success, many.Error);
        using var manyRoot = JsonDocument.Parse(many.Output);
        var manyDiag = manyRoot.RootElement.GetProperty("diagnostics");

        Assert.AreEqual(30, manyDiag.GetProperty("tool_names_in_window").GetArrayLength(),
            "名单仍只列前 30 个，避免无限膨胀");
        Assert.IsTrue(manyDiag.GetProperty("tool_names_in_window_truncated").GetBoolean(),
            $"截断必须显式标注，否则「只见到 30 个」会被读成「只有 30 个」：{many.Output}");
        Assert.IsFalse(many.Output.Contains("available_tool_names"),
            $"旧键名宣称「可用工具」，而值是窗口内记录到的名字，已改名，不得为兼容加回：{many.Output}");

        var few = await ExecuteAsync(
            new AgentDiagnosticsTool(activitySink: fewSink, scopeFactory: scopeFactory),
            """{"action":"tool_stats","tool_name":"definitely_absent"}""");
        Assert.IsTrue(few.Success, few.Error);
        using var fewRoot = JsonDocument.Parse(few.Output);
        var fewDiag = fewRoot.RootElement.GetProperty("diagnostics");

        Assert.AreEqual(1, fewDiag.GetProperty("tool_names_in_window").GetArrayLength());
        Assert.IsFalse(fewDiag.GetProperty("tool_names_in_window_truncated").GetBoolean(),
            $"截断标记不得恒真：只有 1 个名字时不能声称被截断：{few.Output}");
    }

    /// <summary>
    /// 仪器缺陷回归（2026-11-26）：<c>tool_stats</c> 只读 sink 窗口（最多 500 条），而窗口的「最近」是相对
    /// 记录流而非当下。实测 <c>tool_runner</c> 自 2026-11-24T06:36Z 起再无新记录，而 <c>tool_stats</c> 仍输出
    /// success_rate / avg_duration_ms，看不出任何陈旧迹象。样本必须自带时间范围，否则仪器在替调用方断言「这是现状」。
    /// </summary>
    [TestMethod]
    public async Task ToolStats_SampleBlockReportsTimeRangeOfTheWindow()
    {
        var oldest = new DateTimeOffset(2026, 11, 22, 5, 46, 11, TimeSpan.Zero);
        var newest = new DateTimeOffset(2026, 11, 24, 6, 36, 54, TimeSpan.Zero);
        var sink = new FakeActivitySink(
        [
            ActivityAt("shell", RuntimeActivityStatuses.Succeeded, 10, newest),
            ActivityAt("shell", RuntimeActivityStatuses.Succeeded, 20, oldest),
        ]);

        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: sink,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        var result = await ExecuteAsync(tool, """{"action":"tool_stats","tool_name":"shell"}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        var sample = doc.RootElement.GetProperty("sample");

        // 两个值必须不同，才能排除「两键永远相等」的退化实现。
        Assert.AreEqual("2026-11-22T05:46:11Z", sample.GetProperty("sample_oldest_utc").GetString(),
            "oldest 必须取样本内最早时间（UTC）");
        Assert.AreEqual("2026-11-24T06:36:54Z", sample.GetProperty("sample_newest_utc").GetString(),
            "newest 必须取样本内最晚时间（UTC）；两键写反时本断言会红");
    }

    /// <summary>
    /// 与单工具路径同一缺陷，但概览是独立的第二条代码路径：只修一条会让另一条静默缺时间范围。
    /// </summary>
    [TestMethod]
    public async Task ToolStatsOverview_SampleBlockReportsTimeRangeOfTheWindow()
    {
        var oldest = new DateTimeOffset(2026, 11, 22, 5, 46, 11, TimeSpan.Zero);
        var newest = new DateTimeOffset(2026, 11, 24, 6, 36, 54, TimeSpan.Zero);
        var sink = new FakeActivitySink(
        [
            ActivityAt("shell", RuntimeActivityStatuses.Succeeded, 10, newest),
            ActivityAt("file_read", RuntimeActivityStatuses.Failed, 20, oldest, "boom"),
        ]);

        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: sink,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        var result = await ExecuteAsync(tool, """{"action":"tool_stats","tool_name":"all"}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        var root = doc.RootElement;
        Assert.AreEqual("overview", root.GetProperty("mode").GetString());

        var sample = root.GetProperty("sample");
        Assert.AreEqual("2026-11-22T05:46:11Z", sample.GetProperty("sample_oldest_utc").GetString(),
            "概览路径也必须报样本时间范围，否则一个只修单工具路径的改动能骗过整组用例");
        Assert.AreEqual("2026-11-24T06:36:54Z", sample.GetProperty("sample_newest_utc").GetString());
    }

    private static RuntimeActivity ActivityAt(
        string toolName, string status, long durationMs, DateTimeOffset startedAtUtc, string? error = null)
        => new()
        {
            Trace = RuntimeTraceContext.CreateNew(sessionId: "session-1", workspaceId: "default"),
            Component = RuntimeActivityComponents.ToolRunner,
            Operation = $"tool.{toolName}",
            Status = status,
            DurationMs = durationMs,
            ErrorMessage = error,
            StartedAtUtc = startedAtUtc,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["tool_name"] = toolName },
        };

    private static RuntimeActivity Activity(
        string toolName, string status, long durationMs, string? error = null)
        => new()
        {
            Trace = RuntimeTraceContext.CreateNew(sessionId: "session-1", workspaceId: "default"),
            Component = RuntimeActivityComponents.ToolRunner,
            Operation = $"tool.{toolName}",
            Status = status,
            DurationMs = durationMs,
            ErrorMessage = error,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["tool_name"] = toolName },
        };

    private static RuntimeActivity UntaggedActivity(string status, long durationMs)
        => new()
        {
            Trace = RuntimeTraceContext.CreateNew(sessionId: "session-1", workspaceId: "default"),
            Component = RuntimeActivityComponents.ToolRunner,
            Operation = "tool.unknown",
            Status = status,
            DurationMs = durationMs,
            Metadata = null,
        };

    /// <summary>
    /// 2026-11-19 仪器缺陷回归：diagnose 早先与 tool_stats 不同——后者按 ToolRunner 组件过滤，
    /// 前者只取「最近 2000 条混合活动」再筛 tool_name。实测结果是 diagnose 报 healthy 且
    /// tool_metric_count=0（零工具证据），而同刻其它活动刷屏。这里钉死：工具维度必须单独按组件查。
    /// </summary>
    [TestMethod]
    public async Task Diagnose_QueriesToolRunnerComponent_SoToolEvidenceIsNotStarved()
    {
        var resolver = new FakeContextCapacityResolver
        {
            Capacity = new ResolvedContextCapacity(200_000, 8_192, 128_000),
        };
        var compaction = new FakeContextCompactionService
        {
            Health = new ContextHealthSnapshot(
                "session-1", 50_000, 200_000, 180_000, 130_000, 0.277,
                ContextHealthState.Healthy, false, false, false),
        };
        var sink = new FakeActivitySink([]);

        var services = new ServiceCollection();
        services.AddSingleton(resolver);
        services.AddSingleton(compaction);
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: sink,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        var result = await ExecuteAsync(tool, """{"action":"diagnose"}""");

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(sink.LastQuery, "diagnose 必须查询活动源");
        Assert.AreEqual("tool_runner", sink.LastQuery!.Component,
            "工具指标必须单独按 ToolRunner 组件查询，否则会被 LLM/投递活动挤成空集");
    }

    private sealed class FakeActivitySink : IRuntimeActivitySink
    {
        private readonly IReadOnlyList<RuntimeActivity> _activities;

        public FakeActivitySink(IReadOnlyList<RuntimeActivity> activities) => _activities = activities;

        public RuntimeActivityQuery? LastQuery { get; private set; }

        public Task RecordAsync(RuntimeActivity activity, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RuntimeActivity>> QueryAsync(
            RuntimeActivityQuery query, CancellationToken ct = default)
        {
            LastQuery = query;
            return Task.FromResult(_activities);
        }
    }
}

/// <summary>
/// 部署新鲜度：把「重启过 ≠ 重编过」这个反复出现的误判变成可机器判定的字段。
/// 判定规则：产物写入时间严格早于 HEAD 提交时间 1 秒以上 ⇒ <c>deployed-before-head</c>；
/// 同一秒内视为新鲜（文件系统精度不可靠）；读不到时间/解析失败 ⇒ <c>unknown</c>，绝不默认「一致」。
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class AgentDiagnosticsFreshnessTests
{
    private static readonly DateTimeOffset Head = new(2026, 10, 19, 6, 24, 0, TimeSpan.Zero);

    [TestMethod]
    public void AssemblyWrittenBeforeHeadIsReportedAsDeployedBeforeHead()
    {
        Assert.AreEqual(
            "deployed-before-head",
            AgentDiagnosticsTool.EvaluateFreshness("2026-10-19T06:04:55.0000000Z", Head));
    }

    [TestMethod]
    public void AssemblyWrittenAfterHeadIsReportedAsFresh()
    {
        Assert.AreEqual(
            "at-or-after-head",
            AgentDiagnosticsTool.EvaluateFreshness("2026-10-19T06:30:00.0000000Z", Head));
    }

    [TestMethod]
    public void SameSecondAsHeadCountsAsFreshBecauseTimestampsAreCoarse()
    {
        Assert.AreEqual(
            "at-or-after-head",
            AgentDiagnosticsTool.EvaluateFreshness(Head.AddMilliseconds(-200).ToString("O"), Head));
    }

    [TestMethod]
    public void UnparsableOrMissingTimestampIsUnknownRatherThanSilentlyFresh()
    {
        Assert.AreEqual("unknown", AgentDiagnosticsTool.EvaluateFreshness(null, Head));
        Assert.AreEqual("unknown", AgentDiagnosticsTool.EvaluateFreshness("   ", Head));
        Assert.AreEqual("unknown", AgentDiagnosticsTool.EvaluateFreshness("not-a-time", Head));
    }

    [TestMethod]
    public void RepositoryRootIsFoundByWalkingUpAndNeverInvented()
    {
        var root = Path.Combine(Path.GetTempPath(), "pudding-freshness-" + Guid.NewGuid().ToString("N"));
        var nested = Path.Combine(root, "a", "b");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        Directory.CreateDirectory(nested);

        var bare = Path.Combine(Path.GetTempPath(), "pudding-norepo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(bare);
        try
        {
            Assert.AreEqual(root, AgentDiagnosticsTool.TryFindRepositoryRoot(nested));
            Assert.IsNull(AgentDiagnosticsTool.TryFindRepositoryRoot(bare));
            Assert.IsNull(AgentDiagnosticsTool.TryFindRepositoryRoot(null));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(bare, recursive: true);
        }
    }
}
