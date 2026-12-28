using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services;

namespace PuddingPlatform.Middleware;

/// <summary>Runs after routing, before authentication, device proofs and MVC model binding.</summary>
public sealed class MobileAuthRateLimitMiddleware(RequestDelegate next, IConfiguration config, TimeProvider clock)
{
    // Keep regular polling independent of login creation and proof verification.
    private readonly RequestLimitWindow _bootstrapRead = new(clock, perIp: 30, global: 30);
    private readonly RequestLimitWindow _bootstrapWrite = new(clock, perIp: 5, global: 5);
    private readonly RequestLimitWindow _start = new(clock, perIp: 5, global: 40);
    private readonly RequestLimitWindow _poll = new(clock, perIp: 30, global: 600);
    private readonly RequestLimitWindow _proof = new(clock, perIp: 10, global: 100);

    public Task InvokeAsync(HttpContext context)
    {
        var metadata = context.GetEndpoint()?.Metadata;
        if (metadata?.GetMetadata<IAllowAnonymous>() is null ||
            metadata.GetMetadata<ControllerActionDescriptor>() is not { } action)
            return next(context);

        int retry;
        if (action.ControllerTypeInfo.AsType() == typeof(BootstrapApiController))
        {
            // 按实际命中的控制器二次检查，不能由内部 API 的外部访问开关放行。
            if (ApiSurfacePolicy.IsExternalOrProxiedRequest(context))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            retry = (HttpMethods.IsGet(context.Request.Method) ? _bootstrapRead : _bootstrapWrite).TryAcquire("local");
        }
        else if (action.ControllerTypeInfo.AsType() == typeof(MobileAuthController))
        {
            var window = action.MethodInfo.Name == nameof(MobileAuthController.StartLogin) ? _start :
                HttpMethods.IsGet(context.Request.Method) ? _poll : _proof;
            retry = window.TryAcquire(LoginBruteForceGuard.ResolveClientIp(context, config["Auth:TrustedProxy"]));
        }
        else return next(context);
        if (retry == 0) return next(context);

        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
        context.Response.Headers.CacheControl = "no-store";
        return Task.CompletedTask;
    }

    private sealed class RequestLimitWindow(TimeProvider clock, int perIp, int global)
    {
        private static readonly TimeSpan Duration = TimeSpan.FromSeconds(10);
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
        private long _start = clock.GetTimestamp();
        private int _total;

        public int TryAcquire(string ip)
        {
            lock (_counts)
            {
                var now = clock.GetTimestamp();
                var elapsed = clock.GetElapsedTime(_start, now);
                if (elapsed >= Duration)
                {
                    _counts.Clear();
                    _total = 0;
                    _start = now;
                    elapsed = TimeSpan.Zero;
                }

                // Only admitted requests create keys. Both memory and work are bounded per window.
                var count = _counts.GetValueOrDefault(ip);
                if (count >= perIp || _total >= global)
                    return (int)Math.Ceiling((Duration - elapsed).TotalSeconds);
                _counts[ip] = count + 1;
                _total++;
                return 0;
            }
        }
    }
}
