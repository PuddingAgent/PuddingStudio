using System.Runtime.CompilerServices;
using PuddingRealtimeAgent;

namespace PuddingRealtimeAgentTests;

/// <summary>Deterministic virtual clock advancing both UTC wall time and monotonic elapsed time.</summary>
internal sealed class VirtualRealtimeClock : IRealtimeClock
{
    private DateTimeOffset _utcNow;
    private TimeSpan _elapsed;

    public VirtualRealtimeClock(DateTimeOffset? startUtc = null)
    {
        _utcNow = startUtc ?? new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
        _elapsed = TimeSpan.Zero;
    }

    public DateTimeOffset UtcNow => _utcNow;
    public TimeSpan Elapsed => _elapsed;

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delta), "Virtual clock cannot move backwards.");
        _utcNow += delta;
        _elapsed += delta;
    }
}

/// <summary>In-memory synthetic window and mock executor used for M0/M1 deterministic replay.</summary>
internal sealed class SyntheticWindowSimulator : IWindowObserver, IWindowActionExecutor
{
    private readonly VirtualRealtimeClock _clock;
    private int _snapshotSeq;

    public WindowIdentity ActiveWindow { get; set; }
    public List<ObservedControl> Controls { get; set; } = [];
    public string? FirstVisibleItem { get; set; }
    public bool IsIncomplete { get; set; }
    public VisualFrame? VisualFrame { get; set; }
    public TimeSpan SnapshotTtl { get; set; } = TimeSpan.FromSeconds(45);
    public WindowObservationErrorKind? ForcedObservationError { get; set; }
    public string? ForcedObservationErrorMessage { get; set; }

    public int ObserveCount { get; private set; }
    public int VisualObserveCount { get; private set; }
    public int ExecuteCallCount { get; private set; }
    public List<ActionProposal> ExecutedProposals { get; } = [];
    public List<string> WrittenValues { get; } = [];
    public bool WasSubmitted { get; private set; }

    public Func<WindowSnapshot, ActionProposal, CancellationToken, Task<ActionExecutionReceipt>>? CustomExecutor { get; set; }
    public Action<WindowObservationRequest>? OnObserve { get; set; }

    public SyntheticWindowSimulator(VirtualRealtimeClock clock, WindowIdentity window)
    {
        _clock = clock;
        ActiveWindow = window;
    }

    public Task<WindowObservationResult> ObserveAsync(WindowObservationRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObserveCount++;
        if (request.VisualOnly) VisualObserveCount++;
        OnObserve?.Invoke(request);

        if (ForcedObservationError is { } err && err != WindowObservationErrorKind.None)
        {
            return Task.FromResult(WindowObservationResult.Fail(
                err,
                ForcedObservationErrorMessage ?? err.ToString(),
                ActiveWindow));
        }

        _clock.Advance(TimeSpan.FromMilliseconds(15));
        var snapshotId = $"s{++_snapshotSeq}";
        var snap = new WindowSnapshot(
            SnapshotId: snapshotId,
            Window: ActiveWindow,
            CapturedAtUtc: _clock.UtcNow,
            ExpiresAtUtc: _clock.UtcNow + SnapshotTtl,
            IsControl: request.Control,
            IsVisualOnly: request.VisualOnly,
            IsIncomplete: IsIncomplete,
            Controls: request.VisualOnly ? [] : Controls.ToArray(),
            Visual: request.VisualOnly ? VisualFrame : null,
            FirstVisibleItem: FirstVisibleItem);

        return Task.FromResult(WindowObservationResult.Ok(snap));
    }

