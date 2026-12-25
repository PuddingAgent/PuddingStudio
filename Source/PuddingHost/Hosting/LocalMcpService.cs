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
    private readonly PuddingDataPaths paths;
    private readonly ILogger<LocalMcpService> logger;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly bool enabled;
    private readonly Func<McpServerRuntime, CancellationToken, Task<McpServerHost>> startHost;
    private bool disposed;
    private McpServerHost? host;
    private int configuredPort;
    private bool portFromConfigFile;

    public LocalMcpService(McpServerRuntime runtime, IConfiguration configuration, PuddingDataPaths paths,
        ILogger<LocalMcpService> logger, bool enabled,
        Func<McpServerRuntime, CancellationToken, Task<McpServerHost>>? startHost = null)
    {
        this.runtime = runtime;
        portFromConfigFile = configuration[LocalMcpSettingsStore.PortKey] is not null;
        this.paths = paths;
        this.logger = logger;
        this.enabled = enabled;
        this.startHost = startHost ?? McpServerHost.StartAsync;
        configuredPort = runtime.Options.Port;
    }

    public Uri? BaseAddress => Volatile.Read(ref host)?.BaseAddress;

    public LocalHubEndpointSettings Read()
    {
        var address = BaseAddress;
        return new(Volatile.Read(ref configuredPort), McpServerOptions.DefaultPort,
            address?.Port, address is not null, address?.AbsoluteUri,
            Volatile.Read(ref portFromConfigFile)) { Enabled = enabled };
    }

    private async Task ListenAsync(int port, CancellationToken ct)
    {
        runtime.Options.Port = port;
        var running = await startHost(runtime, ct).ConfigureAwait(false);
        Volatile.Write(ref host, running);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!enabled || host is not null) return;
            try
            {
                await ListenAsync(configuredPort, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (configuredPort != 0 && ex is not OperationCanceledException)
            {
                logger.LogWarning(ex,
                    "[LocalMcp] 固定端口 {Port} 无法监听，本次启动退回系统分配端口；可在「MCP 共享」中修改端口。",
                    configuredPort);
                await ListenAsync(0, ct).ConfigureAwait(false);
            }
        }
        finally { gate.Release(); }
    }

    public async Task<LocalHubEndpointSettings> UpdatePortAsync(int port, CancellationToken ct)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "端口必须在 1–65535 之间。");

        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!enabled) throw new InvalidOperationException("本机 MCP 已禁用，请先启用服务再修改端口。");
            if (host is null) throw new InvalidOperationException("本机 MCP 已停止，请先启动服务再修改端口。");
            // A configured port of zero or a startup fallback must roll back to the actual address.
            var previousPort = host.BaseAddress.Port;
            if (port == previousPort) return Read();

            try
            {
                await StopHostAsync().ConfigureAwait(false);
                await ListenAsync(port, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await RestoreAsync(previousPort).ConfigureAwait(false);
                if (ex is OperationCanceledException) throw;
                var status = BaseAddress is { } address ? $"当前监听端口为 {address.Port}。" : "服务恢复失败，请重启本机 MCP。";
                throw new InvalidOperationException($"端口 {port} 无法监听（可能已被其他程序占用）。{status}", ex);
            }

            try
            {
                await LocalMcpSettingsStore.WritePortAsync(paths, port, ct).ConfigureAwait(false);
            }
            catch
            {
                try { await StopHostAsync().ConfigureAwait(false); }
                finally { await RestoreAsync(previousPort).ConfigureAwait(false); }
                throw;
            }

            // The configuration provider reloads asynchronously. Report the committed value immediately.
            Volatile.Write(ref portFromConfigFile, true);
            Volatile.Write(ref configuredPort, port);
            logger.LogInformation("[LocalMcp] 监听端口已改为 {Port} 并写入 {File}", port,
                paths.SystemConfigFile("system.json"));
            return Read();
        }
        finally
        {
            gate.Release();
        }
    }

    public Task StopAsync(CancellationToken ct) => ShutdownAsync(disposing: false);

    public ValueTask DisposeAsync() => new(ShutdownAsync(disposing: true));

    private async Task ShutdownAsync(bool disposing)
    {
        // Drain a rebind even if shutdown was cancelled. Keep the gate usable for queued callers
        // and repeated disposal of the same singleton through its DI aliases.
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = disposing;
            await StopHostAsync().ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task StopHostAsync()
    {
        if (Interlocked.Exchange(ref host, null) is { } running)
            await running.DisposeAsync().ConfigureAwait(false);
    }

    private async Task RestoreAsync(int port)
    {
        try
        {
            await ListenAsync(port, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[LocalMcp] 恢复原端口 {Port} 失败。", port);
            try { await ListenAsync(0, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception fallback)
            {
                logger.LogError(fallback, "[LocalMcp] 系统分配端口恢复失败，监听器已停止。");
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
        services.AddScoped<LocalHubAgentActions>();
        services.AddSingleton<IExternalHubBackend, LocalHubBackend>();
        services.AddSingleton<ExternalHubTools>();
        services.AddSingleton(sp => new McpServerRuntime(new McpServerOptions
        {
            Port = config.GetValue<int?>("Port") ?? McpServerOptions.DefaultPort,
            ProgressHeartbeatInterval = TimeSpan.FromSeconds(config.GetValue("HeartbeatSeconds", 5))
        }, sp.GetRequiredService<ExternalAgentBindingStore>(), sp.GetRequiredService<ExternalHubTools>().Handlers()));
        var enabled = config.GetValue("Enabled", true);
        services.AddSingleton(sp => new LocalMcpService(sp.GetRequiredService<McpServerRuntime>(),
            sp.GetRequiredService<IConfiguration>(), paths, sp.GetRequiredService<ILogger<LocalMcpService>>(), enabled));
        services.AddSingleton<ILocalHubAddress>(sp => sp.GetRequiredService<LocalMcpService>());
        services.AddSingleton<ILocalHubSettings>(sp => sp.GetRequiredService<LocalMcpService>());
        if (enabled)
            services.AddHostedService(sp => sp.GetRequiredService<LocalMcpService>());
    }

    private sealed class StudioContact(StudioCliCatalog catalog, AgentMainSessionResolver sessions) : ILocalHubContact
    {
        public async Task<string?> DriverAsync(string workspace, string actor, string agent, CancellationToken ct) =>
            (await catalog.ContactAsync(workspace, actor, agent, sessions, ct))?.Driver;
    }
}
