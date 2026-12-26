using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCrypto;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Mobile;

public sealed record MobilePolicy(bool Enabled = true, bool QrLoginEnabled = true,
    string Server = "https://pudding.morenote.top", int AccessTokenMinutes = 15, int RefreshTokenDays = 30,
    int DesktopEscalationSeconds = 60, int OfflineFallbackSeconds = 30, bool AllowLegacyEd25519 = false)
{
    // Aliases aligned with Web Admin MobilePolicyDto so both canonical and Admin UI fields stay in sync.
    public string DefaultServerUrl => Server;
    public int DesktopEscalationDefaultSeconds => DesktopEscalationSeconds;
    public int AppOfflineFeishuFallbackSeconds => OfflineFallbackSeconds;

    // The administrator-selected origin is authoritative, even behind a proxy.
    // Never derive QR destinations from client-supplied forwarding headers.
    internal static string? HttpsOrigin(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsWellFormedOriginalString() || value.Contains('@') || uri.AbsolutePath != "/" ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            value.AsSpan("https://".Length).TrimEnd('/').Contains('/')) return null;
        return uri.GetLeftPart(UriPartial.Authority);
    }

    internal static async Task<MobilePolicy> ReadAsync(PlatformDbContext db, CancellationToken ct)
    {
        var json = await db.Database.SqlQuery<string>($"SELECT policy_json AS Value FROM mobile_policy WHERE id=1")
            .SingleOrDefaultAsync(ct);
        return json == null ? new() : JsonSerializer.Deserialize<MobilePolicy>(json)!;
    }
}

public sealed record MobilePolicyUpdate(bool? Enabled = null, bool? QrLoginEnabled = null,
    string? Server = null, string? DefaultServerUrl = null, bool? AllowLegacyEd25519 = null,
    int? AccessTokenMinutes = null, int? RefreshTokenDays = null,
    int? DesktopEscalationSeconds = null, int? DesktopEscalationDefaultSeconds = null,
    int? OfflineFallbackSeconds = null, int? AppOfflineFeishuFallbackSeconds = null)
{
    internal MobilePolicy ApplyTo(MobilePolicy current) => current with
    {
        Enabled = Enabled ?? current.Enabled,
        QrLoginEnabled = QrLoginEnabled ?? current.QrLoginEnabled,
        Server = (DefaultServerUrl ?? Server ?? current.Server).Trim(),
        AllowLegacyEd25519 = AllowLegacyEd25519 ?? current.AllowLegacyEd25519,
        AccessTokenMinutes = AccessTokenMinutes ?? current.AccessTokenMinutes,
        RefreshTokenDays = RefreshTokenDays ?? current.RefreshTokenDays,
        DesktopEscalationSeconds = DesktopEscalationDefaultSeconds ?? DesktopEscalationSeconds ?? current.DesktopEscalationSeconds,
        OfflineFallbackSeconds = AppOfflineFeishuFallbackSeconds ?? OfflineFallbackSeconds ?? current.OfflineFallbackSeconds,
    };
}

internal static class DeviceProof
{
    internal static string RandomToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal static string Hash(string value) => Convert.ToHexString(SmCryptoService.Sm3Hash(Encoding.UTF8.GetBytes(value)));
    internal static bool Fresh(string timestamp) =>
        DateTimeOffset.TryParseExact(timestamp, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var instant) &&
        (DateTimeOffset.UtcNow - instant).Duration() <= TimeSpan.FromMinutes(5);

    internal static string? Verify(string publicKeyBase64, string text, string signature)
    {
        if (publicKeyBase64 is not { Length: <= 96 } || signature is not { Length: <= 120 }) return null;
        try
        {
            var key = Convert.FromBase64String(publicKeyBase64);
            if (key is not ({ Length: 65 } and [4, ..]) and not ({ Length: 33 } and [2 or 3, ..])) return null;
            var hex = Convert.ToHexString(key);
            if (!SmCryptoService.Sm2Verify(Encoding.UTF8.GetBytes(text), Convert.FromBase64String(signature), hex, format: null))
                return null;
            var digest = SmCryptoService.Sm3Hash(SmCryptoService.ParseSm2PublicKey(hex));
            return BitConverter.ToString(digest, 0, 8).Replace('-', ':');
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Malformed base64, EC point or ASN.1 from an untrusted client.
            return null;
        }
    }
}

public sealed record VerifiedDevice(string DeviceId, string PublicKey, string UserId);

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
