using PuddingCode.Abstractions;
using PuddingPlatform.Services;

namespace PuddingPlatform;

public static class SubAgentModule
{
    public static IServiceCollection AddSubAgentExecution(this IServiceCollection services)
    {
        services.AddSingleton<SubAgentManager>();
        services.AddSingleton<ISubAgentManager>(sp => sp.GetRequiredService<SubAgentManager>());
        services.AddSingleton<ISubAgentRunStore, FileSubAgentRunStore>();
        services.AddSingleton<ISubAgentDiagnosticsService, SubAgentDiagnosticsService>();
        services.AddHostedService<SubAgentConversationProjectionWorker>();
        // 持久池预热（S4 就绪门）。必须注册在投影 worker 之后：
        // 宿主按 DI 注册顺序依次调 StartAsync，预热要晚于中断恢复那一步开始——
        // busy 恢复必须看到已对账的 run（详见 AgentPoolWarmupService 注释与交付 RISKS）。
        // 预热本身只依赖 ISubAgentPool 的 Singleton 实例（启动时才解析，此时全部注册已完成）。
        services.AddHostedService<AgentPoolWarmupService>();
        return services;
    }

    public static IServiceCollection AddSubAgentPool(this IServiceCollection services)
    {
        services.AddSingleton<SubAgentPool>();
        services.AddSingleton<ISubAgentPool>(
            services => services.GetRequiredService<SubAgentPool>());
        return services;
    }
}
