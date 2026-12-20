using OpenCvSharp;
using PuddingComputer.Windows;

namespace PuddingComputer.WindowsTests;

[TestClass]
[TestCategory("Component.PuddingComputer.Windows")]
public sealed class DesktopStepTests
{
    [TestMethod]
    public void QuietUnchangedAndTransientFramesDoNotSatisfyChange()
    {
        using var original = new Mat(200, 320, MatType.CV_8UC3, Scalar.Black);
        using var frame = original.Clone();
        var gate = new DesktopFrameGate(original, 200);
        Assert.IsFalse(gate.Update(original, 5000));
        Cv2.Rectangle(frame, new Rect(0, 0, 1, 1), Scalar.White, -1);
        Assert.IsFalse(gate.Update(frame, 5100));
        Assert.IsFalse(gate.Changed);
        Cv2.Rectangle(frame, new Rect(20, 40, 60, 30), Scalar.White, -1);
        Assert.IsFalse(gate.Update(frame, 5200));
        Assert.IsTrue(gate.Changed);
        Assert.IsFalse(gate.Update(original, 5400));
        Assert.IsFalse(gate.Changed);
        Assert.IsFalse(gate.Update(frame, 5600));
        Assert.IsFalse(gate.Update(frame, 5799));
        Assert.IsTrue(gate.Update(frame, 5800));
    }

    [TestMethod]
    public void SlowAnimationIsComparedToStartOfIntervalAndTinyCropsWork()
    {
        using var start = new Mat(1, 1, MatType.CV_8UC3, Scalar.Black);
        var gate = new DesktopFrameGate(start, 200);
        for (int i = 0; i < 15; i++)
        {
            using var next = new Mat(1, 1, MatType.CV_8UC3, new Scalar(30 + i * 9, 0, 0));
            Assert.IsFalse(gate.Update(next, 100 * i));
        }
    }

    [TestMethod]
    public void RejectsMixedOrUnboundedGesturesBeforeInput()
    {
        foreach (var invalid in new DesktopGesture[] {
            new("click"), new("click", 1, new(3,4)), new("click", Point: new(double.NaN, 4)),
            new("key", Keys:"Ctrl+C", HoldMs:200), new("key", Keys:"A", HoldMs:1001),
            new("type", Text:new string('a', 4001)), new("type", 1, Text:"no"),
            new("wait", Text:"no"), new("double_click", 1, HoldMs:180), new("launch") })
            Assert.ThrowsExactly<ArgumentException>(invalid.Validate);
        new DesktopGesture("key", Keys:"Ctrl+A").Validate();
        new DesktopGesture("type", Text:"中文").Validate();
        new DesktopGesture("click", 1, HoldMs:180).Validate();
    }

    [TestMethod]
    public void OnlySingleModifiersOtherThanWindowsCanBeHeld()
    {
        foreach (var key in new[] { "Shift", "CTRL", "Control", "alt" })
            new DesktopGesture("key", Keys: key, HoldMs: 90).Validate();
        foreach (var key in new[] { "Win", "Meta", "Ctrl+Shift", "Shift+A" })
            Assert.ThrowsExactly<ArgumentException>(new DesktopGesture("key", Keys: key, HoldMs: 90).Validate);
    }

    [TestMethod]
    public void InvalidTimingCancelledRequestsAndMissingIdsCannotDispatch()
    {
        var session = new ComputerDesktopSession();
        var click = new DesktopGesture("click", 1);
        Assert.ThrowsExactly<ArgumentException>(() => session.Step("test", "id", click, 30001));
        Assert.ThrowsExactly<ArgumentException>(() => session.Step("test", "id", click, 200, 201));
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            session.Step("test", "id", click, ct: new CancellationToken(true)));
        var result = session.Step("test", "missing", click);
        Assert.IsNull(result.Input);
        Assert.IsNull(result.Observation);
        Assert.AreEqual(0, result.Samples);
        Assert.AreEqual("observation_missing_or_wrong_owner", result.Error);
    }
}
