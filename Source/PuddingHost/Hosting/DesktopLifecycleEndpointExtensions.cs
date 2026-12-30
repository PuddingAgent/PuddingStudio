using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PuddingHost.RealtimeDesktop;
using PuddingRealtimeAgent;

namespace PuddingHost.Hosting;

/// <summary>
/// Registers internal desktop lifecycle endpoints for DesktopChild mode only.
/// Endpoints:
///   POST /internal/desktop/shutdown — graceful shutdown (requires X-Pudding-Desktop-Token)
///   POST /internal/desktop/realtime/stop — global hotkey stop forwarded by Desktop Shell (M3)
///   POST /internal/desktop/realtime/takeover — lightweight read-only target-window input report from Desktop Shell (M3)
/// </summary>
public static class DesktopLifecycleEndpointExtensions
{
    public static IEndpointRouteBuilder MapDesktopChildEndpoints(
        this IEndpointRouteBuilder endpoints,
        PuddingHostOptions options)
    {
        if (options.Mode != PuddingHostMode.DesktopChild)
            return endpoints;

        endpoints.MapPost("/internal/desktop/resources/preview", async (HttpContext context) =>
        {
            if (!await AuthorizeDesktopControlAsync(context)) return;
            var worker = context.RequestServices.GetRequiredService<WorktreeGarbageCollectorWorker>();
            var preview = await worker.ScanAsync(false, context.RequestAborted);
            await context.Response.WriteAsJsonAsync(preview, context.RequestAborted);
        }).AllowAnonymous();

        endpoints.MapPost("/internal/desktop/shutdown", async (HttpContext context) =>
        {
            if (!await AuthorizeDesktopControlAsync(context))
                return;

            var lifetime = context.RequestServices.GetRequiredService<IHostApplicationLifetime>();
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            await context.Response.WriteAsJsonAsync(new { status = "shutting_down" });
            await context.Response.CompleteAsync();
            lifetime.StopApplication();
        }).AllowAnonymous();

        endpoints.MapPost("/internal/desktop/realtime/stop", async (HttpContext context) =>
        {
            if (!await AuthorizeDesktopControlAsync(context))
                return;

            var hub = context.RequestServices.GetRequiredService<IRealtimeDesktopSessionHub>();
            if (!hub.IsEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.WriteAsJsonAsync(new { enabled = false, stoppedCount = 0 });
                return;
            }

            var acks = await hub.StopAllActiveSessionsAsync(InterruptReason.GlobalHotkeyStop, context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsJsonAsync(new
            {
                enabled = true,
                stoppedCount = acks.Count,
                acknowledgements = acks,
            });
        }).AllowAnonymous();

        endpoints.MapPost("/internal/desktop/realtime/takeover", async (HttpContext context) =>
        {
            if (!await AuthorizeDesktopControlAsync(context))
                return;

            var hub = context.RequestServices.GetRequiredService<IRealtimeDesktopSessionHub>();
            if (!hub.IsEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.WriteAsJsonAsync(new { enabled = false, pausedCount = 0 });
                return;
            }

            ShellTakeoverReportPayload? payload;
            try
            {
                payload = await context.Request.ReadFromJsonAsync<ShellTakeoverReportPayload>(context.RequestAborted);
            }
            catch
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("Invalid takeover payload.");
                return;
            }

            if (payload is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("Missing takeover payload.");
                return;
            }

            var puddingHandles = payload.PuddingWindowHandles is { Length: > 0 }
                ? new HashSet<long>(payload.PuddingWindowHandles)
                : null;
            var evaluations = await hub.ReportShellInputActivityAsync(
                new InputActivityEvent(
                    payload.WindowHandle,
                    payload.ProcessId,
                    payload.IsInjected,
                    payload.IsExecutorOriginated,
                    SourceLabel: payload.SourceLabel),
                puddingHandles,
                payload.PuddingProcessId,
                context.RequestAborted);

            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsJsonAsync(new
            {
                enabled = true,
                pausedCount = evaluations.Count(e => e.ShouldPause),
                evaluations,
            });
        }).AllowAnonymous();

        return endpoints;
    }

    private static async Task<bool> AuthorizeDesktopControlAsync(HttpContext context)
    {
        if (!IsLoopback(context))
        {
            context.Response.StatusCode = 403;
            await context.Response.WriteAsync("Forbidden: loopback only.");
            return false;
        }

        var validator = context.RequestServices.GetRequiredService<DesktopControlTokenValidator>();
        var presentedToken = context.Request.Headers["X-Pudding-Desktop-Token"].FirstOrDefault();

        if (!validator.Validate(presentedToken))
        {
            context.Response.StatusCode = 401;
            await context.Response.WriteAsync("Unauthorized: invalid or missing token.");
            return false;
        }

        return true;
    }

    private sealed record ShellTakeoverReportPayload(
        long WindowHandle,
        int ProcessId,
        bool IsInjected = false,
        bool IsExecutorOriginated = false,
        long[]? PuddingWindowHandles = null,
        int? PuddingProcessId = null,
        string? SourceLabel = null);

    /// <summary>
    /// Registers DesktopChild-specific hosted services (parent process monitor)
    /// and the token validator into DI.
    /// </summary>
    public static IServiceCollection AddDesktopChildServices(
        this IServiceCollection services,
        PuddingHostOptions options)
    {
        // The validator is registered for every host because the shared storage
        // authorization policy also supports platform-admin JWTs. The handler
        // only accepts this token in DesktopChild mode and over loopback.
        services.AddSingleton(new DesktopControlTokenValidator(options.DataRoot));

        if (options.Mode != PuddingHostMode.DesktopChild)
            return services;

        // Parent process monitor (stops Core when Desktop exits)
        if (options.DesktopParentPid is > 0)
        {
            services.AddSingleton<IHostedService>(sp =>
                new DesktopParentProcessMonitor(
                    options.DesktopParentPid.Value,
                    sp.GetRequiredService<IHostApplicationLifetime>()));
        }

        return services;
    }

    private static bool IsLoopback(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        return ip is not null
            && (System.Net.IPAddress.IsLoopback(ip) || ip.Equals(System.Net.IPAddress.IPv6Loopback));
    }
}
