using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PuddingAgentHub;
using PuddingCode.Configuration;
using PuddingHost.Services;
using PuddingMcpHub;
using PuddingMcpServer;
using PuddingMcpServer.Contracts;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.MessageFabric;

namespace PuddingHost.Hosting;

/// <summary>
/// Owns the loopback MCP listener. The port defaults to <see cref="McpServerOptions.DefaultPort"/>
/// (a fixed value, so external clients keep a stable URL across restarts) and can be changed at
/// runtime through <see cref="UpdatePortAsync"/>; the chosen value is persisted to
/// <c>system.json</c> under <c>Pudding:LocalMcp:Port</c>.
/// </summary>
internal sealed class LocalMcpService : IHostedService, ILocalHubAddress, ILocalHubSettings, IAsyncDisposable
{
    private readonly McpServerRuntime runtime;
    private readonly IConfiguration configuration;
    private readonly PuddingDataPaths paths;
    private readonly ILogger<LocalMcpService> logger;
    private readonly SemaphoreSlim gate = new(1, 1);
    private McpServerHost? host;
    private int configuredPort;

    public LocalMcpService(McpServerRuntime runtime, IConfiguration configuration, PuddingDataPaths paths,
        ILogger<LocalMcpService> logger)
    {
        this.runtime = runtime;
        this.configuration = configuration;
        this.paths = paths;
        this.logger = logger;
        configuredPort = runtime.Options.Port;
    }

    public Uri? BaseAddress => host?.BaseAddress;

    public LocalHubEndpointSettings Read() => new(
        configuredPort,
        McpServerOptions.DefaultPort,
        host?.BaseAddress?.Port,
        host is not null,
        host?.BaseAddress?.AbsoluteUri,
        configuration[LocalMcpSettingsStore.PortKey] is not null);

    public async Task StartAsync(CancellationToken ct)
    {
        try
        {
            host = await McpServerHost.StartAsync(runtime, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (configuredPort != 0 && ex is not OperationCanceledException)
        {
            // A fixed port can collide with another program. Prefer staying reachable on an
            // ephemeral port over failing Core startup; the panel shows the real bound port.
            logger.LogWarning(ex,
                "[LocalMcp] 固定端口 {Port} 无法监听，本次启动退回系统分配端口；可在「MCP 共享」中修改端口。",
                configuredPort);
            runtime.Options.Port = 0;
            host = await McpServerHost.StartAsync(runtime, ct).ConfigureAwait(false);
        }
    }

    public async Task<LocalHubEndpointSettings> UpdatePortAsync(int port, CancellationToken ct)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "端口必须在 1–65535 之间。");

        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var previousPort = runtime.Options.Port;
            await StopHostAsync().ConfigureAwait(false);
            runtime.Options.Port = port;
            try
            {
                host = await McpServerHost.StartAsync(runtime, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await RestoreAsync(previousPort).ConfigureAwait(false);
                throw new InvalidOperationException($"端口 {port} 无法监听（可能已被其他程序占用），已恢复到原端口。", ex);
            }

            try
            {
                await LocalMcpSettingsStore.WritePortAsync(paths, port, ct).ConfigureAwait(false);
            }
            catch
            {
                await StopHostAsync().ConfigureAwait(false);
                await RestoreAsync(previousPort).ConfigureAwait(false);
                throw;
            }

            configuredPort = port;
            logger.LogInformation("[LocalMcp] 监听端口已改为 {Port} 并写入 {File}", port,
                paths.SystemConfigFile("system.json"));
            return Read();
        }
        finally
        {
            gate.Release();
        }
    }

    public Task StopAsync(CancellationToken ct) => DisposeAsync().AsTask();

    public async ValueTask DisposeAsync() => await StopHostAsync().ConfigureAwait(false);

    private async Task StopHostAsync()
    {
        if (Interlocked.Exchange(ref host, null) is { } running)
            await running.DisposeAsync().ConfigureAwait(false);
    }

    private async Task RestoreAsync(int port)
    {
        runtime.Options.Port = port;
        try
        {
            host = await McpServerHost.StartAsync(runtime, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[LocalMcp] 恢复原端口 {Port} 失败。", port);
            if (port != 0)
            {
                runtime.Options.Port = 0;
                host = await McpServerHost.StartAsync(runtime, CancellationToken.None).ConfigureAwait(false);
            }
        }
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
            Port = config.GetValue<int?>("Port") ?? McpServerOptions.DefaultPort,
            ProgressHeartbeatInterval = TimeSpan.FromSeconds(config.GetValue("HeartbeatSeconds", 5))
        }, sp.GetRequiredService<ExternalAgentBindingStore>(), sp.GetRequiredService<ExternalHubTools>().Handlers()));
        services.AddSingleton<LocalMcpService>();
        services.AddSingleton<ILocalHubAddress>(sp => sp.GetRequiredService<LocalMcpService>());
        services.AddSingleton<ILocalHubSettings>(sp => sp.GetRequiredService<LocalMcpService>());
        if (config.GetValue("Enabled", true))
            services.AddHostedService(sp => sp.GetRequiredService<LocalMcpService>());
    }

    private sealed class StudioContact(StudioCliCatalog catalog, AgentMainSessionResolver sessions) : ILocalHubContact
    {
        public async Task<string?> DriverAsync(string workspace, string actor, string agent, CancellationToken ct) =>
            (await catalog.ContactAsync(workspace, actor, agent, sessions, ct))?.Driver;
    }
}
