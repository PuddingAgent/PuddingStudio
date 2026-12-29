using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Core;
using PuddingCode.Diagnostics;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Security;

namespace PuddingRuntime.Services;

/// <summary>
/// Runtime 直接调用 LLM API（OpenAI 兼容），不经过 Controller 中转。
/// 同步与流式路径根据选中模型的 protocol 委托给对应网关，避免 Runtime 内部维护重复协议实现。
/// </summary>
public sealed class DirectLlmClient : IRuntimeLlmClient, IFastLlmProfileSelector, IBufferedSendAttemptBudgetClient, IStreamingSendAttemptBudgetClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILlmConfigService _llmConfigService;
    private readonly ILogger<DirectLlmClient> _logger;
    private readonly IKeyVaultService? _keyVaultService;
    private readonly IRuntimeActivitySink? _activitySink;
    private readonly ITelemetryMetricSink? _telemetrySink;
    private readonly IRuntimeTraceAccessor? _traceAccessor;
    private readonly ProviderRateLimiter? _rateLimiter;
    private readonly ConcurrentDictionary<string, CircuitBreakerState> _circuitBreakers = new();
        private readonly IVisualArtifactResolver? _visualArtifactResolver;
    private readonly IAudioArtifactResolver? _audioArtifactResolver;
    private readonly IRuntimeExecutionConfigService? _executionConfig;
    private readonly ILlmGatewayUsageRecorder? _gatewayUsageRecorder;
    private readonly ICompositionVersionRegistry _compositionVersions;
    private readonly IFileRefStore? _fileRefStore;
    private readonly LlmInvocationPurposeAccessor? _purposeAccessor;
    private readonly FrozenVisionContextAccessor? _frozenVisionContext;
    private readonly IModelAttemptConcurrencyPort? _concurrencyPort;
    private readonly DirectLlmTransportOptions _transport;
    private readonly ConcurrentDictionary<(string Provider, string Model), TtftWindow> _ttft = new();

    /// <summary>测试注入用时钟；生产默认使用 <see cref="DateTimeOffset.UtcNow"/>。</summary>
    internal Func<DateTimeOffset>? UtcNowOverride { get; set; }

    /// <summary>测试注入用退避等待；生产默认使用 <see cref="Task.Delay(TimeSpan, CancellationToken)"/>。</summary>
    internal Func<TimeSpan, CancellationToken, Task>? RetryDelayAsyncOverride { get; set; }

    /// <summary>测试注入用抖动随机源（期望返回 [0, 1]）；生产默认使用 <see cref="Random.Shared"/>。</summary>
    internal Func<double>? JitterRandomOverride { get; set; }

    public DirectLlmClient(
    IHttpClientFactory httpClientFactory,
    ILlmConfigService llmConfigService,
    ILogger<DirectLlmClient> logger,
    IKeyVaultService? keyVaultService = null,
    IRuntimeActivitySink? activitySink = null,
    ITelemetryMetricSink? telemetrySink = null,
    IRuntimeTraceAccessor? traceAccessor = null,
    ProviderRateLimiter? rateLimiter = null,
        IVisualArtifactResolver? visualArtifactResolver = null,
    IRuntimeExecutionConfigService? executionConfig = null,
    IAudioArtifactResolver? audioArtifactResolver = null,
    ILlmGatewayUsageRecorder? gatewayUsageRecorder = null,
    ICompositionVersionRegistry? compositionVersions = null,
    IFileRefStore? fileRefStore = null,
    LlmInvocationPurposeAccessor? purposeAccessor = null,
    FrozenVisionContextAccessor? frozenVisionContext = null,
    IModelAttemptConcurrencyPort? concurrencyPort = null,
    DirectLlmTransportOptions? transportOptions = null)
    {
        _httpClientFactory = httpClientFactory;
        _llmConfigService = llmConfigService;
        _logger = logger;
        _keyVaultService = keyVaultService;
        _activitySink = activitySink;
        _telemetrySink = telemetrySink;
        _traceAccessor = traceAccessor;
        _rateLimiter = rateLimiter;
        _visualArtifactResolver = visualArtifactResolver;
        _executionConfig = executionConfig;
        _audioArtifactResolver = audioArtifactResolver;
                _gatewayUsageRecorder = gatewayUsageRecorder;
        // DI 未注册时回退纯内存登记表（进程内行为与既有实现一致，不依赖持久化 store）。
        _compositionVersions = compositionVersions ?? new CompositionVersionRegistry();
        // Provider File 引用 store（ADR-077 V3-S2b-2）：null 时视觉大图退化为 uploader-only，不强依赖。
        _fileRefStore = fileRefStore;
        _purposeAccessor = purposeAccessor;
        // V5：冻结视觉上下文（由 Agent 执行入口 push）；null 时能力判定 fail closed。
        _frozenVisionContext = frozenVisionContext;
        // CORE-I1-06：受管发送的真实并发槽端口；null 时保留既有 rate limiter 语义。
        _concurrencyPort = concurrencyPort;
        _transport = transportOptions ?? new();
    }

    public async Task<LlmResponse> ChatAsync(
        string workspaceId,
        string sessionId,
        string agentTemplateId,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmConfig? llmConfig = null,
        CancellationToken ct = default)
    {
        var config = await ResolveGatewayConfigAsync(llmConfig, ct);
        var gateway = CreateGateway(config, workspaceId);
        var toolSpecs = ToToolSpecs(tools);
        var trace = ResolveTrace(workspaceId, sessionId);
        var startedAt = DateTimeOffset.UtcNow;
        var usageActivityId = Guid.NewGuid().ToString("N");
        using var captureScope = LlmRequestCapture.Enabled
            ? BeginRequestCapture(usageActivityId, sessionId, messages, tools, config.Model, config.Protocol)
            : null;
        var gatewayUsageOperation = BuildGatewayUsageOperation("chat");
        var sw = Stopwatch.StartNew();
        var strategy = config.Strategy;

        _logger.LogInformation(
            "[DirectLlm] REQUEST model={Model} protocol={Protocol} endpoint={Endpoint} msgCount={Count} toolCount={ToolCount} thinkingMode={ThinkingMode} provider={Provider}",
            config.Model,
            config.Protocol,
            config.Endpoint,
            messages.Count,
            toolSpecs.Count,
            config.ThinkingMode ?? "(null)",
            config.ProviderId);
        _logger.LogDebug(
            "[DirectLlm:Tools] Final chat request tools workspace={WorkspaceId} session={SessionId} template={TemplateId} provider={Provider} model={Model} toolCount={ToolCount} tools={Tools}",
            workspaceId,
            sessionId,
            agentTemplateId,
            config.ProviderId,
            config.Model,
            toolSpecs.Count,
            SummarizeToolSpecs(toolSpecs));

        await RecordCompositionSnapshotAsync(trace, workspaceId, sessionId, agentTemplateId, messages, tools, config, ct);

        await RecordActivityAsync(
            trace,
            operation: "chat",
            status: RuntimeActivityStatuses.Started,
            startedAt,
            endedAt: null,
            durationMs: null,
            summary: "Direct LLM chat request started.",
            metadata: BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
            error: null,
            ct);

        // ── 熔断检查 ──────────────────────────────────────
        if (!TryEnterCircuit(config.ProviderId, out var circuit, out var recoveryTime, out var isHalfOpenProbe))
        {
            throw await CreateAndRecordCircuitOpenAsync(
                trace,
                operation: "chat",
                config,
                agentTemplateId,
                messages.Count,
                toolSpecs.Count,
                startedAt,
                sw,
                recoveryTime);
        }

        // ── 重试循环 ──────────────────────────────────────
        var maxRetries = strategy.EffectiveMaxRetries;
        var timeoutSeconds = (_executionConfig?.GetOptions().Turns ?? new TurnExecutionOptions())
            .LlmFirstChunkTimeoutSeconds;
        var responseHeadersTimeoutSeconds = Math.Max(
            1,
            Math.Min(strategy.EffectiveResponseHeadersTimeoutSeconds, timeoutSeconds));

        var attempts = new List<DiagnosticFact>();
        var circuitSettled = false;
        try
        {
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var headersTimeout = new ResponseHeadersTimeoutGuard(
                TimeSpan.FromSeconds(responseHeadersTimeoutSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                ct, timeoutCts.Token, headersTimeout.Token);
            CancellationToken effectiveCt = linkedCts.Token;

            // 非流式路径（子代理走的就是它）同样需要现场：没有作用域就只会有「异常字符串」。
            using var diagnosticScope = LlmCallDiagnosticsScope.Begin(attempts);
            diagnosticScope.ProviderId = config.ProviderId;
            diagnosticScope.ModelId = config.Model;
            diagnosticScope.EndpointHost = LlmCallDiagnosticsScope.HostOf(config.Endpoint);
            diagnosticScope.Attempt = attempt + 1;
            diagnosticScope.MaxRetries = maxRetries;
            diagnosticScope.OnDispatch = headersTimeout.Arm;
            diagnosticScope.OnHeadersReceived = headersTimeout.Disarm;
            headersTimeout.Arm();

            try
            {
                // ── 并发限流（按模型粒度，同一 Provider 不同模型独立限流）──
                // CORE-I1-06：每个真实发送前开启一个预算 attempt；重试/重建发送各自成为独立 attempt。
                async Task<LlmResponse> SendWithBudgetAsync()
                {
                    var permit = await LlmSendAttemptScope.BeforeSendAsync(
                        new LlmSendAttemptRequest(config.Model, "", "", "", 0, config.MaxOutputTokens ?? 0,
                            DateTimeOffset.UtcNow), effectiveCt).ConfigureAwait(false);
                    try
                    {
                        var response = await gateway.ChatAsync(messages, toolSpecs, effectiveCt).ConfigureAwait(false);
                        await LlmSendAttemptScope.CompleteAsync(permit,
                            response.Usage is { } usage
                                ? new LlmSendUsage(usage.PromptTokens, usage.CompletionTokens,
                                    usage.PromptCacheHitTokens)
                                : null,
                            $"{config.ProviderId}:{config.Model}", failureReason: null, CancellationToken.None)
                            .ConfigureAwait(false);
                        return response;
                    }
                    catch (Exception ex)
                    {
                        await LlmSendAttemptScope.CompleteAsync(permit, null, null,
                            "llm.provider_failed:" + ex.GetType().Name, CancellationToken.None).ConfigureAwait(false);
                        throw;
                    }
                }

                // CORE-I1-06：受管发送使用真实并发槽（acquire→send→release）；无槽端口时保留 rate limiter 语义。
                async Task<LlmResponse> DispatchAsync(Func<Task<LlmResponse>> send)
                {
                    if (_concurrencyPort is not null)
                    {
                        await using var slot = await _concurrencyPort.AcquireAsync(config.Model, effectiveCt)
                            .ConfigureAwait(false);
                        return await send().ConfigureAwait(false);
                    }
                    return _rateLimiter is not null
                        ? await _rateLimiter.ExecuteAsync(config.ProviderId, config.Model, send, effectiveCt)
                        : await send();
                }

                // A gateway that owns multiple real sends (Responses file rebuild) opens one attempt per send itself;
                // wrapping its whole call would double count the first send.
                var result = gateway is IPerSendBudgetGateway
                    ? await DispatchAsync(() => gateway.ChatAsync(messages, toolSpecs, effectiveCt))
                    : await DispatchAsync(SendWithBudgetAsync);
                sw.Stop();

                // 成功 → 重置熔断
                RecordCircuitSuccess(circuit);
                circuitSettled = true;

                _logger.LogInformation(
                    "[DirectLlm] OK contentLen={Len} elapsed={Elapsed}ms promptTokens={PromptTokens} completionTokens={CompletionTokens} reasoningTokens={ReasoningTokens} finishReason={FinishReason} maxOutputTokens={MaxOutputTokens} reasoningEffort={ReasoningEffort}",
                    result.Content?.Length ?? 0,
                    sw.ElapsedMilliseconds,
                    result.Usage?.PromptTokens,
                    result.Usage?.CompletionTokens, result.Usage?.ReasoningTokens, result.FinishReason,
                    config.MaxOutputTokens, config.ReasoningEffort);

                await RecordActivityAsync(
                    trace,
                    operation: "chat",
                    status: RuntimeActivityStatuses.Succeeded,
                    startedAt,
                    endedAt: GetUtcNow(),
                    durationMs: sw.ElapsedMilliseconds,
                    summary: "Direct LLM chat request completed.",
                    metadata: MergeMetadata(BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count, result.Usage),
                        new Dictionary<string, string> { ["finish_reason"] = result.FinishReason ?? "unavailable" }),
                    error: null,
                    CancellationToken.None,
                    activityId: usageActivityId);

                if (result.Usage is not null && _gatewayUsageRecorder is not null)
                {
                    await _gatewayUsageRecorder.RecordRequiredAsync(
                        result.Usage,
                        $"runtime-activity:{usageActivityId}",
                        gatewayUsageOperation,
                        workspaceId,
                        sessionId,
                        agentTemplateId,
                        config.ProviderId,
                        config.Model,
                        startedAt,
                        CancellationToken.None);
                }

                return result;
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                // 外部取消 — 不重试，不计熔断失败
                diagnosticScope.UserCancelled = true;
                sw.Stop();
                await RecordActivityAsync(
                    trace,
                    operation: "chat",
                    status: RuntimeActivityStatuses.Cancelled,
                    startedAt,
                    endedAt: GetUtcNow(),
                    durationMs: sw.ElapsedMilliseconds,
                    summary: "Direct LLM chat request cancelled.",
                    metadata: BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                    error: ex,
                    CancellationToken.None, diagnosticScope: diagnosticScope);
                throw;
            }
            catch (Exception ex) when (IsTransientError(ex, timeoutCts.IsCancellationRequested || headersTimeout.IsCancellationRequested))
            {
                // 瞬态错误 → 记录熔断失败
                var isHeadersTimeout = headersTimeout.IsCancellationRequested && !ct.IsCancellationRequested;
                var isTimeout = (timeoutCts.IsCancellationRequested || isHeadersTimeout) && !ct.IsCancellationRequested;
                diagnosticScope.FirstChunkTimeout = isTimeout;
                RecordCircuitFailure(circuit, strategy);
                circuitSettled = true;

                if (attempt < maxRetries)
                {
                    var retryDelay = ComputeRetryDelay(
                        attempt + 1,
                        strategy.EffectiveRetryDelaySeconds,
                        strategy.EffectiveMaxRetryDelaySeconds,
                        JitterRandomOverride);
                    _logger.LogWarning(ex,
                        "[DirectLlm] RETRY attempt={Attempt}/{Max} provider={Provider} headersTimeout={HeadersTimeout} delayMs={DelayMs}",
                        attempt + 1, maxRetries, config.ProviderId, isHeadersTimeout, (long)retryDelay.TotalMilliseconds);

                    await RecordActivityAsync(
                        trace,
                        operation: "chat",
                        status: RuntimeActivityStatuses.Retried,
                        startedAt,
                        endedAt: GetUtcNow(),
                        durationMs: sw.ElapsedMilliseconds,
                        summary: $"LLM call retry {attempt + 1}/{maxRetries}.",
                        metadata: BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                        error: ex,
                        CancellationToken.None, diagnosticScope: diagnosticScope);

                    await DelayForRetryAsync(retryDelay, ct);
                    continue;
                }

                // 重试耗尽
                sw.Stop();
                var errorCode = isHeadersTimeout ? "headers_timeout" : (isTimeout ? "timeout" : ex.GetType().Name);
                _logger.LogError(ex, "[DirectLlm] FAILED provider={Provider} elapsed={Elapsed}ms errorCode={ErrorCode}",
                    config.ProviderId, sw.ElapsedMilliseconds, errorCode);

                await RecordActivityAsync(
                    trace,
                    operation: "chat",
                    status: RuntimeActivityStatuses.Failed,
                    startedAt,
                    endedAt: GetUtcNow(),
                    durationMs: sw.ElapsedMilliseconds,
                    summary: $"LLM call failed after {maxRetries} retries.",
                    metadata: BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                    error: ex,
                    CancellationToken.None, diagnosticScope: diagnosticScope);
                throw;
            }
            catch (Exception ex)
            {
                // 非瞬态错误（如 HTTP 4xx）→ 不重试
                sw.Stop();
                RecordCircuitSuccess(circuit); // 4xx 不是 provider 故障
                circuitSettled = true;

                _logger.LogError(ex, "[DirectLlm] NON_RETRYABLE provider={Provider} elapsed={Elapsed}ms",
                    config.ProviderId, sw.ElapsedMilliseconds);

                await RecordActivityAsync(
                    trace,
                    operation: "chat",
                    status: RuntimeActivityStatuses.Failed,
                    startedAt,
                    endedAt: GetUtcNow(),
                    durationMs: sw.ElapsedMilliseconds,
                    summary: "Direct LLM chat request failed (non-retryable).",
                    metadata: BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                    error: ex,
                    CancellationToken.None, diagnosticScope: diagnosticScope);
                throw;
            }
        }
        }
        finally
        {
            ReleaseHalfOpenProbeIfUnsettled(circuit, isHalfOpenProbe, circuitSettled);
        }

        // 理论上不会到这里（循环内必定抛出或返回）
        throw new InvalidOperationException("Retry loop exhausted unexpectedly.");
    }

    public async IAsyncEnumerable<StreamDelta> ChatStreamAsync(
        string workspaceId,
        string sessionId,
        string agentTemplateId,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmConfig? llmConfig = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var config = await ResolveGatewayConfigAsync(llmConfig, ct);
        var gateway = CreateGateway(config, workspaceId);
        var toolSpecs = ToToolSpecs(tools);
        var trace = ResolveTrace(workspaceId, sessionId);
        var startedAt = DateTimeOffset.UtcNow;
        var usageActivityId = Guid.NewGuid().ToString("N");
        using var captureScope = LlmRequestCapture.Enabled
            ? BeginRequestCapture(usageActivityId, sessionId, messages, tools, config.Model, config.Protocol)
            : null;
        var gatewayUsageOperation = BuildGatewayUsageOperation("chat_stream");
        var sw = Stopwatch.StartNew();
        var strategy = config.Strategy;

        // 首块预算覆盖并发队列、网络握手和第一次 provider 输出；收到首块后停止该计时器。
        // 后续只使用相邻块空闲窗口，不再设置固定流总时长。
        var turnOptions = _executionConfig?.GetOptions().Turns ?? new TurnExecutionOptions();
        var providerIdleCeilingSeconds = Math.Max(1, strategy.EffectiveStreamTimeoutSeconds);
        var firstChunkTimeoutSeconds = Math.Min(
            turnOptions.LlmFirstChunkTimeoutSeconds,
            providerIdleCeilingSeconds);
        var streamIdleTimeoutSeconds = Math.Min(
            turnOptions.LlmStreamIdleTimeoutSeconds,
            providerIdleCeilingSeconds);
        var responseHeadersTimeoutSeconds = Math.Max(
            1,
            Math.Min(strategy.EffectiveResponseHeadersTimeoutSeconds, firstChunkTimeoutSeconds));
        using var firstChunkTimeoutCts = new CancellationTokenSource(
            TimeSpan.FromSeconds(firstChunkTimeoutSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            ct,
            firstChunkTimeoutCts.Token);
        var effectiveCt = linkedCts.Token;

        _logger.LogInformation(
            "[DirectLlm] STREAM model={Model} protocol={Protocol} endpoint={Endpoint} msgCount={Count} toolCount={ToolCount} thinkingMode={ThinkingMode} provider={Provider}",
            config.Model,
            config.Protocol,
            config.Endpoint,
            messages.Count,
            toolSpecs.Count,
            config.ThinkingMode ?? "(null)",
            config.ProviderId);
        _logger.LogDebug(
            "[DirectLlm:Tools] Final streaming request tools workspace={WorkspaceId} session={SessionId} template={TemplateId} provider={Provider} model={Model} toolCount={ToolCount} tools={Tools}",
            workspaceId,
            sessionId,
            agentTemplateId,
            config.ProviderId,
            config.Model,
            toolSpecs.Count,
            SummarizeToolSpecs(toolSpecs));

        await RecordCompositionSnapshotAsync(trace, workspaceId, sessionId, agentTemplateId, messages, tools, config, ct);

        await RecordActivityAsync(
            trace,
            operation: "chat_stream",
            status: RuntimeActivityStatuses.Started,
            startedAt,
            endedAt: null,
            durationMs: null,
            summary: "Direct LLM streaming request started.",
            metadata: BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
            error: null,
            ct);

        // ── 统一熔断检查（与 buffered ChatAsync 共享同一 provider 熔断态）──
        if (!TryEnterCircuit(config.ProviderId, out var circuit, out var recoveryTime, out var isHalfOpenProbe))
        {
            throw await CreateAndRecordCircuitOpenAsync(
                trace,
                operation: "chat_stream",
                config,
                agentTemplateId,
                messages.Count,
                toolSpecs.Count,
                startedAt,
                sw,
                recoveryTime);
        }

        var terminalRecorded = false;
        var circuitSettled = false;
        var streamDiagnostics = new LlmStreamDiagnosticsAccumulator();
        var maxRetries = strategy.EffectiveMaxRetries;
        var retryAttempt = 0;
        var preferHttp2 = false;
        var attempts = new List<DiagnosticFact>();
        var hasYieldedDelta = false;

        // ── 并发限流（流式请求在整个流生命周期内持有槽位）──
        // 限流等待属于首块等待预算。它发生在 provider 枚举器创建之前，因此必须在
        // 此处单独记录；否则超时会绕过下面的 try/finally，形成不可见的长等待。
        ProviderRateLimitLease? rateLimitLease = null;
        if (_rateLimiter is not null)
        {
            var rateLimitStartedAt = DateTimeOffset.UtcNow;
            var rateLimitWait = Stopwatch.StartNew();
            try
            {
                rateLimitLease = await _rateLimiter.AcquireAsync(
                    config.ProviderId,
                    config.Model,
                    effectiveCt);
                rateLimitWait.Stop();
                await RecordLlmMetricAsync(
                    trace,
                    operation: "rate_limit.wait",
                    status: RuntimeActivityStatuses.Succeeded,
                    occurredAtUtc: rateLimitStartedAt,
                    durationMs: rateLimitLease.WaitMs,
                    summary: "Provider concurrency slot acquired.",
                    metadata: BuildRateLimitMetadata(
                        config,
                        acquired: true,
                        waitMs: rateLimitLease.WaitMs,
                        lease: rateLimitLease),
                    error: null,
                    CancellationToken.None);
            }
            catch (OperationCanceledException ex)
            {
                rateLimitWait.Stop();
                terminalRecorded = true;
                ReleaseHalfOpenProbeIfUnsettled(circuit, isHalfOpenProbe, circuitSettled);
                sw.Stop();
                var status = ct.IsCancellationRequested
                    ? RuntimeActivityStatuses.Cancelled
                    : RuntimeActivityStatuses.Failed;
                var waitMs = rateLimitWait.ElapsedMilliseconds;
                streamDiagnostics.ObserveFirstChunkWait(sw.ElapsedMilliseconds, received: false);
                var rateLimitMetadata = BuildRateLimitMetadata(
                    config,
                    acquired: false,
                    waitMs,
                    lease: null);
                await RecordLlmMetricAsync(
                    trace,
                    operation: "rate_limit.wait",
                    status,
                    occurredAtUtc: rateLimitStartedAt,
                    durationMs: waitMs,
                    summary: "Provider concurrency slot wait ended before acquisition.",
                    metadata: rateLimitMetadata,
                    error: ex,
                    CancellationToken.None);
                var terminalMetadata = MergeMetadata(
                    MergeMetadata(
                        BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                        streamDiagnostics.ToMetadata()),
                    rateLimitMetadata);
                await RecordActivityAsync(
                    trace,
                    operation: "chat_stream",
                    status,
                    startedAt,
                    endedAt: DateTimeOffset.UtcNow,
                    durationMs: sw.ElapsedMilliseconds,
                    summary: "Direct LLM streaming request ended while waiting for provider concurrency.",
                    metadata: terminalMetadata,
                    error: ex,
                    CancellationToken.None);
                throw;
            }
        }
        using var _ = rateLimitLease;

        IAsyncEnumerator<StreamDelta>? enumerator = null;

        try
        {
            while (true)
            {
                using var headersTimeout = new ResponseHeadersTimeoutGuard(
                    TimeSpan.FromSeconds(responseHeadersTimeoutSeconds));
                using var watchdog = new StreamWatchdog(
                    TimeSpan.FromSeconds(firstChunkTimeoutSeconds),
                    TimeSpan.FromSeconds(streamIdleTimeoutSeconds),
                    _logger,
                    config.ProviderId);
                using var watchdogLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    effectiveCt,
                    headersTimeout.Token,
                    watchdog.Token);
                watchdog.Start();

                // 每次尝试一个独立的诊断作用域：网关在其中写入「请求体字节数/派发次数/阶段」，
                // 失败时分类器据此给出稳定因果码与阶段（见可诊断基础设施设计 §7 Stage 3）。
                using var diagnosticScope = LlmCallDiagnosticsScope.Begin(attempts);
                diagnosticScope.ProviderId = config.ProviderId;
                diagnosticScope.ModelId = config.Model;
                diagnosticScope.EndpointHost = LlmCallDiagnosticsScope.HostOf(config.Endpoint);
                diagnosticScope.Attempt = retryAttempt + 1;
                diagnosticScope.MaxRetries = maxRetries;
                diagnosticScope.OnDispatch = headersTimeout.Arm;
                diagnosticScope.OnHeadersReceived = headersTimeout.Disarm;
                headersTimeout.Arm();

                var streamSource = preferHttp2 && gateway is IHttpVersionedLlmGateway httpGateway
                    ? httpGateway.ChatStreamAsync(messages, toolSpecs, HttpVersion.Version20, watchdogLinkedCts.Token)
                    : gateway.ChatStreamAsync(messages, toolSpecs, watchdogLinkedCts.Token);
                // A gateway that hides multiple sends inside one stream (Responses file rebuild) owns its attempts.
                enumerator = gateway is IPerSendBudgetGateway
                    ? WithConcurrencySlotAsync(streamSource, config, watchdogLinkedCts.Token)
                        .GetAsyncEnumerator(watchdogLinkedCts.Token)
                    : WithSendAttemptAsync(streamSource, config, watchdogLinkedCts.Token)
                        .GetAsyncEnumerator(watchdogLinkedCts.Token);
                Exception? retryException = null;

                while (true)
                {
                    StreamDelta delta;
                    try
                    {
                        if (!await enumerator.MoveNextAsync())
                            break;

                        delta = enumerator.Current;
                        if (!hasYieldedDelta)
                            streamDiagnostics.ObserveFirstChunkWait(sw.ElapsedMilliseconds, received: true);
                        var awaitingToken = streamDiagnostics.TimeToFirstTokenMs is null;
                        streamDiagnostics.Observe(delta, sw.ElapsedMilliseconds);
                        if (awaitingToken && streamDiagnostics.TimeToFirstTokenMs is { } ttft)
                            streamDiagnostics.RollingMedianMs = ObserveTtft(config.ProviderId, config.Model, ttft);
                    }
                    catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
                    {
                        diagnosticScope.UserCancelled = true;
                        terminalRecorded = true;
                        sw.Stop();
                        if (!hasYieldedDelta)
                            streamDiagnostics.ObserveFirstChunkWait(sw.ElapsedMilliseconds, received: false);
                        var metadata = MergeMetadata(
                            BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                            streamDiagnostics.ToMetadata());
                        await RecordActivityAsync(
                            trace,
                            operation: "chat_stream",
                            status: RuntimeActivityStatuses.Cancelled,
                            startedAt,
                            endedAt: GetUtcNow(),
                            durationMs: sw.ElapsedMilliseconds,
                            summary: "Direct LLM streaming request cancelled.",
                            metadata,
                            error: ex,
                            CancellationToken.None, diagnosticScope: diagnosticScope);
                        await RecordLlmStreamDiagnosticsMetricsAsync(trace, streamDiagnostics, RuntimeActivityStatuses.Cancelled, CancellationToken.None);
                        throw;
                    }
                    catch (OperationCanceledException ex) when (
                        headersTimeout.IsCancellationRequested &&
                        !firstChunkTimeoutCts.IsCancellationRequested &&
                        !hasYieldedDelta)
                    {
                        diagnosticScope.FirstChunkTimeout = true;
                        RecordCircuitFailure(circuit, strategy);
                        circuitSettled = true;
                        var headerTimeoutEx = new TimeoutException(
                            $"LLM response headers did not arrive within {responseHeadersTimeoutSeconds}s.",
                            ex);
                        if (retryAttempt < maxRetries)
                        {
                            retryException = headerTimeoutEx;
                            break;
                        }

                        terminalRecorded = true;
                        sw.Stop();
                        streamDiagnostics.ObserveFirstChunkWait(sw.ElapsedMilliseconds, received: false);
                        _logger.LogError(ex,
                            "[DirectLlm] STREAM RESPONSE HEADERS TIMEOUT provider={Provider} elapsed={Elapsed}ms timeoutSeconds={TimeoutSeconds}",
                            config.ProviderId, sw.ElapsedMilliseconds, responseHeadersTimeoutSeconds);
                        var metadata = MergeMetadata(
                            BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                            streamDiagnostics.ToMetadata());
                        await RecordActivityAsync(
                            trace,
                            operation: "chat_stream",
                            status: RuntimeActivityStatuses.Failed,
                            startedAt,
                            endedAt: GetUtcNow(),
                            durationMs: sw.ElapsedMilliseconds,
                            summary: "Direct LLM stream received no HTTP response headers before its deadline.",
                            metadata,
                            error: headerTimeoutEx,
                            CancellationToken.None, diagnosticScope: diagnosticScope);
                        await RecordLlmStreamDiagnosticsMetricsAsync(
                            trace,
                            streamDiagnostics,
                            RuntimeActivityStatuses.Failed,
                            CancellationToken.None);
                        throw headerTimeoutEx;
                    }
                    catch (OperationCanceledException ex) when (firstChunkTimeoutCts.IsCancellationRequested)
                    {
                        diagnosticScope.FirstChunkTimeout = true;
                        RecordCircuitFailure(circuit, strategy);
                        circuitSettled = true;
                        terminalRecorded = true;
                        sw.Stop();
                        streamDiagnostics.ObserveFirstChunkWait(sw.ElapsedMilliseconds, received: false);
                        _logger.LogError(ex, "[DirectLlm] STREAM FIRST CHUNK TIMEOUT provider={Provider} elapsed={Elapsed}ms",
                            config.ProviderId, sw.ElapsedMilliseconds);
                        var metadata = MergeMetadata(
                            BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                            streamDiagnostics.ToMetadata());
                        await RecordActivityAsync(
                            trace,
                            operation: "chat_stream",
                            status: RuntimeActivityStatuses.Failed,
                            startedAt,
                            endedAt: GetUtcNow(),
                            durationMs: sw.ElapsedMilliseconds,
                            summary: "Direct LLM stream produced no first chunk before its deadline.",
                            metadata,
                            error: ex,
                            CancellationToken.None, diagnosticScope: diagnosticScope);
                        await RecordLlmStreamDiagnosticsMetricsAsync(
                            trace,
                            streamDiagnostics,
                            RuntimeActivityStatuses.Failed,
                            CancellationToken.None);
                        throw;
                    }
                    catch (OperationCanceledException ex) when (
                        watchdog.Token.IsCancellationRequested &&
                        !hasYieldedDelta &&
                        retryAttempt < maxRetries)
                    {
                        diagnosticScope.FirstChunkTimeout = true;
                        RecordCircuitFailure(circuit, strategy);
                        circuitSettled = true;
                        retryException = new TimeoutException(
                            "LLM stream produced no first chunk before the watchdog deadline.",
                            ex);
                        break;
                    }
                    catch (OperationCanceledException ex) when (watchdog.Token.IsCancellationRequested)
                    {
                        if (hasYieldedDelta)
                            diagnosticScope.StreamIdleTimeout = true;
                        else
                            diagnosticScope.FirstChunkTimeout = true;
                        RecordCircuitFailure(circuit, strategy);
                        circuitSettled = true;
                        terminalRecorded = true;
                        sw.Stop();
                        if (!hasYieldedDelta)
                            streamDiagnostics.ObserveFirstChunkWait(sw.ElapsedMilliseconds, received: false);
                        _logger.LogError(ex, "[DirectLlm] STREAM IDLE TIMEOUT provider={Provider} elapsed={Elapsed}ms",
                            config.ProviderId, sw.ElapsedMilliseconds);
                        var metadata = MergeMetadata(
                            BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                            streamDiagnostics.ToMetadata());
                        await RecordActivityAsync(
                            trace,
                            operation: "chat_stream",
                            status: RuntimeActivityStatuses.Failed,
                            startedAt,
                            endedAt: GetUtcNow(),
                            durationMs: sw.ElapsedMilliseconds,
                            summary: "Direct LLM stream idle watchdog timed out.",
                            metadata,
                            error: ex,
                            CancellationToken.None, diagnosticScope: diagnosticScope);
                        await RecordLlmStreamDiagnosticsMetricsAsync(trace, streamDiagnostics, RuntimeActivityStatuses.Failed, CancellationToken.None);
                        // 抛出的新异常也要带上因果结论，否则上层看不到「看门狗空闲超时」这个阶段事实。
                        var idleCause = LlmFailureDiagnostics.TryGet(ex, out var attachedIdleCause)
                            ? attachedIdleCause
                            : LlmFailureDiagnostics.Classify(ex, diagnosticScope);
                        throw LlmFailureDiagnostics.Attach(
                            new TimeoutException("LLM stream stopped producing chunks before the watchdog deadline.", ex),
                            idleCause);
                    }
                    catch (OperationCanceledException ex) when (
                        !hasYieldedDelta &&
                        retryAttempt < maxRetries &&
                        IsTransientError(ex, isTimeout: true))
                    {
                        diagnosticScope.HttpClientTimeout = true;
                        RecordCircuitFailure(circuit, strategy);
                        circuitSettled = true;
                        retryException = ex;
                        break;
                    }
                    catch (OperationCanceledException ex)
                    {
                        // HttpClient.Timeout 触发的 TaskCanceledException
                        // （既不是外部取消也不是流式超时策略，归类为 HTTP 层超时）
                        diagnosticScope.HttpClientTimeout = true;
                        RecordCircuitFailure(circuit, strategy);
                        circuitSettled = true;
                        terminalRecorded = true;
                        sw.Stop();
                        if (!hasYieldedDelta)
                            streamDiagnostics.ObserveFirstChunkWait(sw.ElapsedMilliseconds, received: false);
                        _logger.LogError(ex, "[DirectLlm] STREAM TRANSPORT CANCELLATION provider={Provider} elapsed={Elapsed}ms",
                            config.ProviderId, sw.ElapsedMilliseconds);
                        var metadata = MergeMetadata(
                            BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                            streamDiagnostics.ToMetadata());
                        await RecordActivityAsync(
                            trace,
                            operation: "chat_stream",
                            status: RuntimeActivityStatuses.Failed,
                            startedAt,
                            endedAt: GetUtcNow(),
                            durationMs: sw.ElapsedMilliseconds,
                            summary: "Direct LLM streaming transport was cancelled.",
                            metadata,
                            error: ex,
                            CancellationToken.None, diagnosticScope: diagnosticScope);
                        await RecordLlmStreamDiagnosticsMetricsAsync(trace, streamDiagnostics, RuntimeActivityStatuses.Failed, CancellationToken.None);
                        throw;
                    }
                    catch (Exception ex) when (
                        !hasYieldedDelta &&
                        retryAttempt < maxRetries &&
                        IsTransientError(ex, isTimeout: false))
                    {
                        RecordCircuitFailure(circuit, strategy);
                        circuitSettled = true;
                        retryException = ex;
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (IsTransientError(ex, isTimeout: false))
                            RecordCircuitFailure(circuit, strategy);
                        else
                            RecordCircuitSuccess(circuit);
                        circuitSettled = true;
                        terminalRecorded = true;
                        sw.Stop();
                        if (!hasYieldedDelta)
                            streamDiagnostics.ObserveFirstChunkWait(sw.ElapsedMilliseconds, received: false);
                        var terminalCause = LlmFailureDiagnostics.Classify(ex, diagnosticScope);
                        _logger.LogError(ex,
                            "[DirectLlm] STREAM ERROR provider={Provider} model={Model} elapsed={Elapsed}ms cause={Cause} phase={Phase} retryable={Retryable} requestBytes={RequestBytes} attempt={Attempt}/{MaxAttempts}",
                            config.ProviderId,
                            config.Model,
                            sw.ElapsedMilliseconds,
                            terminalCause.Code,
                            DiagnosticPhases.ToWire(terminalCause.Phase),
                            terminalCause.Retryable,
                            terminalCause.Evidence.GetValueOrDefault("request_bytes", ""),
                            diagnosticScope.Attempt,
                            maxRetries + 1);
                        var metadata = MergeMetadata(
                            BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                            streamDiagnostics.ToMetadata());
                        await RecordActivityAsync(
                            trace,
                            operation: "chat_stream",
                            status: RuntimeActivityStatuses.Failed,
                            startedAt,
                            endedAt: GetUtcNow(),
                            durationMs: sw.ElapsedMilliseconds,
                            summary: "Direct LLM streaming request failed.",
                            metadata,
                            error: ex,
                            CancellationToken.None, diagnosticScope: diagnosticScope);
                        await RecordLlmStreamDiagnosticsMetricsAsync(trace, streamDiagnostics, RuntimeActivityStatuses.Failed, CancellationToken.None);
                        throw;
                    }

                    if (!hasYieldedDelta)
                    {
                        _logger.LogDebug(
                            "[DirectLlm] STREAM FIRST_CHUNK provider={Provider} model={Model} ttftMs={TtftMs}",
                            config.ProviderId, config.Model, sw.ElapsedMilliseconds);
                    }
                    hasYieldedDelta = true;
                    diagnosticScope.HasYieldedDelta = true;
                    firstChunkTimeoutCts.CancelAfter(Timeout.InfiniteTimeSpan);
                    watchdog.Feed();
                    yield return delta;
                }

                if (retryException is null)
                    break;

                await enumerator.DisposeAsync();
                enumerator = null;
                retryAttempt++;
                var retryCause = LlmFailureDiagnostics.Classify(retryException, diagnosticScope);
                // Use the existing retry slot to negotiate HTTP/2 after a pre-header close.
                // Keep the same client, proxy and payload. Fall back to HTTP/1.1 if it fails.
                preferHttp2 = !preferHttp2 && gateway is IHttpVersionedLlmGateway
                    && retryCause.Code == DiagnosticCauseCode.ResponseHeadersReset
                    && Uri.TryCreate(config.Endpoint, UriKind.Absolute, out var endpoint)
                    && endpoint is { Scheme: "https", Host: "api.deepseek.com", IsDefaultPort: true };
                var retryDelay = ComputeRetryDelay(
                    retryAttempt,
                    strategy.EffectiveRetryDelaySeconds,
                    strategy.EffectiveMaxRetryDelaySeconds,
                    JitterRandomOverride);
                _logger.LogWarning(
                    retryException,
                    "[DirectLlm] STREAM RETRY before first delta attempt={Attempt}/{Max} provider={Provider} cause={Cause} phase={Phase} requestBytes={RequestBytes} dispatchCount={DispatchCount} preferHttp2={PreferHttp2} delayMs={DelayMs}",
                    retryAttempt,
                    maxRetries,
                    config.ProviderId,
                    retryCause.Code,
                    DiagnosticPhases.ToWire(retryCause.Phase),
                    retryCause.Evidence.GetValueOrDefault("request_bytes", ""),
                    retryCause.Evidence.GetValueOrDefault("dispatch_count", ""),
                    preferHttp2,
                    (long)retryDelay.TotalMilliseconds);
                var retryMetadata = MergeMetadata(
                    BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                    streamDiagnostics.ToMetadata());
                await RecordActivityAsync(
                    trace,
                    operation: "chat_stream",
                    status: RuntimeActivityStatuses.Retried,
                    startedAt,
                    endedAt: GetUtcNow(),
                    durationMs: sw.ElapsedMilliseconds,
                    summary: $"LLM stream retry before first delta {retryAttempt}/{maxRetries}.",
                    retryMetadata,
                    error: retryException,
                    CancellationToken.None, diagnosticScope: diagnosticScope);
                await DelayForRetryAsync(retryDelay, ct);
            }

            RecordCircuitSuccess(circuit);
            circuitSettled = true;
            terminalRecorded = true;
            sw.Stop();
            if (!hasYieldedDelta)
                streamDiagnostics.ObserveFirstChunkWait(sw.ElapsedMilliseconds, received: false);
            var succeededMetadata = MergeMetadata(
                BuildMetadata(
                    config,
                    agentTemplateId,
                    messages.Count,
                    toolSpecs.Count,
                    streamDiagnostics.Usage),
                streamDiagnostics.ToMetadata());
            await RecordActivityAsync(
                trace,
                operation: "chat_stream",
                status: RuntimeActivityStatuses.Succeeded,
                startedAt,
                endedAt: GetUtcNow(),
                durationMs: sw.ElapsedMilliseconds,
                summary: "Direct LLM streaming request completed.",
                succeededMetadata,
                error: null,
                CancellationToken.None,
                activityId: usageActivityId);
            await RecordLlmStreamDiagnosticsMetricsAsync(trace, streamDiagnostics, RuntimeActivityStatuses.Succeeded, CancellationToken.None);
            if (streamDiagnostics.Usage is not null && _gatewayUsageRecorder is not null)
            {
                await _gatewayUsageRecorder.RecordRequiredAsync(
                    streamDiagnostics.Usage,
                    $"runtime-activity:{usageActivityId}",
                    gatewayUsageOperation,
                    workspaceId,
                    sessionId,
                    agentTemplateId,
                    config.ProviderId,
                    config.Model,
                    startedAt,
                    CancellationToken.None);
            }
        }
        finally
        {
            if (enumerator is not null)
                await enumerator.DisposeAsync();

            if (!terminalRecorded && hasYieldedDelta)
            {
                RecordCircuitSuccess(circuit);
                circuitSettled = true;
            }
            ReleaseHalfOpenProbeIfUnsettled(circuit, isHalfOpenProbe, circuitSettled);

            if (!terminalRecorded)
            {
                sw.Stop();
                if (!hasYieldedDelta)
                    streamDiagnostics.ObserveFirstChunkWait(sw.ElapsedMilliseconds, received: false);
                var metadata = MergeMetadata(
                    BuildMetadata(config, agentTemplateId, messages.Count, toolSpecs.Count),
                    streamDiagnostics.ToMetadata());
                await RecordActivityAsync(
                    trace,
                    operation: "chat_stream",
                    status: RuntimeActivityStatuses.Cancelled,
                    startedAt,
                    endedAt: GetUtcNow(),
                    durationMs: sw.ElapsedMilliseconds,
                    summary: "Direct LLM streaming request ended before completion.",
                    metadata,
                    error: null,
                    CancellationToken.None);
                await RecordLlmStreamDiagnosticsMetricsAsync(trace, streamDiagnostics, RuntimeActivityStatuses.Cancelled, CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// 解析 LLM 配置中的 KeyVault 引用并产出最终可用 ApiKey（仅在内存中使用）。
    /// </summary>
    private async Task<LlmConfig?> ResolveLlmConfigAsync(LlmConfig? config, CancellationToken ct)
    {
        if (config is null)
            return null;

        var apiKey = config.ApiKey;

        if (!string.IsNullOrWhiteSpace(config.KeyVaultId)
            && string.IsNullOrWhiteSpace(apiKey)
            && _keyVaultService is not null)
        {
            var byId = await _keyVaultService.GetSecretAsync(config.KeyVaultId, includePlainText: true, ct);
            if (!string.IsNullOrWhiteSpace(byId?.Value))
            {
                apiKey = byId.Value;
            }
            else
            {
                var placeholder = $"{{{{vault:{config.KeyVaultId}}}}}";
                var injected = await _keyVaultService.InjectAsync(placeholder, ct);
                if (!string.Equals(injected, placeholder, StringComparison.Ordinal))
                    apiKey = injected;
            }
        }

        if (!string.IsNullOrWhiteSpace(apiKey)
            && apiKey.Contains("{{vault:", StringComparison.OrdinalIgnoreCase)
            && _keyVaultService is not null)
        {
            apiKey = await PuddingSecretReferences.CredentialReference.ResolveAsync(apiKey, _keyVaultService.InjectAsync, ct);
        }

        if (string.Equals(apiKey, config.ApiKey, StringComparison.Ordinal))
            return config;

        return config with { ApiKey = apiKey };
    }

    /// <summary>
    /// CORE-I1-06: binds one budget attempt to exactly one real stream send. The attempt opens before the gateway creates
    /// the provider stream, settles on normal completion with the last reported usage, and becomes Unknown when the stream
    /// fails or the consumer abandons it.
    /// </summary>
    /// <summary>
    /// A gateway that owns its own per-send attempts (Responses file rebuild) still needs the transport-held concurrency
    /// lease: generation revocation and the host's real slot must not be bypassed on the streaming path.
    /// </summary>
    private async IAsyncEnumerable<StreamDelta> WithConcurrencySlotAsync(IAsyncEnumerable<StreamDelta> source,
        ResolvedGatewayConfig config, [EnumeratorCancellation] CancellationToken ct)
    {
        if (_concurrencyPort is null)
        {
            await foreach (var delta in source.WithCancellation(ct).ConfigureAwait(false))
                yield return delta;
            yield break;
        }
        await using var slot = await _concurrencyPort.AcquireAsync(config.Model, ct).ConfigureAwait(false);
        await foreach (var delta in source.WithCancellation(ct).ConfigureAwait(false))
            yield return delta;
    }

    private async IAsyncEnumerable<StreamDelta> WithSendAttemptAsync(
        IAsyncEnumerable<StreamDelta> source, ResolvedGatewayConfig config,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // One attempt = one held concurrency slot; the slot is released only after the attempt has really finished.
        var slot = _concurrencyPort is null
            ? null
            : await _concurrencyPort.AcquireAsync(config.Model, ct).ConfigureAwait(false);
        try
        {
        var observer = LlmSendAttemptScope.Current;
        var permit = observer is null
            ? null
            : await observer.BeforeSendAsync(
                new LlmSendAttemptRequest(config.Model, "", "", "", 0, config.MaxOutputTokens ?? 0,
                    DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
        TokenUsageDto? usage = null;
        var completedNormally = false;
        string? failureReason = null;
        await using var enumerator = source.GetAsyncEnumerator();
        try
        {
            while (true)
            {
                bool moved;
                try
                {
                    moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failureReason = "llm.provider_failed:" + ex.GetType().Name;
                    throw;
                }
                if (!moved)
                    break;
                var delta = enumerator.Current;
                if (delta.Usage is { } reported)
                    usage = reported;
                yield return delta;
            }
            completedNormally = true;
        }
        finally
        {
            var sendUsage = usage is null
                ? null
                : new LlmSendUsage(usage.PromptTokens, usage.CompletionTokens, usage.PromptCacheHitTokens);
            // A consumer may stop right after the terminal delta reported usage; that is still one settled send.
            var reason = failureReason;
            if (reason is null && sendUsage is null)
                reason = completedNormally ? "llm.usage_unknown" : "llm.stream_abandoned";
            if (observer is not null)
            {
                await observer.CompleteAsync(permit, reason is null ? sendUsage : null,
                    $"{config.ProviderId}:{config.Model}", reason, CancellationToken.None).ConfigureAwait(false);
            }
        }
        }
        finally
        {
            if (slot is not null)
                await slot.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<ResolvedGatewayConfig> ResolveGatewayConfigAsync(
        LlmConfig? requestConfig,
        CancellationToken ct)
    {
        var effectiveRequestConfig = await ResolveLlmConfigAsync(requestConfig, ct);

        var endpoint = effectiveRequestConfig?.Endpoint
            ?? throw new InvalidOperationException("Agent LLM endpoint is not configured. Ensure PreferredProviderId is set on the agent.");
        var model = effectiveRequestConfig?.ModelId
            ?? throw new InvalidOperationException("Agent LLM model is not configured.");
        var reasoningEffort = effectiveRequestConfig.ReasoningEffort; // optional
        var thinkingMode = effectiveRequestConfig.ThinkingMode;

        // 网络范围只取自启用的服务商。要求完整 URL 或路径边界，避免同前缀的其他主机/端口继承权限。
        var enabledProviders = _llmConfigService.GetEnabledProviders().ToList();
        var endpointProviders = enabledProviders
            .Where(p => (effectiveRequestConfig.ProviderId is null ||
                         p.ProviderId.Equals(effectiveRequestConfig.ProviderId, StringComparison.OrdinalIgnoreCase)) &&
                        (endpoint.Equals(p.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ||
                         endpoint.StartsWith(p.BaseUrl.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var matchedModel = _llmConfigService.GetAllModels().FirstOrDefault(candidate =>
            endpointProviders.Any(provider => string.Equals(
                provider.ProviderId,
                candidate.ProviderId,
                StringComparison.OrdinalIgnoreCase))
            && string.Equals(candidate.ModelId, model, StringComparison.OrdinalIgnoreCase));
        var matched = matchedModel is null
            ? null
            : endpointProviders.FirstOrDefault(provider => string.Equals(
                provider.ProviderId,
                matchedModel.ProviderId,
                StringComparison.OrdinalIgnoreCase));
        if (matched is null || matchedModel is null)
        {
            throw new InvalidOperationException(
                $"Cannot identify LLM provider/model for endpoint '{endpoint}' and model '{model}'. " +
                $"Ensure both match an enabled model in data/config/llm.providers.json. " +
                $"Available providers: {string.Join(", ", enabledProviders.Select(p => $"{p.ProviderId}({p.BaseUrl})"))}");
        }

        var network = ModelNetworkScope.Parse(matched.NetworkScope);
        // 本机 Ollama 可不配密钥。已设置的凭据解析失败时仍拒绝调用。
        var apiKey = effectiveRequestConfig.ApiKey;
        if (network == ModelNetworkScope.Local && !matched.HasApiKey && string.IsNullOrWhiteSpace(effectiveRequestConfig.KeyVaultId))
            apiKey ??= string.Empty;
        if (apiKey is null)
            throw new InvalidOperationException("Agent LLM API key is not configured.");

        var strategy = _llmConfigService.GetProviderStrategy(matched.ProviderId) ?? LlmProviderStrategy.Default;
        // V5 单源化：视觉能力与视觉预算策略以冻结执行快照（AgentExecutionSnapshot 派生的
        // CallerLlmSnapshot）为唯一可信源，不再对模型目录做第二次热读判定。
        // 无冻结上下文的路径（非 Coordinator 直连 dispatch）不携带图片，fail closed，不放宽能力。
        var frozenRoute = _frozenVisionContext?.Current;
        var supportsVision = frozenRoute?.SupportsVision ?? false;
        var supportsAudio = matchedModel.CapabilityTags.Contains("audio", StringComparer.OrdinalIgnoreCase);

        return new ResolvedGatewayConfig(
            endpoint,
            apiKey,
            model,
            matchedModel.Protocol,
            reasoningEffort,
            thinkingMode,
            // 单轮输出上限：登记的是模型最大输出能力，这里收敛为本轮真实申请的 max_tokens，
            // 使「发出的 max_tokens」与「窗口里预留的输出额度」始终是同一个数。
            LlmReplyBudget.ResolveRequestTokens(effectiveRequestConfig?.MaxOutputTokens),
            matched.ProviderId,
            network,
            strategy,
            supportsVision,
            supportsAudio,
            frozenRoute?.VisionPolicy, effectiveRequestConfig?.Temperature);
    }

    /// <summary>优先复用本次调用的冻结估算；无预算准备阶段的调用只计量，不发布会话快照。</summary>
    private LlmRequestCapture BeginRequestCapture(
        string invocationId, string sessionId, IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools, string modelId, string protocol)
    {
        var current = LlmRequestCapture.Current;
        var estimatedTokens = current?.LocalEstimatedTokens
            ?? new ContextUsageSnapshotStore().MeasureLlmRequest(sessionId, messages, tools, modelId, protocol).RawEstimatedTokens;
        return new LlmRequestCapture(current?.InvocationId ?? invocationId, estimatedTokens, _logger);
    }

    private ILlmGateway CreateGateway(ResolvedGatewayConfig config, string workspaceId)
    {
        if (string.Equals(config.Protocol, "responses", StringComparison.OrdinalIgnoreCase))
        {
            var responsesGateway = new ResponsesLlmGateway(
                _httpClientFactory.CreateClient(config.Network.ClientName),
                new PuddingCode.Platform.Options.LlmOptions(
                    config.Endpoint,
                    config.ApiKey,
                    config.Model,
                    Temperature: config.Temperature, MaxTokens: config.MaxOutputTokens,
                    ReasoningEffort: config.ReasoningEffort,
                    ThinkingMode: config.ThinkingMode))
                        {
                VisualArtifactResolver = config.SupportsVision ? _visualArtifactResolver : null,
                AudioArtifactResolver = config.SupportsAudio ? _audioArtifactResolver : null,
                // V5：视觉预算策略来自冻结快照（null 时 Planner 按 Default 处理）。
                VisionPolicy = config.VisionPolicy,
                WorkspaceId = workspaceId,
            };
            if (config.SupportsVision && !string.IsNullOrWhiteSpace(config.ApiKey))
            {
                // ADR-077 V3-S2a：responses + vision 路由注入 DeepSeek Files uploader，
                // 大图经 file_id 引用（上传即用）；ApiKey 只进入 client 内部字段，不进日志/异常。
                responsesGateway.DeepSeekFilesUploader = new DeepSeekFilesApiClient(
                    _httpClientFactory.CreateClient(config.Network.ClientName),
                    config.ApiKey, filesEndpoint: responsesGateway.FilesEndpoint);
                // ADR-077 V3-S2b-2：同时注入 IFileRefStore 与 provider 上下文，使 file_id 跨轮复用；
                // store 未注册时退化为 S2a 上传即用。credentialEpoch 无现成值，用 "default" 常量
                // （credential 变化应使 epoch 递增以强制轮换，ADR §6.2）。
                responsesGateway.FileRefStore = _fileRefStore;
                responsesGateway.ProviderId = config.ProviderId;
                responsesGateway.CredentialEpoch = "default";
            }

            return responsesGateway;
        }

        if (string.Equals(config.Protocol, "anthropic", StringComparison.OrdinalIgnoreCase))
        {
            return new AnthropicMessagesLlmGateway(
                _httpClientFactory.CreateClient(config.Network.ClientName),
                new PuddingCode.Platform.Options.LlmOptions(
                    config.Endpoint,
                    config.ApiKey,
                    config.Model,
                    Temperature: config.Temperature, MaxTokens: config.MaxOutputTokens,
                    ReasoningEffort: config.ReasoningEffort,
                    ThinkingMode: config.ThinkingMode))
                        {
                VisualArtifactResolver = config.SupportsVision ? _visualArtifactResolver : null,
                // V5：视觉预算策略来自冻结快照（null 时 Planner 按 Default 处理）。
                VisionPolicy = config.VisionPolicy,
                WorkspaceId = workspaceId,
            };
        }

        if (!string.Equals(config.Protocol, "openai", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Model '{config.ProviderId}/{config.Model}' has unsupported LLM protocol '{config.Protocol}'.");
        }

        var gateway = new OpenAiLlmGateway(
            _httpClientFactory.CreateClient(config.Network.ClientName),
            new PuddingCode.Platform.Options.LlmOptions(
                config.Endpoint,
                config.ApiKey,
                config.Model,
                Temperature: config.Temperature, MaxTokens: config.MaxOutputTokens,
                ReasoningEffort: config.ReasoningEffort,
                ThinkingMode: config.ThinkingMode));
        gateway.Compat = config.Strategy.Compat;
        // Historical ChatMessage instances may still carry artifact ids after a
        // visual turn. Only a model explicitly tagged as vision-capable may
        // receive OpenAI image content parts; text-only providers keep string
        // content and therefore cannot be poisoned by an earlier image turn.
        gateway.VisualArtifactResolver = config.SupportsVision
            ? _visualArtifactResolver
            : null;
                gateway.AudioArtifactResolver = config.SupportsAudio
            ? _audioArtifactResolver
            : null;
        // V5：视觉预算策略来自冻结快照（null 时 Planner 按 Default 处理）。
        gateway.VisionPolicy = config.VisionPolicy;
        gateway.WorkspaceId = workspaceId;
        return gateway;
    }

    private static List<ITool> ToToolSpecs(IReadOnlyList<LlmToolDefinition>? tools)
        => (tools ?? []).Select(t => (ITool)new ProxyTool(t)).ToList();

    private static string SummarizeToolSpecs(IReadOnlyList<ITool> tools)
        => tools.Count == 0
            ? ""
            : string.Join(",", tools.Select(t => t.Name).OrderBy(name => name, StringComparer.OrdinalIgnoreCase));

    private string BuildGatewayUsageOperation(string baseOperation)
    {
        var purpose = _purposeAccessor?.Current ?? "agent";
        return string.Equals(purpose, "agent", StringComparison.OrdinalIgnoreCase)
            ? baseOperation
            : $"{baseOperation}:{purpose}";
    }

    private RuntimeTraceContext ResolveTrace(string workspaceId, string sessionId)
    {
        var current = _traceAccessor?.Current;
        return current is null
            ? RuntimeTraceContext.CreateNew(sessionId: sessionId, workspaceId: workspaceId)
            : current.WithSession(sessionId, workspaceId);
    }

    private async Task RecordActivityAsync(
        RuntimeTraceContext trace,
        string operation,
        string status,
        DateTimeOffset startedAt,
        DateTimeOffset? endedAt,
        long? durationMs,
        string summary,
        IReadOnlyDictionary<string, string> metadata,
        Exception? error,
        CancellationToken ct,
        string? activityId = null,
        LlmCallDiagnosticsScope? diagnosticScope = null)
    {
        // 因果分类在**唯一出口**做：任何失败路径都得到稳定因果码，而不是各调用点各写一套日志字符串。
        var scope = diagnosticScope ?? LlmCallDiagnosticsScope.Current;
        var cause = error is null ? null : LlmFailureDiagnostics.Classify(error, scope,
            messageCount: int.TryParse(metadata.GetValueOrDefault("message_count"), out var messages) ? messages : null,
            toolCount: int.TryParse(metadata.GetValueOrDefault("tool_count"), out var tools) ? tools : null);
        var effectiveMetadata = cause is null ? metadata : LlmFailureDiagnostics.MergeInto(metadata, cause);

        // 结论随异常向上传递（Agent 执行循环要据此生成界面呈现与「复制现场」载荷）。
        if (cause is not null && error is not null)
        {
            LlmFailureDiagnostics.Attach(error, cause);
            if (scope is not null)
                LlmFailureDiagnostics.RecordAttempt(error, cause, scope, status, endedAt ?? DateTimeOffset.UtcNow);
        }

        if (_activitySink is null)
        {
            await RecordLlmMetricAsync(trace, operation, status, startedAt, durationMs, summary, effectiveMetadata, error, ct);
            return;
        }

        try
        {
            await _activitySink.RecordAsync(new RuntimeActivity
            {
                ActivityId = activityId ?? Guid.NewGuid().ToString("N"),
                Trace = trace,
                Component = RuntimeActivityComponents.LlmGateway,
                Operation = operation,
                Status = status,
                StartedAtUtc = startedAt,
                EndedAtUtc = endedAt,
                DurationMs = durationMs,
                Severity = error is null ? "info" : "error",
                Summary = summary,
                Metadata = effectiveMetadata,
                ErrorCode = cause?.Code ?? error?.GetType().Name,
                ErrorMessage = error?.Message,
            }, ct);

            await RecordLlmMetricAsync(trace, operation, status, startedAt, durationMs, summary, effectiveMetadata, error, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Request cancellation must not mask the original LLM cancellation.
        }
    }

    private async Task RecordLlmMetricAsync(
        RuntimeTraceContext trace,
        string operation,
        string status,
        DateTimeOffset occurredAtUtc,
        long? durationMs,
        string summary,
        IReadOnlyDictionary<string, string> metadata,
        Exception? error,
        CancellationToken ct)
    {
        if (_telemetrySink is null)
            return;

        try
        {
            await _telemetrySink.RecordAsync(new TelemetryMetric
            {
                Trace = trace,
                Source = "backend",
                Category = TelemetryMetricCategories.Llm,
                Name = $"llm.{operation}",
                Status = status,
                OccurredAtUtc = occurredAtUtc,
                DurationMs = durationMs,
                CountValue = 1,
                Unit = "call",
                Severity = error is null ? "info" : "error",
                Summary = summary,
                Dimensions = metadata,
                ErrorCode = error?.GetType().Name,
                ErrorMessage = error?.Message,
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Request cancellation must not mask the original LLM cancellation.
        }
    }

    private async Task RecordCompositionSnapshotAsync(
        RuntimeTraceContext trace,
        string workspaceId,
        string sessionId,
        string agentTemplateId,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools,
        ResolvedGatewayConfig config,
        CancellationToken ct)
    {
        // C01-A Step 1 · 执行状态（必须执行）：不依赖 telemetry sink。
        var commit = CommitComposition(sessionId, messages, tools);

        // C01-A Step 2 · 遥测（best-effort）：只消费已发生的提交事实。
        await RecordCompositionTelemetryAsync(
            trace, workspaceId, sessionId, agentTemplateId, tools, config, commit, ct);
    }

    /// <summary>
    /// C01-A 执行状态：计算组合指纹并 <see cref="ICompositionVersionRegistry.Observe"/>，
    /// 触发 revision 自增与（写穿实现下的）持久化提交。不读取也不依赖 telemetry sink。
    /// 不做 try/catch：这是执行状态，失败必须可见（区别于下方 best-effort 遥测的静默降级）。
    /// sessionId 为空时无会话可归因，返回 null（调用方据此跳过遥测）。
    /// </summary>
    private CompositionCommit? CommitComposition(
        string sessionId,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;

        var systemPromptHash = CompositionSnapshot.ComputeSystemPromptHash(messages);
        var toolSpecHash = CompositionSnapshot.ComputeToolSpecHash(tools);
        var prefixHash = CompositionSnapshot.ComputePrefixHash(systemPromptHash, toolSpecHash);
        var toolIds = tools?.Select(t => t.Name).ToList();
        // P0-5 step 4c：计算权限指纹（当前工具授权集）与 L0 静态层缓存键，
        // 传入 Observe 使 permissionEpoch 检测自增与 canonical prefix 持久化生效。
        var fullSystemPrompt = string.Join('\n',
            messages.Where(m => m.Role == ChatRole.System).Select(m => m.Content ?? string.Empty));
        var permissionFingerprint = CompositionSnapshot.ComputePermissionFingerprint(toolIds);
        var canonicalSystemPrefixHash = CompositionSnapshot.ComputeCanonicalSystemPrefixHashFromPrompt(fullSystemPrompt);
        // P0-5 step 6b：skillManifestHash 取 L2 SKILLS 层文本的 SHA-256（Skill Manifest 版本指纹），
        // 提取不到该层时返回 null（遥测维度回退为空串，归因维度键保持恒定）。
        var skillManifestHash = CompositionSnapshot.ComputeSkillManifestHashFromPrompt(fullSystemPrompt);
        var observation = _compositionVersions.Observe(
            sessionId,
            systemPromptHash,
            toolSpecHash,
            toolIds,
            permissionEpoch: 0,
            skillManifestHash: skillManifestHash,
            permissionFingerprint: permissionFingerprint,
            canonicalSystemPrefixHash: canonicalSystemPrefixHash);

        return new CompositionCommit(systemPromptHash, toolSpecHash, prefixHash, skillManifestHash, observation);
    }

    /// <summary>
    /// C01-A best-effort 遥测：只把已完成的 <see cref="CommitComposition"/> 结果报给 sink。
    /// sink 未注入 → 直接返回；sink 抛异常 → 只记日志，既不影响已完成的提交，也不让请求失败。
    /// </summary>
    private async Task RecordCompositionTelemetryAsync(
        RuntimeTraceContext trace,
        string workspaceId,
        string sessionId,
        string agentTemplateId,
        IReadOnlyList<LlmToolDefinition>? tools,
        ResolvedGatewayConfig config,
        CompositionCommit? commit,
        CancellationToken ct)
    {
        if (commit is null || _telemetrySink is null)
            return;

        try
        {
            var observation = commit.Observation;
            var dimensions = new Dictionary<string, string>
            {
                ["prefix_hash"] = commit.PrefixHash,
                ["system_prompt_hash"] = commit.SystemPromptHash,
                ["tool_spec_hash"] = commit.ToolSpecHash,
                ["composition_revision"] = observation.Revision.ToString(),
                ["content_id"] = observation.ContentId,
                ["permission_epoch"] = observation.PermissionEpoch.ToString(),
                ["tool_count"] = tools?.Count.ToString() ?? "0",
                ["skill_manifest_hash"] = commit.SkillManifestHash ?? string.Empty,
                ["session_id"] = sessionId,
                ["workspace_id"] = workspaceId,
                ["provider"] = config.ProviderId,
                ["model"] = config.Model,
                ["agent_template_id"] = agentTemplateId,
            };

            await _telemetrySink.RecordAsync(new TelemetryMetric
            {
                Trace = trace,
                Source = "backend",
                Category = TelemetryMetricCategories.Cache,
                Name = "composition_snapshot",
                Status = TelemetryMetricStatuses.Succeeded,
                CountValue = 1,
                Unit = "snapshot",
                Severity = "info",
                Summary = "Composition snapshot for prefix-cache attribution.",
                Dimensions = dimensions,
                ErrorCode = observation.ChangeReason,
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Request cancellation must not mask the original LLM cancellation.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[DirectLlm] composition snapshot telemetry failed");
        }
    }

    /// <summary>
    /// C01-A：一次 Composition 提交的事实（执行状态产物），仅作为下游（telemetry）的只读输入。
    /// </summary>
    private sealed record CompositionCommit(
        string SystemPromptHash,
        string ToolSpecHash,
        string PrefixHash,
        string? SkillManifestHash,
        CompositionObservation Observation);

    private async Task RecordLlmStreamDiagnosticsMetricsAsync(
        RuntimeTraceContext trace,
        LlmStreamDiagnosticsAccumulator diagnostics,
        string status,
        CancellationToken ct)
    {
        if (_telemetrySink is null)
            return;

        foreach (var metric in diagnostics.ToMetrics(trace, status))
        {
            try
            {
                await _telemetrySink.RecordAsync(metric, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Telemetry must not mask the original cancellation.
            }
        }
    }

    private static IReadOnlyDictionary<string, string> BuildMetadata(
        ResolvedGatewayConfig config,
        string agentTemplateId,
        int messageCount,
        int toolCount,
        TokenUsageDto? usage = null)
    {
        var metadata = new Dictionary<string, string>
        {
            ["provider_id"] = config.ProviderId,
            ["model"] = config.Model,
            ["endpoint"] = config.Endpoint,
            ["message_count"] = messageCount.ToString(),
            ["tool_count"] = toolCount.ToString(),
            ["agent_template_id"] = agentTemplateId,
        };

        if (!string.IsNullOrWhiteSpace(config.ReasoningEffort))
            metadata["reasoning_effort"] = config.ReasoningEffort;
        if (!string.IsNullOrWhiteSpace(config.ThinkingMode))
            metadata["thinking_mode"] = config.ThinkingMode;
        if (config.MaxOutputTokens is > 0)
            metadata["max_output_tokens"] = config.MaxOutputTokens.Value.ToString();

        if (usage is not null)
        {
            AddIfPresent(metadata, "prompt_tokens", usage.PromptTokens);
            AddIfPresent(metadata, "completion_tokens", usage.CompletionTokens);
            AddIfPresent(metadata, "total_tokens", usage.TotalTokens);
            AddIfPresent(metadata, "reasoning_tokens", usage.ReasoningTokens);
            AddIfPresent(metadata, "prompt_cache_hit_tokens", usage.PromptCacheHitTokens);
            AddIfPresent(metadata, "prompt_cache_miss_tokens", usage.PromptCacheMissTokens);
        }

        return metadata;
    }

    private static IReadOnlyDictionary<string, string> BuildRateLimitMetadata(
        ResolvedGatewayConfig config,
        bool acquired,
        long waitMs,
        ProviderRateLimitLease? lease)
        => new Dictionary<string, string>
        {
            ["rate_limit_provider_id"] = config.ProviderId,
            ["rate_limit_model"] = config.Model,
            ["rate_limit_acquired"] = acquired.ToString().ToLowerInvariant(),
            ["rate_limit_waited"] = (waitMs >= 10).ToString().ToLowerInvariant(),
            ["rate_limit_wait_ms"] = waitMs.ToString(),
            ["rate_limit_max_concurrent"] = lease?.MaxConcurrent.ToString() ?? string.Empty,
            ["rate_limit_available_before"] = lease?.AvailableBeforeAcquire.ToString() ?? string.Empty,
            ["rate_limit_available_after"] = lease?.AvailableAfterAcquire.ToString() ?? string.Empty,
        };

    private static IReadOnlyDictionary<string, string> MergeMetadata(
        IReadOnlyDictionary<string, string> first,
        IReadOnlyDictionary<string, string> second)
    {
        if (second.Count == 0)
            return first;

        var merged = new Dictionary<string, string>(first);
        foreach (var pair in second)
            merged[pair.Key] = pair.Value;
        return merged;
    }

    private static void AddIfPresent(Dictionary<string, string> metadata, string key, int? value)
    {
        if (value.HasValue)
            metadata[key] = value.Value.ToString();
    }

    private static string? FirstNonBlank(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    /// <summary>
    /// 判断是否为可重试的瞬态错误（HTTP 5xx、timeout、网络错误）。
    /// HTTP 4xx（认证失败、rate limit 等）不可重试。
    /// </summary>
    internal static bool IsTransientError(Exception ex, bool isTimeout)
    {
        return ex switch
        {
            HttpRequestException { StatusCode: { } statusCode } => (int)statusCode >= 500,
            HttpRequestException hrex => hrex.InnerException is not null && IsTransientTransportError(hrex.InnerException),
            OperationCanceledException => isTimeout, // timeout 可重试，外部取消不可重试
            _ => IsTransientTransportError(ex),
        };
    }

    private static bool IsTransientTransportError(Exception ex)
        => ex is HttpIOException or IOException or SocketException
           || ex.InnerException is not null && IsTransientTransportError(ex.InnerException);

    // ── Resilience Helpers (Backoff / Headers Timeout / Circuit Breaker) ──

    // 只收流式首个有效 reasoning/content/tool 增量。非流式的总耗时不是 TTFT。
    private sealed class TtftWindow
    {
        private readonly Queue<(DateTimeOffset At, long Ms)> _samples = new();
        private readonly List<long> _sorted = [];

        public double? Median(DateTimeOffset now, long? sample = null)
        {
            lock (_samples)
            {
                while (_samples.TryPeek(out var head) && now - head.At >= TimeSpan.FromMinutes(5))
                    _sorted.RemoveAt(_sorted.BinarySearch(_samples.Dequeue().Ms));
                if (sample is >= 0)
                {
                    _samples.Enqueue((now, sample.Value));
                    var index = _sorted.BinarySearch(sample.Value);
                    _sorted.Insert(index < 0 ? ~index : index, sample.Value);
                }
                var count = _sorted.Count;
                return count == 0 ? null : ((double)_sorted[(count - 1) / 2] + _sorted[count / 2]) / 2;
            }
        }
    }

    private static (string, string) TtftKey(string provider, string model)
        => (provider.ToUpperInvariant(), model.ToUpperInvariant());

    internal double? ObserveTtft(string provider, string model, long milliseconds) =>
        _ttft.GetOrAdd(TtftKey(provider, model), static _ => new()).Median(GetUtcNow(), milliseconds);

    public LlmInvocationProfile? SelectFastProfile(string role, string? providerId, string modelId)
    {
        var id = _transport.FallbackFastProfileId?.Trim();
        if (string.IsNullOrEmpty(id) || _transport.FastFallbackTtftThresholdMs <= 0
            || role is not (AgentLlmRoleIds.Subconscious or "triage" or AgentLlmRoleIds.Reviewer))
            return null;

        // 评审目录只有 modelId。多个服务商同名时不能猜测首字样本归属或预算价格。
        if (role == AgentLlmRoleIds.Reviewer)
            providerId = UniqueProvider(modelId);
        if (string.IsNullOrWhiteSpace(providerId)
            || !_ttft.TryGetValue(TtftKey(providerId, modelId), out var window)
            || window.Median(GetUtcNow()) is not { } median || median <= _transport.FastFallbackTtftThresholdMs)
            return null;

        var fast = _llmConfigService.ResolveProfile(id);
        if (fast is null || string.IsNullOrWhiteSpace(fast.ModelId) || string.IsNullOrWhiteSpace(fast.ProviderId)
            || string.IsNullOrWhiteSpace(fast.Config.Endpoint)
            || !_llmConfigService.GetEnabledProviders().Any(p => p.ProviderId == fast.ProviderId && p.HasApiKey)
            || TtftKey(fast.ProviderId, fast.ModelId) == TtftKey(providerId, modelId)
            || (role == AgentLlmRoleIds.Reviewer && UniqueProvider(fast.ModelId) != fast.ProviderId)
            || !_llmConfigService.GetAllModels().Any(m => m.ProviderId == fast.ProviderId && m.ModelId == fast.ModelId
                && !m.IsEmbedding && !m.IsDeprecated))
            return null;

        _logger.LogInformation("[DirectLlm] Fast route role={Role} provider={Provider} model={Model} ttftP50Ms={Median} profile={Profile}",
            role, providerId, modelId, median, id);
        return new LlmInvocationProfile { Role = role, ProfileId = id, ProviderId = fast.ProviderId, ModelId = fast.ModelId };

        string? UniqueProvider(string model)
        {
            var matches = _llmConfigService.GetAllModels().Where(m => m.ModelId == model).Take(2).ToArray();
            return matches.Length == 1 ? matches[0].ProviderId : null;
        }
    }

    private DateTimeOffset GetUtcNow() => UtcNowOverride?.Invoke() ?? DateTimeOffset.UtcNow;

    private Task DelayForRetryAsync(TimeSpan delay, CancellationToken ct)
    {
        if (RetryDelayAsyncOverride is not null)
            return RetryDelayAsyncOverride(delay, ct);
        return delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, ct);
    }

    /// <summary>
    /// 指数退避 + Equal Jitter（区间 [0.5 * capped, 1.0 * capped]）。
    /// baseDelaySeconds 或 maxDelaySeconds &lt;= 0 时返回 Zero（保持单测 0 延迟兼容）。
    /// </summary>
    internal static TimeSpan ComputeRetryDelay(
        int retryAttemptNumber,
        int baseDelaySeconds,
        int maxDelaySeconds,
        Func<double>? nextRandomDouble = null)
    {
        if (baseDelaySeconds <= 0 || maxDelaySeconds <= 0)
            return TimeSpan.Zero;

        var exponent = Math.Clamp(retryAttemptNumber - 1, 0, 10);
        var rawSeconds = Math.Min(maxDelaySeconds, baseDelaySeconds * Math.Pow(2, exponent));
        var sample = Math.Clamp((nextRandomDouble ?? (() => Random.Shared.NextDouble()))(), 0.0, 1.0);
        var jitteredSeconds = rawSeconds * (0.5 + 0.5 * sample);
        return TimeSpan.FromSeconds(jitteredSeconds);
    }

    public bool IsCircuitOpen(string providerId)
    {
        if (!_circuitBreakers.TryGetValue(providerId, out var circuit)) return false;
        lock (circuit)
            return circuit.State == CircuitState.Open && GetUtcNow() < circuit.RecoveryTime ||
                circuit.State == CircuitState.HalfOpen && circuit.ProbeInFlight;
    }

    private bool TryEnterCircuit(
        string providerId,
        out CircuitBreakerState circuit,
        out DateTimeOffset recoveryTime,
        out bool isHalfOpenProbe)
    {
        circuit = _circuitBreakers.GetOrAdd(providerId, _ => new CircuitBreakerState());
        var now = GetUtcNow();
        lock (circuit)
        {
            var allowed = circuit.TryEnter(now, out recoveryTime, out isHalfOpenProbe);
            if (allowed && isHalfOpenProbe)
                _logger.LogInformation("[DirectLlm] CIRCUIT_HALF_OPEN provider={Provider}", providerId);
            return allowed;
        }
    }

    private async Task<CircuitBreakerOpenException> CreateAndRecordCircuitOpenAsync(
        RuntimeTraceContext trace,
        string operation,
        ResolvedGatewayConfig config,
        string agentTemplateId,
        int messageCount,
        int toolCount,
        DateTimeOffset startedAt,
        Stopwatch sw,
        DateTimeOffset recoveryTime)
    {
        sw.Stop();
        var circuitException = new CircuitBreakerOpenException(config.ProviderId, recoveryTime);
        using var diagnosticScope = LlmCallDiagnosticsScope.Begin();
        diagnosticScope.ProviderId = config.ProviderId;
        diagnosticScope.ModelId = config.Model;
        diagnosticScope.EndpointHost = LlmCallDiagnosticsScope.HostOf(config.Endpoint);
        diagnosticScope.Attempt = 1;
        diagnosticScope.MaxRetries = config.Strategy.EffectiveMaxRetries;
        diagnosticScope.CauseCodeOverride = DiagnosticCauseCode.CircuitOpen;
        diagnosticScope.OverrideRetryable = true;
        diagnosticScope.OverridePhase = DiagnosticPhaseKind.Build;

        _logger.LogWarning(
            "[DirectLlm] CIRCUIT_OPEN operation={Operation} provider={Provider} recovery={RecoveryTime}",
            operation, config.ProviderId, recoveryTime);

        await RecordActivityAsync(
            trace,
            operation: operation,
            status: RuntimeActivityStatuses.Failed,
            startedAt,
            endedAt: GetUtcNow(),
            durationMs: sw.ElapsedMilliseconds,
            summary: $"Circuit breaker open for provider '{config.ProviderId}'.",
            metadata: BuildMetadata(config, agentTemplateId, messageCount, toolCount),
            error: circuitException,
            CancellationToken.None,
            diagnosticScope: diagnosticScope);

        return circuitException;
    }

    private void RecordCircuitFailure(CircuitBreakerState circuit, LlmProviderStrategy strategy)
    {
        var now = GetUtcNow();
        lock (circuit)
        {
            circuit.RecordFailure(
                strategy.EffectiveCircuitBreakerFailureThreshold,
                strategy.EffectiveCircuitBreakerRecoverySeconds,
                now);
        }
    }

    private static void RecordCircuitSuccess(CircuitBreakerState circuit)
    {
        lock (circuit)
        {
            circuit.RecordSuccess();
        }
    }

    private static void ReleaseHalfOpenProbeIfUnsettled(
        CircuitBreakerState circuit,
        bool isHalfOpenProbe,
        bool circuitSettled)
    {
        if (!isHalfOpenProbe || circuitSettled)
            return;

        lock (circuit)
        {
            circuit.ReleaseHalfOpenProbe();
        }
    }

    private sealed class ResponseHeadersTimeoutGuard(TimeSpan timeout) : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly object _sync = new();
        private bool _disposed;

        public CancellationToken Token => _cts.Token;
        public bool IsCancellationRequested => _cts.IsCancellationRequested;

        public void Arm()
        {
            lock (_sync)
            {
                if (_disposed || _cts.IsCancellationRequested)
                    return;
                _cts.CancelAfter(timeout);
            }
        }

        public void Disarm()
        {
            lock (_sync)
            {
                if (_disposed || _cts.IsCancellationRequested)
                    return;
                _cts.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _cts.Dispose();
            }
        }
    }

    // ── Circuit Breaker Types ──────────────────────────────────────

    private enum CircuitState { Closed, Open, HalfOpen }

    private sealed class CircuitBreakerState
    {
        private bool _halfOpenProbeInFlight;
        public bool ProbeInFlight => _halfOpenProbeInFlight;

        public CircuitState State { get; private set; } = CircuitState.Closed;
        public int FailureCount { get; private set; }
        public DateTimeOffset LastFailureTime { get; private set; }
        public DateTimeOffset RecoveryTime { get; private set; }

        public bool TryEnter(DateTimeOffset now, out DateTimeOffset recoveryTime, out bool isHalfOpenProbe)
        {
            recoveryTime = default;
            isHalfOpenProbe = false;

            if (State == CircuitState.Closed)
                return true;

            if (State == CircuitState.Open)
            {
                if (now < RecoveryTime)
                {
                    recoveryTime = RecoveryTime;
                    return false;
                }

                State = CircuitState.HalfOpen;
                _halfOpenProbeInFlight = true;
                isHalfOpenProbe = true;
                return true;
            }

            // HalfOpen：同一时刻只允许一个探针请求通过，避免并发惊群。
            if (_halfOpenProbeInFlight)
            {
                recoveryTime = RecoveryTime;
                return false;
            }

            _halfOpenProbeInFlight = true;
            isHalfOpenProbe = true;
            return true;
        }

        public void RecordFailure(int failureThreshold, int recoverySeconds, DateTimeOffset now)
        {
            var wasHalfOpen = State == CircuitState.HalfOpen;
            _halfOpenProbeInFlight = false;
            FailureCount++;
            LastFailureTime = now;
            if (wasHalfOpen || FailureCount >= Math.Max(1, failureThreshold))
            {
                State = CircuitState.Open;
                RecoveryTime = now.AddSeconds(Math.Max(1, recoverySeconds));
            }
        }

        public void RecordSuccess()
        {
            State = CircuitState.Closed;
            FailureCount = 0;
            _halfOpenProbeInFlight = false;
        }

        public void ReleaseHalfOpenProbe()
        {
            if (State == CircuitState.HalfOpen)
                _halfOpenProbeInFlight = false;
        }
    }

    internal sealed class CircuitBreakerOpenException : InvalidOperationException
    {
        public string ProviderId { get; }
        public DateTimeOffset RecoveryTime { get; }

        public CircuitBreakerOpenException(string providerId, DateTimeOffset recoveryTime)
            : base($"Circuit breaker is open for provider '{providerId}'. Recovery expected at {recoveryTime:O}.")
        {
            ProviderId = providerId;
            RecoveryTime = recoveryTime;
        }
    }

    private sealed record ResolvedGatewayConfig(
        string Endpoint,
        string ApiKey,
        string Model,
        string Protocol,
        string? ReasoningEffort,
        string? ThinkingMode,
        int? MaxOutputTokens,
        string ProviderId,
        ModelNetworkScope Network,
        LlmProviderStrategy Strategy,
        bool SupportsVision,
        bool SupportsAudio,
        PuddingCode.Core.VisionRequestPolicy? VisionPolicy = null, double? Temperature = null);

    private sealed class LlmStreamDiagnosticsAccumulator
    {
        private long _readTotalMs;
        private long _readMaxMs;
        private long _gapTotalMs;
        private long _gapMaxMs;
        private long _gapCount;
        private long _parseTotalMs;
        private long _parseMaxMs;
        private long _payloadChars;
        private long _contentChars;
        private long _reasoningChars;
        private long _toolDeltaCount;
        private long _usageChunkCount;
        private TokenUsageDto? _usage;
        private long? _timeToFirstTokenMs;
        private long? _firstReasoningMs;
        private long? _firstContentMs;
        private long? _firstToolDeltaMs;
        private long? _providerHeadersMs;
        private string? _ttftSource;
        private long _firstChunkWaitMs;
        private bool _firstChunkWaitObserved;
        private bool _firstChunkReceived;
        private string? _finishReason;

        public long ChunkCount { get; private set; }

        /// <summary>
        /// Provider TTFT: elapsed time from the actual HTTP dispatch to the first non-empty
        /// model delta (reasoning, content or tool call). Null until such a delta is observed.
        /// </summary>
        public long? TimeToFirstTokenMs => _timeToFirstTokenMs;
        public double? RollingMedianMs { get; set; }

        public TokenUsageDto? Usage => _usage;

        public void ObserveFirstChunkWait(long waitMs, bool received)
        {
            if (_firstChunkWaitObserved)
                return;

            _firstChunkWaitObserved = true;
            _firstChunkWaitMs = Math.Max(0, waitMs);
            _firstChunkReceived = received;
        }

        public void Observe(StreamDelta delta, long? clientElapsedMs = null)
        {
            // Prefer the gateway's dispatch-relative clock: it starts at the actual HTTP send,
            // so it excludes local request building but includes connection/headers wait.
            var dispatchElapsedMs = delta.ProviderDispatchElapsedMs ?? clientElapsedMs;
            if (_providerHeadersMs is null && delta.ProviderHeadersMs is { } headersMs)
                _providerHeadersMs = headersMs;

            var hasReasoning = !string.IsNullOrEmpty(delta.ReasoningDelta);
            var hasContent = !string.IsNullOrEmpty(delta.ContentDelta);
            var hasToolDelta = delta.ToolCallIndex.HasValue;

            if (hasReasoning && _firstReasoningMs is null)
                _firstReasoningMs = dispatchElapsedMs;
            if (hasContent && _firstContentMs is null)
                _firstContentMs = dispatchElapsedMs;
            if (hasToolDelta && _firstToolDeltaMs is null)
                _firstToolDeltaMs = dispatchElapsedMs;

            if (_timeToFirstTokenMs is null
                && dispatchElapsedMs is not null
                && (hasReasoning || hasContent || hasToolDelta))
            {
                _timeToFirstTokenMs = dispatchElapsedMs;
                _ttftSource = delta.ProviderDispatchElapsedMs is not null
                    ? "provider_dispatch"
                    : "client_elapsed";
            }

            ChunkCount++;
            ObserveValue(delta.ProviderReadMs, ref _readTotalMs, ref _readMaxMs);
            if (delta.ProviderChunkGapMs.HasValue)
            {
                _gapCount++;
                ObserveValue(delta.ProviderChunkGapMs, ref _gapTotalMs, ref _gapMaxMs);
            }
            ObserveValue(delta.GatewayParseMs, ref _parseTotalMs, ref _parseMaxMs);
            _payloadChars += delta.ProviderPayloadChars ?? 0;
            _contentChars += delta.ContentDelta?.Length ?? 0;
            _reasoningChars += delta.ReasoningDelta?.Length ?? 0;
            if (delta.ToolCallIndex.HasValue)
                _toolDeltaCount++;
            if (delta.Usage is not null)
            {
                _usageChunkCount++;
                _usage = delta.Usage;
            }
            if (!string.IsNullOrWhiteSpace(delta.FinishReason))
                _finishReason = delta.FinishReason;
        }

        public IReadOnlyDictionary<string, string> ToMetadata()
        {
            var metadata = new Dictionary<string, string>
            {
                ["stream_chunk_count"] = ChunkCount.ToString(),
                ["stream_no_chunks"] = (ChunkCount == 0).ToString().ToLowerInvariant(),
                ["first_chunk_received"] = _firstChunkReceived.ToString().ToLowerInvariant(),
                ["stream_first_chunk_wait_ms"] = _firstChunkWaitMs.ToString(),
                ["stream_provider_read_avg_ms"] = Average(_readTotalMs, ChunkCount).ToString("0.###"),
                ["stream_provider_read_max_ms"] = _readMaxMs.ToString(),
                ["stream_provider_gap_avg_ms"] = Average(_gapTotalMs, _gapCount).ToString("0.###"),
                ["stream_provider_gap_max_ms"] = _gapMaxMs.ToString(),
                ["stream_gateway_parse_avg_ms"] = Average(_parseTotalMs, ChunkCount).ToString("0.###"),
                ["stream_gateway_parse_max_ms"] = _parseMaxMs.ToString(),
                ["stream_provider_payload_chars"] = _payloadChars.ToString(),
                ["stream_content_chars"] = _contentChars.ToString(),
                ["stream_reasoning_chars"] = _reasoningChars.ToString(),
                ["stream_tool_delta_count"] = _toolDeltaCount.ToString(),
                ["stream_usage_chunk_count"] = _usageChunkCount.ToString(),
                ["stream_ttft_ms"] = FormatMs(_timeToFirstTokenMs),
                ["stream_ttft_p50_5m_ms"] = RollingMedianMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
                ["stream_ttft_source"] = _ttftSource ?? "unavailable",
                ["stream_ttft_reasoning_ms"] = FormatMs(_firstReasoningMs),
                ["stream_ttft_content_ms"] = FormatMs(_firstContentMs),
                ["stream_ttft_tool_ms"] = FormatMs(_firstToolDeltaMs),
                ["stream_provider_headers_ms"] = FormatMs(_providerHeadersMs),
            };
            if (!string.IsNullOrWhiteSpace(_finishReason))
                metadata["stream_finish_reason"] = _finishReason;
            return metadata;
        }

        public IEnumerable<TelemetryMetric> ToMetrics(RuntimeTraceContext trace, string status)
        {
            var metadata = ToMetadata();
            var debugJson = JsonSerializer.Serialize(metadata);
            yield return new TelemetryMetric
            {
                Trace = trace,
                Source = "backend",
                Category = TelemetryMetricCategories.Llm,
                Name = "llm.stream.provider_first_chunk_wait",
                Status = status,
                CountValue = 1,
                NumericValue = _firstChunkWaitMs,
                DurationMs = _firstChunkWaitMs,
                Unit = "ms",
                Severity = status == RuntimeActivityStatuses.Failed ? "error" : "info",
                Summary = _firstChunkReceived
                    ? "Provider first chunk received."
                    : "Provider first chunk was not received.",
                Dimensions = metadata,
                DebugJson = debugJson,
            };
            if (ChunkCount == 0)
                yield break;

            yield return BuildMetric(
                trace,
                "llm.stream.provider_chunk_read",
                status,
                count: ChunkCount,
                numericValue: Average(_readTotalMs, ChunkCount),
                maxMs: _readMaxMs,
                summary: "Provider SSE chunk read latency.",
                debugJson);
            yield return BuildMetric(
                trace,
                "llm.stream.provider_chunk_gap",
                status,
                count: _gapCount,
                numericValue: Average(_gapTotalMs, _gapCount),
                maxMs: _gapMaxMs,
                summary: "Gap between provider SSE data chunks.",
                debugJson);
            yield return BuildMetric(
                trace,
                "llm.stream.gateway_parse",
                status,
                count: ChunkCount,
                numericValue: Average(_parseTotalMs, ChunkCount),
                maxMs: _parseMaxMs,
                summary: "Gateway provider chunk parse latency.",
                debugJson);
        }

        private static TelemetryMetric BuildMetric(
            RuntimeTraceContext trace,
            string name,
            string status,
            long count,
            double numericValue,
            long maxMs,
            string summary,
            string debugJson)
            => new()
            {
                Trace = trace,
                Source = "backend",
                Category = TelemetryMetricCategories.Llm,
                Name = name,
                Status = status,
                CountValue = count,
                NumericValue = numericValue,
                DurationMs = maxMs,
                Unit = "ms",
                Summary = summary,
                DebugJson = debugJson,
            };

        private static void ObserveValue(long? value, ref long total, ref long max)
        {
            if (!value.HasValue)
                return;

            total += value.Value;
            if (value.Value > max)
                max = value.Value;
        }

        private static double Average(long total, long count)
            => count <= 0 ? 0 : (double)total / count;

        /// <summary>Emit an empty string for an unobserved value so consumers show "not collected" instead of 0.</summary>
        private static string FormatMs(long? value) => value?.ToString() ?? "";
    }

    private sealed class ProxyTool(LlmToolDefinition dto) : ITool
    {
        public string Name => dto.Name;
        public string Description => dto.Description;
        public ToolParameterSchema Parameters => dto.Parameters;

        public Task<string> ExecuteAsync(string argumentsJson, CancellationToken ct = default)
            => throw new NotSupportedException("Proxy tool definitions are only for function schema transport.");
    }
}
