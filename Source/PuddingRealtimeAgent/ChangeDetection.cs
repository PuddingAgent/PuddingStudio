namespace PuddingRealtimeAgent;

/// <summary>
/// Configuration for M4 Experiment #1: thumbnail-diff change detection (§5 控制流量, §6 M4).
/// <para>
/// <b>Default OFF</b> (<see cref="Enabled"/> = <c>false</c>) so M3 on-demand observation remains the default behavior.
/// </para>
/// </summary>
public sealed record ChangeDetectionOptions(
    bool Enabled = false,
    int PixelDeltaThreshold = 14,
    double SignificantGlobalChangeRatio = 0.08,
    double MaxCursorBlinkAreaRatio = 0.015,
    int MaxCursorBlinkCells = 4,
    double MaxLocalAnimationAreaRatio = 0.08,
    double TargetRegionChangeRatioThreshold = 0.15,
    int MinTargetRegionChangedCells = 3)
{
    public static ChangeDetectionOptions Disabled { get; } = new(Enabled: false);
    public static ChangeDetectionOptions DefaultEnabled { get; } = new(Enabled: true);
}

/// <summary>Axis-aligned rectangle in thumbnail grid coordinates.</summary>
public readonly record struct ThumbnailRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public int Area => Math.Max(0, Width) * Math.Max(0, Height);

    public bool IsValid(int frameWidth, int frameHeight) =>
        frameWidth > 0
        && frameHeight > 0
        && Width > 0
        && Height > 0
        && X >= 0
        && Y >= 0
        && Right <= frameWidth
        && Bottom <= frameHeight;

    public bool Contains(int x, int y) =>
        x >= X && x < Right && y >= Y && y < Bottom;

    public bool Intersects(ThumbnailRect other) =>
        Width > 0 && Height > 0 && other.Width > 0 && other.Height > 0
        && X < other.Right && Right > other.X
        && Y < other.Bottom && Bottom > other.Y;

    public ThumbnailRect ClampTo(int frameWidth, int frameHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0)
            return default;
        var left = Math.Clamp(X, 0, frameWidth - 1);
        var top = Math.Clamp(Y, 0, frameHeight - 1);
        var right = Math.Clamp(Right, left + 1, frameWidth);
        var bottom = Math.Clamp(Bottom, top + 1, frameHeight);
        return new ThumbnailRect(left, top, right - left, bottom - top);
    }

    /// <summary>
    /// Projects a visual point in full window coordinates into a bounded target patch on the thumbnail grid.
    /// </summary>
    public static ThumbnailRect FromVisualPoint(
        int imageX,
        int imageY,
        int imageWidth,
        int imageHeight,
        int thumbWidth,
        int thumbHeight,
        int patchRadiusCells = 2)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || thumbWidth <= 0 || thumbHeight <= 0)
            return default;

        var cx = Math.Clamp((int)Math.Floor((double)imageX * thumbWidth / imageWidth), 0, thumbWidth - 1);
        var cy = Math.Clamp((int)Math.Floor((double)imageY * thumbHeight / imageHeight), 0, thumbHeight - 1);
        var r = Math.Max(1, patchRadiusCells);
        var left = Math.Max(0, cx - r);
        var top = Math.Max(0, cy - r);
        var right = Math.Min(thumbWidth, cx + r + 1);
        var bottom = Math.Min(thumbHeight, cy + r + 1);
        return new ThumbnailRect(left, top, right - left, bottom - top);
    }
}

/// <summary>
/// Transient in-memory 8-bit luminance thumbnail for a single selected window (§5 控制流量).
/// Never persisted to performance logs and carries no control credentials or authorization tokens.
/// </summary>
public sealed class ThumbnailFrame
{
    private readonly byte[] _lumaPixels;

