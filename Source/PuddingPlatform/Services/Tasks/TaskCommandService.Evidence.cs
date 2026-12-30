using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using static PuddingPlatform.Services.Tasks.TaskEvidence;

namespace PuddingPlatform.Services.Tasks;

public sealed partial class TaskCommandService
{
    internal async Task<object> EvidenceAsync(string ws, string id, string? actor, bool agent, string action,
        TaskEvidenceInput input, CancellationToken ct)
    {
        RequireActor(id, actor);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (action == "checklist_get")
        {
            await using var read = await db.Database.BeginTransactionAsync(ct);
            var row = await LoadCurrentAsync(db, ws, id, null, ct);
            return (await ReadAsync(db, row, ct)).View(row);
        }
        if (input.ExpectedVersion <= 0) throw TaskConclusionGate.Conflict(id, "请先读取最新任务版本。");
        var gitProof = await ProbeGitAsync(db, ws, id, action, input, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await LoadCurrentAsync(db, ws, id, input.ExpectedVersion, ct);
        if (TaskStateMachine.IsTerminal(task.Status) || task.CurrentGateRunId != null || !TaskTriage.CanDispatch(task))
            throw TaskConclusionGate.Conflict(id, "请确认任务已立项、未关闭且没有正在运行的自动验收。");
        var state = await ReadAsync(db, task, ct);
        var verify = state[Verify];
        var review = verify.Evidence;
        var key = input.StepKey;
        if (input.SkipReason?.Length > 2000 || input.Reason?.Length > 4000 || input.ReviewerId?.Length > 256 ||
            input.AcceptanceCriteria?.Length > 16000)
            throw TaskConclusionGate.Conflict(id, "说明过长，请精简后提交。");
        var decision = "checklist." + key;
        var who = actor!;
        var assignment = await db.TaskAssignmentAttempts.SingleOrDefaultAsync(a => a.TaskId == id &&
            a.WorkspaceId == ws && a.AttemptId == task.ActiveAssignmentId && a.ReleasedAtUtc == null, ct);
        var implementer = assignment?.AgentId ?? task.ImplementerActorId;
        if ((action == "request_review" || action == "checklist_update" && key is not (Triage or Merge)) &&
            implementer != null && implementer != who)
            throw TaskConclusionGate.Conflict(id, "请由当前实施者提交证据。");
        if (action == "checklist_update")
        {
            if (key is not (Triage or Research or Plan or Implement or Merge) ||
                input.Status is not ("done" or "skipped") ||
                input.Status == "skipped" && (!state[key].Skippable || string.IsNullOrWhiteSpace(input.SkipReason)))
                throw TaskConclusionGate.Conflict(id, "请选择可更新的步骤，跳过调研或规划时请填写理由。");
            if (key != Triage) state.Require(task, 1);
            if (key != Merge && review?.ReviewId != null && verify.Status != "blocked")
                throw TaskConclusionGate.Conflict(id, "已提交独立验收，退回后才能更改实施证据。");

            switch (key)
            {
                case Triage:
                    if (agent) throw TaskConclusionGate.Conflict(id, "请由开发负责人确认业务验收标准。");
                    await LockAsync(db, task, who, input.AcceptanceCriteria ?? task.AcceptanceCriteria ?? "", ct);
                    break;
                case Research:
                case Plan:
                    task.ImplementerActorId = who;
                    await SaveBasisAsync(db, task, state, who, agent, input, gitProof, ct);
                    break;
                case Implement:
                    state.Require(task, 3);
                    if (gitProof == null || gitProof.BaseCommit != state[Plan].Evidence?.BaseCommit ||
                        input.ExecutedChecks is not { Length: > 0 and <= 100 } checks ||
                        checks.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 2048) ||
                        string.IsNullOrWhiteSpace(input.Summary) || input.Summary.Length > 4000)
                        throw TaskConclusionGate.Conflict(id, "请提供真实分支、完整提交号、自测命令和结果摘要。");
                    task.ImplementerActorId = who;
                    task.ReviewerActorId = null;
                    await state.SetAsync(db, task, Implement, who, gitProof with
                    {
                        ExecutedChecks = checks, Summary = input.Summary.Trim()
                    }, ct);
                    break;
                case Merge:
                    state.Require(task, 5);
                    if (agent || gitProof?.HeadCommit != state[Implement].Evidence?.HeadCommit || gitProof?.MergeCommit == null)
                        throw TaskConclusionGate.Conflict(id, "请由开发负责人核对主干合并提交。");
                    await state.SetAsync(db, task, Merge, who, gitProof, ct);
                    break;
            }
        }
        else if (action == "request_review")
        {
            state.Require(task, 4);
            if (task.ImplementerActorId != who || Same(input.ReviewerId, who) ||
                review?.ReviewId != null && verify.Status != "blocked")
                throw TaskConclusionGate.Conflict(id, "请确认本版尚未送验，并指定另一位验收者或提交给 QA。");
            task.ReviewerActorId = string.IsNullOrWhiteSpace(input.ReviewerId) ? null : input.ReviewerId.Trim();
            if (assignment != null)
            {
                if (task.Status != WorkspaceTaskStatus.InProgress || assignment.Status != AssignmentAttemptStatus.InProgress)
                    throw TaskConclusionGate.Conflict(id, "请先认领任务再提交验收。");
                var execution = await db.TaskExecutionBindings.Where(b => b.TaskId == id && b.AssignmentId == assignment.AttemptId)
                    .OrderByDescending(b => b.Id).Select(b => b.ExecutionId).FirstOrDefaultAsync(ct);
                await TaskGateStore.RecoverAsync(db, task, assignment, execution ?? "", ct);
                decision = "checklist.queued";
            }
            else
            {
                if (gates?.CurrentValue.Cards.Any(p => p.WorkspaceId == ws && p.TaskId == id) == true)
                    throw TaskConclusionGate.Conflict(id, "本任务已配置自动验收，请先提交正式交付留言并发起验收。");
                await RequireEndableAsync(db, task, false, ct);
                var dependencies = await TaskDependencyStore.EvaluateInContextAsync(db, ws, id, ct);
                if (dependencies?.State != TaskDependencyEvaluationState.Satisfied)
                    throw TaskConclusionGate.Conflict(id, "请先完成前置任务。");
                await BeginReviewAsync(db, task, state, ct);
                decision = "checklist.request_review";
            }
        }
        else if (action == "verify_signoff")
        {
            state.Require(task, 4);
            if (task.Status != WorkspaceTaskStatus.NeedsReview || verify.Status != "pending" ||
                review?.ReviewId == null || review.ReviewId != input.ReviewId || Same(who, task.ImplementerActorId) ||
                task.ReviewerActorId != null && task.ReviewerActorId != who ||
                input.Decision is not ("passed" or "rejected") || string.IsNullOrWhiteSpace(input.Summary) ||
                input.Summary.Length > 4000)
                throw TaskConclusionGate.Conflict(id, "请由独立验收者核对当前验收编号，填写核验结果或失败项。");
            bool passed = input.Decision == "passed";
            task.ReviewerActorId = who;
            var proof = review with { VerificationId = passed ? Guid.NewGuid().ToString("N") : null, Summary = input.Summary };
            await state.SetAsync(db, task, Verify, who, proof, ct, passed ? "done" : "blocked");
            await db.Database.ExecuteSqlAsync($"""
                UPDATE gate_runs SET status={(passed ? "ready_to_merge" : "returned")},
                    evidence_summary={GateJson.Serialize(new { proof.VerificationId, signerId = who, input.Summary })}
                WHERE gate_run_id={review.ReviewId} AND workspace_id={ws} AND target_id={id} AND status='awaiting_signoff'
                """, ct);
            decision = "checklist." + input.Decision;
            if (!passed)
            {
                await TaskReviewDelivery.EnqueueAsync(db, task, review.ReviewId, true, ct);
                task.BlockerKind = "review_rejected";
                task.Status = WorkspaceTaskStatus.Blocked;
                task.BlockerReason = input.Summary;
                await state.SetAsync(db, task, Implement, who, new(), ct, "blocked");
            }
            AddEvidenceComment(db, task, who, agent, (passed ? "独立验收通过\n" : "独立验收退回\n") + input.Summary);
        }
        else throw TaskConclusionGate.Conflict(id, "请选择清单操作。");

        await RecordActionAsync(db, task, who, decision == "checklist.rejected" ? TaskEventType.TaskBlocked :
            TaskEventType.TaskUpdated, decision, task.CurrentGateRunId, ct);
        await db.Entry(task).ReloadAsync(ct);
        var view = (await ReadAsync(db, task, ct)).View(task);
        await tx.CommitAsync(ct);
        return view;
    }

