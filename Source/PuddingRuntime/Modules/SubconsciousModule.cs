using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Background;
using PuddingRuntime.Services.Hooks;
using PuddingRuntime.Services.Tools;
using System.Threading.Channels;

namespace PuddingRuntime;

public static class SubconsciousModule
{
    internal static IEnumerable<ServiceDescriptor> JobServices =>
    [
        ServiceDescriptor.Singleton<ISubconsciousDiagnosticLog, SubconsciousDiagnosticLog>(),
        ServiceDescriptor.Singleton<ISubconsciousRuntimeControl, SubconsciousRuntimeControlService>(),
        ServiceDescriptor.Singleton<SubconsciousJobScheduler, SubconsciousJobScheduler>()
    ];

    public static IServiceCollection AddUserPreferences(this IServiceCollection services)
    {
        services.AddSingleton<IUserPreferenceService, UserPreferenceService>();
        return services;
    }

    public static IServiceCollection AddMemoryQuality(this IServiceCollection services)
    {
        services.AddSingleton<MemoryQualityFilter>();
        return services;
    }

    public static IServiceCollection AddSubconsciousProcessing(this IServiceCollection services)
    {
        services.AddSingleton<ISubconsciousTextProcessingService, SubconsciousTextProcessingService>();
        return services;
    }

    public static IServiceCollection AddSubconsciousOptions(
        this IServiceCollection services,
        IConfiguration bootstrapConfiguration)
    {
        services.Configure<SubconsciousOptions>(
            bootstrapConfiguration.GetSection(SubconsciousOptions.SectionName));

        // ── SessionChunkVectors 存量回填 job（WP-L2d，默认关闭）─────────────
        services.Configure<SessionChunkBackfillOptions>(
            bootstrapConfiguration.GetSection(SessionChunkBackfillOptions.SectionName));
        if (bootstrapConfiguration.GetValue<bool>(
                $"{SessionChunkBackfillOptions.SectionName}:{nameof(SessionChunkBackfillOptions.Enabled)}"))
        {
            services.AddHostedService<SessionChunkBackfillService>();
        }
        return services;
    }

    public static IServiceCollection AddConsolidationChannel(this IServiceCollection services)
    {
        // ── 潜意识记忆系统（阶段 2：LLM 抽取与后台整合）────────────────
        var subconsciousChannel = Channel.CreateUnbounded<ConsolidationJob>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });
        services.AddSingleton(subconsciousChannel);
        return services;
    }

    public static IServiceCollection AddSubconsciousRecall(this IServiceCollection services)
    {
        services.AddSingleton<SubconsciousRecallPipeline>();
        return services;
    }

    public static IServiceCollection AddSubconsciousWorkers(
        this IServiceCollection services,
        bool enableLegacyConsolidationHook,
        bool enableWorker)
    {
        if (enableLegacyConsolidationHook)
        {
            services.AddSingleton<SubconsciousConsolidationHook>();
            services.AddSingleton<IAgentLoopHook>(sp => sp.GetRequiredService<SubconsciousConsolidationHook>());
        }
        if (enableWorker)
        {
            services.AddHostedService<SubconsciousWorkerService>();
        }
        return services;
    }

    public static IServiceCollection AddSubconsciousDiagnostics(this IServiceCollection services)
    {
        services.AddOptions<SubconsciousDiagnosticLogOptions>();
        services.Add(JobServices);
        return services;
    }

    public static IServiceCollection AddMemoryMaintenance(this IServiceCollection services)
    {
        services.TryAddSingleton<MemoryMaintenancePlanValidator>();
        services.TryAddSingleton<MemoryWriteCommandValidator>();
        services.TryAddSingleton<IMemoryWriteCoordinator, MemoryWriteCoordinator>();
        services.TryAddSingleton<SubconsciousPlanGenerationService>();
        services.TryAddSingleton<MemoryWikiPageUpdateService>();
        services.TryAddSingleton<WikiPageWriteEntry>();
        return services;
    }

    public static IServiceCollection AddSessionMaintenance(this IServiceCollection services)
    {
        // Lifecycle hook subscriber: session.compressed -> durable subconscious job.
        // EventIngressBridge deliberately skips hook lifecycle events, so this
        // subscriber is the single owner of memory-maintenance enqueueing.
        services.AddHostedService<SessionCompressedMemoryMaintenanceHook>();
        return services;
    }
}