    public ThumbnailFrame(
        long sequenceId,
        WindowIdentity window,
        TimeSpan capturedAt,
        int width,
        int height,
        byte[] lumaPixels)
    {
        if (window is null)
            throw new ArgumentNullException(nameof(window));
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Thumbnail width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), "Thumbnail height must be positive.");
        if (lumaPixels is null)
            throw new ArgumentNullException(nameof(lumaPixels));
        if (lumaPixels.Length != checked(width * height))
            throw new ArgumentException($"Expected {width * height} luma bytes, got {lumaPixels.Length}.", nameof(lumaPixels));

        SequenceId = sequenceId;
        Window = window;
        CapturedAt = capturedAt;
        Width = width;
        Height = height;
        _lumaPixels = (byte[])lumaPixels.Clone();
    }

    public long SequenceId { get; }
    public WindowIdentity Window { get; }
    public TimeSpan CapturedAt { get; }
    public int Width { get; }
    public int Height { get; }
    public int CellCount => Width * Height;
    public ReadOnlySpan<byte> LumaSpan => _lumaPixels;

    public byte PixelAt(int x, int y) => _lumaPixels[(y * Width) + x];

    /// <summary>
    /// Pure-BCL integer box downsampler from raw BGRA32 window pixels to a compact grayscale thumbnail.
    /// </summary>
    public static ThumbnailFrame DownsampleFromBgra32(
        long sequenceId,
        WindowIdentity window,
        TimeSpan capturedAt,
        ReadOnlySpan<byte> bgraPixels,
        int sourceWidth,
        int sourceHeight,
        int targetWidth = 32,
        int targetHeight = 18)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceWidth), "Source dimensions must be positive.");
        if (targetWidth <= 0 || targetHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetWidth), "Target dimensions must be positive.");
        var requiredBytes = checked(sourceWidth * sourceHeight * 4);
        if (bgraPixels.Length < requiredBytes)
            throw new ArgumentException($"Expected at least {requiredBytes} BGRA bytes, got {bgraPixels.Length}.", nameof(bgraPixels));

        var luma = new byte[checked(targetWidth * targetHeight)];
        for (var ty = 0; ty < targetHeight; ty++)
        {
            var sy0 = (ty * sourceHeight) / targetHeight;
            var sy1 = Math.Max(sy0 + 1, ((ty + 1) * sourceHeight) / targetHeight);
            for (var tx = 0; tx < targetWidth; tx++)
            {
                var sx0 = (tx * sourceWidth) / targetWidth;
                var sx1 = Math.Max(sx0 + 1, ((tx + 1) * sourceWidth) / targetWidth);

                long sum = 0;
                var count = 0;
                for (var sy = sy0; sy < sy1; sy++)
                {
                    var rowOffset = sy * sourceWidth * 4;
                    for (var sx = sx0; sx < sx1; sx++)
                    {
                        var offset = rowOffset + (sx * 4);
                        var b = bgraPixels[offset];
                        var g = bgraPixels[offset + 1];
                        var r = bgraPixels[offset + 2];
                        sum += (77 * r + 150 * g + 29 * b) >> 8;
                        count++;
                    }
                }

                luma[(ty * targetWidth) + tx] = count > 0 ? (byte)(sum / count) : (byte)0;
            }
        }

        return new ThumbnailFrame(sequenceId, window, capturedAt, targetWidth, targetHeight, luma);
    }
}

/// <summary>Classification produced by thumbnail diff evaluation (§5 控制流量).</summary>
public enum ChangeDetectionOutcome
{
    BaselineInitialized = 0,
    NoChange,
    CursorBlinkFiltered,
    LocalAnimationFiltered,
    SignificantVisualChange,
    TargetRegionChanged,
    WindowIdentityChanged,
}

/// <summary>
/// Read-only advisory decision from <see cref="ThumbnailChangeDetector"/> (§5 控制流量).
/// <para>
/// Boundary invariants:
/// - Assists ONLY "when to re-observe" and "whether to cancel a stale pending proposal".
/// - NEVER issues control credentials, NEVER refreshes capability grants, and NEVER calls snapshot tools.
/// - Actual input dispatch is ALWAYS re-verified by WindowDriver.
/// </para>
/// </summary>
public sealed record ChangeDetectionDecision(
    ChangeDetectionOutcome Outcome,
    bool ShouldReobserve,
    bool ShouldCancelPendingProposal,
    double GlobalChangedRatio,
    int GlobalChangedCells,
    double TargetRegionChangedRatio,
    int TargetRegionChangedCells,
    ThumbnailRect? ChangedBoundingBox,
    long EvaluatedSequenceId,
    TimeSpan EvaluationDuration,
    string Reason);

