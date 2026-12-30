using Microsoft.Extensions.Options;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Background;
using PuddingRuntime.Services.Diagnostics;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Tools;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace PuddingRuntime.Services;

/// <summary>共享执行依赖与会话级维护对象。缓冲和流式入口各自管理单次调用的资源与状态。</summary>
internal sealed class AgentTurnOrchestrator
{
    internal BufferedTurnRunner BufferedTurnRunner { get; }
    internal StreamingTurnRunner StreamingTurnRunner { get; }
    internal TurnCompactionCoordinator CompactionCoordinator { get; }
    internal TurnInput Input { get; }
    internal TurnJournal Journal { get; }
    internal TurnModelSettings ModelSettings { get; }
    internal TurnProgressReports ProgressReports { get; }
    internal TurnSteering Steering { get; }
    internal TurnSubAgentRuns SubAgentRuns { get; }
    internal TurnTelemetry Telemetry { get; }
    internal TurnToolAccess ToolAccess { get; }
    internal TurnToolCatalog ToolCatalog { get; }
    internal TurnToolFailures ToolFailures { get; }
    internal TurnToolProtocol ToolProtocol { get; }
    internal WarmPrefixCandidateGenerator WarmPrefixCandidateGenerator { get; }

    /// <summary>
    /// 轮次预算解析（N00 语义）：显式请求的轮次值忠实生效——超限拒绝由上游
    /// SubAgentManager.NormalizeExecutionBudget 按系统护栏完成，本层不做
    /// Math.Min/Math.Max 钳制；未显式请求轮次（0/负数）时回退系统 profile 默认
    /// （AgentLoop:Guardrails.MaxRounds，其默认值派生自契约唯一权威常量
    /// SubAgentExecutionOptions.LargeTaskMaxRounds）。
    /// </summary>
    internal static int ResolveMaxRounds(
        int requestedMaxRounds,
        AgentExecutionGuardrails? guardrails = null)
        => requestedMaxRounds > 0
            ? requestedMaxRounds
            : guardrails is { MaxRounds: > 0 }
                ? guardrails.MaxRounds
                : SubAgentExecutionOptions.LargeTaskMaxRounds;
    // 默认会话驻留时长：provider 前缀缓存通常存活数小时，1h 丢弃内存历史会把
    // 日间空闲后的下一次请求变成全量重水合重传（缓存 miss 主因之一）。
    // 模板 manifest 的 runtime.sessionTimeout 仍可按模板覆盖。
    internal static readonly TimeSpan DefaultSessionTimeout = TimeSpan.FromHours(4);

