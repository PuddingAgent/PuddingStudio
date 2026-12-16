using PuddingComputer.Windows;

namespace PuddingComputer.WindowsTests;

[TestClass]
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
}
