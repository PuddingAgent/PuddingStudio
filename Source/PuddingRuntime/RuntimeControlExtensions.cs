using Microsoft.Extensions.DependencyInjection.Extensions;
using Pudding.ToolPlugins.Runtime;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Plugins;

namespace PuddingRuntime;

public static class RuntimeControlExtensions
{
    // Resolve the existing singletons so the API and agent loop see the same sessions and cancellation state.
    public static IServiceCollection AddRuntimeControlPorts(this IServiceCollection services)
    {
        services.TryAddSingleton<IRuntimeDispatch>(sp => sp.GetRequiredService<AgentExecutionService>());
        services.TryAddSingleton<IRuntimeSessionControl>(sp => sp.GetRequiredService<AgentSessionManager>());
        services.TryAddSingleton<IRuntimeSessionStore>(sp => sp.GetRequiredService<InMemoryRuntimeSessionStore>());
        services.TryAddSingleton<IExecutionControl>(sp => sp.GetRequiredService<ExecutionControlRegistry>());
        services.TryAddSingleton<IResumeAnchorReader>(sp => sp.GetRequiredService<ExecutionJournal>());
        services.TryAddSingleton<INativeCapabilityExecutor>(sp => sp.GetRequiredService<NativeCapabilityExecutor>());
        services.TryAddSingleton<IPluginManifestCatalog>(sp => sp.GetRequiredService<PluginManifestCatalog>());
        services.TryAddSingleton<IPluginPackageInstaller>(sp => sp.GetRequiredService<PluginPackageInstaller>());
        services.TryAddSingleton<IPluginDiagnosticsReader>(sp => sp.GetRequiredService<PluginDiagnosticsReader>());
        services.TryAddSingleton<IExecutablePluginControl, ExecutablePluginControl>();
        return services;
    }
}
