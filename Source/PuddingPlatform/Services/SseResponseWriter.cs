using System.Text.Json;
using PuddingCode.Platform;

namespace PuddingPlatform.Services;

/// <summary>
/// 共享 SSE 响应工具 — 消除 SessionEventsController / WorkspaceNotificationsController / MessageIngressController
/// 中重复的 ConfigureSseResponse 和 WriteRawSseFrame 方法。
/// </summary>
public static class SseResponseWriter
{
    // 在最短的 10 秒代理等待期内，首帧和后续心跳都需及时送达。
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);

    /// <summary>连接复用由 HTTP 栈处理，不发送 HTTP/2 不允许的逐跳头。</summary>
    public static void Configure(HttpResponse response)
    {
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache, no-transform";
        response.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
        response.Headers["X-Accel-Buffering"] = "no";
    }

    // 注释没有事件 ID，不改变重放游标，也不触发前端业务回调。
    public static async Task WriteHeartbeatAsync(HttpResponse response, CancellationToken ct)
    {
        await response.WriteAsync(": heartbeat\n\n", ct);
        await response.Body.FlushAsync(ct);
    }

    /// <summary>
    /// 写入一帧 SSE 事件到响应流。如果帧数据中包含 sequenceNum，自动写入 id: 行。
    /// </summary>
    public static async Task WriteFrameAsync(
        HttpResponse response,
        ServerSentEventFrame frame,
        CancellationToken ct)
    {
        var seq = TryReadSequenceNum(frame.Data);
        if (seq.HasValue)
            await response.WriteAsync($"id: {seq.Value}\n", ct);
        await response.WriteAsync($"event: {frame.Event}\n", ct);
        await response.WriteAsync($"data: {frame.Data}\n\n", ct);
    }

    /// <summary>写入并 flush，适用于不批处理的 SSE 流。</summary>
    public static async Task WriteFrameAndFlushAsync(
        HttpResponse response,
        ServerSentEventFrame frame,
        CancellationToken ct)
    {
        await WriteFrameAsync(response, frame, ct);
        await response.Body.FlushAsync(ct);
    }

    private static long? TryReadSequenceNum(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("sequenceNum", out var seq) &&
                seq.TryGetInt64(out var value))
                return value;
        }
        catch (JsonException) { }
        return null;
    }
}
