using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingHost.RealtimeDesktop;
using PuddingRealtimeAgent;

namespace PuddingStudio.Api;

public static class RealtimeDesktopModule
{
    public static IServiceCollection AddRealtimeDesktopModule(this IServiceCollection services, IConfiguration configuration)
    {
        // ── S5/M2 实时桌面助手单窗口文字原型（纯 BCL 叶子组件 PuddingRealtimeAgent）──
        // 默认关闭（RealtimeDesktopAgent:Enabled=false）：未显式开启时零观察/审批/模型调用。
        services.Configure<RealtimeDesktopAgentOptions>(
            configuration.GetSection(RealtimeDesktopAgentOptions.SectionName));
        services.TryAddSingleton<IWindowWriteLock, WindowWriteLockRegistry>();
        services.TryAddSingleton<IRealtimeLlmGatewayFactory, ConfiguredResponsesLlmGatewayFactory>();
        services.TryAddSingleton<IRealtimeDesktopSpeechRecognizerFactory, PlatformRealtimeDesktopSpeechRecognizerFactory>();
        services.TryAddSingleton<IRealtimeReadOnlyFrameSourceFactory, ProcessReadOnlyWindowFrameSourceFactory>();
        services.AddSingleton<IRealtimeDesktopPrototypeService, RealtimeDesktopPrototypeService>();
        services.AddSingleton<IRealtimeDesktopSessionHub, RealtimeDesktopSessionHub>();
        return services;
    }
}
