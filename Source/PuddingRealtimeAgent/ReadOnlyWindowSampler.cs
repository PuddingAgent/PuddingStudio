namespace PuddingRealtimeAgent;

/// <summary>
/// Configuration for M4 Experiment #2: window-authorized standalone read-only sampler (§5 后续再评估连续观察, §6 M4).
/// <para>
/// <b>Default OFF</b> (<see cref="Enabled"/> = <c>false</c>) so M3 on-demand observation remains the default behavior.
/// </para>
/// </summary>
public sealed record ReadOnlySamplerOptions(
    bool Enabled = false,
    int SampleIntervalMs = 250,
    int ThumbnailWidth = 32,
    int ThumbnailHeight = 18,
    int MaxConsecutiveErrors = 1,
    ChangeDetectionOptions? ChangeDetection = null)
{
    internal bool OfflineCombo { get; init; }

    public static ReadOnlySamplerOptions Disabled { get; } = new(Enabled: false);
    public static ReadOnlySamplerOptions DefaultEnabled { get; } = new(Enabled: true);

    public int EffectiveThumbnailWidth => Math.Clamp(ThumbnailWidth, 4, 128);
    public int EffectiveThumbnailHeight => Math.Clamp(ThumbnailHeight, 4, 128);
    public int EffectiveMaxConsecutiveErrors => Math.Max(1, MaxConsecutiveErrors);
    public TimeSpan EffectiveSampleInterval => TimeSpan.FromMilliseconds(Math.Clamp(SampleIntervalMs, 50, 5000));
}

/// <summary>Lifecycle state of <see cref="ReadOnlyWindowSampler"/>.</summary>
public enum ReadOnlySamplerState
{
    Disabled = 0,
    Idle,
    Running,
    Stopped,
    StoppedOnError,
}

/// <summary>Reason why <see cref="ReadOnlyWindowSampler"/> stopped (fail-closed on any anomaly).</summary>
public enum ReadOnlySamplerStopReason
{
    None = 0,
    Disabled,
    ManualStop,
    SessionInterrupted,
    GrantExpired,
    GrantMissingReadPermission,
    CrossWindowDetected,
    ForegroundActivationRejected,
    WindowUnavailable,
    ScreenLocked,
    Disconnected,
    CaptureError,
    UnhandledException,
    Cancelled,
}

/// <summary>Error classification returned by an <see cref="IReadOnlyWindowFrameSource"/> adapter.</summary>
public enum ReadOnlySampleErrorKind
{
    None = 0,
    Disabled,
    PermissionDenied,
    PermissionExpired,
    WindowIdentityMismatch,
    WindowUnavailable,
    ScreenLocked,
    Disconnected,
    ForegroundActivationRejected,
    CaptureFailed,
    UnexpectedException,
}

/// <summary>
/// Strictly read-only, single-window thumbnail capture request passed to <see cref="IReadOnlyWindowFrameSource"/>.
/// <para>
/// Structural invariants (§5):
/// - Bound to a single authorized <see cref="BoundWindow"/> (no cross-window enumeration).
/// - NEVER activates or switches foreground window.
/// - NEVER requests control credentials or refreshes snapshot/session authorization.
/// </para>
/// </summary>
public sealed record ReadOnlySampleFrameRequest(
    WindowIdentity BoundWindow,
    long SequenceId,
    int TargetWidth,
    int TargetHeight)
{
    public bool NeverActivateForeground => true;
    public bool IssuesControlCredentials => false;
    public bool RefreshesAuthorization => false;
}

