using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingAuthentication;
using System.Security.Claims;
using System.Text.RegularExpressions;
using PuddingCode.Platform;
using PuddingPlatform.Services;
using PuddingPlatform.Utils;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// Admin SPA 认证 API。登录时对照数据库验证凭证，成功后签发 JWT 令牌。
/// 前端将 Token 存入 localStorage，后续请求带 Authorization: Bearer &lt;token&gt;。
/// </summary>
[ApiController]
[Route("api")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public partial class AuthApiController(
    IConfiguration config, IAppUserRepository appUserRepo, Sm2JwtSigner sm2JwtSigner,
    UserMfaStore mfa, MfaChallengeStore<PasswordChallenge> challenges,
    LoginBruteForceGuard guard) : ControllerBase
{

    [GeneratedRegex(@"^(?=.*[a-z])(?=.*[A-Z])(?=.*\d).{8,}$")]
    private static partial Regex PasswordStrengthRegex();

    /// <summary>POST /api/login/account</summary>
    [AllowAnonymous]
    [HttpPost("login/account")]
    public async Task<IActionResult> Login(
        [FromBody] LoginRequest request,
        [FromServices] ILogger<AuthApiController> logger,
        CancellationToken ct)
    {
        if (ResolveLoginClient(out var ip) is { } error) return error;
        var limit = guard.Check(ip, request.Username);
        if (limit.IsBlocked) return Blocked(limit);
        var user = await appUserRepo.FindByUserIdOrEmailAsync(request.Username, ct);
        if (user is not { IsEnabled: true, PasswordHash.Length: > 0 } ||
            !PasswordHasher.Verify(request.Password, user.PasswordHash))
        {
            var failure = guard.RecordFailure(ip, request.Username);
            logger.LogInformation("[Auth:Login] Authentication failed locked={Locked}", failure.IsBlocked);
            return failure.IsBlocked ? Blocked(failure) :
                Ok(new { status = "error", type = "account", currentAuthority = "guest" });
        }

        guard.RecordSuccess(ip, request.Username);
        var account = IdentityOf(user);
        if (mfa.Describe(account).TotpEnabled)
        {
            var check = guard.Check(ip, FactorKey(user));
            if (check.IsBlocked) return Blocked(check);
            var id = challenges.Issue(ip, new(account, user.PasswordHash));
            return Ok(new
            {
                status = "mfa_required", challengeId = id,
                methods = new[] { "totp", "recovery_code" },
                expiresInSeconds = MfaChallengeStore<PasswordChallenge>.LifetimeSeconds
            });
        }
        return SignedIn(user, logger);
    }

    private IActionResult SignedIn(AppUserRow user, ILogger<AuthApiController> logger)
    {
        var authority = user.UserType == "admin" ? "admin" : "user";
        // 签发统一走 JwtTokenFactory：密钥与有效期只来自配置（security.json 的 jwt 段）。
        var token = JwtTokenFactory.CreateToken(
            config,
            sm2JwtSigner,
            user.UserId,
            user.DisplayName ?? user.Username ?? user.UserId,
            user.Email ?? "",
            authority,
            user.TokenVersion);

        logger.LogInformation(
            "[Auth:Login] Authentication succeeded authority={Authority}",
            authority);

        // 同时写入 Session，兼容 SSR 页面
        HttpContext.Session.SetString("username", user.UserId);
        HttpContext.Session.SetString("authority", authority);
        HttpContext.Session.SetString(JwtTokenFactory.VersionClaim, user.TokenVersion);

        return Ok(new { status = "ok", type = "account", currentAuthority = authority, token });
    }

    /// <summary>GET /api/currentUser — 优先读 JWT Claim，兼容 Session；头像读取数据库中的最新值</summary>
    [AllowAnonymous]
    [HttpGet("currentUser")]
    public async Task<IActionResult> CurrentUser(CancellationToken ct)
    {
        if (Request.Headers.ContainsKey("Authorization") && User.Identity?.IsAuthenticated != true)
            return Unauthorized();
        var userId    = User.FindFirstValue(ClaimTypes.NameIdentifier)
                       ?? HttpContext.Session.GetString("username");
        var name      = User.FindFirstValue(ClaimTypes.Name);
        var email     = User.FindFirstValue(ClaimTypes.Email);
        var authority = User.FindFirstValue(ClaimTypes.Role)
                       ?? HttpContext.Session.GetString("authority");

        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new
            {
                data        = new { isLogin = false },
                errorCode   = "401",
                errorMessage = "请先登录！",
                success     = true,
            });
        }

        var user = await appUserRepo.FindByIdAsync(userId, ct);
        var version = User.FindFirstValue(JwtTokenFactory.VersionClaim)
                      ?? HttpContext.Session.GetString(JwtTokenFactory.VersionClaim);
        if (user is not { IsEnabled: true } || string.IsNullOrEmpty(version) || user.TokenVersion != version)
            return Unauthorized();
        var avatar = user.Avatar;

        return Ok(new
        {
            success = true,
            data    = new
            {
                name      = name ?? userId,
                avatar    = string.IsNullOrEmpty(avatar) ? "/admin/assets/images/me.png" : avatar,
                userid    = userId,
                access    = authority ?? "user",
                email     = email ?? $"{userId}@pudding.local",
                signature = "Pudding Platform 管理控制台",
                title     = authority == "admin" ? "系统管理员" : "普通用户",
                group     = "Pudding Team",
                unreadCount = 0,
            },
        });
    }

    /// <summary>POST /api/login/outLogin</summary>
    [AllowAnonymous]
    [HttpPost("login/outLogin")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var version = User.FindFirstValue(JwtTokenFactory.VersionClaim);
        if (!string.IsNullOrEmpty(userId) && !string.IsNullOrEmpty(version))
            await appUserRepo.RevokeTokensAsync(userId, version, ct);
        HttpContext.Session.Clear();
        return Ok(new { data = "ok" });
    }

    /// <summary>POST /api/account/change-password — 当前登录用户自助修改密码</summary>
    [Authorize]
    [HttpPost("account/change-password")]
    public async Task<IActionResult> ChangeOwnPassword(
        [FromBody] SelfChangePasswordRequest request,
        [FromServices] ILogger<AuthApiController> logger,
        CancellationToken ct)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)
                     ?? HttpContext.Session.GetString("username");
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { status = "error", message = "请先登录。" });

        if (string.IsNullOrEmpty(request.CurrentPassword) || string.IsNullOrEmpty(request.NewPassword))
            return BadRequest(new { status = "error", message = "当前密码与新密码均不能为空。" });

        if (!PasswordStrengthRegex().IsMatch(request.NewPassword))
            return BadRequest(new { status = "error", message = "新密码必须至少 8 位，且包含大写字母、小写字母和数字。" });

        var user = await appUserRepo.FindByIdAsync(userId, ct);
        if (user is null || !user.IsEnabled)
            return Unauthorized(new { status = "error", message = "用户不存在或已停用。" });

        if (CheckPassword(user, request.CurrentPassword, out _) is { } denied) return denied;

        var updated = new AppUserRow
        {
            Id = user.Id,
            UserId = user.UserId,
            Username = user.Username,
            Email = user.Email,
            PasswordHash = PasswordHasher.Hash(request.NewPassword),
            UserType = user.UserType,
            DisplayName = user.DisplayName,
            Avatar = user.Avatar,
            IsEnabled = user.IsEnabled,
            CreatedAt = user.CreatedAt,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        await appUserRepo.UpdateAsync(updated, ct);
        logger.LogInformation("[Auth:ChangePassword] Password updated user={UserId}", userId);
        return Ok(new { status = "ok", message = "密码修改成功。" });
    }

}

public sealed record LoginRequest(string Username, string Password, string? Type = "account");
public sealed record SelfChangePasswordRequest(string CurrentPassword, string NewPassword);
