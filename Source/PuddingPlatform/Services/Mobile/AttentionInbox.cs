using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.Mobile;

public sealed record QuietHours(bool Enabled = false, string Start = "22:30", string End = "08:00");
public sealed record AttentionPreferences(string Level = "muted", int DesktopEscalationSeconds = 60,
    QuietHours? QuietHours = null, bool LockScreenRedact = true, JsonNode? Channels = null,
    double? SoundVolume = null, string? MutedUntilUtc = null)
{
    internal AttentionPreferences Defaults() => this with
    {
        QuietHours = QuietHours ?? new(),
        Channels = Channels ?? JsonSerializer.SerializeToNode(new[] { "mobile_app" }),
        SoundVolume = SoundVolume is null ? 0.45 : Math.Clamp(SoundVolume.Value, 0.0, 1.0),
    };

    internal static async Task<AttentionPreferences> ReadAsync(PlatformDbContext db, string user, CancellationToken ct)
    {
        var json = await db.Database.SqlQuery<string>($"""
            SELECT preferences_json AS Value FROM user_attention_preferences WHERE user_id={user}
            """).SingleOrDefaultAsync(ct);
        var prefs = json == null
            ? new AttentionPreferences(DesktopEscalationSeconds: (await MobilePolicy.ReadAsync(db, ct)).DesktopEscalationSeconds)
            : JsonSerializer.Deserialize<AttentionPreferences>(json, JsonSerializerOptions.Web)!;
        return prefs.Defaults();
    }
}

public sealed record AttentionSnapshot(List<JsonObject> Questions, List<JsonObject> Approvals,
    List<JsonObject> TaskConfirmations, List<JsonObject> BlockedAlerts, List<ApprovalHotspot> ApprovalHotspots);

public sealed class AttentionInbox(PlatformDbContext db, IDbContextFactory<PlatformDbContext> factory,
    ApprovalGrants grants, IOptions<TaskAutoDispatchOptions> dispatch, SqliteTaskPipelineService? pipelines = null,
    IOptionsMonitor<TaskGateOptions>? gates = null)
{
    private sealed record PendingApprovalRow(string Session, string Workspace, string? Agent, string Payload, string Created);
    private sealed record PendingQuestionRow(string Id, string Workspace, string Agent, string Session, string? Task,
        string Title, string? Description, string Questions, string? Images, string Created);

    public async Task<AttentionSnapshot> ReadAsync(string user, string? workspace, bool tasks, CancellationToken ct)
    {
        var spaces = await WorkspaceAccessQuery.FilterAccessibleWorkspaces(db, user, WorkspaceAccessPolicy.Write)
            .Where(w => workspace == null || w.WorkspaceId == workspace).Select(w => w.WorkspaceId).ToListAsync(ct);
        var result = new AttentionSnapshot([], [], [], [], []);
        if (spaces.Count == 0) return result;
        var visible = JsonSerializer.Serialize(spaces);
        var rows = await db.Database.SqlQuery<PendingApprovalRow>($"""
            SELECT e.conversation_id Session,e.workspace_id Workspace,e.agent_id Agent,e.payload Payload,e.occurred_at Created
            FROM conversation_events e
            WHERE e.type='approval.requested' AND e.workspace_id IN (SELECT value FROM json_each({visible}))
              AND json_extract(e.payload,'$.actorId')={user}
              AND NOT EXISTS (SELECT 1 FROM conversation_events r WHERE r.conversation_id=e.conversation_id
                AND r.type='approval.resolved' AND json_extract(r.payload,'$.approvalId')=json_extract(e.payload,'$.approvalId'))
            ORDER BY e.Id DESC
            """).ToListAsync(ct);
        foreach (var row in rows)
        {
            var item = JsonNode.Parse(row.Payload)!.AsObject();
            if (DateTimeOffset.TryParse(item["expiresAt"]?.ToString(), out var expires) && expires <= DateTimeOffset.UtcNow) continue;
            item["sessionId"] = row.Session;
            item["workspaceId"] = row.Workspace;
            item["agentId"] ??= row.Agent;
            item["summary"] ??= item["description"]?.ToString();
            item["createdAtUtc"] = row.Created;
            result.Approvals.Add(item);
        }

        // S1 is optional. Only surface questions with explicit recipient ownership.
        var columns = await db.Database.SqlQuery<string>($"SELECT name AS Value FROM pragma_table_info('agent_user_questions')")
            .ToListAsync(ct);
        if (new[] { "user_id", "question_id", "agent_id", "session_id", "task_id", "workspace_id", "title", "description",
            "images_json", "questions_json", "created_at_utc", "status" }.All(columns.Contains))
        {
            var questions = await db.Database.SqlQuery<PendingQuestionRow>($"""
                SELECT question_id Id,workspace_id Workspace,agent_id Agent,session_id Session,task_id Task,
                    title Title,description Description,questions_json Questions,images_json Images,created_at_utc Created
                FROM agent_user_questions WHERE user_id={user} AND status='pending'
                    AND workspace_id IN (SELECT value FROM json_each({visible}))
                """).ToListAsync(ct);
            foreach (var q in questions)
                result.Questions.Add(new JsonObject
                {
                    ["questionId"] = q.Id, ["workspaceId"] = q.Workspace, ["agentId"] = q.Agent, ["taskId"] = q.Task,
                    ["sessionId"] = q.Session, ["title"] = q.Title, ["description"] = q.Description,
                    ["questions"] = JsonNode.Parse(q.Questions), ["images"] = JsonNode.Parse(q.Images ?? "[]"), ["createdAtUtc"] = q.Created
                });
        }
        result.ApprovalHotspots.AddRange((await grants.HotspotsAsync(user, ct)).Where(h => spaces.Contains(h.WorkspaceId)));
        if (!tasks) return result;

        var admin = await db.AppUsers.AnyAsync(u => u.UserId == user && u.UserType == UserType.Admin, ct);
        var inbox = new TaskInboxReader(factory, dispatch.Value, pipelines, gates?.CurrentValue);
        foreach (var ws in spaces)
        {
            var snapshot = await inbox.ReadAsync(ws, user, admin, ct);
            foreach (var task in snapshot.Items)
            foreach (var request in task.Requests.Where(r => r.Kind != "tool"))
            {
                var blocked = request.Kind is "decision" or "gap" or "reply" && request.RunId == null;
                var item = JsonSerializer.SerializeToNode(request, JsonSerializerOptions.Web)!.AsObject();
                item["workspaceId"] = ws;
                item["taskId"] = task.TaskId;
                item["title"] = task.Title;
                item["taskTitle"] = task.Title;
                item["summary"] = request.Reason;
                item["version"] = task.Version;
                item["taskVersion"] = task.Version;
                item[blocked ? "alertId" : "confirmationId"] = request.RequestId ??
                    $"{task.TaskId}:{request.RunId}:{request.NodeId}:{request.Kind}:{task.Version}";
                (blocked ? result.BlockedAlerts : result.TaskConfirmations).Add(item);
            }
        }
        return result;
    }
}
