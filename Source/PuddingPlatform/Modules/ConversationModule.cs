using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Conversation;
using PuddingPlatform.Services.Execution;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Snapshot;
using PuddingRuntime.Services;

namespace PuddingPlatform;

public static class ConversationModule
{
    public static IServiceCollection AddExecutionStoreModule(this IServiceCollection services, PuddingDataPaths dataPaths)
    {
        services.TryAddSingleton<SqliteTaskPipelineService>();
        services.TryAddSingleton<ITaskPipelineService>(sp =>
            sp.GetRequiredService<SqliteTaskPipelineService>());
        services.AddHostedService<TaskPipelineWorkerService>();

        // ── Execution Lease + Journal + Control（ADR-059）─────────
        services.AddSingleton<IExecutionLeaseStore, SqliteExecutionLeaseStore>();
        services.AddSingleton<IExecutionJournal, SqliteExecutionJournal>();
        services.AddSingleton<IControlInbox, SqliteControlInbox>();
        services.AddSingleton<IExecutionControlService, ExecutionControlService>();
        services.AddSingleton<IExecutionCommandReader, ExecutionCommandReader>();
        services.AddSingleton<IGatewayCommandRouteReader, GatewayCommandRouteReader>();
        services.AddSingleton<IFeishuRecipientDirectory, FeishuRecipientDirectory>();
        services.AddSingleton<PlatformReadinessProbe>();

        // ── 交互面板内容的**单一真源**：Agent 生成的 HTML 归 Core，不归 Desktop ──
        // 放在这里而不是 Desktop：内容要可寻址、可重放，且不能被传输方式绑死
        // （能力通道就绪时才能推；它一断，面板就等于不可控）。
        // 落盘而非纯内存：画布应活过进程重启 —— 否则「昨晚推的图，今天没了」，
        // 而且没有任何迹象说明它曾经存在过。目录与其他运行时数据同源，便于备份与清理。
        services.AddSingleton<PuddingCore.Panels.IPanelCanvasStore>(
            _ => new PuddingCore.Panels.FilePanelCanvasStore(
                Path.Combine(dataPaths.DataRoot, "panels")));

        // ── 用户标注的**交接面**：Desktop 写，Core 读 ──────────────────────
        // 标注只存在于画布页（WebView2）里，而 Core 的 HTTP 面刻意只读（匿名写入口在
        // 0.0.0.0 绑定下等于把画布交给局域网）。两边本来就共享 {DataRoot}，所以这里
        // 只加一个“读”端口：Agent 的 read_panel 能看画布，也能看用户在画布上画了什么。
        // 单例即可：它不缓存，每次读磁盘，写的及时性由 Desktop 的轮询节拍决定。
        services.AddSingleton<PuddingCore.Panels.IPanelAnnotationFileReader>(
            _ => new PuddingCore.Panels.FilePanelAnnotationFileReader(
                Path.Combine(dataPaths.DataRoot, "panels")));

        // ── Conversation 命令受理（ADR-059）─────────────
        services.AddScoped<SubmitTurnHandler>();
        return services;
    }

    public static IServiceCollection AddConversationCommands(this IServiceCollection services)
    {
        services.AddScoped<IConversationNotificationStore, ConversationNotificationStore>();
        services.AddScoped<IRequestTurnCancellationHandler, RequestTurnCancellationHandler>();
        services.AddScoped<ICreateSteeringHandler, CreateSteeringHandler>();
        services.AddScoped<IRequestCompactionHandler, RequestCompactionHandler>();
        services.AddScoped<ICompactionSessionSuccessor, CompactionSessionSuccessor>();
        services.AddScoped<IConversationAcceptanceStore, ConversationAcceptanceStore>();
        services.AddScoped<AgentUserQuestionService>();
        services.AddScoped<IAgentUserQuestionDispatcher>(sp => sp.GetRequiredService<AgentUserQuestionService>());
        services.AddScoped<IAgentUserQuestionStore>(sp => sp.GetRequiredService<AgentUserQuestionService>());
        services.AddScoped<ISystemStatusSnapshotProvider, SystemStatusSnapshotProvider>();
        services.AddScoped<ISystemCommandHandler, SystemCommandHandler>();
        return services;
    }

