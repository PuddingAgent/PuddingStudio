using PuddingAgent.Connectors;
using PuddingAgent.Services;
using PuddingCode.Platform;

namespace PuddingStudio.Api;

public static class ChannelsModule
{
    public static IServiceCollection AddChannelSubmitGuard(this IServiceCollection services)
    {
            services.AddScoped<ISubmitTurnHandler, DingTalkSubmitGuard>();
        return services;
    }

    public static IServiceCollection AddFeishuMapping(this IServiceCollection services)
    {
        services.AddSingleton<FeishuInboundMessageMapper>();
        return services;
    }

    public static IServiceCollection AddScreenCapture(this IServiceCollection services)
    {
        // ── 屏幕采集后端（screen_capture 工具的自用能力：多屏 / 区域 / 窗口截图）──────
        services.AddSingleton<PuddingHost.ScreenCapture.IScreenCaptureBackend, PuddingHost.ScreenCapture.WindowsScreenCaptureBackend>();
        return services;
    }

    public static IServiceCollection AddComputerServices(this IServiceCollection services)
    {
        services.AddSingleton<PuddingComputer.Connection.IComputerWorker, PuddingComputer.Connection.ComputerWorkerProcess>();
        services.AddSingleton<PuddingComputer.Connection.ComputerWindowSession>();
        return services;
    }

    public static IServiceCollection AddChannelConnectors(this IServiceCollection services)
    {
        // ── 飞书连接器（从 Agent manifest 动态创建；一个 Agent 一个机器人）──────
        services.AddSingleton<FeishuTtsDeliveryService>();
        services.AddSingleton<FeishuImageUploadPreparationService>();
        services.AddSingleton<FeishuConnectorFactory>();
        services.AddSingleton<SlackConnectorFactory>();
        services.AddHostedService<DingTalkGroupChannel>();
        return services;
    }
}
