using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    private static void AssertGateStep(OutboxEventEntity row, string run, int attempt, bool passed,
        string key, string value)
    {
        Assert.AreEqual($"gate:{run}:queued:1", row.CausationId);
        Assert.AreEqual(1, row.TriggerDepth);
        using var json = JsonDocument.Parse(row.PayloadJson!);
        var root = json.RootElement;
        Assert.AreEqual("ws", root.GetProperty("workspaceId").GetString());
        Assert.AreEqual("one", root.GetProperty("taskId").GetString());
        Assert.AreEqual(run, root.GetProperty("gateRunId").GetString());
        Assert.AreEqual(value, root.GetProperty(key).GetString());
        Assert.AreEqual(attempt, root.GetProperty("attempt").GetInt32());
        Assert.AreEqual(passed, root.GetProperty("passed").GetBoolean());
        Assert.AreEqual(row.OccurredAt, root.GetProperty("at").GetDateTimeOffset());
        Assert.AreEqual(run, root.GetProperty("attributes").GetProperty("gateRunId").GetString());
    }

    [TestMethod]
    public async Task GateStepOutbox_MultipleChecksAndApprovalPolling_EmitEachCompletionOnce()
    {
        var card = await CardAsync();
        card.ApproverId = "approver";
        card.Checks[1].Paths = ["Boundary.cs"];
        card.Checks[1].Project = "Sample.csproj";
        card.Checks[1].Tests = [TestName];
        await using var db = _factory.CreateDbContext();
        var run = (await db.WorkspaceTasks.SingleAsync()).CurrentGateRunId!;
        await TickAsync(card);
        var checks = await db.EventOutbox.Where(e => e.Kind == "gate.check.completed")
            .OrderBy(e => e.Sequence).ToArrayAsync();
        Assert.HasCount(2, checks);
        AssertGateStep(checks[0], run, 1, true, "checkId", "bounds");
        AssertGateStep(checks[1], run, 1, true, "checkId", "other");
        Assert.IsFalse(await db.EventOutbox.AnyAsync(e => e.Kind == "gate.review.completed"));
        await ReviewAsync();
        await TickAsync(card);
        await TickAsync(card);
        Assert.AreEqual("approval:", await StatesAsync());
        Assert.AreEqual(2, await db.EventOutbox.CountAsync(e => e.Kind == "gate.check.completed"));
        var review = await db.EventOutbox.SingleAsync(e => e.Kind == "gate.review.completed");
        AssertGateStep(review, run, 1, true, "reviewJobId", $"gate-{run}-1");
    }

    [TestMethod]
    public async Task GateStepOutbox_RejectingCheckEventRollsBackReport_RetryPublishesFailedCheck()
    {
        var card = await CardAsync(weak: true);
        await using var db = _factory.CreateDbContext();
        var run = (await db.WorkspaceTasks.SingleAsync()).CurrentGateRunId!;
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_check BEFORE INSERT ON event_outbox WHEN NEW.kind='gate.check.completed'
            BEGIN SELECT RAISE(ABORT,'reject_check'); END;
            """);
        await TickAsync(card);
        Assert.AreEqual("queued:tool_fault", await StatesAsync());
        Assert.IsFalse(await db.Database.SqlQueryRaw<int>("SELECT 1 AS Value FROM gate_machine_reports").AnyAsync());
        Assert.IsFalse(await db.EventOutbox.AnyAsync(e => e.Kind == "gate.check.completed"));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_check");
        await TickAsync(card);
        var check = await db.EventOutbox.SingleAsync(e => e.Kind == "gate.check.completed");
        AssertGateStep(check, run, 2, false, "checkId", "bounds");
        Assert.IsFalse(await db.EventOutbox.AnyAsync(e => e.Kind == "gate.review.completed"));
        Assert.AreEqual("returned:mutation_survived", await StatesAsync());
    }

    [TestMethod]
    public async Task GateStepOutbox_RejectingReviewEventPreventsSettlement()
    {
        var card = await CardAsync();
        await TickAsync(card);
        await ReviewAsync();
        await using var db = _factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_review AFTER INSERT ON event_outbox WHEN NEW.kind='gate.review.completed'
            BEGIN SELECT RAISE(ABORT,'reject_review'); END;
            """);
        await TickAsync(card);
        Assert.AreEqual("queued:tool_fault", await StatesAsync());
        Assert.IsNull((await db.WorkspaceTasks.SingleAsync()).CompletionReceiptId);
        CollectionAssert.AreEqual(new[] { "gate.queued", "gate.check.completed" },
            await db.EventOutbox.OrderBy(e => e.Sequence).Select(e => e.Kind).ToArrayAsync());
    }

    [TestMethod]
    public async Task GateStepOutbox_EvidenceGapEmitsFailedReviewBeforeRejection()
    {
        _missingCitation = true;
        var card = await CardAsync();
        await TickAsync(card);
        await ReviewAsync();
        await TickAsync(card);
        await using var db = _factory.CreateDbContext();
        var run = (await db.ReviewJobs.SingleAsync()).ObjectiveVersion;
        var review = await db.EventOutbox.SingleAsync(e => e.Kind == "gate.review.completed");
        AssertGateStep(review, run, 1, false, "reviewJobId", $"gate-{run}-1");
        var rejected = await db.EventOutbox.SingleAsync(e => e.Kind == "gate.rejected");
        Assert.IsGreaterThan(review.Sequence, rejected.Sequence);
        Assert.AreEqual(review.CausationId, rejected.CausationId);
    }
}