    internal readonly AgentSessionManager _sessionManager;
    internal readonly InMemoryRuntimeSessionStore _runtimeSessionStore;
    internal readonly IMemoryEngine _memory;
    internal readonly SandboxExecutor _sandbox;
    internal readonly IRuntimeLlmClient _llmClient;
    internal readonly ILlmInvocationService? _llmInvocationService;
    internal readonly SkillRuntime _skillRuntime;
    internal readonly AgentExecutionGuardrails _guardrails;
    internal readonly ExecutionControlRegistry _controlRegistry;
    internal readonly ExecutionJournal _journal;
    internal readonly CompletionPolicy _completionPolicy;
    internal readonly AgentSkillPackageRegistry _skillPackageRegistry;
    internal readonly SkillPackageDownloadService _skillPackageDownloader;
    internal readonly IReadOnlyList<IAgentLoopHook> _hooks;
    internal readonly ContextPipeline _contextPipeline;
    internal readonly IContextAssemblyService? _contextAssemblyService;
    internal readonly ContextWindowManager _contextManager;
    internal readonly IKeyVaultService _keyVaultService;
    internal readonly PuddingCode.Services.JsonlSessionWriter? _jsonlSessionWriter;
    internal readonly ITerminalProcessManager _terminalManager;
    internal readonly Channel<ConsolidationJob>? _subconsciousJobChannel;
    internal readonly bool _hasSubconsciousHook;
    internal readonly bool _enableLegacyAgentExecutionFallback;
    internal readonly IStreamingEventBus? _eventBus;
    internal readonly SessionArchiver? _sessionArchiver;
    internal readonly ITokenUsageRecorder? _tokenUsageRecorder;
    internal readonly ILogger<AgentExecutionService> _logger;
    internal readonly ILlmResolver? _llmResolver; // 可选：为子代理等无 LlmConfig 场景兜底
    internal readonly ISessionStateManager? _ssm;  // ADR-016：会话状态层
    internal readonly IRuntimeActivitySink? _activitySink;
    internal readonly ITelemetryMetricSink? _telemetrySink;
    internal readonly ISubAgentRunStore? _subAgentRunStore; // ADR-021：子代理运行归档
    internal readonly ISubAgentManager? _subAgentManager;   // ADR-021：避免 run 双创建
    internal readonly IToolInvocationService? _toolInvocationService;       // ADR-026：工具调用 facade
    internal readonly ISubAgentInvocationService? _subAgentInvocationService; // ADR-026：子代理调用 facade
    internal readonly ISessionOutputWriter? _sessionOutputWriter;           // ADR-026：会话输出 facade
    internal readonly ISessionEventWriter? _eventWriter;                    // ADR-056-E：统一事件写入
    internal readonly PuddingToolSchemaService? _toolSchemaService;
    internal readonly IRuntimeControlService? _runtimeControl;
    internal readonly ISessionSteeringService? _steeringService;
    internal readonly IConversationEventStore? _conversationEventStore; // P0-2：steering 正文 canonical 留痕
    internal readonly IIdleDetector? _idleDetector;
    internal readonly ContextUsageSnapshotStore? _contextUsageSnapshotStore;
    internal readonly ContextAssemblyStore? _contextAssemblyStore;
    internal readonly IRuntimeExecutionConfigService? _runtimeExecutionConfig;
    internal readonly PtcReadOnlyBridge? _ptcBridge;
    internal readonly SkillEnforcerService? _skillEnforcer;
    internal readonly ISessionExecutionGate _sessionExecutionGate;
    internal readonly IExecutionProgressRegistry? _executionProgress;
    internal readonly IToolPresentationProjector? _toolPresentationProjector; // 前端改进 #1：工具展示投影（presentation）
    internal readonly CompositionRecoveryService? _compositionRecovery; // P0-5 步骤 5：跨 1h/重启水合工具集合

    // V5：冻结视觉上下文通道（进程内 AsyncLocal）。执行入口 push 冻结路由快照，DirectLlmClient 单源消费。
    internal readonly FrozenVisionContextAccessor? _frozenVisionContext;

    /// <summary>
    /// F2：warm-prefix checkpoint 的持久化通道。为 null（未注册/测试替身默认实现）时只做内存替换，
    /// 并如实上报 <c>durableCheckpoint=false</c> + 原因码，绝不假装已持久化。
    /// </summary>
    internal readonly IContextCompactionService? _contextCompactionService;

    /// <summary>
    /// provider 摘要的本地抽取式兜底：provider 摘要失败（典型：重放请求本身超过模型窗口）
    /// 时，用**被替换跨度**生成有界摘要，继续走同一校验/持久提交边界，避免「上下文整理」
    /// 在每个 turn 稳定失败并让内存历史只增不减。为 null 时保持既有 fail-closed 语义。
    /// </summary>
    internal readonly ExtractiveContextCompactionSummaryGenerator? _extractiveSummaryGenerator;
    internal readonly CompactionDiagnosticJournal? _compactionDiagnostics;

    /// <summary>
    /// T5：终态之后的**可选**上下文维护调度（复用既有 gate + logger，无需新增 DI）。
    /// 维护不再出现在 done 帧/结果返回之前的同步路径上。
    /// </summary>
    internal readonly PostTurnMaintenanceScheduler _postTurnMaintenance;

