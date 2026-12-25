using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuddingCode.Platform;
using PuddingHost.RealtimeDesktop;
using PuddingRealtimeAgent;

namespace PuddingHost.Controllers;

/// <summary>
/// M3 实时桌面助手专用双向实时会话通道与状态/控制端点（设计方案 §3、§5、§6 M3）。
/// <list type="bullet">
/// <item>与普通聊天轮询和普通聊天语音（<c>/api/voice/asr</c>）严格隔离，不改变普通聊天语音行为。</item>
/// <item>严格受 <c>RealtimeDesktopAgent:Enabled</c> 默认关闭开关门控；关闭时立即返回 403 且零窗口/语音/模型调用。</item>
/// <item>WebSocket 双向通道采用与 <c>RealtimeVoiceController</c> 相同的一次性首帧票据认证，凭据绝不进入 URL。</item>
/// </list>
/// </summary>
[ApiController]
[Route("api/realtime-desktop")]
public sealed class RealtimeDesktopSessionController(
    IOptionsMonitor<RealtimeDesktopAgentOptions> options,
    IRealtimeDesktopSessionHub sessionHub,
    ILogger<RealtimeDesktopSessionController> logger) : ControllerBase, PuddingPlatform.Controllers.Api.IWorkspaceSessionResource
{
    string? PuddingPlatform.Controllers.Api.IWorkspaceSessionResource.WorkspaceForSession(string sessionId) =>
        sessionHub.WorkspaceForSession(sessionId);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Authorize]
    [HttpGet("status")]
    public IActionResult Status()
    {
        var opts = options.CurrentValue;
        var defaultDisclosure = DataFlowDisclosure.Build(
            new CapabilityGrant(
                "preview-disclosure",
                RealtimeCapabilities.LocalControlOnly,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddMinutes(3)),
            cloudModelLabel: $"{opts.PreferredProviderId}/{opts.PreferredModelId}",
            cloudSpeechLabel: "复用既有 /api/voice/asr 实时转写通道（PuddingSpeech.RealtimeAsrSession）");

        return Ok(new
        {
            enabled = sessionHub.IsEnabled,
            defaultPreviewMode = opts.DefaultPreviewMode,
            preferredProviderId = opts.PreferredProviderId,
            preferredModelId = opts.PreferredModelId,
            globalStopHotkey = opts.GlobalStopHotkey,
            budget = new
            {
                maxModelRequests = opts.MaxModelRequests,
                maxOutboundImages = opts.MaxOutboundImages,
                maxAutoProcessingSeconds = opts.MaxAutoProcessingSeconds,
                maxEstimatedCostUsd = opts.MaxEstimatedCostUsd,
                pricingRates = opts.CreatePricingRates(),
            },
            disclosure = defaultDisclosure,
            shellTakeoverStatus = sessionHub.GetShellTakeoverStatus(),
        });
    }

    [Authorize]
    [HttpPost("sessions")]
    public IActionResult CreateSession([FromBody] CreateSessionHttpRequest body)
    {
        if (!sessionHub.IsEnabled)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                code = "feature_disabled",
                message = CreateRealtimeDesktopSessionResult.Disabled().Message,
            });
        }

        if (body is null)
            return BadRequest(new { code = "invalid_request", message = "请求体不能为空。" });

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.Identity?.Name ?? "anonymous";
        var now = DateTimeOffset.UtcNow;
        var grantTtl = TimeSpan.FromSeconds(Math.Max(1, options.CurrentValue.GrantTtlSeconds));
        var caps = BuildCapabilities(body);

        var result = sessionHub.CreateSession(new CreateRealtimeDesktopSessionRequest
        {
            Binding = new SessionBinding(
                WorkspaceId: body.WorkspaceId ?? "",
                SessionId: body.ConversationSessionId ?? "",
                AgentInstanceId: body.AgentInstanceId ?? "",
                RunId: string.IsNullOrWhiteSpace(body.RunId) ? $"rtd_run_{Guid.NewGuid():N}" : body.RunId,
                Window: new WindowIdentity(
                    body.WindowHandle,
                    body.WindowPid,
                    DateTimeOffset.FromUnixTimeSeconds(body.WindowStartedUnixSeconds),
                    body.WindowThreadId),
                IsSubAgent: body.IsSubAgent),
            UserId = userId,
            Grant = new CapabilityGrant($"grant_{Guid.NewGuid():N}", caps, now, now.Add(grantTtl)),
            PreviewOnly = body.PreviewOnly,
            FrozenLlmRoute = body.FrozenLlmRoute,
            PuddingWindowHandles = body.PuddingWindowHandles,
            PuddingProcessId = body.PuddingProcessId,
        });

        if (result.FeatureDisabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "feature_disabled", message = result.Message });
        if (!result.Accepted)
            return BadRequest(new { code = "invalid_session_binding", message = result.Message });

        Response.Headers.CacheControl = "no-store";
        return Ok(result);
    }

    [Authorize]
    [HttpPost("sessions/{sessionId}/stop")]
    public async Task<IActionResult> StopSession(
        string sessionId,
        [FromQuery] string? source = "button",
        CancellationToken ct = default)
    {
        if (!sessionHub.IsEnabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "feature_disabled" });

        var reason = string.Equals(source, "hotkey", StringComparison.OrdinalIgnoreCase)
            ? InterruptReason.GlobalHotkeyStop
            : InterruptReason.UserStop;

        var ack = await sessionHub.StopSessionAsync(sessionId, reason, ct);
        return ack is null
            ? NotFound(new { code = "session_not_found" })
            : Ok(ack);
    }

    [Authorize]
    [HttpPost("sessions/{sessionId}/resume")]
    public async Task<IActionResult> ResumeSession(string sessionId, CancellationToken ct = default)
    {
        if (!sessionHub.IsEnabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "feature_disabled" });

        var resumed = await sessionHub.ResumeSessionAsync(sessionId, ct);
        return Ok(new { sessionId, resumed });
    }

    [Authorize]
    [HttpGet("sessions/{sessionId}/cost")]
    public IActionResult GetCost(string sessionId)
    {
        if (!sessionHub.IsEnabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "feature_disabled" });

        var summary = sessionHub.GetCostSummary(sessionId);
        return summary is null ? NotFound(new { code = "session_not_found" }) : Ok(summary);
    }

    // JWT-authorized POST /sessions issues the single-use ticket. Presented in the first WebSocket frame, never in URL.
    [AllowAnonymous]
    [HttpGet("sessions/{sessionId}/stream")]
    public async Task Stream(string sessionId, CancellationToken ct)
    {
        if (!sessionHub.IsEnabled)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (!HttpContext.WebSockets.IsWebSocketRequest)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var origin = Request.Headers.Origin.ToString();
        if (origin.Length > 0 && (!Uri.TryCreate(origin, UriKind.Absolute, out var parsed)
            || !string.Equals(parsed.Authority, Request.Host.Value, StringComparison.OrdinalIgnoreCase)
            || parsed.Scheme != Request.Scheme))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
        var sendGate = new SemaphoreSlim(1, 1);

        try
        {
            using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            authCts.CancelAfter(TimeSpan.FromSeconds(10));
            var authFrame = await ReceiveMessageAsync(socket, authCts.Token);
            if (authFrame is null || authFrame.Value.Kind != WebSocketMessageType.Text)
            {
                await SendJsonAsync(socket, sendGate, new { type = "error", code = "invalid_auth_frame" }, ct);
                return;
            }

            string? ticket;
            using (var doc = JsonDocument.Parse(authFrame.Value.Bytes))
            {
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var tProp) || tProp.GetString() != "auth"
                    || !root.TryGetProperty("ticket", out var ticketProp))
                {
                    await SendJsonAsync(socket, sendGate, new { type = "error", code = "invalid_auth_frame" }, ct);
                    return;
                }
                ticket = ticketProp.GetString();
            }

            if (!sessionHub.TryConsumeChannelTicket(sessionId, ticket)
                || !sessionHub.TryGetOutboundReader(sessionId, out var outboundReader)
                || outboundReader is null)
            {
                await SendJsonAsync(socket, sendGate, new { type = "error", code = "unauthorized" }, ct);
                return;
            }

            using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pumpTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var envelope in outboundReader.ReadAllAsync(loopCts.Token))
                    {
                        if (socket.State != WebSocketState.Open)
                            break;
                        await SendJsonAsync(socket, sendGate, envelope, loopCts.Token);
                    }
                }
                catch (OperationCanceledException) { }
                catch (WebSocketException) { }
            }, CancellationToken.None);

            try
            {
                while (socket.State == WebSocketState.Open && !loopCts.IsCancellationRequested)
                {
                    var frame = await ReceiveMessageAsync(socket, loopCts.Token);
                    if (frame is null)
                        break;

                    if (frame.Value.Kind == WebSocketMessageType.Binary)
                    {
                        sessionHub.TrySendPttAudioFrame(sessionId, frame.Value.Bytes);
                        continue;
                    }

                    await HandleTextFrameAsync(sessionId, frame.Value.Bytes, socket, sendGate, loopCts.Token);
                }
            }
            finally
            {
                await loopCts.CancelAsync();
                try { await pumpTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[RealtimeDesktop] WebSocket session {SessionId} ended with error", sessionId);
        }
        finally
        {
            using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "realtime desktop channel closed", closeCts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
            {
                socket.Abort();
            }
            sendGate.Dispose();
        }
    }

    private async Task HandleTextFrameAsync(
        string sessionId,
        byte[] bytes,
        WebSocket socket,
        SemaphoreSlim sendGate,
        CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        var type = root.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;

        switch (type)
        {
            case "ptt_start":
                await sessionHub.StartPttSpeechAsync(sessionId, ct);
                break;

            case "ptt_finish":
            {
                double? releasedAt = root.TryGetProperty("releasedAtMs", out var rProp) && rProp.TryGetDouble(out var d) ? d : null;
                sessionHub.FinishPttSpeech(sessionId, releasedAt);
                break;
            }

            case "ptt_cancel":
                await sessionHub.CancelPttSpeechAsync(sessionId, ct);
                break;

            case "speech_delta":
            case "speech_completed":
            case "speech_failed":
            case "speech_cancel":
            {
                var kind = type switch
                {
                    "speech_delta" => SpeechEventKind.TranscriptDelta,
                    "speech_completed" => SpeechEventKind.Completed,
                    "speech_failed" => SpeechEventKind.Failed,
                    _ => SpeechEventKind.Canceled,
                };
                var sentenceId = root.TryGetProperty("sentenceId", out var sProp) && sProp.TryGetInt32(out var sid) ? sid : (int?)null;
                var text = root.TryGetProperty("text", out var txtProp) ? txtProp.GetString() : null;
                var isFinal = root.TryGetProperty("isFinal", out var fProp) && fProp.ValueKind == JsonValueKind.True;
                var audioDelta = root.TryGetProperty("audioSecondsDelta", out var aProp) && aProp.TryGetDouble(out var ad) ? ad : 0;
                var pttReleased = root.TryGetProperty("pttReleasedAtMs", out var prProp) && prProp.TryGetDouble(out var pr) ? pr : (double?)null;
                var asrDrain = root.TryGetProperty("asrDrainMs", out var drProp) && drProp.TryGetDouble(out var dr) ? dr : (double?)null;
                var errCode = root.TryGetProperty("code", out var cProp) ? cProp.GetString() : null;

                await sessionHub.IngestExternalSpeechEventAsync(
                    sessionId,
                    new SpeechStreamEvent(kind, sentenceId, text, isFinal, errCode, audioDelta),
                    allowReadOnlyWarmup: false,
                    pttReleasedAtMs: pttReleased,
                    asrDrainMs: asrDrain,
                    ct: ct);
                break;
            }

            case "text_instruction":
            case "correction":
            {
                var instruction = root.TryGetProperty("instruction", out var iProp) ? iProp.GetString() ?? "" : "";
                var speechSeconds = root.TryGetProperty("speechSeconds", out var ssProp) && ssProp.TryGetDouble(out var ss) ? ss : 0;
                var pttReleased = root.TryGetProperty("pttReleasedAtMs", out var prProp) && prProp.TryGetDouble(out var pr) ? pr : (double?)null;
                var asrDrain = root.TryGetProperty("asrDrainMs", out var drProp) && drProp.TryGetDouble(out var dr) ? dr : (double?)null;

                await sessionHub.SubmitInstructionAsync(
                    sessionId,
                    new RealtimeVoiceTurnSubmission(
                        Instruction: instruction,
                        IsCorrection: type == "correction",
                        SpeechSeconds: speechSeconds,
                        PttReleasedAtMs: pttReleased,
                        AsrDrainMs: asrDrain),
                    ct);
                break;
            }

            case "stop":
            {
                var source = root.TryGetProperty("source", out var srcProp) ? srcProp.GetString() : "button";
                var reason = string.Equals(source, "hotkey", StringComparison.OrdinalIgnoreCase)
                    ? InterruptReason.GlobalHotkeyStop
                    : InterruptReason.UserStop;
                var ack = await sessionHub.StopSessionAsync(sessionId, reason, ct);
                if (ack is not null)
                    await SendJsonAsync(socket, sendGate, new { type = "stop_ack", payload = ack }, ct);
                break;
            }

            case "resume":
            {
                var resumed = await sessionHub.ResumeSessionAsync(sessionId, ct);
                await SendJsonAsync(socket, sendGate, new { type = "resume_ack", resumed }, ct);
                break;
            }

            case "takeover_event":
            {
                var handle = root.TryGetProperty("windowHandle", out var hProp) && hProp.TryGetInt64(out var h) ? h : 0;
                var pid = root.TryGetProperty("processId", out var pProp) && pProp.TryGetInt32(out var p) ? p : 0;
                var injected = root.TryGetProperty("isInjected", out var injProp) && injProp.ValueKind == JsonValueKind.True;
                var execOrig = root.TryGetProperty("isExecutorOriginated", out var exProp) && exProp.ValueKind == JsonValueKind.True;
                await sessionHub.ReportShellInputActivityAsync(
                    new InputActivityEvent(handle, pid, injected, execOrig),
                    ct: ct);
                break;
            }
        }
    }

    private static async Task SendJsonAsync(WebSocket socket, SemaphoreSlim gate, object payload, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        await gate.WaitAsync(ct);
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<(WebSocketMessageType Kind, byte[] Bytes)?> ReceiveMessageAsync(WebSocket socket, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        ValueWebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (part.MessageType == WebSocketMessageType.Close)
                return null;
            var limit = part.MessageType == WebSocketMessageType.Text ? 65536 : 32000;
            if (ms.Length + part.Count > limit)
                return null;
            ms.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);

        return (part.MessageType, ms.ToArray());
    }

    private static RealtimeCapabilities BuildCapabilities(CreateSessionHttpRequest body)
    {
        var caps = RealtimeCapabilities.ReadControls;
        if (body.AllowControlWindow) caps |= RealtimeCapabilities.ControlWindow;
        if (body.AllowCaptureWindowImage) caps |= RealtimeCapabilities.CaptureWindowImage;
        if (body.AllowSendTextToCloud) caps |= RealtimeCapabilities.SendTextToCloud;
        if (body.AllowSendImageToCloud) caps |= RealtimeCapabilities.SendImageToCloud;
        if (body.AllowCloudSpeechToText) caps |= RealtimeCapabilities.CloudSpeechToText;
        return caps;
    }

    public sealed record CreateSessionHttpRequest
    {
        public string? WorkspaceId { get; init; }
        public string? ConversationSessionId { get; init; }
        public string? AgentInstanceId { get; init; }
        public string? RunId { get; init; }
        public long WindowHandle { get; init; }
        public int WindowPid { get; init; }
        public long WindowStartedUnixSeconds { get; init; }
        public int WindowThreadId { get; init; }
        public bool IsSubAgent { get; init; }
        public bool? PreviewOnly { get; init; }
        public bool AllowControlWindow { get; init; } = true;
        public bool AllowCaptureWindowImage { get; init; }
        public bool AllowSendTextToCloud { get; init; }
        public bool AllowSendImageToCloud { get; init; }
        public bool AllowCloudSpeechToText { get; init; }
        public LlmRouteSnapshot? FrozenLlmRoute { get; init; }
        public long[]? PuddingWindowHandles { get; init; }
        public int? PuddingProcessId { get; init; }
    }
}
