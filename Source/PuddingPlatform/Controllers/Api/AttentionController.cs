using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Mobile;

namespace PuddingPlatform.Controllers.Api;

[Authorize, ApiController, Route("api/me"), ResponseCache(NoStore = true)]
public sealed class AttentionController(PlatformDbContext db, MobileConnections connections,
    UserPresenceTracker presence, AttentionInbox inbox, ApprovalGrants grants) : ControllerBase
{
    private string Actor => ChatOwner.Authenticated(User) ?? throw new UnauthorizedAccessException();

    [HttpGet("attention-inbox")]
    public Task<AttentionSnapshot> Inbox([FromQuery] string? workspaceId, CancellationToken ct) =>
        inbox.ReadAsync(Actor, workspaceId, true, ct);

    [HttpGet("attention-preferences")]
    public Task<AttentionPreferences> Preferences(CancellationToken ct) =>
        AttentionPreferences.ReadAsync(db, Actor, ct);

    [HttpPut("attention-preferences")]
    public async Task<IActionResult> Update(AttentionPreferences body, CancellationToken ct)
    {
        var prefs = body.Defaults();
        if (prefs.Level is not ("muted" or "attention_only" or "smart" or "verbose") ||
            prefs.DesktopEscalationSeconds is < 0 or > 3600 ||
            !TimeOnly.TryParseExact(prefs.QuietHours!.Start, "HH:mm", out _) ||
            !TimeOnly.TryParseExact(prefs.QuietHours.End, "HH:mm", out _) ||
            prefs.Channels is not (JsonArray or JsonObject) ||
            (!string.IsNullOrWhiteSpace(prefs.MutedUntilUtc) && !DateTimeOffset.TryParse(prefs.MutedUntilUtc, out _)))
            return BadRequest();
        await db.Database.ExecuteSqlAsync($"""
            INSERT OR REPLACE INTO user_attention_preferences(user_id,preferences_json,updated_at_utc)
            VALUES({Actor},{JsonSerializer.Serialize(prefs, JsonSerializerOptions.Web)},{DateTimeOffset.UtcNow})
            """, ct);
        return Ok(prefs);
    }

    [HttpPost("presence/heartbeat")]
    public IActionResult Heartbeat(ClientPresenceHeartbeat body)
    {
        if (body.FocusState is not ("focused" or "background" or "hidden" or "blurred" or "idle")) return BadRequest();
        var device = HttpContext.Items[typeof(VerifiedDevice)] as VerifiedDevice;
        if (body.ClientKind == "mobile_app" && (device == null || device.DeviceId != body.DeviceId)) return Unauthorized();
        var now = DateTimeOffset.UtcNow;
        presence.Beat(Actor, body, now);
        return Ok(new { lastSeenAtUtc = now });
    }

    [HttpGet("/ws/mobile/attention")]
    public async Task<IActionResult> Listen(CancellationToken ct)
    {
        if (HttpContext.Items[typeof(VerifiedDevice)] is not VerifiedDevice device) return Unauthorized();
        if (!HttpContext.WebSockets.IsWebSocketRequest) return BadRequest();
        // Capture the replay boundary before the client can submit its first turn.
        var chatHead = await db.ConversationEvents.MaxAsync(e => (long?)e.Id, ct) ?? 0;
        var taskHead = await db.TaskEvents.MaxAsync(e => (long?)e.Id, ct) ?? 0;
        using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (long.TryParse(User.FindFirst("exp")?.Value, out var seconds))
        {
            var left = DateTimeOffset.FromUnixTimeSeconds(seconds) - DateTimeOffset.UtcNow;
            lifetime.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        }
        await connections.RunAsync(device, socket, (chatHead, taskHead), lifetime.Token);
        return new EmptyResult();
    }

    [HttpGet("approval-hotspots")]
    public Task<List<ApprovalHotspot>> Hotspots(CancellationToken ct) => grants.HotspotsAsync(Actor, ct);

    [HttpPost("approval-hotspots/{hotspotId}/dismiss")]
    public async Task<IActionResult> Dismiss(string hotspotId, CancellationToken ct) =>
        await db.Database.ExecuteSqlAsync($"""
            UPDATE tool_approval_hotspots SET status='dismissed' WHERE hotspot_id={hotspotId} AND user_id={Actor} AND status='active'
            """, ct) == 1 ? NoContent() : NotFound();

    public sealed record PromoteHotspot(string HotspotId, string Scope);

    [HttpPost("/api/approval-rules/promote")]
    public async Task<IActionResult> Promote(PromoteHotspot body, CancellationToken ct)
    {
        var item = (await grants.HotspotsAsync(Actor, ct)).SingleOrDefault(h => h.HotspotId == body.HotspotId);
        if (item == null) return NotFound();
        if (item.Scope != body.Scope || string.IsNullOrWhiteSpace(item.Scope)) return BadRequest();
        if (await WorkspaceAccessQuery.GetEffectiveAccessAsync(db, item.WorkspaceId, Actor, ct) != WorkspaceAccessPolicy.Manage)
            return Forbid();
        var ruleId = await grants.PromoteAsync(Actor, item, ct);
        return ruleId == null ? Conflict() : Ok(new { ruleId, status = "promoted" });
    }

    [HttpGet("/api/tool-approval/leases")]
    public Task<List<ApprovalLease>> Leases(CancellationToken ct) => grants.LeasesAsync(Actor, ct);

    [HttpDelete("/api/tool-approval/leases/{leaseId}")]
    public async Task<IActionResult> Revoke(string leaseId, CancellationToken ct) =>
        await db.Database.ExecuteSqlAsync($"""
            UPDATE tool_approval_leases SET revoked_at_utc={DateTimeOffset.UtcNow}
            WHERE lease_id={leaseId} AND (user_id={Actor} OR {User.IsInRole("admin")}) AND revoked_at_utc IS NULL
            """, ct) == 1 ? NoContent() : NotFound();
}
