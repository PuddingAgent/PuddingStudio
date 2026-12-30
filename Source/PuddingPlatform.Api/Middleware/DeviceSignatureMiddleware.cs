using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Mobile;

public sealed class DeviceSignatureMiddleware(RequestDelegate next)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _seen = new();
    private long _nextSweep;

    private bool FirstUse(string text)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nextSweep = Interlocked.Read(ref _nextSweep);
        if (now >= nextSweep && Interlocked.CompareExchange(ref _nextSweep, now + 60, nextSweep) == nextSweep)
            foreach (var entry in _seen)
                if (entry.Value < now) _seen.TryRemove(entry);
        // A timestamp up to five minutes ahead can still be accepted ten minutes from now.
        return _seen.TryAdd(DeviceProof.Hash(text), now + 600);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var identity = context.User;
        var bound = identity.FindFirst("mobile_device")?.Value;
        if (bound is null && !request.Headers.ContainsKey("X-Device-Id"))
        {
            await next(context);
            return;
        }

        var db = context.RequestServices.GetRequiredService<PlatformDbContext>();
        var id = request.Headers["X-Device-Id"].ToString();
        var stamp = request.Headers["X-Device-Timestamp"].ToString();
        var family = identity.FindFirst("mobile_family")?.Value;
        var user = Controllers.Api.ChatOwner.Authenticated(identity);
        var ct = context.RequestAborted;
        if ((request.Headers.TryGetValue("X-Device-Key-Algorithm", out var algorithm) && algorithm != "sm2") ||
            user == null || id != bound || string.IsNullOrEmpty(id) || !DeviceProof.Fresh(stamp) ||
            !(await MobilePolicy.ReadAsync(db, ct)).Enabled)
        {
            context.Response.StatusCode = 401;
            return;
        }
        var key = await db.Database.SqlQuery<string>($"""
            SELECT d.device_public_key_b64 AS Value FROM mobile_devices d JOIN mobile_refresh_tokens r USING(device_id)
            WHERE d.device_id={id} AND d.user_id={user} AND d.status='active' AND r.family_id={family}
              AND r.used_at_utc IS NULL AND r.revoked_at_utc IS NULL AND r.expires_at_utc>{DateTimeOffset.UtcNow}
            """).SingleOrDefaultAsync(ct);
        // Dio signs Uri.path before Kestrel unescapes route characters (e.g. %3A).
        var target = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()?.RawTarget;
        var path = target is { Length: > 0 } && target[0] == '/'
            ? target.Split('?', 2)[0] : request.PathBase.Add(request.Path).ToUriComponent();
        var text = $"{id}:{stamp}:{request.Method}:{path}";
        if (key is null || DeviceProof.Verify(key, text,
                request.Headers["X-Device-Signature"].ToString()) == null ||
            !await db.AppUsers.AnyAsync(u => u.UserId == user && u.IsEnabled, ct) || !FirstUse(text))
        {
            context.Response.StatusCode = 401;
            return;
        }
        context.Items[typeof(VerifiedDevice)] = new VerifiedDevice(id, key, user);
        if (request.Path.StartsWithSegments("/api/sessions") && HttpMethods.IsPost(request.Method))
            request.EnableBuffering();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE mobile_devices SET last_seen_at_utc={DateTimeOffset.UtcNow},last_ip={context.Connection.RemoteIpAddress?.ToString()}
            WHERE device_id={id} AND (last_seen_at_utc IS NULL OR last_seen_at_utc<{DateTimeOffset.UtcNow.AddSeconds(-10)})
            """, ct);
        await next(context);
    }
}
