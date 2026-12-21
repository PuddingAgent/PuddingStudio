using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Eventing;

public sealed class AgentSubscriptionStore(IDbContextFactory<PlatformDbContext> factory) : IAgentSubscriptionStore
{
    public async Task AddAsync(EventSubscription sub, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO agent_event_subscriptions(id,workspace,agent,pattern,filter,created)
            VALUES({sub.SubscriptionId},{sub.WorkspaceId},{sub.AgentId},{sub.EventTypePattern},{sub.FilterExpression},{sub.CreatedAt})
            """, ct);
    }

    public async Task RemoveAsync(string id, string? workspace, string? agent, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM agent_event_subscriptions WHERE id={id}
              AND (({workspace} IS NULL AND {agent} IS NULL) OR (workspace={workspace} AND agent={agent}))
            """, ct);
    }

    public async Task<IReadOnlyList<EventSubscription>> ReadAsync(string workspace, string? agent, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Database.SqlQuery<EventSubscription>($"""
            SELECT id SubscriptionId,workspace WorkspaceId,agent AgentId,pattern EventTypePattern,
                filter FilterExpression,created CreatedAt,'active' Status FROM agent_event_subscriptions
            WHERE workspace={workspace} AND ({agent} IS NULL OR agent={agent}) ORDER BY created,id
            """).ToListAsync(ct);
    }
}
