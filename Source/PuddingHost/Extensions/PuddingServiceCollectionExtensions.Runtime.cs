using PuddingFinance.Biying;
using Pudding.ToolPlugins.Contracts;
using Pudding.ToolPlugins.Windows;
using PuddingRuntime.Services.Plugins;
using PuddingEverything.Windows;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingAgent.HomeAssistant;
using PuddingAgent.Services.Events;
using PuddingAgent.Tools;
using PuddingAgentRuntimeBridge;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingFullTextIndex;
using PuddingFullTextIndex.Contracts;
using PuddingFullTextIndex.Infrastructure.Maintenance;
using PuddingFullTextIndex.Infrastructure.Search;
using PuddingHost.Hosting;
using PuddingMemoryEngine;
using PuddingMemoryEngine.Services;
using PuddingPlatform;
using PuddingPlatform.Services.MessageGateway;
using PuddingRuntime;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Background;
using PuddingRuntime.Services.Messaging;
using PuddingRuntime.Services.Search;
using PuddingRuntime.Services.Tools;
using PuddingStudio.Api;

namespace PuddingAgent.Services;

public static partial class PuddingServiceCollectionExtensions
{
    private static void AddRuntimeServices(
        WebApplicationBuilder builder,
        PuddingDataPaths dataPaths,
        IConfiguration bootstrapConfiguration)
    {
        AddSessionsAndMemory(builder, dataPaths, bootstrapConfiguration);
        AddExecutionAndSkills(builder);
        AddFullTextIndex(builder);
        AddAgentTools(builder);
        AddAgentLoopAndMemoryWorkers(builder, bootstrapConfiguration);
        AddRuntimeMessaging(builder);
        AddModelsAndContext(builder, dataPaths);
        AddStudioExecution(builder, dataPaths);
    }

    private static void AddSessionsAndMemory(
        WebApplicationBuilder builder,
        PuddingDataPaths dataPaths,
        IConfiguration bootstrapConfiguration)
    {
        // ── Runtime 核心服务 ─────────────────────────────────
        builder.Services.Configure<TaskPlanningOptions>(bootstrapConfiguration.GetSection(TaskPlanningOptions.SectionName));
        builder.Services.AddRuntimeSessions();
        builder.Services.AddAgentMemoryModule();
        builder.Services.AddUserPreferences();
        builder.Services.AddImportantMemory();
        builder.Services.AddMemoryQuality();
        builder.Services.AddFactMemory();
        builder.Services.AddScoped<PuddingPlatform.Services.IMemoryLibraryAdminService, PuddingPlatform.Services.MemoryLibraryAdminService>();
        builder.Services.AddMemoryRecall();
        builder.Services.AddJsonlSessionLogs(dataPaths);
        builder.Services.AddSubconsciousProcessing();
        builder.Services.AddConversationLogs();
        builder.Services.AddSessionLogSearch();
    }

    private static void AddExecutionAndSkills(WebApplicationBuilder builder)
    {
        builder.Services.AddExecutionControl();
        builder.Services.AddExecutionJournal();
        builder.Services.AddSkillRuntimeFiles();
        builder.Services.AddSingleton<PuddingHost.Controllers.IResidentSkillFiles, ResidentSkillFiles>();
        builder.Services.AddSkillEvolution();
        builder.Services.AddSingleton<SkillEvolutionDeduplicationService>();
        builder.Services.AddSkillTelemetry();
        builder.Services.AddSessionState();
        builder.Services.AddSkillPackages();
    }