    // LLM 调用提取（审计 P0 #1）
    private AgentExecutionLlmInvoker? _llmInvoker;
    internal AgentExecutionLlmInvoker LlmInvoker => _llmInvoker ??= new AgentExecutionLlmInvoker(
        _llmClient, _llmInvocationService, _keyVaultService, _logger, _contextUsageSnapshotStore,
        _frozenVisionContext);

    // 响应处理提取（审计 P0 #1）
    private AgentExecutionResponseHandler? _responseHandler;
    internal AgentExecutionResponseHandler ResponseHandler => _responseHandler ??= new AgentExecutionResponseHandler(
        _completionPolicy, _journal, _logger);

    internal AgentTurnOrchestrator(
        AgentSessionManager sessionManager,
        InMemoryRuntimeSessionStore runtimeSessionStore,
        IMemoryEngine memory,
        SandboxExecutor sandbox,
        IRuntimeLlmClient llmClient,
        SkillRuntime skillRuntime,
        AgentExecutionGuardrails guardrails,
        ExecutionControlRegistry controlRegistry,
        ExecutionJournal journal,
        CompletionPolicy completionPolicy,
        AgentSkillPackageRegistry skillPackageRegistry,
        SkillPackageDownloadService skillPackageDownloader,
        IEnumerable<IAgentLoopHook> hooks,
        ContextPipeline contextPipeline,
        ContextWindowManager contextManager,
        ILogger<AgentExecutionService> logger,
        ISessionExecutionGate sessionExecutionGate,
        IContextAssemblyService? contextAssemblyService = null,
        ILlmInvocationService? llmInvocationService = null,
        IKeyVaultService? keyVaultService = null,
        PuddingCode.Services.JsonlSessionWriter? jsonlSessionWriter = null,
        ITerminalProcessManager? terminalManager = null,
        Channel<ConsolidationJob>? subconsciousJobChannel = null,
        IStreamingEventBus? eventBus = null,
        SessionArchiver? sessionArchiver = null,
        ILlmResolver? llmResolver = null,
        ISessionStateManager? ssm = null,
        IRuntimeActivitySink? activitySink = null,
        ITelemetryMetricSink? telemetrySink = null,
        ISubAgentRunStore? subAgentRunStore = null,
        ISubAgentManager? subAgentManager = null,
        IToolInvocationService? toolInvocationService = null,
        ISubAgentInvocationService? subAgentInvocationService = null,
        ISessionOutputWriter? sessionOutputWriter = null,
        ISessionEventWriter? eventWriter = null,
        ITokenUsageRecorder? tokenUsageRecorder = null,
        PuddingToolSchemaService? toolSchemaService = null,
        IRuntimeControlService? runtimeControl = null,
        ISessionSteeringService? steeringService = null,
        IIdleDetector? idleDetector = null,
        ContextUsageSnapshotStore? contextUsageSnapshotStore = null,
        SkillEnforcerService? skillEnforcer = null,
        IOptions<SubconsciousOptions>? subconsciousOptions = null,
        IExecutionProgressRegistry? executionProgress = null,
        IConversationEventStore? conversationEventStore = null,
        CompositionRecoveryService? compositionRecovery = null,
        IRuntimeExecutionConfigService? runtimeExecutionConfig = null,
        ContextAssemblyStore? contextAssemblyStore = null,
        FrozenVisionContextAccessor? frozenVisionContext = null,
        IToolPresentationProjector? toolPresentationProjector = null,
        IContextCompactionService? contextCompactionService = null,
        // R2：前后台准入协调器（与消息受理共用同一实例）——可选维护按会话注册为后台工作，
        // 新消息受理时的 ReserveSessionForeground 会立刻取消它。
        PuddingRuntime.Services.Messaging.AgentExecutionAdmissionCoordinator? admissionCoordinator = null,
        // provider 摘要失败的本地兜底（生产 DI 已注册；测试替身可省略以保持旧语义）。
        ExtractiveContextCompactionSummaryGenerator? extractiveSummaryGenerator = null,
        CompactionDiagnosticJournal? compactionDiagnostics = null,
        PtcReadOnlyBridge? ptcBridge = null)
    {
        _ptcBridge = ptcBridge;
        _compactionDiagnostics = compactionDiagnostics;
        _sessionManager      = sessionManager;
        _runtimeSessionStore = runtimeSessionStore;
        _memory              = memory;
        _sandbox             = sandbox;
        _llmClient           = llmClient;
        _llmInvocationService = llmInvocationService;
        _skillRuntime        = skillRuntime;
        _guardrails          = guardrails;
        _controlRegistry     = controlRegistry;
        _journal             = journal;
        _completionPolicy    = completionPolicy;
        _skillPackageRegistry    = skillPackageRegistry;
        _skillPackageDownloader  = skillPackageDownloader;
        _hooks               = hooks.ToArray();
        _contextPipeline     = contextPipeline;
        _contextAssemblyService = contextAssemblyService;
        _contextManager      = contextManager;
        _sessionExecutionGate = sessionExecutionGate;
        _keyVaultService     = keyVaultService ?? NoOpKeyVaultService.Instance;
        _jsonlSessionWriter  = jsonlSessionWriter;
        _terminalManager     = terminalManager ?? NoOpTerminalProcessManager.Instance;
        _subconsciousJobChannel = subconsciousJobChannel;
        _hasSubconsciousHook = _hooks.Any(h => h is SubconsciousConsolidationHook);
        _enableLegacyAgentExecutionFallback =
            subconsciousOptions?.Value.EnableLegacyAgentExecutionFallback == true;
        _eventBus            = eventBus;
        _sessionArchiver     = sessionArchiver;
        _logger              = logger;
        _llmResolver         = llmResolver;
        _ssm                 = ssm;  // ADR-016
        _activitySink        = activitySink;
        _telemetrySink       = telemetrySink;
        _subAgentRunStore    = subAgentRunStore;
        _subAgentManager     = subAgentManager; // ADR-021
        _toolInvocationService     = toolInvocationService;       // ADR-026
        _subAgentInvocationService = subAgentInvocationService; // ADR-026
        _sessionOutputWriter       = sessionOutputWriter;           // ADR-026
        _eventWriter               = eventWriter;                   // ADR-056-E
        _tokenUsageRecorder        = tokenUsageRecorder;
        _toolSchemaService         = toolSchemaService;
        _runtimeControl            = runtimeControl;
        _steeringService           = steeringService;
        _idleDetector              = idleDetector;
        _contextUsageSnapshotStore = contextUsageSnapshotStore;
        _contextAssemblyStore     = contextAssemblyStore;
        _frozenVisionContext      = frozenVisionContext;
        _skillEnforcer             = skillEnforcer;
        _executionProgress         = executionProgress;
        _toolPresentationProjector = toolPresentationProjector;
        _contextCompactionService = contextCompactionService;
        _extractiveSummaryGenerator = extractiveSummaryGenerator;
        _postTurnMaintenance = new PostTurnMaintenanceScheduler(
            sessionExecutionGate, logger, admissionCoordinator);

        _conversationEventStore    = conversationEventStore;
        _compositionRecovery       = compositionRecovery;
        _runtimeExecutionConfig    = runtimeExecutionConfig;

        if (_ssm is null)
            _logger.LogWarning("[AgentExec] SSM is NULL — SSE frames will NOT be forwarded through SessionStateManager");

        BufferedTurnRunner = new(this);
        StreamingTurnRunner = new(this);
        CompactionCoordinator = new(this);
        Input = new(this);
        Journal = new(this);
        ModelSettings = new(this);
        ProgressReports = new(this);
        Steering = new(this);
        SubAgentRuns = new(this);
        Telemetry = new(this);
        ToolAccess = new(this);
        ToolCatalog = new(this);
        ToolFailures = new(this);
        ToolProtocol = new(this);
        WarmPrefixCandidateGenerator = new(this);
    }

