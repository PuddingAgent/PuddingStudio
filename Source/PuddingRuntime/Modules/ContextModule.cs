using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Agents;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services;
using PuddingRuntime.Services.TaskPlanning;

namespace PuddingRuntime;

public static class ContextModule
{
    internal static ServiceDescriptor SystemPromptBuilder =>
        ServiceDescriptor.Singleton<SystemPromptBuilder, SystemPromptBuilder>();

    internal static ServiceDescriptor FrozenVision =>
        ServiceDescriptor.Singleton<FrozenVisionContextAccessor, FrozenVisionContextAccessor>();

    public static IServiceCollection AddCompositionVersions(this IServiceCollection services)
    {
        services.TryAddSingleton<ICompositionVersionRegistry>(sp =>
            new PersistentCompositionVersionRegistry(
                sp.GetService<ICompositionStore>(),
                sp.GetService<ILogger<PersistentCompositionVersionRegistry>>()));
        return services;
    }

    public static IServiceCollection AddPersistentRecovery(this IServiceCollection services)
    {
        services.TryAddSingleton<CompositionRecoveryService>(sp => new CompositionRecoveryService(
            sp.GetRequiredService<AgentSessionManager>(),
            sp.GetService<ICompositionStore>(),
            sp.GetService<ILogger<CompositionRecoveryService>>(),
            // P0-5 缺陷修复：传入持久化注册表单例，RecoverAsync 同时恢复已持久化版本
            //（写穿从 max+1 继续）；若被覆盖为非 Persistent 实现则转型失败 → 版本恢复 no-op，工具恢复不受影响。
            sp.GetService<ICompositionVersionRegistry>() as PersistentCompositionVersionRegistry));
        // The product host does not call AddPuddingRuntime. Both execution and the
        // LLM client must share this accessor to carry the frozen vision route.
        services.TryAdd(FrozenVision);
        return services;
    }

    public static IServiceCollection AddHostContext(this IServiceCollection services, PuddingDataPaths dataPaths)
    {
        // ── 启动环境信息 ──
        services.AddSingleton(new StartupEnvironmentInfo(dataPaths));
        services.Add(SystemPromptBuilder);
        services.AddSingleton<ContextAssemblyStore>();
        return services;
    }

    public static IServiceCollection AddContextPipeline(this IServiceCollection services)
    {
        services.AddSingleton<ContextUsageSnapshotStore>();
        services.AddSingleton<IExecutionEnvironmentProvider, DefaultExecutionEnvironmentProvider>();
        services.AddSingleton<WorkspaceAgentsContextBuilder>();
        services.AddSingleton<TaskPlannerContextBuilder>();
        services.AddSingleton<ContextPipeline>();
        services.AddSingleton<AgentCompactionNotifier>();
        return services;
    }

    public static IServiceCollection AddCompaction(this IServiceCollection services)
    {
        services.AddSingleton<ContextCompactionOptions>();
        services.AddSingleton<AgentContextCompactionSummaryGenerator>();
        services.AddSingleton<ExtractiveContextCompactionSummaryGenerator>();
        services.AddSingleton<FlashContextCompactionSummaryGenerator>();
        services.AddSingleton<IContextCompactionSummaryGenerator, CompositeContextCompactionSummaryGenerator>();
        // 压缩协调器：per-session 单飞锁 + 冷却限流 + 历史失效回调。
        // 回调延迟解析 ContextWindowManager，避免 ContextCompactionService → CompactionCoordinator → ContextWindowManager 的构造期循环依赖。
        services.AddSingleton(sp => new CompactionCoordinator(
            onHistoryInvalidated: sid => sp.GetRequiredService<ContextWindowManager>().InvalidateHistory(sid)));
        services.AddSingleton<IContextCompactionService, ContextCompactionService>();
        return services;
    }

    public static IServiceCollection AddSessionExecution(this IServiceCollection services)
    {
        services.AddSingleton<ContextWindowManager>();
        services.AddHostedService<SessionCacheMaintenanceService>();
        // 压缩前冲洗（Pre-Compaction Flush）：压缩前用 Flash LLM 提取关键事实。
        // 此前该组合根未注册此服务，ContextWindowManager 静默跳过冲洗，
        // 导致压缩丢失用户偏好/项目事实。
        services.AddSingleton<PuddingCode.Runtime.IPreCompactionFlushService, PuddingRuntime.Services.PreCompactionFlushService>();
        services.AddSingleton<ISessionExecutionGate, SessionExecutionGate>();
        return services;
    }

    public static IServiceCollection AddPersona(
        this IServiceCollection services,
        IConfiguration configuration,
        PuddingDataPaths dataPaths)
    {
        // ── Agent Persona 文件读取器 ──
        services.AddSingleton(sp =>
        {
            var dataDir = configuration["Pudding:AgentPersonaDir"]
                ?? dataPaths.AgentTemplatesRoot;
            return new AgentPersonaFileProvider(dataDir,
                sp.GetRequiredService<ILogger<AgentPersonaFileProvider>>());
        });
        return services;
    }
}