/// <summary>
/// Single-slot latest-only candidate frame buffer (§5 控制流量: 候选画面仅保留最新一张).
/// <para>
/// Older unconsumed candidate frames are overwritten and counted in <see cref="DroppedFrameCount"/>.
/// Completely decoupled from action dispatch, receipts, and stop signals so those are NEVER dropped.
/// </para>
/// </summary>
public sealed class LatestCandidateFrameSlot
{
    private readonly object _gate = new();
    private ThumbnailFrame? _latest;
    private int _submittedCount;
    private int _consumedCount;
    private int _droppedCount;

    public int SubmittedFrameCount
    {
        get { lock (_gate) return _submittedCount; }
    }

    public int ConsumedFrameCount
    {
        get { lock (_gate) return _consumedCount; }
    }

    public int DroppedFrameCount
    {
        get { lock (_gate) return _droppedCount; }
    }

    public bool HasPendingFrame
    {
        get { lock (_gate) return _latest is not null; }
    }

    /// <summary>
    /// Stores <paramref name="frame"/> as the sole pending candidate frame.
    /// Returns <c>true</c> if an older unconsumed candidate frame was overwritten/dropped.
    /// </summary>
    public bool Push(ThumbnailFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_gate)
        {
            _submittedCount++;
            var replaced = _latest is not null;
            if (replaced)
                _droppedCount++;
            _latest = frame;
            return replaced;
        }
    }

    public bool TryTakeLatest(out ThumbnailFrame? frame)
    {
        lock (_gate)
        {
            frame = _latest;
            if (frame is null)
                return false;

            _latest = null;
            _consumedCount++;
            return true;
        }
    }

    public ThumbnailFrame? PeekLatest()
    {
        lock (_gate)
        {
            return _latest;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_latest is not null)
            {
                _droppedCount++;
                _latest = null;
            }
        }
    }
}

/// <summary>
/// Pure-BCL thumbnail diff change detector (§5 控制流量, §6 M4).
/// Filters blinking carets and localized animations outside the active target region, while immediately
/// flagging window identity substitutions, target-region changes, and significant global visual updates.
/// </summary>
public sealed class ThumbnailChangeDetector
{
    private readonly WindowIdentity _boundWindow;
    private readonly ChangeDetectionOptions _options;
    private readonly IRealtimeClock? _clock;

    private ThumbnailFrame? _baselineFrame;
    private ThumbnailFrame? _previousFrame;
    private ThumbnailRect? _lastLocalAnimationBox;
    private int _consecutiveLocalAnimationFrames;

    public ThumbnailChangeDetector(
        WindowIdentity boundWindow,
        ChangeDetectionOptions? options = null,
        IRealtimeClock? clock = null)
    {
        _boundWindow = boundWindow ?? throw new ArgumentNullException(nameof(boundWindow));
        _options = options ?? ChangeDetectionOptions.DefaultEnabled;
        _clock = clock;
    }

    public int EvaluatedFrameCount { get; private set; }
    public int FilteredCursorBlinkCount { get; private set; }
    public int FilteredLocalAnimationCount { get; private set; }
    public int SignificantChangeCount { get; private set; }
    public int TargetRegionChangeCount { get; private set; }
    public int WindowIdentityChangeCount { get; private set; }
    public int ConsecutiveLocalAnimationFrames => _consecutiveLocalAnimationFrames;
    public ThumbnailFrame? CurrentBaseline => _baselineFrame;

    /// <summary>Resets the stable reference frame (e.g. after an authoritative controllable snapshot is acquired).</summary>
    public void ResetBaseline(ThumbnailFrame baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        _baselineFrame = baseline;
        _previousFrame = baseline;
        _lastLocalAnimationBox = null;
        _consecutiveLocalAnimationFrames = 0;
    }

    internal void ClearFrames()
    {
        _baselineFrame = null;
        _previousFrame = null;
    }