    internal static async Task BeginReviewAsync(PlatformDbContext db, WorkspaceTaskEntity task, TaskEvidence state,
        CancellationToken ct, string? run = null)
    {
        state.Require(task, 4);
        if (string.IsNullOrWhiteSpace(task.ImplementerActorId) || Same(task.ImplementerActorId, task.ReviewerActorId))
            throw TaskConclusionGate.Conflict(task.TaskId, "验收者必须与实施者不同。");
        task.Status = WorkspaceTaskStatus.NeedsReview;
        task.BlockerKind = task.BlockerReason = null;
        var reviewId = run ?? Guid.NewGuid().ToString("N");
        await state.SetAsync(db, task, Verify, task.ImplementerActorId, new(ReviewId: reviewId), ct, "pending");
        if (task.ReviewerActorId != null) await TaskReviewDelivery.EnqueueAsync(db, task, reviewId, false, ct);
    }

    private static async Task SaveBasisAsync(PlatformDbContext db, WorkspaceTaskEntity task, TaskEvidence state,
        string actor, bool agent, TaskEvidenceInput input, Proof? gitProof, CancellationToken ct)
    {
        var id = task.TaskId;
        var skipped = input.Status == "skipped";
        string? summary = null;
        if (!skipped)
        {
            summary = await db.TaskComments.Where(c => c.WorkspaceId == task.WorkspaceId && c.TaskId == id &&
                c.CommentId == input.CommentId && c.AuthorId == actor)
                .Select(c => c.Content).SingleOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(summary)) throw TaskConclusionGate.Conflict(id, "请关联本人在当前任务的结论留言。");
            summary = summary[..Math.Min(1200, summary.Length)];
        }
        if (input.StepKey == Plan)
        {
            var items = input.TestSpec ?? [];
            if (!skipped && (items.Length is 0 or > 100 || items.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 2048)))
                throw TaskConclusionGate.Conflict(id, "请填写可执行的测试步骤及预期结果。");
            if (task.TestSpecVersion > 0)
            {
                if (string.IsNullOrWhiteSpace(input.Reason) || skipped)
                    throw TaskConclusionGate.Conflict(id, "已冻结的测试清单不能跳过，变更时请填写原因。");
                AddEvidenceComment(db, task, actor, agent,
                    $"测试依据 v{task.TestSpecVersion} 变更为 v{task.TestSpecVersion + 1}，{input.Reason}\n原快照 {task.TestSpecJson}");
            }
            var regression = state[Triage].Evidence?.Regression;
            string[] tests = skipped ? [] : items.Select(x => x.Trim()).ToArray();
            if (!string.IsNullOrWhiteSpace(regression)) tests = [regression, .. tests.Where(s => s != regression)];
            task.TestSpecJson = GateJson.Serialize(tests);
            if (task.TestSpecJson.Length > 24000) throw TaskConclusionGate.Conflict(id, "测试清单过长，请精简后提交。");
            task.TestSpecVersion++;
        }
        var proof = new Proof(CommentId: skipped ? null : input.CommentId, Summary: summary,
            PlannedAt: input.StepKey == Plan
                ? state[Plan].Evidence?.PlannedAt ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : null,
            ChangeReason: input.StepKey == Plan && task.TestSpecVersion > 1 ? input.Reason : null,
            BaseCommit: state[Plan].Evidence?.BaseCommit ?? gitProof?.BaseCommit);
        await state.SetAsync(db, task, input.StepKey!, actor, proof, ct, input.Status!, skipped ? input.SkipReason!.Trim() : null);
    }

    private static void AddEvidenceComment(PlatformDbContext db, WorkspaceTaskEntity task, string actor, bool agent, string content)
    {
        if (content.Length > 32000) throw TaskConclusionGate.Conflict(task.TaskId, "请缩短说明。");
        db.TaskComments.Add(new TaskCommentEntity
        {
            CommentId = Guid.NewGuid().ToString("N"), WorkspaceId = task.WorkspaceId, TaskId = task.TaskId,
            AuthorId = actor, AuthorKind = agent ? TaskCommentAuthorKind.Agent : TaskCommentAuthorKind.User,
            Content = content, CreatedAtUtc = DateTimeOffset.UtcNow
        });
    }

    // No Git I/O inside the SQLite writer transaction. Recheck version and referenced commit under the lock.
    private static async Task<Proof?> ProbeGitAsync(PlatformDbContext db, string ws, string id, string action,
        TaskEvidenceInput input, CancellationToken ct)
    {
        if (action != "checklist_update" || input.StepKey is not (Plan or Implement or Merge)) return null;
        var task = await LoadCurrentAsync(db, ws, id, input.ExpectedVersion, ct);
        var state = await ReadAsync(db, task, ct);
        db.Entry(task).State = EntityState.Detached;
        state.Require(task, input.StepKey == Plan ? 1 : input.StepKey == Merge ? 5 : 3);
        var root = await db.Workspaces.Where(w => w.WorkspaceId == ws).Select(w => w.ProjectBasePath).SingleOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw TaskConclusionGate.Conflict(id, "请在工作区设置项目 Git 根目录后重试。");
        var git = new TaskGateGit(new() { Worktree = root });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            if (input.StepKey == Plan) return new(BaseCommit: await git.TrunkAsync(timeout.Token));
            if (input.StepKey == Merge)
            {
                var head = state[Implement].Evidence!.HeadCommit!;
                await git.VerifyMergeAsync(head, input.MergeCommit ?? "", timeout.Token);
                return new(HeadCommit: head, MergeCommit: input.MergeCommit);
            }
            var baseline = state[Plan].Evidence!.BaseCommit!;
            var diff = await git.SummaryAsync(baseline, input.Branch ?? "", input.HeadCommit ?? "",
                state[Plan].Evidence!.PlannedAt ?? long.MaxValue, timeout.Token);
            return new(BaseCommit: baseline, HeadCommit: input.HeadCommit, Branch: input.Branch, Diff: diff);
        }
        catch (GateIssue e) when (e.Message == "basis_not_frozen")
        {
            throw TaskConclusionGate.Conflict(id, "请在提交代码前锁定测试依据，并确认分支上有本次新提交。");
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is GateIssue or IOException or
            OperationCanceledException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            throw TaskConclusionGate.Conflict(id, "无法核对提交，请检查工作区主干、分支和完整提交号。");
        }
    }
}
