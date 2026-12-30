using PuddingFinance.Biying;
using Pudding.ToolPlugins.Contracts;
using Pudding.ToolPlugins.Windows;
using PuddingRuntime.Services.Plugins;
using PuddingEverything.Windows;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Abstractions;
using PuddingCode.Agents;
using PuddingCode.Configuration;
using PuddingCode.Core;
using PuddingCode.Diagnostics;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Services;
using PuddingCode.Tools;
using PuddingAgent.HomeAssistant;
using PuddingAgentRuntimeBridge;
using PuddingAgent.Tools;
using PuddingHost.RealtimeDesktop;
using PuddingRealtimeAgent;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Conversation;
using PuddingPlatform.Services.Execution;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Diagnostics;
using PuddingPlatform.Services.Snapshot;
using PuddingCodeIntelligence;
using PuddingCodeIntelligence.Contracts;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.MessageGateway;
using PuddingPlatform.Services.Mcp;
using PuddingPlatform.Services.Models;
using PuddingPlatform.Services.TaskPlanning;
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
using PuddingRuntime.Services.Search;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Skills.Telemetry;

using PuddingRuntime.Services.SubAgents;
using PuddingRuntime.Services.Tools;
using PuddingRuntime.Services.TaskPlanning;
using PuddingRuntime.Services.TaskTools;
using PuddingRuntime.Services.TodoTools;
using PuddingMemoryEngine;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Services;
using PuddingFullTextIndex;
using PuddingFullTextIndex.Contracts;
using PuddingFullTextIndex.Infrastructure.Search;
using PuddingFullTextIndex.Infrastructure.Maintenance;
using PuddingFullTextIndex.Infrastructure.Supply;
using PuddingFullTextIndex.Infrastructure.Text;
using PuddingAgent.Connectors;
using PuddingHost.Hosting;
using PuddingAgent.Services.Events;
using System.Threading.Channels;

namespace PuddingAgent.Services;

public static partial class PuddingServiceCollectionExtensions
{
    /// <summary>
    /// S3d：局部维护必须与**查询侧共用同一个** <see cref="LuceneSearchEngine"/> 实例。
    /// <para>
    /// 用错实例的后果是静默的：提交成功后失效的是另一个实例的 reader 缓存，查询侧会继续返回旧文档，
    /// 表现为「索引说更新了、搜索却搜不到」。因此这里 fail-closed —— 实现换掉就当场抛错，
    /// 而不是让维护链在后台降级成一个不起作用的东西。
    /// </para>
    /// </summary>
    private static LuceneSearchEngine ResolveLuceneSearchEngine(IServiceProvider sp)
    {
        if (sp.GetRequiredService<IFullTextSearchEngine>() is LuceneSearchEngine engine)
            return engine;

        throw new InvalidOperationException(
            "S3d：IFullTextSearchEngine 的实现必须是 LuceneSearchEngine；"
            + "局部维护要复用它的 scope gate 与 reader 缓存失效接缝，否则提交后查询侧仍读到旧索引。");
    }

