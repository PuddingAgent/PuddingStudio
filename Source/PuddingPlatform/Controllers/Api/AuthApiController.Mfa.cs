using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingAuthentication;
using PuddingCode.Platform;
using PuddingPlatform.Services;
using PuddingPlatform.Utils;
using System.Security.Claims;

namespace PuddingPlatform.Controllers.Api;

public partial class AuthApiController
{
    private static MfaAccount IdentityOf(AppUserRow u) => new(u.UserId, u.Id, u.CreatedAt.UtcTicks);
    private static string FactorKey(AppUserRow u) => $"mfa:{u.Id}";

    private IActionResult? ResolveLoginClient(out string ip)
    {
        if (LoginBruteForceGuard.TryResolveClientIp(HttpContext, config["Auth:TrustedProxy"], out ip))
            return null;
        return StatusCode(StatusCodes.Status503ServiceUnavailable, new
        {
            status = "error", message = "无法确认登录来源，请联系管理员检查反向代理配置后重试。"
        });
    }

    private async Task<AppUserRow?> CurrentAccount(CancellationToken ct)
    {
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(id)) return null;
        var user = await appUserRepo.FindByIdAsync(id, ct);
        return user is { IsEnabled: true } ? user : null;
    }

    private IActionResult Blocked(LoginBruteForceGuard.GuardDecision limit)
    {
        Response.Headers.RetryAfter = limit.RetryAfterSeconds.ToString();
        return StatusCode(429, new
        {
            status = "error", retryAfterSeconds = limit.RetryAfterSeconds,
            message = $"尝试次数过多，请 {limit.RetryAfterSeconds} 秒后重试。"
        });
    }

    private IActionResult Failed(string ip, string key, string message)
    {
        var result = guard.RecordFailure(ip, key);
        return result.IsBlocked ? Blocked(result) : BadRequest(new { status = "error", message });
    }

    private IActionResult? CheckPassword(AppUserRow user, string password, out string ip)
    {
        if (ResolveLoginClient(out ip) is { } error) return error;
        var check = guard.Check(ip, user.UserId);
        if (check.IsBlocked) return Blocked(check);
        if (string.IsNullOrEmpty(user.PasswordHash) || !PasswordHasher.Verify(password, user.PasswordHash))
            return Failed(ip, user.UserId, "当前密码不正确，请重新输入。");
        guard.RecordSuccess(ip, user.UserId);
        return null;
    }

    [AllowAnonymous, HttpPost("login/mfa/verify")]
    public async Task<IActionResult> VerifyMfa(MfaLoginRequest request,
        [FromServices] ILogger<AuthApiController> logger, CancellationToken ct)
    {
        if (ResolveLoginClient(out var ip) is { } error) return error;
        var challenge = challenges.Peek(request.ChallengeId, ip);
        const string expired = "验证已失效，请返回重新登录。";
        if (challenge == null) return Failed(ip, "expired-mfa", expired);
        var user = await appUserRepo.FindByIdAsync(challenge.Account.UserId, ct);
        if (user is not { IsEnabled: true } || IdentityOf(user) != challenge.Account ||
            user.PasswordHash != challenge.PasswordHash)
            return Failed(ip, "expired-mfa", expired);

        var key = FactorKey(user);
        lock (challenge)
        {
            var limit = guard.Check(ip, key);
            if (limit.IsBlocked) return Blocked(limit);
            if (challenges.Peek(request.ChallengeId, ip) == null)
                return BadRequest(new { status = "error", message = expired });
            if (!mfa.Verify(challenge.Account, request.Code, request.UseRecoveryCode))
                return Failed(ip, key, "验证码无效或已使用，请输入新验证码或改用恢复码。");
            if (challenges.Take(request.ChallengeId, ip) == null)
                return BadRequest(new { status = "error", message = expired });
            guard.RecordSuccess(ip, key);
        }
        return SignedIn(user, logger);
    }

    [Authorize, HttpGet("account/security")]
    public async Task<IActionResult> Security(CancellationToken ct)
    {
        var user = await CurrentAccount(ct);
        return user == null ? Unauthorized() : Ok(mfa.Describe(IdentityOf(user)));
    }

    [Authorize, HttpPost("account/mfa/totp/setup")]
    public async Task<IActionResult> SetupTotp(CurrentPasswordRequest request, CancellationToken ct)
    {
        var user = await CurrentAccount(ct);
        if (user == null) return Unauthorized();
        if (CheckPassword(user, request.CurrentPassword, out _) is { } denied) return denied;
        var setup = mfa.Begin(IdentityOf(user));
        return setup == null ? Conflict(new { message = "两步验证已开启，请刷新安全设置。" }) : Ok(setup);
    }

    [Authorize, HttpPost("account/mfa/totp/confirm")]
    public async Task<IActionResult> ConfirmTotp(ConfirmTotpRequest request, CancellationToken ct)
    {
        var user = await CurrentAccount(ct);
        if (user == null) return Unauthorized();
        if (ResolveLoginClient(out var ip) is { } error) return error;
        var key = FactorKey(user);
        var check = guard.Check(ip, key);
        if (check.IsBlocked) return Blocked(check);
        var recoveryCodes = mfa.Confirm(IdentityOf(user), request.Code);
        if (recoveryCodes == null) return Failed(ip, key, "验证码无效或二维码已过期，请重试或重新扫码。");
        await appUserRepo.RevokeTokensAsync(user.UserId, user.TokenVersion, ct);
        guard.RecordSuccess(ip, key);
        return Ok(new { recoveryCodes });
    }

    [Authorize, HttpPost("account/mfa/totp/disable")]
    public async Task<IActionResult> DisableTotp(DisableTotpRequest request, CancellationToken ct)
    {
        var user = await CurrentAccount(ct);
        if (user == null) return Unauthorized();
        if (CheckPassword(user, request.CurrentPassword, out var ip) is { } denied) return denied;
        var key = FactorKey(user);
        var check = guard.Check(ip, key);
        if (check.IsBlocked) return Blocked(check);
        if (!mfa.Verify(IdentityOf(user), request.Code, request.UseRecoveryCode, disable: true))
            return Failed(ip, key, "验证码无效或已使用，请重试。");
        await appUserRepo.RevokeTokensAsync(user.UserId, user.TokenVersion, ct);
        guard.RecordSuccess(ip, key);
        return Ok(new { status = "ok" });
    }
}

public sealed record MfaLoginRequest(string ChallengeId, string Code, bool UseRecoveryCode = false);
public sealed record CurrentPasswordRequest(string CurrentPassword);
public sealed record ConfirmTotpRequest(string Code);
public sealed record DisableTotpRequest(string CurrentPassword, string Code, bool UseRecoveryCode = false);
