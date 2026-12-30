using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

// Separate from the user-editable list of acceptance items. Only validated commands write steps.
internal sealed class TaskEvidence
{
    internal const string Schema = """
        CREATE TABLE IF NOT EXISTS workspace_task_checklist_steps(
            task_id TEXT NOT NULL REFERENCES workspace_tasks(task_id) ON DELETE CASCADE,
            step_key TEXT NOT NULL, title TEXT NOT NULL, sort_order INTEGER NOT NULL,
            skippable INTEGER NOT NULL, status TEXT NOT NULL CHECK(status IN ('pending','done','skipped','blocked')),
            skip_reason TEXT, evidence_json TEXT NOT NULL CHECK(json_valid(evidence_json)),
            actor_id TEXT NOT NULL, updated_at_utc TEXT NOT NULL, PRIMARY KEY(task_id,step_key),
            CHECK(status!='skipped' OR (skippable=1 AND length(trim(skip_reason))>0)));
        CREATE TABLE IF NOT EXISTS task_review_notifications(
            review_id TEXT NOT NULL, rejected INTEGER NOT NULL, task_id TEXT NOT NULL
            REFERENCES workspace_tasks(task_id) ON DELETE CASCADE, attempts INTEGER NOT NULL DEFAULT 0,
            due_utc TEXT NOT NULL, PRIMARY KEY(review_id,rejected));
        CREATE TRIGGER IF NOT EXISTS task_evidence_lock BEFORE UPDATE ON workspace_tasks
        WHEN OLD.acceptance_criteria_markdown IS NOT NULL AND
          (NEW.acceptance_criteria IS NOT OLD.acceptance_criteria OR
           NEW.acceptance_criteria_markdown IS NOT OLD.acceptance_criteria_markdown)
        BEGIN SELECT RAISE(ABORT,'task.criteria_locked'); END;
        """;

    internal const string Triage = "triage_approved", Research = "research", Plan = "plan_and_test_spec",
        Implement = "implement_and_self_test", Verify = "independent_verify", Merge = "merge", Close = "archive_and_close";
    internal sealed record Proof(string? CommentId = null, string? Summary = null, string? Regression = null,
        string? BaseCommit = null, string? Branch = null, string? HeadCommit = null, string? Diff = null,
        string[]? ExecutedChecks = null, long? Revision = null, int? SpecVersion = null,
        string? ReviewId = null, string? VerificationId = null, string? MergeCommit = null,
        string? ChangeReason = null, long? PlannedAt = null);
    internal sealed record Step(string StepKey, string Title, bool Skippable, string Required,
        string Status = "pending", string? SkipReason = null, Proof? Evidence = null, string? ActorId = null,
        DateTimeOffset? UpdatedAtUtc = null);
    internal readonly Step[] Steps =
    [
        new(Triage, "立项", false, "acceptanceCriteria"),
        new(Research, "调研", true, "commentId / skipReason"),
        new(Plan, "规划与测试依据", true, "commentId + testSpec / skipReason"),
        new(Implement, "实施与自测", false, "branch + headCommit + executedChecks + summary"),
        new(Verify, "测试与独立验收", false, "verificationId"),
        new(Merge, "代码合并", false, "mergeCommit"),
        new(Close, "归档与关闭", false, "close")
    ];
    internal Step this[string key] => Steps.Single(s => s.StepKey == key);
    internal static bool Required(WorkspaceTaskEntity task) => task.LockedCriteria != null || task.BlockerKind == "task.checklist_incomplete" ||
        task.TaskType is "code" or "coding" or "development" ||
        task.ReporterUserId != null && task.TriageState == TaskTriage.Accepted && task.WorkItemKind is "defect" or "requirement";

    private sealed record Stored(string StepKey, string Status, string? SkipReason, string EvidenceJson,
        string ActorId, DateTimeOffset UpdatedAtUtc);

    internal static async Task<TaskEvidence> ReadAsync(PlatformDbContext db, WorkspaceTaskEntity task, CancellationToken ct)
    {
        var state = new TaskEvidence();
        if (task.LockedCriteria == null) return state;
        var rows = await db.Database.SqlQuery<Stored>($"""
            SELECT step_key StepKey, status Status, skip_reason SkipReason, evidence_json EvidenceJson,
                actor_id ActorId, updated_at_utc UpdatedAtUtc
            FROM workspace_task_checklist_steps WHERE task_id={task.TaskId}
            """).ToListAsync(ct);
        foreach (var row in rows)
        {
            int index = Array.FindIndex(state.Steps, s => s.StepKey == row.StepKey);
            if (index < 0) continue;
            var proof = GateJson.Read<Proof>(row.EvidenceJson);
            // A new delivery, assignment or test basis invalidates the old signature and merge.
            if (index >= 3 && (proof.Revision != task.DeliveryRevision || proof.SpecVersion != task.TestSpecVersion))
                continue;
            state.Steps[index] = state.Steps[index] with { Status = row.Status, SkipReason = row.SkipReason,
                Evidence = proof, ActorId = row.ActorId, UpdatedAtUtc = row.UpdatedAtUtc };
        }
        return state;
    }