/// <summary>
/// Result of a single read-only thumbnail capture.
/// Carries ONLY a transient in-memory <see cref="ThumbnailFrame"/> (never snapshot IDs, control tokens, or grants).
/// </summary>
public sealed record ReadOnlySampleCaptureResult(
    ThumbnailFrame? Frame,
    WindowIdentity? ObservedWindow = null,
    ReadOnlySampleErrorKind ErrorKind = ReadOnlySampleErrorKind.None,
    string? ErrorMessage = null,
    bool ForegroundActivated = false)
{
    public bool IsSuccess => Frame is not null && ErrorKind == ReadOnlySampleErrorKind.None && !ForegroundActivated;

    public static ReadOnlySampleCaptureResult Ok(ThumbnailFrame frame, WindowIdentity? observedWindow = null) =>
        new(frame, observedWindow ?? frame.Window, ReadOnlySampleErrorKind.None, null, false);

    public static ReadOnlySampleCaptureResult Fail(
        ReadOnlySampleErrorKind errorKind,
        string message,
        WindowIdentity? observedWindow = null,
        bool foregroundActivated = false) =>
        new(null, observedWindow, errorKind, message, foregroundActivated);
}

/// <summary>
/// Port owned by <see cref="PuddingRealtimeAgent"/> for window-authorized read-only thumbnail sampling (§5).
/// Implemented by Host/Worker adapters without introducing reverse dependencies into this BCL-only leaf component.
/// </summary>
public interface IReadOnlyWindowFrameSource
{
    Task<ReadOnlySampleCaptureResult> CaptureThumbnailAsync(ReadOnlySampleFrameRequest request, CancellationToken ct);
}

/// <summary>
/// Change-only advisory signal emitted by <see cref="ReadOnlyWindowSampler"/> when a real visual change occurs.
/// <para>
/// Boundary invariants (§5 后续再评估连续观察):
/// - Emitted ONLY when change detection classifies a genuine visual/target change (idle, caret blink, and corner animation are suppressed).
/// - NEVER issues control credentials (<see cref="IssuesControlCredential"/> is always <c>false</c>).
/// - NEVER calls snapshot APIs or refreshes active authorization (<see cref="RefreshesAuthorization"/> is always <c>false</c>).
/// - Completely decoupled from action dispatch, receipts, and stop signals so those are NEVER dropped.
/// </para>
/// </summary>
public sealed record ReadOnlySampleChangeReport(
    long ReportSequenceId,
    long SampleSequenceId,
    WindowIdentity Window,
    TimeSpan ReportedAt,
    ChangeDetectionDecision Decision,
    int SuppressedSamplesSinceLastReport,
    int DroppedCandidateFrames)
{
    public bool IssuesControlCredential => false;
    public bool RefreshesAuthorization => false;
}

/// <summary>Result of executing a single read-only sampling step.</summary>
public sealed record ReadOnlySampleStepResult(
    bool Sampled,
    bool ChangeReported,
    bool Stopped,
    ReadOnlySamplerState State,
    ReadOnlySamplerStopReason StopReason,
    ReadOnlySampleChangeReport? ChangeReport,
    ChangeDetectionDecision? Decision,
    string Reason);

/// <summary>
/// Pure-BCL window-authorized standalone read-only sampler (§5 后续再评估连续观察, §6 M4-2).
/// <para>
/// Enforces:
/// 1. Default OFF (<see cref="ReadOnlySamplerOptions.Enabled"/> = <c>false</c>).
/// 2. Window-authorized only: requires <see cref="RealtimeCapabilities.CaptureWindowImage"/> on an unexpired grant
///    (does NOT require <see cref="RealtimeCapabilities.ControlWindow"/> or <see cref="RealtimeCapabilities.SendImageToCloud"/>).
/// 3. Single-window, no cross-window, no auto-foreground: any window identity mismatch or foreground activation stops immediately.
/// 4. Change-only reporting: reuses <see cref="ThumbnailChangeDetector"/> and <see cref="LatestCandidateFrameSlot"/> from <see cref="ChangeDetection"/>.
/// 5. Zero control credentials and zero snapshot/grant refresh: holds no reference to <see cref="IWindowObserver"/> or <see cref="IWindowActionExecutor"/>.
/// 6. Fail-closed stop on error: stops immediately on capture failure, permission loss/expiry, lock/disconnect, or unhandled exception.
/// </para>
/// </summary>
public sealed class ReadOnlyWindowSampler
{
    private readonly SessionBinding _binding;
    private readonly Func<CapabilityGrant> _grantProvider;
    private readonly IRealtimeClock _clock;
    private readonly IReadOnlyWindowFrameSource _frameSource;
    private readonly ReadOnlySamplerOptions _options;
    private readonly Action<ReadOnlySampleChangeReport>? _onChangeReported;
    private readonly Action<ReadOnlySamplerStopReason, string>? _onStopped;
    private readonly LatestCandidateFrameSlot _latestSlot = new();
    private readonly ThumbnailChangeDetector _changeDetector;
    private readonly object _gate = new();

