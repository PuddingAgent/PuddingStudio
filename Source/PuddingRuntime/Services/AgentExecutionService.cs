using PuddingCode.Core;
using System.Threading.Channels;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Background;
using PuddingRuntime.Services.Diagnostics;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Tools;
using PuddingCode.Observability;
using PuddingCode.Runtime;

namespace PuddingRuntime.Services;

/// <summary>
/// Agent 执行服务——接收 RuntimeDispatchRequest，驱动多轮 Agent Loop。
///
/// Loop 设计原则：
///   · Runtime 控制循环——LLM 只负责单轮结构化决策，不接管执行控制权。
///   · 四类停止机制：status=DONE/WAIT/FAILED 信号 + MaxRounds护栏。
///   · 五类护栏：最大轮次、最大总耗时、最大工具调用次数、相同工具重复次数。
///   · CompletionPolicy 对 Agent DONE 信号进行二次裁决。
///   · ExecutionControlRegistry 支持 Controller 下发 Cancel/Freeze 控制信号。
///   · ExecutionJournal 记录每轮摘要，供可观测性审计和 ResumeAnchor 使用。
///   · IAgentLoopHook 提供 12 个生命周期扩展点，Hook 故障不中断主执行链。
/// </summary>
public sealed partial class AgentExecutionService : IRuntimeDispatch
{
    // 默认会话驻留时长：provider 前缀缓存通常存活数小时，1h 丢弃内存历史会把
    // 日间空闲后的下一次请求变成全量重水合重传（缓存 miss 主因之一）。
    // 模板 manifest 的 runtime.sessionTimeout 仍可按模板覆盖。
    private static readonly TimeSpan DefaultSessionTimeout = TimeSpan.FromHours(4);

    private readonly AgentSessionManager _sessionManager;
    private readonly InMemoryRuntimeSessionStore _runtimeSessionStore;
    private readonly IMemoryEngine _memory;
    private readonly SandboxExecutor _sandbox;
    private readonly IRuntimeLlmClient _llmClient;
    private readonly ILlmInvocationService? _llmInvocationService;
    private readonly SkillRuntime _skillRuntime;
    private readonly AgentExecutionGuardrails _guardrails;
    private readonly ExecutionControlRegistry _controlRegistry;
    private readonly ExecutionJournal _journal;
    private readonly CompletionPolicy _completionPolicy;
    private readonly AgentSkillPackageRegistry _skillPackageRegistry;
    private readonly SkillPackageDownloadService _skillPackageDownloader;
    private readonly IReadOnlyList<IAgentLoopHook> _hooks;
    private readonly ContextPipeline _contextPipeline;
    private readonly IContextAssemblyService? _contextAssemblyService;
    private readonly ContextWindowManager _contextManager;
    private readonly IKeyVaultService _keyVaultService;
    private readonly PuddingCode.Services.JsonlSessionWriter? _jsonlSessionWriter;
    private readonly ITerminalProcessManager _terminalManager;
    private readonly Channel<ConsolidationJob>? _subconsciousJobChannel;
    private readonly bool _hasSubconsciousHook;
    private readonly bool _enableLegacyAgentExecutionFallback;
    private readonly IStreamingEventBus? _eventBus;
    private readonly SessionArchiver? _sessionArchiver;
    private readonly ITokenUsageRecorder? _tokenUsageRecorder;
    private readonly ILogger<AgentExecutionService> _logger;
    private readonly ILlmResolver? _llmResolver; // 可选：为子代理等无 LlmConfig 场景兜底
    private readonly ISessionStateManager? _ssm;  // ADR-016：会话状态层
    private readonly IRuntimeActivitySink? _activitySink;
    private readonly ITelemetryMetricSink? _telemetrySink;
    private readonly ISubAgentRunStore? _subAgentRunStore; // ADR-021：子代理运行归档
    private readonly ISubAgentManager? _subAgentManager;   // ADR-021：避免 run 双创建
    private readonly IToolInvocationService? _toolInvocationService;       // ADR-026：工具调用 facade
    private readonly ISubAgentInvocationService? _subAgentInvocationService; // ADR-026：子代理调用 facade
    private readonly ISessionOutputWriter? _sessionOutputWriter;           // ADR-026：会话输出 facade
    private readonly ISessionEventWriter? _eventWriter;                    // ADR-056-E：统一事件写入
    private readonly PuddingToolSchemaService? _toolSchemaService;
    private readonly IRuntimeControlService? _runtimeControl;
    private readonly ISessionSteeringService? _steeringService;
    private readonly IConversationEventStore? _conversationEventStore; // P0-2：steering 正文 canonical 留痕
    private readonly IIdleDetector? _idleDetector;
    private readonly ContextUsageSnapshotStore? _contextUsageSnapshotStore;
    private readonly ContextAssemblyStore? _contextAssemblyStore;
    private readonly IRuntimeExecutionConfigService? _runtimeExecutionConfig;
    private readonly PtcReadOnlyBridge? _ptcBridge;
    private readonly SkillEnforcerService? _skillEnforcer;
    private readonly ISessionExecutionGate _sessionExecutionGate;
    private readonly IExecutionProgressRegistry? _executionProgress;
    private readonly IToolPresentationProjector? _toolPresentationProjector; // 前端改进 #1：工具展示投影（presentation）
    private readonly CompositionRecoveryService? _compositionRecovery; // P0-5 步骤 5：跨 1h/重启水合工具集合

