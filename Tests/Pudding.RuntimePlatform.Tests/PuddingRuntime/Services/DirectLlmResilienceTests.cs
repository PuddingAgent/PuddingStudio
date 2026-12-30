using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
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
public sealed class DirectLlmResilienceTests
{
    // 与 Source/PuddingPlatformAdmin/src/pages/chat/utils/modelRetry.ts 的正则保持完全一致
    private static readonly Regex CanonicalModelRetryRegex = new(
        @"^(?:🧠\s*)?LLM (?:call retry|stream retry before first delta)\s+(\d+)\s*\/\s*(\d+)\.(?:\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    [TestMethod]
    [DataRow("public", "DirectLlm")]
    [DataRow("private", "DirectLlmPrivate")]
    [DataRow("local", "DirectLlmLocal")]
    public async Task ChatAndEmbeddingUseConfiguredNetworkScope(string scope, string expected)
    {
        var config = new PuddingFileLlmConfigService(new()
        {
            Providers = [new()
            {
                ProviderId = "test", Name = "test",
                BaseUrl = scope == "local" ? "http://127.0.0.1:11434/v1" : "https://provider.test/v1",
                NetworkScope = scope, ApiKey = scope == "local" ? null : "test",
                Models = [new() { ModelId = "test-model", Protocol = "openai" },
                          new() { ModelId = "vec", Protocol = "openai", IsEmbedding = true }]
            }]
        });
        var handler = new SequenceHandler((request, _) =>
        {
            if (scope == "local")
            {
                Assert.IsNull(request.Headers.Authorization);
                Assert.AreEqual(11434, request.RequestUri!.Port);
            }
            else
                Assert.AreEqual("Bearer test", request.Headers.Authorization!.ToString());
            return Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/embeddings", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"embedding":[1.0]}]}""")
                }
                : CreateJsonResponse("ok"));
        });
        var clients = new Moq.Mock<IHttpClientFactory>(Moq.MockBehavior.Strict);
        clients.Setup(x => x.CreateClient(expected)).Returns(() => new HttpClient(handler, false));
        var chat = new DirectLlmClient(clients.Object, config, NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory());
        var response = await chat.ChatAsync("default", "scope", "t1", [new ChatMessage(ChatRole.User, "hi")],
            llmConfig: config.Resolve("test", "test-model"));
        Assert.AreEqual("ok", response.Content);
        var embedding = new OpenAiEmbeddingService(clients.Object, config, NullLogger<OpenAiEmbeddingService>.Instance);
        Assert.AreEqual(1f, (await embedding.GenerateEmbeddingAsync("text")).Single());
        clients.Verify(x => x.CreateClient(expected), Moq.Times.Exactly(2));
    }

    [TestMethod]
    public void OutboundBlock_MergesFiveSanitizedEvidenceFields()
    {
        var blocked = new OutboundAddressBlockedException("proxy_endpoint_blocked", "http_proxy", "model_api_public",
            new Uri("https://provider.test/v1"), new Uri("http://user:secret@127.0.0.1:8200/"), [IPAddress.Loopback]);
        var cause = LlmFailureDiagnostics.Classify(blocked, null);
        var fields = LlmFailureDiagnostics.MergeInto(null, cause);
        Assert.AreEqual("model_api_public", fields["outbound_policy"]);
        Assert.AreEqual("http_proxy", fields["outbound_path"]);
        Assert.AreEqual("proxy_endpoint_blocked", fields["outbound_rule"]);
        Assert.AreEqual("127.0.0.1", fields["outbound_resolved_ips"]);
        Assert.AreEqual("http://127.0.0.1:8200", fields["outbound_proxy"]);
    }

    [TestMethod]
    public void LlmProviderStrategy_Defaults_ProvideBackwardCompatibleTimeoutsAndBackoffCap()
    {
        var defaults = LlmProviderStrategy.Default;
        Assert.AreEqual(30, defaults.EffectiveResponseHeadersTimeoutSeconds);
        Assert.AreEqual(16, defaults.EffectiveMaxRetryDelaySeconds);
        Assert.AreEqual(1, defaults.EffectiveRetryDelaySeconds);
        Assert.AreEqual(2, defaults.EffectiveMaxRetries);

        var clamped = new LlmProviderStrategy
        {
            ResponseHeadersTimeoutSeconds = 0,
            MaxRetryDelaySeconds = -5,
        };
        Assert.AreEqual(30, clamped.EffectiveResponseHeadersTimeoutSeconds);
        Assert.AreEqual(16, clamped.EffectiveMaxRetryDelaySeconds);

        var zeroCap = new LlmProviderStrategy { MaxRetryDelaySeconds = 0 };
        Assert.AreEqual(0, zeroCap.EffectiveMaxRetryDelaySeconds);
    }

    [TestMethod]
    public void ConfigServices_MapResponseHeadersTimeoutAndMaxRetryDelay()
    {
        var fileConfig = new PuddingLlmProvidersConfig
        {
            Providers =
            [
                new PuddingLlmProviderConfig
                {
                    ProviderId = "deepseek",
                    Name = "DeepSeek",
                    BaseUrl = "https://api.deepseek.com",
                    ResponseHeadersTimeoutSeconds = 25,
                    MaxRetryDelaySeconds = 12,
                    Models =
                    [
                        new PuddingLlmModelConfig
                        {
                            ModelId = "deepseek-chat",
                            Protocol = "openai",
                        },
                    ],
                },
            ],
        };

        var fileSvc = new PuddingFileLlmConfigService(fileConfig);
        var providerStrategy = fileSvc.GetProviderStrategy("deepseek");
        var modelStrategy = fileSvc.GetModelStrategy("deepseek", "deepseek-chat");
        Assert.IsNotNull(providerStrategy);
        Assert.IsNotNull(modelStrategy);
        Assert.AreEqual(25, providerStrategy.EffectiveResponseHeadersTimeoutSeconds);
        Assert.AreEqual(12, providerStrategy.EffectiveMaxRetryDelaySeconds);
        Assert.AreEqual(25, modelStrategy.EffectiveResponseHeadersTimeoutSeconds);
        Assert.AreEqual(12, modelStrategy.EffectiveMaxRetryDelaySeconds);

        var tempFile = Path.Combine(Path.GetTempPath(), $"pudding-llm-cfg-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempFile, """
                {
                  "providers": [
                    {
                      "providerId": "deepseek",
                      "name": "DeepSeek",
                      "baseUrl": "https://api.deepseek.com",
                      "isEnabled": true,
                      "responseHeadersTimeoutSeconds": 20,
                      "maxRetryDelaySeconds": 10
                    }
                  ],
                  "models": [
                    {
                      "modelId": "deepseek-chat",
                      "providerId": "deepseek",
                      "protocol": "openai"
                    }
                  ]
                }
                """);
            var jsonSvc = new JsonLlmConfigService(tempFile);
            var jsonProviderStrategy = jsonSvc.GetProviderStrategy("deepseek");
            var jsonModelStrategy = jsonSvc.GetModelStrategy("deepseek", "deepseek-chat");
            Assert.AreEqual(20, jsonProviderStrategy!.EffectiveResponseHeadersTimeoutSeconds);
            Assert.AreEqual(10, jsonProviderStrategy.EffectiveMaxRetryDelaySeconds);
            Assert.AreEqual(20, jsonModelStrategy!.EffectiveResponseHeadersTimeoutSeconds);
            Assert.AreEqual(10, jsonModelStrategy.EffectiveMaxRetryDelaySeconds);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [TestMethod]
    public void DirectLlmTransportOptions_RespectsToggleAndPreservesSystemProxyByDefault()
    {
        var defaults = new DirectLlmTransportOptions();
        Assert.IsTrue(defaults.EnablePoolTuning);
        Assert.IsTrue(defaults.UseProxy);

        using var tuned = defaults.CreatePrimaryHandler();
        Assert.IsTrue(tuned.UseProxy);
        Assert.AreEqual(TimeSpan.FromSeconds(15), tuned.ConnectTimeout);
        Assert.AreEqual(TimeSpan.FromSeconds(120), tuned.PooledConnectionLifetime);
        Assert.AreEqual(TimeSpan.FromSeconds(30), tuned.PooledConnectionIdleTimeout);
        Assert.IsTrue(tuned.EnableMultipleHttp2Connections);

        var disabled = new DirectLlmTransportOptions { EnablePoolTuning = false };
        using var untuned = disabled.CreatePrimaryHandler();
        using var rawDefault = new SocketsHttpHandler();
        Assert.IsTrue(untuned.UseProxy);
        Assert.AreEqual(rawDefault.ConnectTimeout, untuned.ConnectTimeout);
        Assert.AreEqual(rawDefault.PooledConnectionLifetime, untuned.PooledConnectionLifetime);
        Assert.AreEqual(rawDefault.PooledConnectionIdleTimeout, untuned.PooledConnectionIdleTimeout);
    }

    [TestMethod]
    public void ComputeRetryDelay_AppliesExponentialBackoffCapAndEqualJitter()
    {
        Assert.AreEqual(TimeSpan.Zero, DirectLlmClient.ComputeRetryDelay(1, baseDelaySeconds: 0, maxDelaySeconds: 16));
        Assert.AreEqual(TimeSpan.Zero, DirectLlmClient.ComputeRetryDelay(1, baseDelaySeconds: 1, maxDelaySeconds: 0));

        // sample = 1.0 → 上界：1, 2, 4, 8, 16, 16（封顶）
        var expectedMax = new[] { 1.0, 2.0, 4.0, 8.0, 16.0, 16.0 };
        for (var i = 0; i < expectedMax.Length; i++)
        {
            var maxDelay = DirectLlmClient.ComputeRetryDelay(i + 1, 1, 16, () => 1.0);
            var minDelay = DirectLlmClient.ComputeRetryDelay(i + 1, 1, 16, () => 0.0);
            var midDelay = DirectLlmClient.ComputeRetryDelay(i + 1, 1, 16, () => 0.5);

            Assert.AreEqual(expectedMax[i], maxDelay.TotalSeconds, 1e-6);
            Assert.AreEqual(expectedMax[i] * 0.5, minDelay.TotalSeconds, 1e-6);
            Assert.AreEqual(expectedMax[i] * 0.75, midDelay.TotalSeconds, 1e-6);
        }
    }

    [TestMethod]
    public async Task ChatStreamAsync_ExponentialBackoffAndCanonicalSummary_MatchModelRetryContract()
    {
        var recordedDelays = new List<TimeSpan>();
        var activities = new RecordingActivitySink();
        var handler = new SequenceHandler(
            (_, _) => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable),
            (_, _) => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable),
            (_, _) => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable),
            (_, _) => Task.FromResult(CreateSseResponse("ok")));

        var client = CreateClient(
            handler,
            new ResilienceConfigService(maxRetries: 3, retryDelaySeconds: 2, maxRetryDelaySeconds: 5),
            activities);
        client.JitterRandomOverride = () => 1.0;
        client.RetryDelayAsyncOverride = (delay, _) =>
        {
            recordedDelays.Add(delay);
            return Task.CompletedTask;
        };

        var deltas = new List<StreamDelta>();
        await foreach (var d in client.ChatStreamAsync("default", "s-backoff", "t1",
                           [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()))
        {
            deltas.Add(d);
        }

        Assert.HasCount(1, deltas);
        Assert.AreEqual("ok", deltas[0].ContentDelta);
        // base=2, max=5, sample=1.0 → 2s, 4s, 5s (capped)
        CollectionAssert.AreEqual(
            new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(5) },
            recordedDelays);

        var retriedSummaries = activities.Activities
            .Where(a => a.Status == RuntimeActivityStatuses.Retried)
            .Select(a => a.Summary)
            .ToList();
        Assert.HasCount(3, retriedSummaries);
        for (var i = 0; i < retriedSummaries.Count; i++)
        {
            var m = CanonicalModelRetryRegex.Match(retriedSummaries[i]!);
            Assert.IsTrue(m.Success, $"Summary '{retriedSummaries[i]}' must match modelRetry.ts regex.");
            Assert.AreEqual((i + 1).ToString(), m.Groups[1].Value);
            Assert.AreEqual("3", m.Groups[2].Value);
        }
    }

    [TestMethod]
    public async Task ChatAsync_ExponentialBackoffAndCanonicalSummary_MatchModelRetryContract()
    {
        var recordedDelays = new List<TimeSpan>();
        var activities = new RecordingActivitySink();
        var handler = new SequenceHandler(
            (_, _) => throw new HttpRequestException("502", null, HttpStatusCode.BadGateway),
            (_, _) => throw new HttpRequestException("502", null, HttpStatusCode.BadGateway),
            (_, _) => Task.FromResult(CreateJsonResponse("buffered-ok")));

        var client = CreateClient(
            handler,
            new ResilienceConfigService(maxRetries: 2, retryDelaySeconds: 2, maxRetryDelaySeconds: 3),
            activities);
        client.JitterRandomOverride = () => 1.0;
        client.RetryDelayAsyncOverride = (delay, _) =>
        {
            recordedDelays.Add(delay);
            return Task.CompletedTask;
        };

        var resp = await client.ChatAsync("default", "s-chat-backoff", "t1",
            [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig());

        Assert.AreEqual("buffered-ok", resp.Content);
        CollectionAssert.AreEqual(
            new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3) },
            recordedDelays);

        var retriedSummaries = activities.Activities
            .Where(a => a.Status == RuntimeActivityStatuses.Retried)
            .Select(a => a.Summary)
            .ToList();
        Assert.HasCount(2, retriedSummaries);
        Assert.IsTrue(CanonicalModelRetryRegex.IsMatch(retriedSummaries[0]!));
        Assert.IsTrue(CanonicalModelRetryRegex.IsMatch(retriedSummaries[1]!));
    }

    [TestMethod]
    public async Task ChatStreamAsync_ResponseHeadersTimeout_RetriesFastAndRecovers()
    {
        var handler = new SequenceHandler(
            async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return CreateSseResponse("too-late");
            },
            (_, _) => Task.FromResult(CreateSseResponse("recovered-after-header-timeout")));

        var client = CreateClient(
            handler,
            new ResilienceConfigService(
                streamTimeoutSeconds: 30,
                responseHeadersTimeoutSeconds: 1,
                maxRetries: 1,
                retryDelaySeconds: 0));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var deltas = new List<StreamDelta>();
        await foreach (var d in client.ChatStreamAsync("default", "s-hdr-retry", "t1",
                           [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()))
        {
            deltas.Add(d);
        }
        sw.Stop();

        Assert.AreEqual(2, handler.RequestCount);
        Assert.HasCount(1, deltas);
        Assert.AreEqual("recovered-after-header-timeout", deltas[0].ContentDelta);
        Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(8), $"Expected fast retry at ~1s, took {sw.Elapsed}.");
    }

    [TestMethod]
    public async Task ChatStreamAsync_HeadersArriveFast_SlowFirstChunkSurvivesPastHeadersTimeout()
    {
        // 响应头立即返回，但首块在 1.3s 才到（超过 1s 响应头超时，但小于 30s 首块超时）
        var handler = new DelayedBodySseHandler(TimeSpan.FromMilliseconds(1300), "slow-first-token");
        var client = CreateClient(
            handler,
            new ResilienceConfigService(
                streamTimeoutSeconds: 30,
                responseHeadersTimeoutSeconds: 1,
                maxRetries: 0,
                retryDelaySeconds: 0));

        var deltas = new List<StreamDelta>();
        await foreach (var d in client.ChatStreamAsync("default", "s-hdr-disarm", "t1",
                           [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()))
        {
            deltas.Add(d);
        }

        Assert.AreEqual(1, handler.RequestCount);
        Assert.HasCount(1, deltas);
        Assert.AreEqual("slow-first-token", deltas[0].ContentDelta);
    }

    [TestMethod]
    public async Task ChatStreamAsync_ResponseHeadersTimeoutExhausted_RecordsAwaitHeadersCause()
    {
        var activities = new RecordingActivitySink();
        var handler = new SequenceHandler(
            async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return CreateSseResponse("never");
            },
            async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return CreateSseResponse("never");
            });

        var client = CreateClient(
            handler,
            new ResilienceConfigService(
                streamTimeoutSeconds: 30,
                responseHeadersTimeoutSeconds: 1,
                maxRetries: 1,
                retryDelaySeconds: 0),
            activities);

        var ex = await Assert.ThrowsExactlyAsync<TimeoutException>(async () =>
        {
            await foreach (var _ in client.ChatStreamAsync("default", "s-hdr-fail", "t1",
                               [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()))
            {
            }
        });

        Assert.AreEqual(2, handler.RequestCount);
        Assert.IsTrue(LlmFailureDiagnostics.TryGet(ex, out var cause));
        Assert.AreEqual(DiagnosticCauseCode.FirstChunkTimeout, cause.Code);
        Assert.AreEqual(DiagnosticPhaseKind.AwaitResponseHeaders, cause.Phase);
        var failed = activities.Activities.Last(a => a.Status == RuntimeActivityStatuses.Failed);
        Assert.AreEqual(DiagnosticCauseCode.FirstChunkTimeout, failed.ErrorCode);
    }

    [TestMethod]
    public async Task ChatAsync_ResponseHeadersTimeout_RetriesFastAndRecovers()
    {
        var handler = new SequenceHandler(
            async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return CreateJsonResponse("too-late");
            },
            (_, _) => Task.FromResult(CreateJsonResponse("buffered-recovered")));

        var client = CreateClient(
            handler,
            new ResilienceConfigService(
                responseHeadersTimeoutSeconds: 1,
                maxRetries: 1,
                retryDelaySeconds: 0));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var response = await client.ChatAsync("default", "s-chat-hdr", "t1",
            [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig());
        sw.Stop();

        Assert.AreEqual(2, handler.RequestCount);
        Assert.AreEqual("buffered-recovered", response.Content);
        Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(8), $"Expected fast retry at ~1s, took {sw.Elapsed}.");
    }

    [TestMethod]
    public async Task UnifiedCircuitBreaker_StreamingFailuresOpenCircuitForBothStreamAndBufferedWithCircuitOpenCause()
    {
        var now = new DateTimeOffset(2026, 12, 24, 1, 0, 0, TimeSpan.Zero);
        var activities = new RecordingActivitySink();
        var handler = new SequenceHandler(
            (_, _) => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable),
            (_, _) => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable),
            (_, _) => Task.FromResult(CreateSseResponse("should-not-hit")));

        var client = CreateClient(
            handler,
            new ResilienceConfigService(
                maxRetries: 0,
                retryDelaySeconds: 0,
                circuitBreakerFailureThreshold: 2,
                circuitBreakerRecoverySeconds: 60),
            activities);
        client.UtcNowOverride = () => now;

        // 连续 2 次流式瞬态失败 → 熔断打开
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsExactlyAsync<HttpRequestException>(async () =>
            {
                await foreach (var _ in client.ChatStreamAsync("default", $"s-trip-{i}", "t1",
                                   [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()))
                {
                }
            });
        }
        Assert.AreEqual(2, handler.RequestCount);

        // 第 3 次流式请求直接熔断（不发 HTTP）并携带 DiagnosticCauseCode.CircuitOpen
        var streamOpenEx = await Assert.ThrowsExactlyAsync<DirectLlmClient.CircuitBreakerOpenException>(async () =>
        {
            await foreach (var _ in client.ChatStreamAsync("default", "s-open-stream", "t1",
                               [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()))
            {
            }
        });
        Assert.AreEqual(2, handler.RequestCount);
        Assert.IsTrue(LlmFailureDiagnostics.TryGet(streamOpenEx, out var streamCause));
        Assert.AreEqual(DiagnosticCauseCode.CircuitOpen, streamCause.Code);
        Assert.AreEqual(DiagnosticPhaseKind.Build, streamCause.Phase);
        Assert.IsTrue(streamCause.Retryable);

        // 非流式 ChatAsync 共享同一熔断态，同样被立即拒绝且带 CircuitOpen 因果码
        var chatOpenEx = await Assert.ThrowsExactlyAsync<DirectLlmClient.CircuitBreakerOpenException>(async () =>
            await client.ChatAsync("default", "s-open-chat", "t1",
                [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()));
        Assert.AreEqual(2, handler.RequestCount);
        Assert.IsTrue(LlmFailureDiagnostics.TryGet(chatOpenEx, out var chatCause));
        Assert.AreEqual(DiagnosticCauseCode.CircuitOpen, chatCause.Code);

        var openActivities = activities.Activities
            .Where(a => a.ErrorCode == DiagnosticCauseCode.CircuitOpen)
            .ToList();
        Assert.HasCount(2, openActivities);
        Assert.IsTrue(openActivities.Any(a => a.Operation == "chat_stream"));
        Assert.IsTrue(openActivities.Any(a => a.Operation == "chat"));
    }

    [TestMethod]
    public async Task UnifiedCircuitBreaker_HalfOpenSingleProbe_ClosesOnSuccessAndReOpensOnFailure()
    {
        var now = new DateTimeOffset(2026, 12, 24, 1, 0, 0, TimeSpan.Zero);
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new SequenceHandler(
            // 1. 触发熔断（threshold=1）
            (_, _) => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable),
            // 2. 第一次 HalfOpen 探针失败 → 重新熔断
            (_, _) => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable),
            // 3. 第二次 HalfOpen 探针阻塞以验证并发单探针，随后成功 → 闭合
            async (_, ct) =>
            {
                probeEntered.TrySetResult();
                await releaseProbe.Task.WaitAsync(ct);
                return CreateSseResponse("probe-ok");
            },
            // 4. 闭合后正常放行
            (_, _) => Task.FromResult(CreateJsonResponse("closed-ok")));

        var client = CreateClient(
            handler,
            new ResilienceConfigService(
                maxRetries: 0,
                retryDelaySeconds: 0,
                circuitBreakerFailureThreshold: 1,
                circuitBreakerRecoverySeconds: 30));
        client.UtcNowOverride = () => now;

        // 1. 触发熔断
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            client.ChatAsync("default", "s-1", "t1",
                [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()));

        // 2. 推进时间进入 HalfOpen，探针失败 → 立刻再次 Open
        now = now.AddSeconds(31);
        await Assert.ThrowsExactlyAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.ChatStreamAsync("default", "s-2", "t1",
                               [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()))
            {
            }
        });

        // 刚重开 5s 内拒绝
        now = now.AddSeconds(5);
        await Assert.ThrowsExactlyAsync<DirectLlmClient.CircuitBreakerOpenException>(() =>
            client.ChatAsync("default", "s-3", "t1",
                [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()));

        // 3. 再推进 30s 进入 HalfOpen，启动流式探针；探针进行中时并发请求应被拒绝
        now = now.AddSeconds(30);
        var probeTask = Task.Run(async () =>
        {
            var result = new List<StreamDelta>();
            await foreach (var d in client.ChatStreamAsync("default", "s-4", "t1",
                               [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()))
            {
                result.Add(d);
            }
            return result;
        });

        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExactlyAsync<DirectLlmClient.CircuitBreakerOpenException>(() =>
            client.ChatAsync("default", "s-concurrent", "t1",
                [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()));

        releaseProbe.TrySetResult();
        var probeDeltas = await probeTask;
        Assert.HasCount(1, probeDeltas);
        Assert.AreEqual("probe-ok", probeDeltas[0].ContentDelta);

        // 4. 闭合后常规请求恢复通行
        var closedResp = await client.ChatAsync("default", "s-5", "t1",
            [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig());
        Assert.AreEqual("closed-ok", closedResp.Content);
        Assert.AreEqual(4, handler.RequestCount);
    }

    [TestMethod]
    public async Task UnifiedCircuitBreaker_Stream4xxError_DoesNotTripCircuit()
    {
        var handler = new SequenceHandler(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":"bad request"}""", Encoding.UTF8, "application/json"),
            }),
            (_, _) => Task.FromResult(CreateSseResponse("still-open")));

        var client = CreateClient(
            handler,
            new ResilienceConfigService(
                maxRetries: 0,
                retryDelaySeconds: 0,
                circuitBreakerFailureThreshold: 1,
                circuitBreakerRecoverySeconds: 60));

        await Assert.ThrowsExactlyAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.ChatStreamAsync("default", "s-400", "t1",
                               [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()))
            {
            }
        });

        var deltas = new List<StreamDelta>();
        await foreach (var d in client.ChatStreamAsync("default", "s-after-400", "t1",
                           [new ChatMessage(ChatRole.User, "hi")], llmConfig: DefaultLlmConfig()))
        {
            deltas.Add(d);
        }

        Assert.HasCount(1, deltas);
        Assert.AreEqual("still-open", deltas[0].ContentDelta);
    }

    private static LlmConfig DefaultLlmConfig() => new()
    {
        Endpoint = "https://provider.test/v1",
        ApiKey = "test-key",
        ModelId = "test-model",
    };

    private static DirectLlmClient CreateClient(
        HttpMessageHandler handler,
        ILlmConfigService configService,
        IRuntimeActivitySink? activitySink = null)
        => new(
            new FixedHttpClientFactory(new HttpClient(handler)),
            configService,
            NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(),
            activitySink: activitySink);

    private static HttpResponseMessage CreateSseResponse(string content)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{content}\"}},\"finish_reason\":\"stop\"}}]}}\n\ndata: [DONE]\n\n",
                Encoding.UTF8,
                "text/event-stream"),
        };

    private static HttpResponseMessage CreateJsonResponse(string content)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $"{{\"choices\":[{{\"message\":{{\"content\":\"{content}\"}},\"finish_reason\":\"stop\"}}]}}",
                Encoding.UTF8,
                "application/json"),
        };

    private sealed class FixedHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class SequenceHandler(params Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[] steps)
        : HttpMessageHandler
    {
        private int _index;
        public int RequestCount => _index;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var i = Interlocked.Increment(ref _index) - 1;
            var step = steps[Math.Min(i, steps.Length - 1)];
            return step(request, cancellationToken);
        }
    }

    private sealed class DelayedBodySseHandler(TimeSpan firstChunkDelay, string content) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var payload = Encoding.UTF8.GetBytes(
                $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{content}\"}},\"finish_reason\":\"stop\"}}]}}\n\ndata: [DONE]\n\n");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new DelayedOnceStream(firstChunkDelay, payload)),
            });
        }
    }

    private sealed class DelayedOnceStream(TimeSpan delay, byte[] payload) : Stream
    {
        private bool _sent;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent)
                return 0;
            await Task.Delay(delay, cancellationToken);
            _sent = true;
            payload.AsMemory().CopyTo(buffer);
            return payload.Length;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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

    private sealed class ResilienceConfigService(
        int streamTimeoutSeconds = 300,
        int? responseHeadersTimeoutSeconds = null,
        int maxRetries = 2,
        int retryDelaySeconds = 1,
        int? maxRetryDelaySeconds = null,
        int? circuitBreakerFailureThreshold = null,
        int? circuitBreakerRecoverySeconds = null) : ILlmConfigService
    {
        public IReadOnlyList<LlmProviderInfo> GetEnabledProviders() =>
        [
            new()
            {
                ProviderId = "provider-a",
                Name = "Provider A",
                BaseUrl = "https://provider.test/v1",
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
                Protocol = "openai",
                CapabilityTags = ["text"],
            },
        ];

        public LlmConfig? Resolve(string providerId, string modelId) => null;
        public LlmProfileInfo? ResolveProfile(string profileId) => null;
        public LlmConfig? GetMemoryConfig() => null;
        public LlmConfig? GetEmbeddingConfig() => null;

        public LlmProviderStrategy? GetProviderStrategy(string providerId) => new()
        {
            StreamTimeoutSeconds = streamTimeoutSeconds,
            ResponseHeadersTimeoutSeconds = responseHeadersTimeoutSeconds,
            MaxRetries = maxRetries,
            RetryDelaySeconds = retryDelaySeconds,
            MaxRetryDelaySeconds = maxRetryDelaySeconds,
            CircuitBreakerFailureThreshold = circuitBreakerFailureThreshold,
            CircuitBreakerRecoverySeconds = circuitBreakerRecoverySeconds,
        };

        public LlmProviderStrategy? GetModelStrategy(string providerId, string modelId) => null;
        public void Reload(object config) { }
    }
}