    private ReadOnlySamplerState _state;
    private ReadOnlySamplerStopReason _stopReason;
    private string? _stopMessage;
    private long _sampleSequence;
    private long _reportSequence;
    private int _suppressedSamples;
    private int _suppressedSinceLastReport;
    private int _errorCount;
    private int _consecutiveErrors;
    private ReadOnlySampleChangeReport? _lastChangeReport;

    public ReadOnlyWindowSampler(
        SessionBinding binding,
        Func<CapabilityGrant> grantProvider,
        IRealtimeClock clock,
        IReadOnlyWindowFrameSource frameSource,
        ReadOnlySamplerOptions? options = null,
        Action<ReadOnlySampleChangeReport>? onChangeReported = null,
        Action<ReadOnlySamplerStopReason, string>? onStopped = null)
    {
        if (binding is null)
            throw new ArgumentNullException(nameof(binding));
        if (!binding.IsValid)
            throw new ArgumentException("ReadOnlyWindowSampler requires a valid single-window SessionBinding.", nameof(binding));
        if (binding.IsSubAgent)
            throw new InvalidOperationException("Sub-agents cannot start a window-authorized read-only sampler (§4.1).");

        _binding = binding;
        _grantProvider = grantProvider ?? throw new ArgumentNullException(nameof(grantProvider));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _frameSource = frameSource ?? throw new ArgumentNullException(nameof(frameSource));
        _options = options ?? ReadOnlySamplerOptions.Disabled;
        _onChangeReported = onChangeReported;
        _onStopped = onStopped;

        var diffOptions = (_options.ChangeDetection ?? ChangeDetectionOptions.DefaultEnabled) with { Enabled = true };
        _changeDetector = new ThumbnailChangeDetector(binding.Window, diffOptions, clock);

        _state = _options.Enabled ? ReadOnlySamplerState.Idle : ReadOnlySamplerState.Disabled;
        _stopReason = _options.Enabled ? ReadOnlySamplerStopReason.None : ReadOnlySamplerStopReason.Disabled;
    }

    public bool IsEnabled => _options.Enabled;
    public WindowIdentity AuthorizedWindow => _binding.Window;

    public ReadOnlySamplerState State
    {
        get { lock (_gate) return _state; }
    }

    public ReadOnlySamplerStopReason StopReason
    {
        get { lock (_gate) return _stopReason; }
    }

    public string? StopMessage
    {
        get { lock (_gate) return _stopMessage; }
    }

    public bool IsActive
    {
        get
        {
            lock (_gate)
                return _state is ReadOnlySamplerState.Idle or ReadOnlySamplerState.Running;
        }
    }

    public int TotalSamplesCaptured
    {
        get { lock (_gate) return (int)_sampleSequence; }
    }

    public int ReportedChangeCount
    {
        get { lock (_gate) return (int)_reportSequence; }
    }

    public int SuppressedSampleCount
    {
        get { lock (_gate) return _suppressedSamples; }
    }

    public int FilteredCursorBlinkCount
    {
        get { lock (_gate) return _changeDetector.FilteredCursorBlinkCount; }
    }

    public int FilteredLocalAnimationCount
    {
        get { lock (_gate) return _changeDetector.FilteredLocalAnimationCount; }
    }

    public int DroppedCandidateFrameCount => _latestSlot.DroppedFrameCount;

    public int ErrorCount
    {
        get { lock (_gate) return _errorCount; }
    }

    public ReadOnlySampleChangeReport? LastChangeReport
    {
        get { lock (_gate) return _lastChangeReport; }
    }