    private static void AddFullTextIndex(WebApplicationBuilder builder)
    {
        builder.Services.AddFullTextSearch(builder.Configuration);
        // S5（2026-09-25）：全文索引供给组合的**惰性**工厂 —— 宿主唯一的「拿到协调器」入口。
        // 为什么不直接注册 IFullTextIndexSupplyCoordinator：默认（Enabled=false）下必须
        // 「不解析 scope、不构造协调器组合、不 touch 索引根」；注册成工厂就把
        // 协调器 / staged builder / 语料清点 / 文件租约的实例化推迟到真正进入供给路径之后。
        // 引擎解析出来必须是**查询侧同一个实例**（staged 切换要在它身上失效 reader 缓存，
        // 否则切换后仍会读到旧索引）；因此这里显式要求它实现 IFullTextIndexRootedEngine。
        builder.Services.AddSingleton<IFullTextIndexSupplyCompositionFactory>(sp =>
        {
            var indexOptions = sp.GetRequiredService<FullTextIndexOptions>();
            if (sp.GetRequiredService<IFullTextSearchEngine>() is not IFullTextIndexRootedEngine rootedEngine)
            {
                throw new InvalidOperationException(
                    "S5：IFullTextSearchEngine 的实现必须同时实现 IFullTextIndexRootedEngine" +
                    "（暂存供给需要「语料根 → 索引目录」映射与 reader 缓存失效这两个接缝）。");
            }

            return new LuceneFullTextIndexSupplyCompositionFactory(
                indexOptions,
                rootedEngine,
                stagingOptions => new LuceneSearchEngine(stagingOptions));
        });
        builder.Services.AddIndexSupplyAccessor();
        // U4-7（2026-09-25）：IndexPrebuildService 从 HOSTED-DISABLED 改为**由配置门控**的常驻注册。
        // 默认（system.json 无 FullTextIndex 节 / Enabled=false）下 StartAsync 立即返回、不建索引、零索引 I/O，
        // 因此注册它不改变现网行为（该服务此前根本没被注册）；只有显式 Enabled=true 且 fail-closed 校验通过
        // 才在启动路径之外按 Scopes 预建。
        // S5（2026-09-25）：预建**不再直写引擎**——改为经上面的供给组合向 A1 协调器提交、
        // 轮询到终态（租约 / 预算硬限 / staging / 原子切换都在组件内），且新鲜度改为 per-scope。
        builder.Services.AddHostedService<IndexPrebuildService>();
        builder.Services.AddIndexMaintenance(builder.Configuration);
        builder.Services.AddHostedService<FullTextIndexMaintenanceHostedService>();
        builder.Services.AddIndexStatus();
    }

    private static void AddAgentTools(WebApplicationBuilder builder)
    {
        // 需求 3（2026-11-20）：子代理委派策略的读写口（SubAgentDelegationAdminController 注入它）。
        // 读 IConfiguration（四个键由 SubAgentTool 每次派发实时读取）；
        // 写 data/config/system.json 的 SubAgentDelegation 段 —— 该文件以 reloadOnChange: true
        // 接入配置链，因此写入后下一次派发即生效，无需重启 Core。
        builder.Services.AddSingleton<PuddingAgent.Services.SubAgentDelegationSettingsStore>();
        builder.Services.AddWorkflowTools();

        // ── Home Assistant 工具（2026-10-19，叶子组件 PuddingHomeAssistant）──
        // 配置来自 Agent 私有目录 secrets/home-assistant.json；域策略在组件内执行，
        // 永久黑名单（shell_command/hassio/homeassistant/script/lock/alarm_control_panel/camera）不可配置放开。
        builder.Services.AddSingleton<HaClientFactory>();
        builder.Services.AddSingleton<HaInstanceStore>();
        builder.Services.AddPuddingAgentTool<HaInstancesTool>();
        builder.Services.AddPuddingAgentTool<HaStatesTool>();
        builder.Services.AddPuddingAgentTool<HaHistoryTool>();
        builder.Services.AddPuddingAgentTool<HaCallServiceTool>();

        builder.Services.AddTaskTools();
        builder.Services.AddSubAgentPool();

        builder.Services.AddAgentTools();

        builder.Services.AddScreenCapture();

        // ── 统一 Tool 注册表：Agent 工具统一通过 IPuddingTool/native registry 暴露 ──────────
        // 产品 Host 不调用 AddPuddingRuntime；扫描工具前显式注册其共享配额/缓存运行时。
        builder.Services.AddSingleton(sp => new BiyingFinanceRuntime(
            sp.GetRequiredService<PuddingDataPaths>().SystemConfigFile("biying.api.json")));
        builder.Services.TryAddSingleton<IPluginWorkerFactory>(_ => new WindowsPluginWorkerFactory(ExecutablePluginService.WorkerPath));
        builder.Services.TryAddSingleton<PuddingComputer.Windows.ComputerDesktopSession>();
        builder.Services.TryAddSingleton<IComputerInput, PuddingComputer.Windows.WindowsComputerInput>();
        builder.Services.AddComputerServices();
        // 同一条规矩：workspace_search 的构造参数就是 IRetrievalPort，漏登记会让
        // BuildServiceProvider 的 ValidateOnBuild 在启动期抛 AggregateException。
        builder.Services.AddPuddingRetrievalPort();
        builder.Services.AddPuddingToolsFromAssembly(typeof(PuddingHost.PuddingHostAssemblyMarker).Assembly);
        // Only expose the previous host exports. TaskCommentTool is session-bound.
        builder.Services.AddPuddingAgentTool<SendFileTool>();
        builder.Services.AddPuddingAgentTool<SendImageTool>();
        builder.Services.AddPuddingAgentTool<SendVoiceTool>();
        builder.Services.AddPuddingAgentTool<SlackLookupMemberTool>();
        builder.Services.AddPuddingAgentTool<ComputerSnapshotTool>();
        builder.Services.AddPuddingAgentTool<ComputerActTool>();
        builder.Services.AddPuddingToolsFromAssembly(typeof(PuddingRuntime.RuntimeServiceExtensions).Assembly);
        builder.Services.AddWorkspaceMcp();
        if (OperatingSystem.IsLinux())
            builder.Services.TryAddSingleton<ILiteralFileFilter, LinuxLiteralFileFilter>();
        builder.Services.AddPuddingToolRegistry(builder.Configuration);
        builder.Services.AddEverythingFileSearch<EverythingSdk>();
        builder.Services.AddToolInvocation();

        builder.Services.AddRealtimeDesktopModule(builder.Configuration);
        builder.Services.AddFileMutations();
        builder.Services.AddFileChunks();
    }

