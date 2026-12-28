using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingAuthentication;
using PuddingCode.Platform;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services;
using PuddingRuntime.Controllers;

namespace PuddingRuntimeTests.Security;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class ControllerAuthorizationAndBruteForceTests
{
    [TestMethod]
    public void HighRiskInternalAndConfigControllersRequireAdminRole()
    {
        var adminControllers = new[]
        {
            typeof(RuntimeExecuteController),
            typeof(NativeCapabilityController),
            typeof(PluginCatalogController),
            typeof(RuntimeSessionController),
            typeof(LlmProviderApiController),
            typeof(LlmModelApiController),
            typeof(VoiceProvidersController),
            typeof(CapabilityApiController),
            typeof(GlobalAgentTemplateApiController),
            typeof(WorkspaceAgentTemplateApiController),
        };

        foreach (var controller in adminControllers)
        {
            var attrs = controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToArray();
            Assert.IsNotEmpty(attrs, $"{controller.Name} must declare [Authorize].");
            Assert.IsTrue(
                attrs.Any(a => a.Roles?.Split(',', StringSplitOptions.TrimEntries)
                    .Contains("admin", StringComparer.OrdinalIgnoreCase) == true),
                $"{controller.Name} must require Roles=\"admin\".");
        }
    }

    [TestMethod]
    public void UserFacingControllersRequireAuthenticationAndAuthEndpointsAreExplicit()
    {
        var userControllers = new[]
        {
            typeof(AgentChatApiController),
            typeof(AgentTemplateApiController),
            typeof(AgentAvatarApiController),
            typeof(ToolCatalogApiController),
            typeof(PanelCanvasApiController),
        };

        foreach (var controller in userControllers)
        {
            Assert.IsTrue(
                controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Any(),
                $"{controller.Name} must declare [Authorize].");
        }

        var loginMethod = typeof(AuthApiController).GetMethod(nameof(AuthApiController.Login))!;
        Assert.IsTrue(loginMethod.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true).Any());