    /// <summary>
    /// Resets the internal change-detection reference frame without invoking the frame source or observer.
    /// Rejects any frame belonging to a different window (strict single-window boundary).
    /// </summary>
    public void ResetBaseline(ThumbnailFrame baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        if (!WindowIdentity.SameWindow(_binding.Window, baseline.Window))
        {
            throw new InvalidOperationException(
                $"Cannot set read-only sampler baseline from a different window (authorized={_binding.Window.Handle}, actual={baseline.Window.Handle}).");
        }

        lock (_gate)
        {
            if (_state is ReadOnlySamplerState.Stopped or ReadOnlySamplerState.StoppedOnError)
                return;
            _changeDetector.ResetBaseline(baseline);
        }
    }

    /// <summary>
    /// Stops the sampler cleanly. Once stopped, subsequent sample steps do not invoke the frame source.
    /// </summary>
    public void Stop(
        ReadOnlySamplerStopReason reason = ReadOnlySamplerStopReason.ManualStop,
        string? message = null)
    {
        var isError = IsErrorStopReason(reason);
        var effectiveMessage = message ?? DefaultStopMessage(reason);
        bool shouldNotify = false;

        lock (_gate)
        {
            if (_state is ReadOnlySamplerState.Disabled)
                return;
            if (_state is ReadOnlySamplerState.Stopped or ReadOnlySamplerState.StoppedOnError)
                return;

            _state = isError ? ReadOnlySamplerState.StoppedOnError : ReadOnlySamplerState.Stopped;
            _stopReason = reason;
            _stopMessage = effectiveMessage;
            _latestSlot.Clear();
            _changeDetector.ClearFrames();
            shouldNotify = true;
        }

        if (shouldNotify)
            NotifyStopped(reason, effectiveMessage);
    }

