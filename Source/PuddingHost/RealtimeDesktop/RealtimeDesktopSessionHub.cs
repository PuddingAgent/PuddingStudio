using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using PuddingAgent.Tools;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingPlatform.Services;
using PuddingRealtimeAgent;

namespace PuddingHost.RealtimeDesktop;

/// <summary>Shell 轻量只读接管上报与兜底现状说明（设计方案 §5、§7）。</summary>
public sealed record RealtimeShellTakeoverStatus(
    bool ShellReporterActive,
    DateTimeOffset? LastShellReportUtc,
    string Mode,
    string FallbackGuarantee,
    string RealHardwareVerificationStatus);

/// <summary>创建双向实时桌面会话的请求契约（M3）。</summary>
public sealed record CreateRealtimeDesktopSessionRequest
{
    public required SessionBinding Binding { get; init; }
    public required string UserId { get; init; }
    public required CapabilityGrant Grant { get; init; }
    public bool? PreviewOnly { get; init; }
    public LlmRouteSnapshot? FrozenLlmRoute { get; init; }
    public bool AutoSubmitApprovalTicket { get; init; } = true;
    public CapabilityPolicy? CapabilityPolicy { get; init; }
    public IReadOnlyCollection<long>? PuddingWindowHandles { get; init; }
    public int? PuddingProcessId { get; init; }
}

/// <summary>创建实时桌面会话的返回：含短效单次通道票据（不放 URL）与 §5 数据流向披露。</summary>
public sealed record CreateRealtimeDesktopSessionResult
{
    public bool FeatureDisabled { get; init; }
    public bool Accepted { get; init; }
    public string? SessionId { get; init; }
    public string? ChannelTicket { get; init; }
    public string GlobalStopHotkey { get; init; } = "Ctrl+Shift+S";
    public DataFlowDisclosure? Disclosure { get; init; }
    public CostEstimateSummary? CostSummary { get; init; }
    public RealtimeShellTakeoverStatus? ShellTakeoverStatus { get; init; }
    public string Message { get; init; } = string.Empty;

    public static CreateRealtimeDesktopSessionResult Disabled() => new()
    {
        FeatureDisabled = true,
        Accepted = false,
        Message = "实时桌面助手当前处于默认关闭状态（RealtimeDesktopAgent:Enabled=false），未创建会话或开启麦克风/窗口采集。",
    };
}

/// <summary>双向实时通道推送事件负载。</summary>
public sealed record RealtimeChannelEnvelope(
    string Type,
    string SessionId,
    DateTimeOffset TimestampUtc,
    object? Payload = null);

/// <summary>PTT 按住说话转写与执行请求。</summary>
public sealed record RealtimeVoiceTurnSubmission(
    string Instruction,
    bool IsCorrection = false,
    double SpeechSeconds = 0,
    double? PttReleasedAtMs = null,
    double? AsrDrainMs = null,
    double? PreDispatchOverheadMs = null,
    bool UsesNativeImageInput = false,
    GoalExpectation? ExplicitGoal = null);

/// <summary>执行/改口轮次结果（附带费用摘要与 PTT/DesktopInputGap 延迟量测）。</summary>
public sealed record RealtimeSessionTurnSubmissionResult(
    bool FeatureDisabled,
    bool SessionFound,
    RealtimeTurnOutcome? Outcome,
    ActionProposal? PreviewedProposal,
    RealtimeApprovalRecord? LastApproval,
    CostEstimateSummary? CostSummary,
    PttInputGapMeasurement? PttInputGap,
    string Message);

/// <summary>
/// M3 实时桌面助手双向会话中心：
/// <list type="bullet">
/// <item>严格受 <c>RealtimeDesktopAgent:Enabled</c> 默认关闭开关门控。</item>
/// <item>复用 <see cref="PuddingSpeech.RealtimeAsrSession"/> 进行流式语音转写，不改变普通聊天语音端点。</item>
/// <item>支持改口原子关闭旧意图版本、全局快捷键串行停止、三类输入来源目标窗接管与实时费用提示/上限。</item>
/// </list>
/// </summary>
public interface IRealtimeDesktopSessionHub
{
    bool IsEnabled { get; }
    string? WorkspaceForSession(string sessionId) => null;

