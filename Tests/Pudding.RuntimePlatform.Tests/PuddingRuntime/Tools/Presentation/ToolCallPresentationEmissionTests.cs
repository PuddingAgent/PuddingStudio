using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

/// <summary>
/// 前端改进 #1：展示投影（presentation）在**事件发射侧**的接线与 fail-open 证明。
/// <para>
/// 契约：<c>tool_call</c> / <c>tool_result</c> 帧 payload 必须携带该工具自己声明的 presentation
/// （<c>{"kind":...,"meta":...}</c>，前端从 <c>data.payload</c> 展开读取）；
/// 无声明 / 投影抛异常 ⇒ 降级 <c>generic</c>，且**事件仍产出、工具调用仍执行**。
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ToolCallPresentationEmissionTests
{
    private const string TerminalStartArgs =
        """{"command":"dotnet build Source/PuddingRuntime/PuddingRuntime.csproj","cwd":"E:\\repo"}""";

    private const string TerminalResultJson =
        """{"job":{"job_id":"j-1","process_id":"j-1","session_id":"s-1","command":"dotnet build Source/PuddingRuntime/PuddingRuntime.csproj","cwd":"E:\\repo","status":"Exited","exit_code":0},"output":null,"next_action":"done"}""";

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ToolInvocation_UsesFrozenExecutionDirectory(bool streaming, bool explicitRoot)
    {
        var data = PuddingCode.Configuration.PuddingDataPaths.FromRoot(Path.GetTempPath());
        var environment = new DefaultExecutionEnvironmentProvider(new StartupEnvironmentInfo(), data);
        var llm = new ToolCallingLlmClient(
            new LlmResponse(null, [new ToolCall("cwd", "terminal_start", TerminalStartArgs)]),
            new LlmResponse("Completed the requested operation successfully; no remaining actions.", null));
        var tools = new StubToolInvocationService(TerminalResultJson);
        var service = CreateService(llm, tools, executionEnvironment: environment);
        var request = CreateDispatchRequest(Guid.NewGuid().ToString("N")) with
        {
            WorkingDirectory = explicitRoot ? Path.Combine(Path.GetTempPath(), "delegated-worktree") : null,
        };
        if (streaming)
            await DrainAsync(service.ExecuteStreamAsync(request));
        else
            await service.ExecuteAsync(request);

        Assert.AreEqual(request.WorkingDirectory ?? data.WorkspaceRoot(request.WorkspaceId),
            tools.Requests.Single().WorkingDirectory);
    }

    [TestMethod]
    [DataRow(true, true, false)]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(false, false, false)]
    [DataRow(false, true, true)]
    public async Task ModelCostFeedbackStaysOnTheProviderRequest(bool streaming, bool enabled, bool child)
    {
        var llm = new ToolCallingLlmClient(
            new LlmResponse(null, [new("metered", "terminal_start", TerminalStartArgs)], Usage: new() { TotalTokens = 1800 }),
            new LlmResponse("""{"status":"DONE","message":"Completed the requested operation successfully; no remaining actions."}""", null));
        var service = CreateService(llm, new StubToolInvocationService(TerminalResultJson),
            hooks: enabled ? [new ModelCostFeedbackHook(NullLogger<ModelCostFeedbackHook>.Instance)] : []);
        var request = CreateDispatchRequest(Guid.NewGuid().ToString("N")) with
        {
            LlmConfig = new() { ModelId = "test-model", MaxContextTokens = 128000 },
            ExecutionIdentity = child ? new() { Kind = RuntimeExecutionKind.SubAgent, ConversationId = "parent",
                RunId = "child", ParentRunId = "parent-run", TraceId = null } : null,
            ReturnedStage = child ? null : new(1200, 2400)
        };
        if (streaming)
        {
            var frames = await DrainAsync(service.ExecuteStreamAsync(request));
            Assert.IsFalse(frames.Where(f => f.Event == SseEventTypes.ToolResult)
                .Any(f => f.Data.Contains("[ctx ") || f.Data.Contains("[llm ")));
        }
        else await service.ExecuteAsync(request);

        var sent = streaming ? llm.StreamRequests : llm.BufferedRequests;
        Assert.HasCount(2, sent);
        var first = sent[0].Last(m => m.Role == ChatRole.User);
        Assert.AreEqual(enabled, first.Content!.Contains("[ctx "));
        Assert.AreEqual(enabled && !child, first.Content.Contains("[child 1.2s 2.4kt]"));
        Assert.IsTrue(sent[1].Any(m => m.Role == ChatRole.User && m.Content == first.Content));
        var result = sent[1].Single(m => m.Role == ChatRole.Tool);
        Assert.AreEqual(enabled, System.Text.RegularExpressions.Regex.IsMatch(result.Content!, @"\[\d+(?:\.\d+)?m?s \+\d+(?:\.\d+)?k?t\]"), result.Content);
        Assert.AreEqual(enabled, sent[1][^1].Content!.Contains("1.8kt] [ctx "), sent[1][^1].Content);
        Assert.IsFalse(sent.SelectMany(ms => ms).Where(m => m.Role == ChatRole.System).Any(m => m.Content!.Contains("[ctx ")));
    }

    [TestMethod]
    public async Task StreamingToolResult_InvokesHandoffHookAndFeedsAdviceToNextModelCall()
    {
        const string session = "session-handoff-stream";
        var snapshots = new ContextUsageSnapshotStore();
        snapshots.Set(new ContextUsageSnapshot { SessionId = session, UsedTokens = 5000 });
        var llm = new ToolCallingLlmClient(
            new LlmResponse(null, [new ToolCall("handoff-trigger", "terminal_start", TerminalStartArgs)]),
            new LlmResponse("Completed the requested operation successfully; no remaining actions.", null));
        var tools = new StubToolInvocationService(TerminalResultJson);
        var service = CreateService(llm, tools, hooks: [new ContextHandoffHook(snapshots)]);

        var frames = await DrainAsync(service.ExecuteStreamAsync(CreateDispatchRequest(session)));

        Assert.HasCount(2, llm.StreamRequests);
        var modelToolResult = llm.StreamRequests[1].Single(m => m.Role == ChatRole.Tool);
        StringAssert.Contains(modelToolResult.Content!, "context_handoff");
        StringAssert.Contains(modelToolResult.Content!, "j-1");
        Assert.HasCount(1, tools.Requests, "The reminder must not trigger extra tools or LLM calls itself.");
        Assert.AreEqual("j-1", PresentationMetaString(FindFrame(frames, SseEventTypes.ToolResult), "job_id"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RealLoop_InvokesRuntimeMeterHookWithWiredTelemetry(bool streaming)
    {
        var session = streaming ? "session-meter-stream" : "session-meter-buffered";
        var snapshots = new ContextUsageSnapshotStore();
        snapshots.Set(new ContextUsageSnapshot { SessionId = session, UsedTokens = 4096 });
        var llm = new ToolCallingLlmClient(
            new LlmResponse(null, [new ToolCall("meter-call", "list_dir", """{"path":"."}""")],
                Usage: new TokenUsageDto { PromptTokens = 1000, CompletionTokens = 100, PromptCacheHitTokens = 800 }),
            new LlmResponse("Completed the requested operation successfully; no remaining actions.", null));
        var tools = new StubToolInvocationService("listed files");
        var service = CreateService(llm, tools, hooks: [new RuntimeMeterHook(snapshots)]);
        var request = CreateDispatchRequest(session) with
        {
            UsageBudget = new ExecutionUsageBudget
            {
                PricingKnown = true,
                InputPricePer1MTokens = 10m,
                CacheHitPricePer1MTokens = 2m,
                OutputPricePer1MTokens = 20m,
            },
        };

        if (streaming)
            await DrainAsync(service.ExecuteStreamAsync(request));
        else
            await service.ExecuteAsync(request);

        var sent = streaming ? llm.StreamRequests : llm.BufferedRequests;
        Assert.HasCount(2, sent);
        var modelToolResult = sent[1].Single(m => m.Role == ChatRole.Tool);
        StringAssert.Contains(modelToolResult.Content!, "[meter] ctx=");
        StringAssert.Contains(modelToolResult.Content!, "cache=80%");
        StringAssert.Contains(modelToolResult.Content!, "cost=$0.01");
        StringAssert.Contains(modelToolResult.Content!, "elapsed=");
    }

    [TestMethod]
    public async Task ToolCallAndResultFrames_CarryToolOwnedTerminalPresentation()
    {
        var tools = new StubToolInvocationService(TerminalResultJson);
        var service = CreateService(
            new ToolCallingLlmClient(
                new LlmResponse(null, [new ToolCall("call-1", "terminal_start", TerminalStartArgs)]),
                new LlmResponse("finished", null)),
            tools);

        var frames = await DrainAsync(service.ExecuteStreamAsync(
            CreateDispatchRequest("session-presentation-terminal")));

        var call = FindFrame(frames, SseEventTypes.ToolCall);
        Assert.AreEqual("terminal", PresentationKind(call), call.Data);
        Assert.AreEqual(
            "dotnet build Source/PuddingRuntime/PuddingRuntime.csproj",
            PresentationMetaString(call, "command"),
            call.Data);

        var result = FindFrame(frames, SseEventTypes.ToolResult);
        Assert.AreEqual("terminal", PresentationKind(result), result.Data);
        Assert.AreEqual("j-1", PresentationMetaString(result, "job_id"), result.Data);
        Assert.AreEqual(0, PresentationMetaInt(result, "exit_code"), result.Data);

        Assert.AreEqual(1, tools.Requests.Count, "展示投影不得改变工具执行次数。");
    }

    [TestMethod]
    public async Task ToolWithoutPresenter_FallsBackToGeneric_AndStillExecutes()
    {
        var tools = new StubToolInvocationService("listed");
        var service = CreateService(
            new ToolCallingLlmClient(
                new LlmResponse(null, [new ToolCall("call-2", "list_dir", """{"path":"."}""")]),
                new LlmResponse("finished", null)),
            tools);

        var frames = await DrainAsync(service.ExecuteStreamAsync(
            CreateDispatchRequest("session-presentation-generic")));

        Assert.AreEqual("generic", PresentationKind(FindFrame(frames, SseEventTypes.ToolCall)));
        Assert.AreEqual("generic", PresentationKind(FindFrame(frames, SseEventTypes.ToolResult)));
        Assert.AreEqual(1, tools.Requests.Count);
    }

    [TestMethod]
    public async Task ProjectorThrowing_FailsOpen_EventStillEmittedAndToolStillRuns()
    {
        var tools = new StubToolInvocationService("output");
        var service = CreateService(
            new ToolCallingLlmClient(
                new LlmResponse(null, [new ToolCall("call-3", "terminal_start", TerminalStartArgs)]),
                new LlmResponse("finished", null)),
            tools,
            new ThrowingProjector());

        var frames = await DrainAsync(service.ExecuteStreamAsync(
            CreateDispatchRequest("session-presentation-fail-open")));

        Assert.AreEqual(
            "generic",
            PresentationKind(FindFrame(frames, SseEventTypes.ToolCall)),
            "投射器抛异常必须降级 generic，且事件仍产出（fail-open）。");
        Assert.AreEqual("generic", PresentationKind(FindFrame(frames, SseEventTypes.ToolResult)));
        Assert.AreEqual(1, tools.Requests.Count, "展示失败绝不允许阻断工具调用。");
    }

    // ── 帧读取助手 ──────────────────────────────────────────────────────────
    private static ServerSentEventFrame FindFrame(
        IReadOnlyList<ServerSentEventFrame> frames,
        string eventName)
    {
        var frame = frames.FirstOrDefault(f => f.Event == eventName);
        Assert.IsNotNull(frame, $"{eventName} 帧必须存在；实际帧：{string.Join(",", frames.Select(f => f.Event))}");
        return frame!;
    }

    private static JsonElement Presentation(ServerSentEventFrame frame)
    {
        using var document = JsonDocument.Parse(frame.Data);
        Assert.IsTrue(
            document.RootElement.TryGetProperty("presentation", out var presentation),
            $"payload 必须带 presentation：{frame.Data}");
        return presentation.Clone();
    }

    private static string PresentationKind(ServerSentEventFrame frame)
    {
        var presentation = Presentation(frame);
        Assert.AreEqual(JsonValueKind.Object, presentation.ValueKind);
        return presentation.GetProperty("kind").GetString()!;
    }

    private static string? PresentationMetaString(ServerSentEventFrame frame, string key)
        => PresentationMeta(frame, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static int? PresentationMetaInt(ServerSentEventFrame frame, string key)
        => PresentationMeta(frame, key) is { ValueKind: JsonValueKind.Number } value ? value.GetInt32() : null;

    private static JsonElement? PresentationMeta(ServerSentEventFrame frame, string key)
    {
        var presentation = Presentation(frame);
        return presentation.TryGetProperty("meta", out var meta)
               && meta.ValueKind == JsonValueKind.Object
               && meta.TryGetProperty(key, out var value)
            ? value
            : null;
    }

    /// <summary>
    /// 流式路径必须写 <c>tool_runner</c> 活动：<c>tool_stats</c> 只读这一路。
    /// 2026-11-26 实测：<c>runtime_activity</c> 全表非子代理（非 <c>-sub-</c> session）的
    /// <c>tool_runner</c> 行数为 0，而同一主会话同期写了 72181 条 <c>agent_execution</c> /
    /// 47142 条 <c>llm_gateway</c> —— 工具诊断对主循环完全失明，于是把「窗口内没有」
    /// 渲染成「工具不存在」。本用例住在该文件是因为这里是唯一以真实工具调用驱动
    /// <see cref="AgentExecutionService.ExecuteStreamAsync"/> 的夹具。
    /// </summary>
    [TestMethod]
    public async Task StreamingToolCall_RecordsToolRunnerActivity()
    {
        var activities = new RecordingActivitySink();
        var tools = new StubToolInvocationService(TerminalResultJson);
        var service = CreateService(
            new ToolCallingLlmClient(
                new LlmResponse(null, [new ToolCall("call-activity", "terminal_start", TerminalStartArgs)]),
                new LlmResponse("finished", null)),
            tools,
            activitySink: activities);

        await DrainAsync(service.ExecuteStreamAsync(CreateDispatchRequest("session-tool-activity")));

        var recorded = activities.Activities
            .Where(a => a.Component == RuntimeActivityComponents.ToolRunner
                        && a.Operation == "execute_tool")
            .ToList();
        Assert.HasCount(1, recorded, "一次工具调用必须恰好落一条 tool_runner 活动。");
        Assert.AreEqual(RuntimeActivityStatuses.Succeeded, recorded[0].Status);
        Assert.AreEqual(
            "terminal_start",
            recorded[0].Metadata!.GetValueOrDefault("tool_name"),
            "活动元数据必须携带 tool_name，否则 tool_stats 无法归组。");
        Assert.AreEqual(
            "session-tool-activity",
            recorded[0].Metadata!.GetValueOrDefault("session_id"));
    }

    /// <summary>
    /// 失败分支必须落 <c>Failed</c> 活动并携带 <c>error_message</c>。
    /// 成功用例守不住这里：把失败写成 <c>Succeeded</c>、或干脆不写，成功路径都仍然是绿的，
    /// 而 <c>tool_stats</c> 会把真实失败计成成功、或静默不计。
    /// </summary>
    [TestMethod]
    public async Task StreamingToolCall_FailureRecordsFailedToolRunnerActivity()
    {
        var activities = new RecordingActivitySink();
        var tools = new StubToolInvocationService(
            TerminalResultJson, success: false, error: "boom-from-stub");
        var service = CreateService(
            new ToolCallingLlmClient(
                new LlmResponse(null, [new ToolCall("call-failed-activity", "terminal_start", TerminalStartArgs)]),
                new LlmResponse("finished", null)),
            tools,
            activitySink: activities);

        await DrainAsync(service.ExecuteStreamAsync(CreateDispatchRequest("session-tool-failed")));

        var recorded = activities.Activities
            .Where(a => a.Component == RuntimeActivityComponents.ToolRunner
                        && a.Operation == "execute_tool")
            .ToList();
        Assert.HasCount(1, recorded, "失败的工具调用也必须恰好落一条 tool_runner 活动。");
        Assert.AreEqual(RuntimeActivityStatuses.Failed, recorded[0].Status);
        Assert.AreEqual(
            "terminal_start",
            recorded[0].Metadata!.GetValueOrDefault("tool_name"));
        Assert.AreEqual(
            "boom-from-stub",
            recorded[0].Metadata!.GetValueOrDefault("error_message"),
            "失败活动必须携带 error_message，否则诊断只能看到「失败了」而不知道原因。");
        Assert.AreEqual(
            "session-tool-failed",
            recorded[0].Metadata!.GetValueOrDefault("session_id"));
    }

    /// <summary>
    /// 失败活动的 <c>error_message</c> 必须被截到 500 字符（+省略号）。
    /// 工具错误可能是一整段输出或堆栈：不截断就会把一条活动撑到几 KB，
    /// 并在每次失败时按同样体积重复落库。此前的用例都用短错误，守不住这条边界。
    /// </summary>
    [TestMethod]
    public async Task StreamingToolCall_FailureErrorIsTruncatedTo500Chars()
    {
        const int limit = 500;
        var longError = new string('e', limit * 3);
        var activities = new RecordingActivitySink();
        var tools = new StubToolInvocationService(
            TerminalResultJson, success: false, error: longError);
        var service = CreateService(
            new ToolCallingLlmClient(
                new LlmResponse(null, [new ToolCall("call-long-error", "terminal_start", TerminalStartArgs)]),
                new LlmResponse("finished", null)),
            tools,
            activitySink: activities);

        await DrainAsync(service.ExecuteStreamAsync(CreateDispatchRequest("session-tool-long-error")));

        var recorded = activities.Activities
            .Where(a => a.Component == RuntimeActivityComponents.ToolRunner
                        && a.Operation == "execute_tool")
            .ToList();
        Assert.HasCount(1, recorded);
        var message = recorded[0].Metadata!.GetValueOrDefault("error_message");
        Assert.IsNotNull(message);
        Assert.AreEqual(
            limit + 1,
            message!.Length,
            "error_message 应为 500 字符 + 1 个省略号，否则单条活动会被超长错误撑大。");
        Assert.AreEqual(new string('e', limit) + "…", message);
    }

    [TestMethod]
    [DataRow(true, "Completed the requested operation successfully; no remaining actions.", AgentLoopStopReason.Done)]
    [DataRow(false, "The command could not run because the workspace is offline. Task failed.", AgentLoopStopReason.Failed)]
    [DataRow(true, null, AgentLoopStopReason.Failed)]
    [DataRow(true, null, AgentLoopStopReason.MaxRoundsReached)]
    public async Task StreamingCompletion_ReportsOnlyTheFinalOutcome(
        bool toolSucceeded, string? reply, AgentLoopStopReason expected)
    {
        var first = new LlmResponse(null, [new ToolCall("outcome", "terminal_start", TerminalStartArgs)]);
        // With no second response, the scripted provider throws on every retry.
        var llm = reply is null
            ? new ToolCallingLlmClient(first)
            : new ToolCallingLlmClient(first, new LlmResponse(reply, null));
        var hook = new StreamCompletionProbe();
        var tools = new StubToolInvocationService(TerminalResultJson, toolSucceeded, toolSucceeded ? null : "offline");
        var service = CreateService(llm, tools, hooks: [hook]);

        var request = CreateDispatchRequest(Guid.NewGuid().ToString("N")) with
        {
            MaxRounds = expected == AgentLoopStopReason.MaxRoundsReached ? 1 : 4,
        };
        var frames = await DrainAsync(service.ExecuteStreamAsync(request));

        using var done = JsonDocument.Parse(FindFrame(frames, SseEventTypes.Done).Data);
        if (expected != AgentLoopStopReason.MaxRoundsReached)
            Assert.AreEqual(expected == AgentLoopStopReason.Failed, done.RootElement.GetProperty("isError").GetBoolean());
        Assert.AreEqual(expected == AgentLoopStopReason.Done ? 1 : 0, hook.CompletedCount);
        CollectionAssert.AreEqual(new[] { expected }, hook.Reasons);
    }

    private sealed class StreamCompletionProbe : IAgentLoopHook
    {
        public int CompletedCount { get; private set; }
        public List<AgentLoopStopReason> Reasons { get; } = [];

        public Task OnCompletedAsync(AgentLoopContext context, string finalMessage, CancellationToken ct = default)
        {
            CompletedCount++;
            return Task.CompletedTask;
        }

        public Task OnLoopCompleteAsync(AgentLoopContext context, string finalMessage,
            AgentLoopStopReason stopReason, CancellationToken ct = default)
        {
            Reasons.Add(stopReason);
            return Task.CompletedTask;
        }
    }

    // ── Fixture ────────────────────────────────────────────────────────────
    private static async Task<List<ServerSentEventFrame>> DrainAsync(
        IAsyncEnumerable<ServerSentEventFrame> frames)
    {
        var collected = new List<ServerSentEventFrame>();
        await foreach (var frame in frames)
            collected.Add(frame);
        return collected;
    }

    private static AgentExecutionService CreateService(
        IRuntimeLlmClient llm,
        IToolInvocationService tools,
        IToolPresentationProjector? projector = null,
        IEnumerable<IAgentLoopHook>? hooks = null,
        IExecutionEnvironmentProvider? executionEnvironment = null,
        IRuntimeActivitySink? activitySink = null)
    {
        var sessionManager = new AgentSessionManager(NullLogger<AgentSessionManager>.Instance);
        var runtimeSessionStore = new InMemoryRuntimeSessionStore();
        var memory = new FakeMemoryEngine();
        var sandbox = new SandboxExecutor(NullLogger<SandboxExecutor>.Instance);
        var guardrails = new AgentExecutionGuardrails();
        var controlRegistry = new ExecutionControlRegistry();
        var journal = new ExecutionJournal();
        var completionPolicy = new CompletionPolicy();
        var skillPackageRegistry = new AgentSkillPackageRegistry();
        var skillRuntime = new SkillRuntime(
            Array.Empty<IAgentSkill>(), sandbox, NullLogger<SkillRuntime>.Instance);
        var promptBuilder = new SystemPromptBuilder(
            memory, skillRuntime, skillPackageRegistry,
            NullLogger<SystemPromptBuilder>.Instance,
            new StartupEnvironmentInfo());
        var contextPipeline = new ContextPipeline(
            memory,
            skillRuntime,
            skillPackageRegistry,
            promptBuilder,
            new MemoryCache(new MemoryCacheOptions()),
            new ContextAssemblyStore(),
            NullLogger<ContextPipeline>.Instance,
            executionEnvironment ?? new FakeEnvironmentProvider());
        var contextManager = new ContextWindowManager(
            sessionManager,
            runtimeSessionStore,
            controlRegistry,
            journal,
            NullLogger<ContextWindowManager>.Instance);
        var sessionExecutionGate = new SessionExecutionGate(NullLogger<SessionExecutionGate>.Instance);
        var skillPackageDownloader = new SkillPackageDownloadService(
            new FakeHttpClientFactory(), NullLogger<SkillPackageDownloadService>.Instance);

        return new AgentExecutionService(
            sessionManager,
            runtimeSessionStore,
            memory,
            sandbox,
            llm,
            skillRuntime,
            guardrails,
            controlRegistry,
            journal,
            completionPolicy,
            skillPackageRegistry,
            skillPackageDownloader,
            hooks ?? Array.Empty<IAgentLoopHook>(),
            contextPipeline,
            contextManager,
            NullLogger<AgentExecutionService>.Instance,
            sessionExecutionGate,
            toolInvocationService: tools,
            toolPresentationProjector: projector,
            activitySink: activitySink);
    }

    private static RuntimeDispatchRequest CreateDispatchRequest(string sessionId) => new()
    {
        SessionId = sessionId,
        AgentTemplateId = "workspace-task-agent",
        MessageText = "run the tool",
        MessageId = $"msg-{sessionId}",
        WorkspaceId = "ws-1",
        AgentInstanceId = "agent-1",
        LlmConfig = new LlmConfig { ModelId = "test-model", MaxContextTokens = 8192 },
        SuppressContextAutoCompaction = true,
        MaxRounds = 4,
    };

    /// <summary>脚本化流式 LLM：按轮次出队；有 tool calls 时发 name/args 增量。</summary>
    private sealed class ToolCallingLlmClient(params LlmResponse[] responses) : IRuntimeLlmClient
    {
        private readonly Queue<LlmResponse> _responses = new(responses);
        public List<IReadOnlyList<ChatMessage>> StreamRequests { get; } = [];
        public List<IReadOnlyList<ChatMessage>> BufferedRequests { get; } = [];

        public Task<LlmResponse> ChatAsync(
            string workspaceId,
            string sessionId,
            string agentTemplateId,
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmConfig? llmConfig = null,
            CancellationToken ct = default)
        {
            BufferedRequests.Add(messages.ToArray());
            return Task.FromResult(Dequeue());
        }

        public async IAsyncEnumerable<StreamDelta> ChatStreamAsync(
            string workspaceId,
            string sessionId,
            string agentTemplateId,
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmConfig? llmConfig = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            StreamRequests.Add(messages.ToArray());
            var response = Dequeue();
            for (var i = 0; i < (response.ToolCalls?.Count ?? 0); i++)
            {
                var call = response.ToolCalls![i];
                yield return new StreamDelta
                {
                    ToolCallIndex = i,
                    ToolCallId = call.Id,
                    ToolCallNameDelta = call.Name,
                    ToolCallArgsDelta = call.ArgumentsJson,
                };
            }

            yield return new StreamDelta
            {
                ContentDelta = response.Content,
                Usage = response.Usage,
                FinishReason = response.ToolCalls?.Count > 0 ? "tool_calls" : "stop",
            };

            await Task.CompletedTask;
        }

        private LlmResponse Dequeue()
            => _responses.Count > 0
                ? _responses.Dequeue()
                : throw new InvalidOperationException("Scripted LLM exhausted: more rounds than scripted responses.");
    }

    private sealed class StubToolInvocationService(string output, bool success = true, string? error = null)
        : IToolInvocationService
    {
        public List<ToolInvocationRequest> Requests { get; } = [];

        public Task<ToolInvocationResult> InvokeAsync(
            ToolInvocationRequest request,
            CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ToolInvocationResult
            {
                Success = success,
                ToolCallId = request.ToolCallId,
                ToolName = request.ToolName,
                Output = success ? output : "",
                Error = error,
            });
        }
    }

    private sealed class ThrowingProjector : IToolPresentationProjector
    {
        public JsonElement Project(string? toolId, string? argumentsJson, string? resultJson)
            => throw new InvalidOperationException("presentation projector blew up");
    }

    private sealed class FakeMemoryEngine : IMemoryEngine
    {
        public string? BuildMemoryContext(
            string sessionId, string? workspaceId, string? agentId, string? parentSessionId = null)
            => null;

        public Task<string?> RecallWithIntentAsync(
            string userMessage, string workspaceId, string agentId,
            string? sessionId = null, int maxTokens = 2000, CancellationToken ct = default)
            => Task.FromResult<string?>(null);

        public void WriteBack(
            string llmReply, string sessionId, string? workspaceId, string source,
            string? agentId = null, string? parentSessionId = null) { }

        public void ClearSession(string sessionId) { }
    }

    private sealed class FakeEnvironmentProvider : IExecutionEnvironmentProvider
    {
        public string OsDescription => "TestOS";
        public string OsArchitecture => "X64";
        public string RuntimeVersion => "10.0";
        public string AppBaseDirectory => "E:\\app";
        public string PathSeparator => "\\";
        public bool IsContainer => false;
        public string DefaultShell => "powershell";
        public string EnvironmentFingerprint => "test-env";
        public string? GetWorkspaceRoot(string workspaceId) => $"E:\\workspaces\\{workspaceId}";
    }

    private sealed class FakeHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class RecordingActivitySink : IRuntimeActivitySink
    {
        public List<RuntimeActivity> Activities { get; } = [];

        public Task RecordAsync(RuntimeActivity activity, CancellationToken ct = default)
        {
            Activities.Add(activity);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RuntimeActivity>> QueryAsync(
            RuntimeActivityQuery query, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RuntimeActivity>>([]);
    }
}
