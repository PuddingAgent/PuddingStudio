using Pudding.Contracts.Computer;
using PuddingComputer.UIAutomation;

namespace PuddingComputer.UIAutomationTests;

[TestClass]
[TestCategory("Component.PuddingComputer.UIAutomation")]
public sealed class UiaElementActionTests
{
    [TestMethod]
    public void PasswordFieldsAreNeverActions()
    {
        var node = new UiaNode("n0", null, "edit", "Edit", "", default, true, false, true, ["Value"], null);
        Assert.IsTrue(node.IsActionable);
        Assert.IsFalse((node with { Protected = true }).IsActionable);
    }

    [TestMethod]
    public void InvalidTargetDoesNotReachPermissionOrDispatch()
    {
        using var writer = new UiaValueWriter();
        Assert.AreEqual(ComputerCompletion.Blocked, writer.Apply(0, "1", "invoke", null, _ => throw new Exception()));
        Assert.IsNull(writer.InspectCurrent(1, ""));
    }
}
