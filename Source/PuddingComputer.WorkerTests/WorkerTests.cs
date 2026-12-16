using Microsoft.VisualStudio.TestTools.UnitTesting;
using Pudding.Contracts.Computer;
using PuddingComputer.Connection;
using PuddingComputer.UIAutomation;
using PuddingComputer.Worker;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]
namespace PuddingComputer.WorkerTests;

[TestClass]
public sealed class WorkerTests
{
    private static readonly UiaNode Field = new("n1", "foo", "Name", "Edit", "Edit", new(1, 1, 30, 16),
        true, false, true, ["Value"], null) { RuntimeId = "42/43", Value = "abc" };

    [TestMethod]
    public void ControlReferencesIgnoreTraversalOrderButDetectStateChanges()
    {
        var first = ControlProjection.Project([Field])[0];
        var second = ControlProjection.Project([Field with { Ref = "n2" }])[0];
        Assert.AreEqual(first.Row.Ref, second.Row.Ref);
        Assert.AreEqual(first.Fingerprint, second.Fingerprint);
        Assert.AreNotEqual(first.Fingerprint, ControlProjection.Fingerprint(Field with { Value = "new" }));
        Assert.AreNotEqual(first.Fingerprint, ControlProjection.Fingerprint(Field with { Bounds = default }));
        Assert.Contains("set_value", first.Row.Actions);
        Assert.Contains("message_type", first.Row.Actions);
    }

    [TestMethod]
    public void PasswordIsRedactedAndNeverActionable()
    {
        var row = ControlProjection.Project([Field with { Protected = true }])[0].Row;
        Assert.IsNull(row.Value);
        Assert.AreEqual("[protected]", row.Name);
        Assert.IsEmpty(row.Actions);
    }

    [TestMethod]
    public void MissingOrRepeatedRuntimeIdsAreObservationOnly()
    {
        var rows = ControlProjection.Project([Field, Field with { Ref = "n2" }, Field with { Ref = "n3", RuntimeId = null }]);
        Assert.AreEqual(3, rows.Select(r => r.Row.Ref).Distinct().Count());
        foreach (var row in rows) Assert.IsEmpty(row.Row.Actions);
    }

    [TestMethod]
    public void WorkerHasNoApplicationHostOrRuntimeDependency()
    {
        var allowed = new[] { "PuddingComputer.Connection", "PuddingComputer.Windows", "PuddingComputer.UIAutomation", "Pudding.Contracts" };
        foreach (var name in typeof(WindowDriver).Assembly.GetReferencedAssemblies().Select(x => x.Name!))
            if (name.StartsWith("Pudding", StringComparison.Ordinal)) Assert.Contains(name, allowed);
    }

    [TestMethod]
    public void IntegrityPreflightSeparatesPackagingErrorsFromHigherTargets()
    {
        Assert.AreEqual("worker_integrity_too_low", WindowAccess.Reason(4096, 8192));
        Assert.AreEqual("worker_integrity_too_low", WindowAccess.Reason(4096, null));
        Assert.AreEqual("target_integrity_higher", WindowAccess.Reason(8192, 12288));
        Assert.AreEqual("target_integrity_unavailable", WindowAccess.Reason(8192, null));
        Assert.AreEqual("worker_integrity_unavailable", WindowAccess.Reason(null, 8192));
        Assert.IsNull(WindowAccess.Reason(8192, 8192));
        Assert.IsNull(WindowAccess.Reason(8192, 4096));
    }

    [TestMethod]
    public void IntegrityProbeReadsCurrentTokenAndFailsClosedOnMissingProcess()
    {
        Assert.IsNotNull(WindowAccess.Integrity(Environment.ProcessId));
        Assert.IsNull(WindowAccess.Check(Environment.ProcessId));
        Assert.IsNotNull(WindowAccess.Check(0));
    }

    [TestMethod]
    public void OnlyExplicitConsentBeforeDeadlineAllowsAccess()
    {
        var deadline = TimeSpan.FromSeconds(WindowProtocol.ConsentSeconds);
        Assert.IsNull(WindowConsent.Decision(true, deadline - TimeSpan.FromMilliseconds(1)));
        Assert.AreEqual(WindowConsent.Denied, WindowConsent.Decision(false, TimeSpan.Zero));
        Assert.AreEqual(WindowConsent.Timeout, WindowConsent.Decision(true, deadline));
        Assert.AreEqual(WindowConsent.Timeout, WindowConsent.Decision(false, deadline));
    }

    [TestMethod]
    public void MatchesOnlyUnscaledWindowCaptureFrames()
    {
        var outer = new PhysicalRect(-401, 0, 340, 540);
        var visible = new PhysicalRect(-393, 0, 324, 532);
        Assert.AreEqual(visible, WindowVisual.ChooseFrame(outer, visible, 324, 532));
        Assert.AreEqual(outer, WindowVisual.ChooseFrame(outer, null, 340, 540));
        Assert.IsNull(WindowVisual.ChooseFrame(outer, visible, 648, 1064));
        Assert.IsNull(WindowVisual.ChooseFrame(outer, visible, 0, 0));
    }

    [TestMethod]
    public void OriginalPixelsAreCheckedAgainAcrossTileBoundaries()
    {
        var frame = new PhysicalRect(-199, 10, 196, 130);
        using var image = new OpenCvSharp.Mat(130, 196, OpenCvSharp.MatType.CV_8UC3, OpenCvSharp.Scalar.White);
        var png = image.ToBytes(".png");
        var (map, marked) = WindowVisual.Analyze(png, frame, frame);
        Assert.IsNotNull(marked);
        var point = map.Resolve(null, 48, 50)!;
        Assert.IsTrue(WindowVisual.Matches(point, frame, frame, png));
        Assert.IsFalse(WindowVisual.Matches(point, frame with { X = 1 }, frame, png));
        Assert.IsFalse(WindowVisual.Matches(point, frame, frame with { X = 1 }, png));
        image.Set(129, 195, new OpenCvSharp.Vec3b(1, 2, 3));
        Assert.IsTrue(WindowVisual.Matches(point, frame, frame, image.ToBytes(".png")));
        image.Set(50, 47, new OpenCvSharp.Vec3b(1, 2, 3));
        Assert.IsFalse(WindowVisual.Matches(point, frame, frame, image.ToBytes(".png")));
    }

    [TestMethod]
    public void DenseToolbarsDoNotStarveTargetsInLowerPanes()
    {
        var frame = new PhysicalRect(-100, 40, 1000, 800);
        var bottom = new PhysicalRect(9, 645, 8, 9);
        var regions = Enumerable.Range(0, 1000)
            .Select(i => new PhysicalRect(i % 20 * 49, i / 20 * 6, 12, 11)).Append(bottom);
        var selected = WindowVisual.Spread(regions, frame, frame);
        Assert.HasCount(80, selected);
        Assert.Contains(bottom, selected);
        Assert.AreEqual(bottom, selected.Last());
    }

    [TestMethod]
    public void InvalidRequestCannotTriggerApprovalOrNativeDispatch()
    {
        var result = new WindowDriver().Execute(new WorkerRequest(0, ComputerScope.NativeInput, null), default);
        Assert.AreEqual(ComputerCompletion.Blocked, result.Completion);
    }
}
