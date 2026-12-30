using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public partial class TaskController
{
    /// <summary>
    /// GET /tasks/watch — Snapshot + Cursor Watch SSE。
    /// 默认发送首帧快照和任务详情。eventsOnly 只推送事件元数据，保留相同的全局游标和顺序。
    /// 支持 Last-Event-ID 请求头续传（断线重连不丢事件）；每 15s 发一次 : ping 心跳保活。
    /// </summary>
    [HttpGet("watch")]
    public async Task Watch(
        string workspaceId,
        [FromQuery] long? afterId = null,
        CancellationToken ct = default,
        [FromQuery] bool eventsOnly = false)
    {
        var cursor = ResolveCursor(afterId);
        if (cursor is null || cursor < 0)
        {
            await WriteSseJsonErrorAsync(
                StatusCodes.Status400BadRequest,
                "task.invalid_cursor",
                "afterId 和 Last-Event-ID 必须为非负整数。",
                ct);
            return;
        }

        ConfigureSseResponse(Response);

        try
        {
            using var subscription = _watch.Subscribe(workspaceId);
            if (eventsOnly)
            {
                await Response.Body.WriteAsync(": ready\n\n"u8.ToArray(), ct);
                await Response.Body.FlushAsync(ct);
            }
            else
            {
                var snapshot = await _store.QueryTasksAsync(
                    new TaskQuery { WorkspaceId = workspaceId, Limit = 500 }, ct);
                await WriteSseFrameAsync(Response, "task.snapshot",
                    JsonSerializer.Serialize(await ToDtosAsync(snapshot, ct)), id: null, ct);
            }

            var lastId = cursor.Value;
            var lastHeartbeat = DateTime.UtcNow;

            while (!ct.IsCancellationRequested)
            {
                var events = await subscription.ReadAsync(lastId, ct);
                Dictionary<string, TaskDto>? details = null;
                if (!eventsOnly && events.Count > 0)
                {
                    var ids = events.Select(e => e.TaskId).Distinct(StringComparer.Ordinal).ToArray();
                    var tasks = await _store.ReadByIdsAsync(workspaceId, ids, ct);
                    details = (await ToDtosAsync(tasks.Values.ToArray(), ct)).ToDictionary(t => t.TaskId);
                }
                foreach (var evt in events)
                {
                    var payload = BuildEventPayload(evt, details?.GetValueOrDefault(evt.TaskId));
                    await WriteSseFrameAsync(
                        Response,
                        payload.EventType,
                        JsonSerializer.Serialize(payload, IsStageEvent(evt.DecisionCode)
                            ? JsonSerializerOptions.Web : JsonSerializerOptions.Default),
                        evt.Id,
                        ct);
                    lastId = evt.Id;
                }

                if (DateTime.UtcNow - lastHeartbeat >= TimeSpan.FromSeconds(15))
                {
                    await Response.Body.WriteAsync(Encoding.UTF8.GetBytes(": ping\n\n"), ct);
                    await Response.Body.FlushAsync(ct);
                    lastHeartbeat = DateTime.UtcNow;
                }

                if (events.Count < TaskWatchFeed.PageSize)
                    await Task.Delay(TaskWatchFeed.PollInterval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 客户端断开（正常退出）。
        }
        catch (IOException)
        {
            // 客户端断开导致的写失败（正常退出）。
        }
    }

    private long? ResolveCursor(long? afterId)
    {
        if (afterId.HasValue)
        {
            return afterId.Value;
        }

        var value = Request.Headers["Last-Event-ID"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        return long.TryParse(value, out var parsed) ? parsed : null;
    }

    // Board events retain their existing wire format. Stage feeds use the camelCase room contract.
    private static bool IsStageEvent(string? code) => code is
        "task.dependencies.updated" or "task.dag.frontier_changed" or "task.stage.updated" or "task.stage.checklist_updated" or "task.stage.delivered" or "task.stage.verdict"
        or "task.stage.rolled_back" or "task.crew.slot_changed" or "workspace.throttling.updated";

    private TaskWatchEventDto BuildEventPayload(TaskEventEntity evt, TaskDto? task)
    {
        return new TaskWatchEventDto
        {
            Id = evt.Id,
            EventId = evt.EventId,
            Notification = evt.NotifyUserId != null && evt.NotifyUserId == ResolveAuthorId()
                ? TaskTriage.Notification(evt.DecisionCode) : null,
            TaskId = evt.TaskId,
            WorkspaceId = evt.WorkspaceId,
            Sequence = evt.Sequence,
            ActorId = evt.ActorId,
            ActorName = evt.ActorName,
            AgentId = evt.AgentId,
            Changes = TaskEventEntity.ReadChanges(evt.DetailJson),
            EventType = IsStageEvent(evt.DecisionCode) ? evt.DecisionCode! : TaskWireMaps.EventTypeToString(evt.EventType),
            CreatedAtUtc = evt.CreatedAtUtc,
            Task = task,
        };
    }

    private static void ConfigureSseResponse(HttpResponse response)
    {
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache, no-store";
        response.Headers.Connection = "keep-alive";
        response.Headers["X-Accel-Buffering"] = "no";
    }

    private static async Task WriteSseFrameAsync(
        HttpResponse response, string eventName, string data, long? id, CancellationToken ct)
    {
        var sb = new StringBuilder();
        if (id.HasValue)
        {
            sb.Append("id: ").Append(id.Value).Append('\n');
        }

        sb.Append("event: ").Append(eventName).Append('\n');
        sb.Append("data: ").Append(data).Append("\n\n");
        await response.Body.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ct);
        await response.Body.FlushAsync(ct);
    }

    private async Task WriteSseJsonErrorAsync(int statusCode, string code, string message, CancellationToken ct)
    {
        Response.StatusCode = statusCode;
        Response.ContentType = "application/json";
        await Response.WriteAsync(JsonSerializer.Serialize(new { code, message }), ct);
    }
}
