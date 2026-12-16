using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PuddingComputer.Windows;

public sealed record AppLaunchResult(string App, bool Started, long? Handle = null,
    int? ProcessId = null, int? AppProcessId = null, string? Title = null,
    bool HasNativeFocus = false, string? Error = null);

/// <summary>Starts one known system app and returns only a new, unambiguous window.</summary>
public static class WindowsAppLauncher
{
    private const string CalculatorFamily = "Microsoft.WindowsCalculator_8wekyb3d8bbwe";
    internal static string? SystemFile(string? app) => app switch
    {
        "calculator" => "calc.exe",
        "character_map" => "charmap.exe",
        _ => null
    };

    public static AppLaunchResult Launch(string app, WindowsDesktopInput input, CancellationToken ct)
    {
        if (SystemFile(app) is not { } file) return new(app, false, Error: "unsupported_app");
        var path = Path.Combine(Environment.SystemDirectory, file);
        if (!File.Exists(path)) return new(app, false, Error: "app_not_installed");
        if (!DesktopInputGap.Wait(ct)) return new(app, false, Error: "user_active");
        var existing = WindowsWindowManager.EnumerateTopLevel().Select(w => w.Handle).ToHashSet();
        ct.ThrowIfCancellationRequested();
        if (InteractiveDesktop.BlockReason() is { } reason) return new(app, false, Error: reason);
        using var process = Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory
        });
        if (process is null) return new(app, false, Error: "launch_failed");

        var timer = Stopwatch.StartNew();
        (nint Handle, int Host, int App)? last = null;
        while (timer.Elapsed < TimeSpan.FromSeconds(12))
        {
            if (ct.WaitHandle.WaitOne(120)) ct.ThrowIfCancellationRequested();
            if (InteractiveDesktop.BlockReason() is { } blocked) return new(app, true, Error: blocked);
            var candidates = FindNew(WindowsWindowManager.EnumerateTopLevel(), existing,
                w => Identify(w, process, app));
            if (candidates.Length > 1) return new(app, true, Error: "ambiguous_new_windows");
            if (candidates.Length == 0) { last = null; continue; }
            var (window, appPid) = candidates[0];
            var identity = (window.Handle, window.ProcessId, appPid);
            if (identity != last) { last = identity; continue; }

            // Activation and input are separate. Never send a test key to discover focus.
            try
            {
                var state = input.Inspect(window.Handle);
                if (state.ProcessId != window.ProcessId) return new(app, true, Error: "window_changed");
                if (!state.HasNativeFocus)
                {
                    var activation = input.Focus(window.Handle, ct: ct);
                    state = activation.After ?? activation.Before ?? state;
                }
                var current = WindowsWindowManager.Describe(window.Handle);
                if (current is null || current.ProcessId != window.ProcessId || state.ProcessId != window.ProcessId ||
                    Identify(current, process, app) != appPid)
                    return new(app, true, Error: "window_changed");
                return new(app, true, state.Handle, state.ProcessId, appPid, current.Title, state.HasNativeFocus);
            }
            catch (Exception ex) when (ex is ArgumentException or Win32Exception &&
                WindowsWindowManager.RootOf(window.Handle) != window.Handle)
            {
                // A packaged app can reparent its window during startup. Poll again, never start twice.
                last = null;
            }
        }
        return new(app, true, Error: "new_window_not_found");
    }

    internal static (WindowInfo Window, int AppPid)[] FindNew(IEnumerable<WindowInfo> windows,
        HashSet<nint> existing, Func<WindowInfo, int?> identify) =>
        windows.Where(w => !existing.Contains(w.Handle) && w.IsVisible && !w.IsMinimized &&
                           w.ClassName != "Windows.UI.Core.CoreWindow" && !string.IsNullOrWhiteSpace(w.Title))
            .Select(w => (Window: w, Pid: identify(w))).Where(x => x.Pid is > 0)
            .Select(x => (x.Window, x.Pid!.Value)).ToArray();

    private static int? Identify(WindowInfo window, Process started, string app)
    {
        if (WindowsWindowManager.RootOf(window.Handle) != window.Handle) return null;
        if (window.ProcessId == started.Id && !started.HasExited) return started.Id;
        if (app != "calculator") return null;
        if (IsCalculator(window.ProcessId)) return window.ProcessId;
        if (window.ClassName != "ApplicationFrameWindow") return null;

        // Packaged Calculator may have a different PID inside ApplicationFrameHost.
        int? result = null;
        EnumChildWindows(window.Handle, (child, _) =>
        {
            GetWindowThreadProcessId(child, out int pid);
            if (pid == window.ProcessId || !IsCalculator(pid)) return true;
            result = pid;
            return false;
        }, 0);
        return result;
    }

    private static bool IsCalculator(int pid)
    {
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid) return false;
        var family = new StringBuilder(128);
        var size = family.Capacity;
        return GetPackageFamilyName(process, ref size, family) == 0 &&
               string.Equals(family.ToString(), CalculatorFamily, StringComparison.OrdinalIgnoreCase);
    }

    private delegate bool WindowCallback(nint window, nint data);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, WindowCallback callback, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int processId);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref int length, StringBuilder name);
}