    public ChangeDetectionDecision Evaluate(
        ThumbnailFrame candidate,
        ThumbnailRect? activeTargetRegion = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var evalStart = _clock?.Elapsed ?? TimeSpan.Zero;
        EvaluatedFrameCount++;

        // 1. Window identity check has highest priority (§5: 窗口身份变化 → 取消旧提议并重新取可控快照).
        if (!WindowIdentity.SameWindow(_boundWindow, candidate.Window))
        {
            WindowIdentityChangeCount++;
            return new ChangeDetectionDecision(
                ChangeDetectionOutcome.WindowIdentityChanged,
                ShouldReobserve: true,
                ShouldCancelPendingProposal: true,
                GlobalChangedRatio: 1.0,
                GlobalChangedCells: candidate.CellCount,
                TargetRegionChangedRatio: 1.0,
                TargetRegionChangedCells: activeTargetRegion?.Area ?? candidate.CellCount,
                ChangedBoundingBox: new ThumbnailRect(0, 0, candidate.Width, candidate.Height),
                EvaluatedSequenceId: candidate.SequenceId,
                EvaluationDuration: ElapsedSince(evalStart),
                Reason: "window_identity_changed");
        }

        // 2. First valid frame establishes stable reference baseline without triggering re-observation.
        if (_baselineFrame is null)
        {
            _baselineFrame = candidate;
            _previousFrame = candidate;
            return new ChangeDetectionDecision(
                ChangeDetectionOutcome.BaselineInitialized,
                ShouldReobserve: false,
                ShouldCancelPendingProposal: false,
                GlobalChangedRatio: 0,
                GlobalChangedCells: 0,
                TargetRegionChangedRatio: 0,
                TargetRegionChangedCells: 0,
                ChangedBoundingBox: null,
                EvaluatedSequenceId: candidate.SequenceId,
                EvaluationDuration: ElapsedSince(evalStart),
                Reason: "baseline_initialized");
        }

        // 3. Thumbnail dimension mismatch means window geometry changed materially.
        if (candidate.Width != _baselineFrame.Width || candidate.Height != _baselineFrame.Height)
        {
            _baselineFrame = candidate;
            _previousFrame = candidate;
            _lastLocalAnimationBox = null;
            _consecutiveLocalAnimationFrames = 0;

            if (activeTargetRegion is { Width: > 0, Height: > 0 })
            {
                TargetRegionChangeCount++;
                return new ChangeDetectionDecision(
                    ChangeDetectionOutcome.TargetRegionChanged,
                    ShouldReobserve: true,
                    ShouldCancelPendingProposal: true,
                    GlobalChangedRatio: 1.0,
                    GlobalChangedCells: candidate.CellCount,
                    TargetRegionChangedRatio: 1.0,
                    TargetRegionChangedCells: activeTargetRegion.Value.Area,
                    ChangedBoundingBox: new ThumbnailRect(0, 0, candidate.Width, candidate.Height),
                    EvaluatedSequenceId: candidate.SequenceId,
                    EvaluationDuration: ElapsedSince(evalStart),
                    Reason: "thumbnail_dimensions_changed_with_active_target");
            }

            SignificantChangeCount++;
            return new ChangeDetectionDecision(
                ChangeDetectionOutcome.SignificantVisualChange,
                ShouldReobserve: true,
                ShouldCancelPendingProposal: false,
                GlobalChangedRatio: 1.0,
                GlobalChangedCells: candidate.CellCount,
                TargetRegionChangedRatio: 0,
                TargetRegionChangedCells: 0,
                ChangedBoundingBox: new ThumbnailRect(0, 0, candidate.Width, candidate.Height),
                EvaluatedSequenceId: candidate.SequenceId,
                EvaluationDuration: ElapsedSince(evalStart),
                Reason: "thumbnail_dimensions_changed");
        }

        var width = candidate.Width;
        var height = candidate.Height;
        var totalCells = candidate.CellCount;
        var baseSpan = _baselineFrame.LumaSpan;
        var candSpan = candidate.LumaSpan;
        var deltaThreshold = Math.Max(0, _options.PixelDeltaThreshold);

        ThumbnailRect? clampedTarget = activeTargetRegion is { Width: > 0, Height: > 0 } rawRect
            ? rawRect.ClampTo(width, height)
            : null;

        var changedCells = 0;
        var targetTotalCells = clampedTarget?.Area ?? 0;
        var targetChangedCells = 0;
        var minX = width;
        var minY = height;
        var maxX = -1;
        var maxY = -1;

        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * width;
            for (var x = 0; x < width; x++)
            {
                var idx = rowOffset + x;
                var diff = Math.Abs(candSpan[idx] - baseSpan[idx]);
                if (diff <= deltaThreshold)
                    continue;

                changedCells++;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;

                if (clampedTarget.HasValue && clampedTarget.Value.Contains(x, y))
                    targetChangedCells++;
            }
        }