    // V5：冻结视觉上下文通道（进程内 AsyncLocal）。执行入口 push 冻结路由快照，DirectLlmClient 单源消费。
    private readonly FrozenVisionContextAccessor? _frozenVisionContext;

    /// <summary>
    /// F2：warm-prefix checkpoint 的持久化通道。为 null（未注册/测试替身默认实现）时只做内存替换，
    /// 并如实上报 <c>durableCheckpoint=false</c> + 原因码，绝不假装已持久化。
    /// </summary>
    private readonly IContextCompactionService? _contextCompactionService;

    /// <summary>
    /// provider 摘要的本地抽取式兜底：provider 摘要失败（典型：重放请求本身超过模型窗口）
    /// 时，用**被替换跨度**生成有界摘要，继续走同一校验/持久提交边界，避免「上下文整理」
    /// 在每个 turn 稳定失败并让内存历史只增不减。为 null 时保持既有 fail-closed 语义。
    /// </summary>
    private readonly ExtractiveContextCompactionSummaryGenerator? _extractiveSummaryGenerator;
    private readonly CompactionDiagnosticJournal? _compactionDiagnostics;

    /// <summary>
    /// T5：终态之后的**可选**上下文维护调度（复用既有 gate + logger，无需新增 DI）。
    /// 维护不再出现在 done 帧/结果返回之前的同步路径上。
    /// </summary>
    private readonly PostTurnMaintenanceScheduler _postTurnMaintenance;

    // LLM 调用提取（审计 P0 #1）
    private AgentExecutionLlmInvoker? _llmInvoker;
    private AgentExecutionLlmInvoker LlmInvoker => _llmInvoker ??= new AgentExecutionLlmInvoker(
        _llmClient, _llmInvocationService, _keyVaultService, _logger, _contextUsageSnapshotStore,
        _frozenVisionContext);

    // 响应处理提取（审计 P0 #1）
    private AgentExecutionResponseHandler? _responseHandler;
    private AgentExecutionResponseHandler ResponseHandler => _responseHandler ??= new AgentExecutionResponseHandler(
        _completionPolicy, _journal, _logger);

    public AgentExecutionService(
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
    }

    private RuntimeDispatchRequest BindWorkingDirectory(RuntimeDispatchRequest request)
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
    public async Task<RuntimeDispatchResult> ExecuteWakeupAsync(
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

        return await ExecuteAsync(dispatchRequest, external);
    }

    private static int EstimateTokenCount(string text)
        => ContextUsageSnapshotStore.CountTokens(text);

    private static TimeSpan ResolveSessionTimeout(AgentTemplateDefinition template)
    {
        var configured = template.Runtime?.SessionTimeout ?? TimeSpan.Zero;
        return NormalizeSessionTimeout(configured);
    }

    private TimeSpan ResolveMaxElapsed(RuntimeDispatchRequest request)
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

    private static TimeSpan NormalizeSessionTimeout(TimeSpan timeout) =>
        timeout > TimeSpan.Zero ? timeout : DefaultSessionTimeout;

    private static string ExtractInput(JsonElement? args)
        => AgentToolArguments.ExtractInput(args);

    private static IReadOnlyDictionary<string, string> ExtractParameters(JsonElement? args)
        => AgentToolArguments.ExtractParameters(args);

