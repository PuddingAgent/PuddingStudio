using System.Text.Json;
using PuddingCode.Models;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;

namespace PuddingAgent.Services;

public static class HeartbeatBrief
{
    public static async Task<string?> TryReadAsync(IServiceProvider services, string workspace, string agent,
        string session, string[] cliIds, int? pendingCount, TimeProvider clock, CancellationToken ct)
    {
        var db = services.GetService<PlatformDbContext>();
        if (db is null) return null;
        var grants = services.GetService<IAgentManagementGrantChecker>();
        var board = grants != null && await grants.HasGrantAsync(workspace, agent,
            IAgentManagementGrantChecker.Tasks, ct);
        return await ReadAsync(db, workspace, agent, session, cliIds, board, pendingCount, clock.GetUtcNow(), ct);
    }

    internal static async Task<string> ReadAsync(PlatformDbContext db, string workspace, string agent,
        string session, string[] cliIds, bool canManageTasks, int? pendingCount, DateTimeOffset now, CancellationToken ct)
    {
        var children = await db.SessionSubAgents.AsNoTracking()
            .Where(s => s.ParentSessionId == session && (s.ParentAgentId == null || s.ParentAgentId == agent)
                && (s.Status == "running" || s.Status == "queued" || s.Status == "spawned"))
            .Select(s => new { s.Status, s.SpawnedAt }).ToListAsync(ct);
        // Use the delivery endpoint index and the CLI bindings from the existing
        // catalog reconciliation. Never fetch conversations, prompts or message bodies.
        var jobs = cliIds.Length == 0 ? [] : await db.Database.SqlQuery<Job>($"""
            SELECT d.status Status, d.created_at Started
            FROM message_deliveries d CROSS JOIN room_messages m ON m.message_id=d.message_id
            WHERE d.workspace_id={workspace} AND d.target_kind='agent'
              AND d.target_id IN (SELECT value FROM json_each({JsonSerializer.Serialize(cliIds)}))
              AND d.status IN ('queued','retrying','delivering') AND d.handling_mode='execute'
              AND m.workspace_id={workspace} AND m.from_kind='agent' AND m.from_id={agent}
              AND m.conversation_id={session} AND json_extract(m.metadata_json,'$.intent')='delegate'
            """).ToListAsync(ct);
        var sub = Activity(children.Select(x => (x.Status == "running",
            DateTimeOffset.TryParse(x.SpawnedAt, out var time) ? time : now)), now);
        var cli = Activity(jobs.Select(x => (x.Status == MessageDeliveryStatuses.Delivering,
            DateTimeOffset.FromUnixTimeMilliseconds(x.Started))), now);
        var cards = canManageTasks ? await CardsAsync(db, workspace, now, ct) : "无看板权限";
        // The duplicate-delivery check reads only 50 items. Count at the endpoint
        // for a nonempty inbox so that dead letters and unrelated sends never inflate it.
        var replies = pendingCount == 0 ? 0 : await db.Database.SqlQuery<int>($"""
            SELECT count(*) AS Value FROM message_deliveries d CROSS JOIN room_messages m ON m.message_id=d.message_id
            WHERE d.workspace_id={workspace} AND d.target_kind='agent' AND d.target_id={agent}
              AND d.status IN ('queued','retrying','delivering') AND d.read_at IS NULL AND d.ack_at IS NULL
              AND m.workspace_id={workspace} AND m.from_kind IN ('agent','external_agent') AND m.from_id<>{agent}
              AND (m.reply_to_message_id IS NOT NULL OR json_extract(m.metadata_json,'$.intent') IN ('agent_reply','report_result'))
            """).SingleAsync(ct);
        return $"子代理 {sub}；CLI 委派 {cli}\n卡片 {cards}\n未读同伴回信 {replies}";
    }

    private static string Activity(IEnumerable<(bool Running, DateTimeOffset Started)> jobs, DateTimeOffset now)
    {
        var running = 0;
        var queued = 0;
        var oldest = now;
        foreach (var (active, start) in jobs)
        {
            if (active) running++; else queued++;
            if (start < oldest) oldest = start;
        }
        return $"运行 {running}、排队 {queued}（最长 {(long)(now - oldest).TotalSeconds} 秒）";
    }

    private sealed record Job(string Status, long Started);
    private sealed record Card(string TaskId, string Label, int Total);

    private static async Task<string> CardsAsync(PlatformDbContext db, string workspace, DateTimeOffset now, CancellationToken ct)
    {
        // Workspace/status index for board state, bounded rowid range for formal
        // delivery posts (posting does not itself change the card's status).
        // Drive the join from the rowid range, not the workspace/comment history index.
        var since = now.AddHours(-1);
        var rows = await db.Database.SqlQuery<Card>($"""
            WITH recent AS (
                SELECT c.task_id, max(c.created_at_utc) at_utc
                FROM task_comments c NOT INDEXED CROSS JOIN task_post_details p ON p.comment_id=c.comment_id
                WHERE c.id > (SELECT coalesce(max(id),0)-128 FROM task_comments)
                  AND c.workspace_id={workspace} AND c.created_at_utc>={since} AND p.deliverable=1
                GROUP BY c.task_id
            ), attention AS (
                SELECT task_id, updated_at_utc at_utc,
                    CASE WHEN status={(int)WorkspaceTaskStatus.Blocked} THEN '阻塞'
                         WHEN status={(int)WorkspaceTaskStatus.Completed} THEN '刚交付'
                         ELSE '待验收' END label
                FROM workspace_tasks WHERE workspace_id={workspace}
                  AND status IN ({(int)WorkspaceTaskStatus.NeedsReview},{(int)WorkspaceTaskStatus.Blocked},
                      {(int)WorkspaceTaskStatus.Ready},{(int)WorkspaceTaskStatus.InProgress},{(int)WorkspaceTaskStatus.Completed})
                  AND CASE status
                      WHEN {(int)WorkspaceTaskStatus.Ready} THEN current_gate_run_id IS NOT NULL
                      WHEN {(int)WorkspaceTaskStatus.InProgress} THEN current_gate_run_id IS NOT NULL
                      WHEN {(int)WorkspaceTaskStatus.Completed} THEN completed_at_utc>={since}
                      ELSE 1 END
            ), cards AS (
                SELECT task_id, at_utc, label FROM attention
                UNION ALL
                SELECT task_id, at_utc, '刚交付' FROM recent WHERE task_id NOT IN (SELECT task_id FROM attention)
            )
            SELECT task_id TaskId, label Label, count(*) OVER() Total FROM cards
            ORDER BY at_utc DESC, task_id LIMIT 5
            """).ToListAsync(ct);
        if (rows.Count == 0) return "0";
        var more = rows[0].Total - rows.Count;
        return string.Join("、", rows.Select(r => $"{r.Label} {r.TaskId}")) + (more > 0 ? $" +{more}" : "");
    }
}
