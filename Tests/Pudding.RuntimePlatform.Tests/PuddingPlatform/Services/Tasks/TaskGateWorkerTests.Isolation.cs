using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Reviews;
using PuddingPlatform.Services.Tasks;
using PuddingReviews.Contracts;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    [TestMethod]
    public void ReceiptLineCounts_IgnoreFileHeadersAndCountLiteralPluses()
    {
        const string diff = "--- a\n+++ b\n@@ -1 +1 @@\n-old\n+++new\ndiff --git a/c b/c\n--- c\n+++ c\n@@ -0 +1 @@\n+second";
        Assert.AreEqual((2, 1), TaskDeliveryReader.CountChanges(diff));
    }

    [TestMethod]
    public async Task SameAuthorConcurrentCards_OneSuperseded_LateReviewAndForeignApprovalsRejected()
    {
        var one = await CardAsync();
        var two = await CardAsync("two");
        one.ApproverId = two.ApproverId = "approver";
        await Task.WhenAll(TickAsync(one), TickAsync(two));
        await using var db = _factory.CreateDbContext();
        var store = new ReviewJobStore(_factory);
        var first = (await db.ReviewJobs.AsNoTracking().SingleAsync(j => j.ParentWorkId == "one")).JobId;
        var stale = await store.ClaimAsync(first, 1, DateTimeOffset.UtcNow.AddMinutes(2), 0);
        var second = await SubmitAsync("one", "new delivery");
        Assert.AreNotEqual(stale.Key.ObjectiveVersion, second);
        var rejected = await Assert.ThrowsAsync<ReviewException>(async () => await store.CompleteAsync(first, 1, 1,
            new(ReviewFindingValue.Satisfied, ReviewEvidenceLevel.CheckVerified, [], null),
            new("late", stale.ReviewId, first, stale.Key, ReviewFindingValue.Satisfied, ReviewEvidenceLevel.CheckVerified, 2,
                DateTimeOffset.UtcNow)));
        Assert.AreEqual(ReviewErrorCodes.OwnerStale, rejected.Code);
        await TickAsync(one);
        await ReviewAsync();
        Assert.HasCount(2, _inputs);
        Assert.AreEqual(2, _inputs.Select(x => x.Key.ArtifactSetHash).Distinct().Count());
        Assert.IsTrue(_inputs.All(x => x.Evidence.All(e => e.Reference.Contains(x.Key.ObjectiveVersion))));
        await TickAsync(one);
        await TickAsync(two);
        var other = (await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == "two")).CurrentGateRunId!;
        Assert.IsFalse(await TaskGateQueue.DecideAsync(db, "ws", "two", second, "approver", true, default));
        Assert.IsFalse(await TaskGateQueue.DecideAsync(db, "ws", "one", second, "writer", true, default));
        Assert.IsFalse(await TaskGateQueue.DecideAsync(db, "ws", "one", stale.Key.ObjectiveVersion, "approver", true, default));
        var reader = new TaskDeliveryReader(_factory, new(_factory, new()));
        var waiting = await reader.ReadAsync("ws", "one", "approver", true, true, default);
        Assert.IsFalse(waiting.CanAccept);
        Assert.AreEqual("reviewer", waiting.Signature?.ReviewerAgentId);
        Assert.IsFalse(await TaskGateQueue.DecideAsync(db, "ws", "one", second, "approver", true, default, waiting.TaskVersion + 1));
        Assert.IsTrue(await TaskGateQueue.DecideAsync(db, "ws", "one", second, "approver", true, default), await StatesAsync());
        Assert.IsFalse(await TaskGateQueue.DecideAsync(db, "ws", "one", second, "approver", true, default));
        await TickAsync(one);
        await TickAsync(two);
        Assert.AreEqual("one", (await db.TaskEvents.SingleAsync(e => e.EventType == TaskEventType.TaskCompleted)).TaskId);
        Assert.IsTrue(await TaskGateQueue.DecideAsync(db, "ws", "two", other, "approver", true, default));
        await TickAsync(two);
        var done = await reader.ReadAsync("ws", "one", "approver", true, true, default);
        Assert.AreEqual(1, done.Signature!.Reports.Single().Passed);
        Assert.Contains("Boundary.cs", done.Signature.Files!);
        Assert.Contains("x < 10", done.Signature.Diff!);
        Assert.IsTrue(done.Checks.Count > 0 && done.Checks.All(c => c.Passed &&
            c.EvidenceRefs.Contains($"gate://{second}/checks") && c.EvidenceRefs.Contains($"gate://{second}/diff-1")));
        var limited = await reader.ReadAsync("ws", "one", "approver", false, true, default);
        Assert.IsNull(limited.Signature!.Files);
        Assert.IsNull(limited.Signature.Diff);
        Assert.IsGreaterThan(0, limited.Signature.AddedLines);
        Assert.AreEqual(done.Signature.AddedLines, limited.Signature.AddedLines);
        Assert.AreEqual(done.Signature.RemovedLines, limited.Signature.RemovedLines);
        Assert.IsNull(limited.Signature.Reports.Single().Tests);
        Assert.AreEqual(2, await db.TaskEvents.CountAsync(e => e.EventType == TaskEventType.TaskCompleted));
        Assert.AreEqual(2, await db.Database.SqlQueryRaw<int>(
            "SELECT 1 AS Value FROM gate_task_decisions WHERE consumed_at IS NOT NULL").CountAsync());
    }

    [TestMethod]
    public async Task CompensationWaitsForStop_ClaimsBoundSuccessfulRunOnlyOnce()
    {
        var policy = await CardAsync(submit: false);
        await using var db = _factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("UPDATE chat_execution_commands SET status='running'");
        await TickAsync(policy);
        Assert.AreEqual("", await StatesAsync());
        await db.Database.ExecuteSqlRawAsync("UPDATE chat_execution_commands SET status='succeeded'");
        await TickAsync(policy);
        Assert.AreEqual("review:", await StatesAsync());
        await ReviewAsync();
        await TickAsync(policy);
        Assert.AreEqual("settled:", await StatesAsync());
    }

    [TestMethod]
    public async Task IndependentToolBackoff_TwoRetriesWithoutRepair()
    {
        _faults = 3;
        var policy = await CardAsync();
        await TickAsync(policy);
        Assert.AreEqual("queued:check_timeout", await StatesAsync());
        await TickAsync(policy);
        await TickAsync(policy);
        await TickAsync(policy);
        Assert.AreEqual("attention:check_timeout", await StatesAsync());
        Assert.AreEqual(3, _calls);
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual(0, await db.TaskDispatchOutbox.CountAsync());
        Assert.AreEqual("gate_attention", (await db.WorkspaceTasks.SingleAsync()).BlockerKind);
        CollectionAssert.AreEqual(new[] { "gate.queued", "gate.rejected", "gate.needs_human_choice", "task.blocked" },
            await db.EventOutbox.OrderBy(e => e.Sequence).Select(e => e.Kind).ToArrayAsync());
    }

    [TestMethod]
    public async Task SameErrorNoProgress_EscalatesAfterFirstRepair()
    {
        var policy = await CardAsync(weak: true);
        await TickAsync(policy);
        await BindAsync(policy);
        await SubmitAsync("one");
        await TickAsync(policy);
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual(1, await db.TaskDispatchOutbox.CountAsync());
        Assert.AreEqual(WorkspaceTaskStatus.Blocked, (await db.WorkspaceTasks.SingleAsync()).Status);
        Assert.Contains("attention:mutation_survived", await StatesAsync());
    }

    [TestMethod]
    public async Task DifferentFailures_OnlyTwoAutomaticRepairs()
    {
        var policy = await CardAsync(weak: true);
        await TickAsync(policy);
        await BindAsync(policy);
        await SubmitAsync("one");
        var file = Path.Combine(policy.Worktree, "new.txt");
        File.WriteAllText(file, "not delivered");
        await TickAsync(policy);
        await GitAsync(policy.Worktree, "add", "new.txt");
        await GitAsync(policy.Worktree, "commit", "-m", "scope");
        await BindAsync(policy);
        await SubmitAsync("one");
        await TickAsync(policy);
        Assert.Contains("attention:out_of_scope", await StatesAsync());
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual(2, await db.TaskDispatchOutbox.CountAsync());
    }

    [TestMethod]
    [DataRow("author")]
    [DataRow("citation")]
    [DataRow("head")]
    [DataRow("policy")]
    [DataRow("revoke")]
    public async Task CannotSettleWithInvalidEvidenceOrPermission(string variation)
    {
        var policy = await CardAsync();
        if (variation == "author") policy.ReviewerAgentId = policy.AuthorId;
        _missingCitation = variation == "citation";
        await TickAsync(policy);
        await using var db = _factory.CreateDbContext();
        if (variation != "author")
        {
            await ReviewAsync();
            if (variation == "head") await DeliverAsync(policy, true);
            if (variation == "policy") policy.ApproverId = "approver";
            if (variation == "revoke") await db.Database.ExecuteSqlRawAsync("UPDATE execution_budget_accounts SET agent_id='writer'");
            await TickAsync(policy);
        }
        Assert.AreEqual(0, await db.TaskEvents.CountAsync(e => e.EventType == TaskEventType.TaskCompleted));
        Assert.IsNull((await db.WorkspaceTasks.SingleAsync()).CompletionReceiptId);
        Assert.IsTrue((await StatesAsync()).StartsWith("attention:") || (await StatesAsync()).StartsWith("returned:"), await StatesAsync());
    }

    [TestMethod]
    public async Task CompletedReview_ExpiredApprovalCannotSettle()
    {
        var card = await CardAsync();
        card.ApproverId = "approver";
        await TickAsync(card);
        await ReviewAsync();
        await TickAsync(card);
        await using var db = _factory.CreateDbContext();
        var id = (await db.WorkspaceTasks.AsNoTracking().SingleAsync()).CurrentGateRunId!;
        Assert.IsTrue((await db.ReviewEvents.SingleAsync()).Published);
        Assert.IsTrue(await TaskGateQueue.DecideAsync(db, "ws", "one", id, "approver", true, default));
        await db.Database.ExecuteSqlRawAsync("UPDATE gate_runs SET deadline_utc=datetime('now','-1 hour')");
        await TickAsync(card);
        Assert.AreEqual("attention:gate_timeout", await StatesAsync());
        Assert.AreEqual(0, await db.TaskEvents.CountAsync(e => e.EventType == TaskEventType.TaskCompleted));
    }

    [TestMethod]
    public async Task StoppedExecutionRequiredBeforeFreeze()
    {
        var card = await CardAsync();
        await using var db = _factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("UPDATE chat_execution_commands SET status='running'");
        await TickAsync(card);
        Assert.AreEqual(0, _calls);
        Assert.AreEqual("queued:", await StatesAsync());
        await db.Database.ExecuteSqlRawAsync("UPDATE chat_execution_commands SET status='succeeded'");
        await TickAsync(card);
        Assert.AreEqual(2, _calls);
    }

    [TestMethod]
    public void MutationMustFailSpecifiedAssertion()
    {
        var mutation = new TaskGateMutation { Test = TestName, Assertion = "boundary violation" };
        var bytes = System.Text.Encoding.UTF8.GetBytes($"""
            <TestRun><Results><UnitTestResult testName="{TestName}" outcome="Failed">
            <Output><ErrorInfo><Message>unrelated exception</Message></ErrorInfo></Output></UnitTestResult></Results>
            <ResultSummary outcome="Failed"><Counters executed="1" total="1" passed="0" failed="1"/></ResultSummary></TestRun>
            """);
        var issue = Assert.Throws<GateIssue>(() => TaskGateMachine.Verify(bytes, [TestName], 1, mutation));
        Assert.AreEqual("mutation_unrelated_failure", issue.Message);
    }

    [TestMethod]
    public async Task WorkspaceLimit_ExpiredGenerationCannotPublish()
    {
        var first = await CardAsync();
        var other = await CardAsync("other");
        await using var db = _factory.CreateDbContext();
        var old = await TaskGateQueue.ClaimAsync(db, first, 1, default);
        Assert.IsNotNull(old);
        Assert.IsNull(await TaskGateQueue.ClaimAsync(db, other, 1, default));
        await db.Database.ExecuteSqlRawAsync("UPDATE gate_runs SET lease_until_utc=datetime('now','-1 minute')");
        var current = await TaskGateQueue.ClaimAsync(db, first, 1, default);
        Assert.AreEqual(old.Generation + 1, current!.Generation);
        Assert.IsFalse(await TaskGateQueue.RenewAsync(db, old, default));
        Assert.IsFalse(await TaskGateQueue.WriteAsync(_factory, old, _ => throw new Exception("late result"), default));
    }
}
