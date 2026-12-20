using PuddingComputer.Windows;

namespace PuddingComputer.WindowsTests;

[TestClass]
[TestCategory("Component.PuddingComputer.Windows")]
public sealed class DesktopInputGapTests
{
    [TestMethod]
    public void DoesNotDispatchDuringContinuousActivityOrMissingSample()
    {
        long now = 100;
        Assert.IsFalse(DesktopInputGap.Wait(() => now, () => (uint)now, ms => now += ms, default));
        Assert.AreEqual(3100L, now);
        Assert.IsFalse(DesktopInputGap.Wait(() => now, () => null, _ => Assert.Fail(), default));
    }

    [TestMethod]
    public void WaitsForTheUserToFinishMovingAfterConsent()
    {
        long now = 100;
        Assert.IsTrue(DesktopInputGap.Wait(() => now, () => (uint)Math.Min(now, 1250), ms => now += ms, default));
        Assert.AreEqual(1750L, now);
    }

    [TestMethod]
    public void RechecksAfterDelayAndHandlesWrappingTick()
    {
        long now = (long)uint.MaxValue + 100;
        Assert.IsTrue(DesktopInputGap.Wait(() => now, () => uint.MaxValue - 200, ms => now += ms, default));
        Assert.AreEqual((long)uint.MaxValue + 300, now);
    }

    /// <summary>
    /// M3 PTT release vs DesktopInputGap 500ms quiet-window measurement (§5):
    /// releasing the PTT key/button refreshes GetLastInputInfo() at t=1000ms.
    /// Quantifies exact extra wait across 0/150/350/500/700ms ASR-drain+pre-dispatch elapsed times
    /// and verifies 3000ms timeout blocking under continuous user activity.
    /// </summary>
    [TestMethod]
    public void PttReleaseRefreshesLastInputTick_MeasuresExact500msIdlePenaltyAcrossDrainTimings()
    {
        const long pttReleasedTick = 1000;
        var cases = new (int ElapsedBeforeCheckMs, int ExpectedExtraWaitMs)[]
        {
            (0, 500),
            (150, 350),
            (350, 150),
            (500, 0),
            (700, 0),
        };

        foreach (var (elapsedBeforeCheck, expectedWait) in cases)
        {
            long now = pttReleasedTick + elapsedBeforeCheck;
            long totalWaited = 0;

            var quiet = DesktopInputGap.Wait(
                clock: () => now,
                sample: () => (uint)pttReleasedTick,
                delay: ms =>
                {
                    totalWaited += ms;
                    now += ms;
                },
                ct: default);

            Assert.IsTrue(quiet, $"PTT release + {elapsedBeforeCheck}ms elapsed should pass after {expectedWait}ms quiet wait.");
            Assert.AreEqual(expectedWait, totalWaited, $"Elapsed={elapsedBeforeCheck}ms should incur exactly {expectedWait}ms DesktopInputGap penalty.");
        }

        // Continuous input after PTT release hits the 3000ms DesktopInputGap timeout and returns false (user_active).
        long activeNow = pttReleasedTick + 100;
        long activeWait = 0;
        var activeQuiet = DesktopInputGap.Wait(
            clock: () => activeNow,
            sample: () => (uint)activeNow,
            delay: ms =>
            {
                activeWait += ms;
                activeNow += ms;
            },
            ct: default);

        Assert.IsFalse(activeQuiet);
        Assert.AreEqual(3000L, activeWait);
    }
}
