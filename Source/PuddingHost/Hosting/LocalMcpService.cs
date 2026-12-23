using PuddingAgentHub;
using PuddingCode.Configuration;
using PuddingHost.Services;
using PuddingMcpHub;
using PuddingMcpServer;
using PuddingMcpServer.Contracts;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.MessageFabric;

namespace PuddingHost.Hosting;

internal sealed class LocalMcpService(McpServerRuntime runtime) : IHostedService, ILocalHubAddress, IAsyncDisposable
{
    private McpServerHost? host;
    public Uri? BaseAddress => host?.BaseAddress;

    public async Task StartAsync(CancellationToken ct) => host = await McpServerHost.StartAsync(runtime, ct);

    public Task StopAsync(CancellationToken ct) => DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref host, null) is { } running) await running.DisposeAsync();
    }

    internal static void Register(WebApplicationBuilder builder, PuddingDataPaths paths)
    {
        var services = builder.Services;
        var config = builder.Configuration.GetSection("Pudding:LocalMcp");
        services.AddSingleton(new ExternalAgentBindingStore(paths.SystemConfigFile("external-agent-bindings.json")));
        services.AddSingleton(new HubInboxCoordinator(Path.Combine(paths.DatabasesRoot, "hub-inbox")));
        services.AddScoped<ILocalHubContact, StudioContact>();
        services.AddScoped<LocalHubActions>();
        services.AddSingleton<IExternalHubBackend, LocalHubBackend>();
        services.AddSingleton<ExternalHubTools>();
        services.AddSingleton(sp => new McpServerRuntime(new McpServerOptions
        {
            Port = config.GetValue<int>("Port"),
            ProgressHeartbeatInterval = TimeSpan.FromSeconds(config.GetValue("HeartbeatSeconds", 5))
        }, sp.GetRequiredService<ExternalAgentBindingStore>(), sp.GetRequiredService<ExternalHubTools>().Handlers()));
        services.AddSingleton<LocalMcpService>();
        services.AddSingleton<ILocalHubAddress>(sp => sp.GetRequiredService<LocalMcpService>());
        if (config.GetValue("Enabled", true))
            services.AddHostedService(sp => sp.GetRequiredService<LocalMcpService>());
    }

    private sealed class StudioContact(StudioCliCatalog catalog, AgentMainSessionResolver sessions) : ILocalHubContact
    {
        public async Task<string?> DriverAsync(string workspace, string actor, string agent, CancellationToken ct) =>
            (await catalog.ContactAsync(workspace, actor, agent, sessions, ct))?.Driver;
    }
}