    RealtimeShellTakeoverStatus GetShellTakeoverStatus();

    CreateRealtimeDesktopSessionResult CreateSession(CreateRealtimeDesktopSessionRequest request);

    bool TryConsumeChannelTicket(string sessionId, string? ticket);

    bool TryGetOutboundReader(string sessionId, out ChannelReader<RealtimeChannelEnvelope>? reader);

    Task<bool> StartPttSpeechAsync(string sessionId, CancellationToken ct = default);

    bool TrySendPttAudioFrame(string sessionId, byte[] pcmBytes);

    bool FinishPttSpeech(string sessionId, double? pttReleasedAtMs = null);

    Task<bool> CancelPttSpeechAsync(string sessionId, CancellationToken ct = default);

    Task<SpeechUpdateResult?> IngestExternalSpeechEventAsync(
        string sessionId,
        SpeechStreamEvent evt,
        bool allowReadOnlyWarmup = false,
        double? pttReleasedAtMs = null,
        double? asrDrainMs = null,
        CancellationToken ct = default);

    Task<RealtimeSessionTurnSubmissionResult> SubmitInstructionAsync(
        string sessionId,
        RealtimeVoiceTurnSubmission submission,
        CancellationToken ct = default);

    Task<StopAckResult?> StopSessionAsync(
        string sessionId,
        InterruptReason reason,
        CancellationToken ct = default);

    Task<IReadOnlyList<StopAckResult>> StopAllActiveSessionsAsync(
        InterruptReason reason,
        CancellationToken ct = default);

    Task<IReadOnlyList<TakeoverEvaluation>> ReportShellInputActivityAsync(
        InputActivityEvent activity,
        IReadOnlySet<long>? puddingWindowHandles = null,
        int? puddingProcessId = null,
        CancellationToken ct = default);

    Task<bool> ResumeSessionAsync(string sessionId, CancellationToken ct = default);

    CostEstimateSummary? GetCostSummary(string sessionId);

    /// <summary>
    /// M4 (§5 控制流量): 向实验开关开启的会话提交最新候选缩略图（仅保留最新一张，绝不调用快照接口或刷新授权）。
    /// </summary>
    bool TrySubmitCandidateThumbnail(string sessionId, ThumbnailFrame frame);

    /// <summary>
    /// M4 (§5 控制流量): 纯只读评估当前观察周期是否需要重看（开关关闭时恒返回 ShouldReobserve=true 保持按需观察）。
    /// </summary>
    ChangeAssistedPollStepResult? EvaluateObservationTick(
        string sessionId,
        ThumbnailFrame? candidateFrame = null,
        ThumbnailRect? activeTargetRegion = null);

    /// <summary>
    /// M4-2 (§5 后续再评估连续观察): 对实验开关开启的会话执行一次按窗口授权的独立只读采样。
    /// 仅报告变化，不签发控制凭据、不调用快照接口刷新当前授权、不跨窗、不自动切前台、异常即停。
    /// </summary>
    Task<ReadOnlySampleStepResult?> RunReadOnlySamplerStepAsync(
        string sessionId,
        ThumbnailRect? activeTargetRegion = null,
        CancellationToken ct = default);

    /// <summary>M4-2: 查询会话独立只读采样器状态（默认关闭时返回 Disabled）。</summary>
    ReadOnlySamplerState? GetReadOnlySamplerState(string sessionId);

    Task CloseSessionAsync(string sessionId);

    Task EmergencyDisableAllAsync(CancellationToken ct = default);
}

public sealed class RealtimeDesktopSessionHub : IRealtimeDesktopSessionHub
{
    private readonly IOptionsMonitor<RealtimeDesktopAgentOptions> _options;
    private readonly ComputerSnapshotTool _snapshotTool;
    private readonly ComputerActTool _actTool;
    private readonly IToolApprovalService _approvalService;
    private readonly IRealtimeLlmGatewayFactory _gatewayFactory;
    private readonly IWindowWriteLock _writeLock;
    private readonly IVisualArtifactLocalFileResolver _localArtifactResolver;
    private readonly IRealtimeDesktopSpeechRecognizerFactory _speechRecognizerFactory;
    private readonly IRealtimeReadOnlyFrameSourceFactory _readOnlyFrameSourceFactory;
    private readonly TimeProvider _timeProvider;