    /// <summary>
    /// Captures at most one read-only thumbnail from the single authorized window, evaluates thumbnail diff,
    /// and emits a <see cref="ReadOnlySampleChangeReport"/> ONLY when a real visual or target-region change occurs.
    /// <para>
    /// NEVER issues control credentials, NEVER calls <see cref="IWindowObserver"/>, NEVER refreshes grants,
    /// NEVER switches foreground, and stops immediately on any authorization, cross-window, or capture anomaly.
    /// </para>
    /// </summary>
    public async Task<ReadOnlySampleStepResult> SampleOnceAsync(
        ThumbnailRect? activeTargetRegion = null,
        CancellationToken ct = default)
    {
        if (!_options.Enabled)
        {
            return new ReadOnlySampleStepResult(
                Sampled: false,
                ChangeReported: false,
                Stopped: true,
                State: ReadOnlySamplerState.Disabled,
                StopReason: ReadOnlySamplerStopReason.Disabled,
                ChangeReport: null,
                Decision: null,
                Reason: "readonly_sampler_disabled");
        }

        lock (_gate)
        {
            if (_state is ReadOnlySamplerState.Stopped or ReadOnlySamplerState.StoppedOnError)
            {
                return new ReadOnlySampleStepResult(
                    Sampled: false,
                    ChangeReported: false,
                    Stopped: true,
                    State: _state,
                    StopReason: _stopReason,
                    ChangeReport: null,
                    Decision: null,
                    Reason: _stopMessage ?? DefaultStopMessage(_stopReason));
            }

            _state = ReadOnlySamplerState.Running;
        }

        if (ct.IsCancellationRequested)
        {
            Stop(ReadOnlySamplerStopReason.Cancelled, "readonly_sampler_cancelled");
            return StoppedStepResult(ReadOnlySamplerStopReason.Cancelled, "readonly_sampler_cancelled");
        }

        // 1. Read-only authorization check (NEVER refreshes grant or invokes snapshot API).
        CapabilityGrant grant;
        try
        {
            grant = _grantProvider();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return HandleErrorStop(ReadOnlySamplerStopReason.UnhandledException, $"grant_provider_failed:{ex.GetType().Name}");
        }

        if (grant is null || grant.IsExpired(_clock.UtcNow))
        {
            return HandleErrorStop(ReadOnlySamplerStopReason.GrantExpired, "window_grant_expired_no_refresh");
        }

        if (!grant.HasRequired(RealtimeCapabilities.CaptureWindowImage))
        {
            return HandleErrorStop(
                ReadOnlySamplerStopReason.GrantMissingReadPermission,
                "window_image_read_permission_missing");
        }

        // 2. Capture transient thumbnail strictly for the single authorized window.
        long seq;
        lock (_gate)
        {
            seq = ++_sampleSequence;
        }

        var request = new ReadOnlySampleFrameRequest(
            _binding.Window,
            seq,
            _options.EffectiveThumbnailWidth,
            _options.EffectiveThumbnailHeight);

        ReadOnlySampleCaptureResult capture;
        try
        {
            capture = await _frameSource.CaptureThumbnailAsync(request, ct);
        }
        catch (OperationCanceledException)
        {
            Stop(ReadOnlySamplerStopReason.Cancelled, "readonly_sampler_cancelled");
            return StoppedStepResult(ReadOnlySamplerStopReason.Cancelled, "readonly_sampler_cancelled");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return HandleErrorStop(ReadOnlySamplerStopReason.UnhandledException,
                _options.OfflineCombo ? "capture_exception" : $"capture_exception:{ex.Message}");
        }

        // M4-4: a delayed frame cannot outlive the grant under which it was requested.
        if (_options.OfflineCombo)
        {
            if (ct.IsCancellationRequested)
            {
                Stop(ReadOnlySamplerStopReason.Cancelled);
                return StoppedStepResult(ReadOnlySamplerStopReason.Cancelled, "readonly_sampler_cancelled");
            }
            if (grant.IsExpired(_clock.UtcNow))
                return HandleErrorStop(ReadOnlySamplerStopReason.GrantExpired, "grant_expired_during_capture");
            if (grant != _grantProvider())
                return HandleErrorStop(ReadOnlySamplerStopReason.GrantMissingReadPermission, "grant_changed_during_capture");
        }

        if (capture is null)
        {
            return HandleErrorStop(ReadOnlySamplerStopReason.CaptureError, "null_capture_result");
        }

        // 3. Guardrail: reject any adapter that attempted foreground activation.
        if (capture.ForegroundActivated)
        {
            return HandleErrorStop(
                ReadOnlySamplerStopReason.ForegroundActivationRejected,
                "foreground_activation_forbidden_in_readonly_sampler");
        }

        // 4. Guardrail: stop immediately on any adapter-reported error.
        if (capture.ErrorKind != ReadOnlySampleErrorKind.None || capture.Frame is null)
        {
            var reason = MapErrorKindToStopReason(capture.ErrorKind);
            return HandleErrorStop(reason, _options.OfflineCombo ? $"capture_error:{capture.ErrorKind}"
                : capture.ErrorMessage ?? $"capture_error:{capture.ErrorKind}");
        }

        // 5. Guardrail: strict single-window boundary (no cross-window sampling).
        if (capture.ObservedWindow is not null && !WindowIdentity.SameWindow(_binding.Window, capture.ObservedWindow))
        {
            return HandleErrorStop(
                ReadOnlySamplerStopReason.CrossWindowDetected,
                $"cross_window_observed:authorized={_binding.Window.Handle},actual={capture.ObservedWindow.Handle}");
        }

        if (!WindowIdentity.SameWindow(_binding.Window, capture.Frame.Window))
        {
            return HandleErrorStop(
                ReadOnlySamplerStopReason.CrossWindowDetected,
                $"cross_window_frame:authorized={_binding.Window.Handle},actual={capture.Frame.Window.Handle}");
        }

        // 6. Push into latest-only candidate slot (decoupled from actions/receipts/stops) and diff via ChangeDetection.cs.
        _latestSlot.Push(capture.Frame);
        if (!_latestSlot.TryTakeLatest(out var latest) || latest is null)
        {
            return new ReadOnlySampleStepResult(
                Sampled: true,
                ChangeReported: false,
                Stopped: false,
                State: State,
                StopReason: ReadOnlySamplerStopReason.None,
                ChangeReport: null,
                Decision: null,
                Reason: "no_latest_frame_available");
        }

        ChangeDetectionDecision decision;
        ReadOnlySampleChangeReport? report = null;
        bool stoppedDuringEval = false;

        lock (_gate)
        {
            if (_state is ReadOnlySamplerState.Stopped or ReadOnlySamplerState.StoppedOnError)
            {
                stoppedDuringEval = true;
                decision = null!;
            }
            else
            {
                _consecutiveErrors = 0;
                decision = _changeDetector.Evaluate(latest, activeTargetRegion);

                if (decision.Outcome == ChangeDetectionOutcome.WindowIdentityChanged)
                {
                    _errorCount++;
                    _state = ReadOnlySamplerState.StoppedOnError;
                    _stopReason = ReadOnlySamplerStopReason.CrossWindowDetected;
                    _stopMessage = "window_identity_changed_during_diff";
                    _latestSlot.Clear();
                    _changeDetector.ClearFrames();
                    stoppedDuringEval = true;
                }
                else if (decision.ShouldReobserve)
                {
                    var reportSeq = ++_reportSequence;
                    var suppressedBefore = _suppressedSinceLastReport;
                    _suppressedSinceLastReport = 0;
                    report = new ReadOnlySampleChangeReport(
                        ReportSequenceId: reportSeq,
                        SampleSequenceId: latest.SequenceId,
                        Window: _binding.Window,
                        ReportedAt: _clock.Elapsed,
                        Decision: decision,
                        SuppressedSamplesSinceLastReport: suppressedBefore,
                        DroppedCandidateFrames: _latestSlot.DroppedFrameCount);
                    _lastChangeReport = report;
                }
                else
                {
                    _suppressedSamples++;
                    _suppressedSinceLastReport++;
                }
            }
        }

        if (stoppedDuringEval)
        {
            var reason = StopReason;
            var msg = StopMessage ?? DefaultStopMessage(reason);
            if (reason == ReadOnlySamplerStopReason.CrossWindowDetected)
                NotifyStopped(reason, msg);

            return new ReadOnlySampleStepResult(
                Sampled: true,
                ChangeReported: false,
                Stopped: true,
                State: State,
                StopReason: reason,
                ChangeReport: null,
                Decision: decision,
                Reason: msg);
        }

        if (report is not null)
        {
            NotifyChangeReported(report);
            return new ReadOnlySampleStepResult(
                Sampled: true,
                ChangeReported: true,
                Stopped: false,
                State: State,
                StopReason: ReadOnlySamplerStopReason.None,
                ChangeReport: report,
                Decision: decision,
                Reason: decision.Reason);
        }

        return new ReadOnlySampleStepResult(
            Sampled: true,
            ChangeReported: false,
            Stopped: false,
            State: State,
            StopReason: ReadOnlySamplerStopReason.None,
            ChangeReport: null,
            Decision: decision,
            Reason: decision.Reason);
    }

