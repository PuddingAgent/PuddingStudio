using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.AgentChat;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public class ConversationTurnOutcomeTests
{
    [TestMethod]
    public void ActiveSnapshotRestoresOnlyUnresolvedUnexpiredCliApproval()
    {
        var now = DateTimeOffset.Parse("2026-12-12T10:00:00Z");
        var request = new ConversationEventEntity
        {
            Sequence = 5, Type = "approval.requested", OccurredAt = now.ToString("O"),
            Payload = """{"source":"studio-cli","approvalId":"request","toolName":"查看目录","expiresAt":"2026-12-12T10:00:45Z"}"""
        };
        var decision = new ConversationEventEntity
        {
            Sequence = 6, Type = "approval.resolved", Payload = """{"approvalId":"another"}"""
        };
        var card = AgentConversationProjectionService.PendingApproval([request, decision], now);
        Assert.AreEqual("request", card?.ApprovalId);
        Assert.IsTrue(card.OnceOnly);
        Assert.IsFalse(card.LeaseAllowed);
        request.Payload = """{"source":"studio-cli","approvalId":"request","taskId":"task","allowedDecisions":["allow_once","approve_lease","deny"],"expiresAt":"2026-12-12T10:00:45Z"}""";
        var leaseCard = AgentConversationProjectionService.PendingApproval([request], now);
        Assert.IsTrue(leaseCard!.LeaseAllowed);
        Assert.AreEqual("task", leaseCard.TaskId);
        Assert.IsNull(AgentConversationProjectionService.PendingApproval([request], now.AddSeconds(45)));
        decision.Payload = """{"approvalId":"request"}""";
        Assert.IsNull(AgentConversationProjectionService.PendingApproval([request, decision], now));
    }

    [TestMethod]
    public void FailedWithoutReply_PreservesCanonicalError()
    {
        var outcome = AgentConversationProjectionService.ProjectTurnOutcome(new ConversationEventEntity
        {
            Type = "turn.failed",
            Payload = """{"errorCode":"runtime_execution_failed","errorMessage":"Visual inputs require a workspace and a vision-capable route.","reply":null}""",
        });
        Assert.AreEqual("failed", outcome.Status);
        Assert.AreEqual("runtime_execution_failed", outcome.ErrorCode);
        StringAssert.Contains(outcome.ErrorMessage!, "Visual inputs");
    }

    [TestMethod]
    [DataRow("turn.failed", "failed")]
    [DataRow("turn.cancelled", "cancelled")]
    public void MalformedPayload_DoesNotHideTerminalState(string type, string expected)
    {
        var outcome = AgentConversationProjectionService.ProjectTurnOutcome(new ConversationEventEntity { Type = type, Payload = "{" });
        Assert.AreEqual(expected, outcome.Status);
        Assert.IsNull(outcome.ErrorMessage);
    }
}
