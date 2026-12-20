using PuddingComputer.Windows;

namespace PuddingComputer.WindowsTests;

[TestClass]
[TestCategory("Component.PuddingComputer.Windows")]
public sealed class InteractiveDesktopTests
{
    [TestMethod]
    [DataRow(1, 0, 1, null)]
    [DataRow(1, 0, 0, InteractiveDesktop.Locked)]
    [DataRow(1, 0, -1, InteractiveDesktop.Unavailable)]
    [DataRow(1, 4, 1, InteractiveDesktop.Unavailable)]
    [DataRow(2, 0, 1, InteractiveDesktop.Unavailable)]
    public void RequiresKnownActiveUnlockedSession(int level, int state, int flags, string? expected)
    {
        var header = new InteractiveDesktop.SessionHeader { Level = (uint)level, State = state, Flags = flags };
        Assert.AreEqual(expected, InteractiveDesktop.CheckSession(header));
    }

    [TestMethod]
    public void CaptureHonorsCurrentDesktopState()
    {
        var reason = InteractiveDesktop.BlockReason();
        if (reason is null)
        {
            using var pixel = WindowsScreenCapturer.CaptureRegion(new(0, 0, 1, 1));
            Assert.AreEqual(1, pixel.Bounds.Width);
            return;
        }

        var error = Assert.ThrowsExactly<InvalidOperationException>(() =>
            WindowsScreenCapturer.CaptureRegion(new(0, 0, 1, 1)).Dispose());
        Assert.AreEqual(reason, error.Message);
    }
}
