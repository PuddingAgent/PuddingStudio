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

public sealed class TaskAutoDispatchOptions
{
    public const string SectionName = "TaskAutoDispatch";

    /// <summary>Master switch. Default false: no background scans.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Workspace-scoped operator containment. Paused workspaces admit no new
    /// automatic work while status, evaluation and deterministic repair remain available.
    /// </summary>
    public string[] PausedWorkspaceIds { get; set; } = [];

    /// <summary>CAS revision for Admin policy updates.</summary>
    public int PolicyRevision { get; set; }

        /// <summary>
    /// Staged rollout 灰度模式（五值）：
    /// <c>disabled</c>（全关）、<c>shadow</c>（只评估不派发，行为不变）、
    /// <c>authoritative-single</c>（试运行，强制 MaxStartsPerScan=1）、
    /// <c>authoritative-bounded</c>（受限批量，用 MaxStartsPerScan 配置值，默认 2）、
    /// <c>authoritative</c>（全量）。旧两值（shadow|authoritative）语义保留。
    /// </summary>
    public string Mode { get; set; } = "shadow";

    /// <summary>归一化 mode（Trim + lower）。配置与控制面传入一律先归一。</summary>
    public static string NormalizeMode(string? mode)
        => (mode ?? string.Empty).Trim().ToLowerInvariant();

    public static bool IsDisabledMode(string? mode)
        => string.Equals(NormalizeMode(mode), "disabled", StringComparison.Ordinal);

    public static bool IsShadowMode(string? mode)
        => string.Equals(NormalizeMode(mode), "shadow", StringComparison.Ordinal);

    /// <summary>authoritative 系（authoritative / -single / -bounded）共享同一套安全前置与派发线。</summary>
    public static bool IsAuthoritativeMode(string? mode)
        => NormalizeMode(mode) is "authoritative" or "authoritative-single" or "authoritative-bounded";

    /// <summary>
    /// 生效的单轮启动上限：authoritative-single 强制 1（灰度试运行），其余用配置值（clamp 1-32）。
    /// </summary>
    public static int EffectiveMaxStartsPerScan(TaskAutoDispatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var configured = Math.Clamp(options.MaxStartsPerScan, 1, 32);
        return string.Equals(NormalizeMode(options.Mode), "authoritative-single", StringComparison.Ordinal)
            ? Math.Min(configured, 1)
            : configured;
    }

