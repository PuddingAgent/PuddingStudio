using PuddingCode.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using PuddingCode.Abstractions;
using PuddingCode.Agents;
using PuddingCode.Configuration;
using PuddingCode.Core;
using PuddingCode.Diagnostics;
using PuddingCode.Goals;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Orchestration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Scheduling;
using PuddingCode.Services;
using PuddingCode.Storage;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Diagnostics;
using PuddingPlatform.Services.StorageManagement;
using PuddingPlatform.Services.Conversation;
using PuddingPlatform.Services.Execution;
using PuddingPlatform.Services.ExecutionBudgets;
using PuddingExecutionResources.Contracts;
using PuddingModels;
using Pudding.Api.Contracts;
using PuddingReviews.Contracts;
using PuddingPlatform.Services.Reviews;
using PuddingPlatform.Services.Plugins;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Configuration;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.AgentPool;
using PuddingPlatform.Services.AgentWork;
using PuddingAgents.Contracts;
using PuddingPlatform.Services.Models;
using PuddingPlatform.Services.Tools;
using PuddingTools.Contracts;
using PuddingHost.Services;
using PuddingReviews;
using PuddingModels.Contracts;
using PuddingInvocationPipeline;
using PuddingEventing.Contracts;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Snapshot;
using PuddingCodeIntelligence;
using PuddingCodeIntelligence.Contracts;
using PuddingController.Services;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.MessageGateway;
using PuddingPlatform.Services.Mcp;
using PuddingPlatform.Services.Orchestration;
using PuddingPlatform.Services.Pipelines;
using PuddingCode.Pipelines;
using PuddingWorkspaceIsolation;
using PuddingWorkspaceIsolation.Contracts;
using PuddingPlatform.Services.ExternalApi;
using PuddingPlatform.Services.Goals;
using PuddingPlatform.Services.Security;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.TaskPlanning;
using PuddingPlatform.Services.Tasks;
using PuddingPlatform.Services.Todo;
using PuddingPlatform.Services.Files;
using PuddingController;
using PuddingController.Data;
using PuddingController.Services;
using PuddingRuntime;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Background;
using PuddingRuntime.Services.Events;
using PuddingRuntime.Services.Hooks;
using PuddingRuntime.Services.Messaging;
using PuddingRuntime.Services.Observability;
using PuddingRuntime.Services.Orchestration;
using PuddingRuntime.Services.Pipelines;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.SubAgents;
using PuddingRuntime.Services.Tools;
using PuddingRuntime.Services.TaskPlanning;
using PuddingMemoryEngine;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Services;
using PuddingAgent.P2P;
using PuddingFullTextIndex;
using PuddingFullTextIndex.Contracts;
using PuddingFullTextIndex.Infrastructure.Search;
using PuddingFullTextIndex.Infrastructure.Text;
using PuddingAgent.Connectors;
using PuddingAgent.Services.Events;
using PuddingHost.Hosting;
using PuddingHost.Storage;
using System.Threading.Channels;
using PuddingCodeIndex.Contracts;
using PuddingCodeIndex.Services.CodeIndex;
using PuddingCodeIndex.Storage;
using PuddingHost.Secrets;
using PuddingSecretReferences;

namespace PuddingAgent.Services;

