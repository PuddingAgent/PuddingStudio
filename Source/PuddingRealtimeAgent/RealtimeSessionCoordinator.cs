namespace PuddingRealtimeAgent;

public enum RealtimeSessionPhase
{
    WaitingForInstruction = 0,
    Observing,
    Planning,
    AwaitingConfirmation,
    Executing,
    Verifying,
    Paused,
    PendingVerification,
    Completed,
    Ended,
}

public enum InterruptReason
{
    UserStop = 0,
    UserVoiceCorrection,
    UserTakeoverInput,
    GlobalHotkeyStop,
    PermissionRevoked,
    PermissionExpired,
    WindowReplaced,
    ScreenLocked,
    Disconnected,
    ProcessRestarted,
}

/// <summary>
/// Monotonic timing milestones recorded on a single clock (§7 可复现的验收方法).
/// </summary>
public sealed record RealtimeTurnTimeline(
    TimeSpan? InputSubmittedAt,
    TimeSpan? IntentFinalizedAt,
    TimeSpan? ObservationCompletedAt,
    TimeSpan? FirstValidProposalAt,
    TimeSpan? ActionDispatchedAt,
    TimeSpan? ApplicationChangedAt,
    TimeSpan? VerificationCompletedAt,
    TimeSpan? StopSignalReceivedAt,
    TimeSpan? DispatchClosedAt)
{
    public TimeSpan? StopToDispatchCloseLatency =>
        StopSignalReceivedAt.HasValue && DispatchClosedAt.HasValue
            ? DispatchClosedAt.Value - StopSignalReceivedAt.Value
            : null;

    public TimeSpan? EndToEndLatency =>
        InputSubmittedAt.HasValue && VerificationCompletedAt.HasValue
            ? VerificationCompletedAt.Value - InputSubmittedAt.Value
            : null;

    public TimeSpan? InputToFirstValidActionLatency =>
        InputSubmittedAt.HasValue && ActionDispatchedAt.HasValue
            ? ActionDispatchedAt.Value - InputSubmittedAt.Value
            : null;
}

public sealed record CommittedActionRecord(
    int IntentVersion,
    string ActionId,
    string SnapshotId,
    string Action,
    string? ElementRef,
    string? Text,
    ActionExecutionReceipt Receipt);

public sealed record RealtimeTurnOutcome(
    RealtimeSessionPhase Phase,
    int IntentVersion,
    bool GoalAchieved,
    FailureClassification Failure,
    string Message,
    bool UsedLocalRuleOnly,
    IReadOnlyList<CommittedActionRecord> CommittedActions,
    IReadOnlyList<string> PendingVerificationActionIds,
    IReadOnlyList<string> SuggestedNextActions,
    BudgetUsage Usage,
    RealtimeTurnTimeline Timeline,
    string? DraftText = null,
    int RejectedLateProposals = 0,
    int RejectedInvalidProposals = 0,
    CostEstimateSummary? CostSummary = null,
    TakeoverEvaluation? LastTakeover = null);

/// <summary>
/// Single-window realtime session coordinator (§3, §4, §5).
/// Owns intent versioning, serialized single-dispatch commit gating ("at-most-once write"),
/// speech transcript reduction, local-vs-planner routing, interruption/takeover handling,
/// budget guardrails, and post-action re-observation verification.
/// </summary>
public sealed class RealtimeSessionCoordinator
{
    private readonly SessionBinding _binding;
    private readonly IRealtimeClock _clock;
    private readonly IWindowObserver _observer;
    private readonly IRealtimePlanner _planner;
    private readonly ILocalIntentModel? _localIntentModel;
    private readonly IWindowActionExecutor _executor;
    private readonly IActionApprovalGate? _approvalGate;
    private readonly IWindowWriteLock? _writeLock;
    private readonly SessionBudget _budget;
    private readonly IReadOnlySet<long>? _puddingWindowHandles;
    private readonly int? _puddingProcessId;
    private readonly Action<RealtimeSessionEvent>? _onEvent;
    private readonly ChangeDetectionOptions _changeDetectionOptions;
    private readonly LatestCandidateFrameSlot _latestFrameSlot = new();
    private readonly ThumbnailChangeDetector _changeDetector;
    private readonly object _changeDetectorGate = new();
    private readonly ReadOnlySamplerOptions _readOnlySamplerOptions;
    private readonly ReadOnlyWindowSampler? _readOnlySampler;
    private readonly object _samplerSignalGate = new();
    private ReadOnlySampleChangeReport? _pendingSamplerChangeReport;
    private bool _pendingSamplerCrossWindow;

    private readonly SemaphoreSlim _serialGate = new(1, 1);
    private readonly SpeechTranscriptReducer _speech = new();
    private readonly HashSet<string> _consumedSnapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CommittedActionRecord> _committedByActionId = new(StringComparer.Ordinal);
    private readonly List<CommittedActionRecord> _committedOrder = [];
    private readonly List<string> _writtenTexts = [];
    private readonly List<string> _pendingVerificationActionIds = [];

    private CapabilityGrant _grant;
    private int _intentVersion;
    private bool _dispatchClosed;
    private bool _isEnded;
    private bool _isExecutingAction;
    private bool _previewMode;
    private RealtimeSessionPhase _phase = RealtimeSessionPhase.WaitingForInstruction;
    private InterruptReason? _lastInterruptReason;
    private TakeoverEvaluation? _lastTakeoverEvaluation;
    private CancellationTokenSource? _activeTurnCts;
    private int _actionSeq;
    private TimeSpan? _lastStopReceivedAt;
    private TimeSpan? _lastDispatchClosedAt;
    private int _sessionModelRequests;
    private int _sessionLocalModelRequests;
    private int _sessionOutboundImages;
    private long _sessionOutboundImageBytes;
    private int _sessionInputTokens;
    private int _sessionOutputTokens;
    private double _sessionSpeechSeconds;
    private int _ignoredSelfWindowInputCount;
    private int _ignoredUnrelatedWindowInputCount;
    private int _ignoredExecutorInputCount;
    private int _changeTriggeredProposalCancels;
    private ChangeDetectionDecision? _lastChangeDecision;

    public RealtimeSessionCoordinator(
        SessionBinding binding,
        CapabilityGrant initialGrant,
        IRealtimeClock clock,
        IWindowObserver observer,
        IRealtimePlanner planner,
        IWindowActionExecutor executor,
        SessionBudget? budget = null,
        IActionApprovalGate? approvalGate = null,
        IWindowWriteLock? writeLock = null,
        bool previewMode = false,
        IReadOnlySet<long>? puddingWindowHandles = null,
        int? puddingProcessId = null,
        Action<RealtimeSessionEvent>? onEvent = null,
        ChangeDetectionOptions? changeDetectionOptions = null,
        ReadOnlySamplerOptions? readOnlySamplerOptions = null,
        IReadOnlyWindowFrameSource? readOnlyFrameSource = null,
        LocalIntentModelOptions? localIntentOptions = null,
        ILocalIntentModel? localIntentModel = null,
        bool offlineCombo = false)
    {
        if (!binding.IsValid)
            throw new ArgumentException("SessionBinding requires valid workspace, session, agent, run, and window identity.", nameof(binding));
        if (binding.IsSubAgent)
            throw new InvalidOperationException("Sub-agents do not inherit window control sessions (§4.1).");

        _binding = binding;
        OfflineComboEnabled = offlineCombo;
        _grant = EffectiveGrant(initialGrant ?? throw new ArgumentNullException(nameof(initialGrant)));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _observer = observer ?? throw new ArgumentNullException(nameof(observer));
        _planner = planner ?? throw new ArgumentNullException(nameof(planner));
        if (!offlineCombo && localIntentOptions?.Enabled == true)
            _localIntentModel = localIntentModel ?? new BigramScrollIntentModel();
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _budget = budget ?? new SessionBudget();
        _approvalGate = approvalGate;
        _writeLock = writeLock;
        _previewMode = previewMode;
        _puddingWindowHandles = puddingWindowHandles;
        _puddingProcessId = puddingProcessId;
        _onEvent = onEvent;
        // M4-4 has only one authorized source and one diff baseline. Do not also
        // accept arbitrary pushed frames or run a second diff over the same pixels.
        _changeDetectionOptions = offlineCombo ? ChangeDetectionOptions.Disabled
            : changeDetectionOptions ?? ChangeDetectionOptions.Disabled;
        _changeDetector = new ThumbnailChangeDetector(binding.Window, _changeDetectionOptions, clock);
        _readOnlySamplerOptions = readOnlySamplerOptions ?? ReadOnlySamplerOptions.Disabled;
        if (offlineCombo)
        {
            _readOnlySamplerOptions = _readOnlySamplerOptions with
            {
                Enabled = true,
                MaxConsecutiveErrors = 1,
                OfflineCombo = true,
                ChangeDetection = changeDetectionOptions ?? _readOnlySamplerOptions.ChangeDetection
            };
        }
        if (_readOnlySamplerOptions.Enabled && readOnlyFrameSource is not null)
        {
            _readOnlySampler = new ReadOnlyWindowSampler(
                binding,
                () => _grant,
                clock,
                readOnlyFrameSource,
                _readOnlySamplerOptions,
                onChangeReported: HandleReadOnlySamplerChangeReported,
                onStopped: HandleReadOnlySamplerStopped);
        }
    }

    public int CurrentIntentVersion => Volatile.Read(ref _intentVersion);
    public RealtimeSessionPhase Phase => _phase;
    public bool IsDispatchClosed => _dispatchClosed;
    public IReadOnlyList<CommittedActionRecord> CommittedActions => _committedOrder;
    public IReadOnlyList<string> PendingVerificationActionIds => _pendingVerificationActionIds;
    public InterruptReason? LastInterruptReason => _lastInterruptReason;
    public TakeoverEvaluation? LastTakeoverEvaluation => _lastTakeoverEvaluation;
    public int IgnoredSelfWindowInputCount => Volatile.Read(ref _ignoredSelfWindowInputCount);
    public int IgnoredUnrelatedWindowInputCount => Volatile.Read(ref _ignoredUnrelatedWindowInputCount);
    public int IgnoredExecutorInputCount => Volatile.Read(ref _ignoredExecutorInputCount);
    public bool OfflineComboEnabled { get; }
    public bool IsChangeDetectionEnabled => _changeDetectionOptions.Enabled || (OfflineComboEnabled && IsReadOnlySamplerEnabled);
    public int DroppedCandidateFrameCount => OfflineComboEnabled
        ? _readOnlySampler?.DroppedCandidateFrameCount ?? 0 : _latestFrameSlot.DroppedFrameCount;
    public int FilteredCursorBlinkCount
    {
        get
        {
            if (OfflineComboEnabled) return _readOnlySampler?.FilteredCursorBlinkCount ?? 0;
            lock (_changeDetectorGate) return _changeDetector.FilteredCursorBlinkCount;
        }
    }
    public int FilteredLocalAnimationCount
    {
        get
        {
            if (OfflineComboEnabled) return _readOnlySampler?.FilteredLocalAnimationCount ?? 0;
            lock (_changeDetectorGate) return _changeDetector.FilteredLocalAnimationCount;
        }
    }
    public int ChangeTriggeredProposalCancels => Volatile.Read(ref _changeTriggeredProposalCancels);
    public ChangeDetectionDecision? LastChangeDecision => _lastChangeDecision;
    public bool IsReadOnlySamplerEnabled => _readOnlySamplerOptions.Enabled && _readOnlySampler is not null;
    public ReadOnlySamplerState ReadOnlySamplerState => _readOnlySampler?.State ?? ReadOnlySamplerState.Disabled;
    public ReadOnlySamplerStopReason ReadOnlySamplerStopReason => _readOnlySampler?.StopReason ?? ReadOnlySamplerStopReason.Disabled;
    public int ReadOnlySamplerSampleCount => _readOnlySampler?.TotalSamplesCaptured ?? 0;
    public int ReadOnlySamplerChangeReportCount => _readOnlySampler?.ReportedChangeCount ?? 0;
    public int ReadOnlySamplerSuppressedCount => _readOnlySampler?.SuppressedSampleCount ?? 0;
    public int ReadOnlySamplerErrorCount => _readOnlySampler?.ErrorCount ?? 0;
    public ReadOnlySampleChangeReport? LastReadOnlySamplerReport => _readOnlySampler?.LastChangeReport;