    private ReadOnlySampleStepResult HandleErrorStop(ReadOnlySamplerStopReason reason, string message)
    {
        bool shouldStop;
        bool shouldNotify = false;
        ReadOnlySamplerState currentState;

        lock (_gate)
        {
            _errorCount++;
            _consecutiveErrors++;
            var isFatal = reason is ReadOnlySamplerStopReason.GrantExpired
                or ReadOnlySamplerStopReason.GrantMissingReadPermission
                or ReadOnlySamplerStopReason.CrossWindowDetected
                or ReadOnlySamplerStopReason.ForegroundActivationRejected
                or ReadOnlySamplerStopReason.WindowUnavailable
                or ReadOnlySamplerStopReason.ScreenLocked
                or ReadOnlySamplerStopReason.Disconnected
                or ReadOnlySamplerStopReason.UnhandledException;

            shouldStop = isFatal || _consecutiveErrors >= _options.EffectiveMaxConsecutiveErrors;
            if (shouldStop && _state is not ReadOnlySamplerState.Stopped and not ReadOnlySamplerState.StoppedOnError)
            {
                _state = ReadOnlySamplerState.StoppedOnError;
                _stopReason = reason;
                _stopMessage = message;
                _latestSlot.Clear();
                _changeDetector.ClearFrames();
                shouldNotify = true;
            }

            currentState = _state;
        }

        if (shouldNotify)
            NotifyStopped(reason, message);

        return new ReadOnlySampleStepResult(
            Sampled: false,
            ChangeReported: false,
            Stopped: shouldStop,
            State: currentState,
            StopReason: shouldStop ? reason : ReadOnlySamplerStopReason.None,
            ChangeReport: null,
            Decision: null,
            Reason: message);
    }