    private static void AddRuntimeServices(
        WebApplicationBuilder builder,
        PuddingDataPaths dataPaths,
        IConfiguration bootstrapConfiguration)
    {
        // ── Runtime 核心服务 ─────────────────────────────────
        builder.Services.Configure<TaskPlanningOptions>(bootstrapConfiguration.GetSection(TaskPlanningOptions.SectionName));
        builder.Services.AddScoped<ITaskDelegationPolicy, TaskDelegationPolicy>();
        builder.Services.AddSingleton<AgentSessionManager>();
        builder.Services.AddSingleton<InMemoryRuntimeSessionStore>();
        builder.Services.AddSingleton<SessionMemoryStore>();
        builder.Services.AddSingleton<WorkspaceMemoryStore>();
        builder.Services.AddSingleton<MemoryBoundaryService>();
        builder.Services.AddSingleton<MemoryEngine>();
        builder.Services.AddSingleton<IMemoryEngine>(sp => sp.GetRequiredService<MemoryEngine>());
        builder.Services.AddSingleton<IMemoryIndexer, TagTreeIndexer>();
        builder.Services.AddSingleton<IMemoryLibrary, MemoryLibrary>();
        builder.Services.AddSingleton<IMemoryLibraryConvenience>(sp =>
            new MemoryLibraryConvenience(
                sp.GetRequiredService<IMemoryLibrary>(),
                sp.GetService<IMemoryLlmClient>(),
                sp.GetService<ILLMConfigResolver>()));
        builder.Services.AddSingleton<IUserPreferenceService, UserPreferenceService>();
        builder.Services.AddSingleton<IImportantMemoryService, LibraryImportantMemoryService>();
        builder.Services.AddSingleton<MemoryQualityFilter>();
        builder.Services.AddSingleton<IMemoryLibrarian, MemoryLibrarian>();
        builder.Services.AddSingleton<FactMemoryService>();
        // 事实记忆落库出口：默认 Null（零副作用），只有显式开启才真正写 MemoryFacts。
        // 背景（2026-11-01）：FactMemoryService 生产调用点为 0，MemoryFacts 恒 0 行。
        // 开关打开后，save_memory 在文件写入成功后同时落一条结构化事实。
        if (string.Equals(Environment.GetEnvironmentVariable("PUDDING_MEMORY_FACTS_WRITE"), "1", StringComparison.Ordinal))
            builder.Services.AddSingleton<IFactMemorySink>(sp => new FactMemorySink(sp.GetRequiredService<FactMemoryService>()));
        else
            builder.Services.AddSingleton<IFactMemorySink>(NullFactMemorySink.Instance);
        builder.Services.AddScoped<PuddingPlatform.Services.IMemoryLibraryAdminService, PuddingPlatform.Services.MemoryLibraryAdminService>();
        builder.Services.AddSingleton<MemoryRecallService>();
        builder.Services.AddSingleton<IMemoryRecallService>(sp => sp.GetRequiredService<MemoryRecallService>());
        var jsonlRoot = Path.Combine(dataPaths.DataRoot, "jsonl");
        builder.Services.AddSingleton(_ => new PuddingCode.Services.JsonlSessionWriter(jsonlRoot));
        builder.Services.AddSingleton(_ => new PuddingCode.Services.JsonlSessionReader(jsonlRoot));
        builder.Services.AddSingleton<ISubconsciousTextProcessingService, SubconsciousTextProcessingService>();
        builder.Services.AddSingleton<AgentConversationLogService>();
        builder.Services.AddSingleton<AgentRawLogMirrorService>();
        builder.Services.AddSingleton<AgentDailySummaryService>();
        builder.Services.AddSingleton<AgentDailySummaryBatchService>();
        builder.Services.AddSingleton<AgentContentSummaryService>();
        builder.Services.AddSingleton<IAgentContentSummaryService>(sp => sp.GetRequiredService<AgentContentSummaryService>());
        builder.Services.AddSingleton<ChatTranscriptWriter>();
        builder.Services.AddSingleton<IChatTranscriptWriter>(sp => sp.GetRequiredService<ChatTranscriptWriter>());
        builder.Services.AddSingleton<IRawSessionLogService, RawSessionLogService>();
        builder.Services.AddSingleton<AgentExecutionGuardrails>();
        builder.Services.AddSingleton<AgentProfileProvider>();
        builder.Services.AddSingleton<IAgentWorkspaceGuard, AgentWorkspaceGuard>();
        builder.Services.AddSingleton<ExecutionControlRegistry>();
        builder.Services.AddSingleton<IRuntimeControlService>(sp =>
        {
            var config = sp.GetRequiredService<PuddingDataPaths>();
            var fileConfigLoader = new PuddingFileConfigLoader(config);
            PuddingFuseConfig? fuseConfig = null;
            try
            {
                var sysConfig = fileConfigLoader.LoadSystemAsync().GetAwaiter().GetResult();
                fuseConfig = sysConfig.Config?.Runtime?.Fuse;
            }
            catch { /* use defaults */ }
            return new RuntimeControlService(
                sp.GetService<ILogger<RuntimeControlService>>(),
                maxErrorsInWindow: fuseConfig?.MaxErrorsInWindow,
                warningThreshold: fuseConfig?.WarningThreshold,
                windowSeconds: fuseConfig?.WindowSeconds,
                modeStateFilePath: config.SystemConfigFile("runtime-mode.json"));
        });
        builder.Services.AddHostedService<YoloSignalService>();
        builder.Services.AddSingleton<ExecutionJournal>();
        builder.Services.AddSingleton<CompletionPolicy>();
        builder.Services.AddSingleton<SandboxExecutor>();
        builder.Services.AddSingleton<AgentSkillPackageRegistry>();
        builder.Services.AddSingleton<AgentSkillFileService>();
        builder.Services.AddSingleton<PuddingHost.Controllers.IResidentSkillFiles, ResidentSkillFiles>();
        builder.Services.AddSingleton<ISkillEvolutionTrajectorySource, ConversationSkillEvolutionTrajectorySource>();
        builder.Services.AddSingleton<IAgentSkillEvolutionStore, AgentSkillEvolutionStore>();
        builder.Services.AddSingleton<SkillEvolutionDeduplicationService>();
        builder.Services.AddSingleton<SkillEnforcerService>();
        // RSI-G2：技能使用遥测落点。SkillEnforcerService 的第三个构造参数是
        // 「带默认值的可选参数」，注册本接口后 DI 即注入；不注册则保持 null（既有测试形状不变）。
        // 为什么无条件注册：遥测实现 fail-open（任何 IO/序列化故障只 LogWarning），
        // 且是打分器唯一事实输入 —— 缺它则「有用/从未命中/有负价值」三者不可区分。
        builder.Services.AddSingleton<ISkillUsageTelemetrySink>(sp => new JsonlSkillUsageTelemetrySink(
            sp.GetRequiredService<PuddingDataPaths>().SkillUsageTelemetryRoot,
            sp.GetRequiredService<ILogger<JsonlSkillUsageTelemetrySink>>()));
        builder.Services.AddSingleton<SessionSummaryStore>();
        builder.Services.AddSingleton<SessionRedirectStore>();
        builder.Services.AddSingleton<SessionStateStore>();
        builder.Services.AddSingleton<AgentMemorySummaryContextBuilder>();
        builder.Services.AddSingleton<SkillPackageDownloadService>();
        builder.Services.AddPuddingAgentTool<HttpFetchSkill>();
        // TerminalSkill: registered via assembly scan (AddPuddingToolsFromAssembly) below
        builder.Services.AddSingleton(sp => new FullTextIndexOptions
        {
            IndexRootDirectory = Path.Combine(sp.GetRequiredService<PuddingDataPaths>().DataRoot, "fulltext-index"),
        });
        // U4-7：全文索引「供给参数」从 **Data 目录的 system.json** 的 FullTextIndex 节绑定。
        // 这里必须用 builder.Configuration，而不是 bootstrapConfiguration —— 后者只含 appsettings/环境变量；
        // system.json 是在 PuddingApplicationHost.CreateBuilder 里加到 builder.Configuration 的。
        builder.Services.Configure<FullTextIndexSupplyOptions>(
            builder.Configuration.GetSection(FullTextIndexSupplyOptions.SectionName));
        builder.Services.AddSingleton<IFullTextSearchEngine, LuceneSearchEngine>();
        // A23 S5（2026-10-08）：把**同一个** LuceneSearchEngine 实例再暴露为「索引新鲜度只读探针」，
        // 供 search_grep 的 backend=index 上报「这次查询读的索引有多旧 / 新鲜度能否核实」——
        // 否则索引缺失或构建时刻读不出时，0 命中会被读成「语料里没有」（假否定，ADR-089 §8）。
        // 必须是**查询侧同一实例**（否则会读到别的索引根/缓存），故「解析既有注册再转型」而不是再 new 一个。
        // 转型 fail-closed：实现若摘掉该接口，在**解析时**就抛错，而不是让新鲜度静默变 null（功能静默不生效）。
        builder.Services.AddSingleton<IFullTextIndexFreshnessProbe>(sp =>
        {
            if (sp.GetRequiredService<IFullTextSearchEngine>() is not IFullTextIndexFreshnessProbe probe)
                throw new InvalidOperationException(
                    "A23 S5：IFullTextSearchEngine 的实现必须同时实现 IFullTextIndexFreshnessProbe，"
                    + "否则 search_grep 的 backend=index 无法上报索引新鲜度（查询本身仍可用，但会失去假否定防护）。");
            return probe;
        });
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
        // S-A（2026-10-01）：把上面那个**惰性工厂**升格为「宿主共享的惰性单例访问器」。
        // 为什么必须升格：组合实例此前只在 IndexPrebuildService.PrebuildAsync 里**局部构造**，
        // 其他消费方（状态只读出口 / 后续面板）拿不到它 ⇒ job 台账永远为空。
        // 注意保留 R4 的两条：工厂仍然是惰性的（组合只在真正进入供给路径时才造），
        // 且访问器的 Current **不触发构造** —— 默认关闭时仍然一次都不构造。
        builder.Services.AddSingleton<IFullTextIndexSupplyAccessor, FullTextIndexSupplyAccessor>();
        // U4-7（2026-09-25）：IndexPrebuildService 从 HOSTED-DISABLED 改为**由配置门控**的常驻注册。
        // 默认（system.json 无 FullTextIndex 节 / Enabled=false）下 StartAsync 立即返回、不建索引、零索引 I/O，
        // 因此注册它不改变现网行为（该服务此前根本没被注册）；只有显式 Enabled=true 且 fail-closed 校验通过
        // 才在启动路径之外按 Scopes 预建。
        // S5（2026-09-25）：预建**不再直写引擎**——改为经上面的供给组合向 A1 协调器提交、
        // 轮询到终态（租约 / 预算硬限 / staging / 原子切换都在组件内），且新鲜度改为 per-scope。
        builder.Services.AddHostedService<IndexPrebuildService>();
        // ── S3d（2026-10-28）：全文索引**局部增量维护**接线 ───────────────────
        // 为什么必须接：此前 Maintenance.Enabled 没有任何消费者 —— LuceneFullTextIndexMaintenance
        // 只被组件测试 new 过，宿主即使把配置打开也不会起 watcher，索引因此永久冻结
        // （实测：新建文件后 20 s 内观察不到任何一次索引提交，三态验收报 INCONCLUSIVE）。
        // 保留「默认关闭即零副作用」：下面全部是惰性工厂，Enabled=false 时 StartAsync 直接返回，
        // 不解析 scope、不探目录、不建 watcher、不起线程。
        builder.Services.AddSingleton(_ =>
            builder.Configuration
                .GetSection(FullTextIndexSupplyOptions.SectionName + ":Maintenance")
                .Get<MaintenanceOptions>() ?? new MaintenanceOptions());
        builder.Services.AddSingleton<IResourcePressureProbe, SystemCpuResourcePressureProbe>();
        builder.Services.AddSingleton<IScopeReaderInvalidation>(sp =>
            new SearchEngineScopeReaderInvalidation(ResolveLuceneSearchEngine(sp)));
        builder.Services.AddSingleton<IFullTextSupplyLease>(sp =>
            new FileSupplyLease(sp.GetRequiredService<FullTextIndexOptions>()));
        builder.Services.AddSingleton<IFullTextIndexMaintenanceEngine>(sp =>
        {
            var maintenanceOptions = sp.GetRequiredService<MaintenanceOptions>();
            return new LuceneFullTextIndexMaintenanceEngine(
                ResolveLuceneSearchEngine(sp),
                sp.GetRequiredService<FullTextIndexOptions>(),
                sp.GetRequiredService<IFullTextSupplyLease>(),
                maintenanceOptions.LeaseWaitUpperBound,
                sp.GetRequiredService<IScopeReaderInvalidation>());
        });
        builder.Services.AddSingleton<IFullTextIndexMaintenance>(sp =>
            new LuceneFullTextIndexMaintenance(
                sp.GetRequiredService<FullTextIndexOptions>(),
                sp.GetRequiredService<MaintenanceOptions>(),
                sp.GetRequiredService<IFullTextIndexMaintenanceEngine>(),
                sp.GetRequiredService<IResourcePressureProbe>(),
                TimeProvider.System));
        builder.Services.AddHostedService<FullTextIndexMaintenanceHostedService>();
        // S-A（2026-10-01）：全文索引**状态只读出口**的数据来源（IndexAdminController 注入它）。
        // 只读 Current（不构造组合）、只用读类文件 API（零副作用）；依赖全部已在上面注册：
        // IConfiguration / IOptionsMonitor<FullTextIndexSupplyOptions> / FullTextIndexOptions /
        // IFullTextSearchEngine / IFullTextIndexSupplyAccessor。
        builder.Services.AddSingleton<FullTextIndexStatusProbe>();
        // S-A2（2026-10-01）：符号 / 代码索引块的只读探针。依赖全部已在上面注册：
        // ICodeIndexMaintenance / ICodeIndexScopeRegistry / ICodeProjectRegistry（AddPuddingCodeIntelligence）
        // 与 PuddingDataPaths（PuddingApplicationHost 注册的实例）。只调用查询型 API，不打开写事务。
        builder.Services.AddSingleton<CodeIndexStatusProbe>();
        // 需求 3（2026-11-20）：子代理委派策略的读写口（SubAgentDelegationAdminController 注入它）。
        // 读 IConfiguration（四个键由 SubAgentTool 每次派发实时读取）；
        // 写 data/config/system.json 的 SubAgentDelegation 段 —— 该文件以 reloadOnChange: true
        // 接入配置链，因此写入后下一次派发即生效，无需重启 Core。
        builder.Services.AddSingleton<PuddingAgent.Services.SubAgentDelegationSettingsStore>();
        builder.Services.AddPuddingAgentTool<SearchGrepTool>();

        // ── Smart 工作流工具（角色化子代理）──
        builder.Services.AddPuddingAgentTool<SmartExploreTool>();
        builder.Services.AddPuddingAgentTool<SmartResearchTool>();
        builder.Services.AddPuddingAgentTool<SmartPlanTool>();
        builder.Services.AddPuddingAgentTool<SmartReviewTool>();
        builder.Services.AddPuddingAgentTool<SmartDevelopTool>();
        builder.Services.AddPuddingAgentTool<SmartDeployTool>();
        builder.Services.AddPuddingAgentTool<SmartTestTool>();

        builder.Services.AddPuddingAgentTool<LlmResourcePoolTool>();
        builder.Services.AddPuddingAgentTool<ReadOfficeDocumentTool>();

        // ── Home Assistant 工具（2026-10-19，叶子组件 PuddingHomeAssistant）──
        // 配置来自 Agent 私有目录 secrets/home-assistant.json；域策略在组件内执行，
        // 永久黑名单（shell_command/hassio/homeassistant/script/lock/alarm_control_panel/camera）不可配置放开。
        builder.Services.AddSingleton<HaClientFactory>();
        builder.Services.AddSingleton<HaInstanceStore>();
        builder.Services.AddPuddingAgentTool<HaInstancesTool>();
        builder.Services.AddPuddingAgentTool<HaStatesTool>();
        builder.Services.AddPuddingAgentTool<HaHistoryTool>();
        builder.Services.AddPuddingAgentTool<HaCallServiceTool>();

        // ── TB-06：工作区任务四工具（task_list/task_get/task_claim/task_update）──
        builder.Services.AddPuddingAgentTool<TaskListTool>();
        builder.Services.AddPuddingAgentTool<TaskGetTool>();
        builder.Services.AddPuddingAgentTool<TaskClaimTool>();
        builder.Services.AddPuddingAgentTool<TaskUpdateTool>();
        builder.Services.AddPuddingAgentTool<GoalResumeTool>();

        // ── Todo 拆解三工具（todo_write/todo_read/todo_check，设计 2026-09-16 TD-1）──
        builder.Services.AddPuddingAgentTool<TodoWriteTool>();
        builder.Services.AddPuddingAgentTool<TodoReadTool>();
        builder.Services.AddPuddingAgentTool<TodoCheckTool>();

        builder.Services.AddPuddingTool<SubAgentTool>();
        builder.Services.AddSingleton<SubAgentPool>();
        builder.Services.AddSingleton<ISubAgentPool>(
            services => services.GetRequiredService<SubAgentPool>());

        builder.Services.AddSingleton<MemoryExplorerSubAgent>();
        builder.Services.AddPuddingTool<MemoryLibraryTool>();

        // ── 记忆增强 Tools（P0：save / manage / grep）──────────
        builder.Services.AddPuddingTool<SaveMemoryTool>();

        builder.Services.AddPuddingTool<ManageMemoryTool>();

        builder.Services.AddPuddingTool<GrepMemoryTool>();

        builder.Services.AddPuddingTool<QuerySessionsTool>();

        builder.Services.AddPuddingTool<QuerySessionLogsTool>();

        // ── 消息系统工具：Agent 可通过消息系统双向发送/拉取消息 ───────
        builder.Services.AddSingleton<SendMessageTool>(sp =>
            new SendMessageTool(sp.GetRequiredService<IServiceScopeFactory>()));
        builder.Services.AddPuddingAgentTool<SendMessageTool>();

        builder.Services.AddSingleton<ReceiveMessagesTool>(sp =>
            new ReceiveMessagesTool(sp.GetRequiredService<IServiceScopeFactory>()));
        builder.Services.AddPuddingAgentTool<ReceiveMessagesTool>();

        builder.Services.AddSingleton<ListAgentsTool>(sp =>
            new ListAgentsTool(sp.GetRequiredService<IServiceScopeFactory>()));
        builder.Services.AddPuddingAgentTool<ListAgentsTool>();
        builder.Services.AddPuddingAgentTool<ListFeishuRecipientsTool>();

        // ── 子代理管理工具（ADR-016 扩展）──────────────────────
        builder.Services.AddPuddingAgentTool<QuerySubAgentsTool>();

        // ── 主动心跳系统工具：sleep / goal_read / goal_update ────
        builder.Services.AddPuddingTool<AgentSleepTool>();

        builder.Services.AddPuddingTool<GoalReadTool>();

        builder.Services.AddPuddingTool<GoalUpdateTool>();

        // ── Agent 自我诊断工具：工具耗时统计 / 缓存健康检查 ──────────
        builder.Services.AddPuddingTool<AgentDiagnosticsTool>();

        // ── 会话上下文手动压缩工具：Agent 自主决定压缩时机 ──────────
        builder.Services.AddPuddingTool<SessionCompactTool>();

        // ── 潜意识管道触发工具：手动触发 Auto-Dream / 经验提取 / 技能改进 ──────────
        builder.Services.AddPuddingTool<SubconsciousTriggerTool>();

        // ── 屏幕采集后端（screen_capture 工具的自用能力：多屏 / 区域 / 窗口截图）──────
        builder.Services.AddSingleton<PuddingHost.ScreenCapture.IScreenCaptureBackend, PuddingHost.ScreenCapture.WindowsScreenCaptureBackend>();

        // ── 统一 Tool 注册表：Agent 工具统一通过 IPuddingTool/native registry 暴露 ──────────
        // 产品 Host 不调用 AddPuddingRuntime；扫描工具前显式注册其共享配额/缓存运行时。
        builder.Services.AddSingleton(sp => new BiyingFinanceRuntime(
            sp.GetRequiredService<PuddingDataPaths>().SystemConfigFile("biying.api.json")));
        builder.Services.TryAddSingleton<IPluginWorkerFactory>(_ => new WindowsPluginWorkerFactory(ExecutablePluginService.WorkerPath));
        builder.Services.TryAddSingleton<PuddingComputer.Windows.ComputerDesktopSession>();
        builder.Services.TryAddSingleton<IComputerInput, PuddingComputer.Windows.WindowsComputerInput>();
        builder.Services.AddSingleton<PuddingComputer.Connection.IComputerWorker, PuddingComputer.Connection.ComputerWorkerProcess>();
        builder.Services.AddSingleton<PuddingComputer.Connection.ComputerWindowSession>();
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
        builder.Services.AddSingleton<McpConnectionManager>();
        builder.Services.AddSingleton<IMcpConnectionManager>(sp => sp.GetRequiredService<McpConnectionManager>());
        builder.Services.AddSingleton<IWorkspacePuddingToolSource>(sp => sp.GetRequiredService<McpConnectionManager>());
        builder.Services.AddHostedService<McpWorkspaceSkillHostedService>();
        if (OperatingSystem.IsLinux())
            builder.Services.TryAddSingleton<ILiteralFileFilter, LinuxLiteralFileFilter>();
        builder.Services.AddPuddingToolRegistry(builder.Configuration);
        builder.Services.AddEverythingFileSearch<EverythingSdk>();
        builder.Services.AddSingleton<IToolInvocationService, ToolInvocationService>();

        // ── S5/M2 实时桌面助手单窗口文字原型（纯 BCL 叶子组件 PuddingRealtimeAgent）──
        // 默认关闭（RealtimeDesktopAgent:Enabled=false）：未显式开启时零观察/审批/模型调用。
        builder.Services.Configure<RealtimeDesktopAgentOptions>(
            builder.Configuration.GetSection(RealtimeDesktopAgentOptions.SectionName));
        builder.Services.TryAddSingleton<IWindowWriteLock, WindowWriteLockRegistry>();
        builder.Services.TryAddSingleton<IRealtimeLlmGatewayFactory, ConfiguredResponsesLlmGatewayFactory>();
        builder.Services.TryAddSingleton<IRealtimeDesktopSpeechRecognizerFactory, PlatformRealtimeDesktopSpeechRecognizerFactory>();
        builder.Services.TryAddSingleton<IRealtimeReadOnlyFrameSourceFactory, ProcessReadOnlyWindowFrameSourceFactory>();
        builder.Services.AddSingleton<IRealtimeDesktopPrototypeService, RealtimeDesktopPrototypeService>();
        builder.Services.AddSingleton<IRealtimeDesktopSessionHub, RealtimeDesktopSessionHub>();
        builder.Services.TryAddSingleton<PtcReadOnlyBridge>();
        builder.Services.AddSingleton<FileMutationQueue>();
        builder.Services.AddSingleton<FileChunkService>();

        // ── 会话历史查询服务 (Repository → Service 分层) ────
        builder.Services.AddSingleton<IChatHistoryService, ChatHistoryService>();
        builder.Services.AddSingleton<MessageTopicService>();

        builder.Services.AddSingleton<SkillRuntime>();
        builder.Services.AddSingleton<ITerminalProcessManager, TerminalProcessManager>();
        // Product composition does not call AddPuddingRuntime. Goal checks and
        // terminal tools must resolve the same command admission policy instance.
        builder.Services.AddSingleton<DefaultTerminalCommandPolicy>();
        builder.Services.AddSingleton<ITerminalCommandPolicy>(
            sp => sp.GetRequiredService<DefaultTerminalCommandPolicy>());
        builder.Services.AddSingleton<PuddingCode.Abstractions.ITerminalCommandAdmission>(
            sp => sp.GetRequiredService<DefaultTerminalCommandPolicy>());
        builder.Services.AddSingleton<IAgentLoopHook, LoggingAgentLoopHook>();
        builder.Services.AddSingleton<IAgentLoopHook, HarnessTelemetryHook>();
        if (builder.Configuration.GetValue(ModelCostFeedbackHook.EnabledKey, true))
            builder.Services.AddSingleton<IAgentLoopHook, ModelCostFeedbackHook>();
        builder.Services.AddSingleton<IAgentLoopHook, ContextHandoffHook>();
        builder.Services.AddSingleton<IAgentLoopHook, RuntimeMeterHook>();
        builder.Services.AddSingleton<IAgentLoopHook, EmbeddingGenerationHook>();
        builder.Services.AddSingleton<ISessionChunkIndexer, SessionChunkIndexer>();
        builder.Services.Configure<SubconsciousOptions>(
            bootstrapConfiguration.GetSection(SubconsciousOptions.SectionName));

        // ── SessionChunkVectors 存量回填 job（WP-L2d，默认关闭）─────────────
        builder.Services.Configure<SessionChunkBackfillOptions>(
            bootstrapConfiguration.GetSection(SessionChunkBackfillOptions.SectionName));
        if (bootstrapConfiguration.GetValue<bool>(
                $"{SessionChunkBackfillOptions.SectionName}:{nameof(SessionChunkBackfillOptions.Enabled)}"))
        {
            builder.Services.AddHostedService<SessionChunkBackfillService>();
        }

        // ── 潜意识记忆系统（阶段 2：LLM 抽取与后台整合）────────────────
        var subconsciousChannel = Channel.CreateUnbounded<ConsolidationJob>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });
        builder.Services.AddSingleton(subconsciousChannel);
        builder.Services.AddSingleton<AutoDreamService>();
        builder.Services.AddSingleton<SubconsciousRecallPipeline>();
        builder.Services.AddSingleton<ISubconsciousOrchestrator, SubconsciousOrchestrator>();
        if (bootstrapConfiguration.GetValue<bool>(
                $"{SubconsciousOptions.SectionName}:{nameof(SubconsciousOptions.EnableLegacyConsolidationHook)}"))
        {
            builder.Services.AddSingleton<SubconsciousConsolidationHook>();
            builder.Services.AddSingleton<IAgentLoopHook>(sp => sp.GetRequiredService<SubconsciousConsolidationHook>());
        }
        if (bootstrapConfiguration.GetValue<bool>(
                $"{SubconsciousOptions.SectionName}:{nameof(SubconsciousOptions.EnableWorker)}"))
        {
            builder.Services.AddHostedService<SubconsciousWorkerService>();
        }

        // ── 流式事件总线（可观测性基础设施）────────────────────────────
        builder.Services.AddSingleton<StreamingEventBus>();
        builder.Services.AddSingleton<IStreamingEventBus>(sp => sp.GetRequiredService<StreamingEventBus>());
        builder.Services.AddSingleton<SseEventForwarder>();

        // ── 内部事件系统（ADR-016 V3：纯管道架构）─────────────────────
        // 事件系统只依赖 IEventHandler 接口，不感知 Cron/Connector/Agent 等外部系统。

        // 核心管道组件
        builder.Services.AddSingleton<EventPreprocessor>();
        builder.Services.AddSingleton<IEventPreprocessor>(sp => sp.GetRequiredService<EventPreprocessor>());
        builder.Services.AddSingleton<PriorityEventQueue>();
        builder.Services.AddSingleton<IPriorityEventQueue>(sp => sp.GetRequiredService<PriorityEventQueue>());

        // 事件总线（进程内 pub/sub）
        builder.Services.AddSingleton<InternalEventBus>();
        builder.Services.AddSingleton<IInternalEventBus>(sp => sp.GetRequiredService<InternalEventBus>());
        builder.Services.AddSingleton<IHookPublisher, HookPublisher>();
        builder.Services.AddSingleton<ISubconsciousJobQueue, SubconsciousJobQueue>();
        builder.Services.AddOptions<SubconsciousDiagnosticLogOptions>();
        builder.Services.AddSingleton<ISubconsciousDiagnosticLog, SubconsciousDiagnosticLog>();
        builder.Services.AddSingleton<ISubconsciousRuntimeControl, SubconsciousRuntimeControlService>();
        builder.Services.AddSingleton<SubconsciousJobScheduler>();
        builder.Services.TryAddSingleton<MemoryMaintenancePlanValidator>();
        builder.Services.TryAddSingleton<MemoryWriteCommandValidator>();
        builder.Services.TryAddSingleton<IMemoryWriteCoordinator, MemoryWriteCoordinator>();
        builder.Services.TryAddSingleton<SubconsciousPlanGenerationService>();
        builder.Services.TryAddSingleton<MemoryWikiPageUpdateService>();
        builder.Services.TryAddSingleton<WikiPageWriteEntry>();
        builder.Services.AddSingleton<IdleDetector>();
        builder.Services.AddSingleton<IIdleDetector>(sp => sp.GetRequiredService<IdleDetector>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<IdleDetector>());

        // ── 主动心跳系统（空闲驱动 + 多 Agent 队列 + 尽力模式 + 哲学引导）────
        builder.Services.AddSingleton<AgentWakeQueue>();
        builder.Services.AddSingleton<HeartbeatOrchestrator>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<HeartbeatOrchestrator>());
        builder.Services.AddSingleton<IAgentExecutionStateRegistry, AgentExecutionStateRegistry>();
        builder.Services.AddSingleton<AgentExecutionAdmissionCoordinator>();
        builder.Services.AddSingleton<IAgentExecutionAvailabilityProvider, DefaultAgentExecutionAvailabilityProvider>();
        builder.Services.AddSingleton<MessageDeliveryDispatcher>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<MessageDeliveryDispatcher>());
        builder.Services.AddHostedService<ConversationReplyProjectionWorker>();

        // 订阅管理
        builder.Services.AddPuddingAgentTool<EventSubscriptionTool>();
        builder.Services.AddSingleton<IEventSubscriptionTool>(sp => sp.GetRequiredService<EventSubscriptionTool>());

        // IEventHandler 消费者 — 事件系统的唯一边界
        builder.Services.AddSingleton<IEventHandler, AgentEventHandler>();

        // 入站桥：IInternalEventBus → Preprocessor → PriorityQueue 管道入口
        builder.Services.AddHostedService<EventIngressBridge>();

        // 分发器：PriorityQueue 出队 → IEventHandler.HandleAsync()
        // HOSTED-DISABLED: builder.Services.AddHostedService<EventDispatcher>();
        // Lifecycle hook subscriber: session.compressed -> durable subconscious job.
        // EventIngressBridge deliberately skips hook lifecycle events, so this
        // subscriber is the single owner of memory-maintenance enqueueing.
        builder.Services.AddHostedService<SessionCompressedMemoryMaintenanceHook>();

        builder.Services.AddSingleton<ProviderRateLimiter>();
        // P0-5：Composition 不可变持久化（跨 1h 空闲 + Core 重启恢复 + append-only 工具集合）。
        // PuddingHost 是产品组合根，不调用 RuntimeServiceExtensions.AddPuddingRuntime；
        // 必须在此显式注册，否则 DirectLlmClient 回退纯内存 registry，CompositionSnapshots 永不落库。
        builder.Services.AddConversationMemory();
        builder.Services.AddRuntimeControlPorts();
        builder.Services.TryAddSingleton<ICompositionVersionRegistry>(sp =>
            new PersistentCompositionVersionRegistry(
                sp.GetService<ICompositionStore>(),
                sp.GetService<ILogger<PersistentCompositionVersionRegistry>>()));
        builder.Services.TryAddSingleton<CompositionRecoveryService>(sp => new CompositionRecoveryService(
            sp.GetRequiredService<AgentSessionManager>(),
            sp.GetService<ICompositionStore>(),
            sp.GetService<ILogger<CompositionRecoveryService>>(),
            // P0-5 缺陷修复：传入持久化注册表单例，RecoverAsync 同时恢复已持久化版本
            //（写穿从 max+1 继续）；若被覆盖为非 Persistent 实现则转型失败 → 版本恢复 no-op，工具恢复不受影响。
            sp.GetService<ICompositionVersionRegistry>() as PersistentCompositionVersionRegistry));
        // The product host does not call AddPuddingRuntime. Both execution and the
        // LLM client must share this accessor to carry the frozen vision route.
        builder.Services.TryAddSingleton<FrozenVisionContextAccessor>();
        builder.Services.TryAddSingleton<ILlmGatewayFactory, PuddingGateway.Llm.LlmGatewayFactory>();
        builder.Services.AddSingleton<IRuntimeLlmClient, DirectLlmClient>();
        builder.Services.AddSingleton<IEmbeddingService, OpenAiEmbeddingService>();

        // ── Jev 决策模型（POST {baseUrl}/api/v1/decide，返回结构化决策数据）────
        // 连接参数（端点/密钥/模型）由 JevDecisionOptionsProvider 从配置 Jev 节 +
        // JEV_* 环境变量 + 可选 KeyVault 解析；密钥只在内存使用，不落日志。
        builder.Services.AddHttpClient(JevDecisionService.HttpClientName, client =>
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
            client.Timeout = TimeSpan.FromSeconds(60);
        });
        builder.Services.AddSingleton<IJevDecisionOptionsProvider, JevDecisionOptionsProvider>();
        builder.Services.AddSingleton<IJevDecisionService, JevDecisionService>();

        // ── 统一 LLM 配置服务（data/config/llm.providers.json，唯一来源）──────────
        // 启动时加载一次，不热重载。DB 不再存储 LLM 配置（简化架构）。
        var fileConfigLoader = new PuddingFileConfigLoader(dataPaths);

        var loadResult = fileConfigLoader.LoadLlmProvidersAsync().GetAwaiter().GetResult();
        if (!loadResult.Success)
        {
            var errorSummary = string.Join("\n  - ", loadResult.Errors);
            throw new InvalidOperationException(
                $"LLM providers config validation failed:\n  - {errorSummary}");
        }

        var llmConfigService = new PuddingFileLlmConfigService(loadResult.Config!);
        builder.Services.AddSingleton(fileConfigLoader);
        builder.Services.AddSingleton(llmConfigService);
        builder.Services.AddSingleton<ILlmConfigService>(llmConfigService);

        // ── 文件式 LLM Provider/Model 管理（A方案：Controller → Service → JSON 文件）──
        builder.Services.AddSingleton<LlmProviderFileService>();
        builder.Services.AddSingleton<ISystemCliDiscovery, PuddingHost.Services.SystemCliDiscovery>();
        builder.Services.AddSingleton<CliProviderService>();
        builder.Services.AddSingleton<IUnifiedModelCatalog, UnifiedModelCatalog>();
        builder.Services.AddSingleton<GlobalModelPoolService>();
        builder.Services.AddSingleton<WorkspaceModelPoolStore>();
        builder.Services.AddSingleton<IModelPoolResolver, ModelPoolResolver>();
        builder.Services.AddSingleton<ILlmResourcePoolService>(sp => sp.GetRequiredService<LlmProviderFileService>());

        // ── 文件式 TTS/ASR 语音 Provider/Model 管理 ──
        builder.Services.AddSingleton<VoiceProviderFileService>();

        // 潜意识/记忆链路只表达“要做哪类 LLM 语义任务”，不再自己实现 provider
        // 解析、密钥注入、协议调用和用量记录。这样后续把子代理、记忆整理或特定
        // Agent 调用封装成工具时，都会经过同一条 LLM 基础设施边界。
        builder.Services.AddSingleton<ILlmProfileResolver, PuddingRuntime.Services.LlmProfileResolver>();
        builder.Services.AddSingleton<ILlmInvocationService, LlmInvocationService>();
        builder.Services.AddSingleton<IMemoryLlmClient, MemoryLlmInvocationClient>();

        // ── 启动环境信息 ──
        builder.Services.AddSingleton(new StartupEnvironmentInfo(dataPaths));
        builder.Services.AddSingleton<SystemPromptBuilder>();
        builder.Services.AddSingleton<ContextAssemblyStore>();
        builder.Services.AddSingleton<ContextUsageSnapshotStore>();
        builder.Services.AddSingleton<IExecutionEnvironmentProvider, DefaultExecutionEnvironmentProvider>();
        builder.Services.AddSingleton<WorkspaceAgentsContextBuilder>();
        builder.Services.AddSingleton<TaskPlannerContextBuilder>();
        builder.Services.AddSingleton<ContextPipeline>();
        builder.Services.AddSingleton<AgentCompactionNotifier>();
        builder.Services.AddSingleton<ContextCompactionOptions>();
        builder.Services.AddSingleton<AgentContextCompactionSummaryGenerator>();
        builder.Services.AddSingleton<ExtractiveContextCompactionSummaryGenerator>();
        builder.Services.AddSingleton<FlashContextCompactionSummaryGenerator>();
        builder.Services.AddSingleton<IContextCompactionSummaryGenerator, CompositeContextCompactionSummaryGenerator>();
        // 压缩协调器：per-session 单飞锁 + 冷却限流 + 历史失效回调。
        // 回调延迟解析 ContextWindowManager，避免 ContextCompactionService → CompactionCoordinator → ContextWindowManager 的构造期循环依赖。
        builder.Services.AddSingleton(sp => new CompactionCoordinator(
            onHistoryInvalidated: sid => sp.GetRequiredService<ContextWindowManager>().InvalidateHistory(sid)));
        builder.Services.AddSingleton<IContextCompactionService, ContextCompactionService>();
        builder.Services.AddSingleton<ICompactionEvidenceReader, CompactionEvidenceReader>();
        builder.Services.AddSingleton<ISessionCompactionEventEmitter, PuddingPlatform.Services.SessionCompactionEventEmitter>();
        builder.Services.AddSingleton<IContextAssemblyEventEmitter, PuddingPlatform.Services.ContextAssemblyEventEmitter>();
        builder.Services.AddSingleton<ContextWindowManager>();
        // 压缩前冲洗（Pre-Compaction Flush）：压缩前用 Flash LLM 提取关键事实。
        // 此前该组合根未注册此服务，ContextWindowManager 静默跳过冲洗，
        // 导致压缩丢失用户偏好/项目事实。
        builder.Services.AddSingleton<PuddingCode.Runtime.IPreCompactionFlushService, PuddingRuntime.Services.PreCompactionFlushService>();
        builder.Services.AddSingleton<ISessionExecutionGate, SessionExecutionGate>();
        // ── Agent Persona 文件读取器 ──
        builder.Services.AddSingleton(sp =>
        {
            var dataDir = builder.Configuration["Pudding:AgentPersonaDir"]
                ?? dataPaths.AgentTemplatesRoot;
            return new AgentPersonaFileProvider(dataDir,
                sp.GetRequiredService<ILogger<AgentPersonaFileProvider>>());
        });
        builder.Services.AddSingleton<SessionArchiver>();
        // 前端改进 #1：工具展示投影（presentation）——发射侧读工具自己声明的 Present（失败/未命中 ⇒ generic）。
        // 用工厂注册 Default，避免容器尝试注入未注册的 presenter 解析器 Func 而导致 Build 校验失败。
        builder.Services.TryAddSingleton<IToolPresentationProjector>(_ => ToolPresentationProjector.Default);
        builder.Services.TryAddSingleton<PuddingRuntime.Services.Diagnostics.CompactionDiagnosticJournal>();
        builder.Services.AddSingleton<AgentExecutionService>();
        builder.Services.AddSingleton<BuiltInApiRuntimeBridgeFactory>();
        builder.Services.AddKeyedSingleton<IAgentRuntimeBridgeFactory<TurnExecutionContext>>("built-in",
            (sp, _) => sp.GetRequiredService<BuiltInApiRuntimeBridgeFactory>());
        builder.Services.AddSingleton<PuddingHost.Services.StudioCliCatalog>();
        builder.Services.TryAddSingleton<PuddingCliQuota.ICliQuotaService, PuddingCliQuota.CliQuotaService>();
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
        builder.Services.AddSingleton(_ =>
        {
            var section = builder.Configuration.GetSection(PuddingHost.Services.StudioHubBudgetOptions.SectionPath);
            return new PuddingHost.Services.StudioHubBudgetOptions(
                section.GetValue<int?>("MessageBudget") ?? PuddingHost.Services.StudioHubBudgetOptions.DefaultMessageBudget,
                section.GetValue<int?>("HopBudget") ?? PuddingHost.Services.StudioHubBudgetOptions.DefaultHopBudget,
                section.GetValue<int?>("ManagerMessageBudget") ?? PuddingHost.Services.StudioHubBudgetOptions.DefaultManagerMessageBudget)
                .Normalized();
        });
        builder.Services.AddSingleton<IWorkspaceCliInstallations>(sp => sp.GetRequiredService<PuddingHost.Services.StudioCliCatalog>());
        builder.Services.AddSingleton<IRuntimeBridgeBindingResolver>(sp => sp.GetRequiredService<PuddingHost.Services.StudioCliCatalog>());
        builder.Services.AddScoped<ICliPeerReplyDelivery, PuddingHost.Services.StudioCliPeerReplyDelivery>();
        builder.Services.AddSingleton<IAgentRuntimeBridgeFactory<TurnExecutionContext>, PuddingHost.Services.StudioRuntimeBridgeFactory>();
        builder.Services.AddSingleton(sp => new TurnExecutorAdapter(
            sp.GetRequiredService<IAgentRuntimeBridgeFactory<TurnExecutionContext>>()));
        builder.Services.AddSingleton<ITurnExecutor, DingTalkTurnExecutor>();
        builder.Services.AddSingleton<IRuntimeAgentDispatcher, RuntimeAgentDispatcher>();

        // 复核 P1（停机接线）：可选维护调度必须在停机时协作取消并等待退出。
        builder.Services.AddHostedService(sp => new BackgroundMaintenanceShutdownHostedService(
            sp.GetRequiredService<AgentExecutionService>(),
            sp.GetRequiredService<ILogger<BackgroundMaintenanceShutdownHostedService>>()));

    }

}
