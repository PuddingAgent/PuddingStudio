using System.Diagnostics;
using OpenCvSharp;
using Pudding.Contracts.Computer;

namespace PuddingComputer.Windows;

public sealed record DesktopGesture(string Action, int? TargetId = null, ImagePoint? Point = null,
    string? Keys = null, string? Text = null, int HoldMs = 0)
{
    public void Validate()
    {
        if (HoldMs is < 0 or > WindowsDesktopInput.MaxHoldMs ||
            (HoldMs != 0 && Action is not ("click" or "right_click" or "key")))
            throw new ArgumentException("Invalid hold_ms for this action.");
        if (Action is "click" or "right_click" or "double_click")
        {
            if ((TargetId is null) == (Point is null) || TargetId is <= 0 || Keys != null || Text != null ||
                Point is { } p && (!double.IsFinite(p.X) || !double.IsFinite(p.Y)))
                throw new ArgumentException("Choose one target_id or one image point for a click.");
            return;
        }
        if (TargetId != null || Point != null) throw new ArgumentException("Only clicks accept a target.");
        switch (Action)
        {
            case "wait" when Keys == null && Text == null: return;
            case "type" when Keys == null && Text is { Length: >= 1 and <= 4000 }: return;
            case "key" when Text == null && !string.IsNullOrWhiteSpace(Keys):
                if (HoldMs > 0) WindowsDesktopInput.ValidateHeldKey(Keys);
                else WindowsDesktopInput.ValidateChord(Keys);
                return;
            default: throw new ArgumentException("Use click, right_click, double_click, key + keys, type + text, or wait.");
        }
    }
}

public sealed record DesktopStepResult(DesktopInputResult? Input, DesktopObservation? Observation,
    string Feedback, int Samples, long ElapsedMs, string? Error = null);

public sealed partial class ComputerDesktopSession
{
    /// <summary>Consume one observation, send at most one gesture, then return one fresh observation.
    /// The native input lease never spans the polling interval.</summary>
    public DesktopStepResult Step(string owner, string observationId, DesktopGesture gesture,
        int waitMs = 1500, int settleMs = 200, CancellationToken ct = default)
    {
        gesture.Validate();
        if (waitMs is < 100 or > 30000 || settleMs is < 50 or > 3000 || settleMs > waitMs)
            throw new ArgumentException("Use wait_ms=100..30000 and settle_ms=50..3000 no greater than wait_ms.");
        var timer = Stopwatch.StartNew();
        DesktopInputResult? input = null;
        int samples = 0;
        DesktopStepResult Stop(string error) => new(input, null, "unavailable", samples, timer.ElapsedMilliseconds, error);
        DesktopObservationEntry source;
        uint? tick;
        ct.ThrowIfCancellationRequested();
        using var dpi = WindowsDpiEnforcer.EnterPhysicalCoordinates();
        using (var lease = DesktopDispatchLock.TryEnter())
        {
            if (lease is null) return Stop("desktop_busy");
            lock (WindowsDesktopInput.Gate)
            {
                if (!_observations.TryGetValue(observationId, out var entry) || entry.Owner != owner)
                    return Stop("observation_missing_or_wrong_owner");
                source = entry;
                var previous = entry.Observation;
                var expected = previous.Window;
                var window = Input.Inspect(expected.Handle);
                var stale = ValidateObservation(previous, window, DateTimeOffset.UtcNow);
                if (stale != null) return Stop(stale);
                if (entry.Layout != Layout(WindowsMonitorEnumerator.Enumerate())) return Stop("display_layout_changed");
                if (!window.HasNativeFocus || window.Focus != expected.Focus) return Stop("focus_changed");
                if (entry.InputTick is null || DesktopInputGap.LastTick() != entry.InputTick) return Stop("desktop_input_changed");
                ct.ThrowIfCancellationRequested();
                if (gesture.Action is "key" or "type" or "wait")
                {
                    _observations.Remove(observationId);
                    if (gesture.Action == "key") input = Input.Key(window.Handle, gesture.Keys!, ct, gesture.HoldMs);
                    if (gesture.Action == "type") input = Input.TypeText(window.Handle, gesture.Text!, ct);
                }
                else
                {
                    input = ClickObservation(owner, observationId, gesture.TargetId, gesture.Point, steps: 5,
                        button: gesture.Action == "right_click" ? "right" : "left",
                        clicks: gesture.Action == "double_click" ? 2 : 1, ct: ct, holdMs: gesture.HoldMs);
                }
                if (input?.Receipt.MayHaveSideEffects == true) Invalidate(owner, window.Handle);
                if (input != null && input.Receipt.Completion is not (ComputerCompletion.Dispatched or ComputerCompletion.Verified))
                    return Stop(input.Receipt.ErrorCode ?? "input_uncertain");
                tick = DesktopInputGap.LastTick();
            }
        }

        try
        {
            var old = source.Observation;
            var bounds = old.Geometry.SourceRect;
            var target = old.Window;
            var crop = new PhysicalRect(bounds.X - target.ClientBounds.X, bounds.Y - target.ClientBounds.Y,
                bounds.Width, bounds.Height);
            using var original = Cv2.ImDecode(source.SourcePng, ImreadModes.Color);
            var gate = new DesktopFrameGate(original, settleMs);
            var wait = Stopwatch.StartNew();
            bool settled = false;
            while (wait.ElapsedMilliseconds < waitMs)
            {
                var delay = Math.Clamp(waitMs - (int)wait.ElapsedMilliseconds, 1, Math.Min(150, settleMs));
                if (ct.WaitHandle.WaitOne(delay)) ct.ThrowIfCancellationRequested();
                Guard();
                using var capture = Sample(target, bounds);
                using var preview = capture.ToBgr();
                samples++;
                if (gate.Update(preview, wait.ElapsedMilliseconds)) { settled = true; break; }
            }
            lock (WindowsDesktopInput.Gate)
            {
                Guard();
                var next = Observe(owner, target.Handle, source.MaxEdge, source.MaxCandidates, crop);
                var nextEntry = _observations[next.ObservationId];
                if (ValidateWindow(target, next.Window) != null || source.Layout != nextEntry.Layout ||
                    next.Geometry != old.Geometry || !next.Window.HasNativeFocus || DesktopInputGap.LastTick() != tick)
                {
                    _observations.Remove(next.ObservationId);
                    return Stop("window_or_input_changed");
                }
                using var final = Cv2.ImDecode(nextEntry.SourcePng, ImreadModes.Color);
                var quiet = gate.Update(final, wait.ElapsedMilliseconds);
                var feedback = settled && quiet ? "changed_settled" : gate.Changed ? "changing" : "unchanged";
                return new(input, next, feedback, samples, timer.ElapsedMilliseconds);
            }

            void Guard()
            {
                ct.ThrowIfCancellationRequested();
                if (tick is null || DesktopInputGap.LastTick() != tick)
                    throw new InvalidOperationException("desktop_input_changed");
                var current = Input.Inspect(target.Handle);
                if (!current.HasNativeFocus || ValidateWindow(target, current) != null)
                    throw new InvalidOperationException("window_or_focus_changed");
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Preserve the receipt even if the app closed its window after accepting input.
            return Stop(error.Message);
        }
    }
}
