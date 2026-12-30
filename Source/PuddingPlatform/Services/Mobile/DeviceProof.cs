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
