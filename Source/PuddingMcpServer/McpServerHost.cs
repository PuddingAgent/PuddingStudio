using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PuddingMcpServer;

/// <summary>
/// Standalone loopback HTTP host for <see cref="McpServerRuntime"/>. Always binds the IPv4 loopback
/// address validated by <see cref="PuddingMcpServer.Contracts.McpServerOptions.Validate"/>.
/// </summary>
public sealed class McpServerHost : IAsyncDisposable
{
    private readonly WebApplication _application;
    private readonly McpSessionStore _sessions;

    private McpServerHost(WebApplication application, Uri baseAddress, McpSessionStore sessions)
    {
        _application = application;
        _sessions = sessions;
        BaseAddress = baseAddress;
    }

    public Uri BaseAddress { get; }

    public static async Task<McpServerHost> StartAsync(McpServerRuntime runtime, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var options = runtime.Options;
        options.Validate();

        var builder = WebApplication.CreateSlimBuilder();
        // Do not inherit additional Kestrel endpoints from the enclosing application's configuration.
        builder.Configuration.Sources.Clear();
        // Emit only our sanitized diagnostics, never framework request paths or headers.
        builder.Logging.ClearProviders().AddSimpleConsole(o => o.SingleLine = true)
            .AddFilter((category, level) => category == typeof(McpServerMiddleware).FullName && level >= LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, options.Port));

        return await StartApplicationAsync(builder.Build(), runtime, cancellationToken);
    }

    internal static async Task<McpServerHost> StartApplicationAsync(WebApplication application,
        McpServerRuntime runtime, CancellationToken cancellationToken)
    {
        try
        {
            application.UseMcpServer(runtime);
            await application.StartAsync(cancellationToken);
            var server = application.Services.GetRequiredService<IServer>();
            var address = server.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(address))
                throw new InvalidOperationException("The MCP server host did not report a listening address.");

            return new McpServerHost(application, new Uri(address), runtime.Sessions);
        }
        catch
        {
            // Address discovery can fail after the server has already accepted connections.
            try { await StopAndDisposeAsync(application, runtime.Sessions); }
            catch (Exception cleanup)
            {
                System.Diagnostics.Trace.TraceWarning("MCP startup cleanup failed ({0}).", cleanup.GetType().Name);
            }
            throw;
        }
    }

    public ValueTask DisposeAsync() => StopAndDisposeAsync(_application, _sessions);

    private static async ValueTask StopAndDisposeAsync(WebApplication application, McpSessionStore sessions)
    {
        sessions.CloseAll();
        try { await application.StopAsync(); }
        finally
        {
            // An initialize request may have completed while Kestrel was draining.
            sessions.CloseAll();
            await application.DisposeAsync();
        }
    }
}
