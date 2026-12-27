using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PuddingHost.Hosting;
using PuddingBrowser.Extension;
using PuddingPlatform.Services;

namespace PuddingHost.BrowserBridge;

public static class DesktopBrowserBridgeEndpointExtensions
{
    public static WebApplication MapDesktopBrowserBridge(this WebApplication app)
    {
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.Zero // We manage our own heartbeat
        });

        app.Map(PuddingBrowser.Protocol.BrowserBridgeProtocol.EndpointPath, async (HttpContext context) =>
        {
            var registry = context.RequestServices.GetRequiredService<IDesktopBrowserConnectionRegistry>();
            var broker = context.RequestServices.GetRequiredService<IDesktopBrowserCommandBroker>();
            var tokenValidator = context.RequestServices.GetRequiredService<DesktopControlTokenValidator>();
            var clock = context.RequestServices.GetRequiredService<IBrowserBridgeClock>();
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("PuddingHost.BrowserBridge");

            await DesktopBrowserBridgeWebSocketEndpoint.HandleAsync(
                context, registry, broker, tokenValidator, clock, logger);
        }).AllowAnonymous();

        // Separate from the Desktop control protocol. The invitation is sent only in
        // the first frame and never in an HTTP header or query string.
        app.MapGet(ExtensionBridge.Path, async (HttpContext context, ExtensionBridge bridge) =>
        {
            if (ApiSurfacePolicy.IsExternalOrProxiedRequest(context)
                || context.Request.Host.Host != "127.0.0.1"
                || context.Request.Headers.Origin.ToString() != ExtensionBridge.Origin)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (!context.WebSockets.IsWebSocketRequest || context.Request.QueryString.HasValue)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, app.Lifetime.ApplicationStopping);
            await bridge.ServeAsync(socket, stop.Token);
        }).AllowAnonymous();
        return app;
    }
}
