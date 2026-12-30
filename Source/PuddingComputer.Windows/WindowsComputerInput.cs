using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingCode.Tools;
using Pudding.Contracts.Computer;

namespace PuddingComputer.Windows;

public sealed class WindowsComputerInput(ComputerDesktopSession desktop) : IComputerInput
{
    private static readonly object ToolGate = new();
    public ComputerInputResult Execute(ComputerInputArgs args, ComputerInputOwner context, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return Fail("Computer input requires Windows.");
        var action = args.Action?.Trim().ToLowerInvariant();
        if (ValidateInput(action, args) is { } invalid) return invalid;
        lock (ToolGate)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                if (InteractiveDesktop.BlockReason() is { } reason) return Fail(reason);
                using var lease = DesktopDispatchLock.TryEnter();
                if (lease is null) return Fail("Desktop busy. Wait for the current window operation to finish.");
                ct.ThrowIfCancellationRequested();
                using var dpi = WindowsDpiEnforcer.EnterPhysicalCoordinates();
                return Execute(action, args, context, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // Do not turn exceptions after a native call into a safe-to-retry assertion.
                return new ComputerInputResult { Success = false, ExitCode = 1,
                    Error = ex.GetType().Name + ": " + ex.Message, Status = "unknown",
                    Output = Json(new { completion = "unknown", mayHaveSideEffects = true, safeToRetry = false,
                        error = ex.Message, nativeError = ex is Win32Exception native ? (int?)native.NativeErrorCode : null,
                        next = "Inspect target state before retrying; access denied may require matching desktop/session/integrity." }) };
            }
        }
    }

    private static ComputerInputResult? ValidateInput(string? action, ComputerInputArgs args)
    {
        if (args.HoldMs is < 0 or > WindowsDesktopInput.MaxHoldMs ||
            (args.HoldMs != 0 && action is not ("click" or "right_click" or "key")))
            return Fail("hold_ms=1..1000 is for click, right_click or a single key only.");
        if (action == "key")
        {
            if (string.IsNullOrWhiteSpace(args.Keys)) return Fail("Use handle and keys, e.g. keys=Enter.");
            try
            {
                if (args.HoldMs > 0) WindowsDesktopInput.ValidateHeldKey(args.Keys);
                else WindowsDesktopInput.ValidateChord(args.Keys);
            }
            catch (ArgumentException ex) { return Fail(ex.Message); }
        }
        return null;
    }

    private ComputerInputResult Execute(string? action, ComputerInputArgs args, ComputerInputOwner context, CancellationToken ct)
    {
        var owner = Json(new[] { context.WorkspaceId, context.SessionId, context.AgentInstanceId });
        switch (action)
        {
            case "launch":
                if (args.Handle is not null || args.WindowTitle is not null || args.FilePaths is not null ||
                    args.Text is not null || args.Keys is not null || args.ObservationId is not null)
                    return Fail("Use only app=calculator or character_map. No paths, arguments or existing targets.");
                var launch = WindowsAppLauncher.Launch(args.App?.Trim().ToLowerInvariant() ?? "", desktop.Input, ct);
                var ready = launch.Handle is > 0 && launch.Error is null;
                return new ComputerInputResult
                {
                    Success = ready, ExitCode = ready ? 0 : 1,
                    Status = ready ? "verified" : launch.Started ? "unknown" : "blocked",
                    Error = launch.Error,
                    Output = Json(new
                    {
                        launch.App, launch.Started, launch.Handle, launch.ProcessId, launch.AppProcessId,
                        launch.Title, launch.HasNativeFocus, launch.Error, safeToRetry = !launch.Started,
                        next = ready ? launch.HasNativeFocus ? "Use this new handle. Check window and observe before input."
                            : "Use focus with repair_native_focus=true on this new handle. Verify focus before observation and input."
                            : launch.Started ? "Do not launch again. Inspect matching windows; never guess among duplicates."
                            : "Check the app name and interactive desktop."
                    })
                };
            case "clipboard_text": return ClipboardText(args.Text);
            case "clipboard_files": return ClipboardFiles(args.FilePaths);
            case "clipboard_read": return ClipboardRead();
            case "windows": return ComputerInputResult.Ok(Json(WindowsWindowManager.EnumerateTopLevel()
                .Where(w => string.IsNullOrWhiteSpace(args.WindowTitle) ||
                            w.Title.Contains(args.WindowTitle, StringComparison.OrdinalIgnoreCase))
                .Select(w => new { handle = (long)w.Handle, w.Title, w.ClassName, w.ProcessId, w.Bounds, w.IsMinimized })));
        }
        if (action is not ("focus" or "window" or "resolve" or "key" or "type" or "mouse_move" or "click" or "right_click" or "double_click"))
            return Fail("Unknown action. Use windows, focus, window, resolve, key, type, mouse_move, click, right_click, double_click or clipboard_text/files/read.");
        DesktopInputResult result;
        if (args.ObservationId is { Length: > 0 } observationId && action is "click" or "right_click" or "double_click")
        {
            if (args.Handle is not null || args.WindowTitle is not null || args.X is not null || args.Y is not null)
                return Fail("Observation click already identifies its window. Do not mix handle/windowTitle/screen coordinates with observationId.");
            if (args.ImageX.HasValue != args.ImageY.HasValue) return Fail("imageX and imageY must be supplied together.");
            result = desktop.ClickObservation(owner, observationId, args.TargetId,
                args.ImageX is { } x && args.ImageY is { } y ? new ImagePoint(x, y) : null,
                args.Steps, action == "right_click" ? "right" : "left", action == "double_click" ? 2 : 1, ct, args.HoldMs);
        }
        else
        {
            if (args.ObservationId is not null || args.TargetId is not null || args.ImageX is not null || args.ImageY is not null)
                return Fail("observationId and image/target coordinates apply only to an observation click.");
            if (!TryResolveWindow(args.WindowTitle, args.Handle, out var handle, out var failure)) return Fail(failure!);
            if (action == "window") return ComputerInputResult.Ok(Json(desktop.Input.Inspect(handle)));
            if (action == "focus") result = desktop.Input.Focus(handle, args.RepairNativeFocus, ct);
            else if (action == "key") result = desktop.Input.Key(handle, args.Keys!, ct, args.HoldMs);
            else if (action == "type")
            {
                if (string.IsNullOrEmpty(args.Text)) return Fail("type requires text.");
                if (args.InputMode is null or "unicode") result = desktop.Input.TypeText(handle, args.Text, ct);
                else if (args.InputMode == "paste")
                {
                    var chord = string.IsNullOrWhiteSpace(args.Keys) ? "Ctrl+V" : args.Keys;
                    WindowsDesktopInput.ValidateChord(chord);
                    var before = desktop.Input.Inspect(handle);
                    if (!before.HasNativeFocus) return Fail("native_focus_mismatch: focus the target and its editor first.");
                    if (before.TextBlockReason is { } blocked) return Fail(blocked);
                    if (!TrySetClipboardText(args.Text, out var error)) return Fail("Clipboard write failed: " + error);
                    if (ClipboardReadText() != args.Text) return Fail("Clipboard readback unavailable or changed; no paste was dispatched.");
                    result = desktop.Input.Key(handle, chord, ct) with { Action = "type" };
                }
                else return Fail("inputMode must be unicode or paste.");
            }
            else
            {
                ScreenPoint point;
                if (action == "resolve")
                {
                    if (args.ClientX is not { } cx || args.ClientY is not { } cy) return Fail("resolve requires clientX/clientY in physical client pixels.");
                    var window = desktop.Input.Inspect(handle);
                    if (cx < 0 || cy < 0 || cx >= window.ClientBounds.Width || cy >= window.ClientBounds.Height) return Fail("Client point is outside the window.");
                    point = new(window.ClientBounds.X + cx, window.ClientBounds.Y + cy);
                    if (!args.Click) return ComputerInputResult.Ok(Json(new { window, screenPoint = point, coordinateSpace = "physical-screen-pixels" }));
                }
                else
                {
                    if (args.X is not { } x || args.Y is not { } y) return Fail("Raw mouse actions require x/y physical screen pixels and a target handle.");
                    point = new(x, y);
                }
                result = action == "mouse_move" ? desktop.Input.Move(handle, point, args.Steps, ct)
                    : desktop.Input.Click(handle, point, args.Steps, action == "right_click" ? "right" : "left", action == "double_click" ? 2 : 1, ct, args.HoldMs);
            }
        }
        if (result.Receipt.MayHaveSideEffects && result.Before is { } target) desktop.Invalidate(owner, target.Handle);
        var ok = result.Receipt.Completion is ComputerCompletion.Dispatched or ComputerCompletion.Verified;
        return new ComputerInputResult { Success = ok, ExitCode = ok ? 0 : 1,
            Status = result.Receipt.Completion.ToString().ToLowerInvariant(),
            Error = ok ? null : result.Receipt.ErrorCode, Output = Json(result) };
    }

    private static bool TryResolveWindow(string? title, long? handle, out long resolved, out string? error)
    {
        resolved = 0; error = null;
        if (handle is > 0) { resolved = handle.Value; return true; }
        if (string.IsNullOrWhiteSpace(title)) { error = "Specify handle or windowTitle; use action=windows to choose a target."; return false; }
        var matches = WindowsWindowManager.EnumerateTopLevel().Where(w => w.Title.Contains(title, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1) { error = $"Title matched {matches.Length} windows; specify an exact handle."; return false; }
        resolved = matches[0].Handle; return true;
    }

    private static ComputerInputResult Fail(string message) => new() {
        Success = false, ExitCode = 1, Error = message, Status = "blocked",
        Output = Json(new { completion = "blocked", error = message, inputDispatched = false }) };
    private static string Json(object payload) => JsonSerializer.Serialize(payload, JsonOpts);
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private static ComputerInputResult ClipboardText(string? text)
    {
        if (text is null) return Fail("clipboard_text 需要 text。");
        if (!TrySetClipboardText(text, out var error))
            return Fail("写入剪贴板失败：" + error);
        if (!string.Equals(ClipboardReadText(), text, StringComparison.Ordinal))
            return Fail("剪贴板回读不一致；不要假定文本已就绪。");
        return ComputerInputResult.Ok(Json(new
        {
            action = "clipboard_text",
            ok = true,
            chars = text.Length,
            // 回读校验：写完不复核就等于相信"已派发"
            readBackMatches = true,
        }));
    }

    private static ComputerInputResult ClipboardFiles(string[]? paths)
    {
        if (paths is null || paths.Length == 0) return Fail("clipboard_files 需要 filePaths。");
        var missing = paths.Where(p => !File.Exists(p) && !Directory.Exists(p)).ToArray();
        if (missing.Length > 0) return Fail("以下路径不存在：" + string.Join("; ", missing));

        if (!TrySetClipboardFiles(paths, out var error))
            return Fail("写入文件到剪贴板失败：" + error);
        return ComputerInputResult.Ok(Json(new
        {
            action = "clipboard_files",
            ok = true,
            count = paths.Length,
            paths,
        }));
    }

    private static ComputerInputResult ClipboardRead()
    {
        var text = ClipboardReadText();
        return ComputerInputResult.Ok(Json(new
        {
            action = "clipboard_read",
            hasText = text is not null,
            chars = text?.Length ?? 0,
            preview = text is null ? null : (text.Length > 200 ? text[..200] + "…" : text),
        }));
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr data);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr handle);

    private const uint CfUnicodeText = 13;
    private const uint CfHDrop = 15;
    private const uint GmemMoveable = 0x0042;

    private static bool OpenClipboardWithRetry(IntPtr owner)
    {
        // Clipboard observers can briefly hold it after a write. Retry acquisition,
        // never replay a paste or overwrite a changed clipboard during readback.
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (OpenClipboard(owner)) return true;
            Thread.Sleep(20);
        }
        return false;
    }

    // EmptyClipboard needs a real owner for a subsequent SetClipboardData.
    // A message-only STATIC window stays on this synchronous calling thread.
    private sealed class ClipboardOwner : IDisposable
    {
        public IntPtr Handle { get; } = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        public ClipboardOwner() { if (Handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Clipboard owner creation failed."); }
        public void Dispose() => DestroyWindow(Handle);
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);

    private static bool TrySetClipboardText(string text, out string? error)
    {
        using var owner = new ClipboardOwner();
        error = null;
        var bytes = Encoding.Unicode.GetBytes(text + "\0");
        var handle = GlobalAlloc(GmemMoveable, (UIntPtr)bytes.Length);
        if (handle == IntPtr.Zero)
        {
            error = "GlobalAlloc 失败";
            return false;
        }

        var target = GlobalLock(handle);
        if (target == IntPtr.Zero)
        {
            GlobalFree(handle);
            error = "GlobalLock 失败";
            return false;
        }
        Marshal.Copy(bytes, 0, target, bytes.Length);
        GlobalUnlock(handle);

        if (!OpenClipboardWithRetry(owner.Handle))
        {
            GlobalFree(handle);
            error = "OpenClipboard 失败（剪贴板被其他进程占用）";
            return false;
        }

        try
        {
            EmptyClipboard();
            if (SetClipboardData(CfUnicodeText, handle) == IntPtr.Zero)
            {
                GlobalFree(handle);
                error = "SetClipboardData 失败";
                return false;
            }
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static string? ClipboardReadText()
    {
        if (!IsClipboardFormatAvailable(CfUnicodeText)) return null;
        if (!OpenClipboardWithRetry(IntPtr.Zero)) return null;
        try
        {
            var handle = GetClipboardData(CfUnicodeText);
            if (handle == IntPtr.Zero) return null;
            var ptr = GlobalLock(handle);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static bool TrySetClipboardFiles(string[] paths, out string? error)
    {
        using var owner = new ClipboardOwner();
        error = null;

        // DROPFILES 头(20 字节) + 以 \0 分隔且以双 \0 结尾的宽字符路径表
        var list = string.Join("\0", paths) + "\0\0";
        var pathBytes = Encoding.Unicode.GetBytes(list);
        var header = 20;
        var total = header + pathBytes.Length;

        var handle = GlobalAlloc(GmemMoveable, (UIntPtr)total);
        if (handle == IntPtr.Zero)
        {
            error = "GlobalAlloc 失败";
            return false;
        }

        var target = GlobalLock(handle);
        if (target == IntPtr.Zero)
        {
            GlobalFree(handle);
            error = "GlobalLock 失败";
            return false;
        }

        // DROPFILES { pFiles=20, pt={0,0}, fNC=FALSE, fWide=TRUE }
        var buffer = new byte[total];
        BitConverter.GetBytes(header).CopyTo(buffer, 0);
        BitConverter.GetBytes(1).CopyTo(buffer, 16);   // fWide = TRUE
        pathBytes.CopyTo(buffer, header);
        Marshal.Copy(buffer, 0, target, total);
        GlobalUnlock(handle);

        if (!OpenClipboardWithRetry(owner.Handle))
        {
            GlobalFree(handle);
            error = "OpenClipboard 失败（剪贴板被其他进程占用）";
            return false;
        }

        try
        {
            EmptyClipboard();
            if (SetClipboardData(CfHDrop, handle) == IntPtr.Zero)
            {
                GlobalFree(handle);
                error = "SetClipboardData(CF_HDROP) 失败";
                return false;
            }
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }
}