    /// <summary>
    /// 将流式 LLM 返回的 StreamDelta 工具调用片段累积为完整的 AccumulatedToolCall。
    /// 按 ToolCallIndex 分组，Name/Id 取自首次出现的 chunk，Arguments 逐步拼接。
    /// </summary>
    private static void AccumulateToolCall(List<AccumulatedToolCall> list, StreamDelta delta)
    {
        var idx = delta.ToolCallIndex!.Value;
        // 扩容到所需索引
        while (list.Count <= idx)
            list.Add(new AccumulatedToolCall { Index = list.Count });

        var tc = list[idx];
        if (delta.ToolCallId is not null)
            tc.Id = delta.ToolCallId;
        if (delta.ToolCallNameDelta is not null)
            tc.Name += delta.ToolCallNameDelta;
        if (delta.ToolCallArgsDelta is not null)
            tc.Arguments += delta.ToolCallArgsDelta;
    }

    private static string BuildTerminalExecuteToolPayload(
        string processId,
        TerminalProcessInfo? finalInfo,
        string terminalOutput,
        int nextOffset)
        => AgentToolArguments.BuildTerminalExecutePayload(
            processId,
            finalInfo,
            terminalOutput,
            nextOffset);

    /// <summary>
    /// 构建流式 context 帧——向客户端报告当前上下文层占比和系统提示摘要。
    /// </summary>
    private object BuildStreamContextFrame(IReadOnlyList<ChatMessage> history,
        AgentTemplateDefinition? template, CapabilityPolicy? capability)
    {
        var systemMsg = history.FirstOrDefault(m => m.Role == ChatRole.System)?.Content ?? "";
        return new
        {
            messageCount = history.Count,
            systemPromptLength = systemMsg.Length,
            templateId = template?.TemplateId ?? "",
            capability = capability?.ToString() ?? "",
        };
    }

    private static string ExtractInputFromJson(string? argumentsJson)
        => AgentToolArguments.ExtractInputFromJson(argumentsJson);

    private static IReadOnlyDictionary<string, string> ExtractParametersFromJson(string? argumentsJson)
        => AgentToolArguments.ExtractParametersFromJson(argumentsJson);

    private async Task FireHooksAsync(Func<IAgentLoopHook, Task> action)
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

    /// <summary>
    /// 工具结果变换链：按注册顺序串行传递，后一个 hook 看到前一个的输出。
    /// <para>
    /// 容错口径与 <see cref="FireHooksAsync"/> 一致 —— 任何 hook 抛异常或返回 null 都只跳过它、
    /// 保留当前结果，绝不中断主执行链。Hook 是「建议层」，不是「控制层」。
    /// </para>
    /// </summary>
    private async Task<SkillResult> FireToolResultTransformersAsync(
        AgentLoopContext loopCtx, int round, string toolName, string argsJson,
        SkillResult result, CancellationToken ct)
    {
        // 整条链共用一份追加额度：否则谁都往工具输出里塞东西，没人管总量。
        var originalLength = result.Output?.Length ?? 0;

        foreach (var hook in _hooks)
        {
            try
            {
                var transformed = await hook
                    .OnToolResultTransformingAsync(loopCtx, round, toolName, argsJson, result, ct)
                    .ConfigureAwait(false);

                if (transformed is null)
                    continue;

                var newLength = transformed.Output?.Length ?? 0;
                var overBudget = ToolResultAppendBudget.IsOverBudget(originalLength, newLength);
                loopCtx.Audit?.Transform(hook, toolName, transformed.Output != result.Output, !overBudget);
                if (overBudget)
                {
                    _logger.LogWarning(
                        "[AgentExec] Hook {Hook} appended {Appended} chars to tool result, over the {Budget}-char chain budget; append discarded. session={Session} tool={Tool}",
                        hook.GetType().Name,
                        ToolResultAppendBudget.AppendedChars(originalLength, newLength),
                        ToolResultAppendBudget.MaxAppendedChars,
                        loopCtx.SessionId,
                        toolName);
                    break;
                }

                result = transformed;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "[AgentExec] Hook {Hook} failed to transform tool result; keeping previous result.",
                    hook.GetType().Name);
            }
        }

