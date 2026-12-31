using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Diagnostics;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingGateway.Llm;
using PuddingRuntime.Services;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class LlmStreamObservabilityTests
{
    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CompactionAfterSseYield_RebindsFrozenVisionRouteAtBufferedInvocation(bool useFacade)
    {
        var context = new FrozenVisionContextAccessor();
        var route = new LlmRouteSnapshot("provider-a", "test-model", "responses", ["vision"]);
        var handler = new CapturingResponsesHandler();
        var resolver = new FixedVisualArtifactResolver();
        var client = new DirectLlmClient(new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(protocol: "responses"), NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            visualArtifactResolver: resolver, frozenVisionContext: context);
        var invoker = new AgentExecutionLlmInvoker(client,
            useFacade ? new LlmInvocationService(client, NullLogger<LlmInvocationService>.Instance) : null,
            NoOpKeyVaultService.Instance, NullLogger.Instance, frozenVisionContext: context);
        var config = new LlmConfig { Endpoint = "https://provider.test/v1", ApiKey = "test-key", ModelId = "test-model" };
        var request = new RuntimeDispatchRequest
        {
            WorkspaceId = "default", SessionId = "session-compact", AgentTemplateId = "template",
            MessageText = "continue", CallerLlmSnapshot = route,
            LlmProfile = new LlmInvocationProfile { ProfileId = "test-profile", ProviderId = "provider-a", ModelId = "test-model" },
        };

        async IAsyncEnumerable<int> Agent()
        {
            using var entry = context.Push(route);
            yield return 0;
            var result = await invoker.InvokeAsync(request, "agent",
                [new ChatMessage(ChatRole.User, "historical screenshot", VisualArtifactIds: ["artifact-user"]),
                 new ChatMessage(ChatRole.User, WarmPrefixCompaction.SummaryInstruction)],
                [], config, null, true, 0, CancellationToken.None, purpose: LlmCallPurposes.Compaction);
            Assert.IsTrue(result.Success, result.ExecutionError);
            yield return 1;
        }

        await foreach (var _ in Agent())
            Assert.IsNull(context.Current, "The frozen route must not leak into the SSE consumer.");
        Assert.AreEqual(1, resolver.ResolveCount);
        StringAssert.Contains(handler.RequestBody!, "input_image");
    }

    [TestMethod]
    public async Task CompactionRecovery_ThroughFacadeAndResponsesWire_PreservesBudgetsFinishReasonAndUsage()
    {
        var handler = new TruncatedSummaryThenCompleteHandler();
        var activities = new RecordingActivitySink();
        var client = new DirectLlmClient(new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(protocol: "responses"), NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            activitySink: activities);
        var invoker = new AgentExecutionLlmInvoker(client,
            new LlmInvocationService(client, NullLogger<LlmInvocationService>.Instance),
            NoOpKeyVaultService.Instance, NullLogger.Instance);
        var mainConfig = new LlmConfig { Endpoint = "https://provider.test/v1", ApiKey = "test-key",
            ModelId = "test-model", MaxOutputTokens = 8192, ReasoningEffort = "high" };
        var summaryConfig = mainConfig with { MaxOutputTokens = 8010, ReasoningEffort = "none" };
        var request = new RuntimeDispatchRequest
        {
            WorkspaceId = "default", SessionId = "session", AgentTemplateId = "template", MessageText = "continue",
            LlmProfile = new LlmInvocationProfile { ProviderId = "provider-a", ProfileId = "profile", ModelId = "test-model" },
        };
        var result = await BoundedCompactionSummary.GenerateAsync(
            [new ChatMessage(ChatRole.User, "complete original source")],
            (messages, index) => invoker.InvokeAsync(request, "agent", messages, [], summaryConfig, null, true, 0,
                CancellationToken.None, purpose: LlmCallPurposes.Compaction),
            CancellationToken.None, allowance: new(4005, 108734, 90533));
        Assert.IsTrue(result.Success, result.ExecutionError);
        Assert.AreEqual(2, handler.Requests.Count);
        Assert.AreEqual("length", result.Attempts[0].FinishReason);
        Assert.AreEqual(0, result.Attempts[0].ReasoningTokens);
        Assert.AreEqual(8010, result.Attempts[0].CompletionTokens);
        Assert.AreEqual("complete checkpoint", result.Response!.Content);
        foreach (var body in handler.Requests)
        {
            using var json = JsonDocument.Parse(body);
            Assert.AreEqual("none", json.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
            Assert.AreEqual(8010, json.RootElement.GetProperty("max_output_tokens").GetInt32());
            StringAssert.Contains(body, "complete original source");
            Assert.IsFalse(body.Contains("DISCARDED PARTIAL"));
        }
        Assert.AreEqual("high", mainConfig.ReasoningEffort);
        Assert.IsTrue(activities.Activities.Any(a => a.Metadata.GetValueOrDefault("finish_reason") == "length"));
    }

    private sealed class TruncatedSummaryThenCompleteHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(ct));
            var truncated = Requests.Count == 1;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    status = truncated ? "incomplete" : "completed",
                    incomplete_details = new { reason = "max_output_tokens" },
                    output = new[] { new { type = "message", content = new[] { new
                    { type = "output_text", text = truncated ? "DISCARDED PARTIAL" : "complete checkpoint" } } } },
                    usage = new { input_tokens = 30292, output_tokens = truncated ? 8010 : 4,
                        output_tokens_details = new { reasoning_tokens = 0 } },
                }), Encoding.UTF8, "application/json"),
            };
        }
    }

    [TestMethod]
    public async Task ResponsesStream_AfterAgentYield_PreservesUserAndToolImagesAcrossRounds()
    {
        var context = new FrozenVisionContextAccessor();
        var route = new LlmRouteSnapshot("provider-a", "test-model", "responses", ["vision"]);
        var handler = new CapturingVisionStreamHandler();
        var resolver = new FixedVisualArtifactResolver();
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(protocol: "responses"),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            visualArtifactResolver: resolver, frozenVisionContext: context);
        var config = new LlmConfig { Endpoint = "https://provider.test/v1", ApiKey = "test-key", ModelId = "test-model" };

        async IAsyncEnumerable<int> Agent()
        {
            using var entryScope = context.Push(route);
            yield return 0;
            for (var round = 0; round < 2; round++)
            {
                await using var stream = client.ChatStreamAsync("default", "session-vision", "template",
                    [new ChatMessage(ChatRole.User, "inspect", VisualArtifactIds: ["artifact-user"]),
                     new ChatMessage(ChatRole.Assistant, null, ToolCalls: [new ToolCall("call-image", "image_reader", "{}")]),
                     new ChatMessage(ChatRole.Tool, "loaded", ToolCallId: "call-image", ContentParts: [new LlmImagePart("artifact-tool")])],
                    llmConfig: config).GetAsyncEnumerator();
                while (await context.MoveNextAsync(stream, route))
                    yield return round + 1;
            }
        }
        await foreach (var _ in Agent()) Assert.IsNull(context.Current);
        Assert.AreEqual(2, handler.Bodies.Count);
        foreach (var body in handler.Bodies)
        {
            using var json = JsonDocument.Parse(body);
            var input = json.RootElement.GetProperty("input");
            Assert.IsTrue(input[0].GetProperty("content").EnumerateArray().Any(p => p.GetProperty("type").GetString() == "input_image"));
            var toolOutput = input.EnumerateArray().Single(p => p.TryGetProperty("type", out var type) && type.GetString() == "function_call_output");
            Assert.AreEqual("call-image", toolOutput.GetProperty("call_id").GetString());
            Assert.IsTrue(toolOutput.GetProperty("output").EnumerateArray().Any(p => p.GetProperty("type").GetString() == "input_image"));
        }
        Assert.AreEqual(4, resolver.ResolveCount);
    }

    private sealed class CapturingVisionStreamHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"type\":\"response.output_text.delta\",\"delta\":\"seen\"}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    [TestMethod]
    public async Task ChatAsync_WhenModelProtocolIsResponses_RoutesToResponsesGateway()
    {
        var handler = new CapturingResponsesHandler();
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(protocol: "responses"),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory());

        var response = await client.ChatAsync(
            "default",
            "session-responses",
            "template-1",
            [new ChatMessage(ChatRole.User, "hello")],
            llmConfig: new LlmConfig
            {
                Endpoint = "https://provider.test/v1",
                ApiKey = "test-key",
                ModelId = "test-model",
            });

        Assert.AreEqual("ok", response.Content);
        Assert.AreEqual("/v1/responses", handler.RequestUri!.AbsolutePath);
        using var requestJson = JsonDocument.Parse(handler.RequestBody!);
        Assert.IsFalse(requestJson.RootElement.GetProperty("store").GetBoolean());
        Assert.IsTrue(requestJson.RootElement.TryGetProperty("input", out _));
        Assert.IsFalse(requestJson.RootElement.TryGetProperty("messages", out _));
    }

    [TestMethod]
    public async Task ChatStreamAsync_WhenTransportEndsBeforeFirstDelta_RetriesAndCompletes()
    {
        var telemetry = new RecordingTelemetrySink();
        var handler = new ResetBeforeHeadersHandler(failures: 1);
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(maxRetries: 1, retryDelaySeconds: 0),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            telemetrySink: telemetry);
        var deltas = new List<StreamDelta>();

        await foreach (var delta in client.ChatStreamAsync(
                           "default",
                           "session-retry",
                           "template-1",
                           [new ChatMessage(ChatRole.User, "hello")],
                           llmConfig: new LlmConfig
                           {
                               Endpoint = "https://provider.test/v1",
                               ApiKey = "test-key",
                               ModelId = "test-model",
                           }))
        {
            deltas.Add(delta);
        }

        Assert.AreEqual(2, handler.RequestCount);
        CollectionAssert.AreEqual(new[] { HttpVersion.Version11, HttpVersion.Version11 }, handler.Versions);
        Assert.HasCount(1, deltas);
        Assert.AreEqual("recovered", deltas[0].ContentDelta);
        Assert.IsTrue(telemetry.Metrics.Any(metric =>
            metric.Name == "llm.chat_stream" && metric.Status == TelemetryMetricStatuses.Retried));
        Assert.AreEqual(
            TelemetryMetricStatuses.Succeeded,
            telemetry.Metrics.Last(metric => metric.Name == "llm.chat_stream").Status);
    }

    [TestMethod]
    [DataRow("https://api.deepseek.com", 1, "1.1,2.0")]
    [DataRow("https://api.deepseek.com/v1", 2, "1.1,2.0,1.1")]
    [DataRow("https://api.deepseek.com.example.com", 1, "1.1,1.1")]
    [DataRow("https://api.deepseek.com:8443", 1, "1.1,1.1")]
    [DataRow("http://api.deepseek.com", 1, "1.1,1.1")]
    [DataRow("https://api.deepseek.com/", 1, "1.1,2.0", "responses")]
    [DataRow("https://api.deepseek.com/v1/responses", 2, "1.1,2.0,1.1", "responses")]
    [DataRow("https://api.deepseek.com.example.com", 1, "1.1,1.1", "responses")]
    public async Task ChatStreamAsync_PreHeaderReset_ChangesOnlyDeepSeekRetryTransport(
        string endpoint, int failures, string expectedVersions, string protocol = "openai")
    {
        var handler = new ResetBeforeHeadersHandler(failures);
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(maxRetries: 2, retryDelaySeconds: 0, protocol: protocol, endpoint: endpoint),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory());
        var deltas = new List<StreamDelta>();
        await foreach (var delta in client.ChatStreamAsync("default", "session", "template",
            [new ChatMessage(ChatRole.User, string.Concat(Enumerable.Repeat("check this line ", 22855)))],
            llmConfig: new LlmConfig { Endpoint = endpoint, ApiKey = "test-key", ModelId = "test-model" }))
            deltas.Add(delta);

        Assert.AreEqual(expectedVersions, string.Join(",", handler.Versions));
        var suffix = protocol == "responses" ? "/responses" : "/chat/completions";
        Assert.IsTrue(handler.Paths.All(path => path.EndsWith(suffix, StringComparison.Ordinal)));
        Assert.IsTrue(handler.Bodies[0].Length >= 365680);
        Assert.HasCount(1, handler.Bodies.Distinct().ToList());
        Assert.HasCount(1, deltas);
        Assert.AreEqual("recovered", deltas[0].ContentDelta);
    }

    [TestMethod]
    public void Diagnostics_NewDispatchDoesNotInheritPreviousResponseHeaders()
    {
        using var scope = LlmCallDiagnosticsScope.Begin();
        scope.MarkDispatch(100);
        scope.MarkHeaders();
        scope.MarkDispatch(200);

        var cause = LlmFailureDiagnostics.Classify(
            new HttpIOException(HttpRequestError.ResponseEnded, "response ended"), scope);
        Assert.AreEqual(DiagnosticCauseCode.ResponseHeadersReset, cause.Code);
        Assert.AreEqual("2", cause.Evidence[DiagnosticEvidenceKeys.DispatchCount]);
        Assert.AreEqual("false", cause.Evidence[DiagnosticEvidenceKeys.ResponseHeadersReceived]);
    }

    [TestMethod]
    [DataRow("openai")]
    [DataRow("responses")]
    public async Task ChatStreamAsync_WhenResponseNeverStarts_StopsAtConfiguredLimitAndReportsHeaderPhase(string protocol)
    {
        var handler = new ResetBeforeHeadersHandler(failures: 3);
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(maxRetries: 2, retryDelaySeconds: 0, protocol: protocol, endpoint: "https://api.deepseek.com"),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory());
        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.ChatStreamAsync("default", "session", "template",
                [new ChatMessage(ChatRole.User, "test")],
                llmConfig: new LlmConfig { Endpoint = "https://api.deepseek.com", ApiKey = "test-key", ModelId = "test-model" }))
                Assert.Fail("No delta expected.");
        });
        Assert.AreEqual(3, handler.RequestCount);
        CollectionAssert.AreEqual(new[] { HttpVersion.Version11, HttpVersion.Version20, HttpVersion.Version11 }, handler.Versions);
        var attempts = LlmFailureDiagnostics.GetAttempts(error);
        Assert.HasCount(3, attempts);
        Assert.IsTrue(attempts.All(a => a.CauseCode == DiagnosticCauseCode.ResponseHeadersReset
            && a.Phase == DiagnosticPhases.AwaitResponseHeadersWire));
    }

    [TestMethod]
    [DataRow("openai")]
    [DataRow("responses")]
    public async Task ChatStreamAsync_WhenTransportEndsAfterFirstDelta_DoesNotRetry(string protocol)
    {
        var handler = new FailAfterFirstDeltaHandler();
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(maxRetries: 2, retryDelaySeconds: 0, protocol: protocol),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory());
        var deltas = new List<StreamDelta>();

        var error = await Assert.ThrowsExactlyAsync<HttpIOException>(async () =>
        {
            await foreach (var delta in client.ChatStreamAsync(
                               "default",
                               "session-no-retry",
                               "template-1",
                               [new ChatMessage(ChatRole.User, "hello")],
                               llmConfig: new LlmConfig
                               {
                                   Endpoint = "https://provider.test/v1",
                                   ApiKey = "test-key",
                                   ModelId = "test-model",
                               }))
            {
                deltas.Add(delta);
            }
        });

        Assert.AreEqual(1, handler.RequestCount);
        Assert.HasCount(1, deltas);
        Assert.AreEqual("partial", deltas[0].ContentDelta);
        Assert.IsTrue(LlmFailureDiagnostics.TryGet(error, out var cause));
        Assert.IsFalse(cause.Retryable, "已有增量时，终态报告不得建议自动重试");
        Assert.AreEqual(DiagnosticCauseCode.ResponseReadReset, cause.Code);
        Assert.AreEqual(DiagnosticPhaseKind.ReadResponseStream, cause.Phase);
        Assert.AreEqual("true", cause.Evidence["has_yielded_delta"]);
        Assert.AreEqual(1, LlmFailureDiagnostics.GetAttempts(error).Count);
    }

    [TestMethod]
    public async Task ChatStreamAsync_WithContinuousChunks_CanExceedLegacyTotalStreamTimeout()
    {
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(new ScheduledSseHandler())),
            new TestLlmConfigService(streamTimeoutSeconds: 1, maxRetries: 0),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory());
        var deltas = new List<StreamDelta>();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        await foreach (var delta in client.ChatStreamAsync(
                           "default",
                           "session-sliding-stream",
                           "template-1",
                           [new ChatMessage(ChatRole.User, "hello")],
                           llmConfig: new LlmConfig
                           {
                               Endpoint = "https://provider.test/v1",
                               ApiKey = "test-key",
                               ModelId = "test-model",
                           }))
        {
            deltas.Add(delta);
        }

        stopwatch.Stop();
        Assert.HasCount(3, deltas);
        Assert.AreEqual("ABC", string.Concat(deltas.Select(delta => delta.ContentDelta)));
        Assert.IsGreaterThan(
            TimeSpan.FromSeconds(1),
            stopwatch.Elapsed,
            "Continuous chunks should outlive the old fixed total stream timeout.");
    }

    [TestMethod]
    public void IsTransientError_DistinguishesTransportFailuresFromProtocolErrors()
    {
        var responseEnded = new HttpIOException(HttpRequestError.ResponseEnded, "response ended");

        Assert.IsTrue(DirectLlmClient.IsTransientError(responseEnded, isTimeout: false));
        Assert.IsTrue(DirectLlmClient.IsTransientError(
            new HttpRequestException("transport", responseEnded),
            isTimeout: false));
        Assert.IsTrue(DirectLlmClient.IsTransientError(
            new HttpRequestException("server", inner: null, HttpStatusCode.ServiceUnavailable),
            isTimeout: false));
        Assert.IsFalse(DirectLlmClient.IsTransientError(
            new HttpRequestException("bad request", inner: null, HttpStatusCode.BadRequest),
            isTimeout: false));
        Assert.IsFalse(DirectLlmClient.IsTransientError(new JsonException("invalid SSE"), isTimeout: false));
    }

    [TestMethod]
    public async Task ChatAsync_TextOnlyModel_DoesNotSerializeHistoricalVisualArtifact()
    {
        // V5：视觉能力由冻结快照决定；本用例未推送快照且配置声明 supportsVision:false ⇒ fail closed。
        var handler = new CapturingJsonHandler();
        var resolver = new FixedVisualArtifactResolver();
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(supportsVision: false),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            visualArtifactResolver: resolver);

        await client.ChatAsync(
            "default",
            "session-text-only",
            "template-1",
            [new ChatMessage(ChatRole.User, "hello", VisualArtifactIds: ["artifact-1"])],
            llmConfig: new LlmConfig
            {
                Endpoint = "https://provider.test/v1",
                ApiKey = "test-key",
                ModelId = "test-model",
            });

        using var body = JsonDocument.Parse(handler.RequestBody!);
        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.AreEqual(JsonValueKind.String, content.ValueKind);
        Assert.AreEqual("hello", content.GetString());
        Assert.AreEqual(0, resolver.ResolveCount);
    }

    [TestMethod]
    public async Task ChatAsync_VisionModel_SerializesResolvedVisualArtifact()
    {
        var handler = new CapturingJsonHandler();
        var resolver = new FixedVisualArtifactResolver();
        // V5 能力单源化：视觉能力由冻结快照（LlmRouteSnapshot.CapabilityTags 含 "vision"）决定，
        // TestLlmConfigService 的 supportsVision 配置项不再参与判定，保留仅为覆盖模型目录解析路径。
        var frozenVisionContext = new FrozenVisionContextAccessor();
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(supportsVision: true),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            visualArtifactResolver: resolver,
            frozenVisionContext: frozenVisionContext);

        using (frozenVisionContext.Push(new LlmRouteSnapshot(
                   "provider-a",
                   "test-model",
                   "openai",
                   ["text", "vision"])))
        {
            await client.ChatAsync(
                "default",
                "session-vision",
                "template-1",
                [new ChatMessage(ChatRole.User, "hello", VisualArtifactIds: ["artifact-1"])],
                llmConfig: new LlmConfig
                {
                    Endpoint = "https://provider.test/v1",
                    ApiKey = "test-key",
                    ModelId = "test-model",
                });
        }

        using var body = JsonDocument.Parse(handler.RequestBody!);
        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.AreEqual(JsonValueKind.Array, content.ValueKind);
        Assert.AreEqual("text", content[0].GetProperty("type").GetString());
        Assert.AreEqual("image_url", content[1].GetProperty("type").GetString());
        Assert.AreEqual(1, resolver.ResolveCount);
    }

    [TestMethod]
    public async Task ChatAsync_WithoutFrozenVisionContext_DoesNotSerializeVisualArtifactEvenIfConfigDeclaresVision()
    {
        // fail-closed 语义：无冻结快照（非 Coordinator 直连派发路径）时，即使模型配置
        // 声明 vision 也不序列化图片，不得静默放宽能力（ADR-077 V5）。
        var handler = new CapturingJsonHandler();
        var resolver = new FixedVisualArtifactResolver();
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(supportsVision: true),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            visualArtifactResolver: resolver);

        await client.ChatAsync(
            "default",
            "session-vision-fail-closed",
            "template-1",
            [new ChatMessage(ChatRole.User, "hello", VisualArtifactIds: ["artifact-1"])],
            llmConfig: new LlmConfig
            {
                Endpoint = "https://provider.test/v1",
                ApiKey = "test-key",
                ModelId = "test-model",
            });

        using var body = JsonDocument.Parse(handler.RequestBody!);
        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.AreEqual(JsonValueKind.String, content.ValueKind);
        Assert.AreEqual("hello", content.GetString());
        Assert.AreEqual(0, resolver.ResolveCount);
    }

    [TestMethod]
    public async Task ChatAsync_TextOnlyModel_DoesNotSerializeHistoricalAudioArtifact()
    {
        var handler = new CapturingJsonHandler();
        var resolver = new FixedAudioArtifactResolver();
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(supportsAudio: false),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            audioArtifactResolver: resolver);

        await client.ChatAsync(
            "default",
            "session-text-audio",
            "template-1",
            [new ChatMessage(ChatRole.User, "hello", AudioArtifactIds: ["audio-1"])],
            llmConfig: new LlmConfig
            {
                Endpoint = "https://provider.test/v1",
                ApiKey = "test-key",
                ModelId = "test-model",
            });

        using var body = JsonDocument.Parse(handler.RequestBody!);
        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.AreEqual(JsonValueKind.String, content.ValueKind);
        Assert.AreEqual("hello", content.GetString());
        Assert.AreEqual(0, resolver.ResolveCount);
    }

    [TestMethod]
    public async Task ChatAsync_AudioModel_SerializesResolvedAudioArtifact()
    {
        var handler = new CapturingJsonHandler();
        var resolver = new FixedAudioArtifactResolver();
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(supportsAudio: true),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            audioArtifactResolver: resolver);

        await client.ChatAsync(
            "default",
            "session-native-audio",
            "template-1",
            [new ChatMessage(ChatRole.User, "请回答录音内容", AudioArtifactIds: ["audio-1"])],
            llmConfig: new LlmConfig
            {
                Endpoint = "https://provider.test/v1",
                ApiKey = "test-key",
                ModelId = "test-model",
            });

        using var body = JsonDocument.Parse(handler.RequestBody!);
        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.AreEqual(JsonValueKind.Array, content.ValueKind);
        Assert.AreEqual("text", content[0].GetProperty("type").GetString());
        Assert.AreEqual("input_audio", content[1].GetProperty("type").GetString());
        Assert.AreEqual(
            "data:audio/wav;base64,UklGRg==",
            content[1].GetProperty("input_audio").GetProperty("data").GetString());
        Assert.AreEqual(
            "wav",
            content[1].GetProperty("input_audio").GetProperty("format").GetString());
        Assert.AreEqual(1, resolver.ResolveCount);
    }

    [TestMethod]
    public async Task ChatStreamAsync_WhenProviderNeverYieldsChunk_RecordsFirstChunkWaitMetric()
    {
        var telemetry = new RecordingTelemetrySink();
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(new HangingStreamHandler())),
            new TestLlmConfigService(streamTimeoutSeconds: 1),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            telemetrySink: telemetry);

        try
        {
            await foreach (var _ in client.ChatStreamAsync(
                               "default",
                               "session-1",
                               "template-1",
                               [new ChatMessage(ChatRole.User, "hello")],
                               llmConfig: new LlmConfig
                               {
                                   Endpoint = "https://provider.test/v1",
                                   ApiKey = "test-key",
                                   ModelId = "test-model",
                               }))
            {
            }
        }
        catch (OperationCanceledException)
        {
        }

        Assert.IsFalse(telemetry.Metrics.Any(m => m.Name.StartsWith("llm.stream.", StringComparison.Ordinal)));
        var terminalMetric = telemetry.Metrics.Single(m => m.Name == "llm.chat_stream");
        Assert.AreEqual("false", terminalMetric.Dimensions!["first_chunk_received"]);
        Assert.AreEqual(TelemetryMetricStatuses.Failed, terminalMetric.Status);
        Assert.AreEqual("true", terminalMetric.Dimensions!["stream_no_chunks"]);
        Assert.IsGreaterThanOrEqualTo(900L, long.Parse(terminalMetric.Dimensions["stream_first_chunk_wait_ms"]));
    }

    [TestMethod]
    public async Task ChatStreamAsync_TtftMetadata_CountsOnlyNonEmptyModelDeltas()
    {
        var telemetry = new RecordingTelemetrySink();
        // First provider chunk carries only a role: it is transport progress, not model output.
        const string sse = """
            data: {"id":"c1","choices":[{"delta":{"role":"assistant"},"finish_reason":null}]}

            data: {"id":"c1","choices":[{"delta":{"reasoning_content":"think"},"finish_reason":null}]}

            data: {"id":"c1","choices":[{"delta":{"content":"answer"},"finish_reason":"stop"}]}

            data: [DONE]

            """;
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(new StaticSseHandler(sse))),
            new TestLlmConfigService(),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            telemetrySink: telemetry);

        var deltaCount = 0;
        await foreach (var _ in client.ChatStreamAsync(
                           "default",
                           "session-ttft",
                           "template-1",
                           [new ChatMessage(ChatRole.User, "hello")],
                           llmConfig: new LlmConfig
                           {
                               Endpoint = "https://provider.test/v1",
                               ApiKey = "test-key",
                               ModelId = "test-model",
                           }))
        {
            deltaCount++;
        }

        Assert.AreEqual(2, deltaCount, "The role-only chunk must not surface as a model delta.");

        var dimensions = telemetry.Metrics.Single(metric => metric.Name == "llm.chat_stream").Dimensions!;
        Assert.IsFalse(telemetry.Metrics.Any(m => m.Name.StartsWith("llm.stream.", StringComparison.Ordinal)));
        Assert.IsTrue(dimensions.ContainsKey("stream_provider_gap_count"));
        Assert.IsTrue(dimensions.ContainsKey("stream_provider_read_avg_ms"));
        Assert.IsTrue(dimensions.ContainsKey("stream_gateway_parse_max_ms"));
        Assert.AreEqual("provider_dispatch", dimensions["stream_ttft_source"]);
        Assert.IsTrue(long.TryParse(dimensions["stream_ttft_ms"], out var ttft), "TTFT must be a number once a model delta arrives.");
        Assert.IsTrue(long.TryParse(dimensions["stream_ttft_reasoning_ms"], out var reasoning));
        Assert.IsTrue(long.TryParse(dimensions["stream_ttft_content_ms"], out var content));
        Assert.IsTrue(content >= reasoning, "Content follows reasoning, so its dispatch-relative TTFT cannot be earlier.");
        Assert.IsFalse(string.IsNullOrEmpty(dimensions["stream_provider_headers_ms"]), "Provider header timing must be reported.");
    }
    [TestMethod]
    public async Task ChatStreamAsync_NoModelDelta_LeavesTtftUncollected()
    {
        var telemetry = new RecordingTelemetrySink();
        const string sse = """
            data: {"id":"c1","choices":[{"delta":{"role":"assistant"},"finish_reason":"stop"}]}

            data: [DONE]

            """;
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(new StaticSseHandler(sse))),
            new TestLlmConfigService(),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            telemetrySink: telemetry);

        await foreach (var _ in client.ChatStreamAsync(
                           "default",
                           "session-no-model-delta",
                           "template-1",
                           [new ChatMessage(ChatRole.User, "hello")],
                           llmConfig: new LlmConfig
                           {
                               Endpoint = "https://provider.test/v1",
                               ApiKey = "test-key",
                               ModelId = "test-model",
                           }))
        {
        }

        var dimensions = telemetry.Metrics.Last(metric => metric.Name == "llm.chat_stream").Dimensions!;
        Assert.AreEqual("unavailable", dimensions["stream_ttft_source"]);
        Assert.AreEqual(string.Empty, dimensions["stream_ttft_ms"], "Not collected must be empty, never 0.");
    }

    [TestMethod]
    public async Task ProviderRateLimiter_AcquireAsync_ReturnsStructuredLeaseDiagnostics()
    {
        var limiter = new ProviderRateLimiter(
            new TestLlmConfigService(maxConcurrentRequests: 1),
            NullLogger<ProviderRateLimiter>.Instance);

        using var lease = await limiter.AcquireAsync("provider-a", "model-a");

        var leaseType = lease.GetType();
        Assert.IsNotNull(leaseType.GetProperty("WaitMs"));
        Assert.IsNotNull(leaseType.GetProperty("MaxConcurrent"));
        Assert.IsNotNull(leaseType.GetProperty("AvailableBeforeAcquire"));
        Assert.IsNotNull(leaseType.GetProperty("AvailableAfterAcquire"));
    }

    [TestMethod]
    public async Task ChatStreamAsync_WhenRateLimitWaitTimesOut_RecordsRateLimitWaitMetric()
    {
        var telemetry = new RecordingTelemetrySink();
        var configService = new TestLlmConfigService(streamTimeoutSeconds: 1, maxConcurrentRequests: 1);
        var limiter = new ProviderRateLimiter(configService, NullLogger<ProviderRateLimiter>.Instance);
        using var heldLease = await limiter.AcquireAsync("provider-a", "test-model");
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(new HangingStreamHandler())),
            configService,
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            telemetrySink: telemetry,
            rateLimiter: limiter);

        try
        {
            await foreach (var _ in client.ChatStreamAsync(
                               "default",
                               "session-1",
                               "template-1",
                               [new ChatMessage(ChatRole.User, "hello")],
                               llmConfig: new LlmConfig
                               {
                                   Endpoint = "https://provider.test/v1",
                                   ApiKey = "test-key",
                                   ModelId = "test-model",
                               }))
            {
            }
        }
        catch (OperationCanceledException)
        {
        }

        var rateLimitMetric = telemetry.Metrics.SingleOrDefault(m => m.Name == "llm.rate_limit.wait");
        Assert.IsNotNull(rateLimitMetric);
        Assert.AreEqual(TelemetryMetricStatuses.Failed, rateLimitMetric.Status);
        Assert.AreEqual("false", rateLimitMetric.Dimensions!["rate_limit_acquired"]);
        Assert.AreEqual("provider-a", rateLimitMetric.Dimensions["rate_limit_provider_id"]);
        Assert.AreEqual("test-model", rateLimitMetric.Dimensions["rate_limit_model"]);
        Assert.IsGreaterThanOrEqualTo(900L, rateLimitMetric.DurationMs.GetValueOrDefault());

        var terminalMetric = telemetry.Metrics.Last(m => m.Name == "llm.chat_stream");
        Assert.AreEqual(TelemetryMetricStatuses.Failed, terminalMetric.Status);
        Assert.AreEqual("true", terminalMetric.Dimensions!["rate_limit_waited"]);
        Assert.IsGreaterThanOrEqualTo(900L, long.Parse(terminalMetric.Dimensions["rate_limit_wait_ms"]));
    }

    private sealed class FixedHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StaticSseHandler(string sse) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            });
    }

    private sealed class CapturingJsonHandler : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}",
                    Encoding.UTF8,
                    "application/json"),
            };
        }
    }

    private sealed class CapturingResponsesHandler : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"ok"}]}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        }
    }

    private sealed class FixedVisualArtifactResolver : IVisualArtifactResolver
    {
        public int ResolveCount { get; private set; }

        public Task<VisualArtifactResolveResult?> ResolveAsync(
            string workspaceId,
            string artifactId,
            CancellationToken ct = default, string detail = PuddingCode.Models.VisionContentPartDetails.Original)
        {
            ResolveCount++;
            return Task.FromResult<VisualArtifactResolveResult?>(new(
                artifactId,
                "data:image/png;base64,iVBORw0KGgo=",
                "image/png"));
        }
    }

    private sealed class FixedAudioArtifactResolver : IAudioArtifactResolver
    {
        public int ResolveCount { get; private set; }

        public Task<AudioArtifactResolveResult?> ResolveAsync(
            string workspaceId,
            string artifactId,
            CancellationToken ct = default)
        {
            ResolveCount++;
            return Task.FromResult<AudioArtifactResolveResult?>(new(
                artifactId,
                "data:audio/wav;base64,UklGRg==",
                "audio/wav",
                "wav"));
        }
    }

    private sealed class ResetBeforeHeadersHandler(int failures) : HttpMessageHandler
    {
        public List<Version> Versions { get; } = [];
        public List<string> Paths { get; } = [];
        public List<string> Bodies { get; } = [];
        public int RequestCount => Versions.Count;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Versions.Add(request.Version);
            Paths.Add(request.RequestUri!.AbsolutePath);
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.AreEqual(HttpVersionPolicy.RequestVersionOrLower, request.VersionPolicy);
            if (RequestCount <= failures)
            {
                throw new HttpRequestException("The response ended prematurely.",
                    new HttpIOException(HttpRequestError.ResponseEnded, "ResponseEnded"));
            }

            var sse = Paths[^1].EndsWith("/responses", StringComparison.Ordinal)
                ? "data: {\"type\":\"response.output_text.delta\",\"delta\":\"recovered\"}\n\ndata: [DONE]\n\n"
                : "data: {\"choices\":[{\"delta\":{\"content\":\"recovered\"},\"finish_reason\":null}]}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    private sealed class FailAfterFirstDeltaHandler : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => _requestCount;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            var firstDelta = request.RequestUri!.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal)
                ? "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n"
                : "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"},\"finish_reason\":null}]}\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FailAfterPayloadStream(Encoding.UTF8.GetBytes(firstDelta))),
            });
        }
    }

    private sealed class FailAfterPayloadStream(byte[] payload) : Stream
    {
        private bool _payloadRead;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_payloadRead)
                throw new HttpIOException(HttpRequestError.ResponseEnded, "ResponseEnded");

            _payloadRead = true;
            var copied = Math.Min(count, payload.Length);
            payload.AsSpan(0, copied).CopyTo(buffer.AsSpan(offset, copied));
            return copied;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_payloadRead)
            {
                return ValueTask.FromException<int>(
                    new HttpIOException(HttpRequestError.ResponseEnded, "ResponseEnded"));
            }

            _payloadRead = true;
            var copied = Math.Min(buffer.Length, payload.Length);
            payload.AsMemory(0, copied).CopyTo(buffer);
            return ValueTask.FromResult(copied);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class HangingStreamHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new HangingStreamContent(),
            };
            return Task.FromResult(response);
        }
    }

    private sealed class ScheduledSseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ScheduledSseStream()),
            });
    }

    private sealed class ScheduledSseStream : Stream
    {
        private static readonly byte[][] Frames =
        [
            Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"A\"},\"finish_reason\":null}]}\n\n"),
            Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"B\"},\"finish_reason\":null}]}\n\n"),
            Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"C\"},\"finish_reason\":null}]}\n\n"),
            Encoding.UTF8.GetBytes("data: [DONE]\n\n"),
        ];

        private int _index;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_index >= Frames.Length)
                return 0;

            await Task.Delay(
                _index == 0 ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromMilliseconds(450),
                cancellationToken);
            var frame = Frames[_index++];
            frame.AsMemory().CopyTo(buffer);
            return frame.Length;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class HangingStreamContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new HangingStream());
    }

    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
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

    private sealed class TestLlmConfigService(
        int streamTimeoutSeconds = 300,
        int maxConcurrentRequests = 50,
        int maxRetries = 2,
        int retryDelaySeconds = 1,
        bool supportsVision = false,
        bool supportsAudio = false,
        string protocol = "openai",
        string endpoint = "https://provider.test/v1") : ILlmConfigService
    {
        public IReadOnlyList<LlmProviderInfo> GetEnabledProviders() =>
        [
            new()
            {
                ProviderId = "provider-a",
                Name = "Provider A",
                BaseUrl = endpoint,
                IsEnabled = true,
                HasApiKey = true,
            },
        ];

        public IReadOnlyList<LlmModelInfo> GetAllModels() =>
        [
            new()
            {
                ProviderId = "provider-a",
                ModelId = "test-model",
                Protocol = protocol,
                CapabilityTags = new[] {
                    "text",
                    supportsVision ? "vision" : null,
                    supportsAudio ? "audio" : null,
                }.Where(tag => tag is not null).Cast<string>().ToList(),
            },
        ];

        public LlmConfig? Resolve(string providerId, string modelId) => null;

        public LlmProfileInfo? ResolveProfile(string profileId) => null;

        public LlmConfig? GetMemoryConfig() => null;

        public LlmConfig? GetEmbeddingConfig() => null;

        public LlmProviderStrategy? GetProviderStrategy(string providerId) => new()
        {
            StreamTimeoutSeconds = streamTimeoutSeconds,
            MaxConcurrentRequests = maxConcurrentRequests,
            MaxRetries = maxRetries,
            RetryDelaySeconds = retryDelaySeconds,
        };

        public LlmProviderStrategy? GetModelStrategy(string providerId, string modelId) => null;

        public void Reload(object config)
        {
        }
    }

    /// <summary>
    /// Stage 3 门禁：写请求体阶段被对端重置时，**活动元数据必须携带稳定因果码、阶段、尝试、
    /// 请求体字节数**（2026-10-07 事故正是「只有异常字符串、没有这些事实」）。
    /// </summary>
    [TestMethod]
    public async Task ChatStreamAsync_WhenRequestUploadReset_RecordsStableCauseAndRequestBytes()
    {
        var activities = new RecordingActivitySink();
        var handler = new UploadResetHandler();
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(maxRetries: 1, retryDelaySeconds: 0, protocol: "responses"),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            activitySink: activities);

        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.ChatStreamAsync(
                               "default",
                               "session-upload-reset",
                               "template-1",
                               [new ChatMessage(ChatRole.User, "hello")],
                               llmConfig: new LlmConfig
                               {
                                   Endpoint = "https://provider.test/v1",
                                   ApiKey = "test-key",
                                   ModelId = "test-model",
                               }))
            {
            }
        });

        Assert.AreEqual(2, handler.RequestCount, "无增量前的传输失败必须重试一次");
        AssertAttemptHistory(error, 2);

        var retried = activities.Activities.Last(activity => activity.Status == RuntimeActivityStatuses.Retried);
        var failed = activities.Activities.Last(activity =>
            activity.Operation == "chat_stream" && activity.Status == RuntimeActivityStatuses.Failed);

        Assert.AreEqual(DiagnosticCauseCode.RequestUploadReset, failed.ErrorCode,
            "活动的 ErrorCode 必须是稳定因果码，而不是 CLR 类型名");
        Assert.AreEqual(DiagnosticCauseCode.RequestUploadReset, failed.Metadata!["cause_code"]);
        Assert.AreEqual("transport", failed.Metadata["cause_category"]);
        Assert.AreEqual("request_upload", failed.Metadata["cause_phase"]);
        Assert.AreEqual("true", failed.Metadata["cause_retryable"]);
        Assert.AreEqual("2", failed.Metadata["attempt"], "终态失败发生在第 2 次尝试（第 1 次已重试）");
        Assert.AreEqual("1", retried.Metadata!["attempt"]);
        Assert.AreEqual("10054", failed.Metadata["socket_error_code"]);
        Assert.IsGreaterThan(0L, long.Parse(failed.Metadata["request_bytes"], CultureInfo.InvariantCulture),
            "请求体字节数必须被记录（网关在派发前写入诊断作用域）");
        Assert.IsGreaterThanOrEqualTo(1, int.Parse(failed.Metadata["dispatch_count"], CultureInfo.InvariantCulture));

        Assert.AreEqual(DiagnosticCauseCode.RequestUploadReset, retried.Metadata!["cause_code"]);
        Assert.AreEqual("request_upload", retried.Metadata["cause_phase"]);
    }

    /// <summary>
    /// 非流式 `chat`（子代理走的就是这条路）同样必须带上「体积 / 阶段 / 因果码」——
    /// 2026-10-07 事故里子代理的失败也是同一族。
    /// </summary>
    [TestMethod]
    public async Task ChatAsync_WhenRequestUploadReset_RecordsCauseAndRequestBytes()
    {
        var activities = new RecordingActivitySink();
        var handler = new UploadResetHandler();
        var client = new DirectLlmClient(
            new FixedHttpClientFactory(new HttpClient(handler)),
            new TestLlmConfigService(maxRetries: 2, retryDelaySeconds: 0, protocol: "responses"),
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            activitySink: activities);

        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () =>
            await client.ChatAsync(
                "default",
                "session-chat-upload-reset",
                "template-1",
                [new ChatMessage(ChatRole.User, "hello")],
                llmConfig: new LlmConfig
                {
                    Endpoint = "https://provider.test/v1",
                    ApiKey = "test-key",
                    ModelId = "test-model",
                }));

        var failed = activities.Activities.Last(activity =>
            activity.Operation == "chat" && activity.Status == RuntimeActivityStatuses.Failed);

        Assert.AreEqual(DiagnosticCauseCode.RequestUploadReset, failed.ErrorCode);
        Assert.AreEqual("request_upload", failed.Metadata!["cause_phase"]);
        Assert.AreEqual("10054", failed.Metadata["socket_error_code"]);
        Assert.AreEqual("3", failed.Metadata["attempt"]);
        AssertAttemptHistory(error, 3);
        Assert.IsGreaterThan(0L, long.Parse(failed.Metadata["request_bytes"], CultureInfo.InvariantCulture),
            "非流式路径同样必须记录请求体字节数");
    }

    private static void AssertAttemptHistory(Exception error, int expectedCount)
    {
        var export = PuddingRuntime.Services.Diagnostics.TerminalDiagnosticExport.Build(error, null, new()
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            TurnId = "canonical-turn",
            MessageId = "inbound-message",
            ExecutionId = "canonical-run",
        });
        Assert.AreEqual(expectedCount, export.Incident.Attempts.Count);
        for (var i = 0; i < expectedCount; i++)
        {
            var attempt = export.Incident.Attempts[i];
            Assert.AreEqual(i + 1, attempt.Attempt);
            Assert.AreEqual(i == expectedCount - 1 ? "failed" : "retried", attempt.Status);
            Assert.IsTrue(attempt.DurationMs >= 0);
            Assert.IsTrue(attempt.RequestBytes > 0);
        }
        using var report = JsonDocument.Parse(export.ReportJson);
        Assert.AreEqual("canonical-turn", report.RootElement.GetProperty("TurnId").GetString());
        Assert.AreEqual("canonical-run", report.RootElement.GetProperty("ExecutionId").GetString());
        Assert.IsTrue(report.RootElement.GetProperty("Presentation").GetProperty("Retryable").GetBoolean());
    }

    private sealed class RecordingActivitySink : IRuntimeActivitySink
    {
        public List<RuntimeActivity> Activities { get; } = [];

        public Task RecordAsync(RuntimeActivity activity, CancellationToken ct = default)
        {
            Activities.Add(activity);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RuntimeActivity>> QueryAsync(RuntimeActivityQuery query, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RuntimeActivity>>(Activities);
    }

    /// <summary>复刻 2026-10-07 的异常链（HttpRequestException ← IOException ← SocketException(10054)）。</summary>
    private sealed class UploadResetHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestCount++;
            return Task.FromException<HttpResponseMessage>(FaultScenarios.CreateUploadResetChain());
        }
    }
}
