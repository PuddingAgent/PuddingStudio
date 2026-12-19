namespace PuddingDesktop.Foundation;

/// <summary>
/// Read-only desktop input observation captured by the Desktop Shell for M3 takeover reporting (§5).
/// Contains only non-sensitive metadata (window handle, PID, injected flag, tick); never logs text or keystrokes.
/// </summary>
public sealed record RealtimeShellInputSample(
    long WindowHandle,
    int ProcessId,
    bool IsInjected,
    bool IsExecutorOriginated,
    uint LastInputTick);

public enum RealtimeShellTakeoverDecisionKind
{
    IgnoreNoNewInput = 0,
    IgnoreInjectedOrExecutor,
    IgnorePuddingSelfWindow,
    IgnoreUnrelatedWindow,
    ReportTargetWindowTakeover,
}

public sealed record RealtimeShellTakeoverDecision(
    RealtimeShellTakeoverDecisionKind Kind,
    bool ShouldReportToCore,
    string Reason);

/// <summary>
/// Pure platform-independent filter used by Desktop Shell before posting read-only takeover events to Core.
/// Guarantees Pudding self-window interactions (preview/confirm/stop) and injected/executor inputs NEVER false-trigger takeover.
/// </summary>
public static class RealtimeShellTakeoverFilter
{
    public static RealtimeShellTakeoverDecision Evaluate(
        long targetWindowHandle,
        int targetWindowPid,
        int puddingProcessId,
        IReadOnlySet<long>? puddingWindowHandles,
        RealtimeShellInputSample sample,
        uint? previousInputTick)
    {
        ArgumentNullException.ThrowIfNull(sample);

        if (previousInputTick.HasValue && sample.LastInputTick == previousInputTick.Value)
        {
            return new RealtimeShellTakeoverDecision(
                RealtimeShellTakeoverDecisionKind.IgnoreNoNewInput,
                ShouldReportToCore: false,
                Reason: "no_new_input_tick");
        }

        if (sample.IsInjected || sample.IsExecutorOriginated)
        {
            return new RealtimeShellTakeoverDecision(
                RealtimeShellTakeoverDecisionKind.IgnoreInjectedOrExecutor,
                ShouldReportToCore: false,
                Reason: "injected_or_executor_input_excluded");
        }

        var isSelfHandle = sample.WindowHandle > 0
            && puddingWindowHandles is not null
            && puddingWindowHandles.Contains(sample.WindowHandle)
            && sample.WindowHandle != targetWindowHandle;

        var isSelfPid = puddingProcessId > 0
            && sample.ProcessId == puddingProcessId
            && sample.WindowHandle != targetWindowHandle;

        if (isSelfHandle || isSelfPid)
        {
            return new RealtimeShellTakeoverDecision(
                RealtimeShellTakeoverDecisionKind.IgnorePuddingSelfWindow,
                ShouldReportToCore: false,
                Reason: "pudding_self_window_excluded");
        }

        var matchesTarget = targetWindowHandle > 0
            && sample.WindowHandle == targetWindowHandle
            && (targetWindowPid <= 0 || sample.ProcessId <= 0 || sample.ProcessId == targetWindowPid);

        if (matchesTarget)
        {
            return new RealtimeShellTakeoverDecision(
                RealtimeShellTakeoverDecisionKind.ReportTargetWindowTakeover,
                ShouldReportToCore: true,
                Reason: "target_window_real_user_input");
        }

        return new RealtimeShellTakeoverDecision(
            RealtimeShellTakeoverDecisionKind.IgnoreUnrelatedWindow,
            ShouldReportToCore: false,
            Reason: "unrelated_window_ignored");
    }

    public const string DefaultGlobalStopHotkey = "Ctrl+Shift+S";

    public const string ShellStatusDescription =
        "Desktop Shell 提供全局停止快捷键（Ctrl+Shift+S）与轻量只读前台输入采样（排除注入输入与 Pudding 自身窗口）；" +
        "非前台低级钩子真机验证标为待测，兜底强保证为全局快捷键 + 页面停止按钮。";
}
