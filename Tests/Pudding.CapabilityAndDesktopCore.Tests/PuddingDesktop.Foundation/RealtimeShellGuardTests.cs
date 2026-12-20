using PuddingDesktop.Foundation;
using Xunit;

namespace PuddingDesktop.FoundationTests;

[Trait("Component", "PuddingDesktop.Foundation")]
public sealed class RealtimeShellGuardTests
{
    [Fact]
    public void Filter_DistinguishesTargetWindow_PuddingSelfWindow_UnrelatedWindow_And_InjectedInput()
    {
        const long targetHandle = 1001;
        const int targetPid = 2002;
        const int puddingPid = 3003;
        var puddingHandles = new HashSet<long> { 9001, 9002 };

        // 1. Same tick -> no new input, do not report.
        var unchanged = RealtimeShellTakeoverFilter.Evaluate(
            targetHandle, targetPid, puddingPid, puddingHandles,
            new RealtimeShellInputSample(targetHandle, targetPid, false, false, 500),
            previousInputTick: 500);
        Assert.Equal(RealtimeShellTakeoverDecisionKind.IgnoreNoNewInput, unchanged.Kind);
        Assert.False(unchanged.ShouldReportToCore);

        // 2. Pudding self window (handle match) -> excluded, never false positive.
        var selfByHandle = RealtimeShellTakeoverFilter.Evaluate(
            targetHandle, targetPid, puddingPid, puddingHandles,
            new RealtimeShellInputSample(9001, puddingPid, false, false, 510),
            previousInputTick: 500);
        Assert.Equal(RealtimeShellTakeoverDecisionKind.IgnorePuddingSelfWindow, selfByHandle.Kind);
        Assert.False(selfByHandle.ShouldReportToCore);

        // 3. Pudding self window (same process dialog/popup) -> excluded, never false positive.
        var selfByPid = RealtimeShellTakeoverFilter.Evaluate(
            targetHandle, targetPid, puddingPid, puddingHandles,
            new RealtimeShellInputSample(9888, puddingPid, false, false, 520),
            previousInputTick: 510);
        Assert.Equal(RealtimeShellTakeoverDecisionKind.IgnorePuddingSelfWindow, selfByPid.Kind);
        Assert.False(selfByPid.ShouldReportToCore);

        // 4. Unrelated window -> ignored.
        var unrelated = RealtimeShellTakeoverFilter.Evaluate(
            targetHandle, targetPid, puddingPid, puddingHandles,
            new RealtimeShellInputSample(4444, 5555, false, false, 530),
            previousInputTick: 520);
        Assert.Equal(RealtimeShellTakeoverDecisionKind.IgnoreUnrelatedWindow, unrelated.Kind);
        Assert.False(unrelated.ShouldReportToCore);

        // 5. Injected / executor input on target window -> excluded.
        var injected = RealtimeShellTakeoverFilter.Evaluate(
            targetHandle, targetPid, puddingPid, puddingHandles,
            new RealtimeShellInputSample(targetHandle, targetPid, IsInjected: true, IsExecutorOriginated: false, 540),
            previousInputTick: 530);
        Assert.Equal(RealtimeShellTakeoverDecisionKind.IgnoreInjectedOrExecutor, injected.Kind);
        Assert.False(injected.ShouldReportToCore);

        // 6. Real user input inside target window -> reported to Core for takeover pause.
        var target = RealtimeShellTakeoverFilter.Evaluate(
            targetHandle, targetPid, puddingPid, puddingHandles,
            new RealtimeShellInputSample(targetHandle, targetPid, IsInjected: false, IsExecutorOriginated: false, 550),
            previousInputTick: 540);
        Assert.Equal(RealtimeShellTakeoverDecisionKind.ReportTargetWindowTakeover, target.Kind);
        Assert.True(target.ShouldReportToCore);
    }
}
