using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingAuthentication;
using System.Text.Json;

namespace PuddingPlatform.Controllers.Api;

public partial class AuthApiController
{
    private const string PasskeyLimit = "passkey-login";
    private string LocalOrigin => $"{Request.Scheme}://{Request.Host}";

    [Authorize, HttpPost("account/passkeys/register/options")]
    public async Task<IActionResult> RegisterPasskeyOptions(RegisterPasskeyRequest request,
        [FromServices] PasskeyService passkeys, CancellationToken ct)
    {
        var user = await CurrentAccount(ct);
        if (user == null) return Unauthorized();
        if (CheckPassword(user, request.CurrentPassword, out var ip) is { } denied) return denied;
        var options = passkeys.StartRegistration(ip, Request.Headers.Origin.ToString(), LocalOrigin,
            IdentityOf(user), user.PasswordHash!, user.DisplayName ?? user.UserId, request.DisplayName);
        return options == null ? BadRequest(new
        {
            message = "无法添加通行密钥。请从已配置的安全网址打开，或在本机使用 localhost。最多可添加 20 把密钥。"
        }) : Ok(options);
    }

    [Authorize, HttpPost("account/passkeys/register/verify"), RequestSizeLimit(131072)]
    public async Task<IActionResult> RegisterPasskey(PasskeyResponse request,
        [FromServices] PasskeyService passkeys, CancellationToken ct)
    {
        var user = await CurrentAccount(ct);
        if (user?.PasswordHash == null) return Unauthorized();
        if (ResolveLoginClient(out var ip) is { } error) return error;
        var valid = await passkeys.FinishRegistrationAsync(ip, request.ChallengeId,
            IdentityOf(user), user.PasswordHash, request.Credential, ct);
        return valid ? Ok(new { status = "ok" }) :
            BadRequest(new { message = "未能验证这把通行密钥，请重新添加或更换设备。" });
    }

    [Authorize, HttpDelete("account/passkeys/{credentialId}")]
    public async Task<IActionResult> DeletePasskey(string credentialId,
        [FromBody] CurrentPasswordRequest request, CancellationToken ct)
    {
        var user = await CurrentAccount(ct);
        if (user == null) return Unauthorized();
        if (CheckPassword(user, request.CurrentPassword, out _) is { } denied) return denied;
        return mfa.RemovePasskey(IdentityOf(user), credentialId) ? Ok(new { status = "ok" }) :
            NotFound(new { message = "这把通行密钥已移除，请刷新列表。" });
    }

    [AllowAnonymous, HttpPost("login/passkey/options")]
    public IActionResult PasskeyOptions([FromServices] PasskeyService passkeys)
    {
        if (ResolveLoginClient(out var ip) is { } error) return error;
        var limit = guard.Check(ip, PasskeyLimit);
        if (limit.IsBlocked) return Blocked(limit);
        var options = passkeys.StartLogin(ip, Request.Headers.Origin.ToString(), LocalOrigin);
        return options == null ? BadRequest(new
        {
            message = "当前网址未启用通行密钥，请用密码登录，或从已配置的安全网址打开。"
        }) : Ok(options);
    }

    [AllowAnonymous, HttpPost("login/passkey/verify"), RequestSizeLimit(65536)]
    public async Task<IActionResult> VerifyPasskey(PasskeyResponse request,
        [FromServices] PasskeyService passkeys, [FromServices] ILogger<AuthApiController> logger, CancellationToken ct)
    {
        if (ResolveLoginClient(out var ip) is { } error) return error;
        var limit = guard.Check(ip, PasskeyLimit);
        if (limit.IsBlocked) return Blocked(limit);
        var owner = await passkeys.FinishLoginAsync(ip, request.ChallengeId, request.Credential, ct);
        var user = owner == null ? null : await appUserRepo.FindByIdAsync(owner.UserId, ct);
        if (user is not { IsEnabled: true } || IdentityOf(user) != owner)
            return Failed(ip, PasskeyLimit, "通行密钥验证未通过，请重新验证或使用密码登录。");
        guard.RecordSuccess(ip, PasskeyLimit);
        return SignedIn(user, logger);
    }
}

public sealed record RegisterPasskeyRequest(string CurrentPassword, string DisplayName);
public sealed record PasskeyResponse(string ChallengeId, JsonElement Credential);
