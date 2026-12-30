using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Orchestration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Skills.Curation;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Background;
using PuddingRuntime.Services.GoalMode;
using PuddingRuntime.Services.Hooks;
using PuddingRuntime.Services.Messaging;
using PuddingRuntime.Services.Orchestration;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.TaskPlanning;
using PuddingRuntime.Services.Tools;
using PuddingRetrieval.Contracts;
using PuddingRetrieval;
using PuddingFullTextIndex.Contracts;

using PuddingCodeIndex.Contracts;
using PuddingCodeIndex.Storage;

namespace PuddingRuntime;

public static class RuntimeServiceExtensions
{
    /// <summary>注册运行时服务。独立宿主需提供记忆存储和用于直连模型的 ILlmGatewayFactory。
    /// 代码智能由宿主在索引存储之后调用 AddPuddingCodeIntelligence 注册。
    /// 桌面输入、Everything 和插件进程工厂由宿主按能力装配。</summary>
    public static IServiceCollection AddPuddingRuntime(
        this IServiceCollection services,
        IConfiguration? configuration = null)
    {
        if (configuration is not null)
        {
            services.Configure<PuddingCode.Configuration.TaskPlanningOptions>(configuration.GetSection(PuddingCode.Configuration.TaskPlanningOptions.SectionName));
            services.Configure<SubconsciousOptions>(configuration.GetSection(SubconsciousOptions.SectionName));
        }
        else
        {
            services.AddOptions<PuddingCode.Configuration.TaskPlanningOptions>();
            services.AddOptions<SubconsciousOptions>();
        }

        var enableLegacyConsolidationHook = configuration?.GetValue<bool>(
            $"{SubconsciousOptions.SectionName}:{nameof(SubconsciousOptions.EnableLegacyConsolidationHook)}") == true;

        // Standalone hosts can supply their own policies and storage. Reuse the product
        // descriptors with TryAdd where these overrides have always taken precedence.
        services.AddRuntimeSessions();
        services.AddIdleDetection();
        // 注意：心跳编排器（HeartbeatOrchestrator）由产品组合根 PuddingHost 注册并运行
        // （PuddingHost/Services/HeartbeatService.cs + PuddingServiceCollectionExtensions.Runtime.cs），
        // 而产品组合根**不调用** AddPuddingRuntime（见 PuddingServiceCollectionExtensions.Runtime.cs）。
        // 此处不得再注册一份，否则一旦组合方式变化会出现两个编排器争抢同一唤醒队列
        // （重复心跳、重复投递）。

        // ── Goal 模式：连续自主任务循环（pi follow-up 注入模式，默认关闭）──
        if (configuration is not null)
            services.Configure<GoalModeOptions>(configuration.GetSection(GoalModeOptions.SectionName));
        else
            services.AddOptions<GoalModeOptions>();
        services.AddSingleton<IGoalModeService, GoalModeService>();

        // Agent Loop 护栏：优先读系统配置 AgentLoop:Guardrails（可覆盖 MaxToolCallsTotal 等默认值），缺省回退代码默认
        services.AddSingleton(configuration is not null
            ? configuration.GetSection(AgentExecutionGuardrails.SectionName).Get<AgentExecutionGuardrails>() ?? new AgentExecutionGuardrails()
            : new AgentExecutionGuardrails());
        services.Add(ExecutionModule.ExecutionControlRegistry);
        services.AddSingleton<IRuntimeControlService, RuntimeControlService>();
        services.AddHostMetrics();
        services.AddExecutionAdmission();
        services.AddExecutionJournal();

        services.AddTelemetryHooks(configuration);
        // Harness 层工具用法引导：只追加提示文本，不改成功位/退出码；失败必静默。
        services.AddSingleton<IAgentLoopHook, ToolGuidanceHook>();
        services.AddContextHooks();
        // Autodream 触发钩子：默认关闭（PUDDING_MEMORY_DREAM=1 才启用），
        // 且未注册 IMemoryDreamExecutor 时完全惰性 —— 只做判定，不做任何记忆读写。
        services.AddSingleton<IAgentLoopHook, MemoryDreamSchedulerHook>();

        // goal 决策链：注册表（按会话存目标与账本）+ 观测期钩子。
        // 钩子挂既有的 OnLoopCompleteAsync，不改执行服务；默认关闭（PUDDING_GOAL_DECIDER=1 才计算），
        // 开启后也只记决策日志、不改变控制流。
        // 主干侧判定点（GoalContinuationGate）需要拿到同一份注册表；
        // 这里用工厂在首次解析时完成配置，保证全局只有一个实例。
        services.AddSingleton(sp =>
        {
            var registry = new GoalRegistry();
            GoalContinuationGate.Configure(registry);
            return registry;
        });
        services.AddSingleton<IAgentLoopHook, GoalLoopDecisionHook>();
        services.TryAdd(EventingModule.HookPublisherBinding);

        services.AddConsolidationChannel();
        services.TryAdd(SkillsModule.SkillFiles);
        services.TryAdd(SkillsModule.SkillEvolution);
        // G7 薄接线：默认**空**生产者（返回空列表）⇒ 技能整理报告逐字段零回归；真提炼器由后续切片替换本注册。
        // ⚠️ 刻意**不**在此注册 SkillCurationPolicy：阈值必须经论证后由版本化策略对象提供，不得由组合根凭空编造。
        services.TryAddSingleton<ISkillDistillationSource, NullSkillDistillationSource>();
        services.AddOptions<SubconsciousDiagnosticLogOptions>();
        services.TryAdd(SubconsciousModule.JobServices);
        services.AddSubconsciousWorkers(enableLegacyConsolidationHook, enableWorker: true);
        services.AddSessionMaintenance();

        // V5：冻结视觉上下文的进程内通道；Agent 执行入口 push、DirectLlmClient 消费。
        services.Add(ContextModule.FrozenVision);
        services.AddDirectModels();
        services.AddLlmInvocation();
        services.AddMemoryMaintenance();
        services.AddSubconsciousProcessing();
        services.AddProviderRateLimiter();
        // Jev 决策模型：契约在 PuddingCore，实现在 Services；端点/密钥/模型经
        // IJevDecisionOptionsProvider 注入（默认读 IConfiguration 的 Jev 节）。
        services.AddJevModule(useProductUserAgent: false);

        services.AddUserPreferences();

        services.Add(ContextModule.SystemPromptBuilder);
        services.Add(SkillsModule.SessionSummaryStore);
        services.AddSubconsciousRecall();
        services.Add(SkillsModule.AgentMemorySummaryContextBuilder);
        services.AddContextPipeline();
        services.AddSingleton<LlmInvocationPurposeAccessor>();
        services.AddSingleton<CroppedLayersProvider>();
        services.AddSingleton<TimeClusterAnalyzer>();
        services.AddSingleton<MemorySnippetRelevanceCalculator>();
        services.AddSingleton<IContextAssemblyService, ContextAssemblyService>();
        services.AddCompaction();
        services.AddToolInvocation();
        services.AddFileMutations();
        services.Add(ExecutionModule.ExecutionSettings);
        services.Add(OrchestrationModule.InvocationServices);
        services.AddDesignCouncil();
        services.AddOrchestrationExecutors(appendExecutors: true);
        services.TryAddSingleton<IContextTierPlanner, ContextTierPlanner>();
        services.AddSessionExecution();
        services.AddCompositionVersions();

        // P0-5 步骤 5：Composition 恢复服务（跨 1h 超时 / Core 重启水合工具集合）。
        // ICompositionStore 可能未注册 → GetService 返回 null → 恢复静默降级为空集合，不阻断执行。
        services.TryAddSingleton<CompositionRecoveryService>(sp => new CompositionRecoveryService(
            sp.GetRequiredService<AgentSessionManager>(),
            sp.GetService<ICompositionStore>(),
            sp.GetService<ILogger<CompositionRecoveryService>>()));

        // ADR-092 §13.4：Goal 受控检查与 terminal 工具共用同一准入实现（同一实例）。
        // 先注册具体类型再映射两个接口：接口→接口的隐式转换编译期不允许，且具体类型可实现两个接口。
        services.TryAdd(ToolsModule.TerminalPolicy);

        services.AddAgentExecution();
        services.AddRuntimeDispatch();
        services.AddExecutionAvailability();
        services.AddSingleton<AuditLogger>();

        services.AddPuddingToolsFromAssembly(typeof(RuntimeServiceExtensions).Assembly);

        // ICodeIndexStore must be registered before AddPuddingCodeIntelligence，
        // so that the Runtime composition root owns the DB path decision.
        // Registered by concrete type as well: the background reclamation loop needs the
        // maintenance surface, which is intentionally not part of ICodeIndexStore.
        services.TryAddSingleton(sp => CodeIndexModule.OpenIndexStore(sp.GetRequiredService<PuddingDataPaths>()));
        services.TryAddSingleton<ICodeIndexStore>(sp => sp.GetRequiredService<SqliteCodeIndexStore>());

        // ADR-089 R6 B1：检索端口的组合根。
        // 登记内容收敛到 RetrievalServiceCollectionExtensions.AddPuddingRetrievalPort，
        // 因为产品组合根（PuddingHost）走的是另一条装配路径（扫描工具但不调用本方法），
        // 两边必须共用同一份登记，否则 WorkspaceSearchTool 会在启动期解析失败。
        services.AddPuddingRetrievalPort();

        // Batched free-page reclamation. Never runs a full VACUUM; that stays an explicit
        // operator action through SqliteCodeIndexStore.RunFullMaintenanceAsync.
        services.AddHostedService<Services.CodeIndexStorageMaintenanceService>();

        // LLM 余额采样：独立时钟把余额写入 <DataRoot>/databases/llm_usage.db。
        // ⚠️ 产品组合根（PuddingHost）不走本方法，那边必须同样调用（见 Host/Extensions）。
        PuddingRuntime.Services.Llm.LlmUsageSamplingServiceCollectionExtensions.AddPuddingLlmUsageSampling(services);

        services.AddPuddingToolRegistry(configuration);
        services.AddRuntimeControlPorts();

        return services;
    }
}