        if (changedCells == 0)
        {
            _previousFrame = candidate;
            _consecutiveLocalAnimationFrames = 0;
            return new ChangeDetectionDecision(
                ChangeDetectionOutcome.NoChange,
                ShouldReobserve: false,
                ShouldCancelPendingProposal: false,
                GlobalChangedRatio: 0,
                GlobalChangedCells: 0,
                TargetRegionChangedRatio: 0,
                TargetRegionChangedCells: 0,
                ChangedBoundingBox: null,
                EvaluatedSequenceId: candidate.SequenceId,
                EvaluationDuration: ElapsedSince(evalStart),
                Reason: "no_pixel_delta_above_threshold");
        }

        var bbox = new ThumbnailRect(minX, minY, (maxX - minX) + 1, (maxY - minY) + 1);
        var globalRatio = (double)changedCells / totalCells;
        var bboxAreaRatio = (double)bbox.Area / totalCells;
        var targetRatio = targetTotalCells > 0 ? (double)targetChangedCells / targetTotalCells : 0.0;

        // 4. Cursor blink / tiny caret flicker filter:
        //    Tiny cell count (<= MaxCursorBlinkCells) and tiny area ratio (<= MaxCursorBlinkAreaRatio),
        //    confined to a small caret bounding box, without tripping a multi-cell target-region shift.
        var isTinyCaret = changedCells <= _options.MaxCursorBlinkCells
            && globalRatio <= _options.MaxCursorBlinkAreaRatio
            && bbox.Area <= Math.Max(_options.MaxCursorBlinkCells * 2, 4);

        var targetTriggered = clampedTarget.HasValue
            && targetChangedCells >= _options.MinTargetRegionChangedCells
            && targetRatio >= _options.TargetRegionChangeRatioThreshold;

        if (isTinyCaret && !targetTriggered)
        {
            // Keep _baselineFrame stable so repeated A -> B -> A caret blinks stay suppressed.
            _previousFrame = candidate;
            FilteredCursorBlinkCount++;
            return new ChangeDetectionDecision(
                ChangeDetectionOutcome.CursorBlinkFiltered,
                ShouldReobserve: false,
                ShouldCancelPendingProposal: false,
                GlobalChangedRatio: globalRatio,
                GlobalChangedCells: changedCells,
                TargetRegionChangedRatio: targetRatio,
                TargetRegionChangedCells: targetChangedCells,
                ChangedBoundingBox: bbox,
                EvaluatedSequenceId: candidate.SequenceId,
                EvaluationDuration: ElapsedSince(evalStart),
                Reason: "cursor_blink_or_tiny_jitter_filtered");
        }

        // 5. Target region change check (takes priority over local animation filter when target is affected).
        if (targetTriggered)
        {
            _baselineFrame = candidate;
            _previousFrame = candidate;
            _lastLocalAnimationBox = null;
            _consecutiveLocalAnimationFrames = 0;
            TargetRegionChangeCount++;
            return new ChangeDetectionDecision(
                ChangeDetectionOutcome.TargetRegionChanged,
                ShouldReobserve: true,
                ShouldCancelPendingProposal: true,
                GlobalChangedRatio: globalRatio,
                GlobalChangedCells: changedCells,
                TargetRegionChangedRatio: targetRatio,
                TargetRegionChangedCells: targetChangedCells,
                ChangedBoundingBox: bbox,
                EvaluatedSequenceId: candidate.SequenceId,
                EvaluationDuration: ElapsedSince(evalStart),
                Reason: "target_region_changed");
        }

