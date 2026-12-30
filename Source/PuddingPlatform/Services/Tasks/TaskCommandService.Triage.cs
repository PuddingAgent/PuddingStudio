using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

public sealed partial class TaskCommandService
{
    // The version read by the converter is checked inside the same writer transaction as
    // the new card, both links, template, comment and decision. No runnable orphan on failure.
    internal static async Task<(WorkspaceTask Source, WorkspaceTask? Target)> DecideTriageAsync(
        IDbContextFactory<PlatformDbContext> factory, string ws, string id, int? version, string? actor,
        string action, string? reason, TaskPriority? priority, string? module, string? template,
        CreateTaskRequest? conversion, CancellationToken ct, string? criteria = null)
    {
        RequireActor(id, actor);
        if (action is not ("accept" or "need_info" or "reject") ||
            action != "accept" && string.IsNullOrWhiteSpace(reason))
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请选择分诊操作，追问或拒绝时需填写原因。", id);

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await LoadCurrentAsync(db, ws, id, version, ct);
        if (row.Status != WorkspaceTaskStatus.Backlog || row.ConvertedToTaskId != null ||
            row.TriageState is not (TaskTriage.Pending or TaskTriage.NeedInfo)
                && !(row.TriageState == TaskTriage.Accepted && row.WorkItemKind == "issue" && action == "accept") ||
            row.WorkItemKind is not ("issue" or "defect") || row.CurrentGateRunId != null)
            throw TaskConclusionGate.Conflict(id, "仅可分诊未立项的问题或缺陷，请刷新任务。");
        await RequireEndableAsync(db, row, false, ct);

        var writer = (SqliteTransaction)tx.GetDbTransaction();
        WorkspaceTask? target = null;
        string? recipient = null;
        if (action == "accept")
        {
            if (priority.HasValue) row.Priority = priority.Value;
            if (!string.IsNullOrWhiteSpace(module))
            {
                await SqliteWorkspaceTaskStore.EnsureModuleExistsAsync(db, ws, module.Trim(), ct);
                row.ModuleId = module.Trim();
            }
            row.TriageState = TaskTriage.Accepted;
            criteria = string.IsNullOrWhiteSpace(criteria) ? row.AcceptanceCriteria : criteria;
            // A report with only a title has no business criteria to freeze. Keep step one pending
            // until the developer explicitly supplies them, never treat a symptom as an AC.
            if (string.IsNullOrWhiteSpace(criteria)) criteria = null;
            if (conversion != null)
            {
                var draft = SqliteWorkspaceTaskStore.PrepareTask(conversion, DateTimeOffset.UtcNow);
                target = await SqliteWorkspaceTaskStore.WriteCreatedTaskAsync(draft, writer, ct);
                row.Resolution = "converted";
                row.ConvertedToTaskId = target.TaskId;
                var created = await TaskStageService.Card(db, ws, target.TaskId, ct);
                if (criteria != null) await TaskEvidence.LockAsync(db, created, actor!, criteria, ct);
                if (target.DispatchPolicyTemplateId != null)
                {
                    await TaskStageService.SyncPatch(db, created, actor, false, ct);
                }
            }
            else if (template != null)
            {
                if (!TaskTriage.CanDispatch(row)) throw TaskTriage.Required(id);
                row.DispatchPolicyTemplateId = template;
                await TaskStageService.SyncPatch(db, row, actor, false, ct);
            }
            if (criteria != null && conversion == null && TaskTriage.CanDispatch(row))
                await TaskEvidence.LockAsync(db, row, actor!, criteria, ct);
        }
        else if (action == "need_info")
        {
            row.TriageState = TaskTriage.NeedInfo;
            recipient = row.ReporterUserId;
        }
        else
        {
            row.TriageState = TaskTriage.Rejected;
            row.Resolution = "wont_fix";
            row.Status = WorkspaceTaskStatus.Closed;
        }
        if (!string.IsNullOrWhiteSpace(reason))
            ReviewComment(db, row, actor!, reason, null, null);
        await RecordActionAsync(db, row, actor!, action == "reject" ? TaskEventType.TaskClosed : TaskEventType.TaskUpdated,
            "triage." + action, null, ct, recipient);
        var source = await SqliteWorkspaceTaskStore.ReadTaskAsync(writer.Connection!, writer, ws, id, ct);
        if (target != null)
            target = await SqliteWorkspaceTaskStore.ReadTaskAsync(writer.Connection!, writer, ws, target.TaskId, ct);
        await tx.CommitAsync(ct);
        return (source!, target);
    }

