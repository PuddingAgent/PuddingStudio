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

    private McpServerHost(WebApplication application, Uri baseAddress)
    {
        _application = application;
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
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, options.Port));

        var application = builder.Build();
        application.UseMcpServer(runtime);
        await application.StartAsync(cancellationToken);

        var server = application.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        var address = addresses?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(address))
        {
            throw new InvalidOperationException("The MCP server host did not report a listening address.");
        }

        return new McpServerHost(application, new Uri(address));
    }

    public async ValueTask DisposeAsync()
    {
        await _application.StopAsync();
        await _application.DisposeAsync();
    }
}
