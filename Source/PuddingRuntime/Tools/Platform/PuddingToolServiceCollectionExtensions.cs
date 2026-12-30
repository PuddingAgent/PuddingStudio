using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Flurl.Http.Configuration;
using PuddingCliQuota;
using PuddingCode.Abstractions;
using PuddingCode.Classification;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingHtml;
using PuddingRuntime.Classification;
using PuddingRuntime.Services;
using PuddingRuntime.Services.DeepSeekWeb;
using PuddingRuntime.Services.Plugins;
using PuddingRuntime.Services.Search;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Tools.Handlers;
using System.Reflection;

namespace PuddingRuntime.Services.Tools;

/// <summary>注册统一 Tool 基础设施。</summary>
public static class PuddingToolServiceCollectionExtensions
{
    /// <summary>由安装 Everything SDK 的宿主选择索引搜索，保留内置递归搜索作为回退。</summary>
    public static IServiceCollection AddEverythingFileSearch<TSdk>(this IServiceCollection services)
        where TSdk : class, IEverythingSdk
    {
        services.TryAddSingleton<IEverythingSdk, TSdk>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFileSearchProvider, EverythingSearchProvider>());
        return services;
    }

    /// <summary>
    /// 注册 Tool registry/catalog/schema 服务。
    /// Agent 可见工具必须显式注册为 IPuddingTool；旧 IAgentSkill 不再被隐式纳入注册表。
    /// </summary>
    public static IServiceCollection AddPuddingToolRegistry(
        this IServiceCollection services,
        IConfiguration? configuration = null)
    {
        services.TryAddSingleton<ISearchAttemptLedger, SearchAttemptLedger>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFileSearchProvider, BuiltInRecursiveFileSearchProvider>());
        services.TryAddSingleton<ITerminalProcessManager>(NoOpTerminalProcessManager.Instance);
        services.TryAddSingleton<IFlurlClientCache, FlurlClientCache>();
        services.TryAddSingleton<IWebClient, FlurlWebClient>();
        services.AddPuddingDeepSeekWeb();
        services.TryAddSingleton<IHtmlToMarkdownConverter, HtmlToMarkdownConverter>();
        services.TryAddSingleton<IHttpFetchContentFormatter, HttpFetchContentFormatter>();
        services.TryAddSingleton<ICliQuotaService, CliQuotaService>();
        services.TryAddSingleton<BookHandler>();
        services.TryAddSingleton<ChapterHandler>();
        services.TryAddSingleton<ReferenceHandler>();
        services.TryAddSingleton<GraphHandler>();
        services.TryAddSingleton<DedupHandler>();
        services.TryAddSingleton<AgentSkillFileService>();
        services.TryAddSingleton<AuditLogger>();
        services.TryAddSingleton<PluginDiagnosticsSink>();
        services.TryAddSingleton<PluginDiagnosticsReader>();
        services.TryAddSingleton<PluginManifestCatalog>();
        services.TryAddSingleton<PluginPackageInstaller>();
        // v1 manifests remain inspectable through the legacy API, but are never executable tools.
        services.TryAddSingleton<ExecutablePluginService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IContextualPuddingToolSource, ExecutablePluginToolSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<PuddingRuntime.Services.AgentLoop.IAgentLoopHook, ExecutablePluginHook>());
        services.AddPuddingTool<AskUserQuestionTool>();
        services.AddPuddingTool<PluginCatalogTool>();
        services.AddPuddingTool<PluginSearchTool>();
        services.AddPuddingTool<PluginUninstallTool>();
        services.AddPuddingTool<PluginImportTool>();
        services.AddPuddingTool<PluginLoadTool>();
        services.AddPuddingTool<PluginUnloadTool>();
        services.AddPuddingTool<PluginDiagnosticsTool>();

        // Activation gaps are recorded here and read back by diagnostics surfaces. The concrete
        // type is the writer, the interface is the read-only view; both point at one instance.
        services.TryAddSingleton<ToolActivationDiagnostics>();
        services.TryAddSingleton<IToolActivationDiagnostics>(sp =>
            sp.GetRequiredService<ToolActivationDiagnostics>());

        services.TryAddSingleton<IPuddingToolRegistry>(sp =>
        {

            // Resolve native tools one at a time instead of asking the container for the whole
            // IPuddingTool sequence: enumeration constructs every tool eagerly, so a single tool
            // with a missing dependency used to abort registry construction and take every other
            // tool down with it.
            var nativeTools = ResolveNativeTools(sp, services);
            var toolSources = sp.GetServices<IPuddingToolSource>().ToList();
            var workspaceToolSources = sp.GetServices<IWorkspacePuddingToolSource>().ToList();

            return new PuddingToolRegistry(
                nativeTools,
                sp.GetRequiredService<IToolPermissionPolicyService>(),
                toolSources: toolSources,
                workspaceToolSources: workspaceToolSources,
                contextualToolSources: sp.GetServices<IContextualPuddingToolSource>().ToList());
        });

        services.TryAddSingleton<IToolPermissionPolicyService, ToolPermissionPolicyService>();
        // Agent 级访问级别（用户 2026-09-19）：权限跟随 Agent 主体。
        // 作为可选依赖注入 PuddingToolExecutionService，未注册的主机退化为纯全局模式。
        services.TryAddSingleton<IAgentAccessLevelService, AgentAccessLevelService>();
        // S5b：完全访问授予服务（S5a 实现）注册为单例，授予管理方（RequestToolApprovalTool →
        // ToolApprovalPortalService）与消费方（AgentFirewall Gate 4）共享同一份进程内存状态。
        services.TryAddSingleton<IAgentFullAccessGrantService, AgentFullAccessGrantService>();
        services.TryAddSingleton<IAgentFirewall>(sp => new AgentFirewall(
            runtime: sp.GetService<IRuntimeControlService>(),
            policySvc: sp.GetService<IToolPermissionPolicyService>(),
            toolRegistry: sp.GetService<IPuddingToolRegistry>(),
            authzSvc: sp.GetService<IToolAuthorizationService>(),
            approvalSvc: sp.GetService<IToolApprovalService>(),
            availabilityProvider: sp.GetService<IAgentExecutionAvailabilityProvider>(),
            logger: sp.GetService<ILogger<AgentFirewall>>(),
            fullAccessGrants: sp.GetService<IAgentFullAccessGrantService>(),
            approvalAuditStore: sp.GetService<IToolApprovalAuditStore>(),
            accessLevels: sp.GetService<IAgentAccessLevelService>()));
        services.TryAddSingleton<IPuddingToolCatalogService, PuddingToolCatalogService>();
        services.TryAddSingleton<PuddingToolSchemaService>();
        services.TryAddSingleton<IToolAuthorizationService, InMemoryToolAuthorizationService>();
        if (configuration is not null)
        {
            services.Configure<ToolApprovalRuntimeOptions>(
                configuration.GetSection(ToolApprovalRuntimeOptions.SectionName));
            services.Configure<ToolApprovalLlmOptions>(
                configuration.GetSection($"{ToolApprovalRuntimeOptions.SectionName}:Llm"));
            // S6a（§14.9）：分类器降级配置（只新增键，不改既有默认值）。
            services.Configure<ToolApprovalClassifierOptions>(
                configuration.GetSection(ToolApprovalClassifierOptions.SectionName));
        }
        else
        {
            services.AddOptions<ToolApprovalRuntimeOptions>();
            services.AddOptions<ToolApprovalLlmOptions>();
            services.AddOptions<ToolApprovalClassifierOptions>();
        }

        services.TryAddSingleton<IToolApprovalLlmProfileResolver, StrictConfiguredToolApprovalLlmProfileResolver>();
        // ADR-091 §4.4/F01：审查依赖缺席（含未注册 ILlmInvocationService / 日志）必须产生 typed
        // 依赖等待，不能让 DI 在解析 reviewer 时直接崩溃。
        services.TryAddSingleton<IToolApprovalLlmClient>(sp => new InvocationToolApprovalLlmClient(
            sp.GetService<PuddingCode.Runtime.ILlmInvocationService>(),
            sp.GetRequiredService<IToolApprovalLlmProfileResolver>(),
            sp.GetService<ILogger<InvocationToolApprovalLlmClient>>()));
        // S3c-1（安全分类器方案 v2 §14.13）：组装分类器管线并注册为 IToolCallClassifier 单例。
        // 仲裁位：Jev 决策端口已注册 ⇒ JevToolCallClassifier；未注册 ⇒ fail-closed 占位（返回 Unknown）。
        // 两种形态都不会让 DI 解析或启动抛异常；管线自带仲裁独立 3000ms 超时。
        services.TryAddSingleton<IToolCallClassifier>(sp => BuildToolCallClassifierPipeline(sp, configuration));
        // S1b（算子抽象接入）：把上面的既有分类器经**适配器**暴露为新算子端口，并登记进场景注册表。
        // 只新增注册、不改既有行；被包装者一行不改、行为逐位不变（适配器只做纯映射）。
        // 注册表按场景键索引，供后续切片按场景解析算子；缺失场景解析会 fail-closed 抛错（不静默放行）。
        services.TryAddSingleton<PuddingRuntime.Operators.Adapters.ToolApprovalOperatorAdapter>(sp =>
            new PuddingRuntime.Operators.Adapters.ToolApprovalOperatorAdapter(
                sp.GetRequiredService<IToolCallClassifier>(),
                sp.GetService<TimeProvider>()));
        services.TryAddSingleton<PuddingCode.Operators.IOperatorRegistry>(sp =>
        {
            var registry = new PuddingRuntime.Operators.OperatorRegistry();
            registry.Register<PuddingCode.Operators.IClassifier>(
                PuddingRuntime.Operators.Adapters.ToolApprovalOperatorAdapter.SceneKeyValue,
                sp.GetRequiredService<PuddingRuntime.Operators.Adapters.ToolApprovalOperatorAdapter>());
            return registry;
        });
        // S6a（§8.2 / §14.9.2）：分类器健康面（服务端权威、进程内）。具体类型供 classifier_status
        // 工具与评审器上报；接口供跨层消费方（PuddingCore 健康端口）。退避基数从配置读取（默认 2000）。
        services.TryAddSingleton<ClassifierHealthReporter>(sp => new ClassifierHealthReporter(
            sp.GetRequiredService<IOptions<ToolApprovalClassifierOptions>>().Value.UnavailableBackoffBaseMs,
            sp.GetService<TimeProvider>()));
        services.TryAddSingleton<IClassifierHealthReporter>(sp => sp.GetRequiredService<ClassifierHealthReporter>());
        // S2b（旁挂按场景键泛化）：把 S1a 的两个旁挂接缝（IOperatorHealthObserver / IOperatorAuditSink）接到
        // **既有**旁挂实现上——此前这两个端口在生产中**没有任何实现**（抽象已定义但无人实现 ⇒ 永远不会被调用）。
        // 纯追加注册：不改动任何既有注册行；具体类型也一并注册，便于诊断面与测试直接解析。
        services.TryAddSingleton<PuddingRuntime.Operators.Adapters.OperatorHealthObserverAdapter>(sp =>
            new PuddingRuntime.Operators.Adapters.OperatorHealthObserverAdapter(
                sp.GetRequiredService<ClassifierHealthReporter>(),
                sp.GetService<ILogger<PuddingRuntime.Operators.Adapters.OperatorHealthObserverAdapter>>()));
        services.TryAddSingleton<PuddingCode.Operators.IOperatorHealthObserver>(sp =>
            sp.GetRequiredService<PuddingRuntime.Operators.Adapters.OperatorHealthObserverAdapter>());
        services.TryAddSingleton<PuddingRuntime.Operators.Adapters.OperatorAuditSinkAdapter>(sp =>
            new PuddingRuntime.Operators.Adapters.OperatorAuditSinkAdapter(
                sp.GetService<IToolApprovalAuditStore>(),
                sp.GetService<ILogger<PuddingRuntime.Operators.Adapters.OperatorAuditSinkAdapter>>()));
        services.TryAddSingleton<PuddingCode.Operators.IOperatorAuditSink>(sp =>
            sp.GetRequiredService<PuddingRuntime.Operators.Adapters.OperatorAuditSinkAdapter>());
        // S6a：仲裁位注册状态（组装管线时写入，供 classifier_status 展示 fail-closed 占位）。
        services.TryAddSingleton<ClassifierArbiterRegistrationState>();
        // S6a：管线可调参数注册为单一事实源（组装管线与 classifier_status 输出阈值共用同一实例）。
        services.TryAddSingleton<ToolCallClassifierPipelineOptions>();

        // S2a：判据解析端口（阈值/门槛的**单一取值来源**）。注册后，已带可选 provider 参数的消费点
        // （管线 / 规则策展器 / Jev 评审器）会自动经端口取值；未配置 ⇒ 端口返回内置默认（等于既有常量）
        // ⇒ 「不配置 = 行为逐位不变」是可验证事实。纯追加注册，未改动任何既有注册行。
        // 若本行不注册，消费点会退回各自的既有常量：功能不变，但门槛无法被集中审计与版本化。
        services.TryAddSingleton<PuddingCode.Operators.IAcceptanceThresholdPolicyProvider>(sp =>
            new PuddingRuntime.Thresholds.DefaultAcceptanceThresholdPolicyProvider(
                sp.GetService<IConfiguration>(),
                sp.GetService<ToolCallClassifierPipelineOptions>()));
        services.TryAddSingleton<IToolApprovalReviewer>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<ToolApprovalRuntimeOptions>>().Value;
            // 未配置时的默认选择（Jev自动审批方案 §3.2）：Jev 决策端口已注册 ⇒ jev；
            // 否则保留旧行为 llm。这是组合期的一次性确定选择，不是运行期跨模型静默回退。
            var reviewer = string.IsNullOrWhiteSpace(options.Reviewer)
                ? sp.GetService<IJevDecisionService>() is not null
                    ? ToolApprovalRuntimeOptions.JevReviewer
                    : ToolApprovalRuntimeOptions.LlmReviewer
                : options.Reviewer.Trim();

            if (string.Equals(reviewer, ToolApprovalRuntimeOptions.LlmReviewer, StringComparison.OrdinalIgnoreCase))
                return ActivatorUtilities.CreateInstance<LlmToolApprovalReviewer>(sp);

            if (string.Equals(reviewer, ToolApprovalRuntimeOptions.JevReviewer, StringComparison.OrdinalIgnoreCase))
                return ActivatorUtilities.CreateInstance<JevToolApprovalReviewer>(sp);

            if (string.Equals(reviewer, ToolApprovalRuntimeOptions.ClassifierReviewer, StringComparison.OrdinalIgnoreCase))
            {
                // S3c-1：分类器链路（IToolCallClassifier 管线 + 审计存储）已在上方注册，
                // 仅当显式配置 Reviewer=classifier 时选中；默认路径仍是 llm，不在此翻转。
                return ActivatorUtilities.CreateInstance<ClassifierToolApprovalReviewer>(sp);
            }

            // ADR-091 §5/F02：生产注册没有 fake 放行路径；即使旧配置传 Reviewer=fake 也必须拒绝。
            // 假实现只能在测试组合里通过显式 DI 注册。
            throw new InvalidOperationException(
                $"ToolApproval reviewer '{options.Reviewer}' is not supported. The production registration only supports 'llm', 'jev', or 'classifier'; inject test doubles through test DI.");
        });
        services.TryAddSingleton<IToolApprovalTicketStore>(sp =>
            sp.GetService<PuddingDataPaths>() is null
                ? new InMemoryToolApprovalTicketStore()
                : ActivatorUtilities.CreateInstance<FileToolApprovalTicketStore>(sp));
        services.TryAddSingleton<IToolApprovalAllowlistStore>(sp =>
            sp.GetService<PuddingDataPaths>() is null
                ? new InMemoryToolApprovalAllowlistStore()
                : ActivatorUtilities.CreateInstance<FileToolApprovalAllowlistStore>(sp));
        services.TryAddSingleton<IToolApprovalAuditStore>(sp =>
            sp.GetService<PuddingDataPaths>() is null
                ? new InMemoryToolApprovalAuditStore()
                : ActivatorUtilities.CreateInstance<FileToolApprovalAuditStore>(sp));
        services.TryAddSingleton<IToolApprovalService, InMemoryToolApprovalService>();
        services.AddPuddingTool<RequestToolApprovalTool>();
        services.AddPuddingTool<ListToolApprovalsTool>();
        services.AddPuddingTool<ClassifierStatusTool>();
        services.AddPuddingTool<PuddingRuntime.Tools.Security.Crypto.SecurityScanTool>();
        services.AddPuddingTool<PuddingRuntime.Tools.Security.Crypto.DecompileInspectTool>();
        // 只读元数据工具：让 agent 能看到“有哪些密钥、各自干什么”，但不碰密钥值。
        services.AddPuddingTool<PuddingRuntime.Tools.Security.KeyVaultListTool>();
        // 密码学工具箱（M1+M2）：编码、摘要、国密、RSA、X.509 与受控 OpenSSL CLI。
        services.AddPuddingTool<PuddingRuntime.Tools.Security.Crypto.EncodingConvertTool>();
        services.AddPuddingTool<PuddingRuntime.Tools.Security.Crypto.CryptoHashTool>();
        services.AddPuddingTool<PuddingRuntime.Tools.Security.Crypto.CryptoSmTool>();
        services.AddPuddingTool<PuddingRuntime.Tools.Security.Crypto.CryptoRsaTool>();
        services.AddPuddingTool<PuddingRuntime.Tools.Security.Crypto.CertParseTool>();
        services.AddPuddingTool<PuddingRuntime.Tools.Security.Crypto.OpenSslTool>();
        services.AddPuddingTool<ComputerInputTool>();
        services.TryAddSingleton<IPuddingToolExecutionService, PuddingToolExecutionService>();

        return services;
    }

    /// <summary>注册一个原生 Pudding Tool，并自动纳入统一注册表。</summary>
    public static IServiceCollection AddPuddingTool<TTool>(this IServiceCollection services)
        where TTool : class, IPuddingTool
    {
        if (HostToolContributions.RegisterBinding(services, typeof(TTool))) return services;
        services.TryAddSingleton<TTool>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPuddingTool, TTool>());
        return services;
    }

    /// <summary>
    /// 注册一个 Agent 可调用工具。原生 IPuddingTool 由 assembly scan 纳入 registry；
    /// 尚未迁移完成的 IAgentSkill 通过显式 adapter 过渡，避免 registry 隐式依赖旧接口。
    /// </summary>
    public static IServiceCollection AddPuddingAgentTool<TTool>(this IServiceCollection services)
        where TTool : class
    {
        if (typeof(TTool) == typeof(SendMessageTool))
        {
            services.TryAddSingleton<SendMessageTool>(sp =>
                new SendMessageTool(sp.GetRequiredService<IServiceScopeFactory>()));
        }
        else if (typeof(TTool) == typeof(ReceiveMessagesTool))
        {
            services.TryAddSingleton<ReceiveMessagesTool>(sp =>
                new ReceiveMessagesTool(sp.GetRequiredService<IServiceScopeFactory>()));
        }
        else
        {
            services.TryAddSingleton<TTool>();
        }

        if (HostToolContributions.RegisterBinding(services, typeof(TTool))) return services;

        if (typeof(IPuddingTool).IsAssignableFrom(typeof(TTool)))
        {
            if (!HasPuddingToolRegistration(services, typeof(TTool)))
            {
                services.AddSingleton<IPuddingTool>(sp =>
                    (IPuddingTool)sp.GetRequiredService<TTool>());
                services.AddSingleton(new PuddingToolRegistrationMarker(typeof(TTool)));
            }

            return services;
        }

        if (!typeof(IAgentSkill).IsAssignableFrom(typeof(TTool)))
        {
            throw new InvalidOperationException(
                $"Tool type '{typeof(TTool).FullName}' must implement IPuddingTool or IAgentSkill.");
        }

        RegisterAdaptedAgentSkillTool<TTool>(services);
        return services;
    }

    /// <summary>
    /// 从程序集自动发现并注册带 <see cref="ToolAttribute"/> 的原生 Pudding Tool。
    /// 用于让新增 Tool 只关注自身实现，不需要修改分发、schema 或执行服务。
    /// </summary>
    public static IServiceCollection AddPuddingToolsFromAssembly(
        this IServiceCollection services,
        Assembly assembly)
    {
        foreach (var toolType in assembly.GetTypes()
                     .Where(t => !t.IsAbstract
                                 && typeof(IPuddingTool).IsAssignableFrom(t)
                                 && t.GetCustomAttribute<ToolAttribute>() is not null))
        {
            if (HostToolContributions.RegisterBinding(services, toolType)) continue;
            if (services.Any(d => d.ServiceType == toolType))
            {
                if (!HasPuddingToolRegistration(services, toolType))
                {
                    services.AddSingleton(typeof(IPuddingTool), sp =>
                        (IPuddingTool)sp.GetRequiredService(toolType));
                    services.AddSingleton(new PuddingToolRegistrationMarker(toolType));
                }

                continue;
            }

            services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(IPuddingTool), toolType));
        }

        return services;
    }

    /// <summary>
    /// Resolves every registered <see cref="IPuddingTool"/> individually, quarantining the ones
    /// whose container activation fails.
    /// <para>
    /// The registry factory must not call <c>GetServices&lt;IPuddingTool&gt;()</c>: that constructs
    /// every tool eagerly, so one missing dependency aborts the whole registry and hides every
    /// unrelated tool with it. Descriptors keep their plain type registration (so
    /// <c>ImplementationType</c> stays observable to callers and tests); only the resolution
    /// strategy changes here.
    /// </para>
    /// </summary>
    private static List<IPuddingTool> ResolveNativeTools(
        IServiceProvider provider,
        IServiceCollection services)
    {
        var diagnostics = provider.GetService<ToolActivationDiagnostics>();
        var resolved = new List<IPuddingTool>();

        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IPuddingTool)))
        {
            if (TryResolveNativeTool(provider, descriptor, out var tool, out var error))
            {
                resolved.Add(tool!);
                continue;
            }

            if (descriptor.ImplementationType is { } toolType && error is not null)
                diagnostics?.Record(ToolActivationFailure.Create(toolType, error));
        }

        return resolved;
    }

    /// <summary>
    /// Resolves a single tool descriptor without letting one failure escape.
    /// Container-registered tool types are resolved through the provider first so the singleton
    /// instance stays identical to <c>GetService&lt;TTool&gt;()</c>; assembly-scanned tools that
    /// are not their own service type are activated from the container's dependency graph.
    /// </summary>
    private static bool TryResolveNativeTool(
        IServiceProvider provider,
        ServiceDescriptor descriptor,
        out IPuddingTool? tool,
        out Exception? error)
    {
        tool = null;
        error = null;

        try
        {
            if (descriptor.ImplementationInstance is IPuddingTool instance)
            {
                tool = instance;
                return true;
            }

            if (descriptor.ImplementationFactory is { } factory)
            {
                tool = factory(provider) as IPuddingTool;
                return tool is not null;
            }

            if (descriptor.ImplementationType is not { } implementationType)
                return false;

            tool = provider.GetService(implementationType) as IPuddingTool;
            if (tool is not null)
                return true;

            tool = (IPuddingTool)ActivatorUtilities.CreateInstance(provider, implementationType);
            return true;
        }
        catch (Exception ex)
        {
            tool = null;
            error = ex;
            return false;
        }
    }

    private static bool HasPuddingToolRegistration(IServiceCollection services, Type toolType) =>
        services.Any(d => d.ServiceType == typeof(IPuddingTool)
                          && (d.ImplementationType == toolType
                              || d.ImplementationInstance?.GetType() == toolType))
        || services.Any(d => d.ServiceType == typeof(PuddingToolRegistrationMarker)
                             && d.ImplementationInstance is PuddingToolRegistrationMarker marker
                             && marker.ToolType == toolType);

    private static void RegisterAdaptedAgentSkillTool<TTool>(IServiceCollection services)
        where TTool : class
    {
        if (services.Any(d => d.ServiceType == typeof(PuddingAgentToolRegistrationMarker)
                              && d.ImplementationInstance is PuddingAgentToolRegistrationMarker marker
                              && marker.ToolType == typeof(TTool)))
        {
            return;
        }

        services.AddSingleton<IPuddingTool>(sp =>
            new AgentSkillToolAdapter((IAgentSkill)sp.GetRequiredService<TTool>()));
        services.AddSingleton(new PuddingAgentToolRegistrationMarker(typeof(TTool)));
    }

    private sealed record PuddingAgentToolRegistrationMarker(Type ToolType);

    private sealed record PuddingToolRegistrationMarker(Type ToolType);

    /// <summary>
    /// 组装分类器管线（S3c-1，方案 v2 §14.13）：<see cref="SystemRuleClassifier"/>（规则快路径）
    /// + 仲裁位（Jev 端口已注册 ⇒ <see cref="JevToolCallClassifier"/>，否则 fail-closed 占位）
    /// + 审计存储 ⇒ <see cref="ToolCallClassifierPipeline"/>。
    /// 仲裁调用有独立 3000ms 超时（管线默认 <see cref="ToolCallClassifierPipelineOptions.DefaultArbiterTimeoutMs"/>）。
    /// Jev 端口未注册时不抛异常：仲裁退化为返回 Unknown 的占位（fail-closed，由管线转 deferred 语义）。
    /// </summary>
    private static IToolCallClassifier BuildToolCallClassifierPipeline(
        IServiceProvider serviceProvider,
        IConfiguration? configuration)
    {
        var ruleClassifier = new SystemRuleClassifier(
            serviceProvider.GetRequiredService<IToolApprovalAllowlistStore>(),
            serviceProvider.GetService<TimeProvider>());

        var jevDecisionService = serviceProvider.GetService<IJevDecisionService>();
        IToolCallClassifier arbiter = jevDecisionService is null
            ? UnregisteredJevArbiterClassifier.Instance
            : new JevToolCallClassifier(
                jevDecisionService,
                configuration?.GetSection(ToolApprovalJevOptions.SectionName).Get<ToolApprovalJevOptions>()
                    ?? new ToolApprovalJevOptions(),
                serviceProvider.GetService<TimeProvider>());

        // S6a：管线可调参数用 DI 注册的单一实例（classifier_status 输出阈值与管线生效值同源）。
        var pipelineOptions = serviceProvider.GetService<ToolCallClassifierPipelineOptions>()
                               ?? new ToolCallClassifierPipelineOptions();

        var pipeline = new ToolCallClassifierPipeline(
            [ruleClassifier],
            arbiter,
            serviceProvider.GetRequiredService<IToolApprovalAuditStore>(),
            serviceProvider.GetService<TimeProvider>(),
            pipelineOptions,
            // 覆盖审计写入失败必须可探查（不得静默吞）：宿主未注册日志时此参数为 null，管线仍可用。
            serviceProvider.GetService<ILogger<ToolCallClassifierPipeline>>(),
            // S2a：门槛取值来源（判据端口）。未注册 ⇒ 退回 pipelineOptions 既有值（默认 0.90），
            // 比较语义 / 降级动作 / 求值序 / 原因码一律不变。
            serviceProvider.GetService<PuddingCode.Operators.IAcceptanceThresholdPolicyProvider>());

        // S6a：健康面登记（幂等，含从未上报者 ⇒ Snapshot 默认 Unknown）+ 仲裁位注册状态
        // （未注册 ⇒ classifier_status 可见 fail-closed 占位）。ClassifierId 全部动态取自实现，
        // 不写死任何厂商名（§8.2 厂商中立）。
        var healthReporter = serviceProvider.GetService<ClassifierHealthReporter>();
        healthReporter?.EnsureRegistered(pipeline.ClassifierId);
        healthReporter?.EnsureRegistered(ruleClassifier.ClassifierId);
        healthReporter?.EnsureRegistered(arbiter.ClassifierId);
        serviceProvider.GetService<ClassifierArbiterRegistrationState>()
            ?.Report(jevDecisionService is not null, arbiter.ClassifierId);

        return pipeline;
    }

    /// <summary>
    /// Jev 决策端口未注册时的仲裁占位（S3c-1）：fail-closed 返回 <see cref="ClassificationOutcome.Unknown"/>，
    /// 由管线按 §14.13.2 场景③④转 <c>classifier.pipeline.arbiter_unavailable</c>（上层再按 §14.7 转 deferred）；
    /// 绝不放行、绝不折叠为 Deny。
    /// </summary>
    internal sealed class UnregisteredJevArbiterClassifier : IToolCallClassifier
    {
        public static readonly UnregisteredJevArbiterClassifier Instance = new();

        private UnregisteredJevArbiterClassifier()
        {
        }

        /// <summary>分类器稳定标识（审计溯源）。</summary>
        public string ClassifierId => "arbiter.not-registered";

        public Task<ClassificationVerdict> ClassifyAsync(
            ToolCallClassificationContext context,
            CancellationToken ct = default)
            => Task.FromResult(new ClassificationVerdict
            {
                Outcome = ClassificationOutcome.Unknown,
                Reason = "IJevDecisionService is not registered in this container; the classification arbiter is unavailable (fail-closed).",
                ReasonCode = "classifier.arbiter.not_registered",
                ClassifierId = ClassifierId,
                ClassifierModel = null,
                AppliedRuleId = null,
            });
    }
}
