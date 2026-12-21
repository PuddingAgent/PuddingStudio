using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingCode.Tasks;

namespace PuddingCoreTests.Tasks;

/// <summary>
/// TaskStateMachine 纯函数回归。
/// </summary>
[TestClass]
[TestCategory("Component.PuddingCore")]
public sealed class TaskStateMachineTests
{
    [TestMethod]
    public void NoOrdinaryTransitionCompletesDelivery()
    {
        foreach (var status in Enum.GetValues<WorkspaceTaskStatus>())
        {
            Assert.IsFalse(TaskStateMachine.CanTransition(status, WorkspaceTaskStatus.Completed), status.ToString());
            Assert.AreEqual(status is WorkspaceTaskStatus.Ready or WorkspaceTaskStatus.NeedsReview,
                TaskStateMachine.CanSubmitVerification(status));
        }
    }

    [TestMethod]
    public void Ready_CannotSkipClaimPath()
    {
        Assert.IsFalse(
            TaskStateMachine.CanTransition(WorkspaceTaskStatus.Ready, WorkspaceTaskStatus.InProgress),
            "Ready 不得直连 InProgress：派发/领取通道不能被绕过。");
        Assert.IsFalse(
            TaskStateMachine.CanTransition(WorkspaceTaskStatus.Ready, WorkspaceTaskStatus.Assigned),
            "Ready 不得直连 Assigned：领取通道不能被绕过。");
    }

    [TestMethod]
    public void TerminalStates_RemainClosed()
    {
        Assert.IsFalse(TaskStateMachine.CanTransition(WorkspaceTaskStatus.Completed, WorkspaceTaskStatus.Ready));
        Assert.IsFalse(TaskStateMachine.CanTransition(WorkspaceTaskStatus.Cancelled, WorkspaceTaskStatus.Ready));
        Assert.IsFalse(TaskStateMachine.CanTransition(WorkspaceTaskStatus.Archived, WorkspaceTaskStatus.Ready));
    }

    [TestMethod]
    public void Backlog_OutEdgesUnchanged()
    {
        var allowed = TaskStateMachine.GetAllowedTransitions(WorkspaceTaskStatus.Backlog).ToArray();

        CollectionAssert.AreEquivalent(
            new[] { WorkspaceTaskStatus.Ready, WorkspaceTaskStatus.Cancelled },
            allowed,
            "Backlog 出边应保持 278042d 之后的状态（Ready + 关闭通道），不得再扩。");
    }
}