public static partial class PuddingServiceCollectionExtensions
{
    private static void AddPlatformServices(
        WebApplicationBuilder builder,
        PuddingDataPaths dataPaths,
        string aspnetcoreEnvironment)
    {
        // ── PlatformApiClient（通过 Controller API 操作控制面）──
        builder.Services.AddTransient<PuddingControllerAddressRewriteHandler>();
        builder.Services
            .AddHttpClient<PlatformApiClient>(client =>
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
                var endpoint = builder.Configuration["Pudding:ControllerEndpoint"] ?? "http://localhost:5000";
                client.BaseAddress = new Uri(endpoint);
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .AddHttpMessageHandler<PuddingControllerAddressRewriteHandler>();

        // ── Workspace 业务层 ──────────────────────────────────
        builder.Services.AddScoped<WorkspaceBusinessService>();

        // ── SKILL Hub 契约（进程内直连地基）：Scoped 与 PlatformDbContext 生命周期一致，
        //    避免 Singleton 捕获 scoped DbContext（captive dependency）；控制器改为请求 ISkillHubService，行为零变化。
        builder.Services.AddScoped<PuddingCode.Skills.ISkillHubService, PuddingPlatform.Services.SkillHubService>();
        // SKILL Hub feature flag（配置节 SkillHub）：供 skill_hub 工具（Singleton）无感注入开关。
        builder.Services.Configure<PuddingCode.Skills.SkillHubFeatureOptions>(
            builder.Configuration.GetSection(PuddingCode.Skills.SkillHubFeatureOptions.SectionName));
        builder.Services.AddSingleton<MinioStorageService>();
        builder.Services.AddSingleton<SessionEventHub>();
        builder.Services.AddSingleton<SessionStateManager>();
        builder.Services.AddSingleton<ISessionStateManager>(sp => sp.GetRequiredService<SessionStateManager>());
        builder.Services.AddSingleton<ISessionEventWriter>(sp => sp.GetRequiredService<SessionStateManager>());
        builder.Services.AddSingleton<ISessionEventStream, SessionEventStreamService>();
        builder.Services.AddSingleton<ISessionProjectionStore, SessionProjectionStore>();
        builder.Services.AddSingleton<StreamMetrics>();
        builder.Services.AddSingleton<ICommittedEventSignal, CommittedEventSignal>();

        // ── Agent Orchestration V2 contracts + persistence（ADR-070）──
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IAgentOrchestrationComponentRegistry>(
            AgentOrchestrationComponentRegistry.Default);
        builder.Services.TryAddSingleton<AgentOrchestrationGraphCompiler>();
        builder.Services.TryAddSingleton<AgentOrchestrationCommittedEventSignal>();
        builder.Services.TryAddSingleton<IAgentOrchestrationCommittedEventSignal>(sp =>
            sp.GetRequiredService<AgentOrchestrationCommittedEventSignal>());
        builder.Services.TryAddSingleton<SqliteAgentOrchestrationStore>();
        builder.Services.TryAddSingleton<IAgentOrchestrationStore>(sp =>
            sp.GetRequiredService<SqliteAgentOrchestrationStore>());
        builder.Services.TryAddSingleton<IAgentOrchestrationQueryStore>(sp =>
            sp.GetRequiredService<SqliteAgentOrchestrationStore>());
        builder.Services.TryAddSingleton<AgentOrchestrationEventFollower>();
        builder.Services.TryAddSingleton<AgentOrchestrationAuthoringService>();
        builder.Services.TryAddSingleton<AgentOrchestrationHttpHookService>();
        builder.Services.TryAddSingleton<AgentOrchestrationManualRunService>();
        // PuddingHost owns the product composition root and does not call
        // RuntimeServiceExtensions.AddPuddingRuntime. Register orchestration executors and the
        // durable worker here as well, otherwise activated nodes remain Ready in the real product.
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAgentOrchestrationNodeExecutor, SubAgentOrchestrationNodeExecutor>());
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAgentOrchestrationNodeExecutor, ImageGenerateOrchestrationNodeExecutor>());
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAgentOrchestrationNodeExecutor, ImagePreviewOrchestrationNodeExecutor>());
        builder.Services.AddHostedService<AgentOrchestrationWorkerService>();

        // ── Unified Task Pipeline Control Plane + Isolation + Worker（ADR-100）──
        builder.Services.TryAddSingleton<IWorkspaceIsolationManager, WorkspaceIsolationManager>();
        builder.Services.TryAddSingleton<IAgentSubscriptionStore, AgentSubscriptionStore>();
        builder.Services.TryAddSingleton<MessageFabricNodeAdapter>();
        builder.Services.TryAddSingleton<IWorkflowNodeTurnQueue, WorkflowNodeTurnQueue>();
        builder.Services.TryAddSingleton<RuntimeTaskPipelineNodeAgentRunner>();
        builder.Services.TryAddSingleton<ITaskPipelineNodeAgentRunner>(sp => sp.GetRequiredService<RuntimeTaskPipelineNodeAgentRunner>());
        builder.Services.TryAddSingleton<IWorkflowNodeTurnExecutor>(sp => sp.GetRequiredService<RuntimeTaskPipelineNodeAgentRunner>());
        builder.Services.TryAddSingleton<SqliteTaskPipelineService>();
        builder.Services.TryAddSingleton<ITaskPipelineService>(sp =>
            sp.GetRequiredService<SqliteTaskPipelineService>());
        builder.Services.AddHostedService<TaskPipelineWorkerService>();

            // ── Execution Lease + Journal + Control（ADR-059）─────────
        builder.Services.AddSingleton<IExecutionLeaseStore, SqliteExecutionLeaseStore>();
        builder.Services.AddSingleton<IExecutionJournal, SqliteExecutionJournal>();
        builder.Services.AddSingleton<IControlInbox, SqliteControlInbox>();
        builder.Services.AddSingleton<IExecutionControlService, ExecutionControlService>();
        builder.Services.AddSingleton<IExecutionCommandReader, ExecutionCommandReader>();
        builder.Services.AddSingleton<IGatewayCommandRouteReader, GatewayCommandRouteReader>();
        builder.Services.AddSingleton<IFeishuRecipientDirectory, FeishuRecipientDirectory>();
        builder.Services.AddSingleton<PlatformReadinessProbe>();

        // ── 交互面板内容的**单一真源**：Agent 生成的 HTML 归 Core，不归 Desktop ──
        // 放在这里而不是 Desktop：内容要可寻址、可重放，且不能被传输方式绑死
        // （能力通道就绪时才能推；它一断，面板就等于不可控）。
        // 落盘而非纯内存：画布应活过进程重启 —— 否则「昨晚推的图，今天没了」，
        // 而且没有任何迹象说明它曾经存在过。目录与其他运行时数据同源，便于备份与清理。
        builder.Services.AddSingleton<PuddingCore.Panels.IPanelCanvasStore>(
            _ => new PuddingCore.Panels.FilePanelCanvasStore(
                Path.Combine(dataPaths.DataRoot, "panels")));

        // ── 用户标注的**交接面**：Desktop 写，Core 读 ──────────────────────
        // 标注只存在于画布页（WebView2）里，而 Core 的 HTTP 面刻意只读（匿名写入口在
        // 0.0.0.0 绑定下等于把画布交给局域网）。两边本来就共享 {DataRoot}，所以这里
        // 只加一个“读”端口：Agent 的 read_panel 能看画布，也能看用户在画布上画了什么。
        // 单例即可：它不缓存，每次读磁盘，写的及时性由 Desktop 的轮询节拍决定。
        builder.Services.AddSingleton<PuddingCore.Panels.IPanelAnnotationFileReader>(
            _ => new PuddingCore.Panels.FilePanelAnnotationFileReader(
                Path.Combine(dataPaths.DataRoot, "panels")));

            // ── Conversation 命令受理（ADR-059）─────────────
            builder.Services.AddScoped<SubmitTurnHandler>();
            builder.Services.AddScoped<ISubmitTurnHandler, DingTalkSubmitGuard>();
            builder.Services.AddScoped<IConversationNotificationStore, ConversationNotificationStore>();
            builder.Services.AddScoped<IRequestTurnCancellationHandler, RequestTurnCancellationHandler>();
            builder.Services.AddScoped<ICreateSteeringHandler, CreateSteeringHandler>();
            builder.Services.AddScoped<IRequestCompactionHandler, RequestCompactionHandler>();
            builder.Services.AddScoped<ICompactionSessionSuccessor, CompactionSessionSuccessor>();
            builder.Services.AddScoped<IConversationAcceptanceStore, ConversationAcceptanceStore>();
            builder.Services.AddScoped<AgentUserQuestionService>();
            builder.Services.AddScoped<IAgentUserQuestionDispatcher>(sp => sp.GetRequiredService<AgentUserQuestionService>());
            builder.Services.AddScoped<IAgentUserQuestionStore>(sp => sp.GetRequiredService<AgentUserQuestionService>());
            builder.Services.AddScoped<ISystemStatusSnapshotProvider, SystemStatusSnapshotProvider>();
            builder.Services.AddScoped<ISystemCommandHandler, SystemCommandHandler>();

            // ── Goal 持久控制面（ADR-074 G1/G2：持久 Goal + durable 单轮续行）──
            builder.Services.AddSingleton<GoalOutboxSignal>();
            builder.Services.AddSingleton<GoalOutboxStore>();
            builder.Services.AddSingleton<GoalSettlementStore>();
            // ── PA-01 跨轮持久预算账本（S5：唯一产品账本；不再注册内存实现为产品根）──
            builder.Services.AddSingleton<ExecutionBudgetStore>();
            builder.Services.AddSingleton<IExecutionBudgetLedger>(sp => sp.GetRequiredService<ExecutionBudgetStore>());
            builder.Services.AddSingleton<IExecutionBudgetRecoveryLedger>(sp => sp.GetRequiredService<ExecutionBudgetStore>());
            builder.Services.AddSingleton<ExecutionBudgetReconciler>();
            builder.Services.AddSingleton<ExecutionBudgetApiAdapter>();
            builder.Services.AddSingleton<IExecutionBudgetApi>(sp => sp.GetRequiredService<ExecutionBudgetApiAdapter>());
            // ── PA-03 持久验收任务（S5：Job 持久状态；结论仅为评审建议）──
            builder.Services.AddSingleton<ReviewJobStore>();
            builder.Services.AddSingleton<IReviewJobStore>(sp => sp.GetRequiredService<ReviewJobStore>());
            builder.Services.AddSingleton<IReviewJobByGoalReader>(sp => sp.GetRequiredService<ReviewJobStore>());
            builder.Services.AddSingleton<ReviewEventOutbox>();
            builder.Services.AddSingleton<IReviewEventOutbox>(sp => sp.GetRequiredService<ReviewEventOutbox>());
            builder.Services.AddSingleton<GoalReviewObjectiveSource>();
            builder.Services.AddSingleton<IReviewObjectiveSource>(sp => sp.GetRequiredService<GoalReviewObjectiveSource>());
            builder.Services.AddSingleton<ReviewEvidenceReader>();
            builder.Services.AddSingleton<IReviewEvidenceReader>(sp => sp.GetRequiredService<ReviewEvidenceReader>());
            builder.Services.AddSingleton<ConversationReviewCompletionSink>();
            builder.Services.AddSingleton<IReviewCompletionSink>(sp => sp.GetRequiredService<ConversationReviewCompletionSink>());
            builder.Services.AddSingleton<ReviewEventDispatcher>();
            builder.Services.AddSingleton<ReviewCompletionProjection>();
            // ── PA-07A S5 插件后台任务协议（持久受理 + 幂等提交）──
            builder.Services.AddSingleton<PluginJobStore>();
            builder.Services.AddSingleton<IPluginJobStore>(sp => sp.GetRequiredService<PluginJobStore>());
            // ── PA-07A S5 订阅 grant/checkpoint（Ack 与游标推进同事务）──
            builder.Services.AddSingleton<SubscriptionStore>();
            builder.Services.AddSingleton<ISubscriptionStore>(sp => sp.GetRequiredService<SubscriptionStore>());
            builder.Services.AddSingleton<IEventCheckpointStore>(sp => sp.GetRequiredService<SubscriptionStore>());
            builder.Services.AddSingleton<EventDeliveryStore>();
            builder.Services.AddSingleton<IEventDeliveryStore>(sp => sp.GetRequiredService<EventDeliveryStore>());
            // ── PA-07 07B 扩展注册/管道（仅注册；真实 PluginManager 接入另行决策）──
            builder.Services.AddSingleton<ExtensionRegistry>();
            builder.Services.AddSingleton<ExtensionPipeline>();
            builder.Services.AddSingleton<ReviewBudgetSequencer>();
            builder.Services.AddSingleton<ReviewGoalConversationResolver>();
            builder.Services.AddSingleton<IReviewGoalConversationResolver>(sp => sp.GetRequiredService<ReviewGoalConversationResolver>());
            builder.Services.AddSingleton<ExecutionReviewQueryService>();
            builder.Services.AddHostedService<ReviewOutboxDispatcherWorker>();
            builder.Services.AddSingleton<IGoalReviewRequirementPolicy, NoGoalReviewRequirementPolicy>();
            builder.Services.AddSingleton<IGoalReviewCompletionGate, GoalReviewCompletionGate>();
            builder.Services.AddSingleton<IGoalIterationVerifier, ConservativeGoalIterationVerifier>();
            builder.Services.AddSingleton<GoalAcceptanceContractStore>();
            builder.Services.AddSingleton<GoalContractRefinementStore>();
            builder.Services.AddSingleton<GoalCheckRecordStore>();
            builder.Services.AddSingleton<GoalAcceptanceContractPlanner>();
            builder.Services.AddSingleton<IGoalCheckRunner, GoalCheckRunner>();
            builder.Services.AddScoped<GoalRunStore>();
            builder.Services.AddScoped<IGoalCommandService, GoalCommandService>();
            builder.Services.AddScoped<IGoalQueryService, GoalQueryService>();
            builder.Services.AddScoped<GoalRestartReconciler>();
            builder.Services.Configure<GoalRunOptions>(
                builder.Configuration.GetSection(GoalRunOptions.SectionName));
            builder.Services.AddHostedService<GoalContinuationWorker>();
            builder.Services.AddHostedService<GoalSettlementWorker>();
            builder.Services.TryAddSingleton(TimeProvider.System);

            // ── Conversation Event Store（ADR-057 Phase 2）────
            builder.Services.AddSingleton<IConversationEventStore, ConversationEventStore>();
            builder.Services.AddSingleton<ConversationCatalogWriter>();
            builder.Services.AddSingleton<PuddingPlatform.Services.AgentChat.ConversationReadModelProjectionStore>();
            builder.Services.AddSingleton<PuddingPlatform.Services.AgentChat.ConversationOpenQueryService>();
            builder.Services.AddSingleton<PuddingPlatform.Services.AgentChat.AgentMainSessionResolver>();
            AddScopedChat(builder.Services);
            builder.Services.AddSingleton<ConversationProjector>();
            builder.Services.AddSingleton<ConversationCatalogBackfillService>();
            builder.Services.AddHostedService<ConversationProjectionWorker>();
            // G4 读放大修复的可执行入口（2026-10-28）：
            // conversation_events 的 command_id 索引按设计不在启动期同步创建，
            // 而 EnsureConversationEventIndexesAsync 此前无生产调用点 ⇒ 已有库永远拿不到索引。
            // 这个 worker 启动 30s 后在后台补齐，缺什么建什么，已全部就绪则直接结束。
            builder.Services.AddHostedService<ConversationEventIndexMaintenanceWorker>();
            builder.Services.AddSingleton<ChatTelemetryRecorder>();

            // ── Execution Kernel（ADR-059）─────────────────
            builder.Services.AddScoped<IExecutionRunCoordinator, ExecutionRunCoordinator>();
            builder.Services.AddSingleton<IAgentExecutionSnapshotFactory, AgentExecutionSnapshotFactory>();

        // ── Repository pattern (EF Core → Repository → Service) ──
        builder.Services.AddScoped<IWorkspaceRepository, WorkspaceRepository>();
        builder.Services.AddSingleton<IWorkspaceProjectRootCache, WorkspaceProjectRootCache>();
        builder.Services.AddSingleton<IWorkspaceProjectRootResolver, WorkspaceProjectRootResolver>();
        builder.Services.AddSingleton<WorkspacePathValidator>();
        builder.Services.AddScoped<WorkspaceFileBrowserFactory>();
        builder.Services.AddScoped<WorkspaceGitReader>();
        builder.Services.AddSingleton<PuddingGit.IGitHubCommandExecutor, PuddingGit.GitHubCommandExecutor>();
        builder.Services.AddSingleton<PuddingGit.GitHubReader>();
        builder.Services.AddScoped<TaskGitHubIssues>();
        // Task Ledger（TB-02 SQLite Task Store）
        builder.Services.AddScoped<SqliteWorkspaceTaskStore>();
        builder.Services.AddScoped<ITaskStore>(sp => sp.GetRequiredService<SqliteWorkspaceTaskStore>());
        // Provider File 引用 Store（ADR-077 V3-S2b-1：llm_provider_file_refs 持久化地基）
        builder.Services.AddSingleton<SqliteProviderFileRefStore>();
        builder.Services.AddSingleton<IFileRefStore>(sp => sp.GetRequiredService<SqliteProviderFileRefStore>());
        // Agent 状态感知、单 Agent 自动工作槽与 Task 依赖（Auto 仍由 feature flag 默认关闭）。
        builder.Services.AddSingleton<AgentAvailabilityProjectionStore>();
        builder.Services.AddSingleton<IAgentAvailabilityProjectionStore>(sp =>
            sp.GetRequiredService<AgentAvailabilityProjectionStore>());
        builder.Services.AddSingleton<AgentExecutionReservationStore>();
        builder.Services.AddSingleton<IAgentExecutionReservationStore>(sp =>
            sp.GetRequiredService<AgentExecutionReservationStore>());
        builder.Services.AddSingleton<TaskDependencyStore>();
        builder.Services.AddSingleton<ITaskDependencyStore>(sp =>
            sp.GetRequiredService<TaskDependencyStore>());
        builder.Services.AddSingleton<TaskModuleStore>();
        builder.Services.AddSingleton<ITaskModuleStore>(sp =>
            sp.GetRequiredService<TaskModuleStore>());
        builder.Services.AddSingleton<TaskLabelStore>();
        builder.Services.AddSingleton<ITaskLabelStore>(sp =>
            sp.GetRequiredService<TaskLabelStore>());
        builder.Services.AddSingleton<TaskChecklistStore>();
        builder.Services.AddSingleton<ITaskChecklistStore>(sp =>
            sp.GetRequiredService<TaskChecklistStore>());
        builder.Services.AddSingleton<TaskMilestoneStore>();
        builder.Services.AddSingleton<ITaskMilestoneStore>(sp =>
            sp.GetRequiredService<TaskMilestoneStore>());
        builder.Services.AddSingleton<TaskSavedViewStore>();
        builder.Services.AddSingleton<ITaskSavedViewStore>(sp =>
            sp.GetRequiredService<TaskSavedViewStore>());
        builder.Services.AddScoped<TaskConversionService>();
        builder.Services.AddScoped<ITaskConversionService>(sp =>
            sp.GetRequiredService<TaskConversionService>());
        builder.Services.AddSingleton<IExecutionWindowResolver, ProviderModelExecutionWindowResolver>();
        builder.Services.AddOptions<TaskBoundGoalOptions>()
            .Bind(builder.Configuration.GetSection(TaskBoundGoalOptions.SectionName))
            .Validate(
                options => TaskBoundGoalOptions.Validate(options).Count == 0,
                "Invalid TaskBoundGoals configuration.")
            .ValidateOnStart();
        builder.Services.AddOptions<TaskAutoDispatchOptions>()
            .Bind(builder.Configuration.GetSection(TaskAutoDispatchOptions.SectionName))
            .ValidateOnStart();
        // 历史配置可能出现 authoritative + Goals 关闭；该条降级为 disabled 并记录 Error，
        // 避免 Core 直接启动失败（其余非法配置仍 fail-closed）。
        builder.Services.AddSingleton<
            IValidateOptions<TaskAutoDispatchOptions>,
            TaskAutoDispatchOptionsStartupValidator>();
        builder.Services.AddSingleton<TaskGoalDispatchTransactionStore>();
        builder.Services.AddSingleton<ITaskGoalDispatchTransactionStore>(sp =>
            sp.GetRequiredService<TaskGoalDispatchTransactionStore>());
        builder.Services.AddSingleton<TaskAutoDispatchEvaluator>();
        builder.Services.AddSingleton<ITaskAutoDispatchEvaluator>(sp =>
            sp.GetRequiredService<TaskAutoDispatchEvaluator>());
        builder.Services.AddSingleton<TaskBacklogRefinementEvaluator>();
        builder.Services.AddSingleton<ITaskBacklogRefinementEvaluator>(sp =>
            sp.GetRequiredService<TaskBacklogRefinementEvaluator>());
        builder.Services.AddSingleton<TaskBacklogRefinementStore>();
        builder.Services.AddSingleton<ITaskBacklogRefinementStore>(sp =>
            sp.GetRequiredService<TaskBacklogRefinementStore>());
        builder.Services.AddSingleton<TaskExecutionTracker>();
        builder.Services.AddSingleton<ITaskExecutionTracker>(sp =>
            sp.GetRequiredService<TaskExecutionTracker>());
        builder.Services.AddSingleton<TaskExecutionRepairCoordinator>();
        builder.Services.AddSingleton<ITaskExecutionRepairCoordinator>(sp =>
            sp.GetRequiredService<TaskExecutionRepairCoordinator>());
        builder.Services.AddSingleton<TaskSchedulerIntentStore>();
        builder.Services.AddSingleton<ITaskSchedulerIntentStore>(sp =>
            sp.GetRequiredService<TaskSchedulerIntentStore>());
        builder.Services.AddOptions<PuddingPlatform.Services.Tasks.CompletionSettlementOptions>()
            .Bind(builder.Configuration.GetSection(PuddingPlatform.Services.Tasks.CompletionSettlementOptions.SectionName));
        builder.Services.AddSingleton<PuddingPlatform.Services.Tasks.TaskCompletionSettlementService>();

        // P0 Scheduler 事件驱动层：durable intent 队列 + 账本尾桥 + 事件驱动协调器

        builder.Services.AddSingleton<TaskAutoDispatchStarter>();
        builder.Services.AddSingleton<ITaskAutoDispatchStarter>(sp =>
            sp.GetRequiredService<TaskAutoDispatchStarter>());
                // 调度决策 durable 持久化（task_scheduler_decisions；ScanRunner 三写点共享）
        builder.Services.AddSingleton<TaskSchedulerDecisionStore>();
        // Scan Run 持久化审计（task_scheduler_scan_runs；ScanRunner §7.2 写入顺序 + worker 启动恢复）
        builder.Services.AddSingleton<TaskSchedulerScanRunStore>();
        // Intent 结算 outcome durable 持久化（task_scheduler_intent_outcomes；事件驱动 Coordinator 专用）
        builder.Services.AddSingleton<TaskSchedulerIntentOutcomeStore>();
        builder.Services.AddSingleton<ITaskSchedulerIntentOutcomeStore>(sp =>
            sp.GetRequiredService<TaskSchedulerIntentOutcomeStore>());
        builder.Services.AddSingleton<TaskAutoDispatchScanRunner>();
        builder.Services.AddSingleton<TaskSchedulerControlService>();
        builder.Services.AddHostedService<TaskAutoDispatchWorker>();
        builder.Services.AddOptions<HouseInspectionScheduleOptions>()
            .Bind(builder.Configuration.GetSection(HouseInspectionScheduleOptions.SectionName));
        builder.Services.AddSingleton<WorkspaceScheduleService>();
        builder.Services.AddHostedService<WorkspaceAutomationScheduleWorker>();
        builder.Services.AddHostedService<TaskEventLedgerTailBridge>();
        builder.Services.AddHostedService<TaskSchedulingCoordinator>();
        // Task Command 服务（TB-03：状态机校验 + CAS + Assignment + AppendEvent 原子语义）
        builder.Services.AddScoped<TaskCommandService>();
        builder.Services.AddSingleton<TaskWatchFeed>();
        // Task Agent 命令服务（TB-06：ClaimAsync / ApplyDispositionAsync / ListMineAsync / GetAsync）。
        // task_* 原生工具由统一 Tool Registry 按 Singleton 托管，因此这里也必须是 Singleton。
        // 服务自身无请求态，只持有 Singleton DbContextFactory/Fence；每次调用都会创建并释放独立 DbContext。
        builder.Services.AddSingleton<TaskAgentCommandService>();
        builder.Services.AddSingleton<ITaskAgentCommandService>(sp => sp.GetRequiredService<TaskAgentCommandService>());
        // Todo 拆解存储（设计 2026-09-16 §3/§4，TD-1）。todo_* 工具由统一 Tool Registry 按 Singleton
        // 托管，因此这里也必须是 Singleton；服务无请求态，每次调用独立创建 DbContext。
        builder.Services.AddSingleton<TodoStore>();
        builder.Services.AddSingleton<ITodoStore>(sp => sp.GetRequiredService<TodoStore>());
        // Task Admin 命令服务（TB-09：管理者视角跨 Agent CRUD + 命令）。
        // 与 TaskAgentCommandService 同为 Singleton 工具消费；构造仅依赖 Singleton DbContextFactory。
        builder.Services.AddSingleton<ITaskDiscussion, TaskDiscussionService>();
        builder.Services.AddSingleton<TaskCrewWorktrees>();
        builder.Services.AddSingleton<TaskCrewAgentService>();
        builder.Services.AddSingleton<ITaskCrewAgentService>(sp => sp.GetRequiredService<TaskCrewAgentService>());
        builder.Services.AddSingleton<IAgentManagementGrantChecker>(sp => sp.GetRequiredService<ITaskCrewAgentService>());
        builder.Services.AddSingleton<FleetStatusReader>();
        builder.Services.AddSingleton<IFleetStatusReader>(sp => sp.GetRequiredService<FleetStatusReader>());
        builder.Services.AddSingleton<IFleetTelemetryProvider>(sp => sp.GetRequiredService<FleetStatusReader>());
        builder.Services.AddSingleton<StageSettings>();
        builder.Services.AddSingleton<IStagePool, StagePool>();
        builder.Services.AddSingleton<TaskStageService>();
        builder.Services.AddSingleton<ITaskStageActions>(sp => sp.GetRequiredService<TaskStageService>());
        builder.Services.AddSingleton<IStageModelHealth, StudioStageModelHealth>();
        builder.Services.AddSingleton<StageModelRouter>();
        builder.Services.AddSingleton<IStageAgents, StageAgents>();
        builder.Services.AddSingleton<IStageExecutor, StudioStageCli>();
        builder.Services.AddSingleton<IStageExecutor, StudioStageApiExecutor>();
        builder.Services.AddSingleton<IStageExecution, StageExecution>();
        builder.Services.AddHostedService<StageAutonomousSchedulerWorker>();
        builder.Services.AddSingleton<WorkspaceTaskAdminService>();
        builder.Services.AddSingleton<IWorkspaceTaskAdminService>(sp => sp.GetRequiredService<WorkspaceTaskAdminService>());
        builder.Services.AddSingleton<TaskGoalLaunchService>();
        builder.Services.AddSingleton<ITaskGoalLaunchService>(sp => sp.GetRequiredService<TaskGoalLaunchService>());
        // 「Agent 自主恢复 Goal」（goal_resume 工具；归属/熔断证据/epoch 配额三道 fail-closed 闸门
        // 见 GoalResumeService）。goal_resume 工具由统一 Tool Registry 按 Singleton 托管，
        // Singleton 保留 epoch 台账；GoalResumeService 每次调用创建 scope 解析 scoped Goal 服务。
        builder.Services.AddSingleton<GoalResumeService>();
        builder.Services.AddSingleton<IGoalResumeService>(sp => sp.GetRequiredService<GoalResumeService>());
        // 「Agent 自主开始/停止/取消 Goal」（goal_start / goal_pause / goal_cancel 工具）。
        // 与 GoalResumeService 同构：Singleton 工具持有桥，每次调用创建 scope 解析 scoped 的
        // IGoalCommandService（避免 captive dependency）；只复用 canonical /goal 命令路径。
        // 权能边界：Extend（延长额度）/Policy/Clear 属人工入口，刻意不注册为 Agent 工具。
        builder.Services.AddSingleton<GoalLifecycleService>();
        builder.Services.AddSingleton<IGoalLifecycleService>(sp => sp.GetRequiredService<GoalLifecycleService>());
        builder.Services.Configure<WorkspaceTaskFeatureOptions>(_ => { });
        // Task Dispatch Outbox + Dispatcher（TB-05：手工派发闭环）
        builder.Services.AddScoped<TaskDispatchOutboxStore>();
        builder.Services.AddSingleton<IWorkAdmissionFence, ManualAlwaysAllowFence>();
        builder.Services.Configure<TaskDispatcherOptions>(builder.Configuration.GetSection("TaskDispatcher"));
        builder.Services.AddSingleton<TaskDispatchProcessor>();
        builder.Services.AddScoped<TaskLaunchService>();
        builder.Services.AddHostedService<TaskDispatcher>();
        builder.Services.AddHostedService<TaskCrewReclaimer>();
        builder.Services.AddSingleton<ChatMessageRepository>();
        builder.Services.AddSingleton<IChatMessageRepository>(sp => sp.GetRequiredService<ChatMessageRepository>());
        builder.Services.AddSingleton<ICompactionChatMessageStore>(sp => sp.GetRequiredService<ChatMessageRepository>());
        builder.Services.AddSingleton<ITokenUsageEventRepository, TokenUsageEventRepository>();
        builder.Services.AddSingleton<IChatMessageBackfillSource, BackfillChatMessageSource>();
        builder.Services.AddSingleton<ISkillEvolutionDataAccess, SkillEvolutionDataAccess>();
        builder.Services.AddSingleton<IRsiTrajectoryDataAccess, RsiTrajectoryDataAccess>();

        // ── User/Team/Workspace member repositories ──
        builder.Services.AddScoped<IAppUserRepository, AppUserRepository>();
        builder.Services.AddScoped<ITeamRepository, TeamRepository>();
        builder.Services.AddScoped<IWorkspaceMemberRepository, WorkspaceMemberRepository>();
        builder.Services.AddSingleton(_ => new ChatExecutionOptions(
            Math.Max(1, builder.Configuration.GetValue<int?>("Pudding:ChatExecutionMaxConcurrency")
                ?? ChatExecutionOptions.DefaultMaxConcurrency),
            builder.Configuration.GetValue<int?>("Pudding:ChatRecoveryBackoffSeconds") ?? 12));
        builder.Services.AddHostedService<ChatExecutionWorker>();
        builder.Services.AddSingleton<SubAgentManager>();
        builder.Services.AddSingleton<ISubAgentManager>(sp => sp.GetRequiredService<SubAgentManager>());
        builder.Services.AddSingleton<ISubAgentRunStore, FileSubAgentRunStore>();
        builder.Services.AddSingleton<ISubAgentDiagnosticsService, SubAgentDiagnosticsService>();
        builder.Services.AddHostedService<SubAgentConversationProjectionWorker>();
        // 持久池预热（S4 就绪门）。必须注册在投影 worker 之后：
        // 宿主按 DI 注册顺序依次调 StartAsync，预热要晚于中断恢复那一步开始——
        // busy 恢复必须看到已对账的 run（详见 AgentPoolWarmupService 注释与交付 RISKS）。
        // 预热本身只依赖 ISubAgentPool 的 Singleton 实例（启动时才解析，此时全部注册已完成）。
        builder.Services.AddHostedService<AgentPoolWarmupService>();
        builder.Services.TryAddSingleton<IRuntimeExecutionConfigService, RuntimeExecutionConfigService>();
        builder.Services.AddHostedService<SubAgentTransientDirectoryGcService>();
        builder.Services.TryAddSingleton<IExecutionProgressRegistry, ExecutionProgressRegistry>();
        builder.Services.TryAddSingleton<ISubAgentInvocationService, SubAgentInvocationService>();
        builder.Services.TryAddSingleton<DesignCouncilRunStateMachine>();
        builder.Services.TryAddSingleton<ISubAgentOrchestrationRunStore, InMemorySubAgentOrchestrationRunStore>();
        builder.Services.TryAddSingleton<IDesignCouncilRuntimeService, DesignCouncilRuntimeService>();
        builder.Services.AddSingleton<IRuntimeTraceAccessor, AmbientRuntimeTraceAccessor>();
        builder.Services.AddSingleton<RuntimeActivitySink>();
        builder.Services.AddSingleton<IRuntimeActivitySink>(sp => sp.GetRequiredService<RuntimeActivitySink>());
        builder.Services.TryAddSingleton<IHostMetricsService, HostMetricsService>();
        builder.Services.AddSingleton<TelemetryMetricSink>();
        builder.Services.AddSingleton<ITelemetryMetricSink>(sp => sp.GetRequiredService<TelemetryMetricSink>());
        builder.Services.AddSingleton<IDiagnosticRedactor, DiagnosticRedactor>();
        builder.Services.AddSingleton<IConversationDiagnosticEventProjector, ConversationDiagnosticEventProjector>();
        builder.Services.AddSingleton<IExecutionLifecycleRecorder, RuntimeActivityExecutionLifecycleRecorder>();
        builder.Services.AddSingleton(new SessionTimelineRecorderOptions
        {
            Enabled = IsDiagnosticsTimelineEnabled(aspnetcoreEnvironment),
        });
        builder.Services.AddSingleton<SessionTimelineRecorder>();
        builder.Services.AddSingleton<ISessionTimelineRecorder>(sp => sp.GetRequiredService<SessionTimelineRecorder>());
        builder.Services.AddSingleton<ISessionOutputWriter, SessionOutputWriter>();
        builder.Services.AddScoped<RuntimeTimelineQueryService>();
        builder.Services.AddScoped<SessionBenchmarkDiagnosticsService>();
        builder.Services.AddScoped<IAgentRunProjectionService, AgentRunProjectionService>();
        builder.Services.AddScoped<IAgentConversationProjectionService, AgentConversationProjectionService>();
        builder.Services.AddSingleton<VisionArtifactStorageService>();
        builder.Services.AddSingleton<IVisualArtifactReferenceResolver>(sp => sp.GetRequiredService<VisionArtifactStorageService>());
        builder.Services.AddSingleton<IVisualArtifactLocalFileResolver>(sp => sp.GetRequiredService<VisionArtifactStorageService>());
        // ADR-077：image_reader 按需取图（URL/绝对路径/artifact 引用 → Workspace Artifact）。
        builder.Services.AddHttpClient("image_reader", client =>
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
            client.Timeout = TimeSpan.FromSeconds(60);
        });
        builder.Services.AddSingleton<PuddingAgent.Tools.ImageReaderSourceResolver>();
        // ── External Access Token（ADR-075 第三方任务看板认证）─────────
        builder.Services.AddSingleton<ExternalTaskApiOptionsProvider>();
        builder.Services.AddSingleton<ExternalAccessTokenStore>();
        builder.Services.AddSingleton<ExternalAccessTokenService>();
        builder.Services.AddSingleton(sp => new PuddingAgents.AgentAdapterRegistry(
            sp.GetRequiredService<TimeProvider>(), TimeSpan.FromSeconds(90)));
        // AddHostedService 同时注册 Singleton 实例；认证 Handler 通过
        // RequestServices.GetService 获取并投递 last-used 合并写。
        builder.Services.AddHostedService<ExternalAccessTokenUsageCoalescer>();

        // LLM 余额采样：产品组合根必须显式装配 —— 本文件上方已注明 PuddingHost 不调用
        // RuntimeServiceExtensions.AddPuddingRuntime，只在该方法里注册会让采样永不运行。
        PuddingRuntime.Services.Llm.LlmUsageSamplingServiceCollectionExtensions.AddPuddingLlmUsageSampling(builder.Services);

        // ── External Task API v1（ADR-075 P2 基本功能：评价 + 幂等 + 门控）──
        builder.Services.AddSingleton<TaskEvaluationStore>();
        builder.Services.AddSingleton<ExternalApiIdempotencyStore>();
        builder.Services.AddSingleton<PuddingPlatform.Controllers.External.V1.ExternalApiGateFilter>();

        // ── 用户头像上传落盘到 wwwroot/user-avatars/，由静态文件中间件对外提供服务。──
        builder.Services.AddSingleton<UserAvatarStorageService>();
        builder.Services.AddHttpClient(
                RemoteImageArtifactImportService.HttpClientName,
                client =>
                {
                    client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
                    client.Timeout = TimeSpan.FromSeconds(60);
                })
            .ConfigurePrimaryHttpMessageHandler(
                RemoteImageArtifactImportService.CreatePublicNetworkHandler);
        builder.Services.AddSingleton<RemoteImageArtifactImportService>();
        builder.Services.AddHttpClient("ImageGeneration", client =>
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
            client.Timeout = TimeSpan.FromMinutes(3);
        });
        builder.Services.AddSingleton<IImageGenerationProvider, VolcengineArkImageGenerationProvider>();
        builder.Services.AddSingleton<IImageGenerationService, ImageGenerationService>();
        builder.Services.AddSingleton<AudioArtifactStorageService>();
        builder.Services.AddSingleton<IAudioArtifactReferenceResolver>(sp => sp.GetRequiredService<AudioArtifactStorageService>());
        builder.Services.AddSingleton<IAudioArtifactLocalFileResolver>(sp => sp.GetRequiredService<AudioArtifactStorageService>());
        builder.Services.AddSingleton<FeishuInboundMessageMapper>();
        builder.Services.AddSingleton<IVisualArtifactResolver, VisualArtifactResolverBridge>();
        builder.Services.AddSingleton<IAudioArtifactResolver, AudioArtifactResolverBridge>();
        builder.Services.AddScoped<SessionTitleService>();
        builder.Services.AddScoped<TokenCostService>();
        builder.Services.AddScoped<IVisualReasoningService, DefaultVisualReasoningService>();
        builder.Services.AddHttpClient("DashScopeVisualReasoning", client =>
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
        });

        // ── LLM Provider 余额查询（多服务商计费适配器注册表）──
        // DeepSeek 适配器：GET {baseUrl}/user/balance；新服务商实现 ILlmBalanceProvider 后在此注册。
        builder.Services.AddHttpClient(
            DeepSeekLlmBalanceProvider.BalanceHttpClientName,
            client =>
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
                client.Timeout = TimeSpan.FromSeconds(30);
            }).ConfigurePrimaryHttpMessageHandler(sp => OutboundUrlSafetyPolicy.ModelApi.CreateHandler(
                sp.GetRequiredService<DirectLlmTransportOptions>().CreatePrimaryHandler()));
        builder.Services.AddSingleton<ILlmBalanceProvider, DeepSeekLlmBalanceProvider>();
        builder.Services.AddScoped<IVisualReasoningProvider>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var endpoint = config["DashScope:VisualReasoningEndpoint"]
                ?? config["DashScope__VisualReasoningEndpoint"]
                ?? "https://dashscope.aliyuncs.com/compatible-mode/v1";
            var apiKey = config["DashScope:ApiKey"]
                ?? config["DashScope__ApiKey"]
                ?? Environment.GetEnvironmentVariable("DASHSCOPE_API_KEY")
                ?? string.Empty;
            return new DashScopeVisualReasoningProvider(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("DashScopeVisualReasoning"),
                new DashScopeVisualReasoningOptions(endpoint, apiKey));
        });
        builder.Services.AddPuddingController();
        // 统一打开的身份解析依赖 ISessionRepository；PuddingController 只注册了具体实现，这里补接口映射。
        builder.Services.AddSingleton<ISessionRepository>(sp => sp.GetRequiredService<InMemorySessionRepository>());

        // ── 代码智能索引与查询服务 ─────────────────────────
        // ICodeIndexStore must be registered before AddPuddingCodeIntelligence,
        // so the composition root owns the DB path decision.
        builder.Services.TryAddSingleton<ICodeIndexStore>(sp =>
        {
            var dbPath = Path.Combine(dataPaths.DatabasesRoot, "code-index", "code_index.db");
            var dir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            return new SqliteCodeIndexStore(dbPath);
        });
        builder.Services.AddPuddingCodeIntelligence();

        // D4（2026-10-02）**接入**：产品宿主把代码索引的变更施用链路切到新的「源维护协调器」
        // （完整清单校准 → 真实变更集 → 更新计划 → 语言批量接缝 → 稳定读指纹 → 原子替换 → 账本提交）。
        // 它取代了旧的逐文件路径与「一个文件不认就重跑整个 scope」的升级策略；提示驱动的轮次只做
        // 按路径观测、周期性校准走完整扫描、单路径失败按退避重试、删除只由完整扫描确认。
        // 必须注册在 AddPuddingCodeIntelligence 之前（组件用 TryAdd，先注册者胜）。
        // 回退：删掉下面这一行即回到旧的逐文件路径（组件默认 Legacy）。
        builder.Services.AddSingleton(new CodeIndexMaintenanceOptions(CodeSourceMaintenanceMode.Coordinator));
        builder.Services.AddPuddingCodeIntelligence();

        // U3-B2a / P0 closure: the lifecycle driver of the code-index maintenance component. U3-B1 removed the
        // index scheduler's self-started worker, so an enqueue is serviced only while something pumps the
        // queue; without this hosted service code_index_register_project would enqueue into a queue nobody
        // drains. The service only drives lifecycle and scope attachment - no index logic lives in the Host.
        builder.Services.AddHostedService<CodeIndexMaintenanceHostedService>();

        // ── EF Core / 数据库 ──────────────────────────────────
        var connStr = builder.Configuration.GetConnectionString("Default")
            ?? $"Data Source={Path.Combine(dataPaths.DatabasesRoot, "pudding_platform.db")}";
        var controllerConnStr = builder.Configuration.GetConnectionString("Controller")
            ?? $"Data Source={Path.Combine(dataPaths.DatabasesRoot, "pudding_controller.db")}";
        var memoryConnStr = builder.Configuration.GetConnectionString("Memory")
            ?? $"Data Source={Path.Combine(dataPaths.DatabasesRoot, "pudding_memory.db")}";
        builder.Services.AddSingleton<PlatformSqliteConnectionInterceptor>();

        // 语句级统计（DB 层探针）：**默认关闭**。
        // 用途：直接回答"哪条 SQL 被跑了几百万次"。文件级观测（句柄 / IO 计数器 / ETW）
        // 只能说明在读哪个文件，这一层才说明是哪条查询在读它。
        // 关闭时不挂拦截器，热路径零开销；开启后容器是单例，可被诊断端点读取快照。
        var sqlStatementMetricsEnabled = false;
        if (bool.TryParse(builder.Configuration["Diagnostics:SqlStatementMetrics:Enabled"], out var metricsSwitch))
            sqlStatementMetricsEnabled = metricsSwitch;
        builder.Services.AddSingleton<PuddingPlatform.Data.Diagnostics.SqlStatementMetrics>();
        builder.Services.AddSingleton<PuddingPlatform.Data.Diagnostics.SqlStatementMetricsInterceptor>();
        if (sqlStatementMetricsEnabled)
        {
            // 采集到的数据必须有出口，否则等于没采。用日志而不是新端点：日志已经在跑、已经会被收集。
            builder.Services.AddHostedService<PuddingHost.Services.SqlStatementMetricsReportService>();
        }

        builder.Services.AddSingleton<DbContextOptions<PlatformDbContext>>(sp =>
        {
            var opt = new DbContextOptionsBuilder<PlatformDbContext>();
            opt.UseSqlite(connStr);
            opt.AddInterceptors(sp.GetRequiredService<PlatformSqliteConnectionInterceptor>());
            if (sqlStatementMetricsEnabled)
                opt.AddInterceptors(sp.GetRequiredService<PuddingPlatform.Data.Diagnostics.SqlStatementMetricsInterceptor>());
            opt.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
            return opt.Options;
        });
        builder.Services.AddSingleton<IDbContextFactory<PlatformDbContext>, PlatformDbContextFactory>();
        builder.Services.AddScoped(sp =>
            sp.GetRequiredService<IDbContextFactory<PlatformDbContext>>().CreateDbContext());

        // 持久子代理池存储层（S2）：无状态，且唯一调用方是 Singleton 的池，故注册为 Singleton。
        // 刻意不是 Scoped —— Scoped 服务被 Singleton 捕获会变成「永远用同一个实例」，
        // 而这里的实例本身不持有 DbContext（每次方法调用从工厂新建并释放），没有捕获问题。
        builder.Services.AddSingleton<IAgentPoolEntryStore, AgentPoolEntryStore>();

        // Core-owned database/index analysis and explicit previewed cleanup API.
        builder.Services.AddSingleton<StorageMaintenanceService>();
        builder.Services.AddSingleton<IStorageMaintenanceService>(sp =>
            sp.GetRequiredService<StorageMaintenanceService>());

        // ── ADR-076 存储管理：语义目录 / 快照采样 / 单 writer 协调器 / 策略 ──
        // StorageMaintenanceCoordinator 是唯一在线维护写 hosted service：
        // 自动保留调度（RetentionPruningService）、Web 人工清理与旧 /databases 端点
        // 的全部删除都经它串行执行；StorageInventorySampler 是只读 reader 不占 writer。
        builder.Services.AddSingleton<StorageRetentionPolicyService>();
        builder.Services.AddSingleton<StorageInventorySnapshotStore>();
        // 「按数据类占用」：**显式动作**（用户点按钮）时的一次只读测量。
        // 不放进 overview/采样器热路径的原因见 DatabaseSpaceProbe 的文档：dbstat 要遍历 B 树页。
        builder.Services.AddSingleton<DatabaseSpaceProbe>();
        // 无 dbstat 时的兜底数据源（精确行数 × 抽样平均行长）。
        builder.Services.AddSingleton<DatabaseTableEstimator>();
        // 无 dbstat 时的兜底数据源（精确行数 × 抽样平均行长）。
        builder.Services.AddSingleton<DatabaseTableEstimator>();
        builder.Services.AddSingleton<StorageDatabaseSpaceService>();
        // StorageInventorySampler 既作为 hosted service 运行，也被 StorageAdminController 直接注入具体类型；
        // 必须先以具体类型注册单例，再由该单例派生 IHostedService —— .NET 的 AddHostedService<T>()
        // 只注册 IHostedService 服务类型，不注册具体类型 T（只写它会让控制器激活时报
        // "Unable to resolve service for type ..."，端点全 500）。
        builder.Services.AddSingleton<StorageInventorySampler>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<StorageInventorySampler>());
        builder.Services.AddSingleton<StorageMaintenanceJobStore>();
        builder.Services.AddSingleton<StorageCleanupExecutor>();
        // 自动清理试运行：只算候选/数行/写日志，不持有作业存储（“不建作业”由构造保证）
        builder.Services.AddSingleton<StorageAutomaticCleanupDryRun>();
        // 周期驱动：间隔可注入（默认 6h），测试可用毫秒级间隔真实驱动循环
        builder.Services.AddSingleton<StorageAutomaticCleanupOptions>();
        builder.Services.AddSingleton<StorageAutomaticCleanupLoop>();
        builder.Services.AddSingleton<StorageMaintenanceCoordinator>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<StorageMaintenanceCoordinator>());
        builder.Services.AddSingleton<IStorageDerivedTargetHandler, CodeIndexScopeCleanupHandler>();
        builder.Services.AddSingleton<IStorageDerivedTargetHandler, RedundantIndexCleanupHandler>();

        // ── platform.db 自动保留调度（ADR-076：调度壳，写全部经协调器）────
        // 策略来自 <DataRoot>/config/system.json storageManagement 段；
        // 证据流表（conversation_events）DELETE 前先归档到 WORM jsonl。
        builder.Services.AddSingleton<RetentionArchiveWriter>();
        builder.Services.AddHostedService<RetentionPruningService>();

        // ── 双向消息系统（事件系统之上的聊天室/Agent 消息抽象）──────────
        builder.Services.AddScoped<IMessageRouter, MessageRouter>();
        builder.Services.AddScoped<MessageFabricStore>();
        builder.Services.AddScoped<IMessageInbox>(sp => sp.GetRequiredService<MessageFabricStore>());
        builder.Services.AddScoped<WorkspaceRoomParticipantProvider>();
        builder.Services.AddSingleton<ExternalAgentDirectory>();
        builder.Services.AddScoped<MessageQueueProjectionService>();
        builder.Services.AddScoped<IMessageSystem, MessageSystem>();
        builder.Services.AddScoped<TaskPlanStore>();
        builder.Services.AddScoped<ITaskPlanStore>(sp => sp.GetRequiredService<TaskPlanStore>());

        builder.Services.AddSingleton<Sm2JwtSigner>();
        builder.Services.AddSingleton<PuddingPlatform.Services.Mobile.MobileConnections>();
        builder.Services.AddSingleton<PuddingPlatform.Services.Mobile.UserPresenceTracker>();
        builder.Services.AddScoped<PuddingPlatform.Services.Mobile.ApprovalGrants>();
        builder.Services.AddScoped<PuddingPlatform.Services.Mobile.AttentionInbox>();
        builder.Services.AddHostedService<PuddingPlatform.Services.Mobile.AttentionWorker>();
        builder.Services.AddHostedService<PuddingPlatform.Services.Mobile.MobileQrLoginCleanup>();
        // 主密钥来源：显式配置 → 受平台保护的文件 → 生成并落盘。
        // 顺序不能颠倒：不注册 provider 时会退回"每进程随机生成"，已存密钥重启即失联。
        builder.Services.AddSingleton<ISecretProtector>(_ => SecretProtection.Create(SecretProtection.VaultPurpose));
        builder.Services.AddSingleton<IMasterKeyProvider>(sp =>
        {
            var dataPaths = sp.GetRequiredService<PuddingDataPaths>();
            var keyVaultLogger = sp.GetRequiredService<ILogger<KeyVaultService>>();
            return new ProtectedFileMasterKeyProvider(
                Path.Combine(dataPaths.DataRoot, "secrets", "keyvault.master"),
                sp.GetRequiredService<ISecretProtector>(),
                message => keyVaultLogger.LogWarning("{Message}", message));
        });
        builder.Services.AddSingleton<IKeyVaultService, KeyVaultService>();
        builder.Services.AddSingleton<IKeyVaultUsageInspector, KeyVaultUsageInspector>();
        builder.Services.AddHostedService<PuddingAgent.Services.KeyVaultStartupValidationService>();
        // 描述种子：从 <DataRoot>/config/keyvault.descriptions.json 补齐人读描述（幂等，缺文件即跳过）。
        builder.Services.AddHostedService<PuddingAgent.Services.KeyVaultDescriptionSeeder>();
        // ── DB 种子服务（启动时从 default-data/ 导入配置到 DB）──
        builder.Services.AddSingleton<DataSeedService>();
        // ── Agent 模板文件服务（模板 manifest 读写 + 头像解析）──
        builder.Services.AddSingleton(sp => new AgentTemplateFileService(
            sp.GetRequiredService<PuddingDataPaths>(),
            sp.GetRequiredService<AgentAvatarCatalog>(),
            sp.GetRequiredService<ILogger<AgentTemplateFileService>>(),
            Path.Combine(AppContext.BaseDirectory, "default-data", "agent-template-presets")));
        // ── Hermes 基准试题文件服务（运行配置 JSON 读写）──
        builder.Services.AddSingleton<BenchmarkCaseCatalogService>();
        builder.Services.AddSingleton<BenchmarkCaseFileService>();
        builder.Services.AddSingleton<BenchmarkWorkspaceSeedService>();
        builder.Services.AddSingleton<BenchmarkRunService>();
        builder.Services.AddScoped<BenchmarkEvaluationService>();
        // ── Workspace Agent 实例配置与运行目录写入权威 ──
        builder.Services.AddSingleton<WorkspaceAgentFileService>();
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddSingleton<AgentModelPolicyApiFactory>();
            builder.Services.AddSingleton<IAgentModelPolicyAuthorization, ManagementModelPolicyAuthorization>();
            builder.Services.AddSingleton<IAgentModelPolicyStore>(sp => sp.GetRequiredService<WorkspaceAgentFileService>());
            // ── PA-02 I0 借用目录：无 Work/预算的只读查询 ──
            builder.Services.AddSingleton<IAgentDirectoryStore>(sp => new WorkspaceAgentDirectoryStore(
                sp.GetRequiredService<WorkspaceAgentFileService>(), sp.GetRequiredService<PuddingCode.Configuration.PuddingDataPaths>()));
            builder.Services.AddSingleton<AgentDirectoryApiFactory>();
            // ── PA-05B 工具目录查询：真实 catalog 只读适配，无执行入口 ──
            builder.Services.AddSingleton<IToolCatalogSource>(sp =>
                new PuddingToolCatalogAdapter(sp.GetRequiredService<PuddingCode.Tools.IPuddingToolCatalogService>()));

            // ── PA-02 I2 Work Observe/Cancel（canonical 控制入口）──
            builder.Services.AddSingleton<IAgentWorkControlBackend, CanonicalAgentWorkControlBackend>();
            builder.Services.AddSingleton<AgentWorkControlApiFactory>();
            builder.Services.AddSingleton<IAgentAuthoringBackend>(sp => new WorkspaceAgentAuthoringBackend(
                sp.GetRequiredService<WorkspaceAgentFileService>(), sp.GetRequiredService<PuddingCode.Configuration.PuddingDataPaths>()));
            builder.Services.AddSingleton<AgentFactoryApiFactory>();
            // ── PA-06/PA-01 P2：模型目录/报价/门禁/评审路由（真实配置权威）──
            builder.Services.AddSingleton<ILlmModelCatalogView, LlmConfigModelCatalogView>();
            builder.Services.AddSingleton<IModelCatalogSource, LlmConfigModelCatalogSource>();
            builder.Services.AddSingleton<ModelCatalogAdapter>();
            builder.Services.AddSingleton<ModelCatalogApiFactory>();
            builder.Services.AddSingleton<IModelQuoteSource>(sp => new CatalogModelQuoteSource(
                sp.GetRequiredService<IModelCatalogSource>()));
            builder.Services.AddSingleton(sp => new ModelAttemptBudgetGate(
                sp.GetRequiredService<ExecutionBudgetStore>(), sp.GetRequiredService<IModelQuoteSource>()));
            // ── PA-01 P2：Runtime 的模型 attempt 预算端口 + PA-06C 动态租约代际 ──
            builder.Services.AddSingleton<IModelAttemptBudgetPort>(sp =>
                new PlatformModelAttemptBudgetPort(sp.GetRequiredService<ModelAttemptBudgetGate>()));
            builder.Services.AddSingleton<ModelLeaseRegistry>();
            builder.Services.AddSingleton(sp => new ReviewModelRouter(
                sp.GetRequiredService<IAgentModelPolicyStore>(), sp.GetRequiredService<ExecutionBudgetStore>(),
                sp.GetRequiredService<IModelCatalogSource>(),
                sp.GetRequiredService<IRuntimeLlmClient>() as IFastLlmProfileSelector));
            // ── PA-03 评审执行链：host gateway → binder → executor → worker ──
            builder.Services.AddSingleton<IRuntimeLlmChatClient, HostRuntimeLlmChatClient>();
            builder.Services.AddSingleton<IReviewModelProvider>(sp => new PlatformReviewModelProvider(
                sp.GetRequiredService<IRuntimeLlmChatClient>(), sp.GetRequiredService<ILlmModelCatalogView>()));
            builder.Services.AddSingleton<IReviewModelLeaseSource, ReviewModelLeaseSource>();
            builder.Services.AddSingleton<IReviewEvaluationBinder>(sp => new ReviewEvaluationBinder(
                sp.GetRequiredService<ReviewModelRouter>(), sp.GetRequiredService<IReviewModelLeaseSource>(),
                sp.GetRequiredService<ModelAttemptBudgetGate>()));
            builder.Services.AddSingleton<IReviewExecutor, ReviewExecutor>();
            builder.Services.AddSingleton<ReviewJobCoordinator>();
            builder.Services.AddSingleton<ReviewAttemptReconciler>();
            builder.Services.AddSingleton(sp => new ReviewJobWorker(
                sp.GetRequiredService<ReviewJobStore>(), sp.GetRequiredService<ReviewJobCoordinator>(),
                reconciler: sp.GetRequiredService<ReviewAttemptReconciler>()));
            builder.Services.AddHostedService<ReviewWorkerHostedService>();
            builder.Services.AddOptions<TaskGateOptions>().Bind(builder.Configuration.GetSection("TaskGates"));
            builder.Services.AddTaskGateWorker();
        builder.Services.AddSingleton<PuddingAgentConfiguration.Contracts.IAgentConfigurationStore>(sp =>
            sp.GetRequiredService<WorkspaceAgentFileService>());
        builder.Services.AddSingleton<AgentConfigurationApiFactory>();
        // /effort 命令的窄写入端口：与聊天面板下拉共用同一份 Agent 配置，
        // 避免「命令一套、面板一套」两头并行。
        builder.Services.AddSingleton<PuddingCode.Platform.IAgentReasoningEffortStore, WorkspaceAgentReasoningEffortStore>();
        builder.Services.AddSingleton<IWorkspaceAgentCatalog>(sp => sp.GetRequiredService<WorkspaceAgentFileService>());
        builder.Services.AddSingleton<IAgentMainSessionBinder>(sp =>
            sp.GetRequiredService<WorkspaceAgentFileService>());
        builder.Services.AddSingleton<IAgentChannelBinder>(sp =>
            sp.GetRequiredService<WorkspaceAgentFileService>());
        builder.Services.AddSingleton<ChannelConfigurationFileService>();
        builder.Services.AddDataProtection();
        builder.Services.AddSingleton<ChannelDevelopmentTrust>();
        builder.Services.AddSingleton<AgentManifestCatalog>();
        builder.Services.AddSingleton<MessageGatewayIngress>();
        builder.Services.AddSingleton<IMessageGatewayIngress>(
            sp => sp.GetRequiredService<MessageGatewayIngress>());
        builder.Services.AddSingleton<IAgentSelfMaintenanceService>(
            sp => sp.GetRequiredService<WorkspaceAgentFileService>());
        builder.Services.AddSingleton<IWorkspaceAgentQueryService, WorkspaceAgentQueryServiceAdapter>();
        builder.Services.AddSingleton<IAgentRosterProvider, WorkspaceAgentRosterProvider>();
        builder.Services.AddSingleton<IWorkspaceAuditAgentProvider>(sp =>
        {
            var fileService = sp.GetRequiredService<WorkspaceAgentFileService>();
            return new WorkspaceAuditAgentProviderAdapter(
                async (workspaceId, ct) =>
                {
                    var candidate = await fileService.FindFirstEnabledAuditAgentAsync(workspaceId, ct);
                    if (candidate is null) return null;
                    return new WorkspaceAuditAgentProfile
                    {
                        WorkspaceId = candidate.WorkspaceId,
                        AgentInstanceId = candidate.AgentInstanceId,
                        AgentTemplateId = candidate.AgentTemplateId,
                        ProviderId = candidate.ProviderId,
                        ProfileId = candidate.ProfileId,
                        ModelId = candidate.ModelId,
                    };
                });
        });

        // ── 遗留 DB-backed Template/LLM 服务（逐步废弃）────────────────────
        builder.Services.AddSingleton<AgentTemplateProvider>();
        builder.Services.AddSingleton<IAgentTemplateProvider>(sp => sp.GetRequiredService<AgentTemplateProvider>());
        builder.Services.AddSingleton<IWorkspaceProfileProvider>(sp => sp.GetRequiredService<AgentTemplateProvider>());
        builder.Services.AddSingleton<AgentLLMConfigResolver>();
        builder.Services.AddSingleton<ILLMConfigResolver>(sp => sp.GetRequiredService<AgentLLMConfigResolver>());
        builder.Services.AddScoped<AgentRuntimeProfileResolver>();
        builder.Services.AddScoped<IAgentRuntimeProfileResolver>(sp => sp.GetRequiredService<AgentRuntimeProfileResolver>());
        builder.Services.AddScoped<IContextCapacityResolver, ContextCapacityResolver>();
        builder.Services.AddScoped<IAgentInvocationDispatchFactory, AgentInvocationDispatchFactory>();

        // ── ADR-043：Token 使用统计闭环 ────────────────────────────────
        builder.Services.AddSingleton<TokenUsageNormalizer>();
        builder.Services.AddSingleton<TokenUsageRecorder>();
        builder.Services.AddSingleton<ITokenUsageRecorder>(sp => sp.GetRequiredService<TokenUsageRecorder>());
        builder.Services.AddSingleton<LlmGatewayUsageRecorder>();
        builder.Services.AddSingleton<ILlmGatewayUsageRecorder>(sp => sp.GetRequiredService<LlmGatewayUsageRecorder>());
        builder.Services.AddSingleton<TokenUsageDailyAggregateService>();
        builder.Services.AddSingleton<ContextLayerDailyRollupService>();
        builder.Services.AddSingleton<TokenUsageRebuildService>();
        builder.Services.AddSingleton<SessionSteeringService>();
        builder.Services.AddSingleton<ISessionSteeringService>(sp => sp.GetRequiredService<SessionSteeringService>());
        builder.Services.AddScoped<CacheDiagnosticsService>();
        builder.Services.AddScoped<ICacheDiagnosticsService>(sp => sp.GetRequiredService<CacheDiagnosticsService>());
