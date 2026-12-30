using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingCode.Goals;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Goals;
using PuddingPlatform.Services.Reviews;

namespace PuddingPlatform.Services.Tasks;

public sealed record TaskDeliveryCheck(string Id, string Requirement, bool Passed,
    string Conclusion, string Source, IReadOnlyList<string> EvidenceRefs);

public sealed record DeliveryTestSummary(int Passed, int Executed, string[]? Tests);
public sealed record DeliverySignature(string ReviewerAgentId, DateTimeOffset SignedAtUtc, string Commit,
    int FileCount, int AddedLines, int RemovedLines, IReadOnlyList<DeliveryTestSummary> Reports, string[]? Files, string? Diff);

public sealed record TaskDeliverySnapshot(string TaskId, int TaskVersion, int? DeliveryVersion,
    DateTimeOffset SnapshotAtUtc, string? VerificationId, bool IsComplete, bool CanAccept, bool Checking, string? Gap,
    IReadOnlyList<TaskDeliveryCheck> Checks, IReadOnlyList<TaskInboxRequest> Requests,
    int Participants, IReadOnlyList<TaskPost>? Posts, DeliverySignature? Signature = null,
    string? UnclaimedAgentId = null, string? WithdrawableAssignmentId = null,
    string? SubmittableDeliverableId = null, bool? AutomaticChecksConfigured = null,
    bool CanCompleteTodo = false, bool CanStopExecution = false);