    public async Task<ActionExecutionReceipt> ExecuteAsync(
        SessionBinding binding,
        WindowSnapshot snapshot,
        ActionProposal proposal,
        CancellationToken ct)
    {
        ExecuteCallCount++;
        ExecutedProposals.Add(proposal);
        if (proposal.IsWriteAction && proposal.Text is not null)
            WrittenValues.Add(proposal.Text);

        if (CustomExecutor is not null)
            return await CustomExecutor(snapshot, proposal, ct);

        _clock.Advance(TimeSpan.FromMilliseconds(20));

        if (proposal.IsVisualAction)
        {
            // Apply simulated visual click on dense toolbar target_id=1 -> opens filter panel; target_id=2 -> wrong adjacent row.
            if (proposal.TargetId == 1 || (proposal.ImageX is >= 100 and <= 140 && proposal.ImageY is >= 20 and <= 50))
            {
                Controls.Add(new ObservedControl("r_filter_panel", "过滤面板", "Pane", ["close"], State: "open"));
                return new ActionExecutionReceipt(proposal.ActionId, ActionExecutionCompletion.Verified, HasSideEffect: true, ObservedChange: true);
            }

            if (proposal.TargetId == 2)
            {
                Controls.Add(new ObservedControl("r_adjacent", "相邻按钮", "Button", ["invoke"], State: "selected"));
                return new ActionExecutionReceipt(proposal.ActionId, ActionExecutionCompletion.Verified, HasSideEffect: true, ObservedChange: true);
            }

            return new ActionExecutionReceipt(proposal.ActionId, ActionExecutionCompletion.Dispatched, HasSideEffect: false, ObservedChange: false);
        }

        var idx = Controls.FindIndex(c => string.Equals(c.Ref, proposal.ElementRef, StringComparison.Ordinal));
        if (idx < 0)
            return new ActionExecutionReceipt(proposal.ActionId, ActionExecutionCompletion.Blocked, "control_missing", HasSideEffect: false);

        var ctrl = Controls[idx];
        switch (proposal.Action.ToLowerInvariant())
        {
            case "scroll_down":
                var nextDown = Math.Min(ctrl.ScrollMax ?? 100, (ctrl.ScrollOffset ?? 0) + 25);
                Controls[idx] = ctrl with { ScrollOffset = nextDown };
                FirstVisibleItem = $"Row-{nextDown}";
                return new ActionExecutionReceipt(proposal.ActionId, ActionExecutionCompletion.Verified, HasSideEffect: true, ObservedChange: true);

            case "scroll_up":
                var nextUp = Math.Max(0, (ctrl.ScrollOffset ?? 0) - 25);
                Controls[idx] = ctrl with { ScrollOffset = nextUp };
                FirstVisibleItem = $"Row-{nextUp}";
                return new ActionExecutionReceipt(proposal.ActionId, ActionExecutionCompletion.Verified, HasSideEffect: true, ObservedChange: true);

            case "expand":
                Controls[idx] = ctrl with { State = "expanded" };
                if (string.Equals(ctrl.Name, "设置", StringComparison.Ordinal)
                    && !Controls.Any(c => c.Name == "显示"))
                {
                    Controls.Add(new ObservedControl("r_display", "显示", "TreeItem", ["select", "invoke"], State: "visible", ParentRef: ctrl.Ref));
                }
                return new ActionExecutionReceipt(proposal.ActionId, ActionExecutionCompletion.Verified, HasSideEffect: true, ObservedChange: true);

            case "set_value":
                Controls[idx] = ctrl with { Value = proposal.Text };
                return new ActionExecutionReceipt(proposal.ActionId, ActionExecutionCompletion.Verified, HasSideEffect: true, ObservedChange: true);

            case "invoke":
                if (ctrl.Name.Contains("搜索", StringComparison.Ordinal) || ctrl.Name.Contains("提交", StringComparison.Ordinal))
                    WasSubmitted = true;
                Controls[idx] = ctrl with { State = "submitted" };
                return new ActionExecutionReceipt(proposal.ActionId, ActionExecutionCompletion.Verified, HasSideEffect: true, ObservedChange: true);

            default:
                return new ActionExecutionReceipt(proposal.ActionId, ActionExecutionCompletion.Blocked, "unsupported_action", HasSideEffect: false);
        }
    }
}