    internal RuntimeDispatchRequest BindWorkingDirectory(RuntimeDispatchRequest request)
    {
        var root = string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? _contextPipeline.GetWorkspaceRoot(request.WorkspaceId)
            : request.WorkingDirectory;
        if (root is null) return request;
        if (!Path.IsPathFullyQualified(root))
            throw new InvalidOperationException("The execution working directory must be absolute.");
        return request with { WorkingDirectory = root };
    }

    /// <summary>
    /// 唤醒 WAIT 态会话——事件命中时由 Controller 通过 DispatchWakeupRequest 调用。
    /// 清理 ResumeAnchor，将事件内容注入历史，然后继续执行 Loop。
    /// </summary>
    internal async Task<RuntimeDispatchResult> ExecuteWakeupAsync(
        DispatchWakeupRequest request,
        CancellationToken external = default)
    {
        var anchor = _journal.GetAnchor(request.SessionId);
        if (anchor is null)
        {
            _logger.LogWarning(
                "[AgentExec] Wakeup: no ResumeAnchor for session={Session}", request.SessionId);
            return new RuntimeDispatchResult
            {
                SessionId       = request.SessionId,
                AgentInstanceId = "(unknown)",
                IsSuccess       = false,
                ErrorMessage    = "No ResumeAnchor found; session may not be in WAIT state.",
                ExecutionState  = AgentExecutionState.Failed,
            };
        }

        _journal.ClearAnchor(request.SessionId);

        // 构造事件唤醒上下文消息，注入 LLM 历史
        var eventMsg = string.IsNullOrWhiteSpace(request.EventData)
            ? $"[SYSTEM WAKEUP] Event received: {request.EventType ?? "unknown"}. Please resume execution."
            : $"[SYSTEM WAKEUP] Event: {request.EventType ?? "unknown"}\n\n{request.EventData}\n\nPlease resume execution based on this event.";

        _logger.LogInformation(
            "[AgentExec] WakeupAsync session={Session} eventType={EventType} anchorRound={Round}",
            request.SessionId, request.EventType, anchor.LastRound);

        // 转换为标准 DispatchRequest；已有历史不会被清空（GetOrAdd 复用），只追加唤醒消息
        var dispatchRequest = new RuntimeDispatchRequest
        {
            SessionId       = request.SessionId,
            AgentTemplateId = request.AgentTemplateId,
            WorkspaceId     = request.WorkspaceId,
            MessageText     = eventMsg,
            LlmConfig       = request.LlmConfig,
            CapabilityPolicy = request.CapabilityPolicy,
            ToolDefinitions = request.ToolDefinitions,
            TaskPlanId = anchor.TaskPlanId,
            TaskNodeId = anchor.TaskNodeId,
            ParentTaskNodeId = anchor.ParentTaskNodeId,
            DelegationDepth = anchor.DelegationDepth,
            MaxDelegationDepth = anchor.MaxDelegationDepth,
            RoleInPlan = anchor.RoleInPlan,
            AllowSubDelegation = anchor.AllowSubDelegation,
            AllowAgentCreation = anchor.AllowAgentCreation,
            AssignedObjective = anchor.AssignedObjective,
            ExpectedOutputContract = anchor.ExpectedOutputContract,
            ActiveTask = anchor.ActiveTask,
        };

        return await BufferedTurnRunner.ExecuteAsync(dispatchRequest, external);
    }

