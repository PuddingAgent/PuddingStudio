using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Eventing;

public sealed class AgentSubscriptionStore(IDbContextFactory<PlatformDbContext> factory) : IAgentSubscriptionStore
{
    // Called inside the launch assignment transaction. Existing owners get a one-time cold watermark on upgrade.
    internal static Task BindOwnerAsync(PlatformDbContext db, string workspace, string task, string agent,
        CancellationToken ct) => db.Database.ExecuteSqlAsync($"""
            INSERT INTO agent_event_subscriptions(id,workspace,agent,pattern,created,bound_task_id,cursor_sequence)
            SELECT {Guid.NewGuid().ToString("N")},{workspace},{agent},'task.*,gate.*',{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()},
                {task},COALESCE(MAX(sequence),0) FROM event_outbox WHERE stream_id={workspace}
            ON CONFLICT(workspace,bound_task_id,agent) WHERE bound_task_id IS NOT NULL DO NOTHING
            """, ct);

    internal static async Task AdvanceAsync(PlatformDbContext db, string workspace, string agent,
        TaskWakeCheckpoint checkpoint, CancellationToken ct)
    {
        var task = checkpoint.TaskId;
        var changed = await db.Database.ExecuteSqlAsync($"""
            UPDATE agent_event_subscriptions SET cursor_sequence={checkpoint.Through}
            WHERE id={checkpoint.SubscriptionId} AND workspace={workspace} AND agent={agent} AND bound_task_id={task}
                AND cursor_sequence={checkpoint.After} AND cursor_sequence<{checkpoint.Through}
                AND EXISTS (SELECT 1 FROM workspace_tasks t JOIN task_assignment_attempts a ON a.attempt_id=t.active_assignment_id
                    WHERE t.workspace_id={workspace} AND t.task_id={task} AND t.preferred_agent_id={agent}
                      AND a.workspace_id=t.workspace_id AND a.task_id=t.task_id AND a.agent_id={agent}
                      AND a.attempt_id={checkpoint.AssignmentId} AND a.released_at_utc IS NULL
                      AND t.status IN ({(int)WorkspaceTaskStatus.Assigned},{(int)WorkspaceTaskStatus.InProgress},
                          {(int)WorkspaceTaskStatus.Blocked},{(int)WorkspaceTaskStatus.NeedsReview}))
            """, ct);
        if (changed != 1) throw new InvalidOperationException("Task owner or wake cursor changed.");
    }

    public async Task AddAsync(EventSubscription sub, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO agent_event_subscriptions(id,workspace,agent,pattern,filter,created,
                bound_task_id,cursor_sequence,coalesce_window_ms)
            VALUES({sub.SubscriptionId},{sub.WorkspaceId},{sub.AgentId},{sub.EventTypePattern},{sub.FilterExpression},{sub.CreatedAt},
                {sub.BoundTaskId},{sub.CursorSequence},{sub.CoalesceWindowMs})
            """, ct);
    }

    public async Task RemoveAsync(string id, string? workspace, string? agent, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM agent_event_subscriptions WHERE id={id} AND bound_task_id IS NULL
              AND (({workspace} IS NULL AND {agent} IS NULL) OR (workspace={workspace} AND agent={agent}))
            """, ct);
    }

    public async Task<IReadOnlyList<EventSubscription>> ReadAsync(string workspace, string? agent, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Database.SqlQuery<EventSubscription>($"""
            SELECT id SubscriptionId,workspace WorkspaceId,agent AgentId,pattern EventTypePattern,
                filter FilterExpression,created CreatedAt,'active' Status,bound_task_id BoundTaskId,
                cursor_sequence CursorSequence,coalesce_window_ms CoalesceWindowMs FROM agent_event_subscriptions
            WHERE workspace={workspace} AND ({agent} IS NULL OR agent={agent}) ORDER BY created,id
            """).ToListAsync(ct);
    }
}