builder.Services.AddScoped<GoodputAttributionService>();
builder.Services.AddScoped<IGoodputAttributionService>(sp => sp.GetRequiredService<GoodputAttributionService>());

        builder.Services.AddDbContextFactory<ControllerDbContext>(opt =>
        {
            opt.UseSqlite(controllerConnStr);
            opt.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
        }, ServiceLifetime.Singleton);

        builder.Services.AddDbContextFactory<MemoryDbContext>(opt =>
        {
            opt.UseSqlite(memoryConnStr);
            opt.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
        }, ServiceLifetime.Singleton);

        builder.Services.AddDbContextFactory<MemoryLibraryDbContext>(opt =>
        {
            opt.UseSqlite(memoryConnStr);
            opt.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
        }, ServiceLifetime.Singleton);

        // ── Session（用于 Auth API 的轻量登录态）──────────────
        builder.Services.AddDistributedMemoryCache();
        builder.Services.AddSession(options =>
        {
            // 与登录态 JWT 的有效期口径一致（7 天）：Session 只是 JWT 缺失时的兼容回退，
            // 不应比 JWT 更早失效而让"刚登录就被踢回登录页"。
            options.IdleTimeout = TimeSpan.FromDays(7);
            options.Cookie.HttpOnly = true;
            options.Cookie.IsEssential = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        });

    }

    private static bool IsDiagnosticsTimelineEnabled(string aspnetcoreEnvironment)
    {
        var value = Environment.GetEnvironmentVariable("PUDDING_DIAGNOSTICS_TIMELINE");
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value.Equals("1", StringComparison.OrdinalIgnoreCase)
                || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || value.Equals("on", StringComparison.OrdinalIgnoreCase);
        }

        return aspnetcoreEnvironment.Equals("Development", StringComparison.OrdinalIgnoreCase);
    }

    // The platform MVC application part discovers the controllers. Keep the filter
    // request-scoped alongside the access check used for command and SSE rechecks.
    private static void AddScopedChat(IServiceCollection services)
    {
        services.AddSingleton<PuddingChatScope.IScopedChatGrants, ScopedChatGrants>();
        services.AddSingleton<PuddingChatScope.IScopedChatSessionService, ScopedChatSessionService>();
        services.AddScoped<PuddingPlatform.Controllers.Api.ScopedChatAccess>();
        services.AddScoped<SessionBootstrapQueryService>();
        services.AddScoped<ScopedChatTurnReader>();
        services.AddScoped<PuddingPlatform.Controllers.Api.ScopedChatAccessFilter>();
    }
}
