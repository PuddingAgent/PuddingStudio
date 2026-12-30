using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Abstractions;
using PuddingCode.Platform;

namespace PuddingAgent.P2P;

/// <summary>旧直连消息仍调用宿主原有的执行入口。此适配器不引用 Runtime。</summary>
public delegate Task<RuntimeDispatchResult> LegacyPeerDispatch(RuntimeDispatchRequest request, CancellationToken ct);

/// <summary>仅供历史直连协议使用。新节点走独立的 Node 控制面。</summary>
public static class LegacyPeerModule
{
    public static void AddLegacyPeerDiscovery(
        this IServiceCollection services,
        Func<IServiceProvider, LegacyPeerDispatch> dispatch)
    {
        services.AddSingleton<IP2pDiscoveryService, MdnsDiscoveryService>();
        services.AddSingleton(dispatch);
    }
}
