using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Abstractions;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Events;
using PuddingRuntime.Services.Hooks;
using PuddingRuntime.Services.Messaging;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntime;

public static class EventingModule
{
    internal static ServiceDescriptor HookPublisherBinding =>
        ServiceDescriptor.Singleton<IHookPublisher, HookPublisher>();

    public static IServiceCollection AddRuntimeEvents(this IServiceCollection services)
    {
        // ── 流式事件总线（可观测性基础设施）────────────────────────────
        services.AddSingleton<StreamingEventBus>();
        services.AddSingleton<IStreamingEventBus>(sp => sp.GetRequiredService<StreamingEventBus>());
        services.AddSingleton<SseEventForwarder>();

        // ── 内部事件系统（ADR-016 V3：纯管道架构）─────────────────────
        // 事件系统只依赖 IEventHandler 接口，不感知 Cron/Connector/Agent 等外部系统。

        // 核心管道组件
        services.AddSingleton<EventPreprocessor>();
        services.AddSingleton<IEventPreprocessor>(sp => sp.GetRequiredService<EventPreprocessor>());
        return services;
    }

    public static IServiceCollection AddInternalEvents(this IServiceCollection services)
    {
        // 事件总线（进程内 pub/sub）
        services.AddSingleton<InternalEventBus>();
        services.AddSingleton<IInternalEventBus>(sp => sp.GetRequiredService<InternalEventBus>());
        services.Add(HookPublisherBinding);
        return services;
    }

    public static IServiceCollection AddIdleDetection(this IServiceCollection services)
    {
        services.AddSingleton<IdleDetector>();
        services.AddSingleton<IIdleDetector>(sp => sp.GetRequiredService<IdleDetector>());
        services.AddHostedService(sp => sp.GetRequiredService<IdleDetector>());

        // ── 主动心跳系统（空闲驱动 + 多 Agent 队列 + 尽力模式 + 哲学引导）────
        services.AddSingleton<AgentWakeQueue>();
        return services;
    }

    public static IServiceCollection AddMessageDelivery(this IServiceCollection services)
    {
        services.AddSingleton<MessageDeliveryDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<MessageDeliveryDispatcher>());
        return services;
    }

    public static IServiceCollection AddEventSubscriptions(this IServiceCollection services)
    {
        // 订阅管理
        services.AddPuddingAgentTool<EventSubscriptionTool>();
        services.AddSingleton<IEventSubscriptionTool>(sp => sp.GetRequiredService<EventSubscriptionTool>());
        return services;
    }
}
