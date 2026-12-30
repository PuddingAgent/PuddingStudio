using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;

namespace PuddingPlatform.IntegrationTests;

public sealed partial class WorkspaceAuthorizationTests
{
    [TestMethod]
    public async Task LegacyRowsUpgradeTwiceWithoutReclassifyingPriorWork()
    {
        await _db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE WorkspaceMembers DROP COLUMN role;
            ALTER TABLE workspace_tasks DROP COLUMN triage_state;
            ALTER TABLE workspace_tasks DROP COLUMN reporter_user_id;
            ALTER TABLE workspace_tasks DROP COLUMN found_in_release_id;
            ALTER TABLE workspace_tasks DROP COLUMN found_in_artifact_id;
            ALTER TABLE workspace_tasks DROP COLUMN fixed_in_release_id;
            ALTER TABLE task_events DROP COLUMN notify_user_id;
            """);
        for (var pass = 0; pass < 2; pass++)
        {
            await WorkspaceSchemaBootstrapper.EnsureCreatedAsync(_db);
            await PuddingPlatform.Services.Tasks.WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(_db);
        }
        Assert.AreEqual("viewer", await WorkspaceAccessQuery.GetRoleAsync(_db, "default", "ReadOnly"));
        Assert.AreEqual("manager", await WorkspaceAccessQuery.GetRoleAsync(_db, "default", "Manage"));
        var card = await _db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == "foreign-task");
        Assert.AreEqual("accepted", card.TriageState);
        Assert.IsNull(card.ReporterUserId);
    }

    [TestMethod]
    public async Task FiveRolesMapLegacyGrantsAndOnlyManagerChangesMembership()
    {
        As("Write");
        Assert.AreEqual("developer", (await _client.GetFromJsonAsync<JsonElement>(Root)).GetProperty("currentUserRole").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync(Root + "/members",
            new { userId = "company", role = "manager" })).StatusCode);
        As("Manage");
        var added = await _client.PostAsJsonAsync(Root + "/members", new { userId = "company", role = "reporter" });
        Assert.AreEqual(HttpStatusCode.OK, added.StatusCode, await added.Content.ReadAsStringAsync());
        var member = await _db.WorkspaceMembers.AsNoTracking().SingleAsync(m => m.User.UserId == "company");
        var url = Root + "/members/" + member.Id;
        foreach (var role in new[] { "viewer", "reporter", "qa", "developer", "manager" })
        {
            var updated = await _client.PutAsJsonAsync(url, new { role });
            Assert.AreEqual(HttpStatusCode.OK, updated.StatusCode, await updated.Content.ReadAsStringAsync());
            Assert.AreEqual(role, await WorkspaceAccessQuery.GetRoleAsync(_db, "default", "company"));
            Assert.AreEqual(WorkspaceRoles.Level(role), await WorkspaceAccessQuery.GetEffectiveAccessAsync(_db, "default", "company"));
            Assert.AreEqual(role == "manager", WorkspaceRoles.Allows(role, WorkspaceCapability.ApprovalPolicy));
            Assert.AreEqual(role == "manager", WorkspaceRoles.Allows(role, WorkspaceCapability.ReleasePublish));
        }
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PutAsJsonAsync(url, new { role = "admin" })).StatusCode);
        As("Write");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PutAsJsonAsync(url, new { role = "viewer" })).StatusCode);
    }

    [TestMethod]
    [DataRow("accept")]
    [DataRow("reject")]
    public async Task RejectOrAcceptDefectRequiresDeveloperAndRecordsDecision(string action)
    {
        await RoleAsync("qa");
        var id = (await SubmitFeedback("/tasks", "defect")).GetProperty("taskId").GetString();
        var url = Root + "/tasks/" + id;
        As("Write");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await _client.PostAsJsonAsync(url + "/triage", new { action = "reject" })).StatusCode);
        var result = await _client.PostAsJsonAsync(url + "/triage", new { action, reason = "已核对", expectedVersion = 1 });
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode, await result.Content.ReadAsStringAsync());
        var row = await _db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == id);
        Assert.AreEqual("已核对", (await _db.TaskComments.SingleAsync()).Content);
        if (action == "reject")
        {
            Assert.AreEqual("rejected", row.TriageState);
            Assert.AreEqual(WorkspaceTaskStatus.Closed, row.Status);
        }
        else
        {
            Assert.AreEqual("accepted", row.TriageState);
            var ready = await _client.PatchAsJsonAsync(url, new { expectedVersion = row.Version, status = "Ready" });
            Assert.AreEqual(HttpStatusCode.OK, ready.StatusCode, await ready.Content.ReadAsStringAsync());
            var assigned = await _client.PostAsJsonAsync(url + "/assign", new { expectedVersion = row.Version + 1, agentId = "a" });
            Assert.AreEqual(HttpStatusCode.OK, assigned.StatusCode, await assigned.Content.ReadAsStringAsync());
            Assert.AreEqual(1, await _db.TaskDispatchOutbox.CountAsync());
        }
    }

    [TestMethod]
    public async Task EvidenceRequiresIndependentSignoffAndReturnsSpecificMissingSteps()
    {
        await RoleAsync("qa");
        var id = (await SubmitFeedback("/tasks", "defect")).GetProperty("taskId").GetString();
        var url = Root + "/tasks/" + id;
        As("Write");
        var approved = await _client.PostAsJsonAsync(url + "/triage", new
        {
            action = "accept", expectedVersion = 1, acceptanceCriteria = "页面可正常打开"
        });
        Assert.AreEqual(HttpStatusCode.OK, approved.StatusCode, await approved.Content.ReadAsStringAsync());
        var state = await _client.GetFromJsonAsync<JsonElement>(url + "/checklist?view=evidence");
        Assert.AreEqual(7, state.GetProperty("steps").GetArrayLength());
        Assert.AreEqual("页面可正常打开", state.GetProperty("acceptanceCriteria").GetString());
        Assert.AreEqual(JsonValueKind.Array, (await _client.GetFromJsonAsync<JsonElement>(url + "/checklist")).ValueKind);
        var skipped = await _client.PatchAsJsonAsync(url + "/checklist/research", new
            { expectedVersion = 2, status = "skipped", skipReason = "已查明" });
        Assert.AreEqual(HttpStatusCode.OK, skipped.StatusCode, await skipped.Content.ReadAsStringAsync());
        var close = await _client.PostAsJsonAsync(url + "/close", new { expectedVersion = 3, reason = "关闭" });
        Assert.AreEqual(HttpStatusCode.Conflict, close.StatusCode, await close.Content.ReadAsStringAsync());
        var error = await close.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("task.checklist_incomplete", error.GetProperty("errorCode").GetString());
        Assert.Contains("verificationId", error.GetProperty("missingSteps").ToString());
        As("ReadOnly");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PatchAsJsonAsync(url + "/checklist/research",
            new { expectedVersion = 3, status = "skipped", skipReason = "x" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(url + "/verify-signoff",
            new { expectedVersion = 3, decision = "passed", summary = "x" })).StatusCode);
    }

    private async Task RoleAsync(string role)
    {
        var member = await _db.WorkspaceMembers.SingleAsync(m => m.User.UserId == "ReadOnly");
        // Simulate a stale, more privileged legacy grant. Explicit role wins.
        member.AccessLevel = WorkspaceAccessPolicy.Manage;
        member.Role = role;
        await _db.SaveChangesAsync();
        As("ReadOnly");
    }

    private async Task<JsonElement> SubmitFeedback(string route, string kind)
    {
        var response = await _client.PostAsJsonAsync(Root + route, new
        {
            title = "页面无法打开", workItemKind = kind, reporterUserId = "other", status = "Ready",
            triageState = "accepted", autoDispatchEnabled = true, preferredAgentId = "agent",
            dispatchPolicyTemplateId = "standard", writeScopes = new[] { "Source/" }, priority = "p0",
            dependsOnTaskIds = new[] { "foreign-task" }, foundInReleaseId = "r1", foundInArtifactId = "a1"
        });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [TestMethod]
    [DataRow("viewer")]
    [DataRow("reporter")]
    [DataRow("qa")]
    [DataRow("unknown")]
    public async Task LimitedRolesCannotStartAgentsOrManageMembers(string role)
    {
        await RoleAsync(role);
        foreach (var path in new[] { "/tasks/id/assign", "/tasks/id/run-now", "/tasks/id/triage", "/members" })
            Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync(Root + path, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync("/api/sessions",
            new { workspaceId = "default", title = "test", agentTemplateId = "agent" })).StatusCode);
        if (role is "qa" or "reporter")
            Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.GetAsync("/api/sessions?workspaceId=default")).StatusCode);
        if (role != "qa")
            Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync(Root + "/tasks/id/qa-verify",
                new { decision = "passed" })).StatusCode);
        if (role is "viewer" or "unknown")
            Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync(Root + "/issues",
                new { title = "test" })).StatusCode);
    }

    [TestMethod]
    [DataRow("reporter", "/issues", "defect", "issue")]
    [DataRow("reporter", "/tasks", "task", "issue")]
    [DataRow("qa", "/tasks", "defect", "defect")]
    [DataRow("qa", "/issues", "requirement", "issue")]
    public async Task FeedbackIsServerOwnedAndNeverDispatched(string role, string route, string kind, string expected)
    {
        await RoleAsync(role);
        var dto = await SubmitFeedback(route, kind);
        Assert.AreEqual(0, dto.GetProperty("writeScopes").GetArrayLength());
        var id = dto.GetProperty("taskId").GetString();
        var row = await _db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == id);
        Assert.AreEqual(expected, row.WorkItemKind);
        Assert.AreEqual("ReadOnly", row.ReporterUserId);
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, row.Status);
        Assert.AreEqual("pending_triage", row.TriageState);
        Assert.AreEqual("r1", row.FoundInReleaseId);
        Assert.AreEqual("a1", row.FoundInArtifactId);
        Assert.IsFalse(row.AutoDispatchEnabled);
        Assert.IsNull(row.PreferredAgentId);
        Assert.IsNull(row.DispatchPolicyTemplateId);
        Assert.AreEqual(TaskPriority.P3, row.Priority);
        var url = Root + "/tasks/" + id;
        var edited = await _client.PatchAsJsonAsync(url, new { expectedVersion = 1, description = "补充步骤",
            autoDispatchEnabled = true, priority = "p0", status = "Ready" });
        Assert.AreEqual(HttpStatusCode.OK, edited.StatusCode, await edited.Content.ReadAsStringAsync());
        var changed = await _db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == id);
        Assert.AreEqual("补充步骤", changed.Description);
        Assert.IsFalse(changed.AutoDispatchEnabled);
        Assert.AreEqual(TaskPriority.P3, changed.Priority);
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, changed.Status);

        As("Write");
        foreach (var path in new[] { "/assign", "/run-now" })
        {
            var blocked = await _client.PostAsJsonAsync(url + path, new { expectedVersion = changed.Version, agentId = "a" });
            Assert.AreEqual(HttpStatusCode.Conflict, blocked.StatusCode, await blocked.Content.ReadAsStringAsync());
            Assert.AreEqual("task.triage_required",
                (await blocked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        }
        Assert.IsFalse(await _db.TaskAssignmentAttempts.AnyAsync());
        Assert.IsFalse(await _db.TaskDispatchOutbox.AnyAsync());
    }

    [TestMethod]
    public async Task TriageQuestionAndConversionPreserveProvenanceAndVersion()
    {
        await RoleAsync("reporter");
        var id = (await SubmitFeedback("/issues", "issue")).GetProperty("taskId").GetString();
        var url = Root + "/tasks/" + id;
        As("Write");
        var bypass = await _client.PostAsJsonAsync(url + "/convert", new { targetKind = "defect" });
        Assert.AreEqual(HttpStatusCode.Conflict, bypass.StatusCode);
        var ask = await _client.PostAsJsonAsync(url + "/triage", new { action = "need_info", reason = "哪个页面？", expectedVersion = 1 });
        Assert.AreEqual(HttpStatusCode.OK, ask.StatusCode, await ask.Content.ReadAsStringAsync());
        Assert.AreEqual("need_info", (await ask.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("triageState").GetString());
        Assert.AreEqual("哪个页面？", (await _db.TaskComments.SingleAsync()).Content);
        As("ReadOnly");
        Assert.Contains("补充", await _client.GetStringAsync(Root + "/tasks/inbox"));
        As("Write");
        var stale = await _client.PostAsJsonAsync(url + "/triage", new { action = "accept", targetKind = "defect", expectedVersion = 1 });
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
        var invalid = await _client.PostAsJsonAsync(url + "/triage", new { action = "accept", targetKind = "defect",
            expectedVersion = 2, dispatchPolicyTemplateId = "missing" });
        Assert.IsFalse(invalid.IsSuccessStatusCode);
        Assert.AreEqual(1, await _db.WorkspaceTasks.CountAsync(t => t.WorkspaceId == "default"));
        var accepted = await _client.PostAsJsonAsync(url + "/triage", new { action = "accept", targetKind = "defect",
            expectedVersion = 2, priority = "p1" });
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
        var source = await _db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == id);
        Assert.AreEqual("accepted", source.TriageState);
        var target = await _db.WorkspaceTasks.SingleAsync(t => t.TaskId == source.ConvertedToTaskId);
        Assert.AreEqual("accepted", target.TriageState);
        Assert.AreEqual("defect", target.WorkItemKind);
        Assert.AreEqual("ReadOnly", target.ReporterUserId);
        Assert.AreEqual("r1", target.FoundInReleaseId);
        Assert.AreEqual("a1", target.FoundInArtifactId);
        Assert.AreEqual(TaskPriority.P1, target.Priority);
        Assert.AreEqual(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(url + "/assign",
            new { expectedVersion = source.Version, agentId = "a" })).StatusCode);
        As("ReadOnly");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PatchAsJsonAsync(url,
            new { expectedVersion = source.Version, title = "changed" })).StatusCode);
    }

    [TestMethod]
    [DataRow("passed", "requirement")]
    [DataRow("rejected", "defect")]
    public async Task QaOnlyReviewsPendingDeliveryAndNeverLaunchesWork(string decision, string kind)
    {
        var row = new WorkspaceTaskEntity { TaskId = "review", WorkspaceId = "default", WorkItemKind = kind,
            CreatedBy = "Write", Title = "review", Status = WorkspaceTaskStatus.Ready, AutoDispatchEnabled = true };
        _db.WorkspaceTasks.Add(row);
        await _db.SaveChangesAsync();
        await RoleAsync("qa");
        var url = Root + "/tasks/review/qa-verify";
        Assert.AreEqual(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(url, new { decision = "passed" })).StatusCode);
        row.Status = WorkspaceTaskStatus.NeedsReview;
        await _db.SaveChangesAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await _client.PostAsJsonAsync(url, new { decision = "rejected" })).StatusCode);
        using var form = new MultipartFormDataContent
        {
            { new StringContent(decision), "decision" }, { new StringContent("页面仍打不开"), "reason" },
            { new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=")), "file", "shot.png" }
        };
        var result = decision == "passed"
            ? await _client.PostAsJsonAsync(url, new { decision, fixedInReleaseId = "r2" })
            : await _client.PostAsync(url, form);
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode, await result.Content.ReadAsStringAsync());
        await _db.Entry(row).ReloadAsync();
        Assert.IsFalse(row.AutoDispatchEnabled);
        Assert.IsNull(row.DispatchPolicyTemplateId);
        Assert.IsFalse(await _db.TaskDispatchOutbox.AnyAsync());
        if (decision == "passed")
        {
            Assert.AreEqual(WorkspaceTaskStatus.Closed, row.Status);
            Assert.AreEqual("r2", row.FixedInReleaseId);
            Assert.IsNull(row.CompletionReceiptId);
        }
        else
        {
            Assert.AreEqual(WorkspaceTaskStatus.Blocked, row.Status);
            Assert.AreEqual("qa.png", (await _db.TaskPostDetails.SingleAsync()).FileName);
            As("Write");
            Assert.Contains("复测未通过", await _client.GetStringAsync(Root + "/tasks/inbox"));
        }
    }
}
