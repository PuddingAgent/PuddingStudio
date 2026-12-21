using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

public sealed record AgentTaskActivity(string AgentId, string ActiveTaskId, string ActiveTaskTitle,
    string? Worktree, string? Branch, DateTimeOffset StartedAtUtc);

internal sealed class TaskResourceReader(IDbContextFactory<PlatformDbContext> factory, TaskExecutionViewReader views,
    IWorkspaceAgentCatalog? agents)
{
    internal sealed record Card(WorkspaceTask Task, string? Plan, TaskExecutionInfo[] Live);

    // Keep task, assignment generation and live leases in the same snapshot. Do not consult the
    // directory until the read transaction has closed. Released attempts and LastExecution never count.
    private async Task<List<Card>?> SnapshotAsync(string workspace, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.OpenConnectionAsync(ct);
        await using var tx = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await db.Database.UseTransactionAsync(tx, ct);
        return await ReadCardsAsync(db, workspace, views, ct);
    }

    // Unfiltered live facts, shared by resident-only resource views and scoped fleet reads.
    internal static async Task<List<Card>?> ReadCardsAsync(PlatformDbContext db, string workspace,
        TaskExecutionViewReader views, CancellationToken ct)
    {
        var rows = await db.WorkspaceTasks.AsNoTracking()
            .Where(t => t.WorkspaceId == workspace && t.Status != WorkspaceTaskStatus.Completed &&
                t.Status != WorkspaceTaskStatus.Cancelled && t.Status != WorkspaceTaskStatus.Closed &&
                t.Status != WorkspaceTaskStatus.Archived && t.Status != WorkspaceTaskStatus.Failed)
            .Select(t => new
            {
                Task = new WorkspaceTask { WorkspaceId = t.WorkspaceId, TaskId = t.TaskId, Title = t.Title,
                    Status = t.Status, ActiveAssignmentId = t.ActiveAssignmentId },
                t.WritePlanJson
            }).ToListAsync(ct);
        var facts = await views.ReadAsync(db, rows.Select(x => x.Task).ToArray(), ct);
        if (facts.Values.Any(v => !v.IsComplete)) return null;
        return rows.Select(x => new Card(x.Task, x.WritePlanJson, facts[x.Task.TaskId].ActiveExecutions.ToArray())).ToList();
    }

    private async Task<List<Card>?> VisibleAsync(string workspace, CancellationToken ct)
    {
        var cards = await SnapshotAsync(workspace, ct);
        if (cards == null) return null;
        var allowed = await ResidentsAsync(workspace, cards.SelectMany(c => c.Live), ct);
        return cards.Select(c => c with { Live = c.Live.Where(e => e.AgentId != null && allowed.Contains(e.AgentId)).ToArray() }).ToList();
    }

    internal async Task<HashSet<string>> ResidentsAsync(string workspace, IEnumerable<TaskExecutionInfo> executions,
        CancellationToken ct)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        if (agents == null) return allowed;
        foreach (var id in executions.Select(e => e.AgentId).OfType<string>().Distinct())
        {
            var entry = await agents.FindChatAgentAsync(workspace, id, ct);
            if (entry?.Identity is { IsResident: true, Enabled: true, Frozen: false } identity && identity.AgentId == id)
                allowed.Add(id);
        }
        return allowed;
    }

    internal async Task<AgentTaskActivity[]?> ActivitiesAsync(string workspace, CancellationToken ct)
    {
        var cards = await VisibleAsync(workspace, ct);
        return cards?.SelectMany(c => c.Live.Select(e => new AgentTaskActivity(e.AgentId!, c.Task.TaskId,
                c.Task.Title, e.Worktree, e.Branch, e.StartedAtUtc)))
            .OrderByDescending(a => a.StartedAtUtc).ThenBy(a => a.ActiveTaskId, StringComparer.Ordinal)
            .DistinctBy(a => a.AgentId).ToArray();
    }

    internal async Task<TaskResourceConflict[]?> ConflictsAsync(string workspace, string taskId,
        TaskGateOptions gates, CancellationToken ct)
    {
        var cards = await VisibleAsync(workspace, ct);
        if (cards == null) return null;
        var target = cards.SingleOrDefault(c => c.Task.TaskId == taskId);
        if (target == null) return [];

        // WF-1 uses the gate's allow-list and checkout. Explicit intent can narrow the paths
        // for this advisory query only. It cannot modify the gate or the delivery revision.
        var policies = gates.Cards.Where(g => g.WorkspaceId == workspace).ToLookup(g => g.TaskId);
        TaskWritePlan[] Plans(Card card)
        {
            var intent = TaskWritePlans.Read(card.Plan);
            var policy = policies[card.Task.TaskId].FirstOrDefault();
            var scopes = intent?.WriteScopes is { Length: > 0 } paths ? paths :
                policy?.Checks.SelectMany(c => c.Paths).Select(p => p.TrimEnd('/')).Distinct().ToArray();
            var plan = new TaskWritePlan(intent?.RepositoryId, scopes, intent?.Worktree ?? policy?.Worktree, intent?.Branch);
            return card.Live.Length == 0 ? [plan] : card.Live.Select(e => plan with
                { Worktree = e.Worktree ?? plan.Worktree, Branch = e.Branch ?? plan.Branch }).ToArray();
        }

        var mine = Plans(target);
        var result = new List<TaskResourceConflict>();
        foreach (var peer in cards)
        {
            if (peer.Task.TaskId == taskId || (peer.Live.Length == 0 &&
                peer.Task.Status is WorkspaceTaskStatus.Blocked or WorkspaceTaskStatus.NeedsReview)) continue;
            foreach (var other in Plans(peer))
            foreach (var plan in mine)
                if (TaskWritePlans.Compare(plan, other, peer.Task.TaskId, peer.Task.Title) is { } hit)
                    result.Add(hit);
        }
        return result.OrderBy(c => c.TaskId, StringComparer.Ordinal).ToArray();
    }
}
