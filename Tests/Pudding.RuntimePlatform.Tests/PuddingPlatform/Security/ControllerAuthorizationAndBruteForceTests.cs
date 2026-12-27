using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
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
    public void LoginBruteForceGuardBlocksCredentialStuffingAcrossAccountsAndReadsForwardedFor()
    {
        var clock = new FakeClock(DateTimeOffset.Parse("2026-12-25T12:00:00Z"));
        var guard = new LoginBruteForceGuard(clock);

        for (var i = 0; i < LoginBruteForceGuard.MaxIpFailuresPerWindow - 1; i++)
            Assert.IsFalse(guard.RecordFailure("198.51.100.7", $"user{i}").IsBlocked);

        var ipBlocked = guard.RecordFailure("198.51.100.7", "user_final");
        Assert.IsTrue(ipBlocked.IsBlocked);
        Assert.IsTrue(guard.Check("198.51.100.7", "brand_new_user").IsBlocked);

        var ctx = new DefaultHttpContext();
        ctx.Request.Headers["X-Forwarded-For"] = "198.51.100.99, 10.0.0.1";
        var config = new ConfigurationManager();
        Assert.AreEqual("unknown", LoginBruteForceGuard.ResolveClientIp(ctx, config));
        ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback.MapToIPv6();
        Assert.AreEqual("127.0.0.1", LoginBruteForceGuard.ResolveClientIp(ctx, config));
        config["Auth:TrustedProxy"] = "127.0.0.1";
        Assert.AreEqual("198.51.100.99", LoginBruteForceGuard.ResolveClientIp(ctx, config));
        ctx.Request.Headers["X-Forwarded-For"] = "invalid, 10.0.0.1";
        Assert.AreEqual("127.0.0.1", LoginBruteForceGuard.ResolveClientIp(ctx, config));
    }

    [TestMethod]
    public void ApiSurfacePolicyBlocksProxiedOrExternalInternalApiAndAllowsLoopback()
    {
        foreach (var internalPath in new[]
        {
            "/api/runtime/execute",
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