/// <summary>One card, one snapshot. Neither the discussion cursor nor a previous verification is a delivery selector.</summary>
internal sealed class TaskDeliveryReader(IDbContextFactory<PlatformDbContext> factory, TaskInboxReader inbox)
{
    internal async Task<TaskDeliverySnapshot> ReadAsync(string workspace, string id, string actor, bool admin,
        bool includePosts, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.OpenConnectionAsync(ct);
        await using var tx = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await db.Database.UseTransactionAsync(tx, ct);
        var task = await db.WorkspaceTasks.AsNoTracking()
            .SingleOrDefaultAsync(t => t.WorkspaceId == workspace && t.TaskId == id, ct)
            ?? throw new TaskStoreException(TaskErrorCode.TaskNotFound, "找不到此任务，请返回列表刷新。", id);
        var now = DateTimeOffset.UtcNow;
        var ended = TaskExecutionViewReader.Ended(task.Status);
        var facts = await TaskConclusionGate.ReadAsync(db, task, ct);
        var participants = await db.TaskComments.Where(c => c.WorkspaceId == workspace && c.TaskId == id &&
            c.AuthorKind != TaskCommentAuthorKind.System).Select(c => new { c.AuthorKind, c.AuthorId })
            .Distinct().CountAsync(ct);
        var posts = includePosts
            ? await TaskDiscussionService.Posts(db, workspace, id, null, filesOnly: true).ToListAsync(ct)
            : null;
        var conclusion = ended ? await db.TaskEvents.AsNoTracking()
            .Where(e => e.WorkspaceId == workspace && e.TaskId == id &&
                (e.EventType == TaskEventType.TaskCompleted || e.EventType == TaskEventType.TaskClosed ||
                 e.EventType == TaskEventType.TaskCancelled || e.EventType == TaskEventType.TaskReopened))
            .OrderByDescending(e => e.Sequence).FirstOrDefaultAsync(ct) : null;
        var accepted = conclusion is { EventType: TaskEventType.TaskCompleted, DecisionCode: "acceptance_verified" }
            ? conclusion.CorrelationId : null;
        var receipt = ended && accepted == null ? null
            : await TaskConclusionGate.ReadReceiptAsync(db, task, facts, accepted, ct);
        var personal = await inbox.ReadSnapshotAsync(db, workspace, actor, admin, id, ct, facts, receipt);
        var requests = personal.Items.SingleOrDefault()?.Requests ?? [];
        var complete = personal.IsComplete && receipt?.Available != false && (accepted == null || receipt?.Id == accepted);
        var canAccept = task.CurrentGateRunId == null && complete && admin && (task.Status is WorkspaceTaskStatus.Ready or WorkspaceTaskStatus.NeedsReview)
            && receipt is { Id: not null, Gap: null };
        var version = receipt?.Version;
        var checks = receipt?.Checks;
        var checking = false;
        var gap = receipt?.Gap;
        var ruleGap = inbox.AutomaticCheckGap(workspace, id);
        var automatic = ruleGap == null;
        // Goal settlement records a binding and a completed event instead of issuing a manual receipt.
        // Its progress may be displayed, but cannot authorize manual acceptance.
        if (receipt?.Id == null && receipt?.Available != false && accepted == null &&
            ((!ended && task.ActiveAssignmentId != null) ||
                conclusion is { EventType: TaskEventType.TaskCompleted, CausationId: not null }))
        {
            var bindingId = conclusion?.CausationId;
            var goalId = conclusion?.CorrelationId;
            var bound = await (from b in db.TaskGoalBindings
                join g in db.GoalRuns on b.GoalRunId equals g.GoalRunId
                where b.WorkspaceId == workspace && g.WorkspaceId == workspace && b.TaskId == id &&
                    (ended ? b.BindingId == bindingId && b.GoalRunId == goalId :
                        b.Status == "active" && b.ReleasedAtUtc == null && b.AgentInstanceId == g.AgentInstanceId &&
                        b.AssignmentId == task.ActiveAssignmentId && b.ExpectedTaskVersion == task.Version)
                select new { g.GoalRunId, g.Status, g.ActivationEpoch, g.ObjectiveVersion, b.ExpectedTaskVersion }).SingleOrDefaultAsync(ct);
            if (bound != null)
            {
                var contract = await db.GoalAcceptanceContracts.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.GoalRunId == bound.GoalRunId && x.ActivationEpoch == bound.ActivationEpoch &&
                    x.ObjectiveVersion == bound.ObjectiveVersion, ct);
                var records = await db.GoalCheckRecords.AsNoTracking().Where(x =>
                    x.GoalRunId == bound.GoalRunId && x.ActivationEpoch == bound.ActivationEpoch).ToListAsync(ct);
                var turn = await db.GoalVerifications.Where(x => x.GoalRunId == bound.GoalRunId &&
                    x.ActivationEpoch == bound.ActivationEpoch).OrderByDescending(x => x.IterationNo)
                    .Select(x => x.SourceTurnId).FirstOrDefaultAsync(ct);
                var rows = new List<TaskDeliveryCheck>();
                var specs = GoalVerificationPersistence.ReadChecks(contract?.ChecksJson);
                var criteria = GoalVerificationPersistence.ReadCriteria(contract?.CriteriaJson);
                var progressGap = TaskConclusionGate.AcceptanceGap(task, facts, criteria, specs,
                    GoalVerificationPersistence.ReadReports(records), turn, rows);
                checking = !ended && bound.Status == GoalPhase.Active && records.Any(r =>
                    r.Status == GoalCheckRecordStatuses.Leased && r.LeaseUntilUtc > now && !string.IsNullOrEmpty(r.LeaseOwner) &&
                    specs.Any(s => s != null && s.CheckId == r.CheckId && s.CriterionId == r.CriterionId &&
                        s.CriterionRevision == r.CriterionRevision && s.DefinitionHash == r.DefinitionHash &&
                        s.InputFingerprint == r.InputFingerprint && rows.Any(row => row.Id == r.CriterionId)));
                if (rows.Count > 0) gap = checking ? "机检进行中，请等待本版检查完成。" : progressGap;
                checks = rows;
                version = bound.ExpectedTaskVersion;
            }
        }
        if (task.CurrentGateRunId is { } runId && (!ended || conclusion?.DecisionCode == "gate_verified"))
        {
            var phase = await db.Database.SqlQuery<string>($"""
                SELECT status AS Value FROM gate_runs WHERE gate_run_id={runId} AND workspace_id={workspace}
                  AND target_id={id} AND delivery_revision={task.DeliveryRevision}
                """).SingleOrDefaultAsync(ct);
            checking = !ended && phase is not ("approval" or "attention") && (phase != "queued" || automatic);
            gap = phase switch
            {
                "queued" when !automatic => ruleGap,
                "approval" => "等待指定管理员批准本版交付。",
                "attention" => task.BlockerReason,
                "review" => "机检通过，独立核验中。",
                _ => "本轮交付已提交，等待平台验收。"
            };
            var settled = ended && phase == "settled" && conclusion?.CorrelationId == task.CompletionReceiptId &&
                (await TaskGateStore.VerifiedDeliveriesAsync(db, workspace, [id], ct)).Contains(id);
            if (settled || (!ended && phase == "approval"))
            {
                var preview = includePosts && admin &&
                    await WorkspaceAccessQuery.FindUserTypeAsync(db, workspace, actor, WorkspaceAccessPolicy.Write, ct) == UserType.Admin;
                var signed = await SignedAsync(db, task, runId, preview, ct);
                return new(id, task.Version, null, now, settled ? task.CompletionReceiptId : null,
                    complete && signed != null, false, false, settled ? null : gap,
                    signed?.Checks ?? [], requests, participants, posts, signed?.Signature, CanStopExecution: facts.Busy);
            }
        }
        var actionable = admin && complete && !ended && !canAccept && !checking && task.CurrentGateRunId == null;
        var latest = posts?.FirstOrDefault(p => p.Deliverable);
        var submit = actionable && !facts.Busy && TaskStateMachine.CanSubmitVerification(task.Status) &&
            !string.IsNullOrWhiteSpace(task.AcceptanceCriteria) && latest != null &&
            (latest.FileSize > 0 || !string.IsNullOrWhiteSpace(latest.Content));
        return new(id, task.Version, version, now, receipt?.Id, complete, canAccept, checking, ended ? null : gap,
            checks ?? [], requests, participants, posts, UnclaimedAgentId: facts.UnclaimedAgentId,
            WithdrawableAssignmentId: actionable && facts.UnclaimedAgentId != null ? task.ActiveAssignmentId : null,
            SubmittableDeliverableId: submit ? latest!.CommentId : null, AutomaticChecksConfigured: automatic,
            CanCompleteTodo: !ended && complete && !checking && !canAccept &&
                await TaskConclusionGate.TodoRejectionAsync(db, task, facts, ct) == null,
            CanStopExecution: facts.Busy);
    }

    // Count only frozen unified-diff hunks. Keep source, paths and test names out of restricted snapshots.
    internal static (int Added, int Removed) CountChanges(string diff)
    {
        int added = 0, removed = 0;
        var inHunk = false;
        foreach (var line in diff.AsSpan().EnumerateLines())
        {
            if (line.StartsWith("diff --git ")) inHunk = false;
            if (line.StartsWith("@@ ")) inHunk = true;
            if (!inHunk || line.IsEmpty) continue;
            if (line[0] == '+') added++;
            if (line[0] == '-') removed++;
        }
        return (added, removed);
    }

    // Bind the job to its exact frozen input. A configured reviewer or a green status alone is not a signature.
    // Keep raw changes and test names behind the same admin check as VerificationEvidence.
    private static async Task<(TaskDeliveryCheck[] Checks, DeliverySignature Signature)?> SignedAsync(
        PlatformDbContext db, WorkspaceTaskEntity task, string run, bool preview, CancellationToken ct)
    {
        var lease = await db.Database.SqlQuery<TaskGateLease>($"""
            SELECT gate_run_id Id,workspace_id Workspace,target_id TaskId,assignment_id Assignment,
                source Source,initiator Initiator,delivery_revision Revision,contract_version Contract,snapshot_json Submission,
                required_checks_json Required,attempt Attempt,lease_generation Generation,'' Owner,deadline_utc Deadline
            FROM gate_runs WHERE gate_run_id={run} AND target_id={task.TaskId} AND workspace_id={task.WorkspaceId}
                AND delivery_revision={task.DeliveryRevision} AND action='complete' AND target_kind='task'
                AND source IN ('post','assignment','workflow') AND deadline_utc IS NOT NULL
            """).SingleOrDefaultAsync(ct);
        if (lease == null || await TaskGateQueue.SnapshotAsync(db, run, ct) is not { } snapshot ||
            snapshot.Policy.AuthorId == snapshot.Policy.ReviewerAgentId) return null;
        var record = await db.ReviewJobs.AsNoTracking().SingleOrDefaultAsync(j => j.JobId == lease.JobId, ct);
        if (record == null) return null;
        var job = ReviewJobStore.ToView(record);
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT report AS Value FROM gate_machine_reports WHERE run_id={run} ORDER BY check_id
            """).ToListAsync(ct);
        var reports = rows.Select(GateJson.Read<TaskGateReport>).ToArray();
        if (reports.Length == 0 || !new TaskGateReview(lease, snapshot, reports).Passed(job)) return null;
        var criteria = job.Outcome!.Criteria.ToDictionary(c => c.CriterionId);
        var checks = snapshot.Requirements.Select((text, i) =>
        {
            var key = $"criterion-{i + 1}";
            var refs = criteria[key].EvidenceIds.Select(id => $"gate://{run}/{id}").ToArray();
            return new TaskDeliveryCheck(key, text, true, "自动测试与独立验收通过", "受控检查", refs);
        }).ToArray();
        var tests = reports.Select(r => new DeliveryTestSummary(r.Baseline.Passed, r.Baseline.Executed,
            preview ? r.Baseline.Targets : null)).ToArray();
        var (added, removed) = CountChanges(snapshot.Diff);
        return (checks, new(snapshot.Policy.ReviewerAgentId, job.UpdatedAt, snapshot.Commit, snapshot.Files.Length,
            added, removed, tests, preview ? snapshot.Files : null, preview ? snapshot.Diff : null));
    }
}
