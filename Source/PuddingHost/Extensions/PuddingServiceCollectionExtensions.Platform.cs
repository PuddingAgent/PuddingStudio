using PuddingCodeIntelligence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Core;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingController;
using PuddingController.Data;
using PuddingController.Services;
using PuddingHost.Hosting;
using PuddingHost.Secrets;
using PuddingHost.Services;
using PuddingInvocationPipeline;
using PuddingModels.Contracts;
using PuddingPlatform;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Diagnostics;
using PuddingPlatform.Services;
using PuddingPlatform.Services.ExecutionBudgets;
using PuddingPlatform.Services.Models;
using PuddingPlatform.Services.Reviews;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Llm;
using PuddingRuntime.Services.Tools;
using PuddingSecretReferences;
using PuddingStudio.Api;
using PuddingWorkspaceIsolation;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingAgent.Services;

public static partial class PuddingServiceCollectionExtensions
{
    private static void AddPlatformServices(
        WebApplicationBuilder builder,
        PuddingDataPaths dataPaths,
        string aspnetcoreEnvironment)
    {
        AddWorkspaceAndWorkflowServices(builder, dataPaths);
        AddGoalsAndTasks(builder);
        AddChatAndObservability(builder, aspnetcoreEnvironment);
        AddMediaAndExternalAccess(builder);
        AddPlatformStorage(builder, dataPaths);
        AddVaultServices(builder);
        AddAgentsAndReviews(builder, dataPaths);
    }

