using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntime;

public static class HooksModule
{
    public static IServiceCollection AddTelemetryHooks(this IServiceCollection services, IConfiguration? configuration)
    {
        services.AddSingleton<IAgentLoopHook, LoggingAgentLoopHook>();
        services.AddSingleton<IAgentLoopHook, HarnessTelemetryHook>();
        if (configuration?.GetValue<bool>(ModelCostFeedbackHook.EnabledKey, true) != false)
            services.AddSingleton<IAgentLoopHook, ModelCostFeedbackHook>();
        return services;
    }

    public static IServiceCollection AddContextHooks(this IServiceCollection services)
    {
        services.AddSingleton<IAgentLoopHook, ContextHandoffHook>();
        services.AddSingleton<IAgentLoopHook, TaskChecklistReminderHook>();
        services.AddSingleton<IAgentLoopHook, RuntimeMeterHook>();
        return services;
    }

    public static IServiceCollection AddEmbeddingHook(this IServiceCollection services)
    {
        services.AddSingleton<IAgentLoopHook, EmbeddingGenerationHook>();
        return services;
    }
}
