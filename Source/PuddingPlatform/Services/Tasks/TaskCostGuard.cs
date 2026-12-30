using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

public sealed class TaskCostOptions
{
    public Dictionary<string, WorkspaceCostLimits> Workspaces { get; set; } = new();
}

public sealed class WorkspaceCostLimits
{
    public CostThresholds Task { get; set; } = new();
    public Dictionary<string, CostThresholds> Tasks { get; set; } = new();
    public CostThresholds Daily { get; set; } = new();
    public CostThresholds Workspace { get; set; } = new();
}

public sealed class CostThresholds
{
    public long? SoftTokens { get; set; }
    public long? HardTokens { get; set; }
    public decimal? SoftCost { get; set; }
    public decimal? HardCost { get; set; }
    internal bool Enabled => SoftTokens != null || HardTokens != null || SoftCost != null || HardCost != null;

    internal CostDecision? Check(string scope, long tokens, decimal cost)
    {
        if (tokens >= HardTokens || cost >= HardCost)
            return new(true, $"{scope}已达到预算上限（{tokens:N0} Token，费用 {cost:G}）。请核对预算后重新安排，或停止任务。");
        if (tokens >= SoftTokens || cost >= SoftCost)
            return new(false, $"{scope}已达到预算提醒线（{tokens:N0} Token，费用 {cost:G}）。");
        return null;
    }
}

internal sealed record CostDecision(bool Pause, string Message);

/// <summary>Use the same billing facts as usage summaries. No second balance or
/// settlement journal. A shared resident session counts only inside its assignment.</summary>
public sealed class TaskCostGuard(IOptionsMonitor<TaskCostOptions> options, ILogger<TaskCostGuard> log)
{
    internal static PuddingCode.Models.TokenUsageDto FromCli(PuddingCliRuntime.CliUsage usage)
    {
        static int? Count(long? value) => value is >= 0 ? checked((int)value.Value) : null;
        var input = Count(usage.InputTokens);
        var output = Count(usage.OutputTokens);
        var cached = Count(usage.CacheReadTokens);
        if (!usage.InputIncludesCache)
            input = checked(input + cached.GetValueOrDefault() + Count(usage.CacheCreationTokens).GetValueOrDefault());
        return new()
        {
            PromptTokens = input, CompletionTokens = output, PromptCacheHitTokens = cached,
            TotalTokens = checked(input + output)
        };
    }

    internal const string Blocker = "task_budget_exhausted";
    internal bool Enabled(string ws) => options.CurrentValue.Workspaces.ContainsKey(ws);
    internal string[] Workspaces => options.CurrentValue.Workspaces.Keys.ToArray();

    internal async Task<CostDecision?> CheckAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        DateTimeOffset now, CancellationToken ct)
    {
        var ws = task.WorkspaceId;
        var id = task.TaskId;
        if (!options.CurrentValue.Workspaces.TryGetValue(ws, out var limits)) return null;
        var perTask = limits.Tasks.GetValueOrDefault(id, limits.Task);
        var events = db.TokenUsageEvents.AsNoTracking().Where(e => e.WorkspaceId == ws);
        CostDecision? warning = null;

        async Task<CostDecision?> Evaluate(IQueryable<TokenUsageEventEntity> facts, CostThresholds budget, string scope)
        {
            var sum = await facts.GroupBy(_ => 1).Select(g => new
            {
                Tokens = g.Sum(e => e.TotalTokens), Cost = g.Sum(e => e.TotalCost)
            }).SingleOrDefaultAsync(ct);
            var result = budget.Check(scope, sum?.Tokens ?? 0, sum?.Cost ?? 0);
            if (result is { Pause: true }) return result;
            warning ??= result;
            return null;
        }

        if (perTask.Enabled)
        {
            var bindings = db.Database.SqlQuery<long>($"""
                SELECT u.Id AS Value FROM TokenUsageEvents u
                WHERE u.WorkspaceId={ws} AND EXISTS (
                    SELECT 1 FROM task_execution_bindings b
                    JOIN task_assignment_attempts a ON b.assignment_id=a.attempt_id AND a.task_id=b.task_id
                    WHERE a.workspace_id={ws} AND b.task_id={id} AND b.session_id IN (u.SessionId,u.ParentSessionId)
                    AND julianday(u.OccurredAtUtc)>=julianday(COALESCE(b.started_at_utc,b.bound_at_utc))
                    AND (a.released_at_utc IS NULL OR julianday(u.OccurredAtUtc)<=julianday(a.released_at_utc)))
                """);
            var matched = events.Where(e => bindings.Contains(e.Id));
            if (task.DispatchPolicyTemplateId != null)
            {
                var sessions = db.Database.SqlQuery<string>($"""
                    SELECT DISTINCT 'stage-' || coalesce(json_extract(body,'$.snapshot.stage.runId'),
                        json_extract(body,'$.snapshot.runId')) AS Value
                    FROM task_stage_verdicts WHERE ws={ws} AND task={id}
                    """);
                matched = events.Where(e => bindings.Contains(e.Id) ||
                    e.SessionId != null && sessions.Contains(e.SessionId) ||
                    e.ParentSessionId != null && sessions.Contains(e.ParentSessionId));
            }
            if (await Evaluate(matched, perTask, "这项任务") is { } stop) return stop;
        }
        if (limits.Daily.Enabled)
        {
            var date = now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var today = db.Database.SqlQuery<long>($"""
                SELECT Id AS Value FROM TokenUsageEvents WHERE WorkspaceId={ws} AND date(OccurredAtUtc)={date}
                """);
            if (await Evaluate(events.Where(e => today.Contains(e.Id)), limits.Daily, "工作区今日（UTC）") is { } stop)
                return stop;
        }
        if (limits.Workspace.Enabled && await Evaluate(events, limits.Workspace, "工作区累计用量") is { } total)
            return total;
        return warning;
    }

    internal async Task WarnAsync(PlatformDbContext db, WorkspaceTaskEntity task, CostDecision decision,
        DateTimeOffset now, CancellationToken ct)
    {
        var ws = task.WorkspaceId;
        var id = task.TaskId;
        var code = $"task.budget_warning.{now:yyyyMMdd}";
        if (await db.TaskEvents.AnyAsync(e => e.WorkspaceId == ws && e.TaskId == id && e.DecisionCode == code, ct)) return;
        var seq = await db.TaskEvents.Where(e => e.TaskId == id).MaxAsync(e => (long?)e.Sequence, ct) ?? 0;
        db.TaskEvents.Add(new TaskEventEntity
        {
            EventId = Guid.NewGuid().ToString("N"), TaskId = id, WorkspaceId = ws, Sequence = seq + 1,
            DecisionCode = code, EventType = TaskEventType.TaskUpdated, CreatedAtUtc = now,
            ActorId = "task-budget",
            DetailJson = TaskEventEntity.WriteChanges([new TaskFieldChange("budgetWarning", null, decision.Message)])
        });
        await db.SaveChangesAsync(ct);
        log.LogWarning("Task {TaskId} {Message}", id, decision.Message);
    }
}