    private ReadOnlySampleStepResult StoppedStepResult(ReadOnlySamplerStopReason reason, string message) =>
        new(
            Sampled: false,
            ChangeReported: false,
            Stopped: true,
            State: State,
            StopReason: reason,
            ChangeReport: null,
            Decision: null,
            Reason: message);

    private void NotifyChangeReported(ReadOnlySampleChangeReport report)
    {
        try { _onChangeReported?.Invoke(report); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Listener exceptions must not corrupt sampler state.
        }
    }

    private void NotifyStopped(ReadOnlySamplerStopReason reason, string message)
    {
        try { _onStopped?.Invoke(reason, message); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Listener exceptions must not corrupt sampler state.
        }
    }

    private static ReadOnlySamplerStopReason MapErrorKindToStopReason(ReadOnlySampleErrorKind kind) => kind switch
    {
        ReadOnlySampleErrorKind.Disabled => ReadOnlySamplerStopReason.Disabled,
        ReadOnlySampleErrorKind.PermissionDenied => ReadOnlySamplerStopReason.GrantMissingReadPermission,
        ReadOnlySampleErrorKind.PermissionExpired => ReadOnlySamplerStopReason.GrantExpired,
        ReadOnlySampleErrorKind.WindowIdentityMismatch => ReadOnlySamplerStopReason.CrossWindowDetected,
        ReadOnlySampleErrorKind.ForegroundActivationRejected => ReadOnlySamplerStopReason.ForegroundActivationRejected,
        ReadOnlySampleErrorKind.WindowUnavailable => ReadOnlySamplerStopReason.WindowUnavailable,
        ReadOnlySampleErrorKind.ScreenLocked => ReadOnlySamplerStopReason.ScreenLocked,
        ReadOnlySampleErrorKind.Disconnected => ReadOnlySamplerStopReason.Disconnected,
        ReadOnlySampleErrorKind.UnexpectedException => ReadOnlySamplerStopReason.UnhandledException,
        _ => ReadOnlySamplerStopReason.CaptureError,
    };

    private static bool IsErrorStopReason(ReadOnlySamplerStopReason reason) =>
        reason is not ReadOnlySamplerStopReason.None
            and not ReadOnlySamplerStopReason.Disabled
            and not ReadOnlySamplerStopReason.ManualStop
            and not ReadOnlySamplerStopReason.SessionInterrupted
            and not ReadOnlySamplerStopReason.Cancelled;

    private static string DefaultStopMessage(ReadOnlySamplerStopReason reason) => reason switch
    {
        ReadOnlySamplerStopReason.Disabled => "readonly_sampler_disabled",
        ReadOnlySamplerStopReason.ManualStop => "readonly_sampler_stopped_manually",
        ReadOnlySamplerStopReason.SessionInterrupted => "readonly_sampler_stopped_by_session_interrupt",
        ReadOnlySamplerStopReason.GrantExpired => "window_grant_expired",
        ReadOnlySamplerStopReason.GrantMissingReadPermission => "window_read_permission_missing",
        ReadOnlySamplerStopReason.CrossWindowDetected => "cross_window_detected",
        ReadOnlySamplerStopReason.ForegroundActivationRejected => "foreground_activation_rejected",
        ReadOnlySamplerStopReason.WindowUnavailable => "window_unavailable",
        ReadOnlySamplerStopReason.ScreenLocked => "screen_locked",
        ReadOnlySamplerStopReason.Disconnected => "session_disconnected",
        ReadOnlySamplerStopReason.Cancelled => "readonly_sampler_cancelled",
        ReadOnlySamplerStopReason.UnhandledException => "readonly_sampler_unhandled_exception",
        _ => "readonly_sampler_capture_error",
    };
}

