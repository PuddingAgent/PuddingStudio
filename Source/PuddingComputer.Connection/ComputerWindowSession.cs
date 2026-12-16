using Pudding.Contracts.Computer;

namespace PuddingComputer.Connection;

public sealed record WindowObservation(string? SnapshotId, string? Error, string? Availability = null,
    ControlRow[]? Rows = null, bool Incomplete = false, bool Delta = false, string[]? Removed = null,
    byte[]? Image = null, int Width = 0, int Height = 0, string? ImageError = null,
    WindowImageTarget[]? Targets = null, byte[]? Marked = null);

/// <summary>Grants and observations are local to one run. Only the latest observation can authorize a mutation.</summary>
public sealed class ComputerWindowSession(IComputerWorker worker, TimeProvider clock)
{
    private sealed record WindowSessionKey(ComputerPrincipal Owner, long Handle);
    private sealed record WindowSessionEntry(ComputerGrant Grant, WindowStamp Window, string Snapshot, DateTimeOffset Expires,
        ObservedControl[] Controls, bool Complete, bool Consumed, bool VisualGrant, WindowImageMap? Map);
    private readonly SemaphoreSlim _queue = new(1);
    private readonly Dictionary<WindowSessionKey, WindowSessionEntry> _entries = [];
    private static string Token() => Guid.NewGuid().ToString("N");

    private static bool Valid(ComputerPrincipal owner) => !string.IsNullOrWhiteSpace(owner.RunId)
        && !string.IsNullOrWhiteSpace(owner.ChatSessionId) && !string.IsNullOrWhiteSpace(owner.AgentInstanceId)
        && !string.IsNullOrWhiteSpace(owner.WorkspaceId);

    public async Task<WindowObservation> ObserveAsync(ComputerPrincipal owner, long handle, bool control,
        bool image, bool diff, CancellationToken ct, bool visual = false)
    {
        if (!Valid(owner) || handle <= 0) return new(null, "missing_window_or_run");
        image |= visual;
        await _queue.WaitAsync(ct);
        try
        {
            var now = clock.GetUtcNow();
            var key = new WindowSessionKey(owner, handle);
            foreach (var old in _entries.Where(x => x.Value.Grant.ExpiresAtUtc <= now).Select(x => x.Key).ToArray())
                _entries.Remove(old);
            _entries.Remove(key, out var previous);
            var scope = ComputerScope.ReadTree | (image ? ComputerScope.CaptureWindow : 0)
                | (control ? ComputerScope.UiaWrite | ComputerScope.NativeInput : 0);
            if (previous is not null && ((previous.Grant.Scope & scope) != scope ||
                visual && control && !previous.VisualGrant)) previous = null;
            var reply = await worker.SendAsync(new(handle, scope, previous?.Window,
                Expires: previous?.Grant.ExpiresAtUtc, Visual: visual), ct);
            ct.ThrowIfCancellationRequested();
            if (reply.Completion != ComputerCompletion.Verified || reply.Window is not { } window ||
                window.Handle != handle || reply.Controls is not { Length: <= 2000 } rows ||
                previous is not null && !SameWindow(previous.Window, window))
                return new(null, reply.Error ?? "invalid_window_response");
            now = clock.GetUtcNow();
            var grant = previous?.Grant ?? new ComputerGrant(Token(), owner, [new ComputerWindowId(Token())],
                [], scope, false, now.AddMinutes(3), 1, null);
            if (grant.ExpiresAtUtc <= now) return new(null, "permission_expired");
            var map = visual && reply.Png is { Length: > 0 } && reply.Map is { } candidate &&
                candidate.Frame.Width == reply.Width && candidate.Frame.Height == reply.Height ? candidate : null;
            var entry = new WindowSessionEntry(grant, window, Token(), now.AddSeconds(45), visual ? [] : rows,
                !visual && !reply.Incomplete, !control, previous?.VisualGrant ?? (visual && control), control ? map : null);
            if (rows.DistinctBy(c => c.Row.Ref).Count() != rows.Length) return new(null, "ambiguous_control");
            if (_entries.Count >= 16) _entries.Remove(_entries.MinBy(x => x.Value.Expires).Key);
            _entries.Add(key, entry);
            var visible = entry.Controls;
            string[] removed = [];
            bool delta = false;
            if (diff && entry.Complete && previous is { Complete: true } && previous.Window == window &&
                previous.Controls.All(c => c.RuntimeId is not null) && rows.All(c => c.RuntimeId is not null))
            {
                var before = previous.Controls.ToDictionary(c => c.Row.Ref);
                var changes = rows.Where(c => !before.TryGetValue(c.Row.Ref, out var old)
                    || old.Fingerprint != c.Fingerprint || old.Row.Parent != c.Row.Parent).ToArray();
                var missing = before.Keys.Except(rows.Select(c => c.Row.Ref)).ToArray();
                if (changes.Length + missing.Length < rows.Length)
                {
                    delta = true;
                    visible = changes;
                    removed = missing;
                }
            }
            return new(entry.Snapshot, null, reply.Availability, visible.Select(c => c.Row).ToArray(),
                reply.Incomplete, delta, removed, reply.Png, reply.Width, reply.Height, reply.ImageError,
                map?.Targets, visual ? reply.Marked : null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new(null, "observation_worker_timeout: Window inspection timed out. Stop and check whether the application is responsive."); }
        catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested)
        { return new(null, "observation_worker_failed"); }
        finally { _queue.Release(); }
    }