    internal static int EstimateTokenCount(string text)
        => ContextUsageSnapshotStore.CountTokens(text);

    internal static TimeSpan ResolveSessionTimeout(AgentTemplateDefinition template)
    {
        var configured = template.Runtime?.SessionTimeout ?? TimeSpan.Zero;
        return NormalizeSessionTimeout(configured);
    }

    internal TimeSpan ResolveMaxElapsed(RuntimeDispatchRequest request)
    {
        if (request.MaxElapsedSeconds <= 0)
            return _guardrails.MaxElapsed;

        var requested = TimeSpan.FromSeconds(request.MaxElapsedSeconds);
        return requested < _guardrails.MaxElapsed ? requested : _guardrails.MaxElapsed;
    }

    /// <summary>
    /// 预算解析：显式请求值（agent manifest / spawn 参数） 大于 系统配置护栏默认 大于 契约常量默认。
    /// </summary>
    internal static int ResolveMaxToolCallsTotal(
        int requestedMaxToolCallsTotal,
        AgentExecutionGuardrails? guardrails = null)
        => requestedMaxToolCallsTotal > 0
            ? requestedMaxToolCallsTotal
            : guardrails is { MaxToolCallsTotal: > 0 }
                ? guardrails.MaxToolCallsTotal
                : RuntimeDispatchRequest.DefaultMaxToolCallsTotal;

