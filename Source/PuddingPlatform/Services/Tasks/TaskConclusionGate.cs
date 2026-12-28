using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Goals;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

/// <summary>Read in the writer's transaction. A display bucket, UI page or expired lease is never a stop receipt.</summary>
internal static class TaskConclusionGate
{
    internal const string StillRunning = "仍有执行在运行，请先停止执行后再关闭。";
    internal sealed record Pipeline(string RunId, TaskPipelineRunStatus Phase, bool Pending, bool Busy, bool Lease);
    internal sealed record Facts(List<Pipeline> Runs, bool Assigned, bool Executing, bool HasHistory,
        int Children, int OpenChildren, bool Approval, bool? WorkflowReady = null, string? UnclaimedAgentId = null)
    {
        internal bool Busy => Assigned || Executing || Runs.Any(NeedsStop);
        internal void RequireStopped(string id)
        {
            if (UnclaimedAgentId != null) throw Conflict(id, "指派尚未认领，请先在交付物中撤回指派。");
            if (Busy) throw Conflict(id, StillRunning);
        }
    }

    internal static bool NeedsStop(Pipeline run) => run.Busy || run.Lease ||
        run.Phase is not (TaskPipelineRunStatus.Completed or TaskPipelineRunStatus.Failed or TaskPipelineRunStatus.Cancelled);

    internal static TaskStoreException Conflict(string id, string message)
        => new(TaskErrorCode.TaskStateConflict, message, id);

