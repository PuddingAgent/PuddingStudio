using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingAgentRuntimeBridge;
using PuddingCode.Abstractions;
using PuddingCode.Agents;
using PuddingCode.Configuration;
using PuddingCode.Observability;
using PuddingCode.Runtime;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Messaging;
using PuddingRuntime.Services.TaskPlanning;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntime;

public static class ExecutionModule
{
    internal static ServiceDescriptor ExecutionControlRegistry =>
        ServiceDescriptor.Singleton<ExecutionControlRegistry, ExecutionControlRegistry>();

    internal static ServiceDescriptor ExecutionSettings =>
        ServiceDescriptor.Singleton<IRuntimeExecutionConfigService, RuntimeExecutionConfigService>();

    public static IServiceCollection AddRuntimeExecutionSettings(this IServiceCollection services)
    {
        services.TryAdd(ExecutionSettings);
        return services;
    }

    public static IServiceCollection AddHostMetrics(this IServiceCollection services)
    {
        services.TryAddSingleton<IHostMetricsService, HostMetricsService>();
        return services;
    }

    public static IServiceCollection AddInvocationDispatch(this IServiceCollection services)
    {
        services.AddScoped<IAgentInvocationDispatchFactory, AgentInvocationDispatchFactory>();
        return services;
    }

    public static IServiceCollection AddRuntimeSessions(this IServiceCollection services)
    {
        services.AddScoped<ITaskDelegationPolicy, TaskDelegationPolicy>();
        services.AddSingleton<AgentSessionManager>();
        services.AddSingleton<InMemoryRuntimeSessionStore>();
        return services;
    }

    public static IServiceCollection AddExecutionControl(this IServiceCollection services)
    {
        services.AddSingleton<AgentExecutionGuardrails>();
        services.AddSingleton<AgentProfileProvider>();
        services.AddSingleton<IAgentWorkspaceGuard, AgentWorkspaceGuard>();
        services.Add(ExecutionControlRegistry);
        services.AddSingleton<IRuntimeControlService>(sp =>
        {
            var config = sp.GetRequiredService<PuddingDataPaths>();
            var fileConfigLoader = new PuddingFileConfigLoader(config);
            PuddingFuseConfig? fuseConfig = null;
            try
            {
                var sysConfig = fileConfigLoader.LoadSystemAsync().GetAwaiter().GetResult();
                fuseConfig = sysConfig.Config?.Runtime?.Fuse;
            }
            catch { /* use defaults */ }
            return new RuntimeControlService(
                sp.GetService<ILogger<RuntimeControlService>>(),
                maxErrorsInWindow: fuseConfig?.MaxErrorsInWindow,
                warningThreshold: fuseConfig?.WarningThreshold,
                windowSeconds: fuseConfig?.WindowSeconds,
                modeStateFilePath: config.SystemConfigFile("runtime-mode.json"));
        });
        services.AddHostedService<YoloSignalService>();
        return services;
    }

    public static IServiceCollection AddExecutionJournal(this IServiceCollection services)
    {
        services.AddSingleton<ExecutionJournal>();
        services.AddSingleton<CompletionPolicy>();
        return services;
    }

    public static IServiceCollection AddExecutionAdmission(this IServiceCollection services)
    {
        services.AddSingleton<IAgentExecutionStateRegistry, AgentExecutionStateRegistry>();
        services.AddSingleton<AgentExecutionAdmissionCoordinator>();
        return services;
    }

    public static IServiceCollection AddExecutionAvailability(this IServiceCollection services)
    {
        services.AddSingleton<IAgentExecutionAvailabilityProvider, DefaultAgentExecutionAvailabilityProvider>();
        return services;
    }

    public static IServiceCollection AddAgentExecution(this IServiceCollection services)
    {
        services.AddSingleton<SessionArchiver>();
        // 前端改进 #1：工具展示投影（presentation）——发射侧读工具自己声明的 Present（失败/未命中 ⇒ generic）。
        // 用工厂注册 Default，避免容器尝试注入未注册的 presenter 解析器 Func 而导致 Build 校验失败。
        services.TryAddSingleton<IToolPresentationProjector>(_ => ToolPresentationProjector.Default);
        services.TryAddSingleton<PuddingRuntime.Services.Diagnostics.CompactionDiagnosticJournal>();
        services.TryAddSingleton<PuddingCode.Platform.ICompactionHandoffJournal>(
            sp => sp.GetRequiredService<PuddingRuntime.Services.Diagnostics.CompactionDiagnosticJournal>());
        services.TryAddSingleton<PuddingCode.Platform.ICompactionSnapshotReader>(
            sp => sp.GetRequiredService<PuddingRuntime.Services.Diagnostics.CompactionDiagnosticJournal>());
        services.AddSingleton<AgentExecutionService>();
        return services;
    }

    public static IServiceCollection AddBuiltInBridge(this IServiceCollection services)
    {
        services.AddSingleton<BuiltInApiRuntimeBridgeFactory>();
        services.AddKeyedSingleton<IAgentRuntimeBridgeFactory<TurnExecutionContext>>("built-in",
            (sp, _) => sp.GetRequiredService<BuiltInApiRuntimeBridgeFactory>());
        return services;
    }

    public static IServiceCollection AddTurnExecution(this IServiceCollection services)
    {
        services.AddSingleton(sp => new TurnExecutorAdapter(
            sp.GetRequiredService<IAgentRuntimeBridgeFactory<TurnExecutionContext>>()));
        return services;
    }

    public static IServiceCollection AddRuntimeDispatch(this IServiceCollection services)
    {
        services.AddSingleton<IRuntimeAgentDispatcher, RuntimeAgentDispatcher>();
        return services;
    }
}
