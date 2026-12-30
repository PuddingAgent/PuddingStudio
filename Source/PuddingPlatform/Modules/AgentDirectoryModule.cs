using PuddingAgents.Contracts;
using PuddingCode.Abstractions;
using PuddingCode.Agents;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingModels.Contracts;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentWork;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Configuration;
using PuddingPlatform.Services.Tasks;
using PuddingPlatform.Services.Tools;
using PuddingTools.Contracts;

namespace PuddingPlatform;

public static class AgentDirectoryModule
{
    public static IServiceCollection AddAgentDirectoryModule(this IServiceCollection services)
    {
        // ── DB 种子服务（启动时从 default-data/ 导入配置到 DB）──
        services.AddSingleton<DataSeedService>();
        // ── Agent 模板文件服务（模板 manifest 读写 + 头像解析）──
        services.AddSingleton(sp => new AgentTemplateFileService(
            sp.GetRequiredService<PuddingDataPaths>(),
            sp.GetRequiredService<AgentAvatarCatalog>(),
            sp.GetRequiredService<ILogger<AgentTemplateFileService>>(),
            Path.Combine(AppContext.BaseDirectory, "default-data", "agent-template-presets")));
        // ── Hermes 基准试题文件服务（运行配置 JSON 读写）──
        services.AddSingleton<BenchmarkCaseCatalogService>();
        services.AddSingleton<BenchmarkCaseFileService>();
        services.AddSingleton<BenchmarkWorkspaceSeedService>();
        services.AddSingleton<BenchmarkRunService>();
        services.AddScoped<BenchmarkEvaluationService>();
        // ── Workspace Agent 实例配置与运行目录写入权威 ──
        services.AddSingleton<WorkspaceAgentFileService>();
        services.AddHttpContextAccessor();
        services.AddSingleton<AgentModelPolicyApiFactory>();
        services.AddSingleton<IAgentModelPolicyAuthorization, ManagementModelPolicyAuthorization>();
        services.AddSingleton<IAgentModelPolicyStore>(sp => sp.GetRequiredService<WorkspaceAgentFileService>());
        // ── PA-02 I0 借用目录：无 Work/预算的只读查询 ──
        services.AddSingleton<IAgentDirectoryStore>(sp => new WorkspaceAgentDirectoryStore(
            sp.GetRequiredService<WorkspaceAgentFileService>(), sp.GetRequiredService<PuddingCode.Configuration.PuddingDataPaths>()));
        services.AddSingleton<AgentDirectoryApiFactory>();
        // ── PA-05B 工具目录查询：真实 catalog 只读适配，无执行入口 ──
        services.AddSingleton<IToolCatalogSource>(sp =>
            new PuddingToolCatalogAdapter(sp.GetRequiredService<PuddingCode.Tools.IPuddingToolCatalogService>()));

        // ── PA-02 I2 Work Observe/Cancel（canonical 控制入口）──
        services.AddSingleton<IAgentWorkControlBackend, CanonicalAgentWorkControlBackend>();
        services.AddSingleton<AgentWorkControlApiFactory>();
        services.AddSingleton<IAgentAuthoringBackend>(sp => new WorkspaceAgentAuthoringBackend(
            sp.GetRequiredService<WorkspaceAgentFileService>(), sp.GetRequiredService<PuddingCode.Configuration.PuddingDataPaths>()));
        services.AddSingleton<AgentFactoryApiFactory>();
        return services;
    }

    public static IServiceCollection AddAgentConfiguration(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<TaskGateOptions>().Bind(configuration.GetSection("TaskGates"));
        services.AddTaskGateWorker();
        services.AddSingleton<PuddingAgentConfiguration.Contracts.IAgentConfigurationStore>(sp =>
            sp.GetRequiredService<WorkspaceAgentFileService>());
        services.AddSingleton<AgentConfigurationApiFactory>();
        // /effort 命令的窄写入端口：与聊天面板下拉共用同一份 Agent 配置，
        // 避免「命令一套、面板一套」两头并行。
        services.AddSingleton<PuddingCode.Platform.IAgentReasoningEffortStore>(sp =>
            new WorkspaceAgentReasoningEffortStore(sp.GetRequiredService<WorkspaceAgentFileService>()));
        services.AddSingleton<IWorkspaceAgentCatalog>(sp => sp.GetRequiredService<WorkspaceAgentFileService>());
        services.AddSingleton<IAgentMainSessionBinder>(sp =>
            sp.GetRequiredService<WorkspaceAgentFileService>());
        services.AddSingleton<IAgentChannelBinder>(sp =>
            sp.GetRequiredService<WorkspaceAgentFileService>());
        services.AddSingleton<ChannelConfigurationFileService>();
        services.AddDataProtection();
        services.AddSingleton<ChannelDevelopmentTrust>();
        return services;
    }

    public static IServiceCollection AddAgentRoster(this IServiceCollection services)
    {
        services.AddSingleton<IAgentSelfMaintenanceService>(
            sp => sp.GetRequiredService<WorkspaceAgentFileService>());
        services.AddSingleton<IWorkspaceAgentQueryService, WorkspaceAgentQueryServiceAdapter>();
        services.AddSingleton<IAgentRosterProvider, WorkspaceAgentRosterProvider>();
        return services;
    }

    public static IServiceCollection AddAgentProfiles(this IServiceCollection services)
    {
        // ── 遗留 DB-backed Template/LLM 服务（逐步废弃）────────────────────
        services.AddSingleton<AgentTemplateProvider>();
        services.AddSingleton<IAgentTemplateProvider>(sp => sp.GetRequiredService<AgentTemplateProvider>());
        services.AddSingleton<IWorkspaceProfileProvider>(sp => sp.GetRequiredService<AgentTemplateProvider>());
        services.AddSingleton<AgentLLMConfigResolver>();
        services.AddSingleton<ILLMConfigResolver>(sp => sp.GetRequiredService<AgentLLMConfigResolver>());
        services.AddScoped<AgentRuntimeProfileResolver>();
        services.AddScoped<IAgentRuntimeProfileResolver>(sp => sp.GetRequiredService<AgentRuntimeProfileResolver>());
        services.AddScoped<IContextCapacityResolver, ContextCapacityResolver>();
        return services;
    }

    public static IServiceCollection AddAgentWorkPorts(this IServiceCollection services)
    {
        PuddingPlatform.Services.AgentWork.AgentWorkServiceCollectionExtensions.AddAgentWorkApi(services);
        services.AddSingleton<Pudding.ToolPlugins.Contracts.IPluginAgentApiLeaseFactory, PuddingPlatform.Services.Plugins.PluginAgentApiLeaseFactory>();
        return services;
    }
}