    public async Task<WorkerReply> ActAsync(ComputerPrincipal owner, string snapshot, string reference,
        string action, string? text, CancellationToken ct, int? targetId = null, int? imageX = null, int? imageY = null)
    {
        bool visual = action is "image_click" or "image_scroll_down" or "image_scroll_up";
        if (visual && !string.IsNullOrWhiteSpace(reference) ||
            !visual && (targetId.HasValue || imageX.HasValue || imageY.HasValue))
            return WorkerReply.Block("choose_control_or_image");
        if (!Valid(owner) || string.IsNullOrWhiteSpace(snapshot) || !visual && string.IsNullOrWhiteSpace(reference))
            return WorkerReply.Block("missing_snapshot_or_run");
        if ((action is "set_value" or "message_type") != (text is not null)
            || text?.Length > 4000 || text?.Contains('\0') == true || action == "message_type" && text == "")
            return WorkerReply.Block("invalid_text");
        await _queue.WaitAsync(ct);
        try
        {
            var pair = _entries.FirstOrDefault(x => x.Key.Owner == owner && x.Value.Snapshot == snapshot);
            var entry = pair.Value;
            var now = clock.GetUtcNow();
            if (entry is null || entry.Consumed || now >= entry.Expires || now >= entry.Grant.ExpiresAtUtc)
                return WorkerReply.Block("refresh_control_snapshot");
            var required = visual ? ComputerScope.CaptureWindow | ComputerScope.NativeInput :
                action is "message_click" or "message_type" ? ComputerScope.NativeInput : ComputerScope.UiaWrite;
            if (!entry.Grant.Scope.HasFlag(required)) return WorkerReply.Block("unsupported_control_action");
            WindowImagePoint? point = null;
            ObservedControl? target = null;
            if (visual)
            {
                point = entry.Map?.Resolve(targetId, imageX, imageY);
                if (!entry.VisualGrant || point is null) return WorkerReply.Block("invalid_image_target");
            }
            else
            {
                target = entry.Controls.SingleOrDefault(c => c.Row.Ref == reference);
                if (target?.RuntimeId is not { Length: > 0 } || !target.Row.Actions.Contains(action))
                    return WorkerReply.Block("unsupported_control_action");
            }
            ct.ThrowIfCancellationRequested();
            // Invalidate other callers' credentials too. Retain old rows solely as a diff baseline.
            foreach (var item in _entries.Where(e => e.Key.Handle == pair.Key.Handle).ToArray())
                _entries[item.Key] = item.Value with { Consumed = true };
            var deadline = entry.Expires < entry.Grant.ExpiresAtUtc ? entry.Expires : entry.Grant.ExpiresAtUtc;
            try
            {
                return await worker.SendAsync(new(pair.Key.Handle, required, entry.Window, action, text,
                    target, deadline, visual, point), ct);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            { return new(ComputerCompletion.Unknown, "worker_lost_after_submission"); }
        }
        finally { _queue.Release(); }
    }

    public static bool SameWindow(WindowStamp a, WindowStamp b) =>
        a.Handle == b.Handle && a.Pid == b.Pid && a.Started == b.Started && a.Thread == b.Thread;
}
