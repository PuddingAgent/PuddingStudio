using PuddingCode.Goals;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Goals;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform;

public static class TaskSchedulingModule
{
    public static IServiceCollection AddTaskSchedulingModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<TaskGoalDispatchTransactionStore>();
        services.AddSingleton<ITaskGoalDispatchTransactionStore>(sp =>
            sp.GetRequiredService<TaskGoalDispatchTransactionStore>());
        services.AddSingleton<TaskAutoDispatchEvaluator>();
        services.AddSingleton<ITaskAutoDispatchEvaluator>(sp =>
            sp.GetRequiredService<TaskAutoDispatchEvaluator>());
        services.AddSingleton<TaskBacklogRefinementEvaluator>();
        services.AddSingleton<ITaskBacklogRefinementEvaluator>(sp =>
            sp.GetRequiredService<TaskBacklogRefinementEvaluator>());
        services.AddSingleton<TaskBacklogRefinementStore>();
        services.AddSingleton<ITaskBacklogRefinementStore>(sp =>
            sp.GetRequiredService<TaskBacklogRefinementStore>());
        services.AddSingleton<TaskExecutionTracker>();
        services.AddSingleton<ITaskExecutionTracker>(sp =>
            sp.GetRequiredService<TaskExecutionTracker>());
        services.AddSingleton<TaskExecutionRepairCoordinator>();
        services.AddSingleton<ITaskExecutionRepairCoordinator>(sp =>
            sp.GetRequiredService<TaskExecutionRepairCoordinator>());
        services.AddSingleton<TaskSchedulerIntentStore>();
        services.AddSingleton<ITaskSchedulerIntentStore>(sp =>
            sp.GetRequiredService<TaskSchedulerIntentStore>());
        services.AddOptions<PuddingPlatform.Services.Tasks.CompletionSettlementOptions>()
            .Bind(configuration.GetSection(PuddingPlatform.Services.Tasks.CompletionSettlementOptions.SectionName));
        services.AddSingleton<PuddingPlatform.Services.Tasks.TaskCompletionSettlementService>();

        // P0 Scheduler 事件驱动层：durable intent 队列 + 账本尾桥 + 事件驱动协调器

        services.AddSingleton<TaskAutoDispatchStarter>();
        services.AddSingleton<ITaskAutoDispatchStarter>(sp =>
            sp.GetRequiredService<TaskAutoDispatchStarter>());
        // 调度决策 durable 持久化（task_scheduler_decisions；ScanRunner 三写点共享）
        services.AddSingleton<TaskSchedulerDecisionStore>();
        // Scan Run 持久化审计（task_scheduler_scan_runs；ScanRunner §7.2 写入顺序 + worker 启动恢复）
        services.AddSingleton<TaskSchedulerScanRunStore>();
        // Intent 结算 outcome durable 持久化（task_scheduler_intent_outcomes；事件驱动 Coordinator 专用）
        services.AddSingleton<TaskSchedulerIntentOutcomeStore>();
        services.AddSingleton<ITaskSchedulerIntentOutcomeStore>(sp =>
            sp.GetRequiredService<TaskSchedulerIntentOutcomeStore>());
        services.AddSingleton<TaskAutoDispatchScanRunner>();
        services.AddSingleton<TaskSchedulerControlService>();
        services.AddHostedService<TaskAutoDispatchWorker>();
        services.AddOptions<HouseInspectionScheduleOptions>()
            .Bind(configuration.GetSection(HouseInspectionScheduleOptions.SectionName));
        services.AddSingleton<WorkspaceScheduleService>();
        services.AddHostedService<WorkspaceAutomationScheduleWorker>();
        services.AddHostedService<TaskEventLedgerTailBridge>();
        services.AddHostedService<TaskSchedulingCoordinator>();
        return services;
    }

    public static IServiceCollection AddStageRouting(this IServiceCollection services)
    {
        services.AddSingleton<StageModelRouter>();
        services.AddSingleton<IStageAgents, StageAgents>();
        return services;
    }

    public static IServiceCollection AddTaskDispatch(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IStageExecution, StageExecution>();
        services.AddHostedService<StageAutonomousSchedulerWorker>();
        services.AddSingleton<WorkspaceTaskAdminService>();
        services.AddSingleton<IWorkspaceTaskAdminService>(sp => sp.GetRequiredService<WorkspaceTaskAdminService>());
        services.AddSingleton<TaskGoalLaunchService>();
        services.AddSingleton<ITaskGoalLaunchService>(sp => sp.GetRequiredService<TaskGoalLaunchService>());
        // 「Agent 自主恢复 Goal」（goal_resume 工具；归属/熔断证据/epoch 配额三道 fail-closed 闸门
        // 见 GoalResumeService）。goal_resume 工具由统一 Tool Registry 按 Singleton 托管，
        // Singleton 保留 epoch 台账；GoalResumeService 每次调用创建 scope 解析 scoped Goal 服务。
        services.AddSingleton<GoalResumeService>();
        services.AddSingleton<IGoalResumeService>(sp => sp.GetRequiredService<GoalResumeService>());
        // 「Agent 自主开始/停止/取消 Goal」（goal_start / goal_pause / goal_cancel 工具）。
        // 与 GoalResumeService 同构：Singleton 工具持有桥，每次调用创建 scope 解析 scoped 的
        // IGoalCommandService（避免 captive dependency）；只复用 canonical /goal 命令路径。
        // 权能边界：Extend（延长额度）/Policy/Clear 属人工入口，刻意不注册为 Agent 工具。
        services.AddSingleton<GoalLifecycleService>();
        services.AddSingleton<IGoalLifecycleService>(sp => sp.GetRequiredService<GoalLifecycleService>());
        services.Configure<WorkspaceTaskFeatureOptions>(_ => { });
        // Task Dispatch Outbox + Dispatcher（TB-05：手工派发闭环）
        services.AddScoped<TaskDispatchOutboxStore>();
        services.AddSingleton<IWorkAdmissionFence, ManualAlwaysAllowFence>();
        services.Configure<TaskDispatcherOptions>(configuration.GetSection("TaskDispatcher"));
        services.AddSingleton<TaskDispatchProcessor>();
        services.AddScoped<TaskLaunchService>();
        services.AddHostedService<TaskDispatcher>();
        services.AddHostedService<TaskCrewReclaimer>();
        return services;
    }
}
