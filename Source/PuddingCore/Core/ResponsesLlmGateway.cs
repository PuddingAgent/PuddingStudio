using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PuddingCode.Abstractions;
using PuddingCode.Diagnostics;
using PuddingCode.Models;
using PuddingCode.Observability;
using PlatformLlmOptions = PuddingCode.Platform.Options.LlmOptions;

namespace PuddingCode.Core;

/// <summary>OpenAI Responses API gateway with buffered and streaming tool-call support.</summary>
public sealed class ResponsesLlmGateway(HttpClient httpClient, LlmOptions options) : IHttpVersionedLlmGateway, IPerSendBudgetGateway
{
    private const string ProtocolName = "responses";
    private bool IsDeepSeek => string.Equals(ProviderId, "deepseek", StringComparison.OrdinalIgnoreCase)
        || new Uri(_responsesEndpoint).Host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase);

    public IVisualArtifactResolver? VisualArtifactResolver { get; set; }
    public IAudioArtifactResolver? AudioArtifactResolver { get; set; }
    public string? WorkspaceId { get; set; }
    /// <summary>图片请求预算（ADR-077）；由 DirectLlmClient 按快照策略注入，默认产品上限。</summary>
    public VisionRequestPolicy? VisionPolicy { get; set; }
    /// <summary>DeepSeek Files API 上传器（ADR-077 V3-S2a）：大图经 file_id 引用时非 null；否则大图 fail closed。</summary>
    public IDeepSeekFilesUploader? DeepSeekFilesUploader { get; set; }
    /// <summary>Provider File 引用 store（ADR-077 V3-S2b-2）：跨轮复用 file_id；null 时 Planner 退化为上传即用。</summary>
    public IFileRefStore? FileRefStore { get; set; }
    /// <summary>目标模型 route 的 providerId（如 deepseek）；与 <see cref="CredentialEpoch"/> 组成 store 唯一键前缀。</summary>
    public string? ProviderId { get; set; }
    /// <summary>Secret 配置版本号；credential 变化应使 epoch 递增以强制轮换（ADR §6.2），无现成值时用 "default"。</summary>
    public string? CredentialEpoch { get; set; }

    public ResponsesLlmGateway(HttpClient httpClient, PlatformLlmOptions options)
        : this(httpClient, new LlmOptions(
            options.Endpoint,
            options.ApiKey,
            options.Model,
            options.Temperature,
            options.MaxTokens,
            options.ReasoningEffort,
            EnableThinking: null))
    {
    }

    private readonly string _responsesEndpoint = NormalizeResponsesEndpoint(options.Endpoint);

    /// <summary>文件与推理走同一服务商，避免把本机或内网模型的图片和密钥发送到默认云服务。</summary>
    public string FilesEndpoint
    {
        get
        {
            var endpoint = new Uri(_responsesEndpoint);
            // 官方 DeepSeek 的 Files API 在根路径，兼容网关保留服务商配置的路径前缀。
            return new Uri(endpoint, endpoint.Host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase)
                ? "/files" : "files").AbsoluteUri;
        }
    }

        public async Task<LlmResponse> ChatAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ITool> tools,
        CancellationToken ct = default)
    {
        // ADR-077 V3-S2b-2「调用时过期」：provider 返回 file 失效错误时，SendWithFileRebuildAsync
        // 会在内部触发恰好一次重建（MarkExpired → 重新上传落库 → 重发），重建后仍失败抛 ProviderFileExpired。
        var (bufferedResponse, _) = await SendWithFileRebuildAsync(messages, tools, stream: false, ct, HttpVersion.Version11);
        using var response = bufferedResponse;
        var json = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            // 部分 provider 账号只接受 stream:true 的 Responses 请求（实测 fastrouter 的
            // gpt-6-astra / gpt-5.6-sol 路由返回 BadRequest + non_stream_not_allowed）。
            // 自我修复式回退：用 stream:true 重发同一请求，把 SSE 流聚合成 LlmResponse 返回，
            // 无需改动共享 provider 配置。只有该信号触发回退，其他错误保持原样 fail closed。
            if (IsNonStreamNotAllowedError(json))
                return await ChatViaStreamingFallbackAsync(messages, tools, ct);

            throw new HttpRequestException(
                $"LLM Responses API error ({response.StatusCode}): {json}",
                inner: null,
                response.StatusCode);
        }

        return ParseResponsesResponse(json);
    }

    /// <summary>
    /// 识别 provider 错误响应是否为「账号只接受流式」信号。只做保守匹配：错误体中出现
    /// <c>non_stream_not_allowed</c>（大小写不敏感）即判定，其余一律 false。
    /// 不解析 JSON：该信号在 code 与 message 两处都可能出现，且错误体不保证是合法 JSON。
    /// </summary>
    private static bool IsNonStreamNotAllowedError(string errorJson)
        => !string.IsNullOrWhiteSpace(errorJson)
           // ⚠️ 先用 ToLowerInvariant 归一，再做序数比较：不依赖 Contains 的重载语义/构建产物状态，
           // 使判定在任何构建下都确定地大小写不敏感（实测 provider 发的是全小写，但错误体大小写
           // 属第三方实现细节，不得因大小写而静默退化为 fail closed）。
           && errorJson.ToLowerInvariant().Contains("non_stream_not_allowed", StringComparison.Ordinal);

    /// <summary>
    /// 非流式请求被 provider 以「只接受流式」拒绝时的回退：用 stream:true 重发同一请求，
    /// 复用 <see cref="ChatStreamAsync"/> 的 SSE 解析语义，把 delta 流聚合成一个
    /// <see cref="LlmResponse"/>。聚合规则与非流式 <see cref="ParseResponsesResponse"/> 对齐：
    /// 文本/推理按序拼接；工具调用按 <see cref="StreamDelta.ToolCallIndex"/> 分组，id 取最后非空值，
    /// 名称与参数逐段拼接；usage 与 continuationState 取最后一个非空值。
    /// 截断（length/incomplete）时不暴露工具调用，与非流式 isIncomplete 分支一致
    /// （参数 JSON 可能不完整，不得进入执行）。
    /// </summary>
    private async Task<LlmResponse> ChatViaStreamingFallbackAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ITool> tools,
        CancellationToken ct)
    {
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var accumulatedToolCalls = new List<AccumulatedToolCall>();
        TokenUsageDto? usage = null;
        LlmContinuationState? continuationState = null;
        var toolCallsExecutable = true;
        string? finishReason = null;

        await foreach (var delta in ChatStreamAsync(messages, tools, ct))
        {
            if (delta.ContentDelta is { Length: > 0 })
                content.Append(delta.ContentDelta);
            if (delta.ReasoningDelta is { Length: > 0 })
                reasoning.Append(delta.ReasoningDelta);
            if (delta.ToolCallIndex.HasValue)
                AccumulateStreamedToolCall(accumulatedToolCalls, delta);
            if (delta.Usage is not null)
                usage = delta.Usage;
            if (delta.ContinuationState is not null)
                continuationState = delta.ContinuationState;
            if (delta.FinishReason is "length" or "incomplete")
                toolCallsExecutable = false;
            if (delta.FinishReason is not null)
                finishReason = delta.FinishReason;
        }

        IReadOnlyList<ToolCall>? toolCalls = toolCallsExecutable && accumulatedToolCalls.Count > 0
            ? accumulatedToolCalls
                .Select(call => new ToolCall(call.Id, call.Name, call.Arguments))
                .ToList()
            : null;

        return new LlmResponse(
            content.ToString(),
            toolCalls,
            reasoning.Length > 0 ? reasoning.ToString() : null,
            usage,
            continuationState) { FinishReason = finishReason };
    }

    /// <summary>
    /// 与 AgentExecutionService 的流式工具调用累积语义一致：按 index 分组，
    /// id 覆盖取最后非空值，名称与参数逐段拼接。
    /// </summary>
    private static void AccumulateStreamedToolCall(
        List<AccumulatedToolCall> accumulated, StreamDelta delta)
    {
        var index = delta.ToolCallIndex!.Value;
        while (accumulated.Count <= index)
            accumulated.Add(new AccumulatedToolCall { Index = accumulated.Count });

        var call = accumulated[index];
        if (delta.ToolCallId is not null)
            call.Id = delta.ToolCallId;
        if (delta.ToolCallNameDelta is not null)
            call.Name += delta.ToolCallNameDelta;
        if (delta.ToolCallArgsDelta is not null)
            call.Arguments += delta.ToolCallArgsDelta;
    }

    public IAsyncEnumerable<StreamDelta> ChatStreamAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ITool> tools,
        CancellationToken ct = default)
        => ChatStreamAsync(messages, tools, HttpVersion.Version11, ct);

    public async IAsyncEnumerable<StreamDelta> ChatStreamAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ITool> tools,
        Version preferredVersion,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var timing = new ProviderStreamTiming();
        var (streamResponse, pendingAttempt) = await SendWithFileRebuildAsync(
            messages, tools, stream: true, ct, preferredVersion, timing);
        using var response = streamResponse;
        TokenUsageDto? observedUsage = null;
        try
        {
        var headersMs = timing.HeadersMs;
        LlmCallDiagnosticsScope.Current?.MarkReadStream();

        if (!response.IsSuccessStatusCode)
        {
            var errorJson = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"LLM Responses API error ({response.StatusCode}): {errorJson}",
                inner: null,
                response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var parser = new ResponsesStreamParser();
        long chunkIndex = 0;
        long? lastProviderChunkAt = null;
        var emittedAnyDelta = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var readStartedAt = Stopwatch.GetTimestamp();
            var line = await reader.ReadLineAsync(ct);
            var readMs = ElapsedMilliseconds(readStartedAt);

            if (line is null)
                throw new HttpIOException(HttpRequestError.ResponseEnded,
                    "Responses stream ended before response.completed, response.incomplete or response.failed.");
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var data = line["data:".Length..].TrimStart();
            if (data.Length == 0)
                continue;
            if (data == "[DONE]")
                yield break;

            var providerChunkAt = Stopwatch.GetTimestamp();
            var providerGapMs = lastProviderChunkAt.HasValue
                ? ElapsedMilliseconds(lastProviderChunkAt.Value, providerChunkAt)
                : (long?)null;
            lastProviderChunkAt = providerChunkAt;
            chunkIndex++;

            var parseStartedAt = Stopwatch.GetTimestamp();
            var deltas = parser.Parse(data);
            var parseMs = ElapsedMilliseconds(parseStartedAt);
            for (var deltaIndex = 0; deltaIndex < deltas.Count; deltaIndex++)
            {
                var delta = deltas[deltaIndex];
                var firstForChunk = deltaIndex == 0;
                var firstForResponse = !emittedAnyDelta;
                var dispatchElapsedMs = timing.SinceDispatchMs;
                emittedAnyDelta = true;
                if (delta.Usage is { } reportedUsage)
                    observedUsage = reportedUsage;
                yield return delta with
                {
                    ProviderChunkIndex = chunkIndex,
                    ProviderReadMs = firstForChunk ? readMs : null,
                    ProviderChunkGapMs = firstForChunk ? providerGapMs : null,
                    ProviderPayloadChars = firstForChunk ? data.Length : null,
                    GatewayParseMs = firstForChunk ? parseMs : null,
                    ProviderDispatchElapsedMs = dispatchElapsedMs,
                    ProviderHeadersMs = firstForResponse ? headersMs : null,
                };
            }

            // DeepSeek terminates with a response event, without [DONE]. Do not
            // wait for socket EOF after the terminal usage/continuation arrived.
            if (parser.IsTerminal)
                yield break;
        }
        }
        finally
        {
            if (pendingAttempt is not null)
                await CompleteStreamAttemptAsync(pendingAttempt, observedUsage, null).ConfigureAwait(false);
        }
    }

    private HttpRequestMessage CreateRequest(string requestBody, Version preferredVersion)
    {
        var requestBytes = Encoding.UTF8.GetByteCount(requestBody);
        if (IsDeepSeek && requestBytes > 48L * 1024 * 1024)
        {
            // 本地体积闸门：把稳定因果码交给诊断作用域，使终态诊断能说清「是体积超限而不是网络问题」。
            if (LlmCallDiagnosticsScope.Current is { } limited)
            {
                limited.CauseCodeOverride = DiagnosticCauseCode.RequestTooLarge;
                limited.OverrideRetryable = false;
                limited.OverridePhase = DiagnosticPhaseKind.Serialize;
            }

            throw new VisionPipelineException(VisionErrorCodes.RequestLimitExceeded,
                "DeepSeek request body exceeds 48 MiB. Preprocess images or use Files API references.");
        }

        // 请求体字节数与真实派发次数只有网关知道：这是「上传阶段」诊断的关键事实。
        LlmCallDiagnosticsScope.Current?.MarkDispatch(requestBytes);

        var request = new HttpRequestMessage(HttpMethod.Post, _responsesEndpoint)
        {
            Version = preferredVersion,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = new StringContent(requestBody, Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(options.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        return request;
    }

    /// <summary>
    /// CORE-I1-06 T3: one real buffered send = one budget attempt. The streaming path owns its own attempts inside
    /// <see cref="SendWithFileRebuildAsync"/>; when no observer is bound this is a no-op.
    /// </summary>
    private async Task<HttpResponseMessage> SendBufferedWithAttemptAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var observer = LlmSendAttemptScope.Current;
        if (observer is null)
            return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

        var permit = await observer.BeforeSendAsync(
            new LlmSendAttemptRequest(options.Model, "", "", "", 0, options.MaxTokens ?? 0, DateTimeOffset.UtcNow), ct);
        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            LlmCallDiagnosticsScope.Current?.MarkHeaders();
        }
        catch (Exception ex)
        {
            await observer.CompleteAsync(permit, null, null, "llm.provider_failed:" + ex.GetType().Name,
                CancellationToken.None);
            throw;
        }

        string json;
        try
        {
            json = await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex)
        {
            // The send happened but the response body is unreadable: usage is unknown, not zero.
            await observer.CompleteAsync(permit, null, null,
                "llm.response_read_failed:" + ex.GetType().Name, CancellationToken.None);
            response.Dispose();
            throw;
        }
        TokenUsageDto? usage = null;
        try
        {
            usage = ParseResponsesUsage(JsonNode.Parse(json)?["usage"]);
        }
        catch (JsonException)
        {
        }
        var sendUsage = usage is null
            ? null
            : new LlmSendUsage(usage.PromptTokens, usage.CompletionTokens, usage.PromptCacheHitTokens);
        var reason = !response.IsSuccessStatusCode
            ? "llm.provider_failed:http_" + (int)response.StatusCode
            : sendUsage is null ? "llm.usage_unknown" : null;
        await observer.CompleteAsync(permit, sendUsage, $"responses:{options.Model}", reason, CancellationToken.None);
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? "application/json";
        var copy = new HttpResponseMessage(response.StatusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, mediaType),
        };
        response.Dispose();
        return copy;
    }

    /// <summary>
    /// ADR-077 V3-S2b-2「调用时过期」：发送请求；若 provider 返回 file 失效错误且本次请求含 file 模式图片
    /// 且具备重建上下文，则恰好一次 <see cref="IFileRefStore.MarkExpiredAsync"/> + 重新构建请求体
    /// （Planner 未命中 → 重新上传并落库 ready）后重发一次。重建后仍失败抛 <see cref="VisionErrorCodes.ProviderFileExpired"/>，
    /// 不盲目重试。非 file 失效错误原样返回给调用方处理。
    /// </summary>
    private sealed record SendAttemptHandoff(ILlmSendAttemptObserver Observer, LlmSendPermit Permit);

    private async ValueTask<SendAttemptHandoff?> BeginStreamAttemptAsync(CancellationToken ct)
    {
        var observer = LlmSendAttemptScope.Current;
        if (observer is null)
            return null;
        var permit = await observer.BeforeSendAsync(new LlmSendAttemptRequest(options.Model, "", "", "", 0,
            options.MaxTokens ?? 0, DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
        return new(observer, permit);
    }

    private async ValueTask CompleteStreamAttemptAsync(SendAttemptHandoff? handoff, TokenUsageDto? usage,
        string? failureReason)
    {
        if (handoff is null)
            return;
        var sendUsage = usage is null
            ? null
            : new LlmSendUsage(usage.PromptTokens, usage.CompletionTokens, usage.PromptCacheHitTokens);
        var reason = failureReason ?? (sendUsage is null ? "llm.usage_unknown" : null);
        await handoff.Observer.CompleteAsync(handoff.Permit, reason is null ? sendUsage : null,
            $"responses:{options.Model}", reason, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<(HttpResponseMessage Response, SendAttemptHandoff? Pending)> SendOnceAsync(
        string requestBody, bool stream, Version preferredVersion, ProviderStreamTiming? timing, CancellationToken ct)
    {
        using var request = CreateRequest(requestBody, preferredVersion);
        timing?.MarkDispatch();
        if (LlmRequestCapture.Enabled)
            await LlmRequestCapture.WriteAsync(request, options.Model, ct);
        SendAttemptHandoff? streamAttempt = null;
        HttpResponseMessage response;
        if (stream)
        {
            streamAttempt = await BeginStreamAttemptAsync(ct).ConfigureAwait(false);
            try
            {
                response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception ex)
            {
                // No stream was returned, so the iterator cannot settle this send in its finally.
                await CompleteStreamAttemptAsync(streamAttempt, null,
                    "llm.provider_failed:" + ex.GetType().Name).ConfigureAwait(false);
                throw;
            }
        }
        else
        {
            response = await SendBufferedWithAttemptAsync(request, ct);
        }
        timing?.MarkHeaders();
        LlmCallDiagnosticsScope.Current?.MarkHeaders();
        return (response, streamAttempt);
    }

    private async Task<(HttpResponseMessage Response, SendAttemptHandoff? Pending)> SendWithFileRebuildAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ITool> tools,
        bool stream,
        CancellationToken ct,
        Version preferredVersion,
        ProviderStreamTiming? timing = null)
    {
        var (requestBody, fileImages) = await BuildResponsesRequestBodyAsync(messages, tools, stream, ct);
        var (response, streamAttempt) = await SendOnceAsync(requestBody, stream, preferredVersion, timing, ct);

        if (response.IsSuccessStatusCode || !CanRebuildFileReferences(fileImages))
        {
            if (!response.IsSuccessStatusCode && stream)
            {
                await CompleteStreamAttemptAsync(streamAttempt, null,
                    "llm.provider_failed:http_" + (int)response.StatusCode).ConfigureAwait(false);
                streamAttempt = null;
            }
            return (response, streamAttempt);
        }

        var failedStatusCode = response.StatusCode;
        var errorJson = await response.Content.ReadAsStringAsync(ct);
        response.Dispose();
        if (!IsProviderFileExpiredError(errorJson))
        {
            if (stream)
                await CompleteStreamAttemptAsync(streamAttempt, null,
                    "llm.provider_failed:http_" + (int)failedStatusCode).ConfigureAwait(false);
            // 非 file 失效错误：不重建，按原始失败重新构造响应交给调用方抛错（保持既有语义）。
            throw new HttpRequestException(
                $"LLM Responses API error ({failedStatusCode}): {errorJson}",
                inner: null,
                failedStatusCode);
        }

        if (stream)
            await CompleteStreamAttemptAsync(streamAttempt, null,
                "llm.provider_failed:file_expired").ConfigureAwait(false);

        // 恰好一次重建：MarkExpired 所有 file 引用 → 重新 Build（Planner 对过期引用 miss → 重新上传落库）。
        var now = DateTimeOffset.UtcNow;
        foreach (var image in fileImages)
        {
            if (string.IsNullOrWhiteSpace(image.ArtifactSha256))
                continue;
            await FileRefStore!.MarkExpiredAsync(
                ProviderId!,
                CredentialEpoch!,
                image.ArtifactSha256,
                now,
                ct);
        }

        var (rebuiltBody, _) = await BuildResponsesRequestBodyAsync(messages, tools, stream, ct);
        var (rebuiltResponse, rebuiltAttempt) = await SendOnceAsync(rebuiltBody, stream, preferredVersion, timing, ct);
        if (!rebuiltResponse.IsSuccessStatusCode)
        {
            var rebuiltError = await rebuiltResponse.Content.ReadAsStringAsync(ct);
            rebuiltResponse.Dispose();
            if (stream)
                await CompleteStreamAttemptAsync(rebuiltAttempt, null,
                    "llm.provider_failed:http_" + (int)rebuiltResponse.StatusCode).ConfigureAwait(false);
            throw new VisionPipelineException(
                VisionErrorCodes.ProviderFileExpired,
                "Provider file reference expired even after one rebuild; aborting without blind retries.");
        }
        return (rebuiltResponse, rebuiltAttempt);
    }

    /// <summary>具备重建上下文（store + providerId + credentialEpoch + uploader 齐全）且本次请求含 file 模式图片。</summary>
    private bool CanRebuildFileReferences(IReadOnlyList<PlannedVisualInput> fileImages)
        => DeepSeekFilesUploader is not null
           && FileRefStore is not null
           && !string.IsNullOrWhiteSpace(ProviderId)
           && !string.IsNullOrWhiteSpace(CredentialEpoch)
           && fileImages.Any(image =>
               !string.IsNullOrWhiteSpace(image.FileId) && !string.IsNullOrWhiteSpace(image.ArtifactSha256));

    /// <summary>
    /// 识别 provider 错误响应是否为 file 失效（如 file expired / not found / invalid file_id）。
    /// 只做保守匹配；无法解析或信号不明显时返回 false（不触发重建）。
    /// 错误文本可能包含 provider 回显的 file_id，这里只返回布尔信号，绝不写入日志/异常 message。
    /// </summary>
    internal static bool IsProviderFileExpiredError(string errorJson)
    {
        if (string.IsNullOrWhiteSpace(errorJson))
            return false;

        string? message = null;
        string? code = null;
        try
        {
            var root = JsonNode.Parse(errorJson);
            var errorNode = root?["error"] as JsonObject ?? root as JsonObject;
            message = errorNode?["message"]?.GetValue<string>();
            code = errorNode?["code"]?.GetValue<string>();
        }
        catch (JsonException)
        {
            return false;
        }

        var haystack = string.Concat(message ?? string.Empty, " ", code ?? string.Empty);
        var normalized = haystack.ToLowerInvariant();
        // file 失效信号：同时提到 file 与失效/过期/找不到。
        return normalized.Contains("file", StringComparison.Ordinal)
               && (normalized.Contains("expired", StringComparison.Ordinal)
                   || normalized.Contains("not found", StringComparison.Ordinal)
                   || normalized.Contains("not_found", StringComparison.Ordinal)
                   || normalized.Contains("invalid", StringComparison.Ordinal)
                   || normalized.Contains("no longer", StringComparison.Ordinal)
                   || normalized.Contains("does not exist", StringComparison.Ordinal)
                   || normalized.Contains("unavailable", StringComparison.Ordinal)
                   || normalized.Contains("stale", StringComparison.Ordinal));
    }

    private async Task<(string Body, IReadOnlyList<PlannedVisualInput> FileImages)> BuildResponsesRequestBodyAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<ITool> tools, bool stream, CancellationToken ct)
    {
        var result = await VisualRequestBodyBudget.BuildAsync(
            allocation => BuildResponsesRequestOnceAsync(messages, tools, stream, ct, allocation),
            VisualArtifactResolver, string.Equals(ProviderId, "deepseek", StringComparison.OrdinalIgnoreCase)
                || new Uri(_responsesEndpoint).Host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase), ct);
        return (result.Body, result.State);
    }

    private async Task<PreparedVisualRequest<IReadOnlyList<PlannedVisualInput>>> BuildResponsesRequestOnceAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ITool> tools,
        bool stream,
        CancellationToken ct, long? preparationMaxBytes)
    {
        var root = new JsonObject
        {
            ["model"] = options.Model,
            ["stream"] = stream,
        };
        // DeepSeek is stateless and returns plaintext reasoning in content.
        // Other Responses providers need encrypted reasoning for local replay.
        if (!IsDeepSeek)
        {
            root["store"] = false;
            root["include"] = new JsonArray("reasoning.encrypted_content");
        }

        if (messages.Any(message =>
                message.Role == ChatRole.Tool
                && string.IsNullOrWhiteSpace(message.ToolCallId)))
        {
            throw new InvalidOperationException(
                "Responses function_call_output requires a non-empty call_id.");
        }

        var input = new JsonArray();
        var fileImages = new List<PlannedVisualInput>();
        // V5 切片二：一次 payload 构造一个请求级预算账本，贯穿本请求全部图片规划——
        // 工具 function_call_output 与用户 input_image 共用同一实例（显式参数传递，无 AsyncLocal）。
        var protocolSafeMessages = LlmMessageSequenceNormalizer.NormalizeForProvider(messages).Messages;
        var visionBudget = VisualInputRequestBudget.ForMessages(VisionPolicy, protocolSafeMessages, preparationMaxBytes);
        for (var messageOrdinal = 0; messageOrdinal < protocolSafeMessages.Count; messageOrdinal++)
            await AddInputItemsAsync(input, protocolSafeMessages[messageOrdinal], fileImages, visionBudget, messageOrdinal + 1, ct);
        root["input"] = input;

        if (tools.Count > 0)
        {
            var toolNodes = new JsonArray();
            foreach (var tool in tools)
            {
                toolNodes.Add(ResponsesPayload.BuildTool(tool.Name, tool.Description, tool.Parameters));
            }
            root["tools"] = toolNodes;
        }

        if (options.Temperature.HasValue)
            root["temperature"] = options.Temperature.Value;
        if (options.MaxTokens.HasValue)
            root["max_output_tokens"] = options.MaxTokens.Value;
        if (!string.IsNullOrWhiteSpace(options.ReasoningEffort))
        {
            root["reasoning"] = new JsonObject
            {
                ["effort"] = options.ReasoningEffort,
            };
        }

        return new(root.ToJsonString(ResponsesPayload.RequestJsonOptions), visionBudget, fileImages);
    }

    private async Task AddInputItemsAsync(
        JsonArray input,
        ChatMessage message,
        List<PlannedVisualInput> fileImages,
        VisualInputRequestBudget visionBudget,
        int messageOrdinal,
        CancellationToken ct)
    {
        if (message.Role == ChatRole.Assistant
            && message.ContinuationState is { OutputItemsJson.Count: > 0 } continuation
            && string.Equals(continuation.Protocol, ProtocolName, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var itemJson in continuation.OutputItemsJson)
            {
                var item = JsonNode.Parse(itemJson)
                    ?? throw new InvalidOperationException("Responses continuation item is invalid JSON.");
                input.Add(item);
            }
            return;
        }

        if (message.Role == ChatRole.Tool)
        {
            if (string.IsNullOrWhiteSpace(message.ToolCallId))
                throw new InvalidOperationException("Responses function_call_output requires a non-empty call_id.");

            var toolImageParts = ChatMessageMultimodalNormalizer.GetImageParts(message);
            JsonNode outputNode;
            if (toolImageParts.Count > 0)
            {
                // DeepSeek Responses 官方合同允许 input_image 出现在 function_call_output.output。
                // 只有明确支持图片型工具结果的协议才走该分支；不支持协议由各自 Gateway fail closed。
                var outputParts = new JsonArray();
                if (!string.IsNullOrWhiteSpace(message.Content))
                    outputParts.Add(new JsonObject
                    {
                        ["type"] = "input_text",
                        ["text"] = message.Content,
                    });

                                var plan = await PlanVisualInputsAsync(
                    toolImageParts,
                    visionBudget,
                    $"tool function_call_output @message#{messageOrdinal}",
                    ct);
                foreach (var image in plan.Images)
                {
                    outputParts.Add(BuildInputImageNode(image));
                    if (!string.IsNullOrWhiteSpace(image.FileId))
                        fileImages.Add(image);
                }

                outputNode = outputParts;
            }
            else
            {
                outputNode = JsonValue.Create(message.Content ?? string.Empty)!;
            }

            input.Add(new JsonObject
            {
                ["type"] = "function_call_output",
                ["call_id"] = message.ToolCallId,
                ["output"] = outputNode,
            });
            return;
        }

                if (message.Role == ChatRole.User)
        {
            var multimodalContent = await BuildMultimodalContentAsync(message, fileImages, visionBudget, messageOrdinal, ct);
            JsonNode contentNode = (JsonNode?)multimodalContent
                ?? JsonValue.Create(message.Content ?? string.Empty)!;
            input.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = contentNode,
            });
        }
        else if (!string.IsNullOrEmpty(message.Content) || message.Role != ChatRole.Assistant)
        {
            input.Add(new JsonObject
            {
                ["role"] = message.Role == ChatRole.System ? "system" : "assistant",
                ["content"] = message.Content ?? string.Empty,
            });
        }

        if (message.Role == ChatRole.Assistant && message.ToolCalls is { Count: > 0 })
        {
            foreach (var call in message.ToolCalls)
            {
                if (string.IsNullOrWhiteSpace(call.Id))
                    throw new InvalidOperationException("Responses function_call requires a non-empty call_id.");

                input.Add(new JsonObject
                {
                    ["type"] = "function_call",
                    ["call_id"] = call.Id,
                    ["name"] = call.Name,
                    ["arguments"] = call.ArgumentsJson ?? string.Empty,
                });
            }
        }
    }

        private async Task<JsonArray?> BuildMultimodalContentAsync(
        ChatMessage message,
        List<PlannedVisualInput> fileImages,
        VisualInputRequestBudget visionBudget,
        int messageOrdinal,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(WorkspaceId))
            return null;

        var content = new JsonArray();
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            content.Add(new JsonObject
            {
                ["type"] = "input_text",
                ["text"] = message.Content,
            });
        }

        var imageParts = ChatMessageMultimodalNormalizer.GetImageParts(message);
        // ADR-077 §5.5：无视觉解析通道 = 文本路由；图片部件不进入请求（文本模型的附件
        // 以消息正文 artifact:// 占位为准）。有解析通道而解析失败才由 Planner fail closed。
                if (imageParts.Count > 0 && VisualArtifactResolver is not null)
        {
            var plan = await PlanVisualInputsAsync(
                imageParts,
                visionBudget,
                $"user input_image @message#{messageOrdinal}",
                ct);
            foreach (var image in plan.Images)
            {
                content.Add(BuildInputImageNode(image));
                if (!string.IsNullOrWhiteSpace(image.FileId))
                    fileImages.Add(image);
            }
        }

        if (message.AudioArtifactIds is { Count: > 0 } && AudioArtifactResolver is not null)
        {
            foreach (var artifactId in message.AudioArtifactIds)
            {
                try
                {
                    var resolved = await AudioArtifactResolver.ResolveAsync(WorkspaceId!, artifactId, ct);
                    if (resolved is not null)
                    {
                        content.Add(new JsonObject
                        {
                            ["type"] = "input_audio",
                            ["input_audio"] = new JsonObject
                            {
                                ["data"] = ExtractDataPayload(resolved.DataUri),
                                ["format"] = resolved.Format,
                            },
                        });
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    Debug.WriteLine(
                        $"[ResponsesLlmGateway] Failed to resolve audio artifact '{artifactId}': {exception.Message}");
                }
            }
        }

        return content.Count > (string.IsNullOrWhiteSpace(message.Content) ? 0 : 1)
            ? content
            : null;
    }

        private async Task<VisualInputPlan> PlanVisualInputsAsync(
        IReadOnlyList<LlmImagePart> imageParts,
        VisualInputRequestBudget visionBudget,
        string budgetSource,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(WorkspaceId) || VisualArtifactResolver is null)
            throw new VisionPipelineException(
                VisionErrorCodes.ModelCapabilityMismatch,
                "Visual inputs require a workspace and a vision-capable route.");

                return await LlmVisualInputPlanner.PlanAsync(
            WorkspaceId!,
            imageParts,
            VisualArtifactResolver,
            policy: VisionPolicy,
            fileUploader: DeepSeekFilesUploader,
            fileRefStore: FileRefStore,
            providerId: ProviderId,
            credentialEpoch: CredentialEpoch,
            budget: visionBudget,
            budgetSource: budgetSource,
            ct: ct);
    }

    /// <summary>canonical detail → DeepSeek Responses detail（original 等价 high）。</summary>
    private static JsonObject BuildInputImageNode(PlannedVisualInput image)
    {
        if (!string.IsNullOrWhiteSpace(image.FileId))
        {
            // ADR-077 §6.1：file_id 模式只引用 provider 侧文件，不输出 image_url/detail。
            return new JsonObject
            {
                ["type"] = "input_image",
                ["file_id"] = image.FileId,
            };
        }

        return new JsonObject
        {
            ["type"] = "input_image",
            ["image_url"] = image.DataUri!,
            ["detail"] = string.Equals(image.Detail, VisionContentPartDetails.Low, StringComparison.Ordinal)
                ? "low"
                : "high",
        };
    }

    private static string ExtractDataPayload(string dataUri)
    {
        var commaIndex = dataUri.IndexOf(',');
        return dataUri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
               && commaIndex >= 0
            ? dataUri[(commaIndex + 1)..]
            : dataUri;
    }

    private static LlmResponse ParseResponsesResponse(string json)
    {
        var root = JsonNode.Parse(json)?.AsObject()
            ?? throw new InvalidOperationException("Invalid Responses API response: body is not a JSON object.");
        ThrowIfTerminalFailure(root);

        var output = root["output"] as JsonArray
            ?? throw new InvalidOperationException("Invalid Responses API response: output is missing.");
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var toolCalls = new List<ToolCall>();
        var continuationItems = new List<string>(output.Count);
        var seenCallIds = new HashSet<string>(StringComparer.Ordinal);
        var isIncomplete = ReadString(root, "status") == "incomplete";

        foreach (var sourceItem in output)
        {
            if (sourceItem is not JsonObject sourceObject)
                continue;

            var item = (JsonObject)sourceObject.DeepClone();
            switch (ReadString(item, "type"))
            {
                case "message":
                    AppendMessageContent(item["content"] as JsonArray, content);
                    break;
                case "reasoning":
                    AppendReasoningContent(item, reasoning);
                    break;
                case "function_call":
                {
                    var callId = EnsureUniqueCallId(ReadString(item, "call_id"), seenCallIds);
                    item["call_id"] = callId;
                    // A length-truncated function call may contain incomplete JSON arguments.
                    // Keep it replayable, but never expose it for execution in this turn.
                    if (!isIncomplete)
                    {
                        toolCalls.Add(new ToolCall(
                            callId,
                            ReadString(item, "name") ?? string.Empty,
                            ReadString(item, "arguments") ?? string.Empty));
                    }
                    break;
                }
            }
            continuationItems.Add(item.ToJsonString(ResponsesPayload.RequestJsonOptions));
        }

        return new LlmResponse(
            content.ToString(),
            toolCalls.Count > 0 ? toolCalls : null,
            reasoning.Length > 0 ? reasoning.ToString() : null,
            ParseResponsesUsage(root["usage"]),
            new LlmContinuationState(ProtocolName, continuationItems))
        {
            FinishReason = isIncomplete
                ? ReadString(root["incomplete_details"] as JsonObject, "reason") == "max_output_tokens" ? "length" : "incomplete"
                : toolCalls.Count > 0 ? "tool_calls" : "stop",
        };
    }

    private static void AppendMessageContent(JsonArray? parts, StringBuilder content)
    {
        if (parts is null)
            return;

        foreach (var part in parts.OfType<JsonObject>())
        {
            var type = ReadString(part, "type");
            if (type == "output_text")
                content.Append(ReadString(part, "text"));
            else if (type == "refusal")
                content.Append(ReadString(part, "refusal"));
        }
    }

    private static void AppendReasoningSummary(JsonArray? parts, StringBuilder reasoning)
    {
        if (parts is null)
            return;
        foreach (var part in parts.OfType<JsonObject>())
        {
            if (ReadString(part, "type") is "summary_text")
                reasoning.Append(ReadString(part, "text"));
        }
    }

    private static void AppendReasoningContent(JsonObject item, StringBuilder reasoning)
    {
        if (item["content"] is JsonArray content)
        {
            foreach (var part in content.OfType<JsonObject>())
            {
                if (ReadString(part, "type") is "reasoning_text")
                    reasoning.Append(ReadString(part, "text"));
            }
        }

        // OpenAI reasoning summaries and DeepSeek plaintext reasoning are different
        // Responses API shapes. Preserve both when a provider returns them together.
        AppendReasoningSummary(item["summary"] as JsonArray, reasoning);
    }

    private static TokenUsageDto? ParseResponsesUsage(JsonNode? usageNode)
    {
        if (usageNode is not JsonObject usage)
            return null;

        var inputTokens = ReadInt(usage, "input_tokens");
        var cachedTokens = ReadInt(usage["input_tokens_details"] as JsonObject, "cached_tokens");
        return new TokenUsageDto
        {
            PromptTokens = inputTokens,
            CompletionTokens = ReadInt(usage, "output_tokens"),
            ReasoningTokens = ReadInt(usage["output_tokens_details"] as JsonObject, "reasoning_tokens"),
            TotalTokens = ReadInt(usage, "total_tokens"),
            PromptCacheHitTokens = cachedTokens,
            PromptCacheMissTokens = inputTokens.HasValue && cachedTokens.HasValue
                ? Math.Max(0, inputTokens.Value - cachedTokens.Value)
                : null,
        };
    }

    private static void ThrowIfTerminalFailure(JsonObject response)
    {
        var status = ReadString(response, "status");
        if (status == "failed")
        {
            var error = response["error"] as JsonObject;
            throw new HttpRequestException(
                $"Responses API failed: {ReadString(error, "message") ?? "unknown provider error"}");
        }

        // `incomplete` is a successful HTTP terminal state with partial output, usage,
        // and replayable output items. The caller must receive that data instead of a
        // synthetic provider failure (most commonly the model reached max_output_tokens).
    }

    private static string EnsureUniqueCallId(string? providerCallId, HashSet<string> seenCallIds)
    {
        var callId = providerCallId;
        if (!string.IsNullOrWhiteSpace(callId) && seenCallIds.Add(callId))
            return callId;

        do
        {
            callId = CreateSyntheticCallId();
        }
        while (!seenCallIds.Add(callId));
        return callId;
    }

    private static string CreateSyntheticCallId()
        => $"call_pudding_{Guid.NewGuid():N}"[..40];

    private static string? ReadString(JsonObject? node, string propertyName)
        => node?[propertyName]?.GetValue<string>();

    private static int? ReadInt(JsonObject? node, string propertyName)
    {
        if (node?[propertyName] is not JsonValue value)
            return null;
        return value.TryGetValue<int>(out var intValue)
            ? intValue
            : value.TryGetValue<long>(out var longValue)
                ? checked((int)longValue)
                : null;
    }

    private static string NormalizeResponsesEndpoint(string? endpoint)
    {
        var trimmed = (endpoint ?? "https://api.openai.com/v1").TrimEnd('/');
        if (trimmed.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^"/chat/completions".Length];
        return trimmed + "/responses";
    }

    private static long ElapsedMilliseconds(long startedAt)
        => ElapsedMilliseconds(startedAt, Stopwatch.GetTimestamp());

    private static long ElapsedMilliseconds(long startedAt, long endedAt)
        => (long)((endedAt - startedAt) * 1000.0 / Stopwatch.Frequency);

    private sealed class ResponsesStreamParser
    {
        public bool IsTerminal { get; private set; }
        private readonly Dictionary<string, ToolStreamState> _toolsByItemId = new(StringComparer.Ordinal);
        private readonly Dictionary<int, ToolStreamState> _toolsByOutputIndex = [];
        private readonly List<ToolStreamState> _tools = [];
        private readonly HashSet<string> _callIds = new(StringComparer.Ordinal);

        public IReadOnlyList<StreamDelta> Parse(string json)
        {
            var root = JsonNode.Parse(json)?.AsObject()
                ?? throw new HttpRequestException("Invalid Responses API stream event JSON.");
            var eventType = ReadString(root, "type");

            return eventType switch
            {
                "response.output_text.delta" => TextDelta(root, "delta"),
                "response.refusal.delta" => TextDelta(root, "delta"),
                "response.reasoning_text.delta" => ReasoningDelta(root),
                "response.reasoning_summary_text.delta" => ReasoningDelta(root),
                "response.output_item.added" => OutputItemAdded(root),
                "response.output_item.done" => OutputItemDone(root),
                "response.function_call_arguments.delta" => FunctionArgumentsDelta(root),
                "response.function_call_arguments.done" => FunctionArgumentsDone(root),
                "response.completed" => ResponseCompleted(root),
                "response.failed" => throw CreateTerminalException(root, "failed"),
                "response.incomplete" => ResponseIncomplete(root),
                "error" => throw CreateErrorEventException(root),
                _ => [],
            };
        }

        private static IReadOnlyList<StreamDelta> TextDelta(JsonObject root, string propertyName)
        {
            var delta = ReadString(root, propertyName);
            return string.IsNullOrEmpty(delta) ? [] : [new StreamDelta { ContentDelta = delta }];
        }

        private static IReadOnlyList<StreamDelta> ReasoningDelta(JsonObject root)
        {
            var delta = ReadString(root, "delta");
            return string.IsNullOrEmpty(delta) ? [] : [new StreamDelta { ReasoningDelta = delta }];
        }

        private IReadOnlyList<StreamDelta> OutputItemAdded(JsonObject root)
        {
            if (root["item"] is not JsonObject item || ReadString(item, "type") != "function_call")
                return [];

            var state = GetOrCreateState(root, item);
            var name = ReadString(item, "name");
            if (!string.IsNullOrEmpty(name))
                state.Name = name;
            state.NameEmitted = !string.IsNullOrEmpty(state.Name);

            return
            [
                new StreamDelta
                {
                    ToolCallIndex = state.Index,
                    ToolCallId = state.CallId,
                    ToolCallIdWasSynthesized = state.CallIdWasSynthesized,
                    ToolCallNameDelta = state.Name,
                },
            ];
        }

        private IReadOnlyList<StreamDelta> FunctionArgumentsDelta(JsonObject root)
        {
            var state = GetOrCreateState(root, item: null);
            var delta = ReadString(root, "delta") ?? string.Empty;
            state.Arguments.Append(delta);
            state.SawArgumentDelta = true;
            return
            [
                new StreamDelta
                {
                    ToolCallIndex = state.Index,
                    ToolCallId = state.CallId,
                    ToolCallIdWasSynthesized = state.CallIdWasSynthesized,
                    ToolCallArgsDelta = delta,
                },
            ];
        }

        private IReadOnlyList<StreamDelta> FunctionArgumentsDone(JsonObject root)
        {
            var state = GetOrCreateState(root, item: null);
            var name = ReadString(root, "name");
            var nameDelta = !state.NameEmitted && !string.IsNullOrEmpty(name) ? name : null;
            if (!string.IsNullOrEmpty(name))
                state.Name = name;
            state.NameEmitted |= nameDelta is not null;

            var arguments = ReadString(root, "arguments");
            var argumentsDelta = !state.SawArgumentDelta && state.Arguments.Length == 0
                ? arguments
                : null;
            if (!string.IsNullOrEmpty(argumentsDelta))
                state.Arguments.Append(argumentsDelta);

            return
            [
                new StreamDelta
                {
                    ToolCallIndex = state.Index,
                    ToolCallId = state.CallId,
                    ToolCallIdWasSynthesized = state.CallIdWasSynthesized,
                    ToolCallNameDelta = nameDelta,
                    ToolCallArgsDelta = argumentsDelta,
                    FinishReason = "tool_calls",
                },
            ];
        }

        private IReadOnlyList<StreamDelta> OutputItemDone(JsonObject root)
        {
            if (root["item"] is not JsonObject item || ReadString(item, "type") != "function_call")
                return [];

            var state = GetOrCreateState(root, item);
            var name = ReadString(item, "name");
            var nameDelta = !state.NameEmitted && !string.IsNullOrEmpty(name) ? name : null;
            if (!string.IsNullOrEmpty(name))
                state.Name = name;
            state.NameEmitted |= nameDelta is not null;

            var arguments = ReadString(item, "arguments");
            var argumentsDelta = !state.SawArgumentDelta && state.Arguments.Length == 0
                ? arguments
                : null;
            if (!string.IsNullOrEmpty(argumentsDelta))
                state.Arguments.Append(argumentsDelta);

            if (nameDelta is null && argumentsDelta is null)
                return [];

            return
            [
                new StreamDelta
                {
                    ToolCallIndex = state.Index,
                    ToolCallId = state.CallId,
                    ToolCallIdWasSynthesized = state.CallIdWasSynthesized,
                    ToolCallNameDelta = nameDelta,
                    ToolCallArgsDelta = argumentsDelta,
                },
            ];
        }

        private IReadOnlyList<StreamDelta> ResponseCompleted(JsonObject root)
            => ResponseTerminal(root, incomplete: false);

        private IReadOnlyList<StreamDelta> ResponseIncomplete(JsonObject root)
            => ResponseTerminal(root, incomplete: true);

        private IReadOnlyList<StreamDelta> ResponseTerminal(JsonObject root, bool incomplete)
        {
            var response = root["response"] as JsonObject ?? root;
            ThrowIfTerminalFailure(response);
            IsTerminal = true;
            var continuation = CreateContinuation(response["output"] as JsonArray);
            var hasToolCalls = (response["output"] as JsonArray)?
                .OfType<JsonObject>()
                .Any(item => ReadString(item, "type") == "function_call") == true;

            return
            [
                new StreamDelta
                {
                    Usage = ParseResponsesUsage(response["usage"]),
                    ContinuationState = continuation,
                    FinishReason = incomplete
                        ? MapIncompleteReason(response)
                        : hasToolCalls ? "tool_calls" : "stop",
                },
            ];
        }

        private static string MapIncompleteReason(JsonObject response)
        {
            var details = response["incomplete_details"] as JsonObject;
            return ReadString(details, "reason") == "max_output_tokens"
                ? "length"
                : "incomplete";
        }

        private LlmContinuationState? CreateContinuation(JsonArray? output)
        {
            if (output is null)
                return null;

            var items = new List<string>(output.Count);
            for (var outputIndex = 0; outputIndex < output.Count; outputIndex++)
            {
                if (output[outputIndex] is not JsonObject sourceItem)
                    continue;
                var item = (JsonObject)sourceItem.DeepClone();
                if (ReadString(item, "type") == "function_call"
                    && TryFindState(ReadString(item, "id"), outputIndex, out var state))
                {
                    item["call_id"] = state.CallId;
                    if (string.IsNullOrWhiteSpace(ReadString(item, "name")) && !string.IsNullOrWhiteSpace(state.Name))
                        item["name"] = state.Name;
                    if (string.IsNullOrWhiteSpace(ReadString(item, "arguments")) && state.Arguments.Length > 0)
                        item["arguments"] = state.Arguments.ToString();
                }
                items.Add(item.ToJsonString(ResponsesPayload.RequestJsonOptions));
            }
            return new LlmContinuationState(ProtocolName, items);
        }

        private ToolStreamState GetOrCreateState(JsonObject root, JsonObject? item)
        {
            var itemId = ReadString(root, "item_id") ?? ReadString(item, "id");
            var outputIndex = ReadInt(root, "output_index");
            if (TryFindState(itemId, outputIndex, out var existing))
                return existing;

            var callId = ReadString(item, "call_id");
            var synthesized = string.IsNullOrWhiteSpace(callId) || !_callIds.Add(callId);
            if (synthesized)
            {
                do
                {
                    callId = CreateSyntheticCallId();
                }
                while (!_callIds.Add(callId));
            }

            var state = new ToolStreamState(
                _tools.Count,
                itemId,
                outputIndex,
                callId!,
                synthesized,
                ReadString(item, "name") ?? string.Empty);
            _tools.Add(state);
            if (!string.IsNullOrWhiteSpace(itemId))
                _toolsByItemId[itemId] = state;
            if (outputIndex.HasValue)
                _toolsByOutputIndex[outputIndex.Value] = state;
            return state;
        }

        private bool TryFindState(string? itemId, int? outputIndex, out ToolStreamState state)
        {
            if (!string.IsNullOrWhiteSpace(itemId) && _toolsByItemId.TryGetValue(itemId, out state!))
                return true;
            if (outputIndex.HasValue && _toolsByOutputIndex.TryGetValue(outputIndex.Value, out state!))
                return true;
            state = null!;
            return false;
        }

        private static HttpRequestException CreateTerminalException(JsonObject root, string status)
        {
            var response = root["response"] as JsonObject ?? root;
            if (status == "failed")
            {
                var error = response["error"] as JsonObject;
                return new HttpRequestException(
                    $"Responses API failed: {ReadString(error, "message") ?? "unknown provider error"}");
            }

            var details = response["incomplete_details"] as JsonObject;
            return new HttpRequestException(
                $"Responses API incomplete: {ReadString(details, "reason") ?? "unknown reason"}");
        }

        private static HttpRequestException CreateErrorEventException(JsonObject root)
        {
            var error = root["error"] as JsonObject;
            return new HttpRequestException(
                $"Responses API stream error: {ReadString(error, "message") ?? ReadString(root, "message") ?? "unknown provider error"}");
        }

        private sealed class ToolStreamState(
            int index,
            string? itemId,
            int? outputIndex,
            string callId,
            bool callIdWasSynthesized,
            string name)
        {
            public int Index { get; } = index;
            public string? ItemId { get; } = itemId;
            public int? OutputIndex { get; } = outputIndex;
            public string CallId { get; } = callId;
            public bool CallIdWasSynthesized { get; } = callIdWasSynthesized;
            public string Name { get; set; } = name;
            public bool NameEmitted { get; set; }
            public bool SawArgumentDelta { get; set; }
            public StringBuilder Arguments { get; } = new();
        }
    }
}
