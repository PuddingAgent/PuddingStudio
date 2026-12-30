using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Orchestration;
using PuddingPlatform.Services.Orchestration;

namespace PuddingPlatform;

public static class OrchestrationModule
{
    public static IServiceCollection AddAgentOrchestrationModule(this IServiceCollection services)
    {
        // ── Agent Orchestration V2 contracts + persistence（ADR-070）──
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAgentOrchestrationComponentRegistry>(
            AgentOrchestrationComponentRegistry.Default);
        services.TryAddSingleton<AgentOrchestrationGraphCompiler>();
        services.TryAddSingleton<AgentOrchestrationCommittedEventSignal>();
        services.TryAddSingleton<IAgentOrchestrationCommittedEventSignal>(sp =>
            sp.GetRequiredService<AgentOrchestrationCommittedEventSignal>());
        services.TryAddSingleton<SqliteAgentOrchestrationStore>();
        services.TryAddSingleton<IAgentOrchestrationStore>(sp =>
            sp.GetRequiredService<SqliteAgentOrchestrationStore>());
        services.TryAddSingleton<IAgentOrchestrationQueryStore>(sp =>
            sp.GetRequiredService<SqliteAgentOrchestrationStore>());
        services.TryAddSingleton<AgentOrchestrationEventFollower>();
        services.TryAddSingleton<AgentOrchestrationAuthoringService>();
        services.TryAddSingleton<AgentOrchestrationHttpHookService>();
        services.TryAddSingleton<AgentOrchestrationManualRunService>();
        return services;
    }
}
