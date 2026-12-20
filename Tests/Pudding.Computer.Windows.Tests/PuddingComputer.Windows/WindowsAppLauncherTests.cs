using PuddingComputer.Windows;

namespace PuddingComputer.WindowsTests;

[TestClass]
[TestCategory("Component.PuddingComputer.Windows")]
public sealed class WindowsAppLauncherTests
{
    [TestMethod]
    [DataRow("calculator", "calc.exe")]
    [DataRow("character_map", "charmap.exe")]
    [DataRow("calc.exe", null)]
    [DataRow("calculator --args", null)]
    [DataRow("../character_map", null)]
    [DataRow("https://example.org", null)]
    [DataRow(null, null)]
    public void OnlyKnownSystemApplications(string? app, string? expected) =>
        Assert.AreEqual(expected, WindowsAppLauncher.SystemFile(app));

    private static WindowInfo Window(int handle, int pid) =>
        new(handle, "ApplicationFrameWindow", "计算器", new(0, 0, 200, 200), pid, true, false);

    [TestMethod]
    public void DoesNotReuseOldFramesOrMatchByTitle()
    {
        var found = WindowsAppLauncher.FindNew([Window(1, 55), Window(2, 56), Window(3, 55),
            Window(4, 55) with { IsMinimized = true }, Window(5, 55) with { IsVisible = false },
            Window(6, 55) with { ClassName = "Windows.UI.Core.CoreWindow" }],
            [1], w => w.ProcessId == 55 ? 101 : null);
        Assert.HasCount(1, found);
        Assert.AreEqual((nint)3, found[0].Window.Handle);
        Assert.AreEqual(101, found[0].AppPid);
    }

    [TestMethod]
    public void ConcurrentCandidatesRemainAmbiguous()
    {
        var found = WindowsAppLauncher.FindNew([Window(1, 55), Window(2, 55)], [], w => (int)w.Handle + 50);
        Assert.HasCount(2, found);
    }
}
