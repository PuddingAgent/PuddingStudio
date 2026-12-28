using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskStageTests
{
    private async Task<TaskInboxReader> StageInboxAsync(PlatformDbContextFactory? source = null)
    {
        await using var db = factory.CreateDbContext();
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        return new(source ?? factory, new());
    }

    [TestMethod]
    public Task StageInboxHttpIdentifiesTheSameDeliveryAsTheRoom() => WithHttp(async client =>
    {
        await StageInboxAsync();
        await Apply();
        await Start(0);
        await Deliver(0);

        var inbox = await client.GetFromJsonAsync<JsonElement>("tasks/inbox");
        Assert.IsTrue(inbox.GetProperty("isComplete").GetBoolean());
        var row = inbox.GetProperty("items").EnumerateArray().Single();
        var request = row.GetProperty("requests").EnumerateArray().Single();
        var room = await client.GetFromJsonAsync<JsonElement>($"tasks/{id}/room");
        var pending = room.GetProperty("pendingHumanStage");
        Assert.AreEqual(id, row.GetProperty("taskId").GetString());
        Assert.AreEqual(room.GetProperty("task").GetProperty("version").GetInt32(), row.GetProperty("version").GetInt32());
        Assert.AreEqual("stage", request.GetProperty("kind").GetString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(request.GetProperty("reason").GetString()));
        Assert.AreEqual(pending.GetProperty("version").GetInt32(), request.GetProperty("stageVersion").GetInt32());
        Assert.AreEqual(pending.GetProperty("round").GetInt32(), request.GetProperty("round").GetInt32());
        foreach (var field in new[] { "stageId", "stageKey", "deliveryId" })
            Assert.AreEqual(pending.GetProperty(field).GetString(), request.GetProperty(field).GetString(), field);
    });

    [TestMethod]
    public Task StageRoomHttpReturnsUncheckedScopeEvidenceForTheCurrentReview() => WithHttp(async client =>
    {
        await SetScopes("src");
        await Apply("quick_fix_fast");
        await Start(0);
        await Deliver(0);
        await Start(2);
        await Deliver(2);
        var verify = await Start(3, "b");
        const string code = "verify.no_out_of_scope_diff";
        await Act(3, "stage_update_checklist", new() { Items = [new(code, false, "  docs/extra.md  ")] }, new("b"));

        var room = await client.GetFromJsonAsync<JsonElement>($"tasks/{id}/room");
        var check = room.GetProperty("checklistsByStageId").GetProperty(verify.StageId).EnumerateArray()
            .Single(item => item.GetProperty("code").GetString() == code);
        Assert.AreEqual("builtin", check.GetProperty("source").GetString());
        Assert.IsFalse(check.GetProperty("checked").GetBoolean());
        Assert.AreEqual("docs/extra.md", check.GetProperty("evidence").GetString());
    });

    [TestMethod]
    public async Task StageInboxMatchesRoomAndDeliveryThroughResubmissionAndApprovalRollback()
    {
        var inbox = await StageInboxAsync();
        var delivery = new TaskDeliveryReader(factory, inbox);
        async Task<TaskInboxRequest> Pending(string key)
        {
            var stage = (await Room()).PendingHumanStage!;
            var row = (await inbox.ReadAsync(Ws, User.Id, false, default)).Items.Single();
            Assert.AreEqual(id, row.TaskId);
            Assert.AreEqual(await Version(), row.Version);
            var request = row.Requests.Single();
            Assert.AreEqual("stage", request.Kind);
            Assert.AreEqual(key, request.StageKey);
            Assert.AreEqual(stage.StageId, request.StageId);
            Assert.AreEqual(stage.Version, request.StageVersion);
            Assert.AreEqual(stage.Round, request.Round);
            Assert.AreEqual(stage.DeliveryId, request.DeliveryId);
            Assert.IsNull(request.EvidenceRefs);
            var card = await delivery.ReadAsync(Ws, id, User.Id, false, false, default);
            Assert.AreEqual(row.Version, card.TaskVersion);
            Assert.AreEqual(request, card.Requests.Single());
            Assert.IsFalse(card.CanAccept);
            return request;
        }

        await SetScopes("Source/Tasks");
        await Apply();
        await Start(0);
        await Deliver(0);
        var first = await Pending("research");
        await Decide(0, "rejected", "补证据");
        Assert.IsEmpty((await inbox.ReadAsync(Ws, User.Id, false, default)).Items);
        await Start(0);
        await Deliver(0);
        var redo = await Pending("research");
        Assert.AreNotEqual(first.DeliveryId, redo.DeliveryId);
        Assert.AreEqual(2, redo.Round);
        await Decide(0);
        Assert.IsEmpty((await inbox.ReadAsync(Ws, User.Id, false, default)).Items);
        await Start(1);
        await Deliver(1);
        await Pending("plan");
        await Decide(1);
        await Start(2);
        await Deliver(2);
        Assert.IsEmpty((await inbox.ReadAsync(Ws, User.Id, false, default)).Items);
        await Start(3, "b");
        await Deliver(3, "b");
        var approval = await Pending("approve");
        await Decide(4);
        Assert.IsEmpty((await inbox.ReadAsync(Ws, User.Id, false, default)).Items);
        await Act(5, "stage_rollback", new() { TargetStageKey = "approve", Reason = "复核范围",
            ExpectedTaskVersion = await Version(), ExpectedVersion = (await Room()).Stages[5].Version });
        var reopened = await Pending("approve");
        Assert.AreEqual(approval.StageId, reopened.StageId);
        Assert.AreEqual(2, reopened.Round);
        Assert.IsNull(reopened.DeliveryId);
        await Decide(4);
        Assert.IsEmpty((await inbox.ReadAsync(Ws, User.Id, false, default)).Items);
        Assert.IsEmpty((await delivery.ReadAsync(Ws, id, User.Id, false, false, default)).Requests);
    }

    [TestMethod]
    public async Task StageInboxFollowsWritableInitiatorThenCreatorWithinWorkspace()
    {
        var inbox = await StageInboxAsync();
        await using var db = factory.CreateDbContext();
        var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == Ws);
        var initiator = await db.WorkspaceMembers.Include(m => m.User).SingleAsync(m => m.User.UserId == "reader");
        initiator.AccessLevel = WorkspaceAccessPolicy.Write;
        db.WorkspaceMembers.Add(new() { User = initiator.User, AccessLevel = WorkspaceAccessPolicy.Write,
            Workspace = new() { WorkspaceId = "other", Slug = "other", TeamEntityId = workspace.TeamEntityId } });
        await db.SaveChangesAsync();
        await store.CreateTaskAsync(new() { WorkspaceId = "other", Title = "other", CreatedBy = "reader" });
        await Apply();
        await Act(0, "stage_dispatch", new() { AgentId = "a" }, new("reader", true));
        var stage = await Deliver(0);
        Assert.AreEqual(stage.StageId, (await inbox.ReadAsync(Ws, "reader", false, default)).Items.Single().Requests.Single().StageId);
        Assert.IsEmpty((await inbox.ReadAsync(Ws, User.Id, false, default)).Items);
        Assert.IsEmpty((await inbox.ReadAsync(Ws, "admin", true, default)).Items);
        Assert.IsEmpty((await inbox.ReadAsync("other", "reader", false, default)).Items);
        initiator.AccessLevel = WorkspaceAccessPolicy.ReadOnly;
        await db.SaveChangesAsync();
        Assert.IsEmpty((await inbox.ReadAsync(Ws, "reader", false, default)).Items);
        var delivery = new TaskDeliveryReader(factory, inbox);
        Assert.IsEmpty((await delivery.ReadAsync(Ws, id, "reader", false, false, default)).Requests);
        Assert.AreEqual(stage.StageId, (await inbox.ReadAsync(Ws, User.Id, false, default)).Items.Single().Requests.Single().StageId);
    }

    [TestMethod]
    public async Task StageInboxBatchesCardsAndPreservesOtherRequestsWhenStageIsUnavailable()
    {
        var reads = 0;
        var counted = new PlatformDbContextFactory(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(keep.ConnectionString).LogTo(_ => reads++, [RelationalEventId.CommandExecuted]).Options);
        var inbox = await StageInboxAsync(counted);
        await Apply();
        await Start(0);
        await Deliver(0);
        Assert.HasCount(1, (await inbox.ReadAsync(Ws, User.Id, false, default)).Items);
        var singleReads = reads;
        Assert.IsGreaterThan(0, singleReads);
        id = await Create();
        await Apply();
        await Start(0);
        await Deliver(0);
        await using var db = factory.CreateDbContext();
        var card = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == id);
        card.Status = WorkspaceTaskStatus.Blocked;
        card.BlockerKind = "needs_input";
        await db.SaveChangesAsync();
        reads = 0;
        var rows = (await inbox.ReadAsync(Ws, User.Id, false, default)).Items;
        Assert.AreEqual(singleReads, reads);
        Assert.HasCount(2, rows);
        CollectionAssert.AreEqual(new[] { "stage", "reply" },
            rows.Single(r => r.TaskId == id).Requests.Select(r => r.Kind).ToArray());

        card.DispatchPolicyTemplateId = "research_only";
        await db.SaveChangesAsync();
        var remaining = (await inbox.ReadAsync(Ws, User.Id, false, default)).Items.Single(r => r.TaskId == id);
        Assert.AreEqual("reply", remaining.Requests.Single().Kind);
        card.DispatchPolicyTemplateId = StagePolicy.Standard;
        card.CurrentGateRunId = "checking";
        await db.SaveChangesAsync();
        var checking = (await inbox.ReadAsync(Ws, User.Id, false, default)).Items.Single(r => r.TaskId == id);
        Assert.AreEqual("reply", checking.Requests.Single().Kind);
        card.CurrentGateRunId = null;
        card.Status = WorkspaceTaskStatus.Failed;
        await db.SaveChangesAsync();
        Assert.IsFalse((await inbox.ReadAsync(Ws, User.Id, false, default)).Items.Any(r => r.TaskId == id));
    }
}