    public string[] WorkspaceIds { get; set; } = ["default"];
    /// <summary>Recovery reconciliation cadence. Events may wake work sooner.</summary>
    public TimeSpan ScanInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Foreground-idle grace before automatic work can reserve an Agent.</summary>
    public TimeSpan MinimumIdle { get; set; } = TimeSpan.FromMinutes(5);
    public int CandidateLimit { get; set; } = 100;
    /// <summary>
    /// Global admission burst limit per scan. Per-Agent selection remains one,
    /// so this only bounds how many idle Agents may start work together.
    /// </summary>
    public int MaxStartsPerScan { get; set; } = 2;
    /// <summary>
    /// Maximum age without a newer canonical Task/Goal/Iteration/Execution fact
    /// before the read-only tracker reports a stalled execution.
    /// </summary>
    public TimeSpan TrackerStallThreshold { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Workspace → user ID for unowned decisions. Only effective for enabled writers.</summary>
    public Dictionary<string, string> InboxOwnerByWorkspace { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, TaskTypeRouteOptions> TaskTypeRoutes { get; set; }
        = new(StringComparer.OrdinalIgnoreCase);

    internal TaskTypeRouteOptions? RouteFor(string type)
    {
        var normalized = TaskRoutingMetadata.NormalizeTaskType(type);
        return TaskTypeRoutes.GetValueOrDefault(normalized) ??
            TaskTypeRoutes.GetValueOrDefault(TaskExecutionTypes.Canonical(normalized));
    }


    // ── P0 Scheduler 事件驱动层（event-driven intents）──────────
    /// <summary>Event-driven layer master switch. Default false: the ledger tail bridge stays off and the periodic worker scan remains the only wake-up.</summary>
    public bool EventDrivenEnabled { get; set; }

    /// <summary>Ledger tail poll cadence for new task_events / conversation_events rows.</summary>
    public TimeSpan IntentPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Maximum intents claimed per coordinator round (also the bridge read batch).</summary>
    public int IntentBatchSize { get; set; } = 50;

    /// <summary>Processing lease held by the coordinator while handling claimed intents.</summary>
    public TimeSpan IntentLease { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Attempts before an intent is parked as dead.</summary>
    public int IntentMaxAttempts { get; set; } = 3;

    public static IReadOnlyList<string> Validate(
        TaskAutoDispatchOptions options,
        TaskBoundGoalOptions taskBoundGoals,
        GoalRunOptions goalRuns)
    {
                var errors = new List<string>();
        var normalizedMode = NormalizeMode(options.Mode);
        if (normalizedMode is not ("disabled" or "shadow" or "authoritative" or "authoritative-single" or "authoritative-bounded"))
            errors.Add("TaskAutoDispatch:Mode must be disabled, shadow, authoritative-single, authoritative-bounded or authoritative.");
        if (options.ScanInterval < TimeSpan.FromSeconds(1)
            || options.ScanInterval > TimeSpan.FromHours(1))
            errors.Add("TaskAutoDispatch:ScanInterval must be between 1s and 1h.");
        if (options.MinimumIdle < TimeSpan.Zero || options.MinimumIdle > TimeSpan.FromDays(1))
            errors.Add("TaskAutoDispatch:MinimumIdle must be between 0 and 24h.");
        if (options.CandidateLimit is < 1 or > 500)
            errors.Add("TaskAutoDispatch:CandidateLimit must be between 1 and 500.");
        if (options.MaxStartsPerScan is < 1 or > 32)
            errors.Add("TaskAutoDispatch:MaxStartsPerScan must be between 1 and 32.");
        if (options.TrackerStallThreshold < TimeSpan.FromMinutes(5)
            || options.TrackerStallThreshold > TimeSpan.FromDays(1))
            errors.Add("TaskAutoDispatch:TrackerStallThreshold must be between 5m and 24h.");
        if (options.IntentPollInterval < TimeSpan.FromMilliseconds(250)
            || options.IntentPollInterval > TimeSpan.FromMinutes(5))
            errors.Add("TaskAutoDispatch:IntentPollInterval must be between 250ms and 5m.");
        if (options.IntentBatchSize is < 1 or > 500)
            errors.Add("TaskAutoDispatch:IntentBatchSize must be between 1 and 500.");
        if (options.IntentLease < TimeSpan.FromSeconds(5)
            || options.IntentLease > TimeSpan.FromHours(1))
            errors.Add("TaskAutoDispatch:IntentLease must be between 5s and 1h.");
        if (options.IntentMaxAttempts is < 1 or > 10)
            errors.Add("TaskAutoDispatch:IntentMaxAttempts must be between 1 and 10.");

        foreach (var (taskType, route) in options.TaskTypeRoutes)
        {
            if (string.IsNullOrWhiteSpace(taskType) || taskType.Length > 64)
                errors.Add("TaskAutoDispatch:TaskTypeRoutes keys must be 1-64 characters.");
            if (route.RequiredCapabilityIds.Any(string.IsNullOrWhiteSpace))
                errors.Add($"TaskAutoDispatch:TaskTypeRoutes:{taskType} contains an empty capability.");
            if (route.AllowedRoles.Any(string.IsNullOrWhiteSpace))
                errors.Add($"TaskAutoDispatch:TaskTypeRoutes:{taskType} contains an empty role.");
        }
                if (options.Enabled
            && IsAuthoritativeMode(options.Mode)
            && (!taskBoundGoals.Enabled || !goalRuns.Enabled || !goalRuns.ContinuationEnabled))
        {
            errors.Add(
                "Authoritative TaskAutoDispatch requires TaskBoundGoals:Enabled, " +
                "GoalRuns:Enabled and GoalRuns:ContinuationEnabled.");
        }
        return errors;
    }
}

public sealed class TaskTypeRouteOptions
{
    public string[] RequiredCapabilityIds { get; set; } = [];
    public string[] AllowedRoles { get; set; } = [];
    public string? RequiredProviderId { get; set; }
    public string? RequiredModelId { get; set; }
}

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
