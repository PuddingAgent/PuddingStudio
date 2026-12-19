using System.Net.Http.Json;
using System.Runtime.InteropServices;
using PuddingDesktop.Diagnostics;
using PuddingDesktop.Foundation;

namespace PuddingDesktop.Hosting;

/// <summary>
/// M3 Desktop Shell 轻量只读接管上报与全局停止快捷键桥接器（设计方案 §3、§5）。
/// <list type="bullet">
/// <item>严格遵守 <c>EnforceShellBoundary</c>：只通过 loopback HTTP + <c>X-Pudding-Desktop-Token</c> 向 Core 上报，不引用任何 Core/Host/Platform 程序集。</item>
/// <item>过滤逻辑全部委托给可脱 UI 测试的 <see cref="RealtimeShellTakeoverFilter"/>，严格排除 Pudding 自身窗口与注入输入。</item>
/// <item>默认惰性：仅在 Core 就绪且启用目标窗观察或触发全局停止快捷键（Ctrl+Shift+S）时发送只读通知，绝不拦截系统输入、绝不写目标窗口。</item>
/// </list>
/// </summary>
internal sealed class RealtimeDesktopShellMonitor : IAsyncDisposable
{
    private const int HotkeyIdStop = 0x5053; // "PS" (Pudding Stop)
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkS = 0x53;
    private const uint WmHotkey = 0x0312;
    private const uint WmQuit = 0x0012;

    private readonly Func<CancellationToken, Task<string>> _tokenProvider;
    private readonly Func<IReadOnlySet<long>> _puddingWindowHandlesProvider;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly object _stateLock = new();

    private Uri? _coreAddress;
    private long _observedTargetHandle;
    private int _observedTargetPid;
    private uint? _lastObservedTick;
    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private Thread? _hotkeyThread;
    private uint _hotkeyThreadId;
    private int _disposed;

    public RealtimeDesktopShellMonitor(
        Func<CancellationToken, Task<string>> tokenProvider,
        Func<IReadOnlySet<long>> puddingWindowHandlesProvider)
    {
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _puddingWindowHandlesProvider = puddingWindowHandlesProvider ?? throw new ArgumentNullException(nameof(puddingWindowHandlesProvider));
    }

    public bool HotkeyRegistered { get; private set; }

