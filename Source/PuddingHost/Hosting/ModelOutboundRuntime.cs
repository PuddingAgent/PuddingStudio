using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using PuddingCode.Security;
using PuddingMcpHub;
using PuddingRuntime.Services;

namespace PuddingHost.Hosting;

/// <summary>服务商写入预检与三个模型连接池共享同一份宿主端口和网络配置。</summary>
internal static class ModelOutboundRuntime
{
    public static OutboundPolicyRuntime Create(IServiceProvider services)
    {
        var settings = services.GetRequiredService<IConfiguration>();
        var environment = services.GetRequiredService<IHostEnvironment>();
        var server = services.GetRequiredService<IServer>();
        var addresses = services.GetRequiredService<IPuddingServerAddressAccessor>();
        var hub = services.GetService<ILocalHubSettings>();
        var transport = services.GetRequiredService<DirectLlmTransportOptions>();
        var configuredUrls = services.GetRequiredService<PuddingHostOptions>().Urls
            .Concat((settings["urls"] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            .ToArray();

        int BootstrapPort() => settings.GetValue("Desktop:Bootstrap:HttpPort", 8199);
        int GuardianPort() => settings.GetValue("Desktop:Guardian:HttpPort", 8200);

        IReadOnlySet<int> ReservedPorts()
        {
            // 端口 0 要到监听之后才会确定。每次检查都合并实际绑定的所有端口。
            var ports = new HashSet<int>(OutboundPolicyRuntime.ManagementPorts) { BootstrapPort(), GuardianPort() };
            if (addresses.BaseAddress is { } core) ports.Add(core.Port);
            if (settings.GetValue<int?>("Desktop:Core:Port") is > 0 and int configuredPort)
                ports.Add(configuredPort);
            // 本机 MCP 可以在线重绑，也可能在启动时退回系统分配的端口。
            if (hub?.Read() is { Enabled: true } mcp)
            {
                ports.Add(mcp.Port);
                if (mcp.ActivePort is { } active) ports.Add(active);
            }
            var bound = server.Features.Get<IServerAddressesFeature>()?.Addresses;
            foreach (var url in configuredUrls.Concat(bound ?? []))
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Port > 0)
                    ports.Add(uri.Port);
            return ports;
        }

        int? DevelopmentFakeLlmPort()
        {
            if (!environment.IsDevelopment() && !environment.IsEnvironment("Testing")) return null;
            var port = addresses.BaseAddress?.Port;
            return port == BootstrapPort() || port == GuardianPort() ? null : port;
        }

        return new OutboundPolicyRuntime
        {
            LocalReservedPorts = ReservedPorts,
            DevelopmentFakeLlmPort = DevelopmentFakeLlmPort,
            TrustedProxyCidrs = transport.TrustedProxyCidrs.Select((value, index) =>
            {
                if (!System.Net.IPNetwork.TryParse(value, out var network))
                    throw new InvalidOperationException($"DirectLlm:Transport:TrustedProxyCidrs[{index}] 需要有效的 CIDR 网段。");
                return (network.BaseAddress, network.PrefixLength);
            }).ToArray(),
            Logger = services.GetRequiredService<ILogger<OutboundUrlSafetyPolicy>>()
        };
    }
}
