using System.Runtime.InteropServices;
using Pudding.Contracts.Computer;
using PuddingComputer.Windows;

namespace PuddingComputer.Worker;

/// <summary>Explicit background delivery only. Never bring a window forward or switch to global input.</summary>
internal static class WindowMessages
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MessagePoint { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref MessagePoint point);
    [DllImport("user32.dll")] private static extern nint ChildWindowFromPointEx(nint hwnd, MessagePoint point, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    private static extern bool Post(nint hwnd, uint msg, nuint key, nint value);

    private static bool Belongs(nint hwnd, DesktopWindowState window) =>
        hwnd != 0 && WindowsWindowManager.RootOf(hwnd) == (nint)window.Handle &&
        GetWindowThreadProcessId(hwnd, out var pid) != 0 && pid == window.ProcessId;

    internal static ComputerCompletion Click(DesktopWindowState window, PhysicalRect box, Func<bool> valid)
    {
        if (box.Width <= 0 || box.Height <= 0) return ComputerCompletion.Blocked;
        return AtPoint(window, checked(box.X + box.Width / 2), checked(box.Y + box.Height / 2), "image_click", valid);
    }

    internal static ComputerCompletion AtPoint(DesktopWindowState window, int x, int y, string action, Func<bool> valid)
    {
        if (action is not ("image_click" or "image_scroll_up" or "image_scroll_down") ||
            !PuddingComputer.Connection.WindowImageMap.Inside(window.ClientBounds, x, y))
            return ComputerCompletion.Blocked;
        var screen = new MessagePoint { X = x, Y = y };
        nint hwnd = (nint)window.Handle;
        for (var depth = 0; depth < 16; depth++)
        {
            var point = screen;
            if (!Belongs(hwnd, window) || !ScreenToClient(hwnd, ref point)) return ComputerCompletion.Blocked;
            var child = ChildWindowFromPointEx(hwnd, point, 7); // Skip invisible, disabled and transparent children.
            if (child == 0) return ComputerCompletion.Blocked;
            if (child != hwnd) { hwnd = child; continue; }
            if (point.X is < 0 or > short.MaxValue || point.Y is < 0 or > short.MaxValue || !valid() || !Belongs(hwnd, window))
                return ComputerCompletion.Blocked;
            if (action != "image_click")
            {
                if (x is < short.MinValue or > short.MaxValue || y is < short.MinValue or > short.MaxValue)
                    return ComputerCompletion.Blocked;
                // WM_MOUSEWHEEL uses signed screen coordinates, unlike WM_LBUTTONDOWN.
                nuint delta = action == "image_scroll_up" ? 120u : 0xff88u;
                return Post(hwnd, 0x020a, delta << 16, (x & 0xffff) | (y << 16))
                    ? ComputerCompletion.Dispatched : ComputerCompletion.Blocked;
            }
            var position = point.X | (point.Y << 16);
            if (!Post(hwnd, 0x0201, 1, position)) return ComputerCompletion.Blocked;
            return Post(hwnd, 0x0202, 0, position) ? ComputerCompletion.Dispatched : ComputerCompletion.Unknown;
        }
        return ComputerCompletion.Blocked;
    }

    internal static ComputerCompletion Type(DesktopWindowState window, string? text, Func<bool> valid)
    {
        var recipient = (nint)window.Focus;
        if (string.IsNullOrEmpty(text) || text.Length > 4000 || text.Any(char.IsControl) || !Belongs(recipient, window))
            return ComputerCompletion.Blocked;
        for (int i = 0; i < text.Length; i++)
        {
            if (!valid() || !Belongs(recipient, window) || !Post(recipient, 0x0102, text[i], 1))
                return i == 0 ? ComputerCompletion.Blocked : ComputerCompletion.Unknown;
        }
        return ComputerCompletion.Dispatched;
    }
}
