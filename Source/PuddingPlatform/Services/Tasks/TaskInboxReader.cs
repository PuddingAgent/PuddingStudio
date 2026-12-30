using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Goals;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Scheduling;

namespace PuddingPlatform.Services.Tasks;

public sealed record TaskInboxRequest(string Kind, string Reason, DateTimeOffset SinceUtc,
    string? AgentId = null, string? RunId = null, string? NodeId = null, int? Attempt = null,
    string? RequestId = null, string? SessionId = null, IReadOnlyList<string>? EvidenceRefs = null,
    DateTimeOffset? ExpiresAtUtc = null, bool CanRetry = false,
    string? StageId = null, string? StageKey = null, int? StageVersion = null,
    int? Round = null, string? DeliveryId = null, string? StepTitle = null, int? CompletedSteps = null);

public sealed record TaskInboxRow(string TaskId, int Version, string Title, string Priority,
    DateTimeOffset? DueAtUtc, IReadOnlyList<TaskInboxRequest> Requests, string WorkItemKind = "task");

public sealed record TaskInboxSnapshot(bool IsComplete, IReadOnlyList<TaskInboxRow> Items);

/// <summary>Personal decisions are independent of board buckets and both UI cursors.</summary>
internal sealed partial class TaskInboxReader(IDbContextFactory<PlatformDbContext> factory,
    TaskAutoDispatchOptions options, SqliteTaskPipelineService? pipelines = null, TaskGateOptions? gates = null)
{
    internal string? AutomaticCheckGap(string workspace, string taskId)
    {
        if (gates == null) return TaskGateQueue.PolicyWait.MissingRule;
        if (!gates.TryResolveCard(workspace, taskId, out var policy)) return TaskGateQueue.PolicyWait.DuplicateRule;
        return policy == null ? TaskGateQueue.PolicyWait.MissingRule : null;
    }

    internal async Task<TaskInboxSnapshot> ReadAsync(string workspace, string actor, bool admin,
        CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // Pin all sources to one read snapshot without reserving SQLite's writer slot.
        await db.Database.OpenConnectionAsync(ct);
        await using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await db.Database.UseTransactionAsync(transaction, ct);
        return await ReadSnapshotAsync(db, workspace, actor, admin, null, ct);
    }

    internal async Task<TaskInboxSnapshot> ReadSnapshotAsync(PlatformDbContext db, string workspace,
        string actor, bool admin, string? taskId, CancellationToken ct,
        TaskConclusionGate.Facts? cardFacts = null, TaskConclusionGate.Evidence? cardReceipt = null)
    {
        var now = DateTimeOffset.UtcNow;
        var writers = await WorkspaceAccessQuery.Users(db, workspace, WorkspaceAccessPolicy.Write)
            .OrderByDescending(u => u.UserType == UserType.Admin).ThenBy(u => u.Id)
            .Select(u => new { u.UserId, u.UserType }).ToListAsync(ct);
        var eligible = writers.Select(u => u.UserId).ToHashSet(StringComparer.Ordinal);
        // Only return personal feedback to non-writers. Never include execution or approval requests.
        var notices = await (from e in db.TaskEvents.AsNoTracking()
            join card in db.WorkspaceTasks on e.TaskId equals card.TaskId
            where e.WorkspaceId == workspace && card.WorkspaceId == workspace && e.NotifyUserId == actor &&
                (taskId == null || e.TaskId == taskId) &&
                ((e.DecisionCode == "triage.need_info" && card.TriageState == TaskTriage.NeedInfo &&
                    card.Status == WorkspaceTaskStatus.Backlog && card.ReporterUserId == actor) ||
                 (card.Status == WorkspaceTaskStatus.Closed && card.ReporterUserId == actor &&
                    (e.DecisionCode == "qa.passed" || e.DecisionCode != null && e.DecisionCode.StartsWith("closed: "))) ||
                 (e.DecisionCode == "qa.rejected" && card.Status == WorkspaceTaskStatus.Blocked &&
                    card.BlockerKind == "qa_rejected")) &&
                !db.TaskEvents.Any(later => later.TaskId == e.TaskId && later.Sequence > e.Sequence &&
                    (later.DecisionCode == e.DecisionCode || later.EventType == TaskEventType.TaskClosed))
            select new { card.TaskId, card.Version, card.Title, card.Priority, card.DueAtUtc,
                card.WorkItemKind, e.CreatedAtUtc, e.DecisionCode }).ToListAsync(ct);
        var personal = notices.ToDictionary(n => n.TaskId,
            n => new TaskInboxRequest("decision", TaskTriage.Notification(n.DecisionCode)!, n.CreatedAtUtc));
        if (!eligible.Contains(actor))
            return new(eligible.Count > 0, notices.Select(n => new TaskInboxRow(n.TaskId, n.Version, n.Title,
                TaskWireMaps.PriorityToString(n.Priority), n.DueAtUtc, [personal[n.TaskId]], n.WorkItemKind)).ToArray());
        var administrators = writers.Where(u => u.UserType == UserType.Admin).Select(u => u.UserId).ToHashSet();
        var configured = options.InboxOwnerByWorkspace.GetValueOrDefault(workspace);
        var fallback = configured != null && eligible.Contains(configured) ? configured : writers[0].UserId;
        var signer = configured != null && administrators.Contains(configured) ? configured
            : writers.FirstOrDefault(u => u.UserType == UserType.Admin)?.UserId;
        bool Mine(string? creator, string? initiator = null) =>
            (initiator != null && eligible.Contains(initiator) ? initiator :
                creator != null && eligible.Contains(creator) ? creator : fallback) == actor;

        var tasks = await db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == workspace &&
            (taskId == null || t.TaskId == taskId) && t.Status != WorkspaceTaskStatus.Completed && t.Status != WorkspaceTaskStatus.Cancelled &&
            t.Status != WorkspaceTaskStatus.Archived && t.Status != WorkspaceTaskStatus.Closed)
            .Select(t => new WorkspaceTaskEntity {
                TaskId = t.TaskId, WorkspaceId = t.WorkspaceId, Version = t.Version, Title = t.Title, WorkItemKind = t.WorkItemKind,
                DeliveryRevision = t.DeliveryRevision, CurrentGateRunId = t.CurrentGateRunId,
                Priority = t.Priority, CreatedBy = t.CreatedBy, UpdatedAtUtc = t.UpdatedAtUtc, DueAtUtc = t.DueAtUtc,
                Status = t.Status, BlockerKind = t.BlockerKind, BlockerReason = t.BlockerReason,
                ActiveAssignmentId = t.ActiveAssignmentId, NextEligibleAtUtc = t.NextEligibleAtUtc,
                AutoDispatchEnabled = t.AutoDispatchEnabled, FailureCode = t.FailureCode,
                AcceptanceCriteria = t.AcceptanceCriteria
            }).ToListAsync(ct);
        if (tasks.Count == 0) return new(true, []);
        var ids = tasks.Select(t => t.TaskId).ToArray();
        var json = JsonSerializer.Serialize(ids);
        var stages = (await ReadPendingStagesAsync(db, workspace, json, ct)).ToLookup(s => s.TaskId);
        var nodes = (await ReadNodesAsync(db, workspace, json, now.ToUnixTimeMilliseconds(), ct)).ToLookup(n => n.TaskId);
        // A task may have several runs. Count only finished steps in the request's own run.
        var completedByRun = nodes.SelectMany(group => group)
            .Where(n => n.State == PipelineNodeLifecycleStatus.Completed)
            .ToLookup(n => n.RunId);
        var attempts = (await ReadAttemptsAsync(db, workspace, json, now.ToUnixTimeMilliseconds(), ct)).ToLookup(a => a.TaskId);
        var tools = (await ReadApprovalsAsync(db, workspace, actor, now, ct)).ToLookup(a => a.TaskId);
        var goals = (await (from b in db.TaskGoalBindings
            join g in db.GoalRuns on b.GoalRunId equals g.GoalRunId
            where b.WorkspaceId == workspace && g.WorkspaceId == workspace && ids.Contains(b.TaskId)
            select new { b.TaskId, b.AssignmentId, b.AgentInstanceId, b.CreatedAtUtc, b.ReleasedAtUtc,
                g.Status, g.CreatedByUserId, g.BlockedMessage,
                Verdict = db.GoalVerifications.Where(v => v.GoalRunId == g.GoalRunId)
                    .OrderByDescending(v => v.ActivationEpoch).ThenByDescending(v => v.IterationNo)
                    .Select(v => v.Verdict).FirstOrDefault() }).ToListAsync(ct)).ToLookup(g => g.TaskId);
        var receipts = (await db.Database.SqlQuery<string>($"""
            SELECT e.task_id AS Value FROM task_acceptance_evidence e JOIN workspace_tasks t
              ON e.workspace_id=t.workspace_id AND e.task_id=t.task_id AND e.task_version=t.version
              AND e.delivery_revision=t.delivery_revision AND t.current_gate_run_id IS NULL
            WHERE e.workspace_id={workspace} AND e.revoked=0 AND e.task_id IN (SELECT value FROM json_each({json}))
            """).ToListAsync(ct)).ToHashSet();

        var rows = new List<TaskInboxRow>();
        var pendingIds = options.Enabled && TaskAutoDispatchOptions.IsAuthoritativeMode(options.Mode) &&
            options.WorkspaceIds.Contains(workspace) && !options.PausedWorkspaceIds.Contains(workspace)
            ? tasks.Where(t => t.AutoDispatchEnabled && t.CurrentGateRunId == null && t.ActiveAssignmentId == null &&
                Mine(t.CreatedBy) && t.Status is WorkspaceTaskStatus.Backlog or WorkspaceTaskStatus.Ready or WorkspaceTaskStatus.Deferred)
                .Select(t => t.TaskId).ToArray()
            : [];
        var scheduling = await TaskSchedulerDecisionStore.LatestAsync(db, workspace, options.Mode, pendingIds, ct);
        var approvals = new HashSet<string>();
        var unconfigured = new HashSet<string>();
        if (admin && administrators.Contains(actor) && tasks.Any(t => t.CurrentGateRunId != null))
        {
            // 未配置的卡不会被 TaskGateWorker 领取。只提示本工作区负责签收的管理员，
            // 不将交付留言当作通过凭证，也不为其生成可批准的请求。
            var configuredCards = gates?.Cards.Where(c => c.WorkspaceId == workspace)
                .Select(c => c.TaskId).ToHashSet(StringComparer.Ordinal) ?? [];
            unconfigured = (await db.Database.SqlQuery<string>($"""
                SELECT g.target_id AS Value FROM gate_runs g JOIN workspace_tasks t
                  ON t.workspace_id=g.workspace_id AND t.task_id=g.target_id AND t.current_gate_run_id=g.gate_run_id
                  AND t.delivery_revision=g.delivery_revision AND t.active_assignment_id IS g.assignment_id
                WHERE g.workspace_id={workspace} AND g.target_kind='task' AND g.action='complete'
                  AND g.status='queued' AND g.source IN ('assignment','post','workflow')
                  AND g.target_id IN (SELECT value FROM json_each({json}))
                """).ToListAsync(ct)).Where(id => !configuredCards.Contains(id)).ToHashSet();
            approvals = (await db.Database.SqlQuery<string>($"""
                SELECT g.gate_run_id AS Value FROM gate_runs g JOIN gate_task_snapshots s ON s.run_id=g.gate_run_id
                WHERE g.workspace_id={workspace} AND g.status='approval' AND julianday(g.deadline_utc)>julianday('now')
                  AND json_extract(s.frozen,'$.policy.approverId')={actor}
                  AND NOT EXISTS(SELECT 1 FROM gate_task_decisions d WHERE d.run_id=g.gate_run_id)
                """).ToListAsync(ct)).ToHashSet();
        }
        var complete = true;
        foreach (var t in tasks)
        {
            var id = t.TaskId;
            var requests = tools[id].Select(a => a.Request).ToList();
            if (personal.TryGetValue(id, out var notice)) requests.Add(notice);
            if (t.Status != WorkspaceTaskStatus.Failed && t.CurrentGateRunId == null &&
                stages[id].FirstOrDefault() is { } stage && Mine(t.CreatedBy, stage.Owner))
            {
                var reason = stage.StageKey switch
                {
                    "research" => "调研已有结论，请核对目标和范围。",
                    "plan" => "方案已提交，请确认实施范围和验收标准。",
                    "approve" => "请核对本次交付和独立验收结果，再决定是否归档。",
                    _ => "请审阅当前阶段的交付和检查结果。"
                };
                requests.Add(new("stage", reason, t.UpdatedAtUtc, stage.AgentId,
                    StageId: stage.StageId, StageKey: stage.StageKey, StageVersion: stage.StageVersion,
                    Round: stage.Round, DeliveryId: stage.DeliveryId));
            }
            var current = attempts[id].FirstOrDefault(a => a.AssignmentId == t.ActiveAssignmentId && a.Released == null);
            var latest = attempts[id].MaxBy(a => a.Number);
            var goal = goals[id].MaxBy(g => g.CreatedAtUtc);
            var agent = current?.AgentId ?? latest?.AgentId ?? goal?.AgentInstanceId;
            if (scheduling.TryGetValue(id, out var decision) && decision.CreatedAtUtc >= t.UpdatedAtUtc &&
                SchedulingAdvice(decision.Code) is { } advice)
                requests.Add(new("decision", advice, decision.CreatedAtUtc));
            if (t.CurrentGateRunId is { } run && approvals.Contains(run))
                requests.Add(new("approval", "本版代码已通过机检与核验，批准后将结算完成并解锁依赖。", t.UpdatedAtUtc,
                    agent, RequestId: run, EvidenceRefs: [$"gate://{run}/checks", $"gate://{run}/diff"]));
            if (t.BlockerKind == "gate_attention" && Mine(t.CreatedBy))
                requests.Add(new("decision", t.BlockerReason ?? "自动验收需要关注", t.UpdatedAtUtc, agent));
            var automatic = t.CurrentGateRunId != null || t.NextEligibleAtUtc > now || current?.Retrying == true ||
                goal is { ReleasedAtUtc: null, Status: GoalPhase.Active } ||
                nodes[id].Any(n => n.State == PipelineNodeLifecycleStatus.Deferred && n.Next > now.ToUnixTimeMilliseconds());
            foreach (var n in nodes[id])
            {
                if (!Mine(t.CreatedBy, n.Creator)) continue;
                var request = NodeRequest(n, now, automatic);
                if (request != null)
                    requests.Add(request with { StepTitle = n.Title, CompletedSteps = completedByRun[n.RunId].Count() });
                else if (!automatic && n.Phase == TaskPipelineRunStatus.Active &&
                    n.State is PipelineNodeLifecycleStatus.Running or PipelineNodeLifecycleStatus.Verifying &&
                    !n.Live && now - DateTimeOffset.FromUnixTimeMilliseconds(n.Updated) > options.TrackerStallThreshold &&
                    pipelines?.IsExecutingLocally(n.RunId, n.NodeId, n.Attempt) != true)
                    requests.Add(new("decision", $"「{n.Title}」执行超时，请核实是否需要停止或重跑",
                        DateTimeOffset.FromUnixTimeMilliseconds(n.Updated), n.AgentId, n.RunId, n.NodeId, n.Attempt));
            }

            // Explicit questions/approvals survive parallel work and do not require a waiting board bucket.
            var blocked = t.Status == WorkspaceTaskStatus.Blocked;
            var code = t.Status == WorkspaceTaskStatus.Failed ? t.FailureCode : t.BlockerKind;
            var latestGoal = goal != null && (latest == null || latest.AssignmentId == goal.AssignmentId);
            var exhausted = latestGoal && goal!.Status == GoalPhase.BudgetExhausted &&
                t.Status is WorkspaceTaskStatus.InProgress or WorkspaceTaskStatus.Assigned or WorkspaceTaskStatus.Blocked;
            var needsUser = latestGoal && goal is { Verdict: "needs_user", ReleasedAtUtc: not null };
            var gap = (blocked || t.Status == WorkspaceTaskStatus.NeedsReview) &&
                code is "task_completion_fact_missing" or "execution_terminal_without_task_settlement" or "acceptance_not_verified";
            var owner = latestGoal && (needsUser || exhausted) ? goal?.CreatedByUserId : null;
            if (Mine(t.CreatedBy, owner))
            {
                if (blocked && code == TaskCostGuard.Blocker)
                    requests.Add(new("decision", t.BlockerReason ?? "已达到预算上限，请确认是否继续。", t.UpdatedAtUtc, agent));
                else if (blocked && code == "approval_required")
                    requests.Add(new("approval", t.BlockerReason ?? "请审批执行请求", t.UpdatedAtUtc, agent));
                else if (blocked && (code is "needs_user" or "needs_input" ||
                    (needsUser && code != GoalResumeCodes.CircuitBlockerCode && !gap)))
                    requests.Add(new("reply", t.BlockerReason ?? goal?.BlockedMessage ?? "请补充执行所需的信息", t.UpdatedAtUtc, agent));
                else if (!automatic && (exhausted || ((blocked || t.Status == WorkspaceTaskStatus.Failed) &&
                    code is GoalResumeCodes.CircuitBlockerCode or "retry_exhausted" or "retries_exhausted" or "budget_exhausted" or "work_unit_budget_exhausted")))
                    requests.Add(new("decision", "自动尝试已用尽，请决定重新安排还是停止推进", t.UpdatedAtUtc, agent));
                else if (!automatic && ((blocked && code is "assignment_execution_missing" or "execution_claim_orphaned"
                    or "delivery_terminal_without_execution" or "execution_run_lease_lost" or "unsafe")
                    || (t.Status == WorkspaceTaskStatus.Failed && code is "execution_run_failed" or "execution_run_lease_lost")
                    || (t.Status is WorkspaceTaskStatus.Assigned or WorkspaceTaskStatus.InProgress &&
                        now - (current?.Updated ?? t.UpdatedAtUtc) > options.TrackerStallThreshold &&
                        current?.Live != true && !nodes[id].Any(n => n.Phase != TaskPipelineRunStatus.Failed))))
                    requests.Add(new("decision", "执行已中断或超时，请核对记录并决定是否重新指派", t.UpdatedAtUtc, agent));
            }

            var canSign = admin && actor == (t.CreatedBy != null && administrators.Contains(t.CreatedBy) ? t.CreatedBy : signer);
            if (canSign && unconfigured.Contains(id))
                requests.Add(new("decision", "交付已提交，但本任务还没有自动验收规则。请打开任务核对交付，并安排独立验收。后续任务会等待验收通过。",
                    t.UpdatedAtUtc, agent));
            var checkReceipt = canSign && receipts.Contains(id) &&
                t.Status is WorkspaceTaskStatus.Ready or WorkspaceTaskStatus.NeedsReview;
            var manualGap = gap && !automatic && !t.AutoDispatchEnabled && Mine(t.CreatedBy);
            if (checkReceipt || manualGap)
            {
                var facts = (taskId == id ? cardFacts : null) ?? await TaskConclusionGate.ReadAsync(db, t, ct);
                var evidence = (taskId == id ? cardReceipt : null)
                    ?? await TaskConclusionGate.InspectEvidenceAsync(db, t, facts, ct);
                complete &= evidence.Available;
                if (checkReceipt && evidence is { Id: not null, Gap: null })
                    requests.Add(new("accept", "本版检查和核验已通过，请签收交付", t.UpdatedAtUtc, agent,
                        RequestId: evidence.Id, EvidenceRefs: evidence.References));
                else if (manualGap && !facts.Busy && !facts.Approval && evidence.Gap != null)
                    requests.Add(new("gap", evidence.Gap, t.UpdatedAtUtc, agent));
            }

            if (requests.Count == 0) continue;
            rows.Add(new(id, t.Version, t.Title, TaskWireMaps.PriorityToString(t.Priority), t.DueAtUtc,
                requests.OrderByDescending(Risk).ThenBy(r => r.SinceUtc).ThenBy(r => r.RunId, StringComparer.Ordinal)
                    .ThenBy(r => r.NodeId, StringComparer.Ordinal).ToList(), t.WorkItemKind));
        }

        return new(complete, rows.OrderByDescending(r => Risk(r.Requests[0])).ThenByDescending(r => r.DueAtUtc < now)
            .ThenBy(r => r.Priority, StringComparer.Ordinal).ThenBy(r => r.Requests[0].SinceUtc)
            .ThenBy(r => r.TaskId, StringComparer.Ordinal).ToList());
    }

    private static string? SchedulingAdvice(string code) => code switch
    {
        "description_required" => "请在任务详情里补充目标和交付内容，保存后系统会重新安排。",
        "acceptance_criteria_required" => "请在任务详情里补充验收标准，保存后系统会重新安排。",
        "task_type_unclassified" or "execution_plan_task_type_unsupported" => "请打开任务，选择调研、开发或测试等可执行的任务类型。",
        "execution_window_unknown" => "无法确定允许执行的时段。请核对任务的执行时间和智能体的模型时段设置。",
        "no_compatible_agent" or "preferred_agent_unavailable_or_incompatible" => "没有符合要求的智能体。请打开任务，核对负责人和所需能力。",
        "ambiguous_gate_policy" => "同一任务配置了多套验收规则。请联系管理员确认要保留的规则。",
        _ => null,
    };

    private static bool Risk(TaskInboxRequest request) => request.Kind is "tool" or "approval" or "stage";

    private static TaskInboxRequest? NodeRequest(InboxNode n, DateTimeOffset now, bool automatic)
    {
        var since = DateTimeOffset.FromUnixTimeMilliseconds(n.Updated);
        TaskInboxRequest At(string kind, string reason) => new(kind, reason, since,
            n.AgentId, n.RunId, n.NodeId, n.Attempt, CanRetry: n.State == PipelineNodeLifecycleStatus.Failed);
        if (n.Phase == TaskPipelineRunStatus.Failed)
            return n.Latest && !automatic && !(n.Next > now.ToUnixTimeMilliseconds()) && n.State == PipelineNodeLifecycleStatus.Failed
                ? At("decision", $"「{n.Title}」执行失败，请决定是否重跑") : null;
        return n.State switch
        {
            PipelineNodeLifecycleStatus.AwaitingStartApproval => At("start", $"请批准启动「{n.Title}」"),
            PipelineNodeLifecycleStatus.AwaitingHandoffApproval => At("handoff", $"请批准交接「{n.Title}」"),
            PipelineNodeLifecycleStatus.AwaitingHumanInput => At("reply", string.IsNullOrWhiteSpace(n.Question)
                ? $"「{n.Title}」等待你补充信息" : n.Question),
            _ => null
        };
    }
}