    private static void AddAgentLoopAndMemoryWorkers(
        WebApplicationBuilder builder,
        IConfiguration bootstrapConfiguration)
    {
        builder.Services.AddChatHistory();

        builder.Services.AddTerminalModule();
        builder.Services.AddTelemetryHooks(builder.Configuration);
        builder.Services.AddContextHooks();
        builder.Services.AddEmbeddingHook();
        builder.Services.AddChunkIndexing();
        builder.Services.AddSubconsciousOptions(bootstrapConfiguration);

        builder.Services.AddConsolidationChannel();
        builder.Services.AddAutoDream();
        builder.Services.AddSubconsciousRecall();
        builder.Services.AddMemoryOrchestration();
        builder.Services.AddSubconsciousWorkers(
            bootstrapConfiguration.GetValue<bool>($"{SubconsciousOptions.SectionName}:{nameof(SubconsciousOptions.EnableLegacyConsolidationHook)}"),
            bootstrapConfiguration.GetValue<bool>($"{SubconsciousOptions.SectionName}:{nameof(SubconsciousOptions.EnableWorker)}"));
    }

    private static void AddRuntimeMessaging(WebApplicationBuilder builder)
    {
        builder.Services.AddRuntimeEvents();
        builder.Services.AddEventQueue();

        builder.Services.AddInternalEvents();
        builder.Services.AddMemoryJobQueue();
        builder.Services.AddSubconsciousDiagnostics();
        builder.Services.AddMemoryMaintenance();
        builder.Services.AddIdleDetection();
        builder.Services.AddSingleton<HeartbeatOrchestrator>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<HeartbeatOrchestrator>());
        builder.Services.AddExecutionAdmission();
        builder.Services.AddExecutionAvailability();
        builder.Services.AddMessageDelivery();
        builder.Services.AddHostedService<ConversationReplyProjectionWorker>();

        builder.Services.AddEventSubscriptions();

        // IEventHandler 消费者 — 事件系统的唯一边界
        builder.Services.AddSingleton<IEventHandler, AgentEventHandler>();

        // 入站桥：IInternalEventBus → Preprocessor → PriorityQueue 管道入口
        builder.Services.AddHostedService<EventIngressBridge>();