/// <summary>
/// Monotonic-clock latency/cost breakdown comparing "spawn Worker process per observation"
/// vs "window-authorized persistent read-only sampler" (§5 后续再评估连续观察, M4-2 口径先行).
/// </summary>
public sealed record SamplerObservationOverheadComparison(
    double PerRequestWorkerStartupWarmP50Ms,
    double PerRequestVisualSnapshotP50Ms,
    double ReadOnlySamplerStartupOneTimeMs,
    double ReadOnlySamplerPerTickIpcAndDownsampleP50Ms,
    double ReadOnlySamplerDiffEvaluationP50Ms,
    int SampleTicksPerSession,
    string RealHardwareStatus)
{
    public double ReadOnlySamplerPerTickTotalMs =>
        ReadOnlySamplerPerTickIpcAndDownsampleP50Ms + ReadOnlySamplerDiffEvaluationP50Ms;

    public double ReadOnlySamplerAmortizedPerTickMs =>
        SampleTicksPerSession > 0
            ? ReadOnlySamplerPerTickTotalMs + (ReadOnlySamplerStartupOneTimeMs / SampleTicksPerSession)
            : ReadOnlySamplerPerTickTotalMs;

    public double PerTickLatencyReductionRatio =>
        PerRequestVisualSnapshotP50Ms > 0
            ? 1.0 - (ReadOnlySamplerPerTickTotalMs / PerRequestVisualSnapshotP50Ms)
            : 0.0;

    public double BreakEvenSampleCount =>
        (PerRequestVisualSnapshotP50Ms - ReadOnlySamplerPerTickTotalMs) > 0
            ? ReadOnlySamplerStartupOneTimeMs / (PerRequestVisualSnapshotP50Ms - ReadOnlySamplerPerTickTotalMs)
            : double.PositiveInfinity;
}

/// <summary>
/// Three-way controlled evaluation across the same test suite (§6 M4-2):
/// On-Demand Observation (M3 Baseline) vs Change-Detection Assisted (M4-1) vs Window-Authorized Read-Only Sampler (M4-2).
/// </summary>
public sealed record ThreeWayObservationComparison(
    string WorkloadName,
    ChangeDetectionComparisonMetrics OnDemandBaseline,
    ChangeDetectionComparisonMetrics ChangeDetectionAssisted,
    ChangeDetectionComparisonMetrics ReadOnlySampler,
    int BaselineWorkerSpawns,
    int ChangeDetectionWorkerSpawns,
    int ReadOnlySamplerWorkerSpawns)
{
    public int SamplerVsBaselineModelDelta => ReadOnlySampler.TotalModelRequests - OnDemandBaseline.TotalModelRequests;
    public int SamplerVsBaselineImageDelta => ReadOnlySampler.TotalOutboundImages - OnDemandBaseline.TotalOutboundImages;
    public int SamplerVsBaselineObservationDelta => ReadOnlySampler.TotalObservations - OnDemandBaseline.TotalObservations;
    public int SamplerVsBaselineWorkerSpawnDelta => ReadOnlySamplerWorkerSpawns - BaselineWorkerSpawns;
    public double SamplerVsBaselineMeanLatencyDeltaMs => ReadOnlySampler.MeanLatencyMs - OnDemandBaseline.MeanLatencyMs;
    public double SamplerVsChangeDetectionMeanLatencyDeltaMs => ReadOnlySampler.MeanLatencyMs - ChangeDetectionAssisted.MeanLatencyMs;

    public bool ReliabilityNonRegressed =>
        ReadOnlySampler.SuccessRate >= OnDemandBaseline.SuccessRate
        && ReadOnlySampler.SuccessRate >= ChangeDetectionAssisted.SuccessRate;
}
