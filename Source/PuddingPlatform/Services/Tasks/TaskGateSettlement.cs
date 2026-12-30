using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Reviews;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Scheduling;
using PuddingReviews.Contracts;

namespace PuddingPlatform.Services.Tasks;

internal sealed record TaskGateTarget(WorkspaceTaskEntity TaskRow, TaskAssignmentAttemptEntity? Author,
    AgentExecutionReservationEntity? Reservation, string? ExecutionId, bool Stopped, WorkflowWait? Wait = null);

internal static partial class TaskGateSettlement
{
    internal static async Task<TaskGateTarget> InspectAsync(PlatformDbContext db, TaskGateLease lease,
        TaskGatePolicy policy, IAgentManagementGrantChecker? grants, CancellationToken ct, bool evidenceOnly = false)
    {
        var task = await db.WorkspaceTasks.SingleAsync(t => t.CurrentGateRunId == lease.Id, ct);
        var requirements = TaskGateStore.Requirements(task);
        var checks = requirements.Select((_, i) => $"criterion-{i + 1}").ToArray();
        using var submission = JsonDocument.Parse(lease.Submission);
        var input = submission.RootElement;
        if (lease.Workspace != policy.WorkspaceId || lease.TaskId != policy.TaskId ||
            !requirements.SequenceEqual(input.GetProperty("requirements").Deserialize<string[]>()!) ||
            !checks.SequenceEqual(GateJson.Read<string[]>(lease.Required)) ||
            lease.Contract != GateJson.Hash(JsonSerializer.Serialize(new { task.AcceptanceCriteria, checks })))
            throw new GateIssue("contract_changed");

        TaskAssignmentAttemptEntity? author = null;
        AgentExecutionReservationEntity? reservation = null;
        string? executionId = null;
        WorkflowWait? wait = null;
        if (lease.Source == "assignment")
        {
            author = await db.TaskAssignmentAttempts.SingleOrDefaultAsync(a =>
                a.AttemptId == lease.Assignment && a.TaskId == lease.TaskId && a.WorkspaceId == lease.Workspace &&
                a.ReleasedAtUtc == null && a.AgentId == policy.AuthorId && a.Status == AssignmentAttemptStatus.InProgress, ct);
            var binding = await db.TaskExecutionBindings.Where(b => b.TaskId == task.TaskId && b.AssignmentId == lease.Assignment)
                .OrderByDescending(b => b.Id).FirstOrDefaultAsync(ct);
            if (author == null || lease.Initiator != policy.AuthorId || binding == null ||
                input.GetProperty("assignmentId").GetString() != lease.Assignment ||
                !evidenceOnly && (binding.Worktree == null ||
                    !Path.GetFullPath(binding.Worktree).Equals(Path.GetFullPath(policy.Worktree),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                throw new GateIssue("assignment_mismatch");
            var claim = binding.ExecutionId ?? await db.MessageDeliveries.Where(d => d.DeliveryId == binding.DeliveryId &&
                d.WorkspaceId == lease.Workspace && d.TargetId == author.AgentId).Select(d => d.ClaimedByExecutionId).SingleOrDefaultAsync(ct);
            if (string.IsNullOrEmpty(claim)) throw new GateIssue("execution_missing");
            var (run, command) = await LegacyTaskExecutionProbe.ResolveRunAsync(db, claim, ct);
            if (run?.CompletedAt == null || command?.Status is "pending" or "running" or "leased" or "cancel_requested")
                return new(task, author, null, null, false);
            if (run.Status != "succeeded" || command == null || command.WorkspaceId != lease.Workspace ||
                command.AgentInstanceId != policy.AuthorId || binding.SessionId != null && command.SessionId != binding.SessionId ||
                input.GetProperty("executionId").GetString() is { Length: > 0 } submitted && submitted != run.RunId && submitted != run.CommandId)
                throw new GateIssue("execution_mismatch");
            if (input.TryGetProperty("recovery", out var value))
            {
                var evidence = value.Deserialize<TaskRecoveryEvidence>(JsonSerializerOptions.Web);
                if (evidence == null || !await evidence.MatchesAsync(db, policy, task, author, binding, run, ct))
                    throw new GateIssue("recovery_evidence_changed");
                // The worker also inspects inside its return transaction. Never repeat a failed
                // Git read there, or a changed delivery would prevent recording the rejection.
                if (db.Database.CurrentTransaction == null &&
                    (!await TaskStageCheckBinding.OnBranchAsync(policy.Worktree, evidence.Branch, ct) ||
                     evidence.HeadCommit != await new TaskGateGit(policy).HeadAsync(ct)))
                    throw new GateIssue("delivery_changed");
            }
            executionId = run.RunId;
            reservation = await db.AgentExecutionReservations.SingleOrDefaultAsync(r =>
                r.WorkspaceId == task.WorkspaceId && r.TaskId == task.TaskId && r.AgentId == author.AgentId &&
                r.Status == "active" && r.GoalRunId == null, ct);
            if (reservation?.CreatedAtUtc > (author.ActiveAtUtc ?? author.CreatedAtUtc))
                throw new GateIssue("reservation_changed");
        }
        else if (lease.Source == "workflow")
        {
            wait = await SqliteTaskPipelineService.GetWaitAsync(db, lease, policy, ct);
            executionId = wait.RunId;
            if (input.GetProperty("head").GetString() != wait.Head || input.GetProperty("runId").GetString() != wait.RunId ||
                input.GetProperty("attempt").GetInt32() != wait.Attempt || input.GetProperty("policyHash").GetString() != policy.Hash)
                throw new GateIssue("workflow_snapshot_changed");
        }
        else if (lease.Source != "post" || lease.Assignment != null ||
            !await CanSubmitPostAsync(db, lease, input.GetProperty("post"), policy, grants, ct))
            throw new GateIssue("post_author_mismatch");

        var facts = await TaskConclusionGate.ReadAsync(db, task, ct, completingAssignment: lease.Assignment,
            completingReservation: reservation?.ReservationId, verifyingRun: wait?.RunId);
        var workflows = wait?.Active ?? facts.WorkflowReady ?? facts.Runs.All(r => r.Phase == TaskPipelineRunStatus.Completed);
        var dependencies = await TaskDependencyStore.EvaluateInContextAsync(db, lease.Workspace, lease.TaskId, ct);
        return new(task, author, reservation, executionId, !facts.Busy && !facts.Approval && facts.OpenChildren == 0 &&
            workflows && dependencies?.State == TaskDependencyEvaluationState.Satisfied, wait);
    }

    private static async Task<bool> CanSubmitPostAsync(PlatformDbContext db, TaskGateLease lease, JsonElement post,
        TaskGatePolicy policy, IAgentManagementGrantChecker? grants, CancellationToken ct)
    {
        if (post.GetProperty("authorId").GetString() != policy.AuthorId) return false;
        if (await WorkspaceAccessQuery.FindUserTypeAsync(db, lease.Workspace, lease.Initiator,
            WorkspaceAccessPolicy.Write, ct) != null) return true;

        // No fallback for a denied platform account. An agent may submit only its own
        // deliverable under the live workspace binding explicitly pinned by the host.
        if (policy.PostAgentActorId is not { } actor || grants == null || lease.Initiator != policy.AuthorId ||
            await db.AppUsers.AnyAsync(u => u.UserId == lease.Initiator, ct)) return false;
        var caller = await grants.ReadCallerAsync(lease.Workspace, lease.Initiator, ct);
        if (caller == null || caller.WorkspaceId != lease.Workspace || caller.AgentInstanceId != lease.Initiator ||
            caller.CliBinding?.ActorId != actor || !IAgentManagementGrantChecker.Allows(caller, IAgentManagementGrantChecker.Tasks) ||
            await WorkspaceAccessQuery.FindUserTypeAsync(db, lease.Workspace, actor, WorkspaceAccessPolicy.Write, ct) == null)
            return false;
        var latest = await (from c in db.TaskComments join d in db.TaskPostDetails on c.CommentId equals d.CommentId
            where c.WorkspaceId == lease.Workspace && c.TaskId == lease.TaskId && d.Deliverable
            orderby c.Id descending
            select new { c.CommentId, c.AuthorKind, c.AuthorId }).FirstOrDefaultAsync(ct);
        return latest is { AuthorKind: TaskCommentAuthorKind.Agent } && latest.AuthorId == lease.Initiator &&
            latest.CommentId == post.GetProperty("commentId").GetString();
    }

    internal static async Task CompleteAsync(PlatformDbContext db, TaskGateLease lease, TaskGateTarget target,
        TaskGateSnapshot snapshot, CancellationToken ct)
    {
        using var cause = (await DomainEventOutboxWriter.GateCauseAsync(db, lease.Id, ct))?.Enter();
        var now = DateTimeOffset.UtcNow;
        var task = target.TaskRow;
        if (!target.Stopped || target.Reservation?.FencingToken != snapshot.ReservationFence || target.ExecutionId != snapshot.ExecutionId || task.Title != snapshot.Title ||
            now >= lease.Deadline || !await TaskGateReview.AuthorizedAsync(db, snapshot.Policy, ct))
            throw new GateIssue("authorization_changed");
        using var submission = JsonDocument.Parse(lease.Submission);
        if (submission.RootElement.TryGetProperty("recovery", out var recovery) &&
            (recovery.GetProperty("headCommit").GetString() != snapshot.Commit ||
             !await TaskStageCheckBinding.OnBranchAsync(snapshot.Policy.Worktree, recovery.GetProperty("branch").GetString()!, ct)))
            throw new GateIssue("delivery_changed");
        var review = await TaskGateReview.LoadAsync(db, lease, snapshot, ct);
        var job = ReviewJobStore.ToView(await db.ReviewJobs.SingleAsync(j => j.JobId == lease.JobId, ct));
        if (!review.Passed(job)) throw new GateIssue("review_invalid");
        if (snapshot.Policy.ApproverId is { } approver)
        {
            if (await WorkspaceAccessQuery.FindUserTypeAsync(db, lease.Workspace, approver,
                WorkspaceAccessPolicy.Write, ct) != UserType.Admin) throw new GateIssue("approver_unavailable");
            var decision = await db.Database.SqlQuery<int>($"""
                SELECT approved AS Value FROM gate_task_decisions WHERE run_id={lease.Id} AND job_id={lease.JobId}
                  AND actor={approver} AND consumed_at IS NULL
                """).ToListAsync(ct);
            if (decision.Count == 0)
            {
                await TaskGateQueue.ReleaseAsync(db, lease, "approval", 10, ct);
                return;
            }
            if (decision.Single() != 1) throw new GateIssue("approval_denied");
            if (await db.Database.ExecuteSqlAsync($"""
                UPDATE gate_task_decisions SET consumed_at={now} WHERE run_id={lease.Id} AND consumed_at IS NULL
                """, ct) != 1) throw new GateIssue("approval_stale");
        }

        if (TaskEvidence.Required(task) && target.Wait == null)
        {
            var state = await TaskEvidence.ReadAsync(db, task, ct);
            if (state[TaskEvidence.Implement].Evidence?.HeadCommit != snapshot.Commit)
                throw new GateIssue("delivery_changed", true);
            await HandOffAsync(db, lease, target, snapshot.Policy.AuthorId, ct);
            return;
        }
        if (TaskEvidence.Required(task))
            await TaskEvidence.RequireCloseAsync(db, task, "task-gate", ct);
        foreach (var item in job.Outcome!.Criteria)
        {
            var refs = GateJson.Serialize(item.EvidenceIds.Select(id => $"gate://{lease.Id}/{id}"));
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO gate_check_results(gate_run_id,check_id,attempt,lease_generation,status,evidence_json,review_job_id,created_at_utc)
                VALUES({lease.Id},{item.CriterionId},{lease.Attempt},{lease.Generation},'passed',{refs},{job.JobId},{now})
                """, ct);
        }
        if (target.Wait != null)
            await SqliteTaskPipelineService.FinishWaitAsync(db, lease, snapshot, null, false, ct);
        await TaskGateQueue.ReleaseAsync(db, lease, "passed", 0, ct);
        var receipt = Guid.NewGuid().ToString("N");
        if (!await TaskGateStore.TrySettleAsync(db, task, receipt, ct)) throw new GateIssue("receipt_rejected");
        Release(target, now, true);
        task.Status = WorkspaceTaskStatus.Completed;
        task.CompletedAtUtc = now;
        task.BlockerKind = task.BlockerReason = null;
        task.ProgressPercent = 100;
        await DomainEventOutboxWriter.GateAsync(db, task, lease.Id, "passed", lease.Attempt,
            "task-gate", "system", now, ct);
        await EventAsync(db, task, lease, TaskEventType.TaskCompleted, "gate_verified", receipt, now, ct);
    }

    private static void Release(TaskGateTarget target, DateTimeOffset now, bool passed)
    {
        target.TaskRow.ActiveAssignmentId = null;
        if (target.Author is { } attempt)
        {
            attempt.Status = passed ? AssignmentAttemptStatus.Completed : AssignmentAttemptStatus.Rejected;
            attempt.ReleasedAtUtc = attempt.UpdatedAtUtc = now;
        }
        if (target.Reservation is { } reservation)
        {
            reservation.Status = "released";
            reservation.ReleasedAtUtc = reservation.UpdatedAtUtc = now;
            reservation.ReleaseReason = passed ? "gate_verified" : "gate_returned";
        }
    }

    private sealed record GateReturn(string Fingerprint, int Repair);

    internal static async Task ReturnAsync(PlatformDbContext db, TaskGateLease lease, TaskGateTarget? target,
        string code, string? detail, CancellationToken ct)
    {
        using var cause = (await DomainEventOutboxWriter.GateCauseAsync(db, lease.Id, ct))?.Enter();
        var now = DateTimeOffset.UtcNow;
        var task = target?.TaskRow ?? await db.WorkspaceTasks.SingleAsync(t => t.CurrentGateRunId == lease.Id, ct);
        var history = await db.Database.SqlQuery<GateReturn>($"""
            SELECT r.fingerprint Fingerprint,r.repair Repair FROM gate_task_returns r JOIN gate_runs g ON g.gate_run_id=r.run_id
            WHERE g.workspace_id={lease.Workspace} AND g.target_id={lease.TaskId} AND g.contract_version={lease.Contract}
              AND r.repair>0 ORDER BY g.delivery_revision DESC
            """).ToListAsync(ct);
        var fingerprint = GateJson.Hash(code + "|" + detail);
        var repair = target is { Stopped: true, Author: not null } && history.Count < 2 &&
            history.FirstOrDefault()?.Fingerprint != fingerprint;
        var snapshot = await TaskGateQueue.SnapshotAsync(db, lease.Id, ct);
        var reports = await db.Database.SqlQuery<string>($"""
            SELECT report AS Value FROM gate_machine_reports WHERE run_id={lease.Id} ORDER BY check_id
            """).ToListAsync(ct);
        // One planning round precedes all writer attempts on the relay template.
        var nextRound = (target?.Wait?.Attempt ?? 0) + (snapshot?.Policy.Workflow?.Relay == null ? 1 : 2);
        if (snapshot?.Policy.Workflow?.Relay?.VerifierPool != null && target?.Wait is { } verification)
        {
            var signatures = await db.Database.SqlQuery<int>($"""
                SELECT count(*) Value FROM workflow_dispatches WHERE run={verification.RunId} AND mode='crewVerifier'
                """).SingleAsync(ct);
            nextRound += signatures + 1; // Retain capacity for the next signature.
        }
        var retryWorkflow = target is { Stopped: true, Wait: { } wait } && snapshot?.Policy.Workflow is { } limits &&
            wait.Attempt < limits.MaxAttempts && wait.Attempt < 3 &&
            nextRound <= limits.MaxRounds && limits.Deadline > now && limits.CostPerRound * nextRound <= limits.MaxCost &&
            history.FirstOrDefault()?.Fingerprint != fingerprint;
        repair |= retryWorkflow;
        var owner = target?.Author?.AgentId ?? snapshot?.Policy.AuthorId;
        if (target?.Wait is { } current && snapshot?.Policy.Workflow?.Relay?.ExecutorPool != null)
            owner = await db.Database.SqlQuery<string>($"""
                SELECT receiver Value FROM workflow_dispatches WHERE run={current.RunId} AND generation={current.Attempt}
                  AND node={current.NodeId} AND mode='perWorkflow'
                """).SingleAsync(ct);
        var ticket = GateJson.Serialize(new
        {
            gateRunId = lease.Id, action = "complete", workspaceId = lease.Workspace, lease.TaskId,
            deliveryRevision = lease.Revision, contractVersion = lease.Contract, policyVersion = snapshot?.Policy.Hash,
            snapshot?.Policy.BaseCommit, snapshot?.Commit, diffRef = $"gate://{lease.Id}/diff",
            evidenceMode = "synthetic", reports = reports.Select(GateJson.Read<TaskGateReport>),
            reviewJobId = lease.JobId, reasonCode = code, detail, verdict = "Failed",
            nextAction = repair ? "return_to_executor" : "needs_attention", repairRound = history.Count + (repair ? 1 : 0),
            toolRetries = lease.Attempt - 1, owner,
            feedback = code == "mutation_survived" ? "指定变异仍通过，请补足边界断言再交付。" : "请按原因码和证据核对交付。"
        });
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO gate_task_returns(run_id,fingerprint,repair,ticket) VALUES({lease.Id},{fingerprint},{repair},{ticket});
            UPDATE gate_runs SET status={(repair ? "returned" : "attention")},failure_code={code},evidence_summary={ticket},
              lease_owner=NULL,lease_until_utc=NULL WHERE gate_run_id={lease.Id}
            """, ct);
        if (lease.Source == "workflow")
            await SqliteTaskPipelineService.FinishWaitAsync(db, lease, snapshot, ticket, retryWorkflow, ct);
        task.ProgressSummary = $"自动验收{(repair ? "退回" : "需要关注")} · {code} · {lease.Id}";
        if (target is { Stopped: true }) Release(target, now, false);
        if (retryWorkflow) task.Status = WorkspaceTaskStatus.Ready;
        else if (repair)
        {
            await db.SaveChangesAsync(ct); // retire the unique active assignment before inserting its successor
            var next = Guid.NewGuid().ToString("N");
            var author = target!.Author!;
            task.ActiveAssignmentId = next;
            task.Status = WorkspaceTaskStatus.Reserved;
            db.TaskAssignmentAttempts.Add(new()
            {
                TaskId = task.TaskId, WorkspaceId = task.WorkspaceId, AttemptId = next, AgentId = author.AgentId,
                AttemptNumber = author.AttemptNumber + 1, Status = AssignmentAttemptStatus.Reserved,
                CreatedAtUtc = now, UpdatedAtUtc = now, WindowDecision = author.WindowDecision
            });
            TaskCommandService.EnqueueDispatch(db, task, next, author.AgentId, now, ticket);
        }
        else
        {
            task.Status = WorkspaceTaskStatus.Blocked;
            task.BlockerKind = "gate_attention";
            task.BlockerReason = task.ProgressSummary;
        }
        await DomainEventOutboxWriter.GateAsync(db, task, lease.Id, "rejected", lease.Attempt,
            "task-gate", "system", now, ct, code);
        if (!repair)
            await DomainEventOutboxWriter.GateAsync(db, task, lease.Id, "needs_human_choice", lease.Attempt,
                "task-gate", "system", now, ct, code);
        var kind = retryWorkflow ? TaskEventType.TaskProgressed : repair ? TaskEventType.TaskReserved : TaskEventType.TaskBlocked;
        await EventAsync(db, task, lease, kind,
            code, lease.Id, now, ct);
        // Assignment rotation invalidates old deliveries. Preserve the reason for this terminal round.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE gate_runs SET status={(repair ? "returned" : "attention")},failure_code={code}
            WHERE gate_run_id={lease.Id}
            """, ct);
    }

    private static async Task EventAsync(PlatformDbContext db, WorkspaceTaskEntity task, TaskGateLease lease,
        TaskEventType kind, string code, string correlation, DateTimeOffset now, CancellationToken ct)
    {
        task.Version++;
        task.UpdatedAtUtc = now;
        task.UpdatedBy = "task-gate";
        db.TaskEvents.Add(new()
        {
            EventId = "gate-" + lease.Id, TaskId = task.TaskId, WorkspaceId = task.WorkspaceId,
            Sequence = (await db.TaskEvents.Where(e => e.TaskId == task.TaskId).MaxAsync(e => (long?)e.Sequence, ct) ?? 0) + 1,
            EventType = kind, AssignmentId = task.ActiveAssignmentId ?? lease.Assignment, DecisionCode = code,
            CorrelationId = correlation, CausationId = lease.Id, CreatedAtUtc = now
        });
        await db.SaveTaskChangesAsync("task-gate", ct, "system");
    }
}
