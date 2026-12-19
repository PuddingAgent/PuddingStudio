namespace PuddingRealtimeAgent;

/// <summary>
/// Monotonic and wall-clock abstraction owned by the component so tests can replay timings
/// deterministically with a virtual clock (no wall-clock dependency inside the component).
/// </summary>
public interface IRealtimeClock
{
    DateTimeOffset UtcNow { get; }

    /// <summary>Monotonic elapsed duration since an arbitrary fixed origin for latency accounting.</summary>
    TimeSpan Elapsed { get; }
}

/// <summary>Immutable identity of a single Windows top-level window.</summary>
public sealed record WindowIdentity(long Handle, int Pid, DateTimeOffset StartedUtc, int ThreadId)
{
    public bool IsValid => Handle > 0 && Pid > 0 && ThreadId > 0;

    public static bool SameWindow(WindowIdentity? a, WindowIdentity? b) =>
        a is not null
        && b is not null
        && a.Handle == b.Handle
        && a.Pid == b.Pid
        && a.StartedUtc == b.StartedUtc
        && a.ThreadId == b.ThreadId;
}

/// <summary>Run-scoped session identity bound before any observation or control action.</summary>
public sealed record SessionBinding(
    string WorkspaceId,
    string SessionId,
    string AgentInstanceId,
    string RunId,
    WindowIdentity Window,
    bool IsSubAgent = false)
{
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(WorkspaceId)
        && !string.IsNullOrWhiteSpace(SessionId)
        && !string.IsNullOrWhiteSpace(AgentInstanceId)
        && !string.IsNullOrWhiteSpace(RunId)
        && Window.IsValid;
}

/// <summary>Fine-grained permissions separating local window reading, image capture, control, and cloud egress.</summary>
[Flags]
public enum RealtimeCapabilities
{
    None = 0,
    ReadControls = 1 << 0,
    CaptureWindowImage = 1 << 1,
    ControlWindow = 1 << 2,
    SendTextToCloud = 1 << 3,
    SendImageToCloud = 1 << 4,
    CloudSpeechToText = 1 << 5,

    LocalControlOnly = ReadControls | ControlWindow,
    FullWithVisionCloud = ReadControls | CaptureWindowImage | ControlWindow | SendTextToCloud | SendImageToCloud,
}

/// <summary>Time-limited capability grant bound to a single run and window (default 3 minutes).</summary>
public sealed record CapabilityGrant(
    string GrantId,
    RealtimeCapabilities Capabilities,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc)
{
    public bool IsExpired(DateTimeOffset nowUtc) => nowUtc >= ExpiresAtUtc;

    public bool HasRequired(RealtimeCapabilities required) => (Capabilities & required) == required;
}

/// <summary>Single UIA-style control observed inside the selected window.</summary>
public sealed record ObservedControl(
    string Ref,
    string Name,
    string ControlType,
    IReadOnlyList<string> Actions,
    string? State = null,
    string? Value = null,
    string? ParentRef = null,
    int? ScrollOffset = null,
    int? ScrollMax = null,
    bool IsProtected = false,
    bool IsSensitive = false)
{
    public bool SupportsAction(string action) =>
        Actions.Any(a => string.Equals(a, action, StringComparison.OrdinalIgnoreCase));

    public bool IsAtScrollBottom =>
        ScrollOffset.HasValue && ScrollMax.HasValue && ScrollOffset.Value >= ScrollMax.Value;

    public bool IsAtScrollTop =>
        ScrollOffset.HasValue && ScrollOffset.Value <= 0;
}

/// <summary>Candidate clickable/scrollable numbered target on a visual-only window capture.</summary>
public sealed record VisualTarget(int TargetId, int X, int Y, string? Label = null);

/// <summary>Visual frame captured from the selected window (never full desktop).</summary>
public sealed record VisualFrame(
    bool CanPoint,
    int Width,
    int Height,
    int ImageByteCount,
    int GuideImageByteCount,
    IReadOnlyList<VisualTarget> Targets,
    bool IsSensitiveBlocked = false)
{
    public int TotalOutboundImages => (ImageByteCount > 0 ? 1 : 0) + (GuideImageByteCount > 0 ? 1 : 0);

    public long TotalOutboundBytes => (long)Math.Max(0, ImageByteCount) + Math.Max(0, GuideImageByteCount);

    public bool HasTarget(int targetId) => Targets.Any(t => t.TargetId == targetId);

    public bool IsInBounds(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height;
}

/// <summary>Single window observation snapshot. Control snapshots are single-use and expire (default 45 s).</summary>
public sealed record WindowSnapshot(
    string SnapshotId,
    WindowIdentity Window,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    bool IsControl,
    bool IsVisualOnly,
    bool IsIncomplete,
    IReadOnlyList<ObservedControl> Controls,
    VisualFrame? Visual = null,
    string? FirstVisibleItem = null,
    string? ActivePopupTitle = null)
{
    public bool IsExpired(DateTimeOffset nowUtc) => nowUtc >= ExpiresAtUtc;
}

public enum WindowObservationErrorKind
{
    None = 0,
    PermissionDenied,
    PermissionExpired,
    WindowReplaced,
    ScreenLocked,
    Disconnected,
    Timeout,
    Unavailable,
    VisualNotAllowed,
    SensitiveRegionBlocked,
}

public sealed record WindowObservationRequest(
    SessionBinding Binding,
    bool Control,
    bool VisualOnly,
    bool IncludeImage,
    int IntentVersion,
    string Reason);

public sealed record WindowObservationResult(
    WindowSnapshot? Snapshot,
    WindowObservationErrorKind ErrorKind = WindowObservationErrorKind.None,
    string? ErrorMessage = null,
    WindowIdentity? ObservedWindow = null)
{
    public bool IsSuccess => Snapshot is not null && ErrorKind == WindowObservationErrorKind.None;

    public static WindowObservationResult Ok(WindowSnapshot snapshot) => new(snapshot);

    public static WindowObservationResult Fail(
        WindowObservationErrorKind errorKind,
        string message,
        WindowIdentity? observedWindow = null) =>
        new(null, errorKind, message, observedWindow);
}

/// <summary>Port for observing a single bound window (control tree or visual-only frame).</summary>
public interface IWindowObserver
{
    Task<WindowObservationResult> ObserveAsync(WindowObservationRequest request, CancellationToken ct);
}

/// <summary>Lease preventing concurrent writes to the same window from normal agent loop and realtime session.</summary>
public interface IWindowWriteLease : IDisposable
{
    long WindowHandle { get; }
    string OwnerRunId { get; }
}

/// <summary>Mutual exclusion port enforcing single-writer semantics per window handle.</summary>
public interface IWindowWriteLock
{
    Task<IWindowWriteLease?> TryAcquireAsync(long windowHandle, string runId, CancellationToken ct);
}
