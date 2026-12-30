using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingAgent.Services;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Orchestration;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingCode.Skills;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Orchestration;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Reviews;
using PuddingPlatform.Services.ReleaseCenter;
using PuddingCode.Tasks;

namespace PuddingPlatform;

public static class WorkspaceModule
{
    public static IServiceCollection AddWorkspaceModule(this IServiceCollection services, IConfiguration configuration)
    {
        // ── Workspace 业务层 ──────────────────────────────────
        services.AddScoped<WorkspaceBusinessService>();
        services.AddSingleton<ArtifactStorage>();
        services.AddScoped<ArtifactCatalog>();
        services.AddScoped<ITaskArtifactPublisher, TaskArtifactPublisher>();

        // ── SKILL Hub 契约（进程内直连地基）：Scoped 与平台数据库上下文生命周期一致，
        //    避免 Singleton 捕获 scoped DbContext（captive dependency）；控制器改为请求 ISkillHubService，行为零变化。
        services.AddScoped<PuddingCode.Skills.ISkillHubService, PuddingPlatform.Services.SkillHubService>();
        // SKILL Hub feature flag（配置节 SkillHub）：供 skill_hub 工具（Singleton）无感注入开关。
        services.Configure<PuddingCode.Skills.SkillHubFeatureOptions>(
            configuration.GetSection(PuddingCode.Skills.SkillHubFeatureOptions.SectionName));
        services.AddSingleton<MinioStorageService>();
        services.AddSingleton<SessionEventHub>();
        services.AddSingleton<SessionStateManager>();
        services.AddSingleton<ISessionStateManager>(sp => sp.GetRequiredService<SessionStateManager>());
        services.AddSingleton<ISessionEventWriter>(sp => sp.GetRequiredService<SessionStateManager>());
        services.AddSingleton<ISessionEventStream, SessionEventStreamService>();
        services.AddSingleton<ISessionProjectionStore, SessionProjectionStore>();
        services.AddSingleton<StreamMetrics>();
        services.AddSingleton<ICommittedEventSignal, CommittedEventSignal>();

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

    public static IServiceCollection AddWorkflowQueue(this IServiceCollection services)
    {
        services.TryAddSingleton<IAgentSubscriptionStore, AgentSubscriptionStore>();
        services.TryAddSingleton<MessageFabricNodeAdapter>();
        services.TryAddSingleton<IWorkflowNodeTurnQueue, WorkflowNodeTurnQueue>();
        return services;
    }

    public static IServiceCollection AddWorkspaceAccess(
        this IServiceCollection services,
        IConfiguration configuration,
        PuddingDataPaths dataPaths)
    {
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, WorkspaceAuthorizationResultHandler>();
        services.AddAccountSecurity(configuration, dataPaths.DataRoot);
        services.AddSingleton<IReviewJobByGoalObjectiveReader>(sp => sp.GetRequiredService<ReviewJobStore>());
        services.AddSingleton<IReviewCompletionReader>(sp => sp.GetRequiredService<ReviewCompletionProjection>());
        return services;
    }

    public static IServiceCollection AddBootstrapServices(this IServiceCollection services, string stateFilePath)
    {
        services.AddSingleton<BootstrapStateService>(sp =>
            new BootstrapStateService(stateFilePath, sp.GetRequiredService<IConfiguration>()));

        // ── JSON 配置种子服务 ─────────────────────────────
        services.AddScoped<JsonConfigSeedService>();

        // ── Agent 头像服务（ADR-034 revised ─ JSON 内存目录）────
        services.AddSingleton<AgentAvatarCatalog>();
        services.AddSingleton<IAgentAvatarCatalog>(sp => sp.GetRequiredService<AgentAvatarCatalog>());
        return services;
    }
}