        return result;
    }

    private static StreamErrorDiagnostic BuildStreamErrorDiagnostic(
        RuntimeDispatchRequest request,
        string? traceId,
        string agentInstanceId,
        LlmConfig? llmConfig,
        int round,
        int maxRounds,
        int consecutiveFailures,
        Exception exception,
        string message,
        DateTimeOffset timestampUtc)
    {
        var httpStatusCode = exception is HttpRequestException httpException && httpException.StatusCode is not null
            ? (int)httpException.StatusCode.Value
            : (int?)null;
        var errorCode = httpStatusCode is not null
            ? $"HTTP_{httpStatusCode.Value}"
            : exception is VisionPipelineException vision ? vision.Code : exception.GetType().Name;

        var errorId = $"llm-{Guid.NewGuid():N}";
        var providerId = request.CallerLlmSnapshot?.ProviderId ?? request.LlmProfile?.ProviderId;
        // 投影与导出：给界面「标题 + 大概原因 + 建议动作」，给用户「一键复制完整现场」的载荷。
        var export = TerminalDiagnosticExport.Build(
            exception,
            LlmCallDiagnosticsScope.Current,
            new TerminalDiagnosticExport.Input
            {
                TimestampUtc = timestampUtc,
                SessionId = request.SessionId,
                TurnId = request.ExecutionIdentity?.TurnId,
                ExecutionId = request.ExecutionIdentity?.RunId,
                MessageId = request.MessageId,
                TraceId = traceId,
                ErrorId = errorId,
                WorkspaceId = request.WorkspaceId,
                AgentTemplateId = request.AgentTemplateId,
                AgentInstanceId = agentInstanceId,
                ProviderId = providerId,
                ModelId = llmConfig?.ModelId,
                EndpointHost = SafeHost(llmConfig?.Endpoint),
                Round = round,
                MaxRounds = maxRounds,
                ConsecutiveFailures = consecutiveFailures,
            });

        return new StreamErrorDiagnostic
        {
            IsError = true,
            ErrorId = errorId,
            Message = message,
            SessionId = request.SessionId,
            MessageId = request.MessageId,
            TurnId = request.ExecutionIdentity?.TurnId,
            TraceId = traceId,
            TimestampUtc = timestampUtc,
            Location = exception is VisionPipelineException ? "agent.stream.vision_preflight"
                : export.Phase == "build" ? "agent.stream.request_preflight" : "agent.stream.llm_provider",
            ErrorCode = LlmFailureDiagnostics.TryGet(exception, out var attachedCause) ? attachedCause.Code : errorCode,
            ExceptionType = exception.GetType().FullName ?? exception.GetType().Name,
            HttpStatusCode = httpStatusCode,
            Round = round,
            MaxRounds = maxRounds,
            ConsecutiveFailures = consecutiveFailures,
            WorkspaceId = request.WorkspaceId,
            AgentTemplateId = request.AgentTemplateId,
            AgentInstanceId = agentInstanceId,
            ProviderId = providerId,
            ModelId = llmConfig?.ModelId,
            EndpointHost = SafeHost(llmConfig?.Endpoint),
            CauseCode = export.CauseCode,
            CauseTitle = export.Presentation.Title,
            CauseShortCause = export.Presentation.ShortCause,
            RemediationHint = export.Cause.RemediationHint,
            Severity = export.Presentation.Severity,
            Retryable = export.Presentation.Retryable,
            CausePhase = export.Phase,
            ReportVersion = export.ReportVersion,
            EvidenceJson = export.EvidenceJson,
            ReportText = export.ReportText,
            ReportJson = export.ReportJson,
        };
    }

    private static string BuildStreamErrorDiagnosticMarkdown(StreamErrorDiagnostic error)
    {
        var lines = new List<string>
        {
            "## 请求失败",
            "",
        };

        // 先给用户看得懂的东西：标题 + 大概原因（技术细节在下面的诊断信息与复制载荷里）。
        if (!string.IsNullOrWhiteSpace(error.CauseTitle))
            lines.Add($"**{error.CauseTitle}**");
        if (!string.IsNullOrWhiteSpace(error.CauseShortCause))
            lines.Add(error.CauseShortCause);
        if (!string.IsNullOrWhiteSpace(error.CauseTitle) || !string.IsNullOrWhiteSpace(error.CauseShortCause))
            lines.Add("");

        lines.Add(error.Message);
        lines.Add("");
        lines.Add("### 诊断信息");
        lines.Add($"- Session ID: `{error.SessionId}`");

        if (!string.IsNullOrWhiteSpace(error.TurnId))
            lines.Add($"- Message ID / Turn ID: `{error.TurnId}`");
        if (!string.IsNullOrWhiteSpace(error.TraceId))
            lines.Add($"- Trace ID: `{error.TraceId}`");

        lines.Add($"- Error ID: `{error.ErrorId}`");
        lines.Add($"- Time: `{error.TimestampUtc:O}`");
        lines.Add($"- Location: `{error.Location}`");
        lines.Add($"- Error Code: `{error.ErrorCode}`");
        lines.Add($"- Round: `{error.Round}/{error.MaxRounds}`");

        if (!string.IsNullOrWhiteSpace(error.CauseCode))
            lines.Add($"- 因果码: `{error.CauseCode}`");
        if (!string.IsNullOrWhiteSpace(error.CausePhase))
            lines.Add($"- 失败阶段: `{error.CausePhase}`");
        if (!string.IsNullOrWhiteSpace(error.CauseCode))
            lines.Add($"- 可重试: `{(error.Retryable ? "是" : "否")}`");
        if (!string.IsNullOrWhiteSpace(error.RemediationHint))
            lines.Add($"- 处置建议: {error.RemediationHint}");

        if (!string.IsNullOrWhiteSpace(error.ProviderId))
            lines.Add($"- Provider: `{error.ProviderId}`");
        if (!string.IsNullOrWhiteSpace(error.ModelId))
            lines.Add($"- Model: `{error.ModelId}`");
        if (!string.IsNullOrWhiteSpace(error.EndpointHost))
            lines.Add($"- Endpoint Host: `{error.EndpointHost}`");

        return string.Join("\n", lines);
    }

    private sealed record StreamErrorDiagnostic
    {
        public required bool IsError { get; init; }
        public required string ErrorId { get; init; }
        public required string Message { get; init; }
        public required string SessionId { get; init; }
        public string? MessageId { get; init; }
        public string? TurnId { get; init; }
        public string? TraceId { get; init; }
        public required DateTimeOffset TimestampUtc { get; init; }
        public required string Location { get; init; }
        public required string ErrorCode { get; init; }
        public string? ExceptionType { get; init; }
        public int? HttpStatusCode { get; init; }
        public required int Round { get; init; }
        public required int MaxRounds { get; init; }
        public required int ConsecutiveFailures { get; init; }
        public string? WorkspaceId { get; init; }
        public string? AgentTemplateId { get; init; }
        public string? AgentInstanceId { get; init; }
        public string? ProviderId { get; init; }
        public string? ModelId { get; init; }
        public string? EndpointHost { get; init; }

        // ── 可诊断基础设施 §12：界面呈现 + 可复制的完整现场 ──
        /// <summary>稳定因果码（界面按它本地化，而不是回显原始异常文本）。</summary>
        public string? CauseCode { get; init; }
        public string? CauseTitle { get; init; }
        public string? CauseShortCause { get; init; }
        public string? RemediationHint { get; init; }
        public string? Severity { get; init; }
        public bool Retryable { get; init; }
        public string? CausePhase { get; init; }

        /// <summary>复制载荷的 schema 版本（前端据此决定如何解析/展示）。</summary>
        public string? ReportVersion { get; init; }

        /// <summary>有界证据 JSON（已脱敏、已限长，含异常链）。</summary>
        public string? EvidenceJson { get; init; }

        /// <summary>「复制诊断信息」的文本（人读、可直接粘贴给维护者）。</summary>
        public string? ReportText { get; init; }

        /// <summary>「下载 JSON」的载荷（机器读）。</summary>
        public string? ReportJson { get; init; }
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "…";

    /// <summary>计算字符串的 SHA256 哈希（小写十六进制），用于审计日志中脱敏参数。</summary>
    private static string ComputeSha256Hash(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// provider 摘要失败的本地兜底：只概括**被替换跨度**（不重放整段 outbound），因此请求大小与
    /// 模型窗口无关。返回 null 表示兜底不可用（未注册生成器/空跨度/空摘要），调用方保持既有
    /// fail-closed 语义（历史原样保留并发布 failed 事件）。
    /// </summary>
    private async Task<string?> TryGenerateExtractiveFallbackSummaryAsync(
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

    private static string SafeHost(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return "";

        return Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            ? uri.Host
            : endpoint;
    }

    /// <summary>
    /// 复核 P1（停机接线）：停机时取消并等待终态后可选维护退出。
    /// 由宿主的停机流程调用（见 PuddingHost 的 BackgroundMaintenanceShutdownHostedService）：
    /// 维护是可选能力，停机不得被它拖住，但也必须给它协作取消与可诊断的退出窗口。
    /// </summary>
    public Task StopBackgroundMaintenanceAsync(TimeSpan? timeout = null)
        => _postTurnMaintenance.StopAsync(timeout);
}