    internal async Task<WorkspaceTask> QaVerifyAsync(string ws, string id, int? version, string? actor,
        string decision, string? reason, string? release, string? name, byte[]? image, CancellationToken ct)
    {
        RequireActor(id, actor);
        if (decision is not ("passed" or "rejected") || decision == "rejected" && string.IsNullOrWhiteSpace(reason))
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请选择复测结果，未通过时请填写失败说明。", id);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await LoadCurrentAsync(db, ws, id, version, ct);
        if (row.Status != WorkspaceTaskStatus.NeedsReview || row.WorkItemKind is not ("defect" or "requirement") ||
            row.TriageState != TaskTriage.Accepted || row.CurrentGateRunId != null)
            throw TaskConclusionGate.Conflict(id, "只有待复测且未在验收中的缺陷或需求可提交复测结果。");
        await RequireEndableAsync(db, row, false, ct);
        string? recipient = null;
        var passed = decision == "passed";
        row.DispatchPolicyTemplateId = null;
        if (passed)
        {
            await TaskEvidence.RequireCloseAsync(db, row, actor!, ct);
            recipient = row.ReporterUserId;
            // QA closes the feedback loop without signing a machine verification receipt.
            row.Status = WorkspaceTaskStatus.Closed;
            row.Resolution = "completed";
            row.FixedInReleaseId = string.IsNullOrWhiteSpace(release) ? null : release.Trim();
        }
        else
        {
            row.Status = WorkspaceTaskStatus.Blocked;
            row.BlockerKind = "qa_rejected";
            row.BlockerReason = reason!.Trim();
            row.FixedInReleaseId = null;
            // Prefer the human dispatcher, then the triager, creator or workspace manager.
            var writers = WorkspaceAccessQuery.Users(db, ws, WorkspaceAccessPolicy.Write);
            recipient = await (from e in db.TaskEvents
                join u in writers on e.ActorId equals u.UserId
                where e.WorkspaceId == ws && e.TaskId == id &&
                    (e.EventType == TaskEventType.TaskReserved || e.DecisionCode == "triage.accept")
                orderby e.Sequence descending select u.UserId).FirstOrDefaultAsync(ct)
                ?? await writers.OrderByDescending(u => u.UserId == row.CreatedBy)
                    .ThenByDescending(u => u.UserId == row.UpdatedBy).ThenByDescending(u => u.UserType == UserType.Admin)
                    .ThenBy(u => u.Id).Select(u => u.UserId).FirstOrDefaultAsync(ct);
        }
        ReviewComment(db, row, actor!, (passed ? "复测通过" : "复测未通过") +
            (string.IsNullOrWhiteSpace(reason) ? "" : "，" + reason.Trim()), name, image);
        await RecordActionAsync(db, row, actor!, passed ? TaskEventType.TaskClosed : TaskEventType.TaskBlocked,
            "qa." + decision, null, ct, recipient);
        await tx.CommitAsync(ct);
        return (await _store.GetTaskAsync(ws, id, ct))!;
    }

    private static void ReviewComment(PlatformDbContext db, WorkspaceTaskEntity row, string actor,
        string text, string? name, byte[]? image)
    {
        if (text.Length > 32000)
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "说明过长，请缩短后提交。", row.TaskId);
        var comment = new TaskCommentEntity
        {
            CommentId = Guid.NewGuid().ToString("N"), TaskId = row.TaskId, WorkspaceId = row.WorkspaceId,
            AuthorKind = TaskCommentAuthorKind.User, AuthorId = actor, Content = text.Trim(), CreatedAtUtc = DateTimeOffset.UtcNow
        };
        db.TaskComments.Add(comment);
        if (image != null)
            db.TaskPostDetails.Add(new TaskPostDetailEntity
            {
                CommentId = comment.CommentId, FileName = name, FileSize = image.Length, FileData = image
            });
    }
}