    private static void AddWorkspaceAndWorkflowServices(
        WebApplicationBuilder builder,
        PuddingDataPaths dataPaths)
    {
        builder.Services.AddDistributedNodes(builder.Configuration, dataPaths);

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

        builder.Services.AddWorkspaceModule(builder.Configuration);
        builder.Services.AddAgentOrchestrationModule();
        builder.Services.AddOrchestrationExecutors();

        // ── Unified Task Pipeline Control Plane + Isolation + Worker（ADR-100）──
        builder.Services.TryAddSingleton(new WarmWorktreePool(Path.Combine(dataPaths.RuntimeRoot, "worktree-pool"),
            builder.Configuration.GetValue("Resources:WarmSlots", 4)));
        builder.Services.TryAddSingleton<IWorkspaceIsolationManager, WorkspaceIsolationManager>();
        builder.Services.TryAddSingleton<PuddingHost.Hosting.WorktreeGarbageCollectorWorker>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<PuddingHost.Hosting.WorktreeGarbageCollectorWorker>());
        builder.Services.AddWorkflowQueue();
        builder.Services.AddWorkflowExecution();
        builder.Services.AddExecutionStoreModule(dataPaths);
        builder.Services.AddChannelSubmitGuard();
        builder.Services.AddConversationCommands();
    }

    private static void AddGoalsAndTasks(WebApplicationBuilder builder)
    {
        builder.Services.AddGoalStores();
        // ── PA-07 07B 扩展注册/管道（仅注册；真实 PluginManager 接入另行决策）──
        builder.Services.AddSingleton<ExtensionRegistry>();
        builder.Services.AddSingleton<ExtensionPipeline>();
        builder.Services.AddGoalEngineModule(builder.Configuration);

        builder.Services.AddConversationModule();

        builder.Services.AddTaskManagementModule(builder.Configuration);
        // 历史配置可能出现 authoritative + Goals 关闭；该条降级为 disabled 并记录 Error，
        // 避免 Core 直接启动失败（其余非法配置仍 fail-closed）。
        builder.Services.AddSingleton<
            IValidateOptions<TaskAutoDispatchOptions>,
            TaskAutoDispatchOptionsStartupValidator>();
        builder.Services.AddTaskSchedulingModule(builder.Configuration);
        builder.Services.AddTaskCommands();
        builder.Services.AddSingleton<IStageModelHealth, StudioStageModelHealth>();
        builder.Services.AddStageRouting();
        builder.Services.AddSingleton<IStageExecutor, StudioStageCli>();
        builder.Services.AddSingleton<IStageExecutor, StudioStageApiExecutor>();
        builder.Services.AddTaskDispatch(builder.Configuration);
    }

    private static void AddChatAndObservability(WebApplicationBuilder builder, string aspnetcoreEnvironment)
    {
        builder.Services.AddChatExecutionModule(builder.Configuration);
        builder.Services.AddSubAgentExecution();
        builder.Services.AddRuntimeExecutionSettings();
        builder.Services.AddHostedService<SubAgentTransientDirectoryGcService>();
        builder.Services.AddSubAgentRuntime();
        builder.Services.AddRuntimeActivity();
        builder.Services.AddHostMetrics();
        builder.Services.AddObservabilityModule(aspnetcoreEnvironment);
    }

    private static void AddMediaAndExternalAccess(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<PuddingAgent.Tools.ImageReaderSourceResolver>();
        builder.Services.AddExternalAccessModule();

        builder.Services.AddPuddingLlmUsageSampling();

        builder.Services.AddMediaModule();
        builder.Services.AddImageGenerationProvider();
        builder.Services.AddMediaStorage();
        builder.Services.AddFeishuMapping();
        builder.Services.AddVisualReasoning();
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
    }

    private static void AddPlatformStorage(WebApplicationBuilder builder, PuddingDataPaths dataPaths)
    {
        builder.Services.AddPuddingController();
        // 统一打开的身份解析依赖 ISessionRepository；PuddingController 只注册了具体实现，这里补接口映射。
        builder.Services.AddSingleton<ISessionRepository>(sp => sp.GetRequiredService<InMemorySessionRepository>());

        builder.Services.AddHostCodeIndexStore(dataPaths);
        builder.Services.AddPuddingCodeIntelligence();

        // U3-B2a / P0 closure: the lifecycle driver of the code-index maintenance component. U3-B1 removed the
        // index scheduler's self-started worker, so an enqueue is serviced only while something pumps the
        // queue; without this hosted service code_index_register_project would enqueue into a queue nobody
        // drains. The service only drives lifecycle and scope attachment - no index logic lives in the Host.
        builder.Services.AddHostedService<CodeIndexMaintenanceHostedService>();

        // ── EF Core / 数据库 ──────────────────────────────────
        var connStr = builder.Configuration.GetConnectionString("Default")
            ?? $"Data Source={Path.Combine(dataPaths.DatabasesRoot, "pudding_platform.db")}";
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

        builder.Services.AddPlatformDatabase(connStr, sqlStatementMetricsEnabled);

        builder.Services.AddStorageModule();

        builder.Services.AddMessagingModule();
    }

    private static void AddVaultServices(WebApplicationBuilder builder)
    {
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
    }

    private static void AddAgentsAndReviews(WebApplicationBuilder builder, PuddingDataPaths dataPaths)
    {
        builder.Services.AddAgentDirectoryModule();
        // ── PA-06/PA-01 P2：模型目录/报价/门禁/评审路由（真实配置权威）──
        builder.Services.AddSingleton<ILlmModelCatalogView, LlmConfigModelCatalogView>();
        builder.Services.AddModelBudgets();
        builder.Services.AddSingleton(sp => new ReviewModelRouter(
            sp.GetRequiredService<IAgentModelPolicyStore>(), sp.GetRequiredService<ExecutionBudgetStore>(),
            sp.GetRequiredService<IModelCatalogSource>(),
            sp.GetRequiredService<IRuntimeLlmClient>() as IFastLlmProfileSelector));
        // ── PA-03 评审执行链：host gateway → binder → executor → worker ──
        builder.Services.AddSingleton<IRuntimeLlmChatClient, HostRuntimeLlmChatClient>();
        builder.Services.AddReviewModule();
        builder.Services.AddHostedService<ReviewWorkerHostedService>();
        builder.Services.AddAgentConfiguration(builder.Configuration);
        builder.Services.AddSingleton<AgentManifestCatalog>();
        builder.Services.AddSingleton<MessageGatewayIngress>();
        builder.Services.AddSingleton<IMessageGatewayIngress>(
            sp => sp.GetRequiredService<MessageGatewayIngress>());
        builder.Services.AddAgentRoster();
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

        builder.Services.AddAgentProfiles();
        builder.Services.AddInvocationDispatch();

        builder.Services.AddUsageModule();

        var controllerConnStr = builder.Configuration.GetConnectionString("Controller")
            ?? $"Data Source={Path.Combine(dataPaths.DatabasesRoot, "pudding_controller.db")}";
        var memoryConnStr = builder.Configuration.GetConnectionString("Memory")
            ?? $"Data Source={Path.Combine(dataPaths.DatabasesRoot, "pudding_memory.db")}";
        builder.Services.AddControllerDatabase(controllerConnStr);
        builder.Services.AddMemoryAndSession(memoryConnStr);
    }
}
