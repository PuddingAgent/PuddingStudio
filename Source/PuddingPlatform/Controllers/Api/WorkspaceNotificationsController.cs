using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 工作区通知 SSE — 所有会话的摘要事件推送。
/// 
/// 前端页面生命周期内保持连接，接收跨会话通知：
///   · 异步子代理完成
///   · Cron 作业触发新会话
///   · 连接器收到新消息
/// 
/// 关联 ADR：Docs/07_architecture/16会话状态层与客户端解耦ADR.md §5 ADR-016-D
/// </summary>
[Authorize]
[ApiController]
[Route("api/workspaces/{workspaceId}/notifications")]
public class WorkspaceNotificationsController : ControllerBase
{
    private readonly ISessionStateManager _ssm;
    private readonly ILogger<WorkspaceNotificationsController> _logger;

    public WorkspaceNotificationsController(
        ISessionStateManager ssm,
        ILogger<WorkspaceNotificationsController> logger)
    {
        _ssm = ssm;
        _logger = logger;
    }

    /// <summary>
    /// 订阅工作区通知（SSE）。
    /// GET /api/workspaces/{workspaceId}/notifications/stream
    /// </summary>
    [HttpGet("stream")]
    public async Task NotificationStream(string workspaceId, CancellationToken ct)
    {
        ConfigureSseResponse(Response);

        var reader = _ssm.SubscribeWorkspace(workspaceId);

        _logger.LogInformation(
            "[WorkspaceNotifications] SSE subscribed workspace={Workspace}", workspaceId);

        try
        {
            // 一个写入者顺序输出心跳与事件；空闲时复用同一个等待读取的任务。
            await SseResponseWriter.WriteHeartbeatAsync(Response, ct);
            while (!ct.IsCancellationRequested)
            {
                var ready = reader.WaitToReadAsync(ct).AsTask();
                while (!ready.IsCompleted)
                {
                    try { await ready.WaitAsync(SseResponseWriter.HeartbeatInterval, ct); }
                    catch (TimeoutException)
                    {
                        await SseResponseWriter.WriteHeartbeatAsync(Response, ct);
                    }
                }
                if (!await ready) break;
                while (reader.TryRead(out var notification))
                {
                    var frame = ServerSentEventFrame.Json(notification.Type, notification);
                    await WriteSseAsync(Response, frame, ct);
                }
            }
        }
        catch (IOException)
        {
            _logger.LogDebug("[WorkspaceNotifications] SSE write failed workspace={Workspace}", workspaceId);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug(
                "[WorkspaceNotifications] SSE disconnected workspace={Workspace}", workspaceId);
        }
        finally
        {
            _ssm.UnsubscribeWorkspace(workspaceId, reader);
        }
    }

    // ── SSE 工具方法 ───────────────────────────────────

    private static void ConfigureSseResponse(HttpResponse response)
        => SseResponseWriter.Configure(response);

    private static Task WriteSseAsync(
        HttpResponse response,
        ServerSentEventFrame frame,
        CancellationToken ct)
        => SseResponseWriter.WriteFrameAndFlushAsync(response, frame, ct);
}
