using PuddingCode.Core;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Files;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.Tasks;
using PuddingPlatform.Services.Todo;

namespace PuddingPlatform;

public static class TaskManagementModule
{
    public static IServiceCollection AddTaskManagementModule(this IServiceCollection services, IConfiguration configuration)
    {
        // ── Repository pattern (EF Core → Repository → Service) ──
        services.AddScoped<IWorkspaceRepository, WorkspaceRepository>();
        services.AddSingleton<IWorkspaceProjectRootCache, WorkspaceProjectRootCache>();
        services.AddSingleton<IWorkspaceProjectRootResolver, WorkspaceProjectRootResolver>();
        services.AddSingleton<WorkspacePathValidator>();
        services.AddScoped<WorkspaceFileBrowserFactory>();
        services.AddScoped<WorkspaceGitReader>();
        services.AddSingleton<PuddingGit.IGitHubCommandExecutor, PuddingGit.GitHubCommandExecutor>();
        services.AddSingleton<PuddingGit.GitHubReader>();
        services.AddScoped<TaskGitHubIssues>();
        // Task Ledger（TB-02 SQLite Task Store）
        services.AddOptions<TaskCostOptions>().Bind(configuration.GetSection("TaskCosts"));
        services.AddSingleton<TaskCostGuard>();
        services.AddScoped<SqliteWorkspaceTaskStore>();
        services.AddScoped<ITaskStore>(sp => sp.GetRequiredService<SqliteWorkspaceTaskStore>());
        // Provider File 引用 Store（ADR-077 V3-S2b-1：llm_provider_file_refs 持久化地基）
        services.AddSingleton<SqliteProviderFileRefStore>();
        services.AddSingleton<IFileRefStore>(sp => sp.GetRequiredService<SqliteProviderFileRefStore>());
        // Agent 状态感知、单 Agent 自动工作槽与 Task 依赖（Auto 仍由 feature flag 默认关闭）。
        services.AddSingleton<AgentAvailabilityProjectionStore>();
        services.AddSingleton<IAgentAvailabilityProjectionStore>(sp =>
            sp.GetRequiredService<AgentAvailabilityProjectionStore>());
        services.AddSingleton<AgentExecutionReservationStore>();
        services.AddSingleton<IAgentExecutionReservationStore>(sp =>
            sp.GetRequiredService<AgentExecutionReservationStore>());
        services.AddSingleton<TaskDependencyStore>();
        services.AddSingleton<ITaskDependencyStore>(sp =>
            sp.GetRequiredService<TaskDependencyStore>());
        services.AddSingleton<TaskModuleStore>();
        services.AddSingleton<ITaskModuleStore>(sp =>
            sp.GetRequiredService<TaskModuleStore>());
        services.AddSingleton<TaskLabelStore>();
        services.AddSingleton<ITaskLabelStore>(sp =>
            sp.GetRequiredService<TaskLabelStore>());
        services.AddSingleton<TaskChecklistStore>();
        services.AddSingleton<ITaskChecklistStore>(sp =>
            sp.GetRequiredService<TaskChecklistStore>());
        services.AddSingleton<TaskMilestoneStore>();
        services.AddSingleton<ITaskMilestoneStore>(sp =>
            sp.GetRequiredService<TaskMilestoneStore>());
        services.AddSingleton<TaskSavedViewStore>();
        services.AddSingleton<ITaskSavedViewStore>(sp =>
            sp.GetRequiredService<TaskSavedViewStore>());
        services.AddScoped<TaskConversionService>();
        services.AddScoped<ITaskConversionService>(sp =>
            sp.GetRequiredService<TaskConversionService>());
        services.AddSingleton<IExecutionWindowResolver, ProviderModelExecutionWindowResolver>();
        services.AddOptions<TaskBoundGoalOptions>()
            .Bind(configuration.GetSection(TaskBoundGoalOptions.SectionName))
            .Validate(
                options => TaskBoundGoalOptions.Validate(options).Count == 0,
                "Invalid TaskBoundGoals configuration.")
            .ValidateOnStart();
        services.AddOptions<TaskAutoDispatchOptions>()
            .Bind(configuration.GetSection(TaskAutoDispatchOptions.SectionName))
            .ValidateOnStart();
        return services;
    }

    public static IServiceCollection AddTaskCommands(this IServiceCollection services)
    {
        // Task Command 服务（TB-03：状态机校验 + CAS + Assignment + AppendEvent 原子语义）
        services.AddScoped<TaskCommandService>();
        services.AddSingleton<TaskWatchFeed>();
        // Task Agent 命令服务（TB-06：ClaimAsync / ApplyDispositionAsync / ListMineAsync / GetAsync）。
        // task_* 原生工具由统一 Tool Registry 按 Singleton 托管，因此这里也必须是 Singleton。
        // 服务自身无请求态，只持有 Singleton DbContextFactory/Fence；每次调用都会创建并释放独立 DbContext。
        services.AddSingleton<TaskAgentCommandService>();
        services.AddSingleton<ITaskAgentCommandService>(sp => sp.GetRequiredService<TaskAgentCommandService>());
        // Todo 拆解存储（设计 2026-09-16 §3/§4，TD-1）。todo_* 工具由统一 Tool Registry 按 Singleton
        // 托管，因此这里也必须是 Singleton；服务无请求态，每次调用独立创建 DbContext。
        services.AddSingleton<TodoStore>();
        services.AddSingleton<ITodoStore>(sp => sp.GetRequiredService<TodoStore>());
        // Task Admin 命令服务（TB-09：管理者视角跨 Agent CRUD + 命令）。
        // 与 TaskAgentCommandService 同为 Singleton 工具消费；构造仅依赖 Singleton DbContextFactory。
        services.AddSingleton<ITaskDiscussion, TaskDiscussionService>();
        services.AddSingleton<ITaskImages, TaskImages>();
        services.AddSingleton<TaskCrewWorktrees>();
        services.AddSingleton<TaskCrewAgentService>();
        services.AddSingleton<ITaskCrewAgentService>(sp => sp.GetRequiredService<TaskCrewAgentService>());
        services.AddSingleton<IAgentManagementGrantChecker>(sp => sp.GetRequiredService<ITaskCrewAgentService>());
        services.AddSingleton<FleetStatusReader>();
        services.AddSingleton<IFleetStatusReader>(sp => sp.GetRequiredService<FleetStatusReader>());
        services.AddSingleton<IFleetTelemetryProvider>(sp => sp.GetRequiredService<FleetStatusReader>());
        services.AddSingleton<StageSettings>();
        services.AddSingleton<IStagePool, StagePool>();
        services.AddSingleton<TaskStageService>();
        services.AddSingleton<ITaskStageActions>(sp => sp.GetRequiredService<TaskStageService>());
        return services;
    }
}