    public void AttachCore(Uri coreAddress)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_stateLock)
        {
            _coreAddress = coreAddress;
            if (_cts is null)
            {
                _cts = new CancellationTokenSource();
                StartHotkeyThread(_cts.Token);
            }
        }
    }

    public void DetachCore()
    {
        CancellationTokenSource? cts;
        uint threadId;
        lock (_stateLock)
        {
            _coreAddress = null;
            _observedTargetHandle = 0;
            _observedTargetPid = 0;
            _lastObservedTick = null;
            cts = _cts;
            _cts = null;
            threadId = _hotkeyThreadId;
            _hotkeyThreadId = 0;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            if (threadId != 0)
                PostThreadMessageW(threadId, WmQuit, nint.Zero, nint.Zero);
            cts.Dispose();
        }
    }

    /// <summary>
    /// 启用针对单个已选目标窗口的轻量只读前台活动观察（排除自身窗口与注入输入）。
    /// 传入 handle &lt;= 0 时停止观察。
    /// </summary>
    public void SetObservedTargetWindow(long targetWindowHandle, int targetWindowPid = 0)
    {
        lock (_stateLock)
        {
            _observedTargetHandle = targetWindowHandle;
            _observedTargetPid = targetWindowPid;
            _lastObservedTick = TryGetLastInputTick();

            if (targetWindowHandle > 0 && _cts is not null && (_pollTask is null || _pollTask.IsCompleted))
            {
                var token = _cts.Token;
                _pollTask = Task.Run(() => PollForegroundTakeoverLoopAsync(token), CancellationToken.None);
            }
        }
    }

    public async Task NotifyGlobalStopAsync(CancellationToken ct = default)
    {
        Uri? core;
        lock (_stateLock) core = _coreAddress;
        if (core is null)
            return;

        try
        {
            var token = await _tokenProvider(ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(core, "/internal/desktop/realtime/stop"));
            req.Headers.TryAddWithoutValidation("X-Pudding-Desktop-Token", token);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DesktopDiagnosticLog.Write("RealtimeShellGlobalStop", ex);
        }
    }

    private async Task PollForegroundTakeoverLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                long targetHandle;
                int targetPid;
                uint? prevTick;
                Uri? core;

                lock (_stateLock)
                {
                    targetHandle = _observedTargetHandle;
                    targetPid = _observedTargetPid;
                    prevTick = _lastObservedTick;
                    core = _coreAddress;
                }

                if (targetHandle <= 0 || core is null)
                    return;

                var tick = TryGetLastInputTick();
                if (!tick.HasValue)
                    continue;

                var fg = GetForegroundWindow();
                var fgHandle = fg.ToInt64();
                _ = GetWindowThreadProcessId(fg, out var fgPid);

                var sample = new RealtimeShellInputSample(
                    WindowHandle: fgHandle,
                    ProcessId: unchecked((int)fgPid),
                    IsInjected: false,
                    IsExecutorOriginated: false,
                    LastInputTick: tick.Value);

                var selfHandles = _puddingWindowHandlesProvider();
                var decision = RealtimeShellTakeoverFilter.Evaluate(
                    targetHandle,
                    targetPid,
                    Environment.ProcessId,
                    selfHandles,
                    sample,
                    prevTick);

                lock (_stateLock)
                    _lastObservedTick = tick.Value;

                if (decision.ShouldReportToCore)
                {
                    await PostTakeoverReportAsync(core, sample, selfHandles, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task PostTakeoverReportAsync(
        Uri core,
        RealtimeShellInputSample sample,
        IReadOnlySet<long> selfHandles,
        CancellationToken ct)
    {
        try
        {
            var token = await _tokenProvider(ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(core, "/internal/desktop/realtime/takeover"));
            req.Headers.TryAddWithoutValidation("X-Pudding-Desktop-Token", token);
            req.Content = JsonContent.Create(new
            {
                windowHandle = sample.WindowHandle,
                processId = sample.ProcessId,
                isInjected = sample.IsInjected,
                isExecutorOriginated = sample.IsExecutorOriginated,
                puddingWindowHandles = selfHandles.ToArray(),
                puddingProcessId = Environment.ProcessId,
                sourceLabel = "desktop_shell_readonly_poll",
            });
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DesktopDiagnosticLog.Write("RealtimeShellTakeoverReport", ex);
        }
    }

    private void StartHotkeyThread(CancellationToken ct)
    {
        _hotkeyThread = new Thread(() =>
        {
            _hotkeyThreadId = GetCurrentThreadId();
            var registered = RegisterHotKey(nint.Zero, HotkeyIdStop, ModControl | ModShift | ModNoRepeat, VkS);
            HotkeyRegistered = registered;
            if (!registered)
                return;

            try
            {
                while (!ct.IsCancellationRequested && GetMessageW(out var msg, nint.Zero, 0, 0) > 0)
                {
                    if (msg.Message == WmHotkey && msg.WParam.ToInt32() == HotkeyIdStop)
                    {
                        _ = NotifyGlobalStopAsync(CancellationToken.None);
                    }
                }
            }
            finally
            {
                UnregisterHotKey(nint.Zero, HotkeyIdStop);
                HotkeyRegistered = false;
            }
        })
        {
            IsBackground = true,
            Name = "PuddingRealtimeStopHotkey",
        };
        _hotkeyThread.Start();
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        DetachCore();
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    private static uint? TryGetLastInputTick()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? info.Tick : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Tick;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMsg
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out NativeMsg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);
}
