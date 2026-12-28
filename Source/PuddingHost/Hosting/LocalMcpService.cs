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
/// Owns the MCP listener. The bind address and port change together under the rebind gate.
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
    private sealed record ConfiguredMcpListener(string Address, int Port, bool PortFromFile);
    private ConfiguredMcpListener configured;

    public LocalMcpService(McpServerRuntime runtime, IConfiguration configuration, PuddingDataPaths paths,
        ILogger<LocalMcpService> logger, bool enabled,
        Func<McpServerRuntime, CancellationToken, Task<McpServerHost>>? startHost = null)
    {
        this.runtime = runtime;
        this.paths = paths;
        this.logger = logger;
        this.enabled = enabled;
        this.startHost = startHost ?? McpServerHost.StartAsync;
        configured = new(runtime.Options.BindAddress, runtime.Options.Port, configuration[LocalMcpSettingsStore.PortKey] is not null);
    }

    public Uri? BaseAddress => Volatile.Read(ref host)?.BaseAddress;

    public LocalHubEndpointSettings Read()
    {
        var running = Volatile.Read(ref host);
        var saved = Volatile.Read(ref configured);
        return new(saved.Port, McpServerOptions.DefaultPort, running?.ListenAddress.Port,
            running is not null, running?.BaseAddress.AbsoluteUri, saved.PortFromFile)
        {
            Enabled = enabled, BindAddress = saved.Address, ActiveBindAddress = running?.ListenAddress.Host
        };
    }

    private async Task ListenAsync(string address, int port, CancellationToken ct)
    {
        runtime.Options.BindAddress = address;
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
                await ListenAsync(configured.Address, configured.Port, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (configured.Port != 0 && ex is not OperationCanceledException)
            {
                logger.LogWarning(ex,
                    "[LocalMcp] 固定端口 {Port} 无法监听，本次启动退回系统分配端口；可在「MCP 共享」中修改端口。",
                    configured.Port);
                await ListenAsync(configured.Address, 0, ct).ConfigureAwait(false);
            }
        }
        finally { gate.Release(); }
    }

    public async Task<LocalHubEndpointSettings> UpdateEndpointAsync(int port, string? bindAddress, CancellationToken ct)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "端口必须在 1–65535 之间。");
        if (bindAddress is not null && !McpServerOptions.IsSupportedBindAddress(bindAddress))
            throw new ArgumentOutOfRangeException(nameof(bindAddress), "监听 IP 请选择 127.0.0.1 或 0.0.0.0。");

        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!enabled) throw new InvalidOperationException("本机 MCP 已禁用，请先启用服务再修改监听设置。");
            if (host is null) throw new InvalidOperationException("本机 MCP 已停止，请先启动服务再修改监听设置。");
            // A configured port of zero or a startup fallback must roll back to the actual address.
            var previous = host.ListenAddress;
            bindAddress ??= previous.Host;
            if (port == previous.Port && bindAddress == previous.Host) return Read();

            try
            {
                await StopHostAsync().ConfigureAwait(false);
                await ListenAsync(bindAddress, port, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await RestoreAsync(previous).ConfigureAwait(false);
                if (ex is OperationCanceledException) throw;
                var status = BaseAddress is { } address ? $"当前监听端口为 {address.Port}。" : "服务恢复失败，请重启本机 MCP。";
                throw new InvalidOperationException($"无法监听 {bindAddress}:{port}，端口可能已被其他程序占用。{status}", ex);
            }

            try
            {
                await LocalMcpSettingsStore.WriteEndpointAsync(paths, port, bindAddress, ct).ConfigureAwait(false);
            }
            catch
            {
                try { await StopHostAsync().ConfigureAwait(false); }
                finally { await RestoreAsync(previous).ConfigureAwait(false); }
                throw;
            }

            // The configuration provider reloads asynchronously. Report the committed value immediately.
            Volatile.Write(ref configured, new(bindAddress, port, true));
            logger.LogInformation("[LocalMcp] 监听地址已改为 {Address}:{Port} 并写入 {File}", bindAddress, port,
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

    private async Task RestoreAsync(Uri previous)
    {
        try
        {
            await ListenAsync(previous.Host, previous.Port, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[LocalMcp] 恢复原监听地址 {Address} 失败。", previous);
            try { await ListenAsync(previous.Host, 0, CancellationToken.None).ConfigureAwait(false); }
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
        services.AddSingleton(sp => new McpServerRuntime(ReadOptions(config, sp.GetRequiredService<ILogger<LocalMcpService>>()),
            sp.GetRequiredService<ExternalAgentBindingStore>(), sp.GetRequiredService<ExternalHubTools>().Handlers()));
        var enabled = config.GetValue("Enabled", true);
        services.AddSingleton(sp => new LocalMcpService(sp.GetRequiredService<McpServerRuntime>(),
            sp.GetRequiredService<IConfiguration>(), paths, sp.GetRequiredService<ILogger<LocalMcpService>>(), enabled));
        services.AddSingleton<ILocalHubAddress>(sp => sp.GetRequiredService<LocalMcpService>());
        services.AddSingleton<ILocalHubSettings>(sp => sp.GetRequiredService<LocalMcpService>());
        if (enabled)
            services.AddHostedService(sp => sp.GetRequiredService<LocalMcpService>());
    }

    internal static McpServerOptions ReadOptions(IConfiguration config, ILogger logger)
    {
        var networks = config.GetSection("AllowedCidrs");
        if (networks.Value is not null)
            throw new InvalidOperationException("Pudding:LocalMcp:AllowedCidrs 必须是 IPv4 网段数组。");
        var address = config["BindAddress"] ?? McpServerOptions.LoopbackBindAddress;
        if (!McpServerOptions.IsSupportedBindAddress(address))
        {
            logger.LogWarning("[LocalMcp] 监听 IP 配置无效，已限制为仅本机访问。");
            address = McpServerOptions.LoopbackBindAddress;
        }
        return new()
        {
            BindAddress = address,
            AllowedCidrs = networks.Get<string[]>() ?? [],
            Port = config.GetValue<int?>("Port") ?? McpServerOptions.DefaultPort,
            ProgressHeartbeatInterval = TimeSpan.FromSeconds(config.GetValue("HeartbeatSeconds", 5))
        };
    }

    private sealed class StudioContact(StudioCliCatalog catalog, AgentMainSessionResolver sessions) : ILocalHubContact
    {
        public async Task<string?> DriverAsync(string workspace, string actor, string agent, CancellationToken ct) =>
            (await catalog.ContactAsync(workspace, actor, agent, sessions, ct))?.Driver;
    }
}
