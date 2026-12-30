using Microsoft.Extensions.Options;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Diagnostics;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Tools;
using System.Text;
using System.Threading.Channels;

namespace PuddingRuntime.Services;

/// <summary>执行入口。每次调用独立创建回合状态，共用会话门禁、压缩候选与后台维护调度。</summary>
public sealed class AgentExecutionService : IRuntimeDispatch
{
    private readonly AgentTurnOrchestrator _turns;
    private readonly IToolInvocationService? _toolInvocationService;       // ADR-026：工具调用 facade
    private readonly IToolPresentationProjector? _toolPresentationProjector; // 前端改进 #1：工具展示投影（presentation）

    // V5：冻结视觉上下文通道（进程内 AsyncLocal）。执行入口 push 冻结路由快照，DirectLlmClient 单源消费。
    private readonly FrozenVisionContextAccessor? _frozenVisionContext;
    private readonly CompactionDiagnosticJournal? _compactionDiagnostics;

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
        _toolInvocationService = toolInvocationService;
        _toolPresentationProjector = toolPresentationProjector;
        _frozenVisionContext = frozenVisionContext;
        _compactionDiagnostics = compactionDiagnostics;
        _turns = new(
            sessionManager, runtimeSessionStore, memory, sandbox,
            llmClient, skillRuntime, guardrails, controlRegistry,
            journal, completionPolicy, skillPackageRegistry, skillPackageDownloader,
            hooks, contextPipeline, contextManager, logger,
            sessionExecutionGate, contextAssemblyService, llmInvocationService, keyVaultService,
            jsonlSessionWriter, terminalManager, subconsciousJobChannel, eventBus,
            sessionArchiver, llmResolver, ssm, activitySink,
            telemetrySink, subAgentRunStore, subAgentManager, _toolInvocationService,
            subAgentInvocationService, sessionOutputWriter, eventWriter, tokenUsageRecorder,
            toolSchemaService, runtimeControl, steeringService, idleDetector,
            contextUsageSnapshotStore, skillEnforcer, subconsciousOptions, executionProgress,
            conversationEventStore, compositionRecovery, runtimeExecutionConfig, contextAssemblyStore,
            _frozenVisionContext, _toolPresentationProjector, contextCompactionService, admissionCoordinator,
            extractiveSummaryGenerator, _compactionDiagnostics, ptcBridge);
    }

    internal static int ResolveMaxRounds(
        int requestedMaxRounds,
        AgentExecutionGuardrails? guardrails = null)
        => AgentTurnOrchestrator.ResolveMaxRounds(requestedMaxRounds, guardrails);

    public Task<RuntimeDispatchResult> ExecuteAsync(
        RuntimeDispatchRequest request,
        CancellationToken external = default)
        => _turns.BufferedTurnRunner.ExecuteAsync(request, external);

    public Task<RuntimeDispatchResult> ExecuteWakeupAsync(
        DispatchWakeupRequest request,
        CancellationToken external = default)
        => _turns.ExecuteWakeupAsync(request, external);

    internal static int ResolveMaxToolCallsTotal(
        int requestedMaxToolCallsTotal,
        AgentExecutionGuardrails? guardrails = null)
        => AgentTurnOrchestrator.ResolveMaxToolCallsTotal(requestedMaxToolCallsTotal, guardrails);

    private static string BuildTerminalExecuteToolPayload(
        string processId,
        TerminalProcessInfo? finalInfo,
        string terminalOutput,
        int nextOffset)
        => TurnToolProtocol.BuildTerminalExecuteToolPayload(processId, finalInfo, terminalOutput, nextOffset);

    private static IReadOnlyDictionary<string, string> ExtractParametersFromJson(string? argumentsJson)
        => TurnToolProtocol.ExtractParametersFromJson(argumentsJson);

    private static TurnStreamDiagnostics.StreamErrorDiagnostic BuildStreamErrorDiagnostic(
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
        => TurnStreamDiagnostics.BuildStreamErrorDiagnostic(request, traceId, agentInstanceId, llmConfig, round, maxRounds, consecutiveFailures, exception, message, timestampUtc);

    public Task StopBackgroundMaintenanceAsync(TimeSpan? timeout = null)
        => _turns.StopBackgroundMaintenanceAsync(timeout);

    internal static LlmInvocationProfile RequireInvocationProfile(RuntimeDispatchRequest request)
        => TurnModelSettings.RequireInvocationProfile(request);

    internal static string BuildSteeringInstruction(ConsumedSessionSteeringMessage steering)
        => TurnSteering.BuildSteeringInstruction(steering);

    public IAsyncEnumerable<ServerSentEventFrame> ExecuteStreamAsync(
        RuntimeDispatchRequest request,
        CancellationToken external = default)
        => _turns.StreamingTurnRunner.ExecuteStreamAsync(request, external);

    internal static RuntimeTraceContext CreateExecutionTrace(RuntimeDispatchRequest request)
        => TurnTelemetry.CreateExecutionTrace(request);

    internal static TokenUsageAttribution BuildTokenUsageAttribution(
        RuntimeDispatchRequest request,
        int round,
        IEnumerable<string>? canonicalToolNames,
        RequestContextAttribution? requestContext = null,
        string? invocationId = null,
        string? attemptId = null)
        => TurnTelemetry.BuildTokenUsageAttribution(request, round, canonicalToolNames, requestContext, invocationId, attemptId);

    internal static void RecordProviderContextUsageSnapshot(
        string sessionId,
        TokenUsageDto usage,
        ContextUsageSnapshotStore? store,
        string purpose = LlmCallPurposes.Agent,
        string? invocationId = null,
        string? attemptId = null)
        => TurnTelemetry.RecordProviderContextUsageSnapshot(sessionId, usage, store, purpose, invocationId, attemptId);

    internal static TokenUsageDto ApplyResolvedModelCapacity(TokenUsageDto usage, LlmConfig? llmConfig)
        => TurnTelemetry.ApplyResolvedModelCapacity(usage, llmConfig);

    internal static bool DenyGuestToolCall(
        MessageOrigin? origin,
        string name,
        out SkillResult result,
        string? agentId = null)
        => TurnToolAccess.DenyGuestToolCall(origin, name, out result, agentId);

    internal static string FormatGuestToolDenialMessage(
        MessageOrigin origin,
        string toolName,
        string? agentId = null)
        => TurnToolAccess.FormatGuestToolDenialMessage(origin, toolName, agentId);

    internal static FrozenToolManifest RefreshToolManifestCore(
        FrozenToolManifest previous, IReadOnlyList<LlmToolDefinition> runtime,
        IReadOnlyList<LlmToolDefinition>? requestTools, IReadOnlyList<string> contextualNames,
        HashSet<string> loaded, List<LlmToolDefinition> visible)
        => TurnToolCatalog.RefreshToolManifestCore(previous, runtime, requestTools, contextualNames, loaded, visible);

    internal static FrozenToolManifest BuildFrozenToolManifestCore(
        IReadOnlyList<LlmToolDefinition> runtimeTools,
        IReadOnlyList<LlmToolDefinition>? requestToolDefinitions,
        IReadOnlySet<string>? committedToolIds,
        IReadOnlyList<string>? previousVisibleToolIds = null,
        ToolExposurePlanner.ToolExposureBudget? exposureBudget = null,
        IReadOnlyDictionary<string, long>? toolUsageRecency = null,
        bool mainAgent = false)
        => TurnToolCatalog.BuildFrozenToolManifestCore(runtimeTools, requestToolDefinitions, committedToolIds, previousVisibleToolIds, exposureBudget, toolUsageRecency, mainAgent);

    internal static ToolExposurePromotion PromoteLoadedToolsForNextRound(
        FrozenToolManifest manifest,
        IReadOnlySet<string> loadedToolIds,
        List<LlmToolDefinition> currentVisibleTools)
        => TurnToolCatalog.PromoteLoadedToolsForNextRound(manifest, loadedToolIds, currentVisibleTools);

    internal static string BuildToolDiscoveryStalledMessage(int consecutiveCalls)
        => TurnToolCatalog.BuildToolDiscoveryStalledMessage(consecutiveCalls);

    internal static string BuildExceptionError(System.Exception ex)
        => TurnToolFailures.BuildExceptionError(ex);

    internal static string BuildToolExceptionDetail(System.Exception ex, int maxLen)
        => TurnToolFailures.BuildToolExceptionDetail(ex, maxLen);

    internal static string BuildToolFailureSummary(string? toolName, string? error, string? output)
        => TurnToolFailures.BuildToolFailureSummary(toolName, error, output);

    internal static void AppendFailureOutput(StringBuilder sb, string? output)
        => TurnToolFailures.AppendFailureOutput(sb, output);

    internal static string BuildFailurePayloadWithoutFuse(string toolName, SkillResult result)
        => TurnToolFailures.BuildFailurePayloadWithoutFuse(toolName, result);

    internal static string BuildFailureSuggestion(string? error)
        => TurnToolFailures.BuildFailureSuggestion(error);

    internal const string TaskDiscussionInstructions = TurnInput.TaskDiscussionInstructions;

    internal static string BuildUserMessageForLlm(
        RuntimeDispatchRequest request,
        string? userContextPrefix = null)
        => TurnInput.BuildUserMessageForLlm(request, userContextPrefix);

    internal static void AppendChannelIdentityLine(StringBuilder sb, MessageOrigin? origin)
        => TurnInput.AppendChannelIdentityLine(sb, origin);

    public static Task EnsureCurrentTurnInputPresentWithRecoveryAsync(
        List<ChatMessage> messages,
        RuntimeDispatchRequest request,
        Func<CancellationToken, Task<ChatMessage?>>? recoverCurrentTurnFromDb,
        ILogger logger,
        CancellationToken ct)
        => TurnInput.EnsureCurrentTurnInputPresentWithRecoveryAsync(messages, request, recoverCurrentTurnFromDb, logger, ct);

    internal static SystemPromptUpdateKind EnsureFrozenSystemPrompt(
        List<ChatMessage> history,
        string assembledSystemPrompt)
        => TurnInput.EnsureFrozenSystemPrompt(history, assembledSystemPrompt);
}
