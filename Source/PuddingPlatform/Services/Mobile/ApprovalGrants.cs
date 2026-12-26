using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Mobile;

public sealed record ApprovalHotspot(string HotspotId, string WorkspaceId, string ToolName, string Scope,
    int ManualApproveCount, DateTimeOffset LastOccurredAtUtc, string Status = "active")
{
    public int Count => ManualApproveCount;
}

public sealed record ApprovalLease(string LeaseId, string WorkspaceId, string UserId, string AgentId, string? TaskId,
    string ToolName, string ScopePattern, string LeaseScope, DateTimeOffset? ExpiresAtUtc, string CreatedFromApprovalId, DateTimeOffset CreatedAtUtc);

/// <summary>The decision projection shares the event store's SQLite writer and commit boundary.</summary>
public sealed class ApprovalGrants(PlatformDbContext db, IToolApprovalAllowlistStore rules, IToolApprovalAuditStore audit)
{
    internal static async Task ProjectAsync(PlatformDbContext db, string session, NewConversationEvent evt, CancellationToken ct)
    {
        var p = evt.Payload;
        var id = p.GetProperty("approvalId").GetString();
        var user = p.GetProperty("decidedBy").GetString();
        var key = DeviceProof.Hash(JsonSerializer.Serialize(new[] { user, session, id, p.GetProperty("idempotencyKey").GetString() }));
        var decision = p.GetProperty("decision").GetString();
        var client = p.GetProperty("resolvedByClient").GetString();
        var tool = p.GetProperty("toolName").GetString();
        var scope = p.GetProperty("scope").GetString();
        var now = p.GetProperty("decidedAt").GetDateTimeOffset();
        var ws = evt.WorkspaceId;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO tool_approval_idempotency(idempotency_key,session_id,approval_id,user_id,workspace_id,
                tool_name,scope,decision,resolved_by_client,resolved_at_utc)
            VALUES({key},{session},{id},{user},{ws},{tool},{scope},{decision},{client},{now})
            """, ct);
        if (decision == "deny") return;
        if (p.GetProperty("leaseScope").GetString() is { } lease)
        {
            var task = lease == "current_task" ? p.GetProperty("taskId").GetString() : null;
            DateTimeOffset? expiry = task == null ? now.AddMinutes(p.GetProperty("leaseMinutes").GetInt32()) : null;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO tool_approval_leases(lease_id,workspace_id,user_id,agent_id,tool_name,scope_pattern,lease_scope,
                    task_id,expires_at_utc,created_from_approval_id,created_at_utc)
                VALUES({Guid.NewGuid().ToString("N")},{ws},{user},{evt.AgentId},{tool},{scope},{lease},{task},{expiry},{id},{now})
                """, ct);
        }
        var count = await db.Database.SqlQuery<int>($"""
            SELECT count(*) AS Value FROM tool_approval_idempotency
            WHERE workspace_id={ws} AND user_id={user} AND tool_name={tool} AND scope={scope}
            AND decision<>'deny' AND resolved_at_utc>={now.AddHours(-24)}
            """).SingleAsync(ct);
        var suggested = p.GetProperty("suggestAutoRule").GetBoolean();
        if (count < 3 && !suggested) return;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO tool_approval_hotspots(hotspot_id,workspace_id,user_id,tool_name,scope,manual_approve_count,
                status,last_occurred_at_utc,created_at_utc)
            VALUES({Guid.NewGuid().ToString("N")},{ws},{user},{tool},{scope},{count},'active',{now},{now})
            ON CONFLICT(workspace_id,user_id,tool_name,scope) DO UPDATE SET
                manual_approve_count=excluded.manual_approve_count,last_occurred_at_utc=excluded.last_occurred_at_utc,status='active'
            WHERE status='active' OR (status='dismissed' AND ({suggested} OR last_occurred_at_utc<{now.AddDays(-1)}))
            """, ct);
    }

    public Task<List<ApprovalHotspot>> HotspotsAsync(string user, CancellationToken ct) =>
        db.Database.SqlQuery<ApprovalHotspot>($"""
            SELECT hotspot_id HotspotId,workspace_id WorkspaceId,tool_name ToolName,scope Scope,
                manual_approve_count ManualApproveCount,last_occurred_at_utc LastOccurredAtUtc,status Status
            FROM tool_approval_hotspots WHERE user_id={user} AND status='active'
                AND last_occurred_at_utc>={DateTimeOffset.UtcNow.AddDays(-1)} ORDER BY last_occurred_at_utc DESC
            """).ToListAsync(ct);

    public async Task<List<ApprovalLease>> LeasesAsync(string user, CancellationToken ct)
    {
        var leases = await db.Database.SqlQuery<ApprovalLease>($"""
            SELECT lease_id LeaseId, workspace_id WorkspaceId,user_id UserId,agent_id AgentId,task_id TaskId,
                tool_name ToolName,scope_pattern ScopePattern,lease_scope LeaseScope,expires_at_utc ExpiresAtUtc,
                created_from_approval_id CreatedFromApprovalId,created_at_utc CreatedAtUtc
            FROM tool_approval_leases WHERE user_id={user} AND revoked_at_utc IS NULL
                AND (expires_at_utc>{DateTimeOffset.UtcNow} OR lease_scope='current_task')
            """).ToListAsync(ct);
        foreach (var lease in leases.Where(l => l.TaskId != null).ToArray())
            if (!await LiveAsync(lease.WorkspaceId, lease.TaskId!, lease.CreatedAtUtc, ct)) leases.Remove(lease);
        return leases;
    }

    private async Task<bool> LiveAsync(string ws, string task, DateTimeOffset started, CancellationToken ct) =>
        await db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == ws && t.TaskId == task &&
            t.Status != WorkspaceTaskStatus.Completed && t.Status != WorkspaceTaskStatus.Cancelled &&
            t.Status != WorkspaceTaskStatus.Closed && t.Status != WorkspaceTaskStatus.Archived &&
            t.Status != WorkspaceTaskStatus.Failed, ct) &&
        !(await db.TaskEvents.Where(e => e.WorkspaceId == ws && e.TaskId == task &&
            (e.EventType == TaskEventType.TaskCompleted || e.EventType == TaskEventType.TaskCancelled ||
             e.EventType == TaskEventType.TaskClosed || e.EventType == TaskEventType.TaskArchived ||
             e.EventType == TaskEventType.TaskFailed))
            .Select(e => e.CreatedAtUtc).ToListAsync(ct)).Any(t => t >= started);

    private sealed record LeaseMatch(string LeaseId, string? TaskId, DateTimeOffset Created);

    public async Task<string?> MatchAsync(string user, string ws, string agent, string? task,
        string tool, string scope, CancellationToken ct)
    {
        var grant = await db.Database.SqlQuery<LeaseMatch>($"""
            SELECT lease_id LeaseId, task_id TaskId, created_at_utc Created FROM tool_approval_leases WHERE workspace_id={ws} AND user_id={user}
              AND agent_id={agent} AND tool_name={tool} AND scope_pattern={scope} AND revoked_at_utc IS NULL
              AND ((lease_scope='agent_workspace_tool' AND expires_at_utc>{DateTimeOffset.UtcNow})
                OR (lease_scope='current_task' AND task_id={task})) ORDER BY expires_at_utc DESC LIMIT 1
            """).SingleOrDefaultAsync(ct);
        var matches = (await rules.ListAsync(ct)).Where(r => r.WorkspaceId == ws && r.ToolId == tool &&
            r.Command == scope && r.Status == ToolApprovalAllowlistRuleStatus.Enabled).ToList();
        if (matches.Any(r => r.Effect != ToolApprovalRuleEffect.Allow)) return null;
        if (grant != null && (grant.TaskId == null || await LiveAsync(ws, grant.TaskId, grant.Created, ct)))
            return grant.LeaseId;
        return matches.FirstOrDefault(r => r.RuleId.StartsWith("mobile-", StringComparison.Ordinal))?.RuleId;
    }

    public async Task<string?> PromoteAsync(string user, ApprovalHotspot hotspot, CancellationToken ct)
    {
        var ruleId = "mobile-" + hotspot.HotspotId;
        var now = DateTimeOffset.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE tool_approval_hotspots SET status='promoted',promoted_rule_id={ruleId}
            WHERE user_id={user} AND hotspot_id={hotspot.HotspotId} AND status='active' AND scope={hotspot.Scope}
            """, ct) != 1) return null;
        await rules.SaveAsync(new ToolApprovalAllowlistRule
        {
            RuleId = ruleId, WorkspaceId = hotspot.WorkspaceId, ToolId = hotspot.ToolName,
            Command = hotspot.Scope, ApprovedByUserId = user, CreatedAtUtc = now, Reason = "人工审批热点晋升"
        }, ct);
        await audit.SaveAsync(new ToolApprovalAuditEvent
        {
            EventId = Guid.NewGuid().ToString("N"), EventType = ToolApprovalAuditEventType.AllowlistRuleCreated,
            WorkspaceId = hotspot.WorkspaceId, UserId = user, ToolId = hotspot.ToolName, Command = hotspot.Scope,
            AllowlistRuleId = ruleId, CreatedAtUtc = now
        }, ct);
        await tx.CommitAsync(ct);
        return ruleId;
    }
}
