using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Mobile;
using static PuddingPlatform.Services.Mobile.DeviceProof;

namespace PuddingPlatform.Controllers.Api;

[Authorize, ApiController, Route("api/mobile")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MobileAuthController(PlatformDbContext db, IConfiguration config, Sm2JwtSigner signer,
    MobileConnections connections) : ControllerBase
{
    public sealed record EnrollmentStart(string? WorkspaceId = null);
    public sealed record DeviceLoginUpdate(bool? Enabled);
    public sealed record EnrollmentClaim(string Platform, string DeviceName, string AppVersion, string KeyAlgorithm,
        string DevicePublicKeyBase64, string SignatureBase64);
    public sealed record DeviceSignatureBody(string DeviceId, string TimestampUtc, string? SignatureBase64 = null, string? RefreshToken = null, string KeyAlgorithm = "sm2");
    private sealed record EnrollmentRow(string UserId, string Challenge, string Status, DateTimeOffset ExpiresAtUtc,
        string? DeviceName, string? Platform, string? AppVersion, string? Fingerprint, string? VerificationCode,
        string? DeviceId, string? PollHash);
    private sealed record PairedDevice(string UserId, string PublicKey, string DeviceName);
    private sealed record RefreshRotation(string FamilyId, DateTimeOffset? Used, DateTimeOffset? Revoked, DateTimeOffset Expires);
    private sealed record QrLoginRow(string Challenge, string Status, DateTimeOffset Expires, string? DeviceId, string PollHash,
        string? ClientIp, string? UserAgent, DateTimeOffset Created);
    private string Actor => ChatOwner.Authenticated(User) ?? throw new UnauthorizedAccessException();
    private static string Id() => Guid.NewGuid().ToString("N");
    private static string Role(AppUserEntity user) => user.UserType == UserType.Admin ? "admin" : "user";
    private static bool MatchesPollHash(string? expected, string token) =>
        expected is not null && !string.IsNullOrWhiteSpace(token) &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(Hash(token)));

    private Task<EnrollmentRow?> FindAsync(string id, CancellationToken ct) =>
        db.Database.SqlQuery<EnrollmentRow>($"""
            SELECT user_id UserId, challenge Challenge, status Status, expires_at_utc ExpiresAtUtc,
              device_name DeviceName, platform Platform, app_version AppVersion, key_fingerprint Fingerprint,
              verification_code VerificationCode, issued_device_id DeviceId, poll_token_hash PollHash
            FROM mobile_device_enrollments WHERE enrollment_id={id}
            """).SingleOrDefaultAsync(ct);

    private Task<PairedDevice?> ActiveAsync(string id, CancellationToken ct) =>
        db.Database.SqlQuery<PairedDevice>($"""
            SELECT user_id UserId,device_public_key_b64 PublicKey,device_name DeviceName FROM mobile_devices
            WHERE device_id={id} AND status='active'
            """).SingleOrDefaultAsync(ct);

    private Task<AppUserEntity?> AccountAsync(string id, CancellationToken ct) =>
        db.AppUsers.AsNoTracking().SingleOrDefaultAsync(u => u.UserId == id && u.IsEnabled, ct);

    // No row means no permission, including for devices paired before this feature.
    // Enabling (or re-enabling) a phone never authorizes an older challenge.
    private IQueryable<PairedDevice> LoginDevices(DateTimeOffset issuedAt, string? deviceId = null) =>
        db.Database.SqlQuery<PairedDevice>($"""
            SELECT d.user_id UserId,d.device_public_key_b64 PublicKey,d.device_name DeviceName
            FROM mobile_qr_login_devices q JOIN mobile_devices d USING(device_id)
            JOIN AppUsers u ON u.UserId=d.user_id
            WHERE q.enabled_at_utc<={issuedAt} AND d.status='active' AND d.key_algorithm='sm2'
              AND u.IsEnabled=1 AND ({deviceId} IS NULL OR d.device_id={deviceId})
            """);

    private ObjectResult LoginDisabled() => StatusCode(StatusCodes.Status403Forbidden, new { code = "qr_login_disabled" });

    [HttpPost("enrollments")]
    public async Task<IActionResult> Enroll([FromBody] EnrollmentStart? body = null, CancellationToken ct = default)
    {
        var policy = await MobilePolicy.ReadAsync(db, ct);
        if (!policy.Enabled || User.HasClaim(c => c.Type == "mobile_device")) return Forbid();
        if (MobilePolicy.HttpsOrigin(policy.Server) is not { } server) return BadRequest(new { code = "invalid_mobile_origin" });
        var enrollmentId = Id();
        var challenge = RandomToken();
        var now = DateTimeOffset.UtcNow;
        var expiresAtUtc = now.AddSeconds(120);
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM mobile_device_enrollments WHERE expires_at_utc<{now.AddHours(-1)};
            INSERT INTO mobile_device_enrollments(enrollment_id,user_id,workspace_id,challenge,status,expires_at_utc,created_at_utc,updated_at_utc)
            VALUES({enrollmentId},{Actor},{body?.WorkspaceId},{challenge},'pending',{expiresAtUtc},{now},{now})
            """, ct);
        return Ok(new { v = 1, kind = "pudding_device_enroll", server, enrollmentId, challenge, keyAlgorithm = "sm2", expiresAtUtc });
    }

    [AllowAnonymous, HttpPost("enrollments/{id}/claim")]
    public async Task<IActionResult> ClaimDevice(string id, EnrollmentClaim body, CancellationToken ct)
    {
        if (body.KeyAlgorithm != "sm2" || body.Platform is not ("android" or "ios" or "macos") ||
            body.DeviceName.Length is 0 or > 128 || body.AppVersion.Length > 64) return BadRequest();
        if (!(await MobilePolicy.ReadAsync(db, ct)).Enabled) return Forbid();
        var row = await FindAsync(id, ct);
        if (row is not { Status: "pending" } || row.ExpiresAtUtc <= DateTimeOffset.UtcNow) return NotFound();
        var keyFingerprint = Verify(body.DevicePublicKeyBase64, $"{id}:{row.Challenge}", body.SignatureBase64);
        if (keyFingerprint == null) return Unauthorized();
        var verificationCode = RandomNumberGenerator.GetInt32(1000000).ToString("D6");
        var pollToken = RandomToken();
        var now = DateTimeOffset.UtcNow;
        var changed = await db.Database.ExecuteSqlAsync($"""
            UPDATE mobile_device_enrollments SET status='claimed',device_name={body.DeviceName},platform={body.Platform},
              app_version={body.AppVersion},device_public_key_b64={body.DevicePublicKeyBase64},key_algorithm='sm2',
              key_fingerprint={keyFingerprint},verification_code={verificationCode},poll_token_hash={Hash(pollToken)},updated_at_utc={now}
            WHERE enrollment_id={id} AND status='pending' AND expires_at_utc>{now}
            """, ct);
        return changed == 1 ? Ok(new { verificationCode, pollToken, keyFingerprint, row.ExpiresAtUtc }) : Conflict();
    }

    [HttpGet("enrollments/{id}/web-status")]
    public async Task<IActionResult> WebStatus(string id, CancellationToken ct)
    {
        var row = await FindAsync(id, ct);
        if (row?.UserId != Actor || User.HasClaim(c => c.Type == "mobile_device")) return NotFound();
        return Ok(new { enrollmentId = id, issuedDeviceId = row.DeviceId, status = row.ExpiresAtUtc <= DateTimeOffset.UtcNow ? "expired" : row.Status,
            row.DeviceName, row.Platform, row.AppVersion, row.VerificationCode, keyFingerprint = row.Fingerprint,
            keyAlgorithm = "sm2", row.ExpiresAtUtc });
    }

    [HttpPost("enrollments/{id}/approve")]
    public Task<IActionResult> Approve(string id, CancellationToken ct) => DecideAsync(id, true, ct);

    [HttpPost("enrollments/{id}/reject")]
    public Task<IActionResult> Reject(string id, CancellationToken ct) => DecideAsync(id, false, ct);

    private async Task<IActionResult> DecideAsync(string id, bool approve, CancellationToken ct)
    {
        if (User.HasClaim(c => c.Type == "mobile_device") || !(await MobilePolicy.ReadAsync(db, ct)).Enabled) return Forbid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var device = approve ? Id() : null;
        var status = approve ? "approved" : "rejected";
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE mobile_device_enrollments SET status={status},issued_device_id={device},updated_at_utc={now}
            WHERE enrollment_id={id} AND user_id={Actor} AND status='claimed' AND expires_at_utc>{now}
            """, ct) != 1) return Conflict();
        if (approve)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO mobile_devices(device_id,user_id,device_name,platform,app_version,key_algorithm,
                    device_public_key_b64,key_fingerprint,status,created_at_utc)
                SELECT issued_device_id,user_id,device_name,platform,app_version,key_algorithm,
                    device_public_key_b64,key_fingerprint,'active',{now}
                FROM mobile_device_enrollments WHERE enrollment_id={id}
                """, ct);
        await tx.CommitAsync(ct);
        return Ok(new { status, deviceId = device });
    }

    [AllowAnonymous, HttpGet("enrollments/{id}/status")]
    public async Task<IActionResult> Status(string id, [FromQuery] string pollToken, CancellationToken ct)
    {
        var policy = await MobilePolicy.ReadAsync(db, ct);
        if (!policy.Enabled) return Forbid();
        var row = await FindAsync(id, ct);
        if (row is null || !MatchesPollHash(row.PollHash, pollToken)) return Unauthorized();
        if (row.ExpiresAtUtc <= DateTimeOffset.UtcNow) return Ok(new { status = "expired" });
        if (row.Status != "approved") return Ok(new { status = row.Status });
        // Redeem inside one SQLite writer transaction. Never persist a bearer or refresh secret.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE mobile_device_enrollments SET poll_token_hash=NULL,issued_payload_json=NULL
            WHERE enrollment_id={id} AND poll_token_hash={row.PollHash} AND expires_at_utc>{DateTimeOffset.UtcNow}
            """, ct) != 1 || await ActiveAsync(row.DeviceId!, ct) == null ||
            await AccountAsync(row.UserId, ct) is not { } user) return Unauthorized();
        var response = await IssueAsync(policy, user, row.DeviceId!, Id(), ct);
        await tx.CommitAsync(ct);
        return response;
    }

    private async Task<IActionResult> IssueAsync(MobilePolicy policy, AppUserEntity account, string deviceId, string family, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var accessTokenExpiresAtUtc = now.AddMinutes(policy.AccessTokenMinutes);
        var refreshToken = RandomToken();
        var role = Role(account);
        var displayName = account.DisplayName ?? account.Username;
        var accessToken = JwtTokenFactory.CreateToken(PuddingJwtSettings.FromConfiguration(config), signer,
            account.UserId, displayName, account.Email, role, account.TokenVersion, deviceId, family, accessTokenExpiresAtUtc.UtcDateTime);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO mobile_refresh_tokens(token_id,device_id,user_id,family_id,token_hash,created_at_utc,expires_at_utc)
            VALUES({Id()},{deviceId},{account.UserId},{family},{Hash(refreshToken)},{now},{now.AddDays(policy.RefreshTokenDays)})
            """, ct);
        return Ok(new { status = "approved", deviceId, keyAlgorithm = "sm2", accessToken, accessTokenExpiresAtUtc, refreshToken,
            user = new { account.UserId, name = account.Username, displayName, role } });
    }

    [AllowAnonymous, HttpPost("auth/refresh")]
    public async Task<IActionResult> Refresh(DeviceSignatureBody body, CancellationToken ct)
    {
        var policy = await MobilePolicy.ReadAsync(db, ct);
        if (!policy.Enabled || string.IsNullOrWhiteSpace(body.RefreshToken) || body.KeyAlgorithm != "sm2" || !Fresh(body.TimestampUtc)) return Unauthorized();
        var id = body.DeviceId;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var device = await ActiveAsync(id, ct);
        if (device == null || string.IsNullOrWhiteSpace(body.SignatureBase64) ||
            Verify(device.PublicKey, $"{id}:{body.TimestampUtc}", body.SignatureBase64) == null)
            return Unauthorized();
        var hash = Hash(body.RefreshToken);
        var row = await db.Database.SqlQuery<RefreshRotation>($"""
            SELECT family_id FamilyId, used_at_utc Used, revoked_at_utc Revoked, expires_at_utc Expires
            FROM mobile_refresh_tokens WHERE device_id={id} AND token_hash={hash}
            """).SingleOrDefaultAsync(ct);
        var now = DateTimeOffset.UtcNow;
        if (row == null || row.Revoked != null) return Unauthorized();
        if (row.Used != null)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE mobile_refresh_tokens SET revoked_at_utc={now} WHERE family_id={row.FamilyId}", ct);
            await tx.CommitAsync(ct);
            connections.Disconnect(id);
            return Unauthorized();
        }
        if (row.Expires <= now || await AccountAsync(device.UserId, ct) is not { } user) return Unauthorized();
        await db.Database.ExecuteSqlAsync($"UPDATE mobile_refresh_tokens SET used_at_utc={now} WHERE token_hash={hash}", ct);
        var response = await IssueAsync(policy, user, id, row.FamilyId, ct);
        await tx.CommitAsync(ct);
        return response;
    }

    private sealed record MobileDeviceRow(string DeviceId, string UserId, string DeviceName, string Platform,
        string AppVersion, string KeyAlgorithm, string KeyFingerprint, string Status, DateTimeOffset CreatedAtUtc,
        DateTimeOffset? LastSeenAtUtc, string? LastIp, DateTimeOffset? RevokedAtUtc, bool QrLoginEnabled);

    [HttpGet("/api/me/devices")]
    public Task<IActionResult> Devices(CancellationToken ct) => ListAsync(Actor, ct);

    [Authorize(Roles = "admin"), HttpGet("/api/admin/mobile-devices")]
    public Task<IActionResult> AllDevices(CancellationToken ct) => ListAsync(null, ct);

    private async Task<IActionResult> ListAsync(string? owner, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<MobileDeviceRow>($"""
            SELECT device_id DeviceId,user_id UserId,device_name DeviceName,platform Platform,app_version AppVersion,
                key_algorithm KeyAlgorithm,key_fingerprint KeyFingerprint,status Status,created_at_utc CreatedAtUtc,
                last_seen_at_utc LastSeenAtUtc,last_ip LastIp,revoked_at_utc RevokedAtUtc,
                EXISTS(SELECT 1 FROM mobile_qr_login_devices q WHERE q.device_id=mobile_devices.device_id) QrLoginEnabled
            FROM mobile_devices
            WHERE {owner} IS NULL OR user_id={owner} ORDER BY created_at_utc DESC
            """).ToListAsync(ct);
        var userIds = rows.Select(r => r.UserId).Distinct().ToList();
        var users = userIds.Count == 0
            ? new Dictionary<string, (string Username, string? DisplayName)>()
            : await db.AppUsers.AsNoTracking().Where(u => userIds.Contains(u.UserId))
                .ToDictionaryAsync(u => u.UserId, u => (u.Username, u.DisplayName), ct);
        return Ok(rows.Select(d =>
        {
            users.TryGetValue(d.UserId, out var u);
            return new
            {
                d.DeviceId, d.UserId, userName = u.Username, userDisplayName = u.DisplayName,
                d.DeviceName, d.Platform, d.AppVersion, d.KeyAlgorithm, d.QrLoginEnabled,
                d.KeyFingerprint, d.Status, d.CreatedAtUtc, d.LastSeenAtUtc, d.LastIp, d.RevokedAtUtc,
                online = d.Status == "active" && (connections.Online(d.DeviceId) || d.LastSeenAtUtc > DateTimeOffset.UtcNow.AddSeconds(-30))
            };
        }));
    }

    [HttpPut("/api/me/devices/{deviceId}/qr-login")]
    public async Task<IActionResult> SetDeviceLogin(string deviceId, DeviceLoginUpdate update, CancellationToken ct)
    {
        if (User.HasClaim(c => c.Type == "mobile_device")) return Forbid();
        if (update.Enabled is not bool enabled) return BadRequest();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var device = await ActiveAsync(deviceId, ct);
        if (device == null || device.UserId != Actor || await AccountAsync(Actor, ct) == null) return NotFound();
        if (enabled)
        {
            var policy = await MobilePolicy.ReadAsync(db, ct);
            if (!policy.Enabled || !policy.QrLoginEnabled) return LoginDisabled();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO mobile_qr_login_devices(device_id,enabled_at_utc)
                SELECT device_id,{DateTimeOffset.UtcNow} FROM mobile_devices
                WHERE device_id={deviceId} AND key_algorithm='sm2'
                ON CONFLICT(device_id) DO NOTHING
                """, ct);
            if (!await LoginDevices(DateTimeOffset.UtcNow, deviceId).AnyAsync(ct)) return Forbid();
        }
        else await DisableDeviceLoginAsync(deviceId, ct);
        await tx.CommitAsync(ct);
        return Ok(new { deviceId, qrLoginEnabled = enabled });
    }

    private Task DisableDeviceLoginAsync(string id, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            DELETE FROM mobile_qr_login_devices WHERE device_id={id};
            UPDATE mobile_qr_logins SET status='expired' WHERE confirmed_device_id={id} AND status='confirmed'
            """, ct);

    [HttpDelete("/api/me/devices/{deviceId}")]
    public Task<IActionResult> Revoke(string deviceId, CancellationToken ct) => RevokeAsync(deviceId, Actor, ct);

    [Authorize(Roles = "admin"), HttpDelete("/api/admin/mobile-devices/{deviceId}")]
    public Task<IActionResult> ForceRevoke(string deviceId, CancellationToken ct) => RevokeAsync(deviceId, null, ct);

    private async Task<IActionResult> RevokeAsync(string id, string? owner, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE mobile_devices SET status='revoked',revoked_at_utc={now},revoked_by={Actor}
            WHERE device_id={id} AND ({owner} IS NULL OR user_id={owner}) AND status='active'
            """, ct) != 1) return NotFound();
        await db.Database.ExecuteSqlAsync($"UPDATE mobile_refresh_tokens SET revoked_at_utc={now} WHERE device_id={id}", ct);
        await DisableDeviceLoginAsync(id, ct);
        await tx.CommitAsync(ct);
        connections.Disconnect(id);
        return NoContent();
    }

    [Authorize(Roles = "admin"), HttpGet("/api/admin/mobile-policy")]
    public Task<MobilePolicy> Policy(CancellationToken ct) => MobilePolicy.ReadAsync(db, ct);

    [Authorize(Roles = "admin"), HttpPut("/api/admin/mobile-policy")]
    public async Task<IActionResult> SetPolicy(MobilePolicyUpdate update, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var policy = update.ApplyTo(await MobilePolicy.ReadAsync(db, ct));
        if (MobilePolicy.HttpsOrigin(policy.Server) is not { } origin ||
            policy.AccessTokenMinutes is < 1 or > 1440 || policy.RefreshTokenDays is < 1 or > 365 ||
            policy.OfflineFallbackSeconds is < 1 or > 3600 || policy.DesktopEscalationSeconds is < 0 or > 3600)
            return BadRequest();
        policy = policy with { Server = origin };
        await db.Database.ExecuteSqlAsync($"INSERT OR REPLACE INTO mobile_policy VALUES(1,{JsonSerializer.Serialize(policy)})", ct);
        if (!policy.Enabled || !policy.QrLoginEnabled)
            await db.Database.ExecuteSqlRawAsync("UPDATE mobile_qr_logins SET status='expired' WHERE status IN ('pending','confirmed')", ct);
        await tx.CommitAsync(ct);
        if (!policy.Enabled) connections.Disconnect(null);
        return Ok(policy);
    }

    internal const int MaxPendingPerIp = 5;
    internal const int MaxPendingGlobal = 256;

    [AllowAnonymous, HttpPost("/api/auth/qr-login")]
    public async Task<IActionResult> StartLogin(CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var policy = await MobilePolicy.ReadAsync(db, ct);
        var now = DateTimeOffset.UtcNow;
        if (!policy.Enabled || !policy.QrLoginEnabled || !await LoginDevices(now).AnyAsync(ct))
            return LoginDisabled();
        if (MobilePolicy.HttpsOrigin(policy.Server) is not { } server) return BadRequest(new { code = "invalid_mobile_origin" });
        var loginId = Id();
        var challenge = RandomToken();
        var secret = RandomToken();
        var expiresAtUtc = now.AddSeconds(90);
        var clientIp = LoginBruteForceGuard.ResolveClientIp(HttpContext, config["Auth:TrustedProxy"]);
        var userAgent = Request.Headers.UserAgent.ToString();
        if (string.IsNullOrWhiteSpace(userAgent)) userAgent = "Web Browser";
        if (userAgent.Length > 512) userAgent = userAgent[..512];
        // Count and reserve the slot in one SQLite write, even across concurrent requests.
        var inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO mobile_qr_logins(login_id,challenge,status,client_ip,user_agent,poll_token_hash,expires_at_utc,created_at_utc)
            SELECT {loginId},{challenge},'pending',{clientIp},{userAgent},{Hash(secret)},{expiresAtUtc},{now}
            WHERE EXISTS (
                SELECT COUNT(*) FROM mobile_qr_logins
                WHERE status='pending' AND expires_at_utc>{now}
                HAVING COUNT(*) < {MaxPendingGlobal} AND COUNT(*) FILTER (WHERE client_ip={clientIp}) < {MaxPendingPerIp}
            )
            """, ct);
        if (inserted == 0)
        {
            Response.Headers.RetryAfter = "90";
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }
        await tx.CommitAsync(ct);
        Response.Cookies.Append("qr-" + loginId, secret, new CookieOptions { HttpOnly = true, Secure = Request.IsHttps || Request.Headers["X-Forwarded-Proto"] == "https",
            SameSite = SameSiteMode.Strict, Expires = expiresAtUtc, Path = "/api/auth/qr-login/" + loginId });
        return Ok(new { v = 1, kind = "pudding_web_login", server, keyAlgorithm = "sm2", loginId, challenge, expiresAtUtc });
    }

    private Task<QrLoginRow?> LoginAsync(string loginId, CancellationToken ct) => db.Database.SqlQuery<QrLoginRow>($"""
        SELECT challenge Challenge,status Status,expires_at_utc Expires,confirmed_device_id DeviceId,poll_token_hash PollHash,
            client_ip ClientIp,user_agent UserAgent,created_at_utc Created
        FROM mobile_qr_logins WHERE login_id={loginId}
        """).SingleOrDefaultAsync(ct);

    [AllowAnonymous, HttpPost("/api/auth/qr-login/{loginId}/confirm")]
    public Task<IActionResult> ConfirmLogin(string loginId, DeviceSignatureBody body, CancellationToken ct) =>
        ResolveAsync(loginId, body, "confirmed", ct);

    [AllowAnonymous, HttpPost("/api/auth/qr-login/{loginId}/reject")]
    public Task<IActionResult> RejectLogin(string loginId, DeviceSignatureBody body, CancellationToken ct) =>
        ResolveAsync(loginId, body, "rejected", ct);

    private async Task<IActionResult> ResolveAsync(string id, DeviceSignatureBody body, string status, CancellationToken ct)
    {
        if (body.KeyAlgorithm != "sm2" || !Fresh(body.TimestampUtc)) return Unauthorized();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var policy = await MobilePolicy.ReadAsync(db, ct);
        if (!policy.Enabled || !policy.QrLoginEnabled) return LoginDisabled();
        var login = await LoginAsync(id, ct);
        if (login == null) return Unauthorized();
        if (login.Status != "pending" || login.Expires <= DateTimeOffset.UtcNow) return Conflict();
        if (string.IsNullOrWhiteSpace(body.DeviceId)) return Unauthorized();
        var device = await LoginDevices(login.Created, body.DeviceId).SingleOrDefaultAsync(ct);
        if (device == null) return LoginDisabled();
        if (HttpContext.Items[typeof(VerifiedDevice)] is VerifiedDevice caller && caller.DeviceId != body.DeviceId)
            return Unauthorized();
        var bodySigned = !string.IsNullOrWhiteSpace(body.SignatureBase64) &&
            Verify(device.PublicKey, $"qr_login:{id}:{login.Challenge}:{body.DeviceId}:{body.TimestampUtc}", body.SignatureBase64) != null;
        // Confirming a Web login always requires explicit SM2 body signature; rejecting may rely on the signed VerifiedDevice header.
        var headerVerifiedReject = status == "rejected" &&
            HttpContext.Items[typeof(VerifiedDevice)] is VerifiedDevice verified &&
            verified.DeviceId == body.DeviceId;
        if (status == "confirmed" ? !bodySigned : !headerVerifiedReject) return Unauthorized();
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE mobile_qr_logins SET status={status},confirmed_device_id={body.DeviceId},confirmed_user_id={device.UserId}
            WHERE login_id={id} AND status='pending' AND expires_at_utc>{DateTimeOffset.UtcNow}
            """, ct) != 1) return Conflict();
        await tx.CommitAsync(ct);
        return Ok(new { status });
    }

    [AllowAnonymous, HttpGet("/api/auth/qr-login/{loginId}/status")]
    public async Task<IActionResult> LoginStatus(string loginId, CancellationToken ct)
    {
        var policy = await MobilePolicy.ReadAsync(db, ct);
        if (!policy.Enabled || !policy.QrLoginEnabled) return LoginDisabled();
        var row = await LoginAsync(loginId, ct);
        if (row == null) return NotFound();
        if (row.Expires <= DateTimeOffset.UtcNow) return Ok(new { loginId, status = "expired", expiresAtUtc = row.Expires });
        // Bound mobile device inspects the pending QR login metadata before biometric confirm/reject; never consume or issue a Web JWT here.
        if (HttpContext.Items[typeof(VerifiedDevice)] is VerifiedDevice viewer)
        {
            if (!await LoginDevices(row.Created, viewer.DeviceId).AnyAsync(ct)) return LoginDisabled();
            var ip = string.IsNullOrWhiteSpace(row.ClientIp) ? "unknown" : row.ClientIp;
            var ua = string.IsNullOrWhiteSpace(row.UserAgent) ? "Web Browser" : row.UserAgent;
            return Ok(new
            {
                loginId, status = row.Status, challenge = row.Challenge,
                clientIp = ip, userAgent = ua, browserSummary = ua, expiresAtUtc = row.Expires
            });
        }
        if (Request.Cookies["qr-" + loginId] is not { } secret || !MatchesPollHash(row.PollHash, secret)) return Unauthorized();
        if (row.Status == "pending" && !await LoginDevices(row.Created).AnyAsync(ct)) return LoginDisabled();
        if (row.Status != "confirmed") return Ok(new { loginId, status = row.Status, expiresAtUtc = row.Expires });
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (row.DeviceId == null || await LoginDevices(row.Created, row.DeviceId).SingleOrDefaultAsync(ct) is not { } device ||
            await AccountAsync(device.UserId, ct) is not { } user) return Unauthorized();
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE mobile_qr_logins SET status='consumed' WHERE login_id={loginId} AND status='confirmed'
                AND expires_at_utc>{DateTimeOffset.UtcNow}
            """, ct) != 1) return Conflict();
        var currentAuthority = Role(user);
        var token = JwtTokenFactory.CreateToken(config, signer, user.UserId, user.DisplayName ?? user.Username, user.Email, currentAuthority, user.TokenVersion);
        await tx.CommitAsync(ct);
        HttpContext.Session.SetString("username", user.UserId);
        HttpContext.Session.SetString("authority", currentAuthority);
        HttpContext.Session.SetString(JwtTokenFactory.VersionClaim, user.TokenVersion);
        return Ok(new { loginId, status = "confirmed", token, currentAuthority, deviceName = device.DeviceName, expiresAtUtc = row.Expires });
    }
}
