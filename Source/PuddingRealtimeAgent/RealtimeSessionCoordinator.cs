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
    int RejectedInvalidProposals = 0);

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
    private readonly IWindowActionExecutor _executor;
    private readonly IActionApprovalGate? _approvalGate;
    private readonly IWindowWriteLock? _writeLock;
    private readonly SessionBudget _budget;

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
    private CancellationTokenSource? _activeTurnCts;
    private int _actionSeq;
    private TimeSpan? _lastStopReceivedAt;
    private TimeSpan? _lastDispatchClosedAt;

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
        bool previewMode = false)
    {
        if (!binding.IsValid)
            throw new ArgumentException("SessionBinding requires valid workspace, session, agent, run, and window identity.", nameof(binding));
        if (binding.IsSubAgent)
            throw new InvalidOperationException("Sub-agents do not inherit window control sessions (§4.1).");

        _binding = binding;
        _grant = initialGrant ?? throw new ArgumentNullException(nameof(initialGrant));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _observer = observer ?? throw new ArgumentNullException(nameof(observer));
        _planner = planner ?? throw new ArgumentNullException(nameof(planner));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _budget = budget ?? new SessionBudget();
        _approvalGate = approvalGate;
        _writeLock = writeLock;
        _previewMode = previewMode;
    }

    public int CurrentIntentVersion => Volatile.Read(ref _intentVersion);
    public RealtimeSessionPhase Phase => _phase;
    public bool IsDispatchClosed => _dispatchClosed;
    public IReadOnlyList<CommittedActionRecord> CommittedActions => _committedOrder;
    public IReadOnlyList<string> PendingVerificationActionIds => _pendingVerificationActionIds;
    public InterruptReason? LastInterruptReason => _lastInterruptReason;

    /// <summary>Updates the active capability grant (e.g., after re-authorization).</summary>
    public async Task UpdateGrantAsync(CapabilityGrant grant, CancellationToken ct = default)
    {
        await _serialGate.WaitAsync(ct);
        try
        {
            _grant = grant ?? throw new ArgumentNullException(nameof(grant));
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
            return false;

        await InterruptAsync(InterruptReason.UserTakeoverInput, ct);
        return true;
    }

    /// <summary>
    /// Atomically closes dispatch for the old intent version, increments intentVersion,
    /// cancels any in-flight model/planning work, and records stop-to-close latency (§5).
    /// Does NOT wait for the model to return.
    /// </summary>
    public async Task<int> InterruptAsync(InterruptReason reason, CancellationToken ct = default)
    {
        var receivedAt = _clock.Elapsed;
        CancellationTokenSource? toCancel;
        int newVersion;

        await _serialGate.WaitAsync(ct);
        try
        {
            _lastStopReceivedAt = receivedAt;
            _dispatchClosed = true;
            _lastInterruptReason = reason;
            _intentVersion++;
            newVersion = _intentVersion;
            _lastDispatchClosedAt = _clock.Elapsed;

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

        return newVersion;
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

        if (update.StopRequested)
        {
            await InterruptAsync(InterruptReason.UserStop, ct);
            return update;
        }

        if (evt.Kind == SpeechEventKind.TranscriptDelta && allowReadOnlyWarmup)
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
                    Timeline: new RealtimeTurnTimeline(submittedAt, finalizedAt, null, null, null, null, null, _lastStopReceivedAt, _lastDispatchClosedAt));
            }

            if (_grant.IsExpired(_clock.UtcNow))
            {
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
                    Timeline: new RealtimeTurnTimeline(submittedAt, finalizedAt, null, null, null, null, null, _lastStopReceivedAt, _lastDispatchClosedAt));
            }

            // New finalized instruction starts a fresh intent version.
            _intentVersion++;
            turnVersion = _intentVersion;
            _dispatchClosed = false;
            _lastInterruptReason = null;
            _activeTurnCts = turnCts;
            _phase = RealtimeSessionPhase.Observing;
        }
        finally
        {
            _serialGate.Release();
        }

        var turnStartElapsed = _clock.Elapsed;
        var modelRequests = 0;
        var outboundImages = 0;
        long outboundImageBytes = 0;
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
                        return PauseWithOutcome(
                            RealtimeSessionPhase.Paused,
                            turnVersion,
                            false,
                            FailureClassification.BudgetExceeded,
                            "已达到单指令模型调用次数上限，已停止新请求。",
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
                            return PauseWithOutcome(
                                RealtimeSessionPhase.Paused,
                                turnVersion,
                                false,
                                FailureClassification.BudgetExceeded,
                                "即将超出单指令外发图片数量上限（10 张），已停止外发。",
                                ["查看已完成部分", "结束"]);
                        }

                        outboundImages += frame.TotalOutboundImages;
                        outboundImageBytes += frame.TotalOutboundBytes;
                    }

                    usedLocalRuleOnly = false;
                    modelRequests++;

                    var planResult = await CollectSingleValidatedProposalAsync(
                        new PlannerRequest(turnVersion, instruction, snapshot, snapshot.Visual is not null, lastActionSummary, explicitGoal),
                        snapshot,
                        turnVersion,
                        turnCts.Token);

                    rejectedLate += planResult.RejectedLateCount;
                    rejectedInvalid += planResult.RejectedInvalidCount;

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
                }

                // Step 4: Serialized commit gate ("at-most-once write" + stop/commit race resolution)
                var commit = await TryCommitAndExecuteAsync(snapshot, chosenProposal, turnVersion, turnCts.Token);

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
                            RejectedInvalidProposals: rejectedInvalid);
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
                                RejectedInvalidProposals: rejectedInvalid);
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
                                RejectedInvalidProposals: rejectedInvalid);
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

        BudgetUsage BuildUsage() => new(
            modelRequests,
            outboundImages,
            outboundImageBytes,
            (_clock.Elapsed - turnStartElapsed) - humanWait,
            humanWait,
            speechSeconds);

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
                BuildUsage(),
                BuildTimeline(),
                RejectedLateProposals: rejectedLate,
                RejectedInvalidProposals: rejectedInvalid);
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
        CancellationToken ct)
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
        string? errorMsg = null;

        try
        {
            await foreach (var evt in _planner.PlanAsync(request, ct))
            {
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
            false);
    }

    private async Task<WindowObservationResult> ObserveCheckedAsync(
        bool control,
        bool visualOnly,
        int intentVersion,
        string reason,
        CancellationToken ct)
    {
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
            UsedLocalRuleOnly: true,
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

        return new RealtimeTurnOutcome(
            phase,
            turnVersion,
            GoalAchieved: false,
            Failure: FailureClassification.UserInterrupted,
            Message: message,
            UsedLocalRuleOnly: true,
            CommittedActions: [],
            PendingVerificationActionIds: _pendingVerificationActionIds.ToArray(),
            SuggestedNextActions: phase == RealtimeSessionPhase.PendingVerification
                ? ["查看当前窗口", "结束"]
                : ["点击继续后重新观察", "结束"],
            Usage: usage,
            Timeline: timeline);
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
        bool SnapshotExpiredDuringPlan);
}