    private readonly ConcurrentDictionary<string, LiveSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string SessionId, DateTimeOffset ExpiresUtc)> _tickets = new(StringComparer.Ordinal);
    private long _lastShellReportTicks;
    private volatile bool _emergencyDisabled;

    public RealtimeDesktopSessionHub(
        IOptionsMonitor<RealtimeDesktopAgentOptions> options,
        ComputerSnapshotTool snapshotTool,
        ComputerActTool actTool,
        IToolApprovalService approvalService,
        IRealtimeLlmGatewayFactory gatewayFactory,
        IWindowWriteLock writeLock,
        IVisualArtifactLocalFileResolver localArtifactResolver,
        IRealtimeDesktopSpeechRecognizerFactory speechRecognizerFactory,
        TimeProvider timeProvider,
        IRealtimeReadOnlyFrameSourceFactory? readOnlyFrameSourceFactory = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _snapshotTool = snapshotTool ?? throw new ArgumentNullException(nameof(snapshotTool));
        _actTool = actTool ?? throw new ArgumentNullException(nameof(actTool));
        _approvalService = approvalService ?? throw new ArgumentNullException(nameof(approvalService));
        _gatewayFactory = gatewayFactory ?? throw new ArgumentNullException(nameof(gatewayFactory));
        _writeLock = writeLock ?? throw new ArgumentNullException(nameof(writeLock));
        _localArtifactResolver = localArtifactResolver ?? throw new ArgumentNullException(nameof(localArtifactResolver));
        _speechRecognizerFactory = speechRecognizerFactory ?? throw new ArgumentNullException(nameof(speechRecognizerFactory));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _readOnlyFrameSourceFactory = readOnlyFrameSourceFactory ?? new ProcessReadOnlyWindowFrameSourceFactory();
    }

    public string? WorkspaceForSession(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var live) ? live.Binding.WorkspaceId : null;

    public bool IsEnabled => !_emergencyDisabled && _options.CurrentValue.Enabled;

    public RealtimeShellTakeoverStatus GetShellTakeoverStatus()
    {
        var ticks = Interlocked.Read(ref _lastShellReportTicks);
        DateTimeOffset? lastUtc = ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        var active = lastUtc.HasValue && (_timeProvider.GetUtcNow() - lastUtc.Value) <= TimeSpan.FromMinutes(2);
        var hotkey = _options.CurrentValue.GlobalStopHotkey;

        return new RealtimeShellTakeoverStatus(
            ShellReporterActive: active,
            LastShellReportUtc: lastUtc,
            Mode: active ? "shell_readonly_foreground_and_hotkey" : "fallback_hotkey_and_stop_button",
            FallbackGuarantee: $"全局快捷键（{hotkey}）与页面停止按钮作为强保证兜底；Shell 轻量只读上报排除注入输入与 Pudding 自身窗口。",
            RealHardwareVerificationStatus: "待测（真机麦克风、真实低级键鼠钩子与真实桌面窗口实测按设计方案 §7 标为待测）");
    }

    public CreateRealtimeDesktopSessionResult CreateSession(CreateRealtimeDesktopSessionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var opts = _options.CurrentValue;
        if (_emergencyDisabled || !opts.Enabled)
            return CreateRealtimeDesktopSessionResult.Disabled();

        if (!request.Binding.IsValid)
        {
            return new CreateRealtimeDesktopSessionResult
            {
                Accepted = false,
                Message = "会话绑定信息不完整（workspace/session/agent/run/window 必填）。",
            };
        }

        if (request.Binding.IsSubAgent)
        {
            return new CreateRealtimeDesktopSessionResult
            {
                Accepted = false,
                Message = "子代理不得继承或启动窗口控制会话（设计方案 §4.1）。",
            };
        }

        var sessionId = $"rtd_{Guid.NewGuid():N}";
        var previewMode = request.PreviewOnly ?? opts.DefaultPreviewMode;
        var clock = new SystemRealtimeClock(_timeProvider);
        var artifactStore = new RealtimeSnapshotArtifactStore();
        var observer = new ComputerWindowToolObserverAdapter(
            _snapshotTool,
            artifactStore,
            clock,
            request.FrozenLlmRoute,
            _localArtifactResolver,
            request.CapabilityPolicy,
            TimeSpan.FromSeconds(Math.Max(1, opts.ControlSnapshotTtlSeconds)));
        var planner = new ResponsesRealtimePlannerAdapter(
            _gatewayFactory,
            artifactStore,
            request.Binding.WorkspaceId,
            request.FrozenLlmRoute);
        var executor = new ComputerWindowToolActionExecutorAdapter(_actTool, request.CapabilityPolicy);
        var approvalGate = new ToolApprovalActionGateAdapter(
            _approvalService,
            _actTool.Descriptor,
            request.Binding,
            request.UserId,
            request.AutoSubmitApprovalTicket);

        var outbound = Channel.CreateBounded<RealtimeChannelEnvelope>(new BoundedChannelOptions(128)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = false,
        });

        var puddingHandles = request.PuddingWindowHandles is { Count: > 0 }
            ? new HashSet<long>(request.PuddingWindowHandles)
            : null;

        var readOnlySamplerOptions = opts.CreateReadOnlySamplerOptions();
        IReadOnlyWindowFrameSource? readOnlyFrameSource = readOnlySamplerOptions.Enabled
            ? _readOnlyFrameSourceFactory.Create(request.Binding, request.Grant, clock, readOnlySamplerOptions)
            : null;

        var coordinator = new RealtimeSessionCoordinator(
            request.Binding,
            request.Grant,
            clock,
            observer,
            planner,
            executor,
            budget: opts.CreateSessionBudget(),
            approvalGate: approvalGate,
            writeLock: _writeLock,
            previewMode: previewMode,
            puddingWindowHandles: puddingHandles,
            puddingProcessId: request.PuddingProcessId,
            onEvent: evt => outbound.Writer.TryWrite(new RealtimeChannelEnvelope(
                MapEventType(evt.Kind),
                sessionId,
                _timeProvider.GetUtcNow(),
                evt)),
            changeDetectionOptions: opts.CreateChangeDetectionOptions(),
            readOnlySamplerOptions: readOnlySamplerOptions,
            readOnlyFrameSource: readOnlyFrameSource,
            localIntentOptions: opts.CreateLocalIntentModelOptions(),
            offlineCombo: opts.EnableOfflineComboExperiment);

        var modelLabel = request.FrozenLlmRoute is not null
            ? $"{request.FrozenLlmRoute.ProviderId}/{request.FrozenLlmRoute.ModelId}"
            : $"{opts.PreferredProviderId}/{opts.PreferredModelId}";

        var disclosure = coordinator.GetDataFlowDisclosure(
            cloudModelLabel: modelLabel,
            cloudSpeechLabel: "复用既有 /api/voice/asr 实时转写通道（PuddingSpeech.RealtimeAsrSession）");

        var live = new LiveSession(
            sessionId,
            request.Binding,
            coordinator,
            approvalGate,
            outbound,
            disclosure,
            puddingHandles,
            request.PuddingProcessId,
            readOnlyFrameSource);

        _sessions[sessionId] = live;

        var ticket = IssueChannelTicket(sessionId);
        var costSummary = coordinator.GetSessionCostSummary();
        var shellStatus = GetShellTakeoverStatus();

        outbound.Writer.TryWrite(new RealtimeChannelEnvelope(
            "session_ready",
            sessionId,
            _timeProvider.GetUtcNow(),
            new
            {
                sessionId,
                globalStopHotkey = opts.GlobalStopHotkey,
                previewMode,
                disclosure,
                costSummary,
                shellTakeoverStatus = shellStatus,
            }));

        return new CreateRealtimeDesktopSessionResult
        {
            FeatureDisabled = false,
            Accepted = true,
            SessionId = sessionId,
            ChannelTicket = ticket,
            GlobalStopHotkey = opts.GlobalStopHotkey,
            Disclosure = disclosure,
            CostSummary = costSummary,
            ShellTakeoverStatus = shellStatus,
            Message = "实时桌面会话已创建，请先核对数据流向说明后再开始操作。",
        };
    }

    public bool TryConsumeChannelTicket(string sessionId, string? ticket)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(sessionId) || ticket is not { Length: 64 })
            return false;

        if (!_tickets.TryRemove(ticket, out var entry))
            return false;

        return string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal)
            && entry.ExpiresUtc > _timeProvider.GetUtcNow()
            && _sessions.ContainsKey(sessionId);
    }

    public bool TryGetOutboundReader(string sessionId, out ChannelReader<RealtimeChannelEnvelope>? reader)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            reader = session.Outbound.Reader;
            return true;
        }

        reader = null;
        return false;
    }

    public async Task<bool> StartPttSpeechAsync(string sessionId, CancellationToken ct = default)
    {
        if (!IsEnabled || !_sessions.TryGetValue(sessionId, out var session))
            return false;

        if (session.Coordinator.OfflineComboEnabled)
            return false;

        // Starting a new PTT turn cancels any previous in-flight speech bridge immediately (改口/重启录音).
        await session.CancelSpeechBridgeAsync();

        var recognizer = await _speechRecognizerFactory.CreateRecognizerAsync(ct);
        var bridge = await RealtimeDesktopSpeechBridge.StartAsync(
            recognizer,
            async (speechEvent, rawEvent) =>
            {
                var update = await session.Coordinator.IngestSpeechEventAsync(speechEvent, allowReadOnlyWarmup: false, CancellationToken.None);
                session.Outbound.Writer.TryWrite(new RealtimeChannelEnvelope(
                    "speech_state",
                    sessionId,
                    _timeProvider.GetUtcNow(),
                    new
                    {
                        rawType = rawEvent.Type,
                        update.State,
                        update.PreviewText,
                        update.ConfirmedText,
                        update.FinalizedText,
                        update.StopRequested,
                        update.DraftText,
                        update.ErrorCode,
                    }));

                if (speechEvent.Kind == SpeechEventKind.Completed
                    && update is { State: SpeechTurnState.Finalized, FinalizedText: { Length: > 0 } text, StopRequested: false })
                {
                    var pttReleasedAtMs = session.TakePttReleasedAtMs();
                    var drainMs = pttReleasedAtMs.HasValue
                        ? Math.Max(0, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds() - pttReleasedAtMs.Value)
                        : (double?)null;

                    await SubmitInstructionAsync(
                        sessionId,
                        new RealtimeVoiceTurnSubmission(
                            Instruction: text,
                            IsCorrection: session.HasEverDispatched,
                            SpeechSeconds: session.ActiveSpeechBridge?.SentAudioSeconds ?? 0,
                            PttReleasedAtMs: pttReleasedAtMs,
                            AsrDrainMs: drainMs),
                        CancellationToken.None);
                }
            },
            ct);

        session.SetSpeechBridge(bridge);
        session.Outbound.Writer.TryWrite(new RealtimeChannelEnvelope(
            "ptt_started",
            sessionId,
            _timeProvider.GetUtcNow(),
            new { mode = "push_to_talk", reuse = "PuddingSpeech.RealtimeAsrSession" }));
        return true;
    }

    public bool TrySendPttAudioFrame(string sessionId, byte[] pcmBytes) =>
        IsEnabled && _sessions.TryGetValue(sessionId, out var session) && session.TrySendPcm(pcmBytes);

    public bool FinishPttSpeech(string sessionId, double? pttReleasedAtMs = null)
    {
        if (!IsEnabled || !_sessions.TryGetValue(sessionId, out var session))
            return false;

        session.MarkPttReleased(pttReleasedAtMs ?? _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        return session.FinishSpeech();
    }

    public async Task<bool> CancelPttSpeechAsync(string sessionId, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            return false;

        await session.CancelSpeechBridgeAsync();
        await session.Coordinator.IngestSpeechEventAsync(new SpeechStreamEvent(SpeechEventKind.Canceled), ct: ct);
        return true;
    }

    public async Task<SpeechUpdateResult?> IngestExternalSpeechEventAsync(
        string sessionId,
        SpeechStreamEvent evt,
        bool allowReadOnlyWarmup = false,
        double? pttReleasedAtMs = null,
        double? asrDrainMs = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled || !_sessions.TryGetValue(sessionId, out var session))
            return null;

        var update = await session.Coordinator.IngestSpeechEventAsync(evt, allowReadOnlyWarmup, ct);
        if (session.Coordinator.OfflineComboEnabled && update.StopRequested)
            await session.DisposeReadOnlyFrameSourceAsync();
        session.Outbound.Writer.TryWrite(new RealtimeChannelEnvelope(
            "speech_state",
            sessionId,
            _timeProvider.GetUtcNow(),
            update));

        if (evt.Kind == SpeechEventKind.Completed
            && update is { State: SpeechTurnState.Finalized, FinalizedText: { Length: > 0 } text, StopRequested: false })
        {
            await SubmitInstructionAsync(
                sessionId,
                new RealtimeVoiceTurnSubmission(
                    Instruction: text,
                    IsCorrection: session.HasEverDispatched,
                    SpeechSeconds: evt.AudioSecondsDelta,
                    PttReleasedAtMs: pttReleasedAtMs,
                    AsrDrainMs: asrDrainMs),
                ct);
        }

        return update;
    }

    public async Task<RealtimeSessionTurnSubmissionResult> SubmitInstructionAsync(
        string sessionId,
        RealtimeVoiceTurnSubmission submission,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(submission);

        if (!IsEnabled)
        {
            return new RealtimeSessionTurnSubmissionResult(
                FeatureDisabled: true,
                SessionFound: false,
                Outcome: null,
                PreviewedProposal: null,
                LastApproval: null,
                CostSummary: null,
                PttInputGap: null,
                Message: "实时桌面助手当前处于默认关闭状态（RealtimeDesktopAgent:Enabled=false）。");
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return new RealtimeSessionTurnSubmissionResult(
                FeatureDisabled: false,
                SessionFound: false,
                Outcome: null,
                PreviewedProposal: null,
                LastApproval: null,
                CostSummary: null,
                PttInputGap: null,
                Message: $"未找到实时桌面会话 '{sessionId}'。");
        }

        // Cancel any lingering speech stream when a new instruction / correction arrives.
        await session.CancelSpeechBridgeAsync();
        session.HasEverDispatched = true;

        var outcome = submission.IsCorrection
            ? await session.Coordinator.SupersedeWithCorrectionAsync(
                submission.Instruction,
                submission.ExplicitGoal,
                submission.SpeechSeconds,
                ct)
            : await session.Coordinator.ExecuteInstructionAsync(
                submission.Instruction,
                submission.ExplicitGoal,
                speechSeconds: submission.SpeechSeconds,
                ct: ct);

        if (session.Coordinator.OfflineComboEnabled && session.Coordinator.IsDispatchClosed)
            await session.DisposeReadOnlyFrameSourceAsync();

        PttInputGapMeasurement? pttMeasurement = null;
        if (submission.PttReleasedAtMs.HasValue)
        {
            var drain = submission.AsrDrainMs ?? 0;
            var overhead = submission.PreDispatchOverheadMs ?? 0;
            pttMeasurement = submission.UsesNativeImageInput
                ? PttDesktopInputGapAnalyzer.MeasureNativeInputPenalty(submission.PttReleasedAtMs.Value, drain, overhead)
                : PttDesktopInputGapAnalyzer.MeasureUiaPath(submission.PttReleasedAtMs.Value, drain, overhead);
        }

        var cost = outcome.CostSummary ?? session.Coordinator.GetSessionCostSummary();
        session.Outbound.Writer.TryWrite(new RealtimeChannelEnvelope(
            "turn_outcome",
            sessionId,
            _timeProvider.GetUtcNow(),
            new
            {
                outcome,
                previewedProposal = session.ApprovalGate.PreviewedProposal,
                lastApproval = session.ApprovalGate.LastApproval,
                costSummary = cost,
                pttInputGap = pttMeasurement,
            }));

        return new RealtimeSessionTurnSubmissionResult(
            FeatureDisabled: false,
            SessionFound: true,
            Outcome: outcome,
            PreviewedProposal: session.ApprovalGate.PreviewedProposal,
            LastApproval: session.ApprovalGate.LastApproval,
            CostSummary: cost,
            PttInputGap: pttMeasurement,
            Message: outcome.Message);
    }

    public async Task<StopAckResult?> StopSessionAsync(
        string sessionId,
        InterruptReason reason,
        CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            return null;

        await session.CancelSpeechBridgeAsync();
        var ack = await session.Coordinator.InterruptWithAckAsync(reason, ct);
        await session.DisposeReadOnlyFrameSourceAsync();
        return ack;
    }

    public async Task<IReadOnlyList<StopAckResult>> StopAllActiveSessionsAsync(
        InterruptReason reason,
        CancellationToken ct = default)
    {
        var results = new List<StopAckResult>();
        foreach (var pair in _sessions.ToArray())
        {
            await pair.Value.CancelSpeechBridgeAsync();
            var ack = await pair.Value.Coordinator.InterruptWithAckAsync(reason, ct);
            await pair.Value.DisposeReadOnlyFrameSourceAsync();
            results.Add(ack);
        }
        return results;
    }

    public async Task<IReadOnlyList<TakeoverEvaluation>> ReportShellInputActivityAsync(
        InputActivityEvent activity,
        IReadOnlySet<long>? puddingWindowHandles = null,
        int? puddingProcessId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(activity);
        Interlocked.Exchange(ref _lastShellReportTicks, _timeProvider.GetUtcNow().UtcTicks);

        var evaluations = new List<TakeoverEvaluation>();
        foreach (var pair in _sessions.ToArray())
        {
            var eval = await pair.Value.Coordinator.NotifyWindowInputActivityAsync(
                activity,
                puddingWindowHandles ?? pair.Value.PuddingWindowHandles,
                puddingProcessId ?? pair.Value.PuddingProcessId,
                ct);
            if (eval.ShouldPause)
            {
                await pair.Value.CancelSpeechBridgeAsync();
                if (pair.Value.Coordinator.OfflineComboEnabled)
                    await pair.Value.DisposeReadOnlyFrameSourceAsync();
            }
            evaluations.Add(eval);
        }

        return evaluations;
    }

    public async Task<bool> ResumeSessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (!IsEnabled || !_sessions.TryGetValue(sessionId, out var session))
            return false;

        return await session.Coordinator.ResumeAfterPauseAsync(ct);
    }

    public CostEstimateSummary? GetCostSummary(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var session)
            ? session.Coordinator.GetSessionCostSummary()
            : null;

    public bool TrySubmitCandidateThumbnail(string sessionId, ThumbnailFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!IsEnabled || !_sessions.TryGetValue(sessionId, out var session))
            return false;

        return session.Coordinator.SubmitCandidateFrame(frame);
    }

    public ChangeAssistedPollStepResult? EvaluateObservationTick(
        string sessionId,
        ThumbnailFrame? candidateFrame = null,
        ThumbnailRect? activeTargetRegion = null)
    {
        if (!IsEnabled || !_sessions.TryGetValue(sessionId, out var session))
            return null;

        return session.Coordinator.EvaluateObservationTick(candidateFrame, activeTargetRegion);
    }

    public async Task<ReadOnlySampleStepResult?> RunReadOnlySamplerStepAsync(
        string sessionId,
        ThumbnailRect? activeTargetRegion = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled || !_sessions.TryGetValue(sessionId, out var session))
            return null;

        var result = await session.Coordinator.RunReadOnlySamplerStepAsync(activeTargetRegion, ct);
        if (result.Stopped)
            await session.DisposeReadOnlyFrameSourceAsync();

        return result;
    }

    public ReadOnlySamplerState? GetReadOnlySamplerState(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var session)
            ? session.Coordinator.ReadOnlySamplerState
            : null;

    public async Task CloseSessionAsync(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var session))
        {
            await session.CancelSpeechBridgeAsync();
            await session.Coordinator.InterruptWithAckAsync(InterruptReason.Disconnected, CancellationToken.None);
            await session.DisposeReadOnlyFrameSourceAsync();
            session.Outbound.Writer.TryComplete();
        }
    }

    public async Task EmergencyDisableAllAsync(CancellationToken ct = default)
    {
        _emergencyDisabled = true;
        foreach (var pair in _sessions.ToArray())
        {
            if (_sessions.TryRemove(pair.Key, out var session))
            {
                await session.CancelSpeechBridgeAsync();
                await session.Coordinator.InterruptWithAckAsync(InterruptReason.PermissionRevoked, ct);
                await session.DisposeReadOnlyFrameSourceAsync();
                session.Outbound.Writer.TryComplete();
            }
        }
    }

    private string IssueChannelTicket(string sessionId)
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var entry in _tickets)
        {
            if (entry.Value.ExpiresUtc <= now)
                _tickets.TryRemove(entry.Key, out _);
        }

        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _tickets[ticket] = (sessionId, now.AddSeconds(30));
        return ticket;
    }

    private static string MapEventType(RealtimeSessionEventKind kind) => kind switch
    {
        RealtimeSessionEventKind.PhaseChanged => "phase_changed",
        RealtimeSessionEventKind.SpeechUpdated => "speech_state",
        RealtimeSessionEventKind.IntentSuperseded => "intent_superseded",
        RealtimeSessionEventKind.ProposalPreviewed => "proposal_preview",
        RealtimeSessionEventKind.CostUpdated => "cost_updated",
        RealtimeSessionEventKind.TakeoverEvaluated => "takeover_evaluated",
        RealtimeSessionEventKind.StopAcknowledged => "stop_ack",
        RealtimeSessionEventKind.TurnCompleted => "turn_completed",
        RealtimeSessionEventKind.ChangeDetectionEvaluated => "change_detection",
        RealtimeSessionEventKind.ReadOnlySamplerChangeReported => "readonly_sampler_change",
        RealtimeSessionEventKind.ReadOnlySamplerStopped => "readonly_sampler_stopped",
        _ => "event",
    };

    private sealed class LiveSession(
        string sessionId,
        SessionBinding binding,
        RealtimeSessionCoordinator coordinator,
        ToolApprovalActionGateAdapter approvalGate,
        Channel<RealtimeChannelEnvelope> outbound,
        DataFlowDisclosure disclosure,
        IReadOnlySet<long>? puddingWindowHandles,
        int? puddingProcessId,
        IReadOnlyWindowFrameSource? readOnlyFrameSource)
    {
        private readonly object _speechLock = new();
        private RealtimeDesktopSpeechBridge? _speechBridge;
        private IReadOnlyWindowFrameSource? _readOnlyFrameSource = readOnlyFrameSource;
        private double? _lastPttReleasedAtMs;

        public string SessionId => sessionId;
        public SessionBinding Binding => binding;
        public RealtimeSessionCoordinator Coordinator => coordinator;
        public ToolApprovalActionGateAdapter ApprovalGate => approvalGate;
        public Channel<RealtimeChannelEnvelope> Outbound => outbound;
        public DataFlowDisclosure Disclosure => disclosure;
        public IReadOnlySet<long>? PuddingWindowHandles => puddingWindowHandles;
        public int? PuddingProcessId => puddingProcessId;
        public bool HasEverDispatched { get; set; }

        public RealtimeDesktopSpeechBridge? ActiveSpeechBridge
        {
            get { lock (_speechLock) return _speechBridge; }
        }

        public void SetSpeechBridge(RealtimeDesktopSpeechBridge bridge)
        {
            lock (_speechLock) _speechBridge = bridge;
        }

        public bool TrySendPcm(byte[] pcmBytes)
        {
            RealtimeDesktopSpeechBridge? bridge;
            lock (_speechLock) bridge = _speechBridge;
            return bridge?.TryEnqueuePcm16(pcmBytes) ?? false;
        }

        public bool FinishSpeech()
        {
            RealtimeDesktopSpeechBridge? bridge;
            lock (_speechLock) bridge = _speechBridge;
            return bridge?.Finish() ?? false;
        }

        public void MarkPttReleased(double releasedAtMs)
        {
            lock (_speechLock) _lastPttReleasedAtMs = releasedAtMs;
        }

        public double? TakePttReleasedAtMs()
        {
            lock (_speechLock)
            {
                var value = _lastPttReleasedAtMs;
                _lastPttReleasedAtMs = null;
                return value;
            }
        }

        public async Task CancelSpeechBridgeAsync()
        {
            RealtimeDesktopSpeechBridge? bridge;
            lock (_speechLock)
            {
                bridge = _speechBridge;
                _speechBridge = null;
            }

            if (bridge is not null)
                await bridge.DisposeAsync();
        }

        public async Task DisposeReadOnlyFrameSourceAsync()
        {
            IReadOnlyWindowFrameSource? source;
            lock (_speechLock)
            {
                source = _readOnlyFrameSource;
                _readOnlyFrameSource = null;
            }

            if (source is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync();
            else if (source is IDisposable disposable)
                disposable.Dispose();
        }
    }
}
