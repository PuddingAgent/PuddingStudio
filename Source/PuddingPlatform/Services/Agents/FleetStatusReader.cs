using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingCliQuota;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.Agents;

public sealed class FleetStatusReader(WorkspaceAgentFileService files, IDbContextFactory<PlatformDbContext> factory,
    TaskCrewWorktrees trees, ChatExecutionOptions worker, IOptions<TaskDispatcherOptions> dispatch,
    ICliQuotaService? quotas = null, LlmProviderFileService? providers = null,
    IWorkspaceCliInstallations? installations = null) : IFleetStatusReader, IFleetTelemetryProvider
{
    public async Task<object?> ReadAsync(CrewPrincipal who, string? taskId, CancellationToken ct) =>
        (await ReadWorkspaceAsync(new(who.WorkspaceId, who.AgentId, who.ActorId, true, taskId), ct)).Telemetry;

    private static bool Manager(AgentInstanceManifest? caller) =>
        caller is { Lifecycle: null or "Resident", BoundTaskId: null, IsEnabled: true, IsFrozen: false,
            ReclaimedAtUtc: null, Capabilities.AllowTools: true } &&
        caller.Capabilities.AllowedToolIds?.Any(id =>
            string.Equals(id, "cap-manage-tasks", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id, "cap-manage-agents", StringComparison.OrdinalIgnoreCase)) == true;

    public async Task<FleetStatusSnapshot> ReadWorkspaceAsync(FleetReadScope scope, CancellationToken ct = default)
    {
        var ws = scope.WorkspaceId;
        var caller = await files.CrewManifestAsync(ws, scope.CallerAgentId, ct);
        var financial = scope.IncludeTelemetry && Manager(caller);
        List<AgentInstanceManifest> directory = [];
        if (scope.AllowedAgentIds is { } allowed)
        {
            foreach (var id in allowed)
                if (await files.CrewManifestAsync(ws, id, ct) is { } agent) directory.Add(agent);
        }
        else if (caller != null)
            directory = await files.CrewDirectoryAsync(ws, ct);

        var now = DateTimeOffset.UtcNow;
        var facts = await ReadFactsAsync(ws, now, financial, scope.FocusTaskId, ct);
        var active = facts.Cards.SelectMany(card => card.Live.Where(e => e.AgentId != null)
                .Select(e => (card.Task.TaskId, card.Plan, Execution: e)))
            .OrderByDescending(x => x.Execution.StartedAtUtc).ThenBy(x => x.TaskId, StringComparer.Ordinal)
            .ToLookup(x => x.Execution.AgentId!);
        var sources = scope.ActorId == null ? [] : installations?.List(ws, scope.ActorId) ?? [];
        List<FleetAgentStatus> agents = [];
        foreach (var agent in directory.Where(a => a.ReclaimedAtUtc == null && a.Lifecycle is null or "Resident" or "TaskBound"))
        {
            var id = agent.AgentInstanceId;
            var current = active[id].FirstOrDefault();
            var live = current.Execution;
            var lease = agent.Lifecycle == "TaskBound" && (live?.Worktree == null || live.Branch == null)
                ? (await trees.ReadLeasesAsync(ws, id, ct)).OrderByDescending(l => l.RunId == live?.RunId)
                    .ThenByDescending(l => l.AcquiredAtUtc).FirstOrDefault() : null;
            var scopes = (TaskWritePlans.Read(current.Plan)?.WriteScopes ?? [])
                .Concat(agent.Crew?.WriteScopes ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var driver = agent.Crew?.Driver ?? (agent.CliBinding is { } binding
                ? sources.FirstOrDefault(i => binding.ActorId == scope.ActorId && i.InstallationId == binding.InstallationId)?.Driver ?? "unknown"
                : sources.FirstOrDefault(i => i.AgentId == id)?.Driver ?? "builtin");
            agents.Add(new(id, agent.DisplayName ?? id, agent.Lifecycle ?? "Resident",
                facts.Busy.Contains(id) || live != null ? "busy" : "idle", agent.BoundTaskId, current.TaskId,
                live?.Worktree ?? lease?.WorkingDirectoryPath, live?.Branch ?? lease?.GitBranchName, scopes,
                agent.Crew?.RoleTag, driver, driver == "builtin" ? agent.PreferredModelId : agent.CliModelId,
                financial ? Quota(agent, driver) : null, facts.Spend?.ByAgent.GetValueOrDefault(id, EmptySpend))
                { Online = agent.IsEnabled && !agent.IsFrozen });
        }

        FleetTelemetrySnapshot? telemetry = null;
        if (facts.Spend is { } spend)
        {
            var busy = agents.Count(a => a.Status == "busy");
            var crew = agents.Count(a => a.Lifecycle == "TaskBound");
            var threshold = dispatch.Value.MaxPendingVerificationAndBlockedWip;
            telemetry = new(facts.Running, facts.Queued, worker.MaxConcurrency, "host_worker",
                facts.Wip, threshold, threshold > 0 && facts.Wip >= threshold,
                new(agents.Count, agents.Count - crew, crew, busy, agents.Count - busy), spend.Workspace, spend.Focus);
        }
        return new(agents, telemetry, now);
    }

    private sealed record Facts(HashSet<string> Busy, int Running, int Queued, List<TaskResourceReader.Card> Cards,
        int Wip, Spending? Spend);

    private async Task<Facts> ReadFactsAsync(string ws, DateTimeOffset now, bool financial, string? focus, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.OpenConnectionAsync(ct);
        await using var tx = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await db.Database.UseTransactionAsync(tx, ct);
        var commands = await db.ChatExecutionCommands.Where(c => c.WorkspaceId == ws &&
            (c.Status == "pending" || c.Status == "running" || c.Status == "leased" || c.Status == "cancel_requested"))
            .Select(c => new { c.AgentInstanceId, c.Status }).ToListAsync(ct);
        var busy = commands.Select(c => c.AgentInstanceId).ToHashSet(StringComparer.Ordinal);
        var ms = now.ToUnixTimeMilliseconds();
        busy.UnionWith(await (from run in db.ExecutionRuns
            join cmd in db.ChatExecutionCommands on run.CommandId equals cmd.CommandId
            where cmd.WorkspaceId == ws && run.CompletedAt == null && run.LeaseUntil > ms
            select cmd.AgentInstanceId).ToListAsync(ct));
        var reservations = await db.AgentExecutionReservations.Where(r => r.WorkspaceId == ws && r.Status == "active")
            .Select(r => new { r.AgentId, r.LeaseUntilUtc }).ToListAsync(ct);
        busy.UnionWith(reservations.Where(r => r.LeaseUntilUtc > now).Select(r => r.AgentId));
        var views = new TaskExecutionViewReader(factory, null, TimeSpan.Zero, null);
        var cards = await TaskResourceReader.ReadCardsAsync(db, ws, views, ct);
        return new(busy, commands.Count(c => c.Status == "running"), commands.Count(c => c.Status is "pending" or "leased"),
            cards ?? [], financial ? await TaskDispatchAdmission.CountWipAsync(db, ws, ct) : 0,
            financial ? await ReadSpendAsync(db, ws, now, focus, ct) : null);
    }

    private FleetQuotaHealth Quota(AgentInstanceManifest agent, string driver)
    {
        if (CliQuotaService.IsAgyTool(driver) && quotas?.TryGetCachedQuota("agy") is { IsAvailable: true } cached)
        {
            var limits = cached.Groups.SelectMany(g => g.Limits).ToArray();
            var disabled = limits.Any(l => l.IsDisabled);
            var min = disabled ? null : limits.Min(l => l.RemainingPercent);
            var state = disabled ? "disabled" : min switch
            {
                null => "unknown", < 10 => "exhausted", < 30 => "warning", _ => "healthy"
            };
            return new(state, cached.Tool, min, null, null, cached.QueriedAtUtc);
        }
        if (driver == "builtin" && CliQuotaMapping.ToProviderBalanceSummary(
                providers?.TryGetCachedBalance(agent.PreferredProviderId)) is { Balance: { } amount } balance)
            return new(amount <= 0 ? "exhausted" : "healthy", balance.Source, null,
                amount.ToString(CultureInfo.InvariantCulture), balance.Currency, balance.QueriedAtUtc);
        return new("unknown", null, null, null, null, null);
    }

    private sealed record SpendRow(string? AgentId, bool Focused, decimal Amount, long Tokens, long Requests, long Unknown);
    private sealed record Spending(Dictionary<string, FleetSpendSummary> ByAgent, FleetSpendSummary Workspace,
        FleetSpendSummary? Focus);
    private static readonly FleetSpendSummary EmptySpend = new(0, "CNY", 0, 0, true, 0);

    private static async Task<Spending> ReadSpendAsync(PlatformDbContext db, string ws, DateTimeOffset now,
        string? task, CancellationToken ct)
    {
        // Group before joining. Neither repeated commands nor multiple delivery bindings multiply a bill.
        // Include orphan sessions in the workspace total, without guessing their owner.
        // TokenUsageRecorder writes UTC. Date-only bounds include midnight at every fractional precision
        // and keep IX_TokenUsageEvents_OccurredAtUtc usable.
        var day = now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var tomorrow = now.UtcDateTime.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var rows = await db.Database.SqlQuery<SpendRow>($"""
            WITH usage AS (
                SELECT SessionId, SUM(TotalCost) Amount, SUM(TotalTokens) Tokens, COUNT(*) Requests,
                    SUM(CASE WHEN TotalCost = 0 AND TotalTokens > 0 THEN 1 ELSE 0 END) Unknown
                FROM TokenUsageEvents
                WHERE WorkspaceId={ws} AND OccurredAtUtc >= {day} AND OccurredAtUtc < {tomorrow}
                GROUP BY SessionId
            )
            SELECT COALESCE(NULLIF(c.agent_id,''),
                (SELECT CASE WHEN MIN(q.agent_instance_id)=MAX(q.agent_instance_id) THEN MIN(q.agent_instance_id) END
                 FROM chat_execution_commands q WHERE q.workspace_id={ws} AND q.session_id=u.SessionId)) AgentId,
                EXISTS(SELECT 1 FROM task_execution_bindings b JOIN workspace_tasks t ON t.task_id=b.task_id
                    WHERE t.workspace_id={ws} AND b.task_id={task} AND b.session_id=u.SessionId) Focused,
                u.Amount, u.Tokens, u.Requests, u.Unknown
            FROM usage u LEFT JOIN conversation_catalog c ON c.workspace_id={ws} AND c.conversation_id=u.SessionId
            """).ToListAsync(ct);

        static FleetSpendSummary Total(IEnumerable<SpendRow> group)
        {
            var unknown = group.Sum(x => x.Unknown);
            return new(group.Sum(x => x.Amount), "CNY", group.Sum(x => x.Tokens),
                group.Sum(x => x.Requests), unknown == 0, unknown);
        }

        return new(rows.Where(x => x.AgentId != null).GroupBy(x => x.AgentId!)
            .ToDictionary(g => g.Key, g => Total(g), StringComparer.Ordinal),
            Total(rows), task == null ? null : Total(rows.Where(x => x.Focused)));
    }
}