        builder.Services.AddSessionMaintenance();
    }

    private static void AddModelsAndContext(WebApplicationBuilder builder, PuddingDataPaths dataPaths)
    {
        builder.Services.AddProviderRateLimiter();
        // P0-5：Composition 不可变持久化（跨 1h 空闲 + Core 重启恢复 + append-only 工具集合）。
        // PuddingHost 是产品组合根，不调用 RuntimeServiceExtensions.AddPuddingRuntime；
        // 必须在此显式注册，否则 DirectLlmClient 回退纯内存 registry，CompositionSnapshots 永不落库。
        builder.Services.AddConversationMemory();
        builder.Services.AddRuntimeControlPorts();
        builder.Services.AddCompositionVersions();
        builder.Services.AddPersistentRecovery();
        builder.Services.TryAddSingleton<ILlmGatewayFactory, PuddingGateway.Llm.LlmGatewayFactory>();
        builder.Services.AddDirectModels();

        builder.Services.AddJevModule(useProductUserAgent: true);

        builder.Services.AddModelConfigurationModule(dataPaths);

        builder.Services.AddLlmInvocation();

        builder.Services.AddHostContext(dataPaths);
        builder.Services.AddContextPipeline();
        builder.Services.AddCompaction();
        builder.Services.AddCompactionProjection();
        builder.Services.AddSessionExecution();
        builder.Services.AddPersona(builder.Configuration, dataPaths);
        builder.Services.AddAgentExecution();
        builder.Services.AddBuiltInBridge();
    }

    private static void AddStudioExecution(WebApplicationBuilder builder, PuddingDataPaths dataPaths)
    {
        builder.Services.AddStudioCli();
        builder.Services.AddScoped<ICliInboxRouteResolver, PuddingHost.Services.StudioCliInboxRouteResolver>();
        builder.Services.AddSingleton(_ => new PuddingAgentHub.HubPairRateLimit());
        builder.Services.AddSingleton<PuddingAgentHub.HubPeerActivity>();
        builder.Services.AddSingleton(_ => new PuddingAgentHub.HubSteeringInbox(Path.Combine(dataPaths.DatabasesRoot, "peer-steering")));
        builder.Services.AddSingleton<PuddingConversationReadModel.IAgentPeekService, PuddingPlatform.Services.AgentChat.AgentPeekService>();
        builder.Services.AddPuddingAgentTool<PuddingHost.Services.StudioPeekPeerTool>();
        builder.Services.AddPuddingAgentTool<PuddingHost.Services.StudioSteerPeerTool>();
        var coordination = Path.Combine(dataPaths.RuntimeRoot, "cli-coordination");
        builder.Services.AddSingleton(_ => new PuddingAgentHub.HubAnnouncementBoard(Path.Combine(coordination, "boards")));
        builder.Services.AddSingleton(_ => new PuddingAgentHub.HubEventSubscriptions(Path.Combine(coordination, "subscriptions.json")));
        builder.Services.AddPuddingAgentTool<PuddingHost.Services.StudioAnnouncementReadTool>();
        builder.Services.AddPuddingAgentTool<PuddingHost.Services.StudioAnnouncementWriteTool>();
        builder.Services.AddHostedService<PuddingHost.Services.StudioHubEventWorker>();
        PuddingHost.Hosting.LocalMcpService.Register(builder, dataPaths);
        builder.Services.AddHubBudgets(builder.Configuration);
        builder.Services.AddScoped<ICliPeerReplyDelivery, PuddingHost.Services.StudioCliPeerReplyDelivery>();
        builder.Services.AddSingleton<IAgentRuntimeBridgeFactory<TurnExecutionContext>, PuddingHost.Services.StudioRuntimeBridgeFactory>();
        builder.Services.AddTurnExecution();
        builder.Services.AddSingleton<ITurnExecutor, DingTalkTurnExecutor>();
        builder.Services.AddRuntimeDispatch();

        // 复核 P1（停机接线）：可选维护调度必须在停机时协作取消并等待退出。
        builder.Services.AddHostedService(sp => new BackgroundMaintenanceShutdownHostedService(
            sp.GetRequiredService<AgentExecutionService>(),
            sp.GetRequiredService<ILogger<BackgroundMaintenanceShutdownHostedService>>()));
    }
}
