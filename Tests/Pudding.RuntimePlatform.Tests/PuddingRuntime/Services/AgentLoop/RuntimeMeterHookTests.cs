using System.Text.Json;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntimeTests.Services.AgentLoop;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class RuntimeMeterHookTests
{
    private sealed class FakeMeterClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }

    private sealed class ThrowingAfterCtorClock : TimeProvider
    {
        private int _calls;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            if (++_calls > 1)
                throw new InvalidOperationException("Simulated clock failure.");
            return 0;
        }
    }

    private static ContextUsageSnapshotStore CreateSnapshots(string sessionId = "s1", int usedTokens = 68_400)
    {
        var store = new ContextUsageSnapshotStore();
        store.Set(new ContextUsageSnapshot { SessionId = sessionId, UsedTokens = usedTokens });
        return store;
    }

    private static ExecutionUsageBudgetTracker CreateTrackerWithExactCost(
        int promptTokens = 100_000,
        int? cacheHitTokens = 82_000,
        int completionTokens = 10_000,
        bool pricingKnown = true)
    {
        // 18_000 * 5 + 82_000 * 0.5 + 10_000 * 0.9 = 140_000 / 1_000_000 = $0.14
        var budget = pricingKnown
            ? new ExecutionUsageBudget
            {
                PricingKnown = true,
                InputPricePer1MTokens = 5m,
                CacheHitPricePer1MTokens = 0.5m,
                OutputPricePer1MTokens = 0.9m,
            }
            : null;
        var tracker = new ExecutionUsageBudgetTracker(budget);
        tracker.RecordInvocationUsage(new TokenUsageDto
        {
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            PromptCacheHitTokens = cacheHitTokens,
        });
        return tracker;
    }

    private static AgentLoopContext CreateContext(
        string sessionId = "s1",
        int? effectiveInputLimit = 200_000,
        ExecutionUsageBudgetTracker? usageBudget = null,
        AgentTurnTimingCollector? timings = null) => new()
    {
        SessionId = sessionId,
        WorkspaceId = "w1",
        AgentInstanceId = "a1",
        AgentTemplateId = "t1",
        UserMessage = "run check",
        MaxRounds = 20,
        EffectiveInputLimit = effectiveInputLimit,
        UsageBudget = usageBudget,
        Timings = timings,
    };

    private static SkillResult CreateResult(string output = "hello output", bool success = true, int exitCode = 0, string? error = null) => new()
    {
        Success = success,
        Output = output,
        ExitCode = exitCode,
        Error = error,
        Metadata = new() { ["pid"] = "p-42" },
    };

    [TestMethod]
    public async Task AllFieldsPresent_AppendsExactMeterFormat_AndPreservesResultFields()
    {
        var clock = new FakeMeterClock();
        using var timings = new AgentTurnTimingCollector(clock);
        clock.Advance(TimeSpan.FromSeconds(42));
        using var tracker = CreateTrackerWithExactCost();
        var hook = new RuntimeMeterHook(CreateSnapshots());
        var original = CreateResult("hello output", success: true, exitCode: 7);

        var transformed = await hook.OnToolResultTransformingAsync(
            CreateContext(usageBudget: tracker, timings: timings),
            round: 1,
            toolName: "shell",
            argsJson: "{}",
            result: original);

        Assert.AreEqual(
            "hello output\n[meter] ctx=34.2% (68k/200k) cache=82% cost=$0.14 elapsed=42s",
            transformed.Output);
        Assert.AreEqual(original.Success, transformed.Success);
        Assert.AreEqual(original.ExitCode, transformed.ExitCode);
        Assert.AreEqual(original.Error, transformed.Error);
        Assert.AreSame(original.Metadata, transformed.Metadata);
    }

    [TestMethod]
    public async Task JsonObjectObservation_RemainsValidJson_WithExistingFieldsIntact()
    {
        var clock = new FakeMeterClock();
        using var timings = new AgentTurnTimingCollector(clock);
        clock.Advance(TimeSpan.FromSeconds(42));
        using var tracker = CreateTrackerWithExactCost();
        var hook = new RuntimeMeterHook(CreateSnapshots());
        var original = CreateResult("""{"pid":"p1","lines":["alpha","beta"],"exitCode":0}""");

        var transformed = await hook.OnToolResultTransformingAsync(
            CreateContext(usageBudget: tracker, timings: timings),
            round: 0,
            toolName: "terminal_wait",
            argsJson: "{}",
            result: original);

        using var doc = JsonDocument.Parse(transformed.Output);
        var root = doc.RootElement;
        Assert.AreEqual("p1", root.GetProperty("pid").GetString());
        Assert.AreEqual(2, root.GetProperty("lines").GetArrayLength());
        Assert.AreEqual(0, root.GetProperty("exitCode").GetInt32());
        Assert.AreEqual(
            "[meter] ctx=34.2% (68k/200k) cache=82% cost=$0.14 elapsed=42s",
            root.GetProperty("_meter").GetString());
    }

    [TestMethod]
    public async Task JsonArrayIsNotCorrupted_WhileNonJsonBracketedTextGetsAppended()
    {
        var clock = new FakeMeterClock();
        using var timings = new AgentTurnTimingCollector(clock);
        clock.Advance(TimeSpan.FromSeconds(5));
        var hook = new RuntimeMeterHook();

        var jsonArray = CreateResult("[1,2,3]");
        var arrayTransformed = await hook.OnToolResultTransformingAsync(
            CreateContext(timings: timings), 0, "file_read", "{}", jsonArray);
        Assert.AreSame(jsonArray, arrayTransformed);

        var bracketedLog = CreateResult("[INFO] build succeeded");
        var logTransformed = await hook.OnToolResultTransformingAsync(
            CreateContext(timings: timings), 0, "shell", "{}", bracketedLog);
        Assert.AreEqual("[INFO] build succeeded\n[meter] elapsed=5s", logTransformed.Output);
    }

    [TestMethod]
    public async Task MissingFields_AreOmittedWithoutFabricatingZeroes()
    {
        // Only ctx available (no tracker, no timings)
        var ctxOnlyHook = new RuntimeMeterHook(CreateSnapshots());
        var ctxOnly = await ctxOnlyHook.OnToolResultTransformingAsync(
            CreateContext(usageBudget: null, timings: null), 0, "file_read", "{}", CreateResult("ok"));
        Assert.AreEqual("ok\n[meter] ctx=34.2% (68k/200k)", ctxOnly.Output);

        // Provider did not report PromptCacheHitTokens and pricing is unknown => neither cache nor cost emitted
        using var unpricedNoCacheTracker = CreateTrackerWithExactCost(
            promptTokens: 50_000,
            cacheHitTokens: null,
            completionTokens: 200,
            pricingKnown: false);
        var noFakeZero = await new RuntimeMeterHook().OnToolResultTransformingAsync(
            CreateContext(effectiveInputLimit: null, usageBudget: unpricedNoCacheTracker, timings: null),
            0, "file_read", "{}", CreateResult("ok"));
        Assert.AreEqual("ok", noFakeZero.Output);

        // Explicit zero cache hit + known zero-cost model => real zero values are emitted truthfully
        using var explicitZeroTracker = new ExecutionUsageBudgetTracker(new ExecutionUsageBudget
        {
            PricingKnown = true,
            InputPricePer1MTokens = 0m,
            CacheHitPricePer1MTokens = 0m,
            OutputPricePer1MTokens = 0m,
        });
        explicitZeroTracker.RecordInvocationUsage(new TokenUsageDto
        {
            PromptTokens = 10_000,
            CompletionTokens = 500,
            PromptCacheHitTokens = 0,
        });
        var explicitZero = await new RuntimeMeterHook().OnToolResultTransformingAsync(
            CreateContext(effectiveInputLimit: null, usageBudget: explicitZeroTracker, timings: null),
            0, "file_read", "{}", CreateResult("ok"));
        Assert.AreEqual("ok\n[meter] cache=0% cost=$0.00", explicitZero.Output);

        // Sub-second elapsed without any other fields
        var clock = new FakeMeterClock();
        using var subSecondTimings = new AgentTurnTimingCollector(clock);
        clock.Advance(TimeSpan.FromMilliseconds(350));
        var elapsedOnly = await new RuntimeMeterHook().OnToolResultTransformingAsync(
            CreateContext(effectiveInputLimit: null, usageBudget: null, timings: subSecondTimings),
            0, "shell", "{}", CreateResult("ok"));
        Assert.AreEqual("ok\n[meter] elapsed=350ms", elapsedOnly.Output);

        // All telemetry missing => returns exact original result without bare "[meter]"
        var original = CreateResult("raw");
        var allMissing = await new RuntimeMeterHook().OnToolResultTransformingAsync(
            CreateContext(effectiveInputLimit: null, usageBudget: null, timings: null),
            0, "file_read", "{}", original);
        Assert.AreSame(original, allMissing);
    }

    [TestMethod]
    [DataRow("search_tools", """{"loaded_tool_ids":["shell"]}""")]
    [DataRow("agent_skill", """{"skills":[]}""")]
    [DataRow("skill_hub", """{"items":[]}""")]
    [DataRow("context_handoff", """{"status":"saved"}""")]
    [DataRow("compact_session", """{"compacted":true}""")]
    [DataRow("terminal_execute", "proc-1234")]
    [DataRow("terminal_cancel", """{"cancelled":true}""")]
    [DataRow("terminal_input", """{"sent":true}""")]
    [DataRow("goal_update", "updated")]
    [DataRow("goal_start", """{"goalId":"g1"}""")]
    [DataRow("plugin_catalog", """{"schema":"pudding-tool-plugin/v2"}""")]
    [DataRow("plugin_load", """{"state":"Active"}""")]
    [DataRow("request_tool_approval", """{"approved":true}""")]
    [DataRow("bootstrap_reboot", "restarting")]
    [DataRow("sleep", "slept")]
    public async Task ControlPlaneTools_AreNotInjected(string toolName, string output)
    {
        var clock = new FakeMeterClock();
        using var timings = new AgentTurnTimingCollector(clock);
        clock.Advance(TimeSpan.FromSeconds(12));
        using var tracker = CreateTrackerWithExactCost();
        var hook = new RuntimeMeterHook(CreateSnapshots());
        var original = CreateResult(output);

        var transformed = await hook.OnToolResultTransformingAsync(
            CreateContext(usageBudget: tracker, timings: timings),
            round: 0,
            toolName: toolName,
            argsJson: "{}",
            result: original);

        Assert.AreSame(original, transformed);
        Assert.AreEqual(output, transformed.Output);
    }

    [TestMethod]
    public async Task ExceptionsAndEdgeInputs_AreSwallowedSilently()
    {
        // Throwing timing source: omits elapsed without throwing, still preserves healthy fields
        using var brokenTimings = new AgentTurnTimingCollector(new ThrowingAfterCtorClock());
        var hookWithSnapshots = new RuntimeMeterHook(CreateSnapshots());
        var partial = await hookWithSnapshots.OnToolResultTransformingAsync(
            CreateContext(timings: brokenTimings), 0, "shell", "{}", CreateResult("out"));
        Assert.AreEqual("out\n[meter] ctx=34.2% (68k/200k)", partial.Output);

        // Throwing timing source with no other fields: returns original unchanged, does not throw
        var original = CreateResult("out");
        var unchanged = await new RuntimeMeterHook().OnToolResultTransformingAsync(
            CreateContext(timings: brokenTimings), 0, "shell", "{}", original);
        Assert.AreSame(original, unchanged);

        // Disposed tracker does not throw
        var disposedTracker = CreateTrackerWithExactCost();
        disposedTracker.Dispose();
        var afterDispose = await hookWithSnapshots.OnToolResultTransformingAsync(
            CreateContext(usageBudget: disposedTracker), 0, "shell", "{}", CreateResult("out"));
        StringAssert.Contains(afterDispose.Output, "[meter] ctx=34.2% (68k/200k)");

        // Cancelled token skips cleanly
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelledResult = await hookWithSnapshots.OnToolResultTransformingAsync(
            CreateContext(), 0, "shell", "{}", original, cts.Token);
        Assert.AreSame(original, cancelledResult);

        // Null context / null result do not throw
        Assert.AreSame(original, await hookWithSnapshots.OnToolResultTransformingAsync(
            null!, 0, "shell", "{}", original));
        Assert.IsNull(await hookWithSnapshots.OnToolResultTransformingAsync(
            CreateContext(), 0, "shell", "{}", null!));
    }

    [TestMethod]
    public async Task FailedToolResult_AppendsMeterWithoutAlteringFailureStatus()
    {
        var hook = new RuntimeMeterHook(CreateSnapshots());
        var failed = CreateResult("command failed stderr", success: false, exitCode: 1, error: "exit 1");

        var transformed = await hook.OnToolResultTransformingAsync(
            CreateContext(), 0, "shell", "{}", failed);

        Assert.IsFalse(transformed.Success);
        Assert.AreEqual(1, transformed.ExitCode);
        Assert.AreEqual("exit 1", transformed.Error);
        Assert.AreEqual("command failed stderr\n[meter] ctx=34.2% (68k/200k)", transformed.Output);
    }

    [TestMethod]
    public async Task LargeJsonPayload_IsNotReparsedOrModified()
    {
        var hook = new RuntimeMeterHook(CreateSnapshots());
        var largeJson = CreateResult("{\"blob\":\"" + new string('a', 70_000) + "\"}");

        var transformed = await hook.OnToolResultTransformingAsync(
            CreateContext(), 0, "terminal_wait", "{}", largeJson);

        Assert.AreSame(largeJson, transformed);
    }
}
