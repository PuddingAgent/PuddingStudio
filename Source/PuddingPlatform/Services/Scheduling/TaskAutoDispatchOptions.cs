using PuddingCode.Goals;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;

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
