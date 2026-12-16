using System.Diagnostics;
using Pudding.Contracts.Computer;
using PuddingComputer.Connection;
using PuddingComputer.UIAutomation;
using PuddingComputer.Windows;

namespace PuddingComputer.Worker;

internal sealed class WindowDriver
{
    private readonly WindowsDesktopInput _input = new();

    private static WindowStamp Stamp(DesktopWindowState s) =>
        new(s.Handle, s.ProcessId, s.ProcessStartTimeUtcTicks, s.ThreadId, s.Bounds, s.Dpi);

    private static string? Consent(WindowStamp target, ComputerScope scope, bool visual, CancellationToken ct)
    {
        var window = WindowsWindowManager.Describe((nint)target.Handle);
        if (window is null || window.ProcessId != target.Pid) return "window_changed";
        using var app = Process.GetProcessById(target.Pid);
        var title = new string(window.Title.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) !=
            System.Globalization.UnicodeCategory.Format).Take(90).ToArray());
        var image = scope.HasFlag(ComputerScope.CaptureWindow) ? "、截取窗口图像" : "";
        var actions = scope.HasFlag(ComputerScope.UiaWrite) ? "、操作控件和发送窗口消息" : "";
        if (visual && scope.HasFlag(ComputerScope.NativeInput)) actions += "、按窗口截图在后台点击或滚动";
        return WindowConsent.Request(app.ProcessName, target.Pid, title, $"读取控件{image}{actions}", ct);
    }

    internal WorkerReply Execute(WorkerRequest request, CancellationToken ct)
    {
        if (request.Handle <= 0) return WorkerReply.Block("window_unavailable");
        if (InteractiveDesktop.BlockReason() is { } reason) return WorkerReply.Block(reason);
        var window = _input.Inspect(request.Handle);
        var stamp = Stamp(window);
        if (!window.Visible || window.Minimized || stamp.Started <= 0 || stamp.Pid == Environment.ProcessId)
            return WorkerReply.Block("window_unavailable");
        if (WindowAccess.Check(stamp.Pid) is { } denial) return WorkerReply.Block(denial);
        if (request.Approved is { } approved && (!ComputerWindowSession.SameWindow(approved, stamp) ||
            request.Expires is null || request.Expires <= DateTimeOffset.UtcNow))
            return WorkerReply.Block("permission_expired");
        if (request.Action is not null)
            return request.Visual ? ActOnImage(request, stamp, ct) : Act(request, stamp, ct);
        if (request.Visual && !request.Scope.HasFlag(ComputerScope.CaptureWindow))
            return WorkerReply.Block("image_not_allowed");
        if (!request.Scope.HasFlag(ComputerScope.ReadTree)) return WorkerReply.Block("read_not_allowed");
        if (request.Approved is null && Consent(stamp, request.Scope, request.Visual, ct) is { } refusal)
            return WorkerReply.Block(refusal);
        ct.ThrowIfCancellationRequested();
        if (!Current(stamp, request)) return WorkerReply.Block("window_changed");
        using var inspector = new FlaUiInspector();
        var tree = inspector.Capture((nint)stamp.Handle, new UiaCaptureOptions(14, 500, TimeSpan.FromSeconds(6)));
        var rows = ControlProjection.Project(tree.Nodes);
        byte[]? png = null, marked = null;
        WindowImageMap? map = null;
        int width = 0, height = 0;
        string? imageError = null;
        if (request.Scope.HasFlag(ComputerScope.CaptureWindow))
        {
            try
            {
                (png, width, height) = WindowCapture.Capture((nint)stamp.Handle, ct).GetAwaiter().GetResult();
                if (request.Visual)
                {
                    if (WindowVisual.Frame(window, width, height) is { } frame)
                        (map, marked) = WindowVisual.Analyze(png, frame, window.ClientBounds);
                    else imageError = "window_image_geometry_unknown";
                }
            }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
            { imageError = png is not null ? "window_image_mapping_unavailable" :
                error is UnauthorizedAccessException ? "window_capture_denied" : "window_capture_unavailable"; }
        }
        if (!Current(stamp, request)) return WorkerReply.Block("window_changed");
        return new(ComputerCompletion.Verified, Window: stamp, Controls: rows,
            Incomplete: tree.Incomplete || tree.Availability is UiaAvailability.Unavailable or UiaAvailability.TimedOut,
            Availability: tree.Availability.ToString(), Png: png, Width: width, Height: height, ImageError: imageError,
            Map: map, Marked: marked);
    }

    private bool Current(WindowStamp stamp, WorkerRequest request)
    {
        var now = _input.Inspect(stamp.Handle);
        return now.Visible && !now.Minimized && Stamp(now) == stamp && InteractiveDesktop.BlockReason() is null
            && (request.Expires is null || DateTimeOffset.UtcNow < request.Expires);
    }

    private WorkerReply ActOnImage(WorkerRequest request, WindowStamp stamp, CancellationToken ct)
    {
        if (request.Approved != stamp || request.Expires is null || request.Point is not { } point ||
            request.Text is not null || request.Target is not null ||
            request.Scope != (ComputerScope.CaptureWindow | ComputerScope.NativeInput) ||
            request.Action is not ("image_click" or "image_scroll_down" or "image_scroll_up"))
            return WorkerReply.Block("invalid_image_target");
        if (!DesktopInputGap.Wait(ct) || DesktopInputGap.LastTick() is not { } input)
            return WorkerReply.Block("user_active");
        var x = checked(point.Frame.X + point.X);
        var y = checked(point.Frame.Y + point.Y);
        using var inspector = new FlaUiInspector();
        var tree = inspector.Capture((nint)stamp.Handle, new UiaCaptureOptions(14, 500, TimeSpan.FromSeconds(4)));
        if (tree.Nodes.Any(n => n.Protected && WindowImageMap.Inside(n.Bounds, x, y)))
            return WorkerReply.Block("protected_control");
        var state = _input.Inspect(stamp.Handle);
        bool Valid() => !ct.IsCancellationRequested && DesktopInputGap.LastTick() == input &&
            Current(stamp, request) && _input.Inspect(stamp.Handle).ClientBounds == point.Client;
        if (!Valid()) return WorkerReply.Block("window_or_input_changed");
        try
        {
            var (bytes, width, height) = WindowCapture.Capture((nint)stamp.Handle, ct).GetAwaiter().GetResult();
            if (WindowVisual.Frame(state, width, height) is not { } frame ||
                !WindowVisual.Matches(point, frame, state.ClientBounds, bytes))
                return WorkerReply.Block("window_pixels_changed");
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        { return WorkerReply.Block("window_image_unavailable"); }
        var result = WindowMessages.AtPoint(state, x, y, request.Action, Valid);
        return new(result, result switch
        {
            ComputerCompletion.Blocked => "window_or_input_changed",
            ComputerCompletion.Unknown => "dispatch_uncertain",
            _ => null
        });
    }

    private WorkerReply Act(WorkerRequest request, WindowStamp stamp, CancellationToken ct)
    {
        var message = request.Action is "message_click" or "message_type";
        if (request.Approved != stamp || request.Expires is null || request.Target?.RuntimeId is not { Length: > 0 } id ||
            request.Scope != (message ? ComputerScope.NativeInput : ComputerScope.UiaWrite))
            return WorkerReply.Block("invalid_window_target");
        if (!DesktopInputGap.Wait(ct) || DesktopInputGap.LastTick() is not { } input)
            return WorkerReply.Block("user_active");
        using var writer = new UiaValueWriter();
        bool Valid() => !ct.IsCancellationRequested && Current(stamp, request) && DesktopInputGap.LastTick() == input;
        bool Match(UiaNode node) => !node.Protected && node.IsEnabled && !node.IsOffscreen &&
            node.RuntimeId == id && ControlProjection.Fingerprint(node) == request.Target.Fingerprint && Valid();
        ComputerCompletion result;
        if (!message)
            result = writer.Apply((nint)stamp.Handle, id, request.Action!, request.Text, Match);
        else
        {
            var node = writer.InspectCurrent((nint)stamp.Handle, id);
            if (node is null || !Match(node)) return WorkerReply.Block("refresh_control_snapshot");
            var state = _input.Inspect(stamp.Handle);
            result = request.Action == "message_click" ? WindowMessages.Click(state, node.Bounds, Valid)
                : node.HasKeyboardFocus && node.ControlType is "Edit" or "Document"
                    ? WindowMessages.Type(state, request.Text, () => Valid() && _input.Inspect(stamp.Handle).Focus == state.Focus)
                    : ComputerCompletion.Blocked;
        }
        return new(result, result switch
        {
            ComputerCompletion.Blocked => "control_changed_or_unavailable",
            ComputerCompletion.Unknown => "dispatch_uncertain",
            ComputerCompletion.Failed => "value_mismatch",
            _ => null
        });
    }
}
