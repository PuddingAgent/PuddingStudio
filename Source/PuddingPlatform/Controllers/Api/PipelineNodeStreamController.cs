using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingPipelineDsl;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Pipelines;

namespace PuddingPlatform.Controllers.Api;

[ApiController]
[Authorize]
[Route("api/workspaces/{workspaceId}/pipelines/runs/{runId}/nodes/{nodeId}/stream")]
public sealed class PipelineNodeStreamController(IDbContextFactory<PlatformDbContext> factory) : ControllerBase
{
    private static readonly JsonSerializerOptions StreamJson = new(PipelineDslJson.Options) { WriteIndented = false };

    [HttpGet]
    public async Task Stream(string workspaceId, string runId, string nodeId, CancellationToken ct)
    {
        var user = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        var requestedCursor = Request.Headers["Last-Event-ID"].ToString();
        long cursor = -1;
        if (requestedCursor.Length > 0 && !long.TryParse(requestedCursor, NumberStyles.None, CultureInfo.InvariantCulture, out cursor))
            cursor = -1;
        NodeSnapshot? last = null;
        while (!ct.IsCancellationRequested)
        {
            PipelineNodeObservation? observation;
            await using (var db = await factory.CreateDbContextAsync(ct))
            {
                if (user is null || await WorkspaceAccessQuery.FindUserTypeAsync(db, workspaceId, user, WorkspaceAccessPolicy.ReadOnly, ct) is null)
                {
                    if (!Response.HasStarted) Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                observation = await PipelineNodeObservation.ReadAsync(db, workspaceId, runId, nodeId, ct);
            }
            if (observation is null)
            {
                if (!Response.HasStarted) Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var (snapshot, events) = observation;
            var latest = events.Count == 0 ? 0 : events[^1].Sequence;
            bool known = cursor == 0 ? events.Count < PipelineNodeObservation.ReplayLimit : events.Any(e => e.Sequence == cursor);
            if (last is null)
            {
                Response.ContentType = "text/event-stream; charset=utf-8";
                Response.Headers.CacheControl = "no-store";
            }
            if (!known)
            {
                await WriteEventAsync("node_snapshot", latest, new { snapshot, sequence = latest, events, reset = last is not null || requestedCursor.Length > 0 }, ct);
                cursor = latest;
            }
            else
            {
                if (last is null)
                    await WriteEventAsync("node_snapshot", null, new { snapshot, sequence = latest }, ct);
                foreach (var activity in events.Where(e => e.Sequence > cursor))
                {
                    await WriteEventAsync("node_activity", activity.Sequence, activity, ct);
                    cursor = activity.Sequence;
                }
                if (last is not null && last != snapshot)
                    await WriteEventAsync("node_snapshot", cursor, new { snapshot, sequence = cursor }, ct);
            }
            if (snapshot.IsTerminal) await WriteEventAsync("node_end", cursor, new { snapshot, sequence = cursor }, ct);
            else await Response.WriteAsync(": heartbeat\n\n", ct);
            await Response.Body.FlushAsync(ct);
            if (snapshot.IsTerminal) return;
            last = snapshot;
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    private Task WriteEventAsync<T>(string name, long? id, T data, CancellationToken ct)
    {
        var prefix = id.HasValue ? $"id: {id.Value.ToString(CultureInfo.InvariantCulture)}\n" : "";
        return Response.WriteAsync($"{prefix}event: {name}\ndata: {JsonSerializer.Serialize(data, StreamJson)}\n\n", ct);
    }
}