    public static IServiceCollection AddConversationModule(this IServiceCollection services)
    {
        // ── Conversation Event Store（ADR-057 Phase 2）────
        services.AddSingleton<IConversationEventStore, ConversationEventStore>();
        services.AddSingleton<ConversationCatalogWriter>();
        services.AddSingleton<PuddingPlatform.Services.AgentChat.ConversationReadModelProjectionStore>();
        services.AddSingleton<PuddingPlatform.Services.AgentChat.ConversationOpenQueryService>();
        services.AddSingleton<PuddingPlatform.Services.AgentChat.AgentMainSessionResolver>();
        AddScopedChat(services);
        services.AddSingleton<ConversationProjector>();
        services.AddSingleton<ConversationCatalogBackfillService>();
        services.AddHostedService<ConversationProjectionWorker>();
        // G4 读放大修复的可执行入口（2026-10-28）：
        // conversation_events 的 command_id 索引按设计不在启动期同步创建，
        // 而 EnsureConversationEventIndexesAsync 此前无生产调用点 ⇒ 已有库永远拿不到索引。
        // 这个 worker 启动 30s 后在后台补齐，缺什么建什么，已全部就绪则直接结束。
        services.AddHostedService<ConversationEventIndexMaintenanceWorker>();
        services.AddSingleton<ChatTelemetryRecorder>();

        // ── Execution Kernel（ADR-059）─────────────────
        services.AddScoped<IExecutionRunCoordinator, ExecutionRunCoordinator>();
        services.AddSingleton<IAgentExecutionSnapshotFactory, AgentExecutionSnapshotFactory>();
        return services;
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

    public static IServiceCollection AddChatExecutionModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ChatMessageRepository>();
        services.AddSingleton<IChatMessageRepository>(sp => sp.GetRequiredService<ChatMessageRepository>());
        services.AddSingleton<ICompactionChatMessageStore>(sp => sp.GetRequiredService<ChatMessageRepository>());
        services.AddSingleton<ITokenUsageEventRepository, TokenUsageEventRepository>();
        services.AddSingleton<IChatMessageBackfillSource, BackfillChatMessageSource>();
        services.AddSingleton<ISkillEvolutionDataAccess, SkillEvolutionDataAccess>();
        services.AddSingleton<IRsiTrajectoryDataAccess, RsiTrajectoryDataAccess>();

        // ── User/Team/Workspace member repositories ──
        services.AddScoped<IAppUserRepository, AppUserRepository>();
        services.AddScoped<ITeamRepository, TeamRepository>();
        services.AddScoped<IWorkspaceMemberRepository, WorkspaceMemberRepository>();
        services.AddSingleton(_ => new ChatExecutionOptions(
            Math.Max(1, configuration.GetValue<int?>("Pudding:ChatExecutionMaxConcurrency")
                ?? ChatExecutionOptions.DefaultMaxConcurrency),
            configuration.GetValue<int?>("Pudding:ChatRecoveryBackoffSeconds") ?? 12));
        services.AddHostedService<ChatExecutionWorker>();
        services.AddSingleton<SubAgentManager>();
        services.AddSingleton<ISubAgentManager>(sp => sp.GetRequiredService<SubAgentManager>());
        services.AddSingleton<ISubAgentRunStore, FileSubAgentRunStore>();
        services.AddSingleton<ISubAgentDiagnosticsService, SubAgentDiagnosticsService>();
        services.AddHostedService<SubAgentConversationProjectionWorker>();
        // 持久池预热（S4 就绪门）。必须注册在投影 worker 之后：
        // 宿主按 DI 注册顺序依次调 StartAsync，预热要晚于中断恢复那一步开始——
        // busy 恢复必须看到已对账的 run（详见 AgentPoolWarmupService 注释与交付 RISKS）。
        // 预热本身只依赖 ISubAgentPool 的 Singleton 实例（启动时才解析，此时全部注册已完成）。
        services.AddHostedService<AgentPoolWarmupService>();
        return services;
    }

    public static IServiceCollection AddJsonlSessionLogs(this IServiceCollection services, PuddingDataPaths dataPaths)
    {
        var jsonlRoot = Path.Combine(dataPaths.DataRoot, "jsonl");
        services.AddSingleton(_ => new PuddingCode.Services.JsonlSessionWriter(jsonlRoot));
        services.AddSingleton(_ => new PuddingCode.Services.JsonlSessionReader(jsonlRoot));
        return services;
    }

    public static IServiceCollection AddConversationLogs(this IServiceCollection services)
    {
        services.AddSingleton<AgentConversationLogService>();
        services.AddSingleton<AgentRawLogMirrorService>();
        services.AddSingleton<AgentDailySummaryService>();
        services.AddSingleton<AgentDailySummaryBatchService>();
        services.AddSingleton<AgentContentSummaryService>();
        services.AddSingleton<IAgentContentSummaryService>(sp => sp.GetRequiredService<AgentContentSummaryService>());
        services.AddSingleton<ChatTranscriptWriter>();
        services.AddSingleton<IChatTranscriptWriter>(sp => sp.GetRequiredService<ChatTranscriptWriter>());
        services.AddSingleton<IRawSessionLogService, RawSessionLogService>();
        return services;
    }

    public static IServiceCollection AddSessionState(this IServiceCollection services)
    {
        services.AddSingleton<SessionRedirectStore>();
        services.AddSingleton<SessionStateStore>();
        return services;
    }

    public static IServiceCollection AddSubAgentPool(this IServiceCollection services)
    {
        services.AddSingleton<SubAgentPool>();
        services.AddSingleton<ISubAgentPool>(
            services => services.GetRequiredService<SubAgentPool>());
        return services;
    }

    public static IServiceCollection AddCompactionProjection(this IServiceCollection services)
    {
        services.AddSingleton<ICompactionEvidenceReader, CompactionEvidenceReader>();
        services.AddSingleton<ISessionCompactionEventEmitter, PuddingPlatform.Services.SessionCompactionEventEmitter>();
        services.AddSingleton<IContextAssemblyEventEmitter, PuddingPlatform.Services.ContextAssemblyEventEmitter>();
        return services;
    }
}