    internal string[] Missing(int count) => Steps.Take(count)
        .Where(s => s.Status != "done" && !(s.Status == "skipped" && s.Skippable && !string.IsNullOrWhiteSpace(s.SkipReason)))
        .Select(s => $"{s.StepKey} ({s.Required})").ToArray();

    internal void Require(WorkspaceTaskEntity task, int count)
    {
        var missing = Missing(count);
        if (count >= 5 && (this[Verify].Evidence?.VerificationId == null || this[Verify].ActorId != task.ReviewerActorId ||
            Same(task.ImplementerActorId, task.ReviewerActorId)) && missing.Length == 0)
            missing = ["independent_verify (verificationId)"];
        if (missing.Length != 0)
            throw new TaskStoreException(TaskErrorCode.TaskStateConflict,
                "请先补齐交付证据，当前缺少 " + string.Join("、", missing), task.TaskId) { MissingSteps = missing };
    }

    internal static bool Same(string? a, string? b) =>
        string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    internal async Task SetAsync(PlatformDbContext db, WorkspaceTaskEntity task, string key, string actor,
        Proof proof, CancellationToken ct, string status = "done", string? skip = null)
    {
        var step = this[key];
        var order = Array.IndexOf(Steps, step);
        var now = DateTimeOffset.UtcNow;
        if (order >= 3) proof = proof with { Revision = task.DeliveryRevision, SpecVersion = task.TestSpecVersion };
        Steps[order] = step with { ActorId = actor, Evidence = proof, Status = status, SkipReason = skip, UpdatedAtUtc = now };
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO workspace_task_checklist_steps
              (task_id,step_key,title,sort_order,skippable,status,skip_reason,evidence_json,actor_id,updated_at_utc)
            VALUES({task.TaskId},{key},{step.Title},{order},{step.Skippable},{status},{skip},{GateJson.Serialize(proof)},{actor},{now})
            ON CONFLICT(task_id,step_key) DO UPDATE SET status=excluded.status,skip_reason=excluded.skip_reason,
              evidence_json=excluded.evidence_json,actor_id=excluded.actor_id,updated_at_utc=excluded.updated_at_utc
            """, ct);
    }

    internal static async Task LockAsync(PlatformDbContext db, WorkspaceTaskEntity task, string actor,
        string criteria, CancellationToken ct)
    {
        if (task.LockedCriteria != null || string.IsNullOrWhiteSpace(criteria) || !TaskTriage.CanDispatch(task))
            throw TaskConclusionGate.Conflict(task.TaskId, "请先确认立项并填写验收标准，已锁定的标准不能替换。");
        task.LockedCriteria = task.AcceptanceCriteria = criteria.Trim();
        var regression = task.WorkItemKind == "defect" ? task.Description?.Trim() : null;
        if (!string.IsNullOrWhiteSpace(regression)) task.TestSpecJson = GateJson.Serialize(new[] { regression });
        var state = new TaskEvidence();
        foreach (var step in state.Steps)
            await state.SetAsync(db, task, step.StepKey, actor, new(Regression: step.StepKey == Triage ? regression : null),
                ct, step.StepKey == Triage ? "done" : "pending");
    }

    internal static async Task RequireCloseAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        string actor, CancellationToken ct, bool record = true)
    {
        if (!Required(task)) return;
        var state = await ReadAsync(db, task, ct);
        state.Require(task, 6);
        if (record) await state.SetAsync(db, task, Close, actor, new(VerificationId: state[Verify].Evidence!.VerificationId), ct);
    }

    internal object View(WorkspaceTaskEntity task) => new
    {
        task.TaskId, task.Title, task.Version, acceptanceCriteria = task.LockedCriteria,
        testSpec = task.TestSpecJson == null ? null : GateJson.Read<string[]>(task.TestSpecJson),
        task.TestSpecVersion, task.ImplementerActorId, task.ReviewerActorId, steps = Steps,
        verificationId = this[Verify].Evidence?.VerificationId,
        readyToMerge = this[Verify].Status == "done" && this[Merge].Status != "done"
    };
}