    internal static TimeSpan NormalizeSessionTimeout(TimeSpan timeout) =>
        timeout > TimeSpan.Zero ? timeout : DefaultSessionTimeout;

    internal async Task FireHooksAsync(Func<IAgentLoopHook, Task> action)
    {
        foreach (var hook in _hooks)
        {
            try   { await action(hook); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[AgentExec] Hook {Hook} threw, continuing.",
                    hook.GetType().Name);
            }
        }
    }

    internal static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "…";

    /// <summary>计算字符串的 SHA256 哈希（小写十六进制），用于审计日志中脱敏参数。</summary>
    internal static string ComputeSha256Hash(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// provider 摘要失败的本地兜底：只概括**被替换跨度**（不重放整段 outbound），因此请求大小与
    /// 模型窗口无关。返回 null 表示兜底不可用（未注册生成器/空跨度/空摘要），调用方保持既有
    /// fail-closed 语义（历史原样保留并发布 failed 事件）。
    /// </summary>
    internal async Task<string?> TryGenerateExtractiveFallbackSummaryAsync(
        RuntimeDispatchRequest request,
        WarmPrefixCompactionPlan plan,
        IReadOnlyList<ChatMessage> exactOutboundHistory,
        CancellationToken ct)
    {
        if (_extractiveSummaryGenerator is null)
            return null;

        try
        {
            var removed = WarmPrefixCompaction.SelectRemovedMessages(exactOutboundHistory, plan);
            if (removed.Count == 0)
                return null;

            var messages = removed
                .Select((message, index) => new ContextCompactionMessage(
                    MessageId: $"warm-prefix-fallback-{index}",
                    Sequence: index + 1,
                    Role: message.Role.ToString(),
                    Content: message.Content ?? string.Empty))
                .ToArray();

            var summary = await _extractiveSummaryGenerator.GenerateSummaryAsync(
                new ContextCompactionSummaryRequest(
                    WorkspaceId: request.WorkspaceId,
                    SessionId: request.SessionId,
                    AgentId: request.AgentInstanceId,
                    Messages: messages,
                    Reason: WarmPrefixCompactionReasons.SummaryLocalFallback,
                    AgentTemplateId: request.AgentTemplateId,
                    LlmConfig: request.LlmConfig),
                ct);

            return string.IsNullOrWhiteSpace(summary) ? null : summary.Trim();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 本地兜底是可选维护的最内层：它失败只能回到既有 fail-closed，
            // 绝不能让摘要生成故障打死整个 Turn。
            _logger.LogWarning(
                ex,
                "[AgentExec:Compaction] Warm-prefix local extractive fallback failed session={Session} round={Round}",
                request.SessionId,
                plan.InitialMessageCount);
            return null;
        }
    }

    /// <summary>
    /// 复核 P1（停机接线）：停机时取消并等待终态后可选维护退出。
    /// 由宿主的停机流程调用（见 PuddingHost 的 BackgroundMaintenanceShutdownHostedService）：
    /// 维护是可选能力，停机不得被它拖住，但也必须给它协作取消与可诊断的退出窗口。
    /// </summary>
    internal Task StopBackgroundMaintenanceAsync(TimeSpan? timeout = null)
        => _postTurnMaintenance.StopAsync(timeout);
}