    internal static async Task<Facts> ReadAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        CancellationToken ct, TaskGoalBindingEntity? settling = null, string? completingAssignment = null,
        string? completingReservation = null, string? verifyingRun = null)
    {
        var ws = task.WorkspaceId;
        var id = task.TaskId;
        var owner = settling?.AssignmentId ?? completingAssignment;
        var goal = settling?.GoalRunId;
        var reservation = settling?.ReservationId ?? completingReservation;
        try
        {
            // Include runs with zero nodes and simultaneous approval + execution, including older runs.
            var runs = await db.Database.SqlQuery<Pipeline>($"""
                SELECT r.run_id RunId, CASE WHEN r.run_id={verifyingRun} AND r.status={(int)TaskPipelineRunStatus.Active}
                    THEN {(int)TaskPipelineRunStatus.Completed} ELSE r.status END Phase,
                  EXISTS(SELECT 1 FROM pipeline_node_runs n WHERE n.run_id=r.run_id AND n.status IN
                    ({(int)PipelineNodeLifecycleStatus.AwaitingStartApproval},{(int)PipelineNodeLifecycleStatus.AwaitingHandoffApproval})) Pending,
                  (EXISTS(SELECT 1 FROM pipeline_node_runs n WHERE n.run_id=r.run_id AND n.status IN
                    ({(int)PipelineNodeLifecycleStatus.Running},{(int)PipelineNodeLifecycleStatus.Verifying})
                    AND NOT (n.status={(int)PipelineNodeLifecycleStatus.Verifying} AND r.run_id IS {verifyingRun}))
                   OR EXISTS(SELECT 1 FROM chat_execution_commands c WHERE c.workspace_id=r.workspace_id
                     AND c.workflow_node_json IS NOT NULL
                     AND (c.status IN ('pending','running','leased','cancel_requested') OR EXISTS(
                       SELECT 1 FROM execution_runs e WHERE e.command_id=c.command_id AND e.completed_at IS NULL
                       AND e.status IN ('running','leased','cancel_requested')))
                     AND json_extract(c.workflow_node_json,'$.Request.RunId')=r.run_id)) Busy,
                  (r.status={(int)TaskPipelineRunStatus.Cancelled} AND EXISTS(
                    SELECT 1 FROM pipeline_node_runs n WHERE n.run_id=r.run_id AND n.lease_id IS NOT NULL)) Lease
                FROM pipeline_runs r WHERE r.workspace_id={ws} AND r.task_id={id}
                """).ToListAsync(ct);
            var plan = await db.Database.SqlQuery<int>($"""
                SELECT EXISTS(SELECT 1 FROM task_workflow_ready r WHERE r.workspace_id={ws}
                    AND r.task_id={id} AND r.delivery_revision={task.DeliveryRevision}) AS Value
                WHERE EXISTS(SELECT 1 FROM task_workflow_plans p WHERE p.workspace_id={ws} AND p.task_id={id})
                """).ToListAsync(ct);
            var attempts = await db.TaskAssignmentAttempts.AsNoTracking()
                .Where(a => a.WorkspaceId == ws && a.TaskId == id)
                .Select(a => new { a.AttemptId, a.AgentId, a.Status, a.ReleasedAtUtc }).ToListAsync(ct);
            var bindings = await db.TaskGoalBindings.AsNoTracking()
                .Where(b => b.WorkspaceId == ws && b.TaskId == id)
                .Select(b => new { b.GoalRunId, b.Status }).ToListAsync(ct);
            var assigned = (task.ActiveAssignmentId != null && task.ActiveAssignmentId != owner)
                || (owner == null && task.Status is WorkspaceTaskStatus.Assigned or WorkspaceTaskStatus.InProgress or WorkspaceTaskStatus.Reserved)
                || attempts.Any(a => a.ReleasedAtUtc == null && a.AttemptId != owner)
                || await db.AgentExecutionReservations.AnyAsync(r => r.WorkspaceId == ws && r.TaskId == id
                    && r.Status == "active" && r.ReservationId != reservation, ct);
            var executing = bindings.Any(b => b.Status == "active" && b.GoalRunId != goal)
                || await LiveCommands(db, ws, id).AnyAsync(ct)
                || await db.ExecutionRuns.AnyAsync(r => r.CompletedAt == null &&
                    (r.Status == "running" || r.Status == "leased" || r.Status == "cancel_requested") &&
                    db.TaskExecutionBindings.Any(b => b.TaskId == id && (b.ExecutionId == r.RunId ||
                        db.MessageDeliveries.Any(d => d.WorkspaceId == ws && d.DeliveryId == b.DeliveryId &&
                            d.ClaimedByExecutionId == r.RunId))), ct)
                // A claimed direct execution with no terminal run or delivery record is unconfirmed.
                || await db.TaskExecutionBindings.AnyAsync(b => b.TaskId == id && b.StartedAtUtc != null &&
                    !db.ExecutionRuns.Any(r => (r.RunId == b.ExecutionId || r.CommandId == b.ExecutionId) &&
                        r.CompletedAt != null) &&
                    !db.MessageDeliveries.Any(d => d.WorkspaceId == ws && d.DeliveryId == b.DeliveryId &&
                        (d.Status == "delivered" || d.Status == "failed" || d.Status == "cancelled" ||
                         d.Status == "expired" || d.Status == "dead_letter")), ct)
                || await (from b in db.TaskExecutionBindings
                          join d in db.MessageDeliveries on b.DeliveryId equals d.DeliveryId
                          where b.TaskId == id && d.WorkspaceId == ws && d.Status == "delivering"
                          select b.Id).AnyAsync(ct);
            var children = await db.WorkspaceTasks.Where(t => t.WorkspaceId == ws && t.ParentTaskId == id)
                .Select(t => t.Status).ToListAsync(ct);
            var history = runs.Count != 0 || bindings.Count != 0 || attempts.Count != 0 ||
                await db.TaskExecutionBindings.AnyAsync(b => b.TaskId == id, ct) ||
                await db.TaskEvents.AnyAsync(e => e.WorkspaceId == ws && e.TaskId == id &&
                    (e.AssignmentId != null || e.ExecutionId != null || e.EventType == TaskEventType.TaskAccepted
                     || e.EventType == TaskEventType.TaskAssigned || e.EventType == TaskEventType.TaskReserved), ct);
            // Older direct handoffs may have no binding. Never infer that a dispatched or
            // previously claimed attempt is safe to withdraw just because its lease expired.
            string? unclaimed = null;
            if (owner == null && task.ActiveAssignmentId is { } current && task.CurrentGateRunId == null &&
                task.Status is WorkspaceTaskStatus.Assigned or WorkspaceTaskStatus.NeedsReview or WorkspaceTaskStatus.Ready &&
                !executing && !runs.Any(NeedsStop) &&
                attempts.Where(a => a.ReleasedAtUtc == null).ToArray() is [var pending] &&
                pending.AttemptId == current && pending.Status == AssignmentAttemptStatus.Assigned &&
                !await db.AgentExecutionReservations.AnyAsync(r => r.WorkspaceId == ws && r.TaskId == id && r.Status == "active", ct) &&
                !await db.TaskDispatchOutbox.AnyAsync(o => o.WorkspaceId == ws && o.TaskId == id && o.AssignmentId == current, ct) &&
                !await db.TaskEvents.AnyAsync(e => e.WorkspaceId == ws && e.TaskId == id && e.AssignmentId == current &&
                    (e.EventType == TaskEventType.TaskAccepted || e.ExecutionId != null), ct) &&
                !await db.TaskExecutionBindings.AnyAsync(b => b.AssignmentId == current &&
                    (b.TaskId != id || b.DeliveryId != "direct:" + current || b.StartedAtUtc != null ||
                        b.SessionId != null || b.ExecutionId != null), ct))
                unclaimed = pending.AgentId;
            return new(runs, assigned, executing, history, children.Count,
                children.Count(status => !TaskStateMachine.IsTerminal(status)),
                task.BlockerKind == "approval_required" || runs.Any(r => r.Pending || r.Phase == TaskPipelineRunStatus.AwaitingApproval),
                plan.Count == 0 ? null : plan.Single() == 1, unclaimed);
        }
        catch (DbException)
        {
            throw Conflict(id, "暂时无法核实执行或审批状态，请刷新后重试。");
        }
    }

    // Follow explicit assignment/Goal lineage, including a retried command after a released attempt.
    internal static IQueryable<ChatExecutionCommandEntity> LiveCommands(PlatformDbContext db, string ws, string id)
        => db.ChatExecutionCommands.Where(c => c.WorkspaceId == ws &&
            (c.Status == "pending" || c.Status == "running" || c.Status == "leased" || c.Status == "cancel_requested"
                || db.ExecutionRuns.Any(r => r.CommandId == c.CommandId && r.CompletedAt == null &&
                    (r.Status == "running" || r.Status == "leased" || r.Status == "cancel_requested"))) &&
            (db.TaskExecutionBindings.Any(b => b.TaskId == id && (b.SessionId == null || b.SessionId == c.SessionId)
                && db.TaskAssignmentAttempts.Any(a => a.AttemptId == b.AssignmentId && a.TaskId == id
                    && a.AgentId == c.AgentInstanceId && a.WorkspaceId == ws)
                && (b.ExecutionId == c.CommandId || db.ExecutionRuns.Any(x => x.CommandId == c.CommandId && x.RunId == b.ExecutionId)
                    || db.MessageDeliveries.Any(d => d.DeliveryId == b.DeliveryId && d.WorkspaceId == ws
                        && d.ClaimedByExecutionId == c.CommandId)))
              || db.TaskGoalBindings.Any(b => b.WorkspaceId == ws && b.TaskId == id && b.AgentInstanceId == c.AgentInstanceId
                && db.GoalIterations.Any(i => i.GoalRunId == b.GoalRunId && i.CommandId == c.CommandId))));

    internal const string TodoCompleted = "todo_completed";

    internal sealed class TodoRejected(string code, string message) : Exception(message)
    {
        internal string Code => code;
    }

    // Called both for the detail snapshot and again under the command's write transaction.
    internal static async Task<TodoRejected?> TodoRejectionAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        Facts facts, CancellationToken ct, bool undo = false)
    {
        if (facts.Busy)
            return new("todo.active_execution", "任务正在执行或已指派，请先处理当前执行。");
        if (facts.HasHistory)
            return new("todo.execution_history", "这项任务有指派或执行记录，请在交付物中走验收流程。");
        if (task.CurrentGateRunId != null || task.CompletionReceiptId != null ||
            task.VerificationRulePackIdsJson is { } packs && !EmptyRulePacks(packs) ||
            task.AcceptanceCriteria?.Trim(' ', '\t', '\r', '\n').Length > 0 || task.DispatchPolicyTemplateId != null ||
            facts.Approval || facts.WorkflowReady != null)
            return new("todo.verification_required", "任务有验收或审批要求，请在交付物中核对。");
        if ((undo ? task.Status != WorkspaceTaskStatus.Completed :
                task.Status is not (WorkspaceTaskStatus.Backlog or WorkspaceTaskStatus.Ready)) ||
            task.AutoDispatchEnabled || task.TaskType != "general" || task.WorkItemKind != "task" || facts.Children != 0)
            return new("todo.not_ordinary", "仅普通待办可以这样操作，请刷新并查看任务详情。");
        var ws = task.WorkspaceId;
        var id = task.TaskId;
        if (await db.TaskDependencies.AnyAsync(d => d.WorkspaceId == ws && d.PredecessorTaskId == id, ct))
            return new("todo.downstream_dependency", "有其他任务依赖此项，请先检查任务依赖并走验收流程。");
        if (await db.Database.SqlQuery<int>($"""
                SELECT 1 AS Value FROM gate_runs WHERE workspace_id={ws} AND target_kind='task' AND target_id={id}
                UNION ALL SELECT 1 AS Value FROM task_acceptance_evidence WHERE workspace_id={ws} AND task_id={id}
                UNION ALL SELECT 1 AS Value FROM task_comments c JOIN task_post_details d ON d.comment_id=c.comment_id
                    WHERE c.workspace_id={ws} AND c.task_id={id} AND d.deliverable=1
                """).AnyAsync(ct))
            return new("todo.verification_required", "已有交付或验收记录，请在交付物中核对。");
        return null;
    }

    private static bool EmptyRulePacks(string json)
    {
        try { return System.Text.Json.JsonSerializer.Deserialize<string[]>(json) is { Length: 0 }; }
        catch (System.Text.Json.JsonException) { return false; }
    }

    internal static async Task RequireDiscussionAsync(PlatformDbContext db, WorkspaceTaskEntity task, Facts facts, CancellationToken ct)
    {
        if (task.Status != WorkspaceTaskStatus.Backlog || task.AutoDispatchEnabled || facts.Busy ||
            task.CurrentGateRunId != null || facts.HasHistory || facts.Children != 0 || facts.Approval || !string.IsNullOrWhiteSpace(task.AcceptanceCriteria)
            || task.TaskType is not ("general" or "discussion")
            || await db.Database.SqlQuery<int>($"""
                SELECT 1 AS Value FROM gate_runs WHERE workspace_id={task.WorkspaceId} AND target_kind='task'
                  AND target_id={task.TaskId} AND status NOT IN ('superseded','cancelled','failed','settled')
                UNION ALL SELECT 1 AS Value FROM task_acceptance_evidence
                  WHERE workspace_id={task.WorkspaceId} AND task_id={task.TaskId} AND revoked=0
                """).AnyAsync(ct)
            || await (from comment in db.TaskComments join detail in db.TaskPostDetails on comment.CommentId equals detail.CommentId
                      where comment.WorkspaceId == task.WorkspaceId && comment.TaskId == task.TaskId && detail.Deliverable
                      select comment.Id).AnyAsync(ct))
            throw Conflict(task.TaskId, "有执行记录、交付要求或子任务，不能按纯讨论结束。请走验收或关闭任务。");
    }

    private sealed record Receipt(int Version, string VerificationId, string Criteria, string Checks, string Reports);
    internal static async Task<(string? Id, string? Gap)> InspectAsync(
        PlatformDbContext db, WorkspaceTaskEntity task, Facts facts, CancellationToken ct)
    {
        var evidence = await InspectEvidenceAsync(db, task, facts, ct);
        return (evidence.Id, evidence.Gap);
    }

    internal sealed record Evidence(string? Id, string? Gap, IReadOnlyList<string> References, bool Available = true,
        int? Version = null, IReadOnlyList<TaskDeliveryCheck>? Checks = null,
        IReadOnlyList<GoalCheckReport>? VerifiedReports = null);

    internal static Task<Evidence> InspectEvidenceAsync(
        PlatformDbContext db, WorkspaceTaskEntity task, Facts facts, CancellationToken ct)
        => ReadReceiptAsync(db, task, facts, null, ct);

    // Historical reads must follow the conclusion event. Writers always inspect the exact current version.
    internal static async Task<Evidence> ReadReceiptAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        Facts facts, string? acceptedId, CancellationToken ct)
    {
        try
        {
            var receipt = await db.Database.SqlQuery<Receipt>($"""
                SELECT task_version Version, verification_id VerificationId, criteria_json Criteria, checks_json Checks, reports_json Reports
                FROM task_acceptance_evidence WHERE workspace_id={task.WorkspaceId}
                  AND task_id={task.TaskId} AND revoked=0
                  AND (({acceptedId} IS NULL AND task_version={task.Version} AND delivery_revision={task.DeliveryRevision})
                    OR (verification_id={acceptedId} AND task_version < {task.Version}))
                """).SingleOrDefaultAsync(ct);
            if (receipt != null && !string.IsNullOrWhiteSpace(receipt.VerificationId))
            {
                var options = System.Text.Json.JsonSerializerOptions.Web;
                var reports = System.Text.Json.JsonSerializer.Deserialize<List<GoalCheckReport>>(receipt.Reports, options);
                var criteria = System.Text.Json.JsonSerializer.Deserialize<List<GoalCriterion>>(receipt.Criteria, options);
                var checks = System.Text.Json.JsonSerializer.Deserialize<List<GoalCheckSpec>>(receipt.Checks, options);
                if (criteria == null || checks == null || reports == null)
                    throw new System.Text.Json.JsonException();
                var rows = new List<TaskDeliveryCheck>();
                var gap = AcceptanceGap(task, facts, criteria, checks, reports, rows: rows);
                var references = gap == null ? rows.SelectMany(r => r.EvidenceRefs).Distinct().ToArray() : [];
                // The UI groups by criterion. Persist every required check separately for settlement.
                var verified = gap == null ? checks.Where(s => criteria.Any(c => c.Required &&
                        c.Id == s.CriterionId && c.Revision == s.CriterionRevision))
                    .Select(s => reports.Single(r => r.CheckId == s.CheckId)).ToArray() : [];
                return new(receipt.VerificationId, gap, references, true, receipt.Version, rows, verified);
            }
        }
        catch (Exception ex) when (ex is DbException or System.Text.Json.JsonException)
        {
            return new(null, AcceptanceGap(task, facts) + "无法读取验收凭据，请重试。", [], false);
        }
        return new(null, AcceptanceGap(task, facts), []);
    }

    internal static bool RequiresDevice(string? text) => text != null &&
        (text.Contains("真机") || text.Contains("实机") || text.Contains("真实设备") || text.Contains("实体设备") ||
         text.Contains("real device", StringComparison.OrdinalIgnoreCase) || text.Contains("real_device", StringComparison.OrdinalIgnoreCase));

    internal static string? AcceptanceGap(WorkspaceTaskEntity task, Facts facts,
        IReadOnlyList<GoalCriterion>? criteria = null, IReadOnlyList<GoalCheckSpec>? checks = null,
        IReadOnlyList<GoalCheckReport>? reports = null, string? turnId = null,
        List<TaskDeliveryCheck>? rows = null)
    {
        var gaps = new List<string>();
        if (facts.UnclaimedAgentId != null) gaps.Add("指派尚未认领，可等待执行者接手或撤回指派");
        else if (facts.Busy) gaps.Add("仍有执行在运行，请先停止执行");
        if (facts.OpenChildren > 0) gaps.Add($"还有 {facts.OpenChildren} 个未结束子任务");
        if (facts.Approval) gaps.Add("有未决审批");
        if (facts.WorkflowReady == false) gaps.Add("本版必需工作流缺失或未通过");
        if (facts.WorkflowReady == null && facts.Runs.Any(r => r.Phase == TaskPipelineRunStatus.Failed)) gaps.Add("工作流失败，请先处理失败节点");
        if (criteria?.Any(c => c is null) == true || checks?.Any(c => c is null) == true ||
            reports?.Any(r => r is null || r.EvidenceRefs is null) == true)
            return "验收凭据不完整，请重新提交本版检查报告。";
        var required = criteria?.Where(c => c.Required).ToList() ?? [];
        if (required.Count == 0)
        {
            gaps.Add(string.IsNullOrWhiteSpace(task.AcceptanceCriteria)
                ? "请补充必验项并提交本版通过证据" : "本版尚无检查报告，提交验收后才能签收");
        }
        // No trusted device-run registry yet. Neither a label nor a synthetic report can prove device origin.
        if (RequiresDevice(task.AcceptanceCriteria) || required.Any(c => RequiresDevice(c.Requirement) || RequiresDevice(c.Kind)) ||
            checks?.Any(s => required.Any(c => c.Id == s.CriterionId) &&
                (RequiresDevice(s.Kind) || RequiresDevice(s.ExpectedEvidence))) == true)
            gaps.Add("缺少可追溯的真机实测记录，合成模拟不能替代");
        foreach (var criterion in required)
        {
            var specs = checks?.Where(s => s.CriterionId == criterion.Id && s.CriterionRevision == criterion.Revision).ToList() ?? [];
            var evaluated = GoalCheckEvidencePolicy.Evaluate(specs, reports, turnId);
            var missing = string.IsNullOrWhiteSpace(criterion.Id) || string.IsNullOrWhiteSpace(criterion.Requirement) ||
                criterion.Revision < 1 || specs.Count == 0 ||
                criteria!.Count(c => c.Id == criterion.Id) != 1 ||
                specs.Any(s => string.IsNullOrWhiteSpace(s.CheckId) || checks!.Count(x => x.CheckId == s.CheckId) != 1 ||
                    reports?.Count(r => r.CheckId == s.CheckId) != 1 ||
                    reports.Any(r => r.CheckId == s.CheckId && (r.EvidenceUnavailable || !string.IsNullOrEmpty(r.FailureCode)))) ||
                evaluated.Any(r =>
                    r.Status != GoalCriterionResultStatuses.Passed || !r.EvidenceRefs.Any(e => !string.IsNullOrWhiteSpace(e)));
            if (missing) gaps.Add($"{criterion.Id} 缺少本版有效通过证据");
            if (rows == null) continue;

            var device = RequiresDevice(task.AcceptanceCriteria) || RequiresDevice(criterion.Requirement) ||
                RequiresDevice(criterion.Kind) || checks?.Any(s => s.CriterionId == criterion.Id &&
                    (RequiresDevice(s.Kind) || RequiresDevice(s.ExpectedEvidence))) == true;
            // Only expose references from declared, matching checks. A file or a label cannot prove device origin.
            var refs = missing ? [] : evaluated.SelectMany(r => r.EvidenceRefs).Where(e => !string.IsNullOrWhiteSpace(e)).Distinct().ToArray();
            var synthetic = criterion.Kind == "synthetic" || specs.Any(s => s.Kind == "synthetic");
            rows.Add(new(criterion.Id, criterion.Requirement, !missing && !device,
                device ? "缺少真机实测记录" : missing ? "待补本版有效通过证据" : "检查通过",
                synthetic ? "合成模拟" : missing ? "待测" : specs.Any(s => s.Kind == "text-assertion") ? "文本检查" : "受控检查", refs));
        }
        return gaps.Count == 0 ? null : $"还差 {gaps.Count} 项未达标，" + string.Join("；", gaps) + "。";
    }
}
