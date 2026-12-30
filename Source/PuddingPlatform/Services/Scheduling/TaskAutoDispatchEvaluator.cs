using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingCode.Goals;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.Scheduling;

/// <summary>
/// Deterministic, side-effect-free scheduler planner. It proves dependency,
/// logical availability and execution-window gates and selects at most one
/// Task per Agent. It does not reserve, mutate, send or create a Goal.
/// </summary>
public sealed class TaskAutoDispatchEvaluator(
    IDbContextFactory<PlatformDbContext> dbFactory,
    ITaskDependencyStore dependencyStore,
    IAgentAvailabilityProjectionStore availabilityStore,
    IExecutionWindowResolver executionWindowResolver,
    IWorkspaceAgentCatalog agentCatalog,
    IOptions<TaskAutoDispatchOptions> options,
    TimeProvider timeProvider,
    IOptions<TaskDispatcherOptions>? dispatcher = null,
    IOptionsMonitor<TaskGateOptions>? gates = null) : ITaskAutoDispatchEvaluator
{
    private readonly TaskAutoDispatchOptions _options = options.Value;

    public async Task<IReadOnlyList<TaskAutoDispatchCandidateDecision>> EvaluateAsync(
        string workspaceId,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        if (limit is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(limit));

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var full = await TaskDispatchAdmission.AtCapacityAsync(db, workspaceId,
            dispatcher?.Value.MaxPendingVerificationAndBlockedWip ?? 0, ct);
        // EF SQLite cannot translate DateTimeOffset ORDER BY. The columns are
        // persisted as ISO timestamps, so SQLite julianday gives deterministic
        // UTC ordering while the LIMIT keeps every scan bounded.
        var candidates = await db.WorkspaceTasks
            .FromSqlInterpolated($"""
                SELECT *
                FROM workspace_tasks
                WHERE workspace_id = {workspaceId}
                  AND triage_state = {TaskTriage.Accepted} AND work_item_kind <> 'issue'
                  AND status IN ({(int)WorkspaceTaskStatus.Ready}, {(int)WorkspaceTaskStatus.Deferred})
                  AND current_gate_run_id IS NULL AND auto_dispatch_enabled = 1 AND dispatch_policy_template_id IS NULL
                  -- Stage 2（D2）：容器母卡不得进入派发候选（即使 opt-in 也不派发）。
                  AND NOT EXISTS (SELECT 1 FROM workspace_tasks child
                                  WHERE child.workspace_id = workspace_tasks.workspace_id
                                    AND child.parent_task_id = workspace_tasks.task_id)

                ORDER BY CASE WHEN {full} AND lower(task_type) IN
                             (SELECT value FROM json_each({TaskDispatchAdmission.CodingTypesJson})) THEN 1 ELSE 0 END,
                         priority ASC,
                         CASE WHEN due_at_utc IS NULL THEN 1 ELSE 0 END ASC,
                         julianday(due_at_utc) ASC,
                         CASE WHEN not_before_utc IS NULL THEN 1 ELSE 0 END ASC,
                         julianday(not_before_utc) ASC,
                         julianday(created_at_utc) ASC,
                         sort_order ASC,
                         task_id ASC
                LIMIT {limit}
                """)
                        .AsNoTracking()
            .ToListAsync(ct);

        return await EvaluateCandidatesAsync(db, full, workspaceId, candidates, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TaskAutoDispatchCandidateDecision>> EvaluateTasksAsync(
        string workspaceId,
        IReadOnlyCollection<string> taskIds,
        int candidateLimit,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentNullException.ThrowIfNull(taskIds);
        if (candidateLimit is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(candidateLimit));
        var distinctIds = taskIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (distinctIds.Length == 0)
            return [];

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var candidates = await db.WorkspaceTasks
            .AsNoTracking()
            .Where(TaskTriage.Eligible)
            .Where(entity => entity.WorkspaceId == workspaceId
                             && distinctIds.Contains(entity.TaskId)
                             && (entity.Status == WorkspaceTaskStatus.Ready
                                 || entity.Status == WorkspaceTaskStatus.Deferred)
                             && entity.CurrentGateRunId == null && entity.AutoDispatchEnabled && entity.DispatchPolicyTemplateId == null
                             // Stage 2（D2）：容器母卡不得进入派发候选（与工作区扫描 SQL 同口径）。
                             && !db.WorkspaceTasks.Any(child => child.WorkspaceId == entity.WorkspaceId
                                 && child.ParentTaskId == entity.TaskId))
            .ToListAsync(ct);
        // 与工作区扫描 SQL 的排序保持一致（priority ASC → due 空值靠后 → not_before 空值靠后
        // → created → sort_order → task_id），保证 candidateLimit 截断的确定性。
        var full = await TaskDispatchAdmission.AtCapacityAsync(db, workspaceId,
            dispatcher?.Value.MaxPendingVerificationAndBlockedWip ?? 0, ct);
        var ordered = candidates
            .OrderBy(entity => full && TaskDispatchAdmission.IsCoding(entity.TaskType))
            .ThenBy(entity => (int)entity.Priority)
            .ThenBy(entity => entity.DueAtUtc.HasValue ? 0 : 1)
            .ThenBy(entity => entity.DueAtUtc ?? DateTimeOffset.MaxValue)
            .ThenBy(entity => entity.NotBeforeUtc.HasValue ? 0 : 1)
            .ThenBy(entity => entity.NotBeforeUtc ?? DateTimeOffset.MaxValue)
            .ThenBy(entity => entity.CreatedAtUtc)
            .ThenBy(entity => entity.SortOrder)
            .ThenBy(entity => entity.TaskId, StringComparer.Ordinal)
            .Take(candidateLimit)
            .ToList();

        return await EvaluateCandidatesAsync(db, full, workspaceId, ordered, ct);
    }

    /// <summary>工作区扫描与 task-scoped 入口共享的逐卡评估管线（可用性重建 + 各道门 + 评分 + 每 Agent 单卡）。</summary>
    private async Task<List<TaskAutoDispatchCandidateDecision>> EvaluateCandidatesAsync(
        PlatformDbContext admission, bool full, string workspaceId,
        List<WorkspaceTaskEntity> candidates,
        CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        var agents = await agentCatalog.ListAgentsAsync(workspaceId, ct);
        var availabilityByAgent = new Dictionary<string, AgentAvailabilitySnapshot>(
            StringComparer.Ordinal);
        foreach (var agent in agents.OrderBy(item => item.AgentId, StringComparer.Ordinal))
        {
            availabilityByAgent[agent.AgentId] = await availabilityStore.RebuildAsync(
                workspaceId,
                agent.AgentId,
                ct);
        }
        var decisions = new List<TaskAutoDispatchCandidateDecision>(candidates.Count);
        var selectedAgents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var task in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var taskScore = TaskSchedulerScorer.Score(task, now);
            var defer = full && TaskDispatchAdmission.IsCoding(task.TaskType) ? "verification_backlog" :
                await TaskDispatchAdmission.OverlapsAsync(admission, task, null, ct) ? "write_scope_busy" : null;
            if (defer != null)
            {
                decisions.Add(Decision(workspaceId, task.TaskId, task.PreferredAgentId,
                    TaskAutoDispatchCandidateVerdict.Deferred, defer, now,
                    taskType: task.TaskType, scoreBreakdown: taskScore));
                continue;
            }
            var timeGate = Later(task.NotBeforeUtc, task.NextEligibleAtUtc);
            if (timeGate > now)
            {
                decisions.Add(Decision(workspaceId, task.TaskId, task.PreferredAgentId,
                    TaskAutoDispatchCandidateVerdict.Deferred, "task_not_yet_eligible", now,
                    taskType: task.TaskType, nextEligibleAtUtc: timeGate,
                    scoreBreakdown: taskScore));
                continue;
            }

            var dependency = await dependencyStore.EvaluateAsync(workspaceId, task.TaskId, ct);
            if (dependency.State != TaskDependencyEvaluationState.Satisfied)
            {
                decisions.Add(Decision(
                    workspaceId,
                    task.TaskId,
                    task.PreferredAgentId,
                    dependency.State == TaskDependencyEvaluationState.Broken
                        ? TaskAutoDispatchCandidateVerdict.Denied
                        : TaskAutoDispatchCandidateVerdict.Deferred,
                    dependency.State == TaskDependencyEvaluationState.Broken
                        ? "task_dependency_broken"
                        : "task_dependency_waiting",
                    now,
                    taskType: task.TaskType,
                    dependencyState: dependency.State.ToString().ToLowerInvariant(),
                    scoreBreakdown: taskScore));
                continue;
            }

            var typeRoute = _options.RouteFor(task.TaskType);
            if (!TaskExecutionPlanCompiler.TryCompile(task, typeRoute, out var executionPlan, out var planCode))
            {
                decisions.Add(Decision(
                    workspaceId,
                    task.TaskId,
                    task.PreferredAgentId,
                    TaskAutoDispatchCandidateVerdict.Denied,
                    planCode,
                    now,
                    taskType: task.TaskType,
                    taskVersion: task.Version,
                    dependencyState: "satisfied",
                    scoreBreakdown: taskScore));
                continue;
            }

            // Agent 选择：确定性加权评分（total desc）→ AgentId 稳定序。
            // RouteMatcher 兼容性仍是硬门：不兼容 agent 不进入排序，仅通过 deny 行的
            // breakdown（agent 因子全 0）承载 task 侧信号。
            // 单卡验收与固定工作流均限定作者。忙碌时不能改派给验收人或其他空闲人员。
            TaskGatePolicy? policy = null;
            var validPolicy = gates?.CurrentValue.TryResolveCard(workspaceId, task.TaskId, out policy) != false;
            var routedAgents = agents
                .Where(agent => validPolicy && (policy == null || agent.AgentId == policy.AuthorId))
                .Select(agent =>
                {
                    var route = TaskAgentRouteMatcher.Evaluate(task, agent, typeRoute);
                    var score = TaskSchedulerScorer.Score(
                        task, availabilityByAgent[agent.AgentId], route.Compatible, route.Code, now);
                    return (Agent: agent, Route: route, Score: score);
                })
                .Where(item => item.Route.Compatible)
                .OrderByDescending(item => item.Score.Total)
                .ThenBy(item => item.Agent.AgentId, StringComparer.Ordinal)
                .ToArray();

            // 显式 preferred_agent_id 是硬亲和而非偏好（事故卡 4ed930e7）：preferred 兼容时
            // 恒排第一；其门控未过则整卡 Deferred(preferred_busy)，本轮绝不静默 fallback 给
            // 其他 agent。allow_agent_fallback 布尔仍只作用于 RouteMatcher 的硬过滤。
            var preferredAgentId = task.PreferredAgentId;
            var hasPreferred = !string.IsNullOrWhiteSpace(preferredAgentId);
            var preferredIndex = hasPreferred
                ? Array.FindIndex(
                    routedAgents,
                    item => string.Equals(item.Agent.AgentId, preferredAgentId, StringComparison.Ordinal))
                : -1;
            if (preferredIndex > 0)
            {
                var preferred = routedAgents[preferredIndex];
                routedAgents = new[] { preferred }
                    .Concat(routedAgents.Where((_, index) => index != preferredIndex))
                    .ToArray();
            }

            if (routedAgents.Length == 0)
            {
                decisions.Add(Decision(
                    workspaceId,
                    task.TaskId,
                    task.PreferredAgentId,
                    TaskAutoDispatchCandidateVerdict.Denied,
                    !validPolicy ? "ambiguous_gate_policy" :
                    !task.AllowAgentFallback && !string.IsNullOrWhiteSpace(task.PreferredAgentId)
                        ? "preferred_agent_unavailable_or_incompatible"
                        : "no_compatible_agent",
                    now,
                    taskType: task.TaskType,
                    dependencyState: "satisfied",
                    scoreBreakdown: taskScore));
                continue;
            }

            TaskAutoDispatchCandidateDecision? lastDeferred = null;
            foreach (var routed in routedAgents)
            {
                // 硬亲和：上一 candidate 即 preferred 且门控未过 → 整卡推迟，
                // 不再尝试其余 agent（禁用静默 fallback）。
                if (hasPreferred && lastDeferred is not null && string.Equals(
                        lastDeferred.AgentId, preferredAgentId, StringComparison.Ordinal))
                {
                    decisions.Add(AsPreferredBusy(lastDeferred, now, _options.ScanInterval));
                    lastDeferred = null;
                    break;
                }

                var agentId = routed.Agent.AgentId;
                var availability = availabilityByAgent[agentId];
                if (!availability.CanAcceptAutomaticTask(now))
                {
                    lastDeferred = Decision(workspaceId, task.TaskId, agentId,
                        TaskAutoDispatchCandidateVerdict.Deferred, "agent_not_idle", now,
                        taskType: task.TaskType,
                        agentSelectionCode: routed.Route.Code,
                        routingFingerprint: routed.Route.Fingerprint,
                        availabilityVersion: availability.Version,
                        availabilityReason: availability.ReasonCode,
                        dependencyState: "satisfied",
                        scoreBreakdown: routed.Score);
                    continue;
                }

                var minimumIdle = _options.MinimumIdle < TimeSpan.Zero
                    ? TimeSpan.FromMinutes(30)
                    : _options.MinimumIdle;
                var minimumIdleUntil = availability.IdleSinceUtc?.Add(minimumIdle);
                if (minimumIdleUntil > now)
                {
                    lastDeferred = Decision(workspaceId, task.TaskId, agentId,
                        TaskAutoDispatchCandidateVerdict.Deferred, "agent_idle_grace_period", now,
                        taskType: task.TaskType,
                        agentSelectionCode: routed.Route.Code,
                        routingFingerprint: routed.Route.Fingerprint,
                        nextEligibleAtUtc: minimumIdleUntil,
                        availabilityVersion: availability.Version,
                        availabilityReason: availability.ReasonCode,
                        dependencyState: "satisfied",
                        scoreBreakdown: routed.Score);
                    continue;
                }

                var window = await executionWindowResolver.EvaluateAsync(
                    workspaceId, agentId, task.ExecutionWindow, now, ct);
                if (window.Verdict != ExecutionWindowVerdict.Allow)
                {
                    lastDeferred = Decision(workspaceId, task.TaskId, agentId,
                        TaskAutoDispatchCandidateVerdict.Deferred,
                        window.Verdict == ExecutionWindowVerdict.Unknown
                            ? "execution_window_unknown"
                            : "execution_window_closed",
                        now,
                        taskType: task.TaskType,
                        agentSelectionCode: routed.Route.Code,
                        routingFingerprint: routed.Route.Fingerprint,
                        nextEligibleAtUtc: window.NextEligibleAtUtc,
                        availabilityVersion: availability.Version,
                        availabilityReason: availability.ReasonCode,
                        dependencyState: "satisfied",
                        windowCode: window.Code,
                        scoreBreakdown: routed.Score);
                    continue;
                }

                if (!selectedAgents.Add(agentId))
                {
                    lastDeferred = Decision(workspaceId, task.TaskId, agentId,
                        TaskAutoDispatchCandidateVerdict.Deferred,
                        "agent_already_selected_this_scan", now,
                        taskType: task.TaskType,
                        agentSelectionCode: routed.Route.Code,
                        routingFingerprint: routed.Route.Fingerprint,
                        availabilityVersion: availability.Version,
                        availabilityReason: availability.ReasonCode,
                        dependencyState: "satisfied",
                        windowCode: window.Code,
                        scoreBreakdown: routed.Score);
                    continue;
                }

                decisions.Add(Decision(workspaceId, task.TaskId, agentId,
                    TaskAutoDispatchCandidateVerdict.Eligible, "eligible", now,
                    taskType: task.TaskType,
                    agentSelectionCode: routed.Route.Code,
                    routingFingerprint: routed.Route.Fingerprint,
                    taskVersion: task.Version,
                    conversationId: availability.MainConversationId,
                    executionWindow: task.ExecutionWindow,
                    executionPlanFingerprint: executionPlan!.Fingerprint,
                    executionPlanSchemaVersion: executionPlan.SchemaVersion,
                    executionPlanVersion: executionPlan.PlanVersion,
                    availabilityVersion: availability.Version,
                    availabilityReason: availability.ReasonCode,
                    dependencyState: "satisfied",
                    windowCode: window.Code,
                    scoreBreakdown: routed.Score));
                lastDeferred = null;
                break;
            }

            if (lastDeferred is not null)
            {
                decisions.Add(
                    hasPreferred && string.Equals(lastDeferred.AgentId, preferredAgentId, StringComparison.Ordinal)
                        ? AsPreferredBusy(lastDeferred, now, _options.ScanInterval)
                        : lastDeferred);
            }
        }

        return decisions;
    }

    private static TaskAutoDispatchCandidateDecision Decision(
        string workspaceId,
        string taskId,
        string? agentId,
        TaskAutoDispatchCandidateVerdict verdict,
        string code,
        DateTimeOffset now,
        string? taskType = null,
        string? agentSelectionCode = null,
        string? routingFingerprint = null,
        DateTimeOffset? nextEligibleAtUtc = null,
        int? taskVersion = null,
        string? conversationId = null,
        TaskExecutionWindow? executionWindow = null,
        string? executionPlanFingerprint = null,
        int? executionPlanSchemaVersion = null,
        int? executionPlanVersion = null,
        long? availabilityVersion = null,
        string? availabilityReason = null,
                string? dependencyState = null,
        string? windowCode = null,
        TaskSchedulerScoreBreakdown? scoreBreakdown = null) => new()
    {
        WorkspaceId = workspaceId,
        TaskId = taskId,
        TaskVersion = taskVersion,
        AgentId = agentId,
        TaskType = taskType,
        AgentSelectionCode = agentSelectionCode,
        AgentRoutingFingerprint = routingFingerprint,
        ConversationId = conversationId,
        ExecutionWindow = executionWindow,
        ExecutionPlanFingerprint = executionPlanFingerprint,
        ExecutionPlanSchemaVersion = executionPlanSchemaVersion,
        ExecutionPlanVersion = executionPlanVersion,
        Verdict = verdict,
        Code = code,
        EvaluatedAtUtc = now,
        NextEligibleAtUtc = nextEligibleAtUtc,
        AvailabilityVersion = availabilityVersion,
                AvailabilityReason = availabilityReason,
        DependencyState = dependencyState,
        WindowCode = windowCode,
        ScoreBreakdown = scoreBreakdown,
    };

    /// <summary>
    /// 显式 preferred 的门控未过 → 整卡推迟（硬亲和）。保留底层门控行的诊断字段
    /// （availabilityReason/windowCode/selection/fingerprint/scoreBreakdown）。
    /// 缺少执行时段配置需要负责人处理，不能误报为忙碌。两者均保留原有重试间隔。
    /// </summary>
    private static TaskAutoDispatchCandidateDecision AsPreferredBusy(
        TaskAutoDispatchCandidateDecision underlying,
        DateTimeOffset now,
        TimeSpan scanInterval) => underlying with
    {
        Code = underlying.Code == TaskSchedulerDecisionCodes.ExecutionWindowUnknown
            ? underlying.Code : TaskSchedulerDecisionCodes.PreferredBusy,
        NextEligibleAtUtc = Later(now.Add(scanInterval), underlying.NextEligibleAtUtc),
    };

    private static DateTimeOffset? Later(DateTimeOffset? first, DateTimeOffset? second)
    {
        if (!first.HasValue)
            return second;
        if (!second.HasValue)
            return first;
        return first > second ? first : second;
    }
}
