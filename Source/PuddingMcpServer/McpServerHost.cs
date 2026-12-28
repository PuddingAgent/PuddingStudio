using System.Net;
using PuddingMcpServer.Contracts;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PuddingMcpServer;

/// <summary>
/// Standalone IPv4 HTTP host for <see cref="McpServerRuntime"/>.
/// </summary>
public sealed class McpServerHost : IAsyncDisposable
{
    private readonly WebApplication _application;
    private readonly McpSessionStore _sessions;

    private McpServerHost(WebApplication application, Uri baseAddress, McpSessionStore sessions)
    {
        _application = application;
        _sessions = sessions;
        ListenAddress = baseAddress;
        // A wildcard identifies the socket, never a client destination.
        BaseAddress = baseAddress.Host == IPAddress.Any.ToString()
            ? new UriBuilder(baseAddress) { Host = IPAddress.Loopback.ToString() }.Uri
            : baseAddress;
    }

    public Uri BaseAddress { get; }
    public Uri ListenAddress { get; }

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
            .AddFilter((category, level) => level >= LogLevel.Warning &&
                (category == typeof(McpServerMiddleware).FullName || category == typeof(McpServerHost).FullName));
        var endpoint = new IPEndPoint(IPAddress.Parse(options.BindAddress), options.Port);
        // Windows otherwise allows a wildcard and a different process on a specific
        // interface to share the port, sending local clients to the other process.
        if (OperatingSystem.IsWindows() && endpoint.Address.Equals(IPAddress.Any))
            builder.Services.Configure<SocketTransportOptions>(s => s.CreateBoundListenSocket = BindExclusive);
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(endpoint));

        return await StartApplicationAsync(builder.Build(), runtime, cancellationToken);
    }

    private static Socket BindExclusive(EndPoint endpoint)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.ExclusiveAddressUse = true;
            socket.Bind(endpoint);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static async Task<McpServerHost> StartApplicationAsync(WebApplication application,
        McpServerRuntime runtime, CancellationToken cancellationToken)
    {
        try
        {
            if (runtime.Options.BindAddress == McpServerOptions.AnyBindAddress)
                application.Services.GetRequiredService<ILogger<McpServerHost>>().LogWarning(
                    "MCP 正在监听 0.0.0.0，明文 HTTP 会暴露访问令牌和工具数据。请仅在可信网络内使用，配置来源白名单，并通过 TLS 网关保护传输。");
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
