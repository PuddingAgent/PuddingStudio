using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Observability;
using PuddingCode.Orchestration;
using PuddingCode.Pipelines;
using PuddingCode.Runtime;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Observability;
using PuddingRuntime.Services.Orchestration;
using PuddingRuntime.Services.Pipelines;

namespace PuddingRuntime;

public static class OrchestrationModule
{
    internal static IEnumerable<ServiceDescriptor> InvocationServices =>
    [
        ServiceDescriptor.Singleton<IExecutionProgressRegistry, ExecutionProgressRegistry>(),
        ServiceDescriptor.Singleton<ISubAgentInvocationService, SubAgentInvocationService>()
    ];

    public static IServiceCollection AddOrchestrationExecutors(this IServiceCollection services, bool appendExecutors = false)
    {
        // Both entry points share a single durable worker and one executor per node kind.
        var executors = new[]
        {
            ServiceDescriptor.Singleton<IAgentOrchestrationNodeExecutor, SubAgentOrchestrationNodeExecutor>(),
            ServiceDescriptor.Singleton<IAgentOrchestrationNodeExecutor, ImageGenerateOrchestrationNodeExecutor>(),
            ServiceDescriptor.Singleton<IAgentOrchestrationNodeExecutor, ImagePreviewOrchestrationNodeExecutor>()
        };
        if (appendExecutors)
            services.Add(executors);
        else
            services.TryAddEnumerable(executors);
        services.AddHostedService<AgentOrchestrationWorkerService>();
        return services;
    }

    public static IServiceCollection AddWorkflowExecution(this IServiceCollection services)
    {
        services.TryAddSingleton<RuntimeTaskPipelineNodeAgentRunner>();
        services.TryAddSingleton<ITaskPipelineNodeAgentRunner>(sp => sp.GetRequiredService<RuntimeTaskPipelineNodeAgentRunner>());
        services.TryAddSingleton<IWorkflowNodeTurnExecutor>(sp => sp.GetRequiredService<RuntimeTaskPipelineNodeAgentRunner>());
        return services;
    }

    public static IServiceCollection AddSubAgentRuntime(this IServiceCollection services)
    {
        services.TryAdd(InvocationServices);
        services.AddDesignCouncil();
        services.AddSingleton<IRuntimeTraceAccessor, AmbientRuntimeTraceAccessor>();
        return services;
    }

    internal static IServiceCollection AddDesignCouncil(this IServiceCollection services)
    {
        services.TryAddSingleton<DesignCouncilRunStateMachine>();
        services.TryAddSingleton<ISubAgentOrchestrationRunStore, InMemorySubAgentOrchestrationRunStore>();
        services.TryAddSingleton<IDesignCouncilRuntimeService, DesignCouncilRuntimeService>();
        return services;
    }
}
