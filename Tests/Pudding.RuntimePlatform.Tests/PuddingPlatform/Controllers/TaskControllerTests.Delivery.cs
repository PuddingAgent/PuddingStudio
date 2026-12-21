using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers;

public sealed partial class TaskControllerTests
{
    private async Task<TaskDeliverySnapshot> DeliveryAsync(string actor = "owner", bool includePosts = true)
    {
        var result = await CreateController(userId: actor).Deliverables(WorkspaceId, "card", includePosts);
        return Assert.IsInstanceOfType<TaskDeliverySnapshot>(Assert.IsInstanceOfType<OkObjectResult>(result.Result).Value);
    }

    private static async Task ReceiptAsync(PlatformDbContext db)
    {
        var criteria = """[{"id":"A","requirement":"产物存在","kind":"file-evidence"}]""";
        var checks = """[{"checkId":"A","criterionId":"A","definitionHash":"hash","inputFingerprint":"v1","kind":"file-evidence"}]""";
        var reports = """[{"checkId":"A","criterionId":"A","definitionHash":"hash","runnerId":"goal-check-runner","status":"passed","evidenceRefs":["file:report.md"],"inputFingerprint":"v1"},{"checkId":"extra","criterionId":"A","status":"passed","evidenceRefs":["file:unrelated.md"]}]""";
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_acceptance_evidence(workspace_id,task_id,task_version,verification_id,criteria_json,checks_json,reports_json)
            VALUES ({WorkspaceId},'card',1,'r1',{criteria},{checks},{reports})
            """);
    }

    [TestMethod]
    public async Task Delivery_AllFilesBeforeFirstDiscussionPageAndAllParticipantsAreScoped()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.Add(Card("card"));
        for (int i = 0; i < 105; i++)
        {
            db.TaskComments.Add(new TaskCommentEntity
            {
                WorkspaceId = i == 0 ? "other" : WorkspaceId, TaskId = i == 1 ? "other" : "card",
                CommentId = $"c{i}", AuthorId = i < 4 ? $"u{i}" : "owner", Content = $"post{i}",
                AuthorKind = i == 4 ? TaskCommentAuthorKind.System : TaskCommentAuthorKind.User,
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            if (i < 4)
                db.TaskPostDetails.Add(new TaskPostDetailEntity { CommentId = $"c{i}", Deliverable = i != 3,
                    FileName = i == 3 ? "note.txt" : null });
        }
        await db.SaveChangesAsync();
        var page = await new TaskDiscussionService(_dbFactory).ReadAsync(WorkspaceId, "card", null, default);
        Assert.HasCount(50, page.Items);
        Assert.IsFalse(page.Items.Any(p => p.FileName != null || p.Deliverable));
        var summary = await DeliveryAsync(includePosts: false);
        Assert.IsNull(summary.Posts);
        Assert.AreEqual(3, summary.Participants);
        var result = await DeliveryAsync();
        CollectionAssert.AreEqual(new[] { "c3", "c2" }, result.Posts!.Select(p => p.CommentId).ToArray());
        Assert.IsTrue(result.Posts!.Last().Deliverable);
        Assert.IsFalse(result.CanAccept);
        Assert.IsEmpty(result.Checks);
        Assert.AreEqual(404, Assert.IsInstanceOfType<ObjectResult>((await CreateController(userId: "owner").Deliverables("other", "card")).Result).StatusCode);
    }

    [TestMethod]
    public async Task Delivery_PinsVerificationAtConfirmationAndAfterConclusion()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.Add(Card("card", WorkspaceTaskStatus.NeedsReview));
        await db.SaveChangesAsync();
        await ReceiptAsync(db);
        var snapshot = await DeliveryAsync();
        Assert.IsTrue(snapshot.CanAccept);
        Assert.AreEqual("r1", snapshot.Requests.Single().RequestId);
        Assert.AreEqual("file:report.md", snapshot.Checks.Single().EvidenceRefs.Single());
        Assert.IsFalse((await DeliveryAsync("other")).CanAccept);
        await db.Database.ExecuteSqlRawAsync("UPDATE task_acceptance_evidence SET verification_id='r2'");
        var controller = CreateController(userId: "owner");
        var request = new CommandDto { ExpectedVersion = 1, ExpectedVerificationId = "r1" };
        var stale = await controller.Accept(WorkspaceId, "card", request, default);
        Assert.AreEqual(409, Assert.IsInstanceOfType<ObjectResult>(stale.Result).StatusCode);
        var ok = await controller.Accept(WorkspaceId, "card", request with { ExpectedVerificationId = "r2" }, default);
        Assert.IsInstanceOfType<OkObjectResult>(ok.Result);
        var ended = await DeliveryAsync();
        Assert.AreEqual(2, ended.TaskVersion);
        Assert.AreEqual(1, ended.DeliveryVersion);
        Assert.AreEqual("r2", ended.VerificationId);
        Assert.IsFalse(ended.CanAccept);
        await db.Database.ExecuteSqlRawAsync("UPDATE task_acceptance_evidence SET revoked=1");
        Assert.IsFalse((await DeliveryAsync()).IsComplete);
    }

    [TestMethod]
    public async Task Delivery_RejectsDeviceSubstitutionStaleRevokedOrUnreadableEvidence()
    {
        await using var db = await InboxDatabase();
        var card = Card("card", WorkspaceTaskStatus.Ready);
        card.AcceptanceCriteria = "真机实测";
        db.WorkspaceTasks.Add(card);
        await db.SaveChangesAsync();
        await ReceiptAsync(db);
        var result = await DeliveryAsync();
        Assert.IsFalse(result.CanAccept);
        Assert.IsFalse(result.Checks.Single().Passed);
        StringAssert.Contains(result.Gap!, "真机实测");
        await db.Database.ExecuteSqlRawAsync("UPDATE task_acceptance_evidence SET revoked=1");
        Assert.IsEmpty((await DeliveryAsync()).Checks);
        await db.Database.ExecuteSqlRawAsync("UPDATE task_acceptance_evidence SET revoked=0, reports_json='broken'");
        Assert.IsFalse((await DeliveryAsync()).IsComplete);
        card.Version++;
        await db.SaveChangesAsync();
        var updated = await DeliveryAsync();
        Assert.IsTrue(updated.IsComplete);
        Assert.IsNull(updated.VerificationId);
        Assert.IsEmpty(updated.Checks);
    }

    [TestMethod]
    public async Task Delivery_BoundGoalProgressIsNotASigningReceipt()
    {
        await using var db = await InboxDatabase();
        var task = Card("card", WorkspaceTaskStatus.InProgress);
        task.ActiveAssignmentId = "a";
        db.WorkspaceTasks.Add(task);
        db.TaskGoalBindings.Add(new TaskGoalBindingEntity { BindingId = "b", TaskId = "card", GoalRunId = "g",
            WorkspaceId = WorkspaceId, AssignmentId = "a", AgentInstanceId = "agent", ExpectedTaskVersion = 1 });
        db.GoalRuns.Add(new GoalRunEntity { GoalRunId = "g", WorkspaceId = WorkspaceId, AgentInstanceId = "agent" });
        db.GoalAcceptanceContracts.Add(new GoalAcceptanceContractEntity { ContractId = "contract", GoalRunId = "g",
            ActivationEpoch = 1, ObjectiveVersion = 1,
            CriteriaJson = """[{"id":"A","requirement":"产物存在","kind":"file-evidence"},{"id":"B","requirement":"合成结果","kind":"synthetic"}]""",
            ChecksJson = """[{"checkId":"file","criterionId":"A","definitionHash":"h","inputFingerprint":"v1","kind":"file-evidence"}]""" });
        db.GoalCheckRecords.Add(new GoalCheckRecordEntity { CheckRecordId = "report", GoalRunId = "g",
            ActivationEpoch = 1, IterationNo = 1, Status = "finished", CheckId = "file", CriterionId = "A",
            ReportJson = """{"checkId":"file","criterionId":"A","definitionHash":"h","inputFingerprint":"v1","runnerId":"goal-check-runner","status":"passed","evidenceRefs":["file:a.md"]}""" });
        await db.SaveChangesAsync();
        var progress = await DeliveryAsync();
        Assert.AreEqual("file:a.md", progress.Checks.Single(r => r.Passed).EvidenceRefs.Single());
        Assert.AreEqual("合成模拟", progress.Checks.Single(r => !r.Passed).Source);
        Assert.IsFalse(progress.CanAccept);
        Assert.IsNull(progress.VerificationId);
        var record = await db.GoalCheckRecords.SingleAsync();
        record.Status = "leased";
        record.LeaseOwner = "checker";
        record.LeaseUntilUtc = DateTimeOffset.UtcNow.AddMinutes(2);
        record.CriterionRevision = 1;
        record.DefinitionHash = "h";
        record.InputFingerprint = "old";
        await db.SaveChangesAsync();
        Assert.IsFalse((await DeliveryAsync()).Checking);
        record.InputFingerprint = "v1";
        await db.SaveChangesAsync();
        Assert.IsTrue((await DeliveryAsync()).Checking);
        record.LeaseUntilUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        Assert.IsFalse((await DeliveryAsync()).Checking);
        task.Version++;
        await db.SaveChangesAsync();
        Assert.IsEmpty((await DeliveryAsync()).Checks);
    }

    [TestMethod]
    public async Task Delivery_HistoryIncludesOldestTaskEventAndOnlyBoundWorkflow()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.Add(Card("card"));
        for (int i = 1; i <= 205; i++)
            db.TaskEvents.Add(new TaskEventEntity { WorkspaceId = WorkspaceId, TaskId = "card", EventId = $"e{i}",
                EventType = TaskEventType.TaskUpdated, Sequence = i, CreatedAtUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        await NodeAsync(db, "card", "bound", "review", PipelineNodeLifecycleStatus.Completed);
        await NodeAsync(db, "other", "unrelated", "review", PipelineNodeLifecycleStatus.Completed);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO pipeline_events VALUES ('1','bound',1,'review','review','user','同意交接',100),
                                                 ('2','unrelated',1,'review','review','user','无关审批',100)
            """);
        var result = await CreateController(userId: "owner").History(WorkspaceId, "card", default);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsInstanceOfType<OkObjectResult>(result).Value);
        Assert.AreEqual(205, json.GetProperty("events").GetArrayLength());
        Assert.AreEqual("同意交接", json.GetProperty("workflow").EnumerateArray().Single().GetProperty("Summary").GetString());
    }

    [TestMethod]
    public async Task Delivery_OnlyMyExactNodeAndNoSigningWithActiveWorkflow()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.AddRange(Card("card", WorkspaceTaskStatus.Ready), Card("another"));
        await db.SaveChangesAsync();
        await NodeAsync(db, "another", "unrelated", "start", PipelineNodeLifecycleStatus.AwaitingStartApproval);
        await NodeAsync(db, "card", "old", "review", PipelineNodeLifecycleStatus.AwaitingHandoffApproval);
        await NodeAsync(db, "card", "parallel", "test", PipelineNodeLifecycleStatus.Verifying);
        await ReceiptAsync(db);
        var result = await DeliveryAsync();
        Assert.IsFalse(result.CanAccept);
        Assert.AreEqual("review", result.Requests.Single(r => r.Kind == "handoff").NodeId);
        Assert.AreEqual("test", result.Requests.Single(r => r.Kind == "decision").NodeId);
        Assert.HasCount(2, result.Requests);
        Assert.IsEmpty((await DeliveryAsync("other")).Requests);
        StringAssert.Contains(result.Gap!, "执行在运行");
        Assert.IsTrue(result.Checks.Single().Passed);
    }
}