    /// <summary>
    /// M4-2 (§5 后续再评估连续观察): executes one read-only sampling step against the single authorized window.
    /// Strictly read-only: NEVER calls <see cref="IWindowObserver"/>, NEVER refreshes <see cref="CapabilityGrant"/>,
    /// NEVER issues control credentials, and stops immediately on any permission/window/capture anomaly.
    /// </summary>
    public Task<ReadOnlySampleStepResult> RunReadOnlySamplerStepAsync(
        ThumbnailRect? activeTargetRegion = null,
        CancellationToken ct = default)
    {
        if (!_readOnlySamplerOptions.Enabled || _readOnlySampler is null)
        {
            return Task.FromResult(new ReadOnlySampleStepResult(
                Sampled: false,
                ChangeReported: false,
                Stopped: true,
                State: ReadOnlySamplerState.Disabled,
                StopReason: ReadOnlySamplerStopReason.Disabled,
                ChangeReport: null,
                Decision: null,
                Reason: "readonly_sampler_disabled"));
        }

        return OfflineComboEnabled
            ? SampleOfflineAsync(_readOnlySampler, activeTargetRegion, ct)
            : _readOnlySampler.SampleOnceAsync(activeTargetRegion, ct);
    }

    private async Task<ReadOnlySampleStepResult> SampleOfflineAsync(
        ReadOnlyWindowSampler sampler, ThumbnailRect? target, CancellationToken ct)
    {
        var step = await sampler.SampleOnceAsync(target, ct);
        if (step.State == ReadOnlySamplerState.StoppedOnError && !_isEnded)
        {
            // A failed local observation must never turn into a blind retry or a cloud fallback.
            var reason = step.StopReason switch
            {
                ReadOnlySamplerStopReason.GrantExpired => InterruptReason.PermissionExpired,
                ReadOnlySamplerStopReason.GrantMissingReadPermission => InterruptReason.PermissionRevoked,
                ReadOnlySamplerStopReason.CrossWindowDetected => InterruptReason.WindowReplaced,
                ReadOnlySamplerStopReason.ScreenLocked => InterruptReason.ScreenLocked,
                _ => InterruptReason.Disconnected
            };
            await InterruptAsync(reason, CancellationToken.None);
        }
        return step;
    }

    public void StopReadOnlySampler(
        ReadOnlySamplerStopReason reason = ReadOnlySamplerStopReason.ManualStop,
        string? message = null) =>
        _readOnlySampler?.Stop(reason, message);

    public void ResetReadOnlySamplerBaseline(ThumbnailFrame baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        // The offline baseline must come from the same authorized sampler as later frames.
        if (OfflineComboEnabled || !_readOnlySamplerOptions.Enabled || _readOnlySampler is null)
            return;

        _readOnlySampler.ResetBaseline(baseline);
    }

    /// <summary>
    /// M4 (§5 控制流量): pushes a candidate thumbnail into the latest-only single slot.
    /// Older unconsumed candidate frames are overwritten and counted in <see cref="DroppedCandidateFrameCount"/>.
    /// Strictly read-only: NEVER calls <see cref="IWindowObserver"/>, NEVER refreshes grants or control credentials,
    /// and NEVER drops actions, receipts, or stop signals.
    /// </summary>
    public bool SubmitCandidateFrame(ThumbnailFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!_changeDetectionOptions.Enabled)
            return false;