/// <summary>Scripted streaming planner allowing tests to inject latency, stale versions, malformed proposals, or multi-writes.</summary>
internal sealed class ScriptedPlanner : IRealtimePlanner
{
    private readonly Func<PlannerRequest, CancellationToken, IAsyncEnumerable<PlannerStreamEvent>> _handler;

    public int CallCount { get; private set; }
    public List<PlannerRequest> Requests { get; } = [];

    public ScriptedPlanner(Func<PlannerRequest, CancellationToken, IAsyncEnumerable<PlannerStreamEvent>>? handler = null)
    {
        _handler = handler ?? EmptyStream;
    }

    public async IAsyncEnumerable<PlannerStreamEvent> PlanAsync(
        PlannerRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        CallCount++;
        Requests.Add(request);
        await foreach (var evt in _handler(request, ct).WithCancellation(ct))
        {
            yield return evt;
        }
    }

    private static async IAsyncEnumerable<PlannerStreamEvent> EmptyStream(
        PlannerRequest _,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        yield break;
    }

    public static async IAsyncEnumerable<PlannerStreamEvent> YieldEvents(
        params PlannerStreamEvent[] events)
    {
        foreach (var e in events)
        {
            await Task.Yield();
            yield return e;
        }
    }
}

internal sealed class ScriptedApprovalGate : IActionApprovalGate
{
    private readonly Func<ApprovalRequest, CancellationToken, Task<ApprovalOutcome>> _handler;
    public int CallCount { get; private set; }

    public ScriptedApprovalGate(Func<ApprovalRequest, CancellationToken, Task<ApprovalOutcome>> handler)
    {
        _handler = handler;
    }

    public Task<ApprovalOutcome> ConfirmAsync(ApprovalRequest request, CancellationToken ct)
    {
        CallCount++;
        return _handler(request, ct);
    }
}

internal sealed class FakeWindowWriteLock : IWindowWriteLock
{
    public bool AllowAcquire { get; set; } = true;
    public int AcquireAttempts { get; private set; }
    public int ActiveLeases { get; private set; }

    public Task<IWindowWriteLease?> TryAcquireAsync(long windowHandle, string runId, CancellationToken ct)
    {
        AcquireAttempts++;
        if (!AllowAcquire || ActiveLeases > 0)
            return Task.FromResult<IWindowWriteLease?>(null);

        ActiveLeases++;
        IWindowWriteLease lease = new FakeWindowWriteLease(this, windowHandle, runId);
        return Task.FromResult<IWindowWriteLease?>(lease);
    }

    private sealed class FakeWindowWriteLease(FakeWindowWriteLock owner, long handle, string runId) : IWindowWriteLease
    {
        private bool _disposed;
        public long WindowHandle => handle;
        public string OwnerRunId => runId;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner.ActiveLeases--;
        }
    }
}

internal static class TestFixtures
{
    public static WindowIdentity DefaultWindow() =>
        new(Handle: 0x1A2B3C, Pid: 4242, StartedUtc: new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero), ThreadId: 88);

    public static SessionBinding DefaultBinding(WindowIdentity? window = null, bool isSubAgent = false, string runId = "run-001") =>
        new("default", "chat-001", "agent-001", runId, window ?? DefaultWindow(), isSubAgent);

    public static CapabilityGrant DefaultGrant(
        VirtualRealtimeClock clock,
        RealtimeCapabilities capabilities = RealtimeCapabilities.FullWithVisionCloud,
        TimeSpan? ttl = null) =>
        new("grant-001", capabilities, clock.UtcNow, clock.UtcNow + (ttl ?? TimeSpan.FromMinutes(3)));

    public static async IAsyncEnumerable<SpeechStreamEvent> ToAsyncSpeech(params SpeechStreamEvent[] events)
    {
        foreach (var evt in events)
        {
            await Task.Yield();
            yield return evt;
        }
    }
}