        // 6. Local animation filter (spinner, status-bar clock, badge pulse, corner marquee outside target region):
        //    Spatially localized change box (<= MaxLocalAnimationAreaRatio) below global significance threshold.
        if (globalRatio < _options.SignificantGlobalChangeRatio
            && bboxAreaRatio <= _options.MaxLocalAnimationAreaRatio)
        {
            // Keep _baselineFrame stable so sustained animation frames in the same local box remain filtered.
            _previousFrame = candidate;
            _consecutiveLocalAnimationFrames = _lastLocalAnimationBox.HasValue && _lastLocalAnimationBox.Value.Intersects(bbox)
                ? _consecutiveLocalAnimationFrames + 1
                : 1;
            _lastLocalAnimationBox = bbox;
            FilteredLocalAnimationCount++;
            return new ChangeDetectionDecision(
                ChangeDetectionOutcome.LocalAnimationFiltered,
                ShouldReobserve: false,
                ShouldCancelPendingProposal: false,
                GlobalChangedRatio: globalRatio,
                GlobalChangedCells: changedCells,
                TargetRegionChangedRatio: targetRatio,
                TargetRegionChangedCells: targetChangedCells,
                ChangedBoundingBox: bbox,
                EvaluatedSequenceId: candidate.SequenceId,
                EvaluationDuration: ElapsedSince(evalStart),
                Reason: "local_animation_outside_target_filtered");
        }

        // 7. Significant global visual change (e.g. page scroll, dialog open, view switch).
        _baselineFrame = candidate;
        _previousFrame = candidate;
        _lastLocalAnimationBox = null;
        _consecutiveLocalAnimationFrames = 0;
        SignificantChangeCount++;
        return new ChangeDetectionDecision(
            ChangeDetectionOutcome.SignificantVisualChange,
            ShouldReobserve: true,
            ShouldCancelPendingProposal: false,
            GlobalChangedRatio: globalRatio,
            GlobalChangedCells: changedCells,
            TargetRegionChangedRatio: targetRatio,
            TargetRegionChangedCells: targetChangedCells,
            ChangedBoundingBox: bbox,
            EvaluatedSequenceId: candidate.SequenceId,
            EvaluationDuration: ElapsedSince(evalStart),
            Reason: "significant_visual_change");
    }

    private TimeSpan ElapsedSince(TimeSpan start) =>
        _clock is null ? TimeSpan.Zero : (_clock.Elapsed - start);
}

/// <summary>
/// Result of evaluating a monitoring/re-check tick without invoking snapshot tools or refreshing grants.
/// </summary>
public sealed record ChangeAssistedPollStepResult(
    bool ChangeDetectionEnabled,
    bool ShouldReobserve,
    ChangeDetectionDecision? Decision,
    int DroppedCandidateFrames,
    string Reason);

/// <summary>Structured bottleneck stage record using M0 monotonic clock methodology (§5, §7).</summary>
public sealed record BottleneckStageMetrics(
    string StageName,
    string MeasurementScope,
    int SampleCount,
    double P50Ms,
    double P95Ms,
    double MeanMs,
    string Notes);

/// <summary>Per-mode metrics collected over the same test suite for A/B evaluation (§6 M4).</summary>
public sealed record ChangeDetectionComparisonMetrics(
    string ModeName,
    int TotalTasks,
    int SucceededTasks,
    int TotalObservations,
    int TotalModelRequests,
    int TotalOutboundImages,
    long TotalOutboundImageBytes,
    int TotalActionDispatches,
    int PreventedStaleDispatches,
    int DroppedCandidateFrames,
    int FilteredCursorBlinks,
    int FilteredLocalAnimations,
    double MeanLatencyMs,
    double P50LatencyMs,
    double P95LatencyMs)
{
    public double SuccessRate => TotalTasks > 0 ? (double)SucceededTasks / TotalTasks : 0.0;
}

/// <summary>Head-to-head A/B comparison between M3 On-Demand Observation and M4 Change-Detection-Assisted mode.</summary>
public sealed record ChangeDetectionAbComparison(
    string WorkloadName,
    ChangeDetectionComparisonMetrics OnDemandBaseline,
    ChangeDetectionComparisonMetrics ChangeDetectionAssisted)
{
    public int ModelRequestDelta => ChangeDetectionAssisted.TotalModelRequests - OnDemandBaseline.TotalModelRequests;
    public int OutboundImageDelta => ChangeDetectionAssisted.TotalOutboundImages - OnDemandBaseline.TotalOutboundImages;
    public int ObservationDelta => ChangeDetectionAssisted.TotalObservations - OnDemandBaseline.TotalObservations;
    public double MeanLatencyDeltaMs => ChangeDetectionAssisted.MeanLatencyMs - OnDemandBaseline.MeanLatencyMs;
    public bool ReliabilityNonRegressed => ChangeDetectionAssisted.SuccessRate >= OnDemandBaseline.SuccessRate;
}