        return _latestFrameSlot.Push(frame);
    }

    /// <summary>Syncs the change-detection baseline to a known stable thumbnail without invoking any observer.</summary>
    public void ResetChangeDetectionBaseline(ThumbnailFrame baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        if (!_changeDetectionOptions.Enabled)
            return;

        lock (_changeDetectorGate)
        {
            _changeDetector.ResetBaseline(baseline);
        }
    }

    /// <summary>
    /// M4 (§5 控制流量): evaluates only the latest pending candidate thumbnail.
    /// Strictly advisory ("when to re-observe"): NEVER calls <see cref="IWindowObserver"/>,
    /// NEVER refreshes authorization, and NEVER issues control credentials.
    /// </summary>
    public ChangeDetectionDecision? EvaluateLatestCandidateFrame(ThumbnailRect? activeTargetRegion = null)
    {
        if (!_changeDetectionOptions.Enabled)
            return null;

        if (!_latestFrameSlot.TryTakeLatest(out var frame) || frame is null)
            return null;

        ChangeDetectionDecision decision;
        lock (_changeDetectorGate)
        {
            decision = _changeDetector.Evaluate(frame, activeTargetRegion);
        }

        _lastChangeDecision = decision;
        EmitEvent(new RealtimeSessionEvent(
            RealtimeSessionEventKind.ChangeDetectionEvaluated,
            CurrentIntentVersion,
            _phase,
            _clock.Elapsed,
            decision.ShouldCancelPendingProposal
                ? $"缩略图差分检测到 {decision.Outcome}（{decision.Reason}），取消旧提议并准备重新获取可控快照。"
                : decision.ShouldReobserve
                    ? $"缩略图差分检测到 {decision.Outcome}（变化比例 {decision.GlobalChangedRatio:P1}），建议重看窗口。"
                    : $"缩略图差分已过滤 {decision.Outcome}（{decision.Reason}），无需重看。",
            ChangeDetection: decision));

        return decision;
    }

    /// <summary>
    /// M4 (§5 控制流量): advisory gate for deciding whether a monitoring/re-check tick needs a real observation.
    /// When change detection is disabled (default), preserves on-demand behavior (<c>ShouldReobserve = true</c>).
    /// NEVER calls <see cref="IWindowObserver"/> and NEVER refreshes authorization or control credentials.
    /// </summary>
    public ChangeAssistedPollStepResult EvaluateObservationTick(
        ThumbnailFrame? candidateFrame = null,
        ThumbnailRect? activeTargetRegion = null)
    {
        if (OfflineComboEnabled)
            return new ChangeAssistedPollStepResult(IsChangeDetectionEnabled, false, null, 0, "use_authorized_sampler_step");

        if (!_changeDetectionOptions.Enabled)
        {
            return new ChangeAssistedPollStepResult(
                ChangeDetectionEnabled: false,
                ShouldReobserve: true,
                Decision: null,
                DroppedCandidateFrames: 0,
                Reason: "change_detection_disabled_on_demand_default");
        }

        if (candidateFrame is not null)
            _latestFrameSlot.Push(candidateFrame);

        var decision = EvaluateLatestCandidateFrame(activeTargetRegion);
        if (decision is null)
        {
            return new ChangeAssistedPollStepResult(
                ChangeDetectionEnabled: true,
                ShouldReobserve: false,
                Decision: null,
                DroppedCandidateFrames: _latestFrameSlot.DroppedFrameCount,
                Reason: "no_candidate_frame_pending");
        }

        return new ChangeAssistedPollStepResult(
            ChangeDetectionEnabled: true,
            ShouldReobserve: decision.ShouldReobserve,
            Decision: decision,
            DroppedCandidateFrames: _latestFrameSlot.DroppedFrameCount,
            Reason: decision.Reason);
    }

    public CostEstimateSummary GetSessionCostSummary()
    {
        var usage = new BudgetUsage(
            _sessionModelRequests,
            _sessionOutboundImages,
            _sessionOutboundImageBytes,
            TimeSpan.Zero,
            TimeSpan.Zero,
            _sessionSpeechSeconds,
            _sessionInputTokens,
            _sessionOutputTokens) { LocalModelRequests = _sessionLocalModelRequests };
        return CostEstimator.Evaluate(usage, _budget, _budget.PricingRates, _committedOrder);
    }

    public DataFlowDisclosure GetDataFlowDisclosure(
        string? cloudModelLabel = "deepseek/deepseek-flash",
        string? cloudSpeechLabel = "已配置的流式语音转写服务（复用 /api/voice/asr）") =>
        DataFlowDisclosure.Build(_grant, cloudModelLabel, cloudSpeechLabel, OfflineComboEnabled && IsReadOnlySamplerEnabled);

    private CapabilityGrant EffectiveGrant(CapabilityGrant grant) => OfflineComboEnabled
        ? grant with { Capabilities = grant.Capabilities &
            (RealtimeCapabilities.LocalControlOnly | RealtimeCapabilities.CaptureWindowImage) }
        : grant;

    /// <summary>Updates the active capability grant (e.g., after re-authorization).</summary>
    public async Task UpdateGrantAsync(CapabilityGrant grant, CancellationToken ct = default)
    {
        await _serialGate.WaitAsync(ct);
        try
        {
            _grant = EffectiveGrant(grant ?? throw new ArgumentNullException(nameof(grant)));
        }
        finally
        {
            _serialGate.Release();
        }
    }

    /// <summary>Resumes a paused session after explicit user confirmation ("继续").</summary>
    public async Task<bool> ResumeAfterPauseAsync(CancellationToken ct = default)
    {
        await _serialGate.WaitAsync(ct);
        try
        {
            if (_isEnded || _phase == RealtimeSessionPhase.PendingVerification)
                return false;
            if (_grant.IsExpired(_clock.UtcNow))
                return false;

            _dispatchClosed = false;
            _lastInterruptReason = null;
            _phase = RealtimeSessionPhase.WaitingForInstruction;
            return true;
        }
        finally
        {
            _serialGate.Release();
        }
    }

    /// <summary>
    /// Handles a user or system input event.
    /// Executor-originated inputs MUST NOT be misclassified as user takeover (§5).
    /// </summary>
    public async Task<bool> NotifyInputActivityAsync(bool isFromExecutor, CancellationToken ct = default)
    {
        if (isFromExecutor)
        {
            Interlocked.Increment(ref _ignoredExecutorInputCount);
            return false;
        }

        await InterruptAsync(InterruptReason.UserTakeoverInput, ct);
        return true;
    }

    /// <summary>
    /// M3 target-window takeover classifier (§5):
    /// distinguishes target window input (pauses &amp; closes dispatch), Pudding self-window input (ignored, never false positive),
    /// unrelated window input (ignored), and executor/injected input (ignored).
    /// </summary>
    public async Task<TakeoverEvaluation> NotifyWindowInputActivityAsync(
        InputActivityEvent activity,
        IReadOnlySet<long>? puddingWindowHandles = null,
        int? puddingProcessId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(activity);

        var evaluation = TakeoverActivityClassifier.Evaluate(
            _binding.Window,
            activity,
            puddingWindowHandles ?? _puddingWindowHandles,
            puddingProcessId ?? _puddingProcessId);

        _lastTakeoverEvaluation = evaluation;

        switch (evaluation.Source)
        {
            case InputActivitySource.ExecutorInjected:
                Interlocked.Increment(ref _ignoredExecutorInputCount);
                break;
            case InputActivitySource.PuddingSelfWindow:
                Interlocked.Increment(ref _ignoredSelfWindowInputCount);
                break;
            case InputActivitySource.UnrelatedWindow:
                Interlocked.Increment(ref _ignoredUnrelatedWindowInputCount);
                break;
            case InputActivitySource.TargetWindow:
                await InterruptWithAckAsync(InterruptReason.UserTakeoverInput, ct);
                break;
        }

        EmitEvent(new RealtimeSessionEvent(
            RealtimeSessionEventKind.TakeoverEvaluated,
            CurrentIntentVersion,
            _phase,
            _clock.Elapsed,
            evaluation.ShouldPause
                ? "检测到目标窗口内用户主动输入，已立即关闭派发并暂停自动操作。"
                : $"已忽略非目标窗接管输入（{evaluation.Source}：{evaluation.Reason}）。",
            Takeover: evaluation));

        return evaluation;
    }

    /// <summary>
    /// Atomically closes dispatch for the old intent version, increments intentVersion,
    /// cancels any in-flight model/planning work, and records stop-to-close latency (§5).
    /// Does NOT wait for the model to return.
    /// </summary>
    public async Task<int> InterruptAsync(InterruptReason reason, CancellationToken ct = default)
    {
        var ack = await InterruptWithAckAsync(reason, ct);
        return ack.NewIntentVersion;
    }

    /// <summary>
    /// Serialized stop/interrupt entry shared with <see cref="TryCommitAndExecuteAsync"/> (§5):
    /// returns an explicit <see cref="StopAckResult"/> stating whether an action was already committed in flight
    /// and never claiming an already-submitted input was undone.
    /// </summary>
    public async Task<StopAckResult> InterruptWithAckAsync(InterruptReason reason, CancellationToken ct = default)
    {
        var receivedAt = _clock.Elapsed;
        CancellationTokenSource? toCancel;
        int newVersion;
        bool hadInFlightCommitted;
        string[] committedIds;
        string[] pendingIds;
        RealtimeSessionPhase resultingPhase;
        TimeSpan closeLatency;

        await _serialGate.WaitAsync(ct);
        try
        {
            _lastStopReceivedAt = receivedAt;
            _dispatchClosed = true;
            _lastInterruptReason = reason;
            _intentVersion++;
            newVersion = _intentVersion;
            _lastDispatchClosedAt = _clock.Elapsed;
            closeLatency = _lastDispatchClosedAt.Value - receivedAt;
            hadInFlightCommitted = _isExecutingAction;

            var hardStop = reason is InterruptReason.PermissionRevoked
                or InterruptReason.PermissionExpired
                or InterruptReason.WindowReplaced
                or InterruptReason.ScreenLocked
                or InterruptReason.Disconnected
                or InterruptReason.ProcessRestarted;

            if (hardStop)
            {
                _isEnded = true;
                _phase = _isExecutingAction ? RealtimeSessionPhase.PendingVerification : RealtimeSessionPhase.Ended;
            }
            else
            {
                _phase = _isExecutingAction ? RealtimeSessionPhase.PendingVerification : RealtimeSessionPhase.Paused;
            }

            resultingPhase = _phase;
            committedIds = _committedOrder.Select(c => c.ActionId).ToArray();
            pendingIds = _pendingVerificationActionIds.ToArray();
            toCancel = _activeTurnCts;
        }
        finally
        {
            _serialGate.Release();
        }

        if (toCancel is not null)
        {
            try { await toCancel.CancelAsync(); }
            catch (ObjectDisposedException) { }
        }

        // Stop the standalone read-only sampler cleanly without delaying or dropping the stop acknowledgement.
        _readOnlySampler?.Stop(ReadOnlySamplerStopReason.SessionInterrupted, $"session_interrupted:{reason}");

        var message = hadInFlightCommitted
            ? "已停止后续派发，但存在已提交给系统的在途输入，可能仍然生效且未撤销，请核对当前窗口。"
            : reason == InterruptReason.GlobalHotkeyStop
                ? "全局快捷键停止已生效，旧意图版本派发已关闭，新增派发为 0。"
                : reason == InterruptReason.UserTakeoverInput
                    ? "目标窗口用户接管已生效，派发已关闭并暂停，点击继续后重新观察。"
                    : reason == InterruptReason.UserVoiceCorrection
                        ? "收到改口指令，旧意图版本已关闭并取消在途规划/未提交动作。"
                        : "已立即停止接收新动作并关闭旧意图版本派发。";

        var ack = new StopAckResult(
            reason,
            newVersion,
            DispatchClosed: true,
            HadInFlightCommittedAction: hadInFlightCommitted,
            CommittedActionIds: committedIds,
            PendingVerificationActionIds: pendingIds,
            StopToDispatchCloseLatency: closeLatency,
            Phase: resultingPhase,
            Message: message);

        EmitEvent(new RealtimeSessionEvent(
            RealtimeSessionEventKind.StopAcknowledged,
            newVersion,
            resultingPhase,
            _clock.Elapsed,
            message,
            StopAck: ack));

        return ack;
    }

    /// <summary>
    /// M3 atomic voice/text correction (§5 改口):
    /// atomically closes the old intent version at the dispatch gate, cancels old transcript/planner/uncommitted actions
    /// without waiting for the old model to return, and immediately starts executing the new corrected instruction.
    /// </summary>
    public async Task<RealtimeTurnOutcome> SupersedeWithCorrectionAsync(
        string newInstruction,
        GoalExpectation? explicitGoal = null,
        double speechSeconds = 0,
        CancellationToken ct = default)
    {
        var previousVersion = CurrentIntentVersion;
        _speech.Reset();
        var ack = await InterruptWithAckAsync(InterruptReason.UserVoiceCorrection, ct);

        EmitEvent(new RealtimeSessionEvent(
            RealtimeSessionEventKind.IntentSuperseded,
            ack.NewIntentVersion,
            _phase,
            _clock.Elapsed,
            $"意图版本 v{previousVersion} 已因改口原子关闭，切换至新指令。"));

        if (ack.HadInFlightCommittedAction || _pendingVerificationActionIds.Count > 0)
        {
            return new RealtimeTurnOutcome(
                RealtimeSessionPhase.PendingVerification,
                ack.NewIntentVersion,
                GoalAchieved: false,
                Failure: FailureClassification.EffectUncertain,
                Message: "改口时存在已提交给系统的在途动作，已关闭旧派发并暂停，请先核对当前窗口后再继续。",
                UsedLocalRuleOnly: true,
                CommittedActions: [],
                PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
                SuggestedNextActions: ["查看当前窗口", "结束"],
                Usage: CreateZeroUsage(speechSeconds),
                Timeline: new RealtimeTurnTimeline(null, null, null, null, null, null, null, _lastStopReceivedAt, _lastDispatchClosedAt),
                CostSummary: GetSessionCostSummary(),
                LastTakeover: _lastTakeoverEvaluation);
        }

        return await ExecuteInstructionAsync(newInstruction, explicitGoal, speechSeconds: speechSeconds, ct: ct);
    }

    /// <summary>
    /// Applies a single speech or text stream event.
    /// - Incremental events update preview only (may optionally run read-only warmup observation if authorized).
    /// - Stop phrases interrupt immediately.
    /// - Returns the reducer state; side-effect execution only begins when Finalized via RunSpeechTurnAsync / ExecuteInstructionAsync.
    /// </summary>
    public async Task<SpeechUpdateResult> IngestSpeechEventAsync(
        SpeechStreamEvent evt,
        bool allowReadOnlyWarmup = false,
        CancellationToken ct = default)
    {
        var update = _speech.Apply(evt);
        EmitEvent(new RealtimeSessionEvent(
            RealtimeSessionEventKind.SpeechUpdated,
            CurrentIntentVersion,
            _phase,
            _clock.Elapsed,
            update.PreviewText,
            Speech: update));

        if (update.StopRequested)
        {
            await InterruptAsync(InterruptReason.UserStop, ct);
            return update;
        }

        if (!OfflineComboEnabled && evt.Kind == SpeechEventKind.TranscriptDelta && allowReadOnlyWarmup)
        {
            // Read-only warmup only if ReadControls is granted and session is not stopped.
            bool canWarmup;
            int version;
            await _serialGate.WaitAsync(ct);
            try
            {
                canWarmup = !_isEnded && !_dispatchClosed
                    && !_grant.IsExpired(_clock.UtcNow)
                    && _grant.HasRequired(RealtimeCapabilities.ReadControls);
                version = _intentVersion;
            }
            finally
            {
                _serialGate.Release();
            }

            if (canWarmup)
            {
                await _observer.ObserveAsync(
                    new WindowObservationRequest(_binding, Control: false, VisualOnly: false, IncludeImage: false, version, "speech_warmup"),
                    ct);
            }
        }

        return update;
    }

    /// <summary>
    /// Processes a full sequence of speech/text events and executes the instruction ONLY if finalized
    /// (Completed or TextSubmitted). Canceled or failed streams never execute side effects.
    /// </summary>
    public async Task<RealtimeTurnOutcome> RunSpeechTurnAsync(
        IAsyncEnumerable<SpeechStreamEvent> speechEvents,
        GoalExpectation? explicitGoal = null,
        bool allowReadOnlyWarmup = false,
        CancellationToken ct = default)
    {
        _speech.Reset();
        SpeechUpdateResult? lastUpdate = null;
        TimeSpan? inputSubmittedAt = null;

        await foreach (var evt in speechEvents.WithCancellation(ct))
        {
            lastUpdate = await IngestSpeechEventAsync(evt, allowReadOnlyWarmup, ct);
            if (lastUpdate.StopRequested)
            {
                return BuildInterruptedOutcome(
                    CurrentIntentVersion,
                    "用户已请求停止，已关闭旧版本派发。",
                    CreateZeroUsage(_speech.AccumulatedSpeechSeconds),
                    new RealtimeTurnTimeline(inputSubmittedAt, null, null, null, null, null, null, _lastStopReceivedAt, _lastDispatchClosedAt));
            }

            if (lastUpdate.State == SpeechTurnState.Finalized)
            {
                inputSubmittedAt = _clock.Elapsed;
                break;
            }

            if (lastUpdate.State == SpeechTurnState.Canceled)
            {
                return new RealtimeTurnOutcome(
                    RealtimeSessionPhase.WaitingForInstruction,
                    CurrentIntentVersion,
                    GoalAchieved: false,
                    Failure: FailureClassification.UserInterrupted,
                    Message: "已取消本次语音转写，未执行任何操作。",
                    UsedLocalRuleOnly: true,
                    CommittedActions: [],
                    PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
                    SuggestedNextActions: ["重新输入指令"],
                    Usage: CreateZeroUsage(_speech.AccumulatedSpeechSeconds),
                    Timeline: new RealtimeTurnTimeline(null, null, null, null, null, null, null, null, null));
            }

            if (lastUpdate.State == SpeechTurnState.FailedDraft)
            {
                return new RealtimeTurnOutcome(
                    RealtimeSessionPhase.Paused,
                    CurrentIntentVersion,
                    GoalAchieved: false,
                    Failure: FailureClassification.None,
                    Message: "语音识别失败，仅保留已确认文本作为草稿，未自动执行。",
                    UsedLocalRuleOnly: true,
                    CommittedActions: [],
                    PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
                    SuggestedNextActions: ["编辑草稿后手动提交", "重新录音"],
                    Usage: CreateZeroUsage(_speech.AccumulatedSpeechSeconds),
                    Timeline: new RealtimeTurnTimeline(null, null, null, null, null, null, null, null, null),
                    DraftText: lastUpdate.DraftText);
            }
        }

        if (lastUpdate is not { State: SpeechTurnState.Finalized, FinalizedText: { Length: > 0 } finalizedText })
        {
            return new RealtimeTurnOutcome(
                RealtimeSessionPhase.WaitingForInstruction,
                CurrentIntentVersion,
                GoalAchieved: false,
                Failure: FailureClassification.None,
                Message: "转写未定稿（单句 IsFinal 不触发执行），等待整句完成。",
                UsedLocalRuleOnly: true,
                CommittedActions: [],
                PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
                SuggestedNextActions: ["继续说话或提交文字"],
                Usage: CreateZeroUsage(_speech.AccumulatedSpeechSeconds),
                Timeline: new RealtimeTurnTimeline(null, null, null, null, null, null, null, null, null));
        }

        return await ExecuteInstructionAsync(finalizedText, explicitGoal, inputSubmittedAt, _speech.AccumulatedSpeechSeconds, ct);
    }

    /// <summary>
    /// Executes one finalized instruction (from completed speech or text submission) through:
    /// observe -> local match or planner stream -> validate -> optional approval -> serialized commit -> re-observe verify.
    /// </summary>
    public async Task<RealtimeTurnOutcome> ExecuteInstructionAsync(
        string instruction,
        GoalExpectation? explicitGoal = null,
        TimeSpan? inputSubmittedAt = null,
        double speechSeconds = 0,
        CancellationToken ct = default)
    {
        var submittedAt = inputSubmittedAt ?? _clock.Elapsed;
        var finalizedAt = _clock.Elapsed;

        if (SpeechTranscriptReducer.ContainsStopPhrase(instruction))
        {
            var version = await InterruptAsync(InterruptReason.UserStop, ct);
            return BuildInterruptedOutcome(
                version,
                "收到停止指令，已关闭派发。",
                CreateZeroUsage(speechSeconds),
                new RealtimeTurnTimeline(submittedAt, finalizedAt, null, null, null, null, null, _lastStopReceivedAt, _lastDispatchClosedAt));
        }

        int turnVersion;
        CancellationTokenSource? previousTurnCts = null;
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        await _serialGate.WaitAsync(ct);
        try
        {
            if (_isEnded)
            {
                return new RealtimeTurnOutcome(
                    RealtimeSessionPhase.Ended,
                    _intentVersion,
                    GoalAchieved: false,
                    Failure: FailureClassification.AuthorizationDenied,
                    Message: "会话已结束（权限失效、窗口替换或进程重启），请重新选择窗口并授权。",
                    UsedLocalRuleOnly: true,
                    CommittedActions: [],
                    PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
                    SuggestedNextActions: ["重新选择窗口", "结束"],
                    Usage: CreateZeroUsage(speechSeconds),
                    Timeline: new RealtimeTurnTimeline(submittedAt, finalizedAt, null, null, null, null, null, _lastStopReceivedAt, _lastDispatchClosedAt),
                    CostSummary: GetSessionCostSummary(),
                    LastTakeover: _lastTakeoverEvaluation);
            }

            if (_grant.IsExpired(_clock.UtcNow))
            {
                if (OfflineComboEnabled)
                    StopReadOnlySampler(ReadOnlySamplerStopReason.GrantExpired);
                _dispatchClosed = true;
                _isEnded = true;
                _phase = RealtimeSessionPhase.Ended;
                return new RealtimeTurnOutcome(
                    RealtimeSessionPhase.Ended,
                    _intentVersion,
                    GoalAchieved: false,
                    Failure: FailureClassification.AuthorizationDenied,
                    Message: "窗口授权已过期（超过 3 分钟），已停止操作。",
                    UsedLocalRuleOnly: true,
                    CommittedActions: [],
                    PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
                    SuggestedNextActions: ["重新授权窗口", "结束"],
                    Usage: CreateZeroUsage(speechSeconds),
                    Timeline: new RealtimeTurnTimeline(submittedAt, finalizedAt, null, null, null, null, null, _lastStopReceivedAt, _lastDispatchClosedAt),
                    CostSummary: GetSessionCostSummary(),
                    LastTakeover: _lastTakeoverEvaluation);
            }

            // New finalized instruction atomically supersedes any in-flight older turn without waiting for it to finish.
            previousTurnCts = _activeTurnCts;
            _intentVersion++;
            turnVersion = _intentVersion;
            _dispatchClosed = false;
            _lastInterruptReason = null;
            _activeTurnCts = turnCts;
            _phase = RealtimeSessionPhase.Observing;
            if (speechSeconds > 0)
                _sessionSpeechSeconds += speechSeconds;
        }
        finally
        {
            _serialGate.Release();
        }

        if (previousTurnCts is not null)
        {
            try { await previousTurnCts.CancelAsync(); }
            catch (ObjectDisposedException) { }
        }

        var turnStartElapsed = _clock.Elapsed;
        var modelRequests = 0;
        var localModelRequests = 0;
        var localModelDuration = TimeSpan.Zero;
        var keepLocalOnRefresh = false;
        var outboundImages = 0;
        long outboundImageBytes = 0;
        var inputTokens = 0;
        var outputTokens = 0;
        var humanWait = TimeSpan.Zero;
        var usedLocalRuleOnly = true;
        var rejectedLate = 0;
        var rejectedInvalid = 0;
        var turnCommitted = new List<CommittedActionRecord>();

        TimeSpan? observationCompletedAt = null;
        TimeSpan? firstValidProposalAt = null;
        TimeSpan? actionDispatchedAt = null;
        TimeSpan? applicationChangedAt = null;
        TimeSpan? verificationCompletedAt = null;

        string? lastActionSummary = null;
        var preferVisual = false;

        try
        {
            for (var step = 0; step < _budget.MaxStepsPerInstruction; step++)
            {
                var autoElapsed = (_clock.Elapsed - turnStartElapsed) - humanWait;
                if (autoElapsed > _budget.EffectiveAutoProcessingLimit)
                {
                    return PauseWithOutcome(
                        RealtimeSessionPhase.Paused,
                        turnVersion,
                        false,
                        FailureClassification.BudgetExceeded,
                        "已达到单指令自动处理时长上限（60 秒），已停止新请求和新动作。",
                        ["查看已完成部分", "结束"]);
                }

                if (IsTurnSupersededOrClosed(turnVersion) || turnCts.IsCancellationRequested)
                {
                    return BuildInterruptedOutcome(
                        turnVersion,
                        "操作已被新的纠正、接管或停止信号取消。",
                        BuildUsage(),
                        BuildTimeline());
                }

                // Step 1: Acquire observation (control=true by default unless only ReadControls is granted)
                _phase = RealtimeSessionPhase.Observing;
                var wantControl = _grant.HasRequired(RealtimeCapabilities.ControlWindow);
                var wantVisual = preferVisual;

                if (wantVisual && !_grant.HasRequired(RealtimeCapabilities.CaptureWindowImage | RealtimeCapabilities.SendImageToCloud))
                {
                    return PauseWithOutcome(
                        RealtimeSessionPhase.Paused,
                        turnVersion,
                        false,
                        FailureClassification.AuthorizationDenied,
                        "控件不足需要看图，但未获准获取窗口图像或发送图像到云端，已暂停请用户选择。",
                        ["仅使用控件重试", "授权窗口图像", "结束"]);
                }

                if (wantVisual && outboundImages >= _budget.MaxOutboundImages)
                {
                    return PauseWithOutcome(
                        RealtimeSessionPhase.Paused,
                        turnVersion,
                        false,
                        FailureClassification.BudgetExceeded,
                        "已达到外发图片数量上限，已停止新请求。",
                        ["查看已完成部分", "结束"]);
                }

                // Observe covers prior changes. A report during or after this read invalidates
                // the proposal, even if another frame has since replaced the candidate.
                var observedRevision = OfflineComboEnabled ? ReadOnlySamplerChangeReportCount : 0;
                var obsResult = await ObserveCheckedAsync(wantControl, wantVisual, turnVersion, step == 0 ? "turn_initial" : "turn_reobserve", turnCts.Token);
                if (!obsResult.IsSuccess || obsResult.Snapshot is not { } snapshot)
                {
                    return HandleObservationFailure(obsResult, turnVersion, BuildUsage(), BuildTimeline(), turnCommitted, rejectedLate, rejectedInvalid);
                }

                observationCompletedAt ??= _clock.Elapsed;

                // Check window identity substitution on every observation.
                if (!WindowIdentity.SameWindow(_binding.Window, snapshot.Window))
                {
                    await InterruptAsync(InterruptReason.WindowReplaced, CancellationToken.None);
                    return new RealtimeTurnOutcome(
                        RealtimeSessionPhase.Ended,
                        CurrentIntentVersion,
                        GoalAchieved: false,
                        Failure: FailureClassification.WindowRejected,
                        Message: "目标窗口身份已被替换，已立即停止采集与控制。",
                        UsedLocalRuleOnly: usedLocalRuleOnly,
                        CommittedActions: turnCommitted,
                        PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
                        SuggestedNextActions: ["重新选择窗口", "结束"],
                        Usage: BuildUsage(),
                        Timeline: BuildTimeline(),
                        RejectedLateProposals: rejectedLate,
                        RejectedInvalidProposals: rejectedInvalid);
                }

                // Step 2: Select action (local rule first, then model planner if allowed)
                _phase = RealtimeSessionPhase.Planning;
                ActionProposal? chosenProposal = null;

                if (!wantVisual)
                {
                    var localActionId = NextActionId();
                    var localMatch = LocalIntentMatcher.TryMatch(instruction, snapshot, turnVersion, localActionId);

                    // Only try the advisory model after a rule miss. Its output must still
                    // pass the regular rule, approval, serial commit and read-back paths.
                    if (_localIntentModel is not null && localMatch.Kind == LocalMatchKind.NoLocalMatch
                        && turnCommitted.Count == 0
                        && LocalIntentRouting.CandidateText(instruction, snapshot, explicitGoal) is { } text)
                    {
                        var grant = _grant;
                        if (!snapshot.IsControl || !grant.HasRequired(RealtimeCapabilities.LocalControlOnly)
                            || grant.IsExpired(_clock.UtcNow))
                            return PauseWithOutcome(RealtimeSessionPhase.Paused, turnVersion, false,
                                FailureClassification.AuthorizationDenied, "请先授权读取和操作当前窗口。", ["重新授权窗口", "结束"]);
                        if (snapshot.IsExpired(_clock.UtcNow))
                            continue;
                        if (modelRequests >= _budget.MaxModelRequests || BuildCostSummary().LimitReached)
                            return PauseWithOutcome(RealtimeSessionPhase.Paused, turnVersion, false,
                                FailureClassification.BudgetExceeded, "已达到预算上限，停止本地意图判断。", ["结束"]);

                        turnCts.Token.ThrowIfCancellationRequested();
                        usedLocalRuleOnly = false;
                        modelRequests++;
                        localModelRequests++;
                        Interlocked.Increment(ref _sessionModelRequests);
                        Interlocked.Increment(ref _sessionLocalModelRequests);
                        var start = _clock.Elapsed;
                        LocalIntentPrediction? hint;
                        try
                        {
                            hint = await _localIntentModel.PredictAsync(text, turnCts.Token).WaitAsync(turnCts.Token);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            // A failed model is not permission to send the instruction elsewhere.
                            hint = null;
                        }
                        localModelDuration += _clock.Elapsed - start;
                        if (IsTurnSupersededOrClosed(turnVersion) || turnCts.IsCancellationRequested)
                            return BuildInterruptedOutcome(turnVersion, "本地意图判断已取消。", BuildUsage(), BuildTimeline());
                        if (grant != _grant || grant.IsExpired(_clock.UtcNow))
                            return PauseWithOutcome(RealtimeSessionPhase.Paused, turnVersion, false,
                                FailureClassification.AuthorizationDenied, "窗口授权已变化，请重新确认。", ["重新授权窗口", "结束"]);
                        if (BuildUsage().AutoProcessingDuration > _budget.EffectiveAutoProcessingLimit)
                            return PauseWithOutcome(RealtimeSessionPhase.Paused, turnVersion, false,
                                FailureClassification.BudgetExceeded, "已达到自动处理时长上限。", ["结束"]);
                        if (hint is not { Score: >= 0 and <= 1 })
                            return PauseWithOutcome(RealtimeSessionPhase.Paused, turnVersion, false,
                                FailureClassification.ModelError, "本地判断失败，请重新观察。", ["重新观察", "结束"]);
                        if (snapshot.IsExpired(_clock.UtcNow))
                        {
                            keepLocalOnRefresh = true;
                            continue;
                        }

                        localMatch = LocalIntentRouting.Resolve(hint.Value, text, snapshot,
                            turnVersion, localActionId, explicitGoal);
                        if (localMatch.Proposal is { } proposal)
                        {
                            keepLocalOnRefresh = true;
                            if (!ProposalValidator.Validate(proposal, snapshot, grant, _clock.UtcNow).IsValid)
                                return PauseWithOutcome(RealtimeSessionPhase.Paused, turnVersion, false,
                                    FailureClassification.WindowRejected, "目标控件不允许此操作。", ["查看当前窗口", "结束"]);
                        }
                    }

                    switch (localMatch.Kind)
                    {
                        case LocalMatchKind.Matched:
                            chosenProposal = explicitGoal is not null
                                ? localMatch.Proposal! with { Expected = explicitGoal }
                                : localMatch.Proposal!;
                            break;

                        case LocalMatchKind.AlreadyAtBoundary:
                            verificationCompletedAt = _clock.Elapsed;
                            _phase = RealtimeSessionPhase.Completed;
                            return new RealtimeTurnOutcome(
                                RealtimeSessionPhase.Completed,
                                turnVersion,
                                GoalAchieved: true,
                                Failure: FailureClassification.None,
                                Message: localMatch.Reason == "already_at_bottom"
                                    ? "列表已到底部，无需继续滚动。"
                                    : localMatch.Reason == "already_at_top"
                                        ? "列表已到顶部，无需继续滚动。"
                                        : "目标控件已处于预期状态。",
                                UsedLocalRuleOnly: usedLocalRuleOnly,
                                CommittedActions: turnCommitted,
                                PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
                                SuggestedNextActions: [],
                                Usage: BuildUsage(),
                                Timeline: BuildTimeline(),
                                RejectedLateProposals: rejectedLate,
                                RejectedInvalidProposals: rejectedInvalid);

                        case LocalMatchKind.Ambiguous:
                            return PauseWithOutcome(
                                RealtimeSessionPhase.Paused,
                                turnVersion,
                                false,
                                FailureClassification.AmbiguousTarget,
                                "存在多个候选目标区域或控件，请用户明确选择。",
                                ["选择目标区域", "结束"]);

                        case LocalMatchKind.HighRiskBlocked:
                            return PauseWithOutcome(
                                RealtimeSessionPhase.Paused,
                                turnVersion,
                                false,
                                FailureClassification.AuthorizationDenied,
                                "该操作属于高风险动作（发送/提交/付款/删除/密码），首版留给用户手动完成。",
                                ["用户自行操作", "结束"]);

                        case LocalMatchKind.NeedMoreContext:
                        case LocalMatchKind.NoLocalMatch:
                            // Fall through to model planner (or switch to visual_only if controls are insufficient and allowed)
                            break;
                    }
                }

                if (chosenProposal is null)
                {
                    if (OfflineComboEnabled)
                        return PauseWithOutcome(RealtimeSessionPhase.Paused, turnVersion, false,
                            FailureClassification.AuthorizationDenied, "离线模式无法用当前控件完成此指令，已暂停。",
                            ["改用简单控件指令", "手动操作", "结束"]);

                    if (keepLocalOnRefresh)
                        return PauseWithOutcome(RealtimeSessionPhase.Paused, turnVersion, false,
                            FailureClassification.WindowRejected, "重新观察后无法确认原目标，请重新选择。", ["选择目标区域", "结束"]);

                    // If controls are missing/incomplete and explicit goal requests visual locating, switch to visual_only snapshot first.
                    if (!wantVisual && (explicitGoal?.Kind == IntentGoalKind.VisualLocateAndAct
                                        || (snapshot.IsIncomplete && !snapshot.Controls.Any())))
                    {
                        if (!_grant.HasRequired(RealtimeCapabilities.CaptureWindowImage | RealtimeCapabilities.SendImageToCloud))
                        {
                            return PauseWithOutcome(
                                RealtimeSessionPhase.Paused,
                                turnVersion,
                                false,
                                FailureClassification.AuthorizationDenied,
                                "控件不足且未获准发送窗口截图到云端，已暂停请用户选择。",
                                ["授权查看窗口图像", "手动操作", "结束"]);
                        }

                        preferVisual = true;
                        continue;
                    }

                    // Model planning path requires cloud text grant (and image grant if sending visual snapshot).
                    var requiredCloud = RealtimeCapabilities.SendTextToCloud
                                        | (snapshot.Visual is not null ? RealtimeCapabilities.SendImageToCloud : RealtimeCapabilities.None);
                    if (!_grant.HasRequired(requiredCloud))
                    {
                        return PauseWithOutcome(
                            RealtimeSessionPhase.Paused,
                            turnVersion,
                            false,
                            FailureClassification.AuthorizationDenied,
                            "当前指令需要云端规划或图像理解，但未获准相应的数据外发权限，已暂停请用户选择。",
                            ["授权云端规划", "改为简单本地指令", "结束"]);
                    }

                    if (modelRequests >= _budget.MaxModelRequests)
                    {
                        var capCost = BuildCostSummary();
                        EmitCostUpdated(turnVersion, capCost);
                        return PauseWithOutcome(
                            RealtimeSessionPhase.Paused,
                            turnVersion,
                            false,
                            FailureClassification.BudgetExceeded,
                            FormatBudgetExceededMessage("已达到单指令模型调用次数上限，已停止新请求。", turnCommitted),
                            ["查看已完成部分", "结束"]);
                    }

                    var preCallCost = BuildCostSummary();
                    if (_budget.MaxEstimatedCost.HasValue && preCallCost.TotalEstimatedCost >= _budget.MaxEstimatedCost.Value)
                    {
                        EmitCostUpdated(turnVersion, preCallCost);
                        return PauseWithOutcome(
                            RealtimeSessionPhase.Paused,
                            turnVersion,
                            false,
                            FailureClassification.BudgetExceeded,
                            FormatBudgetExceededMessage(
                                $"已达到估算费用上限（{preCallCost.TotalEstimatedCost:F4}/{_budget.MaxEstimatedCost.Value:F4} {preCallCost.Currency}），已停止新请求。",
                                turnCommitted),
                            ["查看已完成部分", "结束"]);
                    }

                    if (snapshot.Visual is { } frame)
                    {
                        if (frame.IsSensitiveBlocked)
                        {
                            return PauseWithOutcome(
                                RealtimeSessionPhase.Paused,
                                turnVersion,
                                false,
                                FailureClassification.AuthorizationDenied,
                                "检测到敏感区域无法确认脱敏安全，已禁止本次图像外发。",
                                ["改用本地控件", "结束"]);
                        }

                        if (outboundImages + frame.TotalOutboundImages > _budget.MaxOutboundImages)
                        {
                            var imgCapCost = BuildCostSummary();
                            EmitCostUpdated(turnVersion, imgCapCost);
                            return PauseWithOutcome(
                                RealtimeSessionPhase.Paused,
                                turnVersion,
                                false,
                                FailureClassification.BudgetExceeded,
                                FormatBudgetExceededMessage($"即将超出单指令外发图片数量上限（{_budget.MaxOutboundImages} 张），已停止外发。", turnCommitted),
                                ["查看已完成部分", "结束"]);
                        }

                        outboundImages += frame.TotalOutboundImages;
                        outboundImageBytes += frame.TotalOutboundBytes;
                        Interlocked.Add(ref _sessionOutboundImages, frame.TotalOutboundImages);
                        Interlocked.Add(ref _sessionOutboundImageBytes, frame.TotalOutboundBytes);
                    }

                    usedLocalRuleOnly = false;
                    modelRequests++;
                    Interlocked.Increment(ref _sessionModelRequests);

                    var planResult = await CollectSingleValidatedProposalAsync(
                        new PlannerRequest(turnVersion, instruction, snapshot, snapshot.Visual is not null, lastActionSummary, explicitGoal),
                        snapshot,
                        turnVersion,
                        turnCts.Token);

                    rejectedLate += planResult.RejectedLateCount;
                    rejectedInvalid += planResult.RejectedInvalidCount;
                    if (planResult.InputTokens > 0)
                    {
                        inputTokens += planResult.InputTokens;
                        Interlocked.Add(ref _sessionInputTokens, planResult.InputTokens);
                    }
                    if (planResult.OutputTokens > 0)
                    {
                        outputTokens += planResult.OutputTokens;
                        Interlocked.Add(ref _sessionOutputTokens, planResult.OutputTokens);
                    }

                    var postPlanCost = BuildCostSummary();
                    EmitCostUpdated(turnVersion, postPlanCost);

                    if (_budget.MaxEstimatedCost.HasValue && postPlanCost.TotalEstimatedCost > _budget.MaxEstimatedCost.Value)
                    {
                        return PauseWithOutcome(
                            RealtimeSessionPhase.Paused,
                            turnVersion,
                            false,
                            FailureClassification.BudgetExceeded,
                            FormatBudgetExceededMessage(
                                $"本轮估算费用已超出上限（{postPlanCost.TotalEstimatedCost:F4}/{_budget.MaxEstimatedCost.Value:F4} {postPlanCost.Currency}），已停止后续动作与新请求。",
                                turnCommitted),
                            ["查看已完成部分", "结束"]);
                    }

                    if (IsTurnSupersededOrClosed(turnVersion) || turnCts.IsCancellationRequested)
                    {
                        return BuildInterruptedOutcome(turnVersion, "规划期间收到中断信号，已取消旧版本计划。", BuildUsage(), BuildTimeline());
                    }

                    if (planResult.NeedVisualFallback)
                    {
                        if (!_grant.HasRequired(RealtimeCapabilities.CaptureWindowImage | RealtimeCapabilities.SendImageToCloud))
                        {
                            return PauseWithOutcome(
                                RealtimeSessionPhase.Paused,
                                turnVersion,
                                false,
                                FailureClassification.AuthorizationDenied,
                                "模型判断需要窗口图像定位，但未获准图像外发，已暂停请用户选择。",
                                ["授权窗口图像", "结束"]);
                        }

                        preferVisual = true;
                        continue;
                    }

                    if (planResult.SnapshotExpiredDuringPlan)
                    {
                        // §5: If planner inference took too long and the control snapshot expired,
                        // discard the stale proposal and re-observe cleanly without dispatching.
                        continue;
                    }

                    if (planResult.Proposal is null)
                    {
                        return PauseWithOutcome(
                            RealtimeSessionPhase.Paused,
                            turnVersion,
                            false,
                            planResult.Failure == FailureClassification.None ? FailureClassification.ModelError : planResult.Failure,
                            planResult.Message ?? "未能获得有效的单个完整动作提议，已暂停。",
                            ["重试规划", "结束"]);
                    }

                    chosenProposal = planResult.Proposal;
                    if (explicitGoal is not null && chosenProposal.Expected is null)
                        chosenProposal = chosenProposal with { Expected = explicitGoal };
                }

                firstValidProposalAt ??= _clock.Elapsed;

                // Read-only locate/highlight action finishes cleanly without side effects.
                if (chosenProposal.IsReadOnlyAction)
                {
                    verificationCompletedAt = _clock.Elapsed;
                    _phase = RealtimeSessionPhase.Completed;
                    return new RealtimeTurnOutcome(
                        RealtimeSessionPhase.Completed,
                        turnVersion,
                        GoalAchieved: true,
                        Failure: FailureClassification.None,
                        Message: $"已定位目标控件（{chosenProposal.ElementRef}），按要求到此停止。",
                        UsedLocalRuleOnly: usedLocalRuleOnly,
                        CommittedActions: turnCommitted,
                        PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
                        SuggestedNextActions: [],
                        Usage: BuildUsage(),
                        Timeline: BuildTimeline(),
                        RejectedLateProposals: rejectedLate,
                        RejectedInvalidProposals: rejectedInvalid);
                }

                // M4 Checkpoint 1 (experimental, default OFF): before approval/commit, check latest candidate thumbnail.
                // Target-region or window-identity change cancels the stale proposal and re-fetches a fresh controllable snapshot (§5).
                if (TryCancelProposalIfTargetOrWindowChanged(snapshot, chosenProposal, observedRevision))
                {
                    lastActionSummary = $"change_detection_canceled:{_lastChangeDecision?.Outcome}";
                    continue;
                }

                // Step 3: Optional approval / preview gate (human waiting time tracked separately from auto processing budget)
                if (_approvalGate is not null)
                {
                    _phase = RealtimeSessionPhase.AwaitingConfirmation;
                    var waitStart = _clock.Elapsed;
                    ApprovalOutcome approval;
                    try
                    {
                        approval = await _approvalGate.ConfirmAsync(
                            new ApprovalRequest(turnVersion, chosenProposal.ActionId, instruction, chosenProposal, _previewMode),
                            turnCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        humanWait += _clock.Elapsed - waitStart;
                        return BuildInterruptedOutcome(turnVersion, "等待确认期间收到中断信号，旧提议已作废。", BuildUsage(), BuildTimeline());
                    }

                    humanWait += _clock.Elapsed - waitStart;

                    if (approval != ApprovalOutcome.Approved)
                    {
                        return PauseWithOutcome(
                            RealtimeSessionPhase.Paused,
                            turnVersion,
                            false,
                            approval == ApprovalOutcome.Rejected ? FailureClassification.AuthorizationDenied : FailureClassification.UserInterrupted,
                            approval == ApprovalOutcome.Rejected ? "用户拒绝执行该动作，已停止。" : "等待确认期间状态变更或取消，旧提议已作废。",
                            ["重新发起指令", "结束"]);
                    }

                    // Re-check state after human wait: grant and snapshot STILL expire on real/virtual clock (§5).
                    if (IsTurnSupersededOrClosed(turnVersion))
                    {
                        return BuildInterruptedOutcome(turnVersion, "确认期间意图版本已变化，旧提议作废。", BuildUsage(), BuildTimeline());
                    }

                    if (_grant.IsExpired(_clock.UtcNow))
                    {
                        await InterruptAsync(InterruptReason.PermissionExpired, CancellationToken.None);
                        return PauseWithOutcome(
                            RealtimeSessionPhase.Ended,
                            CurrentIntentVersion,
                            false,
                            FailureClassification.AuthorizationDenied,
                            "等待确认期间授权已过期，旧提议作废。",
                            ["重新授权窗口", "结束"]);
                    }

                    if (snapshot.IsExpired(_clock.UtcNow))
                    {
                        // Snapshot expired while waiting for approval -> discard old proposal and re-observe.
                        continue;
                    }

                    // M4 Checkpoint 2 (experimental, default OFF): re-check latest candidate thumbnail after approval wait.
                    if (TryCancelProposalIfTargetOrWindowChanged(snapshot, chosenProposal, observedRevision))
                    {
                        lastActionSummary = $"change_detection_canceled_after_approval:{_lastChangeDecision?.Outcome}";
                        continue;
                    }
                }

                // Step 4: Serialized commit gate ("at-most-once write" + stop/commit race resolution)
                var commit = await TryCommitAndExecuteAsync(snapshot, chosenProposal, turnVersion, turnCts.Token, observedRevision);

                if (commit.SnapshotExpiredBeforeCommit)
                {
                    // Snapshot expired right before commit (e.g., slow planner or concurrent invalidation):
                    // discard old action and re-observe cleanly.
                    continue;
                }

                if (commit.RejectedDueToInterruptOrVersion)
                {
                    rejectedLate++;
                    return BuildInterruptedOutcome(turnVersion, "提交闸门拦截了过期或已取消版本的动作（新增派发 = 0）。", BuildUsage(), BuildTimeline());
                }

                if (commit.RejectedReason is not null)
                {
                    return PauseWithOutcome(
                        RealtimeSessionPhase.Paused,
                        turnVersion,
                        false,
                        commit.Failure,
                        commit.RejectedReason,
                        ["查看当前窗口", "结束"]);
                }

                actionDispatchedAt ??= commit.DispatchedAt;
                var record = commit.Record!;
                if (!commit.WasIdempotentReplay)
                    turnCommitted.Add(record);

                // Step 5: Handle execution receipt according to §5 table
                switch (record.Receipt.Completion)
                {
                    case ActionExecutionCompletion.Failed:
                    case ActionExecutionCompletion.Unknown:
                    {
                        _phase = RealtimeSessionPhase.PendingVerification;
                        return new RealtimeTurnOutcome(
                            RealtimeSessionPhase.PendingVerification,
                            turnVersion,
                            GoalAchieved: false,
                            Failure: FailureClassification.EffectUncertain,
                            Message: record.Receipt.ReceiptLost
                                ? "动作已提交但回执丢失，效果待核对；已停止自动操作，禁止重放。"
                                : "动作结果未知或提交后中断，效果待核对；已停止自动操作，禁止重放。",
                            UsedLocalRuleOnly: usedLocalRuleOnly,
                            CommittedActions: turnCommitted,
                            PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
                            SuggestedNextActions: ["查看当前窗口", "结束"],
                            Usage: BuildUsage(),
                            Timeline: BuildTimeline(),
                            RejectedLateProposals: rejectedLate,
                            RejectedInvalidProposals: rejectedInvalid,
                            CostSummary: BuildCostSummary(),
                            LastTakeover: _lastTakeoverEvaluation);
                    }

                    case ActionExecutionCompletion.Blocked:
                    {
                        // §5: Only retry when confirmed no side effect and still authorized.
                        if (!record.Receipt.HasSideEffect && !_grant.IsExpired(_clock.UtcNow) && !IsTurnSupersededOrClosed(turnVersion))
                        {
                            lastActionSummary = $"blocked:{record.Receipt.ErrorCode}";
                            continue;
                        }

                        return PauseWithOutcome(
                            RealtimeSessionPhase.Paused,
                            turnVersion,
                            false,
                            FailureClassification.WindowRejected,
                            $"动作被窗口或权限拦截（{record.Receipt.ErrorCode ?? "blocked"}），已停止。",
                            ["查看当前窗口", "结束"]);
                    }

                    case ActionExecutionCompletion.Dispatched:
                    case ActionExecutionCompletion.Verified:
                    {
                        // §4.6 & §5: Always re-observe read-only to verify actual window state.
                        _phase = RealtimeSessionPhase.Verifying;
                        var reobs = await ObserveCheckedAsync(control: false, visualOnly: false, turnVersion, "post_action_verify", turnCts.Token);
                        if (!reobs.IsSuccess || reobs.Snapshot is not { } afterSnapshot)
                        {
                            return HandleObservationFailure(reobs, turnVersion, BuildUsage(), BuildTimeline(), turnCommitted, rejectedLate, rejectedInvalid);
                        }

                        var verdict = GoalVerificationOracle.Evaluate(
                            chosenProposal.Expected ?? explicitGoal,
                            snapshot,
                            afterSnapshot,
                            chosenProposal,
                            _writtenTexts);

                        if (verdict.Outcome == OracleOutcome.Achieved)
                        {
                            applicationChangedAt ??= _clock.Elapsed;
                            verificationCompletedAt = _clock.Elapsed;
                            _phase = RealtimeSessionPhase.Completed;
                            return new RealtimeTurnOutcome(
                                RealtimeSessionPhase.Completed,
                                turnVersion,
                                GoalAchieved: true,
                                Failure: FailureClassification.None,
                                Message: verdict.Evidence,
                                UsedLocalRuleOnly: usedLocalRuleOnly,
                                CommittedActions: turnCommitted,
                                PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
                                SuggestedNextActions: [],
                                Usage: BuildUsage(),
                                Timeline: BuildTimeline(),
                                RejectedLateProposals: rejectedLate,
                                RejectedInvalidProposals: rejectedInvalid,
                                CostSummary: BuildCostSummary(),
                                LastTakeover: _lastTakeoverEvaluation);
                        }

                        if (verdict.Outcome == OracleOutcome.BoundaryReached)
                        {
                            verificationCompletedAt = _clock.Elapsed;
                            _phase = RealtimeSessionPhase.Completed;
                            return new RealtimeTurnOutcome(
                                RealtimeSessionPhase.Completed,
                                turnVersion,
                                GoalAchieved: true,
                                Failure: FailureClassification.None,
                                Message: verdict.Evidence,
                                UsedLocalRuleOnly: usedLocalRuleOnly,
                                CommittedActions: turnCommitted,
                                PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
                                SuggestedNextActions: [],
                                Usage: BuildUsage(),
                                Timeline: BuildTimeline(),
                                RejectedLateProposals: rejectedLate,
                                RejectedInvalidProposals: rejectedInvalid,
                                CostSummary: BuildCostSummary(),
                                LastTakeover: _lastTakeoverEvaluation);
                        }

                        if (verdict.Outcome == OracleOutcome.NoVisibleChange)
                        {
                            // §5: Dispatched with no visible change -> notify user "还没看到变化", NEVER replay/re-click.
                            return PauseWithOutcome(
                                RealtimeSessionPhase.Paused,
                                turnVersion,
                                false,
                                FailureClassification.ApplicationUnresponsive,
                                $"还没看到变化（{verdict.Evidence}），已暂停，禁止自动补点或重放。",
                                ["查看当前窗口", "结束"]);
                        }

                        if (verdict.Outcome == OracleOutcome.Failed)
                        {
                            return PauseWithOutcome(
                                RealtimeSessionPhase.Paused,
                                turnVersion,
                                false,
                                verdict.Failure == FailureClassification.None ? FailureClassification.ModelError : verdict.Failure,
                                $"复核未通过：{verdict.Evidence}",
                                ["查看当前窗口", "结束"]);
                        }

                        // NotYetAchieved (e.g., expanded Settings, now need to locate Display) -> continue next step with new observation.
                        applicationChangedAt ??= _clock.Elapsed;
                        lastActionSummary = $"{record.Action}({record.ElementRef}) -> {verdict.Evidence}";
                        preferVisual = false;
                        break;
                    }
                }
            }

            return PauseWithOutcome(
                RealtimeSessionPhase.Paused,
                turnVersion,
                false,
                FailureClassification.BudgetExceeded,
                "已达到单指令最大执行步数上限，请核对当前状态。",
                ["查看当前窗口", "结束"]);
        }
        catch (OperationCanceledException) when (IsTurnSupersededOrClosed(turnVersion) || ct.IsCancellationRequested)
        {
            return BuildInterruptedOutcome(turnVersion, "操作已取消。", BuildUsage(), BuildTimeline());
        }
        finally
        {
            await _serialGate.WaitAsync(CancellationToken.None);
            try
            {
                if (ReferenceEquals(_activeTurnCts, turnCts))
                    _activeTurnCts = null;
            }
            finally
            {
                _serialGate.Release();
            }
        }

        BudgetUsage BuildUsage()
        {
            var raw = new BudgetUsage(
                modelRequests,
                outboundImages,
                outboundImageBytes,
                (_clock.Elapsed - turnStartElapsed) - humanWait,
                humanWait,
                speechSeconds,
                inputTokens,
                outputTokens) { LocalModelRequests = localModelRequests, LocalModelDuration = localModelDuration };
            var summary = CostEstimator.Evaluate(raw, _budget, _budget.PricingRates, turnCommitted);
            return raw with { EstimatedCost = summary.TotalEstimatedCost };
        }

        CostEstimateSummary BuildCostSummary() =>
            CostEstimator.Evaluate(BuildUsage(), _budget, _budget.PricingRates, turnCommitted);

        RealtimeTurnTimeline BuildTimeline() => new(
            submittedAt,
            finalizedAt,
            observationCompletedAt,
            firstValidProposalAt,
            actionDispatchedAt,
            applicationChangedAt,
            verificationCompletedAt,
            _lastStopReceivedAt,
            _lastDispatchClosedAt);

        RealtimeTurnOutcome PauseWithOutcome(
            RealtimeSessionPhase phase,
            int version,
            bool achieved,
            FailureClassification failure,
            string message,
            IReadOnlyList<string> nextActions)
        {
            _phase = phase;
            var usage = BuildUsage();
            var cost = CostEstimator.Evaluate(usage, _budget, _budget.PricingRates, turnCommitted);
            EmitEvent(new RealtimeSessionEvent(
                RealtimeSessionEventKind.TurnCompleted,
                version,
                phase,
                _clock.Elapsed,
                message,
                Cost: cost));
            return new RealtimeTurnOutcome(
                phase,
                version,
                achieved,
                failure,
                message,
                usedLocalRuleOnly,
                turnCommitted,
                _pendingVerificationActionIds.ToArray(),
                nextActions,
                usage,
                BuildTimeline(),
                RejectedLateProposals: rejectedLate,
                RejectedInvalidProposals: rejectedInvalid,
                CostSummary: cost,
                LastTakeover: _lastTakeoverEvaluation);
        }
    }

    /// <summary>
    /// Exposes serialized idempotent commit directly for unit-testing duplicate ActionId replays
    /// and stop-vs-commit races at the exact dispatch boundary.
    /// </summary>
    internal async Task<CommitResult> TryCommitAndExecuteAsync(
        WindowSnapshot snapshot,
        ActionProposal proposal,
        int expectedIntentVersion,
        CancellationToken ct,
        int observedRevision = 0)
    {
        IWindowWriteLease? writeLease = null;
        var committedId = proposal.ActionId;
        TimeSpan dispatchedAt;

        await _serialGate.WaitAsync(CancellationToken.None);
        try
        {
            // 1. Idempotent replay check: duplicate actionId ONLY reads the original result (§5).
            if (_committedByActionId.TryGetValue(committedId, out var existing))
            {
                return CommitResult.IdempotentReplay(existing);
            }

            // 2. Atomic check of stop/close state and intentVersion.
            if (_isEnded || _dispatchClosed || _intentVersion != expectedIntentVersion || proposal.IntentVersion != expectedIntentVersion)
            {
                return CommitResult.InterruptedOrStale();
            }

            // 3. Grant & snapshot freshness checks.
            var now = _clock.UtcNow;
            if (_grant.IsExpired(now))
            {
                if (OfflineComboEnabled)
                    StopReadOnlySampler(ReadOnlySamplerStopReason.GrantExpired);
                _dispatchClosed = true;
                _isEnded = true;
                _phase = RealtimeSessionPhase.Ended;
                return CommitResult.Rejected("窗口授权已过期，拒绝提交动作。", FailureClassification.AuthorizationDenied);
            }

            if (_consumedSnapshots.Contains(snapshot.SnapshotId) || snapshot.IsExpired(now))
            {
                return CommitResult.SnapshotExpired();
            }

            // 4. Re-validate proposal invariants against snapshot and grant.
            var validation = ProposalValidator.Validate(proposal, snapshot, _grant, now);
            if (!validation.IsValid)
            {
                return CommitResult.Rejected(validation.Message ?? validation.ErrorCode ?? "动作校验失败。", FailureClassification.ModelError);
            }

            // 5. Mutual exclusion on the target window handle (§3: normal Agent Loop and realtime session cannot write simultaneously).
            if (_writeLock is not null)
            {
                writeLease = await _writeLock.TryAcquireAsync(_binding.Window.Handle, _binding.RunId, CancellationToken.None);
                if (writeLease is null)
                {
                    return CommitResult.Rejected("目标窗口正在被另一执行路径写入，已拒绝并发写入。", FailureClassification.WindowRejected);
                }
            }

            // A read-only report can arrive while acquiring the write lease.
            if (OfflineComboEnabled)
            {
                if (ReadOnlySamplerState == ReadOnlySamplerState.StoppedOnError ||
                    !_grant.HasRequired(RealtimeCapabilities.LocalControlOnly) || _grant.IsExpired(_clock.UtcNow))
                {
                    writeLease?.Dispose();
                    return CommitResult.Rejected("本地观察已中断或窗口授权失效，拒绝提交。", FailureClassification.AuthorizationDenied);
                }
                if (snapshot.IsExpired(_clock.UtcNow) || OfflineObservationChanged(observedRevision))
                {
                    writeLease?.Dispose();
                    return CommitResult.SnapshotExpired();
                }
            }

            // 6. Commit point: mark snapshot consumed and action in-flight BEFORE invoking executor.
            //    From this line onward, a late stop signal may cancel waiting but MUST NOT mark the action "not executed".
            _consumedSnapshots.Add(snapshot.SnapshotId);
            _isExecutingAction = true;
            _phase = RealtimeSessionPhase.Executing;
            dispatchedAt = _clock.Elapsed;
        }
        finally
        {
            _serialGate.Release();
        }

        ActionExecutionReceipt receipt;
        try
        {
            receipt = await _executor.ExecuteAsync(_binding, snapshot, proposal, ct);
        }
        catch (OperationCanceledException)
        {
            // Commit happened BEFORE cancellation -> MUST record as Unknown / pending verification, never "not executed".
            receipt = new ActionExecutionReceipt(
                committedId,
                ActionExecutionCompletion.Unknown,
                ErrorCode: "canceled_after_submission",
                HasSideEffect: true,
                ObservedChange: false,
                Message: "提交后收到取消信号，效果待核对。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            receipt = new ActionExecutionReceipt(
                committedId,
                ActionExecutionCompletion.Unknown,
                ErrorCode: "executor_exception_after_submission",
                HasSideEffect: true,
                ObservedChange: false,
                Message: ex.Message,
                ReceiptLost: true);
        }
        finally
        {
            writeLease?.Dispose();
        }

        var record = new CommittedActionRecord(
            expectedIntentVersion,
            committedId,
            snapshot.SnapshotId,
            proposal.Action,
            proposal.ElementRef,
            proposal.Text,
            receipt);

        await _serialGate.WaitAsync(CancellationToken.None);
        try
        {
            _isExecutingAction = false;
            _committedByActionId[committedId] = record;
            _committedOrder.Add(record);

            if (proposal.IsWriteAction && proposal.Text is not null
                && receipt.Completion != ActionExecutionCompletion.Blocked)
            {
                _writtenTexts.Add(proposal.Text);
            }

            if (receipt.Completion is ActionExecutionCompletion.Failed or ActionExecutionCompletion.Unknown)
            {
                _pendingVerificationActionIds.Add(committedId);
                _dispatchClosed = true;
                _phase = RealtimeSessionPhase.PendingVerification;
            }
        }
        finally
        {
            _serialGate.Release();
        }

        return CommitResult.Committed(record, dispatchedAt);
    }

    private async Task<PlanCollectionResult> CollectSingleValidatedProposalAsync(
        PlannerRequest request,
        WindowSnapshot snapshot,
        int turnVersion,
        CancellationToken ct)
    {
        ActionProposal? accepted = null;
        var seenActionIds = new HashSet<string>(StringComparer.Ordinal);
        var rejectedLate = 0;
        var rejectedInvalid = 0;
        var writeProposalsSeen = 0;
        var totalInputTokens = 0;
        var totalOutputTokens = 0;
        string? errorMsg = null;

        try
        {
            await foreach (var evt in _planner.PlanAsync(request, ct))
            {
                if (evt.InputTokens > 0)
                    totalInputTokens += evt.InputTokens;
                if (evt.OutputTokens > 0)
                    totalOutputTokens += evt.OutputTokens;

                if (IsTurnSupersededOrClosed(turnVersion))
                {
                    if (evt.Kind == PlannerStreamEventKind.Proposal)
                        rejectedLate++;
                    break;
                }

                if (evt.IntentVersion.HasValue && evt.IntentVersion.Value != turnVersion)
                {
                    rejectedLate++;
                    continue;
                }

                switch (evt.Kind)
                {
                    case PlannerStreamEventKind.Progress:
                        continue;

                    case PlannerStreamEventKind.Error:
                        errorMsg = evt.ErrorMessage ?? evt.ErrorCode ?? "planner_error";
                        return new PlanCollectionResult(
                            null,
                            FailureClassification.ModelError,
                            errorMsg,
                            rejectedLate,
                            rejectedInvalid,
                            NeedVisualFallback: string.Equals(evt.ErrorCode, "need_visual", StringComparison.OrdinalIgnoreCase),
                            SnapshotExpiredDuringPlan: false);

                    case PlannerStreamEventKind.Proposal:
                    {
                        if (evt.Proposal is not { } raw)
                        {
                            rejectedInvalid++;
                            continue;
                        }

                        // Late proposal from an older intent version is strictly ignored.
                        if (raw.IntentVersion != turnVersion)
                        {
                            rejectedLate++;
                            continue;
                        }

                        // Reject incomplete tool calls, duplicate ActionId events, or multi-write in the same turn (§4.4).
                        if (!raw.IsComplete)
                        {
                            rejectedInvalid++;
                            continue;
                        }

                        if (!seenActionIds.Add(raw.ActionId))
                        {
                            rejectedInvalid++;
                            continue;
                        }

                        if (raw.IsWriteAction)
                        {
                            writeProposalsSeen++;
                            if (writeProposalsSeen > 1)
                            {
                                rejectedInvalid++;
                                return new PlanCollectionResult(
                                    null,
                                    FailureClassification.ModelError,
                                    "模型在同一轮内提议了多次写入（同轮多写禁止），已拦截。",
                                    rejectedLate,
                                    rejectedInvalid,
                                    false,
                                    false);
                            }
                        }

                        if (accepted is not null)
                        {
                            // §4.4: Only accept a single complete action proposal per planning round.
                            rejectedInvalid++;
                            continue;
                        }

                        // Check if control snapshot expired while planner was streaming (§5).
                        if (!raw.IsReadOnlyAction && snapshot.IsExpired(_clock.UtcNow))
                        {
                            return new PlanCollectionResult(
                                null,
                                FailureClassification.None,
                                "控制快照在模型推理期间失效，需重新取样。",
                                rejectedLate,
                                rejectedInvalid,
                                false,
                                SnapshotExpiredDuringPlan: true);
                        }

                        var validation = ProposalValidator.Validate(raw, snapshot, _grant, _clock.UtcNow);
                        if (!validation.IsValid)
                        {
                            rejectedInvalid++;
                            errorMsg = validation.Message ?? validation.ErrorCode;
                            continue;
                        }

                        accepted = raw;
                        break;
                    }

                    case PlannerStreamEventKind.Completed:
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (IsTurnSupersededOrClosed(turnVersion) || ct.IsCancellationRequested)
        {
            return new PlanCollectionResult(null, FailureClassification.UserInterrupted, "规划已取消。", rejectedLate, rejectedInvalid, false, false);
        }

        if (accepted is not null && !accepted.IsReadOnlyAction && snapshot.IsExpired(_clock.UtcNow))
        {
            return new PlanCollectionResult(null, FailureClassification.None, "控制快照已过期。", rejectedLate, rejectedInvalid, false, SnapshotExpiredDuringPlan: true);
        }

        return new PlanCollectionResult(
            accepted,
            accepted is null ? FailureClassification.ModelError : FailureClassification.None,
            accepted is null ? (errorMsg ?? "规划流未返回有效动作提议。") : null,
            rejectedLate,
            rejectedInvalid,
            false,
            false,
            totalInputTokens,
            totalOutputTokens);
    }

    private async Task<WindowObservationResult> ObserveCheckedAsync(
        bool control,
        bool visualOnly,
        int intentVersion,
        string reason,
        CancellationToken ct)
    {
        if (OfflineComboEnabled && (!_grant.HasRequired(RealtimeCapabilities.ReadControls) || _grant.IsExpired(_clock.UtcNow)))
        {
            await InterruptAsync(InterruptReason.PermissionRevoked, CancellationToken.None);
            return WindowObservationResult.Fail(WindowObservationErrorKind.PermissionDenied, "本地控件读取未获授权或授权已过期。");
        }

        var result = await _observer.ObserveAsync(
            new WindowObservationRequest(_binding, control, visualOnly, visualOnly, intentVersion, reason),
            ct);

        if (result.ErrorKind is WindowObservationErrorKind.PermissionDenied
            or WindowObservationErrorKind.PermissionExpired
            or WindowObservationErrorKind.WindowReplaced
            or WindowObservationErrorKind.ScreenLocked
            or WindowObservationErrorKind.Disconnected)
        {
            var interruptReason = result.ErrorKind switch
            {
                WindowObservationErrorKind.PermissionDenied => InterruptReason.PermissionRevoked,
                WindowObservationErrorKind.PermissionExpired => InterruptReason.PermissionExpired,
                WindowObservationErrorKind.WindowReplaced => InterruptReason.WindowReplaced,
                WindowObservationErrorKind.ScreenLocked => InterruptReason.ScreenLocked,
                _ => InterruptReason.Disconnected,
            };
            await InterruptAsync(interruptReason, CancellationToken.None);
        }

        return result;
    }

    private RealtimeTurnOutcome HandleObservationFailure(
        WindowObservationResult result,
        int turnVersion,
        BudgetUsage usage,
        RealtimeTurnTimeline timeline,
        IReadOnlyList<CommittedActionRecord> committed,
        int rejectedLate,
        int rejectedInvalid)
    {
        var isHardEnd = result.ErrorKind is WindowObservationErrorKind.PermissionDenied
            or WindowObservationErrorKind.PermissionExpired
            or WindowObservationErrorKind.WindowReplaced
            or WindowObservationErrorKind.ScreenLocked
            or WindowObservationErrorKind.Disconnected;

        var failure = result.ErrorKind switch
        {
            WindowObservationErrorKind.PermissionDenied or WindowObservationErrorKind.PermissionExpired or WindowObservationErrorKind.VisualNotAllowed or WindowObservationErrorKind.SensitiveRegionBlocked
                => FailureClassification.AuthorizationDenied,
            WindowObservationErrorKind.Timeout => FailureClassification.ApplicationUnresponsive,
            _ => FailureClassification.WindowRejected,
        };

        _phase = isHardEnd ? RealtimeSessionPhase.Ended : RealtimeSessionPhase.Paused;

        return new RealtimeTurnOutcome(
            _phase,
            turnVersion,
            GoalAchieved: false,
            Failure: failure,
            Message: result.ErrorMessage ?? $"窗口观察失败（{result.ErrorKind}），已停止本轮操作。",
            UsedLocalRuleOnly: usage.ModelRequests == 0,
            CommittedActions: committed,
            PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
            SuggestedNextActions: isHardEnd ? ["重新选择窗口", "结束"] : ["查看当前窗口", "结束"],
            Usage: usage,
            Timeline: timeline,
            RejectedLateProposals: rejectedLate,
            RejectedInvalidProposals: rejectedInvalid);
    }

    private RealtimeTurnOutcome BuildInterruptedOutcome(
        int turnVersion,
        string message,
        BudgetUsage usage,
        RealtimeTurnTimeline timeline)
    {
        var phase = _pendingVerificationActionIds.Count > 0
            ? RealtimeSessionPhase.PendingVerification
            : (_isEnded ? RealtimeSessionPhase.Ended : RealtimeSessionPhase.Paused);

        var cost = CostEstimator.Evaluate(usage, _budget, _budget.PricingRates, _committedOrder);
        return new RealtimeTurnOutcome(
            phase,
            turnVersion,
            GoalAchieved: false,
            Failure: FailureClassification.UserInterrupted,
            Message: message,
            UsedLocalRuleOnly: usage.ModelRequests == 0,
            CommittedActions: [],
            PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
            SuggestedNextActions: phase == RealtimeSessionPhase.PendingVerification
                ? ["查看当前窗口", "结束"]
                : ["点击继续后重新观察", "结束"],
            Usage: usage,
            Timeline: timeline,
            CostSummary: cost,
            LastTakeover: _lastTakeoverEvaluation);
    }

    private void EmitCostUpdated(int version, CostEstimateSummary cost) =>
        EmitEvent(new RealtimeSessionEvent(
            RealtimeSessionEventKind.CostUpdated,
            version,
            _phase,
            _clock.Elapsed,
            cost.LimitReached
                ? (cost.LimitReason ?? "费用或预算上限已触发。")
                : $"模型请求 {cost.ModelRequests}/{cost.MaxModelRequests}，外发图片 {cost.OutboundImages}/{cost.MaxOutboundImages}，估算费用 {cost.TotalEstimatedCost:F4} {cost.Currency}",
            Cost: cost));

    private void EmitEvent(RealtimeSessionEvent evt)
    {
        try { _onEvent?.Invoke(evt); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Event sink failures must never corrupt coordinator state.
        }
    }

    private static string FormatBudgetExceededMessage(string baseMessage, IReadOnlyList<CommittedActionRecord> completed)
    {
        if (completed.Count == 0)
            return baseMessage;

        var summary = string.Join("；", completed.Select(c => $"{c.Action}({c.ElementRef ?? "visual"})"));
        return $"{baseMessage} 已完成 {completed.Count} 步操作：{summary}。";
    }

    private void HandleReadOnlySamplerChangeReported(ReadOnlySampleChangeReport report)
    {
        lock (_samplerSignalGate)
        {
            _pendingSamplerChangeReport = report;
        }

        _lastChangeDecision = report.Decision;
        EmitEvent(new RealtimeSessionEvent(
            RealtimeSessionEventKind.ReadOnlySamplerChangeReported,
            CurrentIntentVersion,
            _phase,
            _clock.Elapsed,
            $"只读采样器报告窗口变化（{report.Decision.Outcome}，变化比例 {report.Decision.GlobalChangedRatio:P1}），未签发控制凭据、未刷新授权。",
            ChangeDetection: report.Decision,
            SamplerChangeReport: report));
    }

    private void HandleReadOnlySamplerStopped(ReadOnlySamplerStopReason reason, string message)
    {
        if (reason == ReadOnlySamplerStopReason.CrossWindowDetected)
        {
            lock (_samplerSignalGate)
            {
                _pendingSamplerCrossWindow = true;
            }
        }

        EmitEvent(new RealtimeSessionEvent(
            RealtimeSessionEventKind.ReadOnlySamplerStopped,
            CurrentIntentVersion,
            _phase,
            _clock.Elapsed,
            OfflineComboEnabled ? $"离线采样已停止（{reason}）。" : $"只读采样器已停止（{reason}：{message}）。"));
    }

    private bool OfflineObservationChanged(int observedRevision)
    {
        // Local UIA proposals have no pixel bounds. Conservatively invalidate on any
        // significant change, without treating pixels as proof of action success.
        if (observedRevision == ReadOnlySamplerChangeReportCount)
            return false;

        Interlocked.Increment(ref _changeTriggeredProposalCancels);
        return true;
    }

    private bool TryCancelProposalIfTargetOrWindowChanged(WindowSnapshot snapshot, ActionProposal proposal, int observedRevision)
    {
        if (OfflineComboEnabled)
            return OfflineObservationChanged(observedRevision);

        if (_changeDetectionOptions.Enabled && _latestFrameSlot.HasPendingFrame)
        {
            var peek = _latestFrameSlot.PeekLatest();
            if (peek is not null)
            {
                var targetRegion = ResolveTargetRegion(snapshot, proposal, peek.Width, peek.Height);
                var decision = EvaluateLatestCandidateFrame(targetRegion);
                if (decision is { ShouldCancelPendingProposal: true })
                {
                    Interlocked.Increment(ref _changeTriggeredProposalCancels);
                    return true;
                }
            }
        }

        if (_readOnlySamplerOptions.Enabled && _readOnlySampler is not null)
        {
            ReadOnlySampleChangeReport? pendingReport;
            bool crossWindow;
            lock (_samplerSignalGate)
            {
                crossWindow = _pendingSamplerCrossWindow;
                _pendingSamplerCrossWindow = false;
                pendingReport = _pendingSamplerChangeReport;
                _pendingSamplerChangeReport = null;
            }

            if (crossWindow)
            {
                Interlocked.Increment(ref _changeTriggeredProposalCancels);
                return true;
            }

            if (pendingReport is not null)
            {
                if (pendingReport.Decision.ShouldCancelPendingProposal)
                {
                    Interlocked.Increment(ref _changeTriggeredProposalCancels);
                    return true;
                }

                var targetRegion = ResolveTargetRegion(
                    snapshot,
                    proposal,
                    _readOnlySamplerOptions.EffectiveThumbnailWidth,
                    _readOnlySamplerOptions.EffectiveThumbnailHeight);
                if (targetRegion.HasValue
                    && pendingReport.Decision.ChangedBoundingBox is { } changedBox
                    && targetRegion.Value.Intersects(changedBox))
                {
                    Interlocked.Increment(ref _changeTriggeredProposalCancels);
                    return true;
                }
            }
        }

        return false;
    }

    private static ThumbnailRect? ResolveTargetRegion(
        WindowSnapshot snapshot,
        ActionProposal proposal,
        int thumbWidth,
        int thumbHeight)
    {
        if (proposal.TargetRegion is { Width: > 0, Height: > 0 } explicitRect)
            return explicitRect;

        if (!proposal.IsVisualAction || snapshot.Visual is not { Width: > 0, Height: > 0 } visual)
            return null;

        int? px = proposal.ImageX;
        int? py = proposal.ImageY;
        if (proposal.TargetId is { } targetId)
        {
            var matched = visual.Targets.FirstOrDefault(t => t.TargetId == targetId);
            if (matched is not null)
            {
                px = matched.X;
                py = matched.Y;
            }
        }

        if (!px.HasValue || !py.HasValue)
            return null;

        return ThumbnailRect.FromVisualPoint(px.Value, py.Value, visual.Width, visual.Height, thumbWidth, thumbHeight);
    }

    private bool IsTurnSupersededOrClosed(int turnVersion) =>
        _isEnded || _dispatchClosed || Volatile.Read(ref _intentVersion) != turnVersion;

    private string NextActionId() => $"a{Interlocked.Increment(ref _actionSeq)}";

    private static BudgetUsage CreateZeroUsage(double speechSeconds) =>
        new(0, 0, 0, TimeSpan.Zero, TimeSpan.Zero, speechSeconds);

    internal sealed record CommitResult(
        CommittedActionRecord? Record,
        TimeSpan? DispatchedAt,
        bool WasIdempotentReplay,
        bool SnapshotExpiredBeforeCommit,
        bool RejectedDueToInterruptOrVersion,
        string? RejectedReason,
        FailureClassification Failure)
    {
        public static CommitResult Committed(CommittedActionRecord record, TimeSpan dispatchedAt) =>
            new(record, dispatchedAt, false, false, false, null, FailureClassification.None);

        public static CommitResult IdempotentReplay(CommittedActionRecord record) =>
            new(record, null, true, false, false, null, FailureClassification.None);

        public static CommitResult SnapshotExpired() =>
            new(null, null, false, true, false, null, FailureClassification.None);

        public static CommitResult InterruptedOrStale() =>
            new(null, null, false, false, true, null, FailureClassification.UserInterrupted);

        public static CommitResult Rejected(string reason, FailureClassification failure) =>
            new(null, null, false, false, false, reason, failure);
    }

    private sealed record PlanCollectionResult(
        ActionProposal? Proposal,
        FailureClassification Failure,
        string? Message,
        int RejectedLateCount,
        int RejectedInvalidCount,
        bool NeedVisualFallback,
        bool SnapshotExpiredDuringPlan,
        int InputTokens = 0,
        int OutputTokens = 0);
}