        var changePwdMethod = typeof(AuthApiController).GetMethod(nameof(AuthApiController.ChangeOwnPassword))!;
        Assert.IsTrue(changePwdMethod.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Any());
    }

    [TestMethod]
    public void LoginBruteForceGuardLocksAccountAfterThresholdAndResetsOnSuccess()
    {
        var clock = new FakeClock(DateTimeOffset.Parse("2026-12-25T12:00:00Z"));
        var guard = new LoginBruteForceGuard(clock);

        for (var i = 0; i < LoginBruteForceGuard.MaxAccountFailuresPerWindow - 1; i++)
        {
            var step = guard.RecordFailure("203.0.113.10", "admin");
            Assert.IsFalse(step.IsBlocked);
        }

        var locked = guard.RecordFailure("203.0.113.10", "admin");
        Assert.IsTrue(locked.IsBlocked);
        Assert.IsGreaterThan(0, locked.RetryAfterSeconds);

        var check = guard.Check("203.0.113.10", "admin");
        Assert.IsTrue(check.IsBlocked);

        // Different account from same IP is still allowed until IP threshold is hit.
        Assert.IsFalse(guard.Check("203.0.113.10", "other").IsBlocked);

        // After lockout window expires, login is allowed again and success clears state.
        clock.Advance(LoginBruteForceGuard.LockoutDuration + TimeSpan.FromSeconds(1));
        Assert.IsFalse(guard.Check("203.0.113.10", "admin").IsBlocked);
        guard.RecordSuccess("203.0.113.10", "admin");
        Assert.IsFalse(guard.RecordFailure("203.0.113.10", "admin").IsBlocked);
    }

    [TestMethod]
    public void LoginBruteForceGuardBlocksCredentialStuffingAcrossAccounts()
    {
        var clock = new FakeClock(DateTimeOffset.Parse("2026-12-25T12:00:00Z"));
        var guard = new LoginBruteForceGuard(clock);

        for (var i = 0; i < LoginBruteForceGuard.MaxIpFailuresPerWindow - 1; i++)
            Assert.IsFalse(guard.RecordFailure("198.51.100.7", $"user{i}").IsBlocked);

        var ipBlocked = guard.RecordFailure("198.51.100.7", "user_final");
        Assert.IsTrue(ipBlocked.IsBlocked);
        Assert.IsTrue(guard.Check("198.51.100.7", "brand_new_user").IsBlocked);
    }

    [TestMethod]
    public void ForwardedHeadersWithoutTrustedPeerAreIgnored()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers["X-Forwarded-For"] = "198.51.100.99, 10.0.0.1";
        ctx.Request.Headers["X-Real-IP"] = "198.51.100.99";
        Assert.AreEqual("unknown", LoginBruteForceGuard.ResolveClientIp(ctx));
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.AreEqual("127.0.0.1", LoginBruteForceGuard.ResolveClientIp(ctx));
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:192.0.2.10");
        Assert.IsTrue(LoginBruteForceGuard.TryResolveClientIp(ctx, "10.0.0.1", out var ip));
        Assert.AreEqual("192.0.2.10", ip);
    }

    [TestMethod]
    public void TrustedChainStopsAtFirstUntrustedHopAcrossRepeatedFields()
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        ctx.Request.Headers.Append("X-Forwarded-For", "203.0.113.1, ::ffff:198.51.100.7");
        ctx.Request.Headers.Append("X-Forwarded-For", "2001:db8::2, 10.0.0.1");
        Assert.AreEqual("198.51.100.7", LoginBruteForceGuard.ResolveClientIp(ctx,
            "::ffff:127.0.0.1, 10.0.0.1, 2001:db8::2"));
        Assert.AreEqual("2001:db8::2", LoginBruteForceGuard.ResolveClientIp(ctx, "127.0.0.1, 10.0.0.1"));
        Assert.AreEqual("10.0.0.1", LoginBruteForceGuard.ResolveClientIp(ctx, "127.0.0.1"));
    }

    [TestMethod]
    public void OnlyASingleRealIpFromTrustedPeerCanReplaceAnAbsentChain()
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
        ctx.Request.Headers["X-Real-IP"] = "2001:db8::7";
        Assert.IsTrue(LoginBruteForceGuard.TryResolveClientIp(ctx, "::1", out var client));
        Assert.AreEqual("2001:db8::7", client);
        ctx.Request.Headers.Append("X-Real-IP", "203.0.113.2");
        Assert.IsFalse(LoginBruteForceGuard.TryResolveClientIp(ctx, "::1", out _));
    }

    [TestMethod]
    [DataRow("203.0.113.1, unknown, 10.0.0.1")]
    [DataRow("203.0.113.1, , 10.0.0.1")]
    [DataRow("203.0.113.1,")]
    [DataRow("127.1")]
    [DataRow("fe80::1%12")]
    public void MalformedHopCannotBeSkippedOrReplacedByRealIp(string chain)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        ctx.Request.Headers["X-Forwarded-For"] = chain;
        ctx.Request.Headers["X-Real-IP"] = "203.0.113.2";
        Assert.IsFalse(LoginBruteForceGuard.TryResolveClientIp(ctx, "127.0.0.1,10.0.0.1", out _));
    }

    [TestMethod]
    public async Task UnconfiguredLoopbackProxyCannotChargeLocalLoginBuckets()
    {
        var guard = new LoginBruteForceGuard();
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback.MapToIPv6();
        context.Request.Headers["X-Forwarded-For"] = "192.0.2.1";
        var log = NullLogger<AuthApiController>.Instance;
        var controller = new AuthApiController(new ConfigurationBuilder().Build(), Mock.Of<IAppUserRepository>(),
            null!, null!, new(TimeProvider.System), guard) { ControllerContext = new() { HttpContext = context } };

        for (var i = 0; i < LoginBruteForceGuard.MaxIpFailuresPerWindow; i++)
            Assert.AreEqual(503, ((ObjectResult)await controller.Login(new($"missing{i}", "bad"), log, default)).StatusCode);
        Assert.AreEqual(503, ((ObjectResult)await controller.VerifyMfa(new("expired", ""), log, default)).StatusCode);
        Assert.AreEqual(503, ((ObjectResult)controller.PasskeyOptions(null!)).StatusCode);
        Assert.AreEqual(503, ((ObjectResult)await controller.VerifyPasskey(new("expired", default), null!, log, default)).StatusCode);
        context.Request.Headers.Clear();
        Assert.IsInstanceOfType<OkObjectResult>(await controller.Login(new("local", "bad"), log, default));
        Assert.IsFalse(guard.Check("192.0.2.1", "any").IsBlocked);
    }

    [TestMethod]
    public async Task ForgedPrefixCannotResetLoginLimitOrBlockAnotherClientBehindSameProxy()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:TrustedProxy"] = "127.0.0.1"
        }).Build();
        var guard = new LoginBruteForceGuard();
        var challenges = new MfaChallengeStore<PasswordChallenge>(TimeProvider.System);
        var log = NullLogger<AuthApiController>.Instance;
        AuthApiController Client(string prefix, string address)
        {
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Loopback.MapToIPv6();
            context.Request.Headers["X-Forwarded-For"] = $"{prefix}, {address}";
            context.Request.Headers["X-Real-IP"] = prefix;
            // Only failed logins for nonexistent users. No signing or MFA secrets needed.
            return new AuthApiController(config, Mock.Of<IAppUserRepository>(), null!, null!, challenges, guard)
                { ControllerContext = new() { HttpContext = context } };
        }

        for (int i = 1; i <= LoginBruteForceGuard.MaxIpFailuresPerWindow; i++)
        {
            var client = Client($"203.0.113.{i}", "198.51.100.7");
            var result = (ObjectResult)await client.Login(new($"missing{i}", "invalid"), log, default);
            Assert.AreEqual(i == LoginBruteForceGuard.MaxIpFailuresPerWindow ? 429 : 200, result.StatusCode);
        }

        var blocked = Client("203.0.113.80", "198.51.100.7");
        Assert.AreEqual(429, ((ObjectResult)blocked.PasskeyOptions(null!)).StatusCode);
        Assert.AreEqual(429, ((ObjectResult)await blocked.VerifyPasskey(new("expired", default), null!, log, default)).StatusCode);
        Assert.AreEqual(429, ((ObjectResult)await blocked.VerifyMfa(new("expired", ""), log, default)).StatusCode);
        Assert.IsTrue(int.TryParse(blocked.Response.Headers.RetryAfter, out var retry) && retry > 0);
        var other = Client("203.0.113.80", "198.51.100.8");
        Assert.IsInstanceOfType<OkObjectResult>(await other.Login(new("missing", "invalid"), log, default));
    }

    [TestMethod]
    public void UsernameChurnPreservesActiveIpAndAccountLocksUntilExpiry()
    {
        var clock = new FakeClock(DateTimeOffset.UnixEpoch);
        var guard = new LoginBruteForceGuard(clock);
        for (var i = 0; i < LoginBruteForceGuard.MaxAccountFailuresPerWindow; i++)
            guard.RecordFailure("192.0.2.1", "alice");
        for (var i = 0; i < LoginBruteForceGuard.MaxIpFailuresPerWindow; i++)
            guard.RecordFailure("192.0.2.2", $"other{i}");

        // Exceed the 4096-key budget several times, without tripping the flood sources' IP limits.
        clock.Advance(LoginBruteForceGuard.FailureWindow + TimeSpan.FromSeconds(1));
        for (var i = 0; i < 8192; i++)
            guard.RecordFailure($"10.0.{i / 256}.{i % 256}", $"unrelated{i}");

        Assert.AreEqual(299, guard.Check("192.0.2.1", "alice").RetryAfterSeconds);
        Assert.IsFalse(guard.Check("192.0.2.1", "bob").IsBlocked);
        Assert.AreEqual(299, guard.Check("192.0.2.2", "new").RetryAfterSeconds);
        clock.Advance(TimeSpan.FromSeconds(299));
        Assert.IsFalse(guard.RecordFailure("192.0.2.1", "alice").IsBlocked);
        Assert.IsFalse(guard.RecordFailure("192.0.2.2", "new").IsBlocked);
    }

    [TestMethod]
    public void WhenAllKeysAreLockedOnlyTheTwoSoonestExpiringLocksMakeRoomForANewPair()
    {
        var clock = new FakeClock(DateTimeOffset.UnixEpoch);
        var guard = new LoginBruteForceGuard(clock);
        // Fill all but one slot with IP locks. A success only clears the account counter.
        const int ipCount = LoginBruteForceGuard.MaxTrackedKeys - 1;
        const int clearUntil = LoginBruteForceGuard.MaxIpFailuresPerWindow - LoginBruteForceGuard.MaxAccountFailuresPerWindow;
        for (var i = 0; i < ipCount; i++)
        {
            var ip = $"10.1.{i / 256}.{i % 256}";
            for (var n = 0; n < LoginBruteForceGuard.MaxIpFailuresPerWindow; n++)
            {
                guard.RecordFailure(ip, "user");
                if (i != ipCount - 1 || n < clearUntil)
                    guard.RecordSuccess(ip, "user");
            }
            if (i == 1) clock.Advance(TimeSpan.FromSeconds(1));
        }

        guard.RecordFailure("192.0.2.1", "new");
        for (var i = 0; i < ipCount; i++)
            Assert.AreEqual(i >= 2, guard.Check($"10.1.{i / 256}.{i % 256}", "any").IsBlocked);
    }

    [TestMethod]
    public void ApiSurfacePolicyBlocksProxiedOrExternalInternalApiAndAllowsLoopback()
    {
        foreach (var internalPath in new[]
        {
            "/api/runtime/execute",
            "/api/bootstrap/status",
            "/api/plugins",
            "/api/tool-plugins/import",
            "/API/LLM/PROVIDERS/test",
            "/api/admin/home-assistant",
            "/api/skill-packages",
            "/api/native-capability/invoke",
            "/api/p2p/message",
            "/internal/desktop/shutdown",
            "/__fake_llm/v1/chat/completions",
            "/admin/reload",
            "/health/subconscious",
            "/gateway/diagnostics/connectors",
        })
        {
            Assert.AreEqual(ApiSurfacePolicy.ApiSurfaceKind.Internal, ApiSurfacePolicy.Classify(internalPath), internalPath);

            // Proxied via CDN/Nginx (even if TCP peer is loopback) -> MUST block
            var proxied = new DefaultHttpContext();
            proxied.Request.Path = internalPath;
            proxied.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
            proxied.Request.Headers["X-Forwarded-For"] = "203.0.113.5";
            Assert.IsTrue(ApiSurfacePolicy.ShouldBlock(proxied), $"Proxied request to {internalPath} must be blocked.");

            // Direct LAN non-loopback -> MUST block
            var lan = new DefaultHttpContext();
            lan.Request.Path = internalPath;
            lan.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.168.1.50");
            Assert.IsTrue(ApiSurfacePolicy.ShouldBlock(lan), $"Non-loopback request to {internalPath} must be blocked.");

            // Direct local loopback (no forwarding headers) -> ALLOWED
            var local = new DefaultHttpContext();
            local.Request.Path = internalPath;
            local.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
            Assert.IsFalse(ApiSurfacePolicy.ShouldBlock(local), $"Local loopback request to {internalPath} must be allowed.");
        }

        var bootstrap = new DefaultHttpContext();
        bootstrap.Request.Path = "/API/BOOTSTRAP/complete";
        Assert.IsTrue(ApiSurfacePolicy.ShouldBlock(bootstrap, allowExternalInternalApi: true));
        bootstrap.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        bootstrap.Request.Headers["X-Forwarded-Proto"] = "https";
        Assert.IsTrue(ApiSurfacePolicy.ShouldBlock(bootstrap, allowExternalInternalApi: true));
        Assert.AreEqual(ApiSurfacePolicy.ApiSurfaceKind.PublicOrUser, ApiSurfacePolicy.Classify("/api/admin-other"));

        // Public/User API via CDN/Nginx -> ALLOWED (handled by JWT/Role auth)
        var userApi = new DefaultHttpContext();
        userApi.Request.Path = "/api/workspaces/default/tasks";
        userApi.Request.Headers["X-Forwarded-For"] = "203.0.113.5";
        Assert.AreEqual(ApiSurfacePolicy.ApiSurfaceKind.PublicOrUser, ApiSurfacePolicy.Classify(userApi.Request.Path));
        Assert.IsFalse(ApiSurfacePolicy.ShouldBlock(userApi));
    }

    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
