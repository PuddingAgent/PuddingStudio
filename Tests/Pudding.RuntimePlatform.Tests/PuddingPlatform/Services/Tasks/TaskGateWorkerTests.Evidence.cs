using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    private TaskCommandService EvidenceCommands => new(new SqliteWorkspaceTaskStore(_factory), _factory);

    private async Task<string> EvidenceCardAsync()
    {
        var path = _root.CreateSubdirectory("repository").FullName;
        await GitAsync(path, "init", "-b", "main");
        await GitAsync(path, "commit", "--allow-empty", "-m", "base");
        await GitAsync(path, "checkout", "-b", "fix");
        await using var db = _factory.CreateDbContext();
        (await db.Workspaces.SingleAsync(w => w.WorkspaceId == "ws")).ProjectBasePath = path;
        db.WorkspaceTasks.Add(new() { WorkspaceId = "ws", TaskId = "card", Title = "Fix", TaskType = "code",
            WorkItemKind = "defect", Description = "点击保存，期望成功", Status = WorkspaceTaskStatus.Ready });
        db.TaskComments.Add(new() { WorkspaceId = "ws", TaskId = "card", CommentId = "plan",
            AuthorKind = TaskCommentAuthorKind.Agent, AuthorId = "writer", Content = "修正边界并验证" });
        await db.SaveChangesAsync();
        await EvidenceCommands.EvidenceAsync("ws", "card", "owner", false, "checklist_update", new()
        {
            ExpectedVersion = 1, StepKey = TaskEvidence.Triage, Status = "done", AcceptanceCriteria = "保存成功"
        }, default);
        return path;
    }

    private async Task<JsonElement> ChangeAsync(TaskEvidenceInput input, string actor = "writer",
        string action = "checklist_update") => JsonSerializer.SerializeToElement(
            await EvidenceCommands.EvidenceAsync("ws", "card", actor, actor != "owner", action, input, default),
            JsonSerializerOptions.Web);

    private async Task PlanAsync()
    {
        await ChangeAsync(new() { ExpectedVersion = 2, StepKey = TaskEvidence.Research, Status = "skipped", SkipReason = "已定位" });
        await ChangeAsync(new() { ExpectedVersion = 3, StepKey = TaskEvidence.Plan, Status = "done",
            CommentId = "plan", TestSpec = ["dotnet test 应通过"] });
    }

    private async Task<string> ImplementAsync(string path)
    {
        await DeliverAsync(new() { Worktree = path }, false);
        var head = await GitAsync(path, "rev-parse", "HEAD");
        await ChangeAsync(new() { ExpectedVersion = 4, StepKey = TaskEvidence.Implement, Status = "done",
            Branch = "fix", HeadCommit = head, ExecutedChecks = ["dotnet test"], Summary = "通过 1 项" });
        return head;
    }

    [TestMethod]
    public async Task Evidence_MissingOrInvalidProofCannotCloseOrSkip()
    {
        await EvidenceCardAsync();
        var error = await Assert.ThrowsExactlyAsync<TaskStoreException>(() => EvidenceCommands.ApplyCommandAsync(
            "ws", "card", TaskCommand.Close, 2, reason: "done", updatedBy: "owner"));
        Assert.AreEqual(409, TaskWireMaps.ErrorCodeToHttpStatus(error.ErrorCode));
        Assert.HasCount(5, error.MissingSteps!);
        foreach (var key in new[] { TaskEvidence.Research, TaskEvidence.Plan, TaskEvidence.Implement, TaskEvidence.Verify })
            await Assert.ThrowsExactlyAsync<TaskStoreException>(() => ChangeAsync(new()
                { ExpectedVersion = 2, StepKey = key, Status = "skipped", SkipReason = "  " }));
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => ChangeAsync(new()
            { ExpectedVersion = 2, StepKey = TaskEvidence.Research, Status = "done", CommentId = "foreign" }));
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => new SqliteWorkspaceTaskStore(_factory)
            .UpdateTaskAsync(new() { TaskId = "card", ExpectedVersion = 2, AcceptanceCriteria = "替换" }));
    }

    [TestMethod]
    public async Task Evidence_RequiresVersionedBasisAndKeepsRegression()
    {
        await EvidenceCardAsync();
        await PlanAsync();
        var edit = new TaskEvidenceInput { ExpectedVersion = 4, StepKey = TaskEvidence.Plan,
            Status = "done", TestSpec = ["验证新边界"], CommentId = "plan" };
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => ChangeAsync(edit));
        var view = await ChangeAsync(edit with { Reason = "补齐边界" });
        Assert.AreEqual(2, view.GetProperty("testSpecVersion").GetInt32());
        Assert.AreEqual("点击保存，期望成功", view.GetProperty("testSpec")[0].GetString());
        await using var db = _factory.CreateDbContext();
        Assert.IsTrue(await db.TaskComments.AnyAsync(x => x.Content.Contains("补齐边界") && x.Content.Contains("dotnet test")));
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => ChangeAsync(edit with { Reason = "旧版本" }));
    }

    [TestMethod]
    public async Task Evidence_IndependentSignatureAndRealTrunkAreBothRequired()
    {
        var path = await EvidenceCardAsync();
        await PlanAsync();
        var head = await ImplementAsync(path);
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => ChangeAsync(new() { ExpectedVersion = 5,
            ReviewerId = "WRITER" }, action: "request_review"));
        var view = await ChangeAsync(new() { ExpectedVersion = 5 }, action: "request_review");
        var reviewId = view.GetProperty("steps")[4].GetProperty("evidence").GetProperty("reviewId").GetString();
        Assert.Contains("Boundary.cs", view.GetProperty("steps")[3].GetProperty("evidence").GetProperty("diff").GetString()!);
        var signed = new TaskEvidenceInput { ExpectedVersion = 6, ReviewId = reviewId, Decision = "passed", Summary = "逐项通过" };
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => ChangeAsync(signed, action: "verify_signoff"));
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => ChangeAsync(signed with { ReviewId = "old" }, "reviewer", "verify_signoff"));
        var passed = await ChangeAsync(signed, "reviewer", "verify_signoff");
        Assert.IsTrue(passed.GetProperty("readyToMerge").GetBoolean());
        var merge = new TaskEvidenceInput { ExpectedVersion = 7, StepKey = TaskEvidence.Merge, Status = "done", MergeCommit = head };
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => ChangeAsync(merge, "owner"));
        await GitAsync(path, "checkout", "main");
        await GitAsync(path, "merge", "--ff-only", "fix");
        await ChangeAsync(merge, "owner");
        var closed = await EvidenceCommands.ApplyCommandAsync("ws", "card", TaskCommand.Close, 8, reason: "通过", updatedBy: "owner");
        Assert.AreEqual(WorkspaceTaskStatus.Closed, closed.Status);
    }
}
