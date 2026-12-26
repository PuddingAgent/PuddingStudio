using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PuddingChatScope;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingEventing;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Eventing;

/// <summary>Replay unacknowledged child facts on startup. Otherwise wait only for a commit, deadline or retry.</summary>
public sealed class TaskOwnerWakeupWorker(IDbContextFactory<PlatformDbContext> factory, IServiceScopeFactory scopes,
    OutboxCommitSignal signal, EventDispatchOptions options, TimeProvider clock, ILogger<TaskOwnerWakeupWorker> logger)
    : BackgroundService
{
    private sealed record Owner(string Id, string Workspace, string Agent, string TaskId, string Assignment,
        long Sequence, int WindowMs, long Head, bool Finished);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await BindExistingAsync(stoppingToken);
                var next = await ProcessOnceAsync(stoppingToken);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                if (next.HasValue)
                {
                    var delay = next.Value - Now;
                    if (delay <= 0) continue;
                    wait.CancelAfter((int)Math.Min(int.MaxValue, delay));
                }
                try { await signal.WaitForOwnersAsync(wait.Token); }
                catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Task wakeup recovery deferred");
                await Task.Delay(TimeSpan.FromSeconds(5), clock, stoppingToken);
            }
        }
    }

    private long Now => clock.GetUtcNow().ToUnixTimeMilliseconds();

    private async Task BindExistingAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var owners = await db.WorkspaceTasks.AsNoTracking()
            .Where(t => t.ActiveAssignmentId != null && t.PreferredAgentId != null &&
                db.WorkspaceTasks.Any(child => child.WorkspaceId == t.WorkspaceId && child.ParentTaskId == t.TaskId))
            .Select(t => new { t.WorkspaceId, t.TaskId, t.PreferredAgentId }).ToListAsync(ct);
        foreach (var owner in owners)
            await AgentSubscriptionStore.BindOwnerAsync(db, owner.WorkspaceId, owner.TaskId, owner.PreferredAgentId!, ct);
    }

    internal async Task<long?> ProcessOnceAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // Snapshot child state and stream head together. A concurrent final completion must not
        // make an earlier partial window eligible and then wake the same owner again.
        var pending = await db.Database.SqlQuery<Owner>($"""
            SELECT s.id Id,s.workspace Workspace,s.agent Agent,s.bound_task_id TaskId,
                t.active_assignment_id Assignment,s.cursor_sequence Sequence,s.coalesce_window_ms WindowMs,
                (SELECT MAX(sequence) FROM event_outbox WHERE stream_id=s.workspace) Head,
                NOT EXISTS (SELECT 1 FROM workspace_tasks child WHERE child.workspace_id=s.workspace
                    AND child.parent_task_id=s.bound_task_id AND child.status NOT IN
                      ({(int)WorkspaceTaskStatus.Completed},{(int)WorkspaceTaskStatus.Closed})) Finished
            FROM agent_event_subscriptions s
            JOIN workspace_tasks t ON t.workspace_id=s.workspace AND t.task_id=s.bound_task_id AND t.preferred_agent_id=s.agent
            JOIN task_assignment_attempts a ON a.attempt_id=t.active_assignment_id AND a.workspace_id=s.workspace
                AND a.task_id=s.bound_task_id AND a.agent_id=s.agent AND a.released_at_utc IS NULL
            WHERE s.bound_task_id IS NOT NULL AND t.status IN ({(int)WorkspaceTaskStatus.Assigned},
                {(int)WorkspaceTaskStatus.InProgress},{(int)WorkspaceTaskStatus.Blocked},{(int)WorkspaceTaskStatus.NeedsReview})
            AND EXISTS (SELECT 1 FROM workspace_tasks child JOIN event_outbox e
                ON e.stream_id=s.workspace AND e.workspace_id=s.workspace AND e.business_ref=child.task_id
                WHERE child.workspace_id=s.workspace AND child.parent_task_id=s.bound_task_id
                  AND e.sequence>s.cursor_sequence AND e.payload_json IS NOT NULL)
            """).ToListAsync(ct);
        long? next = null;
        foreach (var owner in pending)
        {
            long? due;
            try { due = await ProcessOwnerAsync(db, owner, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Retaining task wake cursor for {TaskId}", owner.TaskId);
                due = Now + 5000;
            }
            if (due.HasValue && (!next.HasValue || due.Value < next.Value)) next = due;
        }
        return next;
    }

    private async Task<long?> ProcessOwnerAsync(PlatformDbContext db, Owner owner, CancellationToken ct)
    {
        var workspace = owner.Workspace;
        var task = owner.TaskId;
        var facts = await db.Database.SqlQuery<TaskWakeFact>($"""
            SELECT e.sequence Sequence,e.occurred_at_ms OccurredAtMs,e.business_ref TaskId,e.kind Kind,
                CASE WHEN e.kind='task.blocked' AND json_valid(e.payload_json)
                     THEN json_extract(e.payload_json,'$.attributes.reasonCode') END Reason,
                e.producer ActorId,e.trigger_depth Depth
            FROM workspace_tasks child JOIN event_outbox e ON e.business_ref=child.task_id
            WHERE child.workspace_id={workspace} AND child.parent_task_id={task}
              AND e.workspace_id={workspace} AND e.stream_id={workspace}
              AND e.sequence>{owner.Sequence} AND e.sequence<={owner.Head} AND e.payload_json IS NOT NULL
            ORDER BY e.sequence
            """).ToListAsync(ct);
        if (facts.Count == 0) return null;
        var plan = TaskWakeWindow.Plan(facts, owner.Agent, owner.Sequence, Now, owner.WindowMs,
            options.MaxTriggerDepth, owner.Finished);
        if (plan.DueAtMs != null) return plan.DueAtMs;

        var checkpoint = new TaskWakeCheckpoint(owner.Id, task, owner.Assignment, owner.Sequence, plan.Cursor);
        if (plan.Items.Length == 0)
            await AgentSubscriptionStore.AdvanceAsync(db, workspace, owner.Agent, checkpoint, ct);
        else if (!await AcceptAsync(owner, checkpoint, plan.Items, ct))
            return null; // Inaccessible scopes wait for another commit, never spin on a backlog.
        return plan.Cursor < facts[^1].Sequence ? Now : null;
    }

    private async Task<bool> AcceptAsync(Owner owner, TaskWakeCheckpoint checkpoint, TaskWakeFact[] items,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var crew = services.GetRequiredService<ITaskCrewAgentService>();
        var manifest = await crew.ReadCallerAsync(owner.Workspace, owner.Agent, ct);
        if (manifest is not { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null }) return false;
        string user, session;
        var bound = owner.TaskId;
        if (manifest is { Lifecycle: "TaskBound", Crew: { RoleTag: "owner", OwnerId: { } account } } &&
            manifest.BoundTaskId == bound)
        {
            user = account;
            var key = new ScopedSessionKey(owner.Workspace, user, SessionScope.TaskBound, owner.Agent, bound);
            session = key.TaskSessionId();
            if (!await services.GetRequiredService<IScopedChatSessionService>().CanAccessAsync(key, session, ChatOperation.Submit, ct))
                return false;
        }
        else if (manifest is { Lifecycle: null or "Resident", BoundTaskId: null })
        {
            var main = await services.GetRequiredService<AgentChat.AgentMainSessionResolver>()
                .ResolveWorkspaceMainAsync(owner.Workspace, owner.Agent, ct);
            if (main?.OwnerUserId is not { Length: > 0 } ownerUser ||
                manifest.CliBinding != null && manifest.CliBinding.ActorId != ownerUser) return false;
            user = ownerUser;
            session = main.SessionId;
        }
        else return false;

        var digest = JsonSerializer.Serialize(new
        {
            type = "task.owner_digest", taskId = bound, allFinished = owner.Finished, eventCount = items.Length,
            events = items.Take(64).Select(i => new { i.TaskId, i.Sequence, i.Kind, i.Reason })
        }, JsonSerializerOptions.Web);
        var operation = $"task-wake-{owner.Id}-{checkpoint.Through}";
        await services.GetRequiredService<IConversationAcceptanceStore>().AcceptBatchAsync(new()
        {
            ClientRequestId = operation, ClientMessageId = operation + "-input", TaskWake = checkpoint,
            Recipients = new() { Type = "agent", AgentIds = [owner.Agent] },
            Metadata = new Dictionary<string, string> { ["source"] = "task.owner_digest", ["task_id"] = bound },
            Content = [new() { Type = "text", Text = "子卡简报，请核对需要澄清或升级的事项，全部完工后汇总。\n" + digest }]
        }, owner.Workspace, session, user, ct);
        return true;
    }
}
