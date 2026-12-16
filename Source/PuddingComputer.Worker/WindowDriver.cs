using System.Diagnostics;
using System.Runtime.InteropServices;
using Pudding.Contracts.Computer;
using PuddingComputer.Connection;
using PuddingComputer.UIAutomation;
using PuddingComputer.Windows;

namespace PuddingComputer.Worker;

internal sealed class WindowDriver
{
    private readonly WindowsDesktopInput _input = new();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint parent, string text, string caption, uint flags);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);

    private static bool Interactive()
    {
        var desktop = OpenInputDesktop(0, false, 0x0100);
        if (desktop == 0) return false;
        CloseDesktop(desktop);
        return true;
    }

    private static WindowStamp Stamp(DesktopWindowState s) =>
        new(s.Handle, s.ProcessId, s.ProcessStartTimeUtcTicks, s.ThreadId, s.Bounds, s.Dpi);

    private static bool Consent(WindowStamp target, ComputerScope scope)
    {
        var window = WindowsWindowManager.Describe((nint)target.Handle);
        if (window is null || window.ProcessId != target.Pid) return false;
        using var app = Process.GetProcessById(target.Pid);
        var title = new string(window.Title.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) !=
            System.Globalization.UnicodeCategory.Format).Take(90).ToArray());
        var image = scope.HasFlag(ComputerScope.CaptureWindow) ? "、截取窗口图像" : "";
        var actions = scope.HasFlag(ComputerScope.UiaWrite) ? "、操作控件和发送窗口消息" : "";
        return MessageBoxW(0, $"允许本轮智能体读取控件{image}{actions}吗？\n授权仅限以下窗口，最长 3 分钟。\n\n{app.ProcessName}（进程 {target.Pid}）\n「{title}」",
            "PuddingStudio · 确认窗口访问", 0x4 | 0x100 | 0x30 | 0x40000) == 6; // Yes/No, default No.
    }

    internal WorkerReply Execute(WorkerRequest request, CancellationToken ct)
    {
        if (request.Handle <= 0 || !Interactive()) return WorkerReply.Block("desktop_unavailable");
        var window = _input.Inspect(request.Handle);
        var stamp = Stamp(window);
        if (!window.Visible || window.Minimized || stamp.Started <= 0 || stamp.Pid == Environment.ProcessId)
            return WorkerReply.Block("window_unavailable");
        if (WindowAccess.Check(stamp.Pid) is { } denial) return WorkerReply.Block(denial);
        if (request.Approved is { } approved && (!ComputerWindowSession.SameWindow(approved, stamp) ||
            request.Expires is null || request.Expires <= DateTimeOffset.UtcNow))
            return WorkerReply.Block("permission_expired");
        if (request.Action is not null)
            return Act(request, stamp, ct);
        if (!request.Scope.HasFlag(ComputerScope.ReadTree)) return WorkerReply.Block("read_not_allowed");
        if (request.Approved is null && !Consent(stamp, request.Scope)) return WorkerReply.Block("window_access_denied");
        ct.ThrowIfCancellationRequested();
        if (!Current(stamp, request)) return WorkerReply.Block("window_changed");
        using var inspector = new FlaUiInspector();
        var tree = inspector.Capture((nint)stamp.Handle, new UiaCaptureOptions(14, 500, TimeSpan.FromSeconds(6)));
        var rows = ControlProjection.Project(tree.Nodes);
        byte[]? png = null;
        int width = 0, height = 0;
        string? imageError = null;
        if (request.Scope.HasFlag(ComputerScope.CaptureWindow))
        {
            try
            {
                (png, width, height) = WindowCapture.Capture((nint)stamp.Handle, ct).GetAwaiter().GetResult();
            }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
            { imageError = error is UnauthorizedAccessException ? "window_capture_denied" : "window_capture_unavailable"; }
        }
        if (!Current(stamp, request)) return WorkerReply.Block("window_changed");
        return new(ComputerCompletion.Verified, Window: stamp, Controls: rows,
            Incomplete: tree.Incomplete || tree.Availability is UiaAvailability.Unavailable or UiaAvailability.TimedOut,
            Availability: tree.Availability.ToString(), Png: png, Width: width, Height: height, ImageError: imageError);
    }

    private bool Current(WindowStamp stamp, WorkerRequest request)
    {
        var now = _input.Inspect(stamp.Handle);
        return now.Visible && !now.Minimized && Stamp(now) == stamp && Interactive()
            && (request.Expires is null || DateTimeOffset.UtcNow < request.Expires);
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
