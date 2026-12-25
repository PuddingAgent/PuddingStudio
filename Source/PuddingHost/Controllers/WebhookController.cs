using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingAgent.Connectors;

namespace PuddingAgent.Controllers;

/// <summary>
/// Webhook 接收端点 — 接收外部系统的 HTTP POST 事件，
/// 验证 HMAC-SHA256 签名后投递到连接器网关事件链路。
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("webhook")]
public sealed class WebhookController(
    WebhookConnector webhookConnector,
    ILogger<WebhookController> logger) : ControllerBase
{
    /// <summary>
    /// 接收外部 webhook 事件。
    /// POST /webhook/{channelId}
    /// 请求头 X-Webhook-Signature: sha256=...
    /// </summary>
    [HttpPost("{channelId}")]
    [RequestSizeLimit(1024 * 1024)]
    public async Task<IActionResult> ReceiveWebhook(
        string channelId,
        CancellationToken ct)
    {
        var signature = Request.Headers["X-Webhook-Signature"];
        var hubSignature = Request.Headers["X-Hub-Signature-256"];
        if (signature.Count + hubSignature.Count != 1)
            return Unauthorized(new { error = "Signature verification failed" });
        var signatureHeader = signature.Count == 1 ? signature[0] : hubSignature[0];
        if (string.IsNullOrWhiteSpace(signatureHeader))
            return Unauthorized(new { error = "Signature verification failed" });

        // 保留签名覆盖的 UTF-8 原文（含 BOM），拒绝会在解码时被替换的非法字节。
        using var reader = new StreamReader(Request.Body, new UTF8Encoding(false, true),
            detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        string body;
        try { body = await reader.ReadToEndAsync(ct); }
        catch (DecoderFallbackException) { return BadRequest(new { error = "Invalid UTF-8 body" }); }

        if (string.IsNullOrWhiteSpace(body))
            return BadRequest(new { error = "Empty body" });

        // 仅透传会话提示，避免将签名或其他凭据交给下游。
        var metadata = new Dictionary<string, string>();
        if (Request.Headers["X-Session-Id"].FirstOrDefault() is { } sessionId)
            metadata["X-Session-Id"] = sessionId;

        // 通过 WebhookConnector 验证签名并投递事件
        var accepted = await webhookConnector.HandleIncomingAsync(
            channelId, body, signatureHeader, metadata, ct);

        if (!accepted)
        {
            return Unauthorized(new { error = "Signature verification failed" });
        }

        var sessionHint = metadata.TryGetValue("X-Session-Id", out var sid) && !string.IsNullOrWhiteSpace(sid)
            ? sid
            : $"webhook-{channelId}-{Guid.NewGuid():N}"[..20];

        logger.LogInformation(
            "[Webhook] accepted channel={ChannelId} sessionHint={SessionId}",
            channelId, sessionHint);

        return Accepted(new
        {
            accepted = true,
            channelId,
            sessionId = sessionHint,
            observe = new
            {
                sse = $"/platform/api/chat/sessions/{sessionHint}/stream",
                history = $"/platform/api/chat/sessions/{sessionHint}/history",
            }
        });
    }
}
