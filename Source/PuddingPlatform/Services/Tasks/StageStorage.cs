using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;

namespace PuddingPlatform.Services.Tasks;

internal static class StageStorage
{
    internal const string Schema = """
        CREATE TABLE IF NOT EXISTS dispatch_policy_templates(
            ws TEXT, id TEXT, body TEXT NOT NULL, PRIMARY KEY(ws,id));
        CREATE TABLE IF NOT EXISTS verification_rule_packs(
            ws TEXT, id TEXT, owner TEXT, body TEXT NOT NULL, PRIMARY KEY(ws,id));
        CREATE TABLE IF NOT EXISTS workspace_dispatch_throttling(
            ws TEXT PRIMARY KEY, body TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS task_stages(
            ws TEXT, task TEXT REFERENCES workspace_tasks(task_id) ON DELETE CASCADE,
            ordinal INTEGER, id TEXT UNIQUE, kind TEXT, state TEXT, agent TEXT, actor TEXT, body TEXT NOT NULL,
            PRIMARY KEY(ws,task,ordinal));
        CREATE UNIQUE INDEX IF NOT EXISTS stage_single_agent ON task_stages(ws,agent) WHERE state='running';
        CREATE INDEX IF NOT EXISTS stage_dispatch ON task_stages(ws,state,kind);
        CREATE TABLE IF NOT EXISTS task_stage_checklists(
            stage TEXT PRIMARY KEY REFERENCES task_stages(id) ON DELETE CASCADE, body TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS task_stage_verdicts(
            seq INTEGER PRIMARY KEY AUTOINCREMENT, ws TEXT, task TEXT, body TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS stage_history ON task_stage_verdicts(ws,task,seq);
        CREATE TABLE IF NOT EXISTS task_stage_slots(
            ws TEXT, task TEXT REFERENCES workspace_tasks(task_id) ON DELETE CASCADE, id TEXT, body TEXT NOT NULL,
            PRIMARY KEY(ws,task,id));
        CREATE TABLE IF NOT EXISTS task_stage_reclaims(
            ws TEXT NOT NULL, task TEXT NOT NULL, stage TEXT NOT NULL, run TEXT NOT NULL, agent TEXT NOT NULL,
            attempts INTEGER NOT NULL DEFAULT 0, last_error TEXT, PRIMARY KEY(ws,run));
        """;

    // Rewrite persisted policy and frozen step JSON once. Historical verdicts remain immutable.
    internal static async Task UpgradePoolsAsync(PlatformDbContext db, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT body Value FROM dispatch_policy_templates WHERE instr(body,'"allowedTiers"') > 0
            UNION SELECT body Value FROM task_stages WHERE instr(body,'"allowedTiers"') > 0
            """).ToListAsync(ct);
        foreach (var body in rows)
        {
            var root = JsonNode.Parse(body)!.AsObject();
            if (root["steps"] is JsonArray steps)
            {
                foreach (var step in steps) Upgrade(step!.AsObject());
                await db.Database.ExecuteSqlAsync($"UPDATE dispatch_policy_templates SET body={root.ToJsonString()} WHERE body={body}", ct);
            }
            else if (root["config"] is JsonObject config)
            {
                Upgrade(config);
                root.Remove("allowedTiers");
                root["allowedPoolIds"] = config["allowedPoolIds"]?.DeepClone();
                root["agentAcquisitionMode"] = config["agentAcquisitionMode"]?.DeepClone();
                await db.Database.ExecuteSqlAsync($"UPDATE task_stages SET body={root.ToJsonString()} WHERE body={body}", ct);
            }
        }

        static void Upgrade(JsonObject step)
        {
            if (!step.Remove("allowedTiers", out var tiers)) return;
            step["allowedPoolIds"] ??= new JsonArray(tiers!.AsArray().Select(x => x!.GetValue<string>() switch
            {
                "lightweight" => "pool_lightweight", "reasoning" => "pool_reasoning",
                "coding_cli" => "pool_coding", "reviewer_cli" => "pool_reviewer",
                _ => throw new StageException("stage.invalid_template")
            }).Distinct().Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            step["agentAcquisitionMode"] ??= "inherit_pool";
        }
    }

    internal static string Id() => Guid.NewGuid().ToString("N");
    internal static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);
    internal static T Read<T>(string body) => JsonSerializer.Deserialize<T>(body, JsonSerializerOptions.Web)!;
    internal static async Task<T[]> Rows<T>(PlatformDbContext db, FormattableString query, CancellationToken ct) =>
        (await db.Database.SqlQuery<string>(query).ToListAsync(ct)).Select(Read<T>).ToArray();

    internal static async Task<DispatchPolicyTemplateDto[]> Templates(PlatformDbContext db, string ws, CancellationToken ct)
    {
        var rows = await Rows<DispatchPolicyTemplateDto>(db, $"SELECT body Value FROM dispatch_policy_templates WHERE ws={ws}", ct);
        return rows.Concat(StagePolicy.Defaults(ws).Where(d => rows.All(r => r.TemplateId != d.TemplateId)))
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.TemplateId).ToArray();
    }

    internal static Task<VerificationRulePackDto[]> Packs(PlatformDbContext db, string ws, string user, CancellationToken ct) =>
        Rows<VerificationRulePackDto>(db, $"SELECT body Value FROM verification_rule_packs WHERE ws={ws} AND (owner IS NULL OR owner={user})", ct);

    internal static async Task<WorkspaceDispatchThrottlingDto> Limits(PlatformDbContext db, string ws, CancellationToken ct)
    {
        var settings = (await Rows<WorkspaceDispatchThrottlingDto>(db,
            $"SELECT body Value FROM workspace_dispatch_throttling WHERE ws={ws}", ct)).SingleOrDefault() ?? new(ws);
        var active = await db.Database.SqlQuery<string>($"SELECT kind Value FROM task_stages WHERE ws={ws} AND state='running'").ToListAsync(ct);
        int Count(string key) => active.Count(k => k == key);
        return settings with { ActiveCounts = new(Count("research"), Count("plan"), Count("implement"), Count("verify")) };
    }

    internal static Task<TaskStage[]> Stages(PlatformDbContext db, string ws, string id, CancellationToken ct) =>
        Rows<TaskStage>(db, $"SELECT body Value FROM task_stages WHERE ws={ws} AND task={id} ORDER BY ordinal", ct);

    internal static async Task<StageChecklistItemDto[]> Checks(PlatformDbContext db, string stage, CancellationToken ct) =>
        (await Rows<StageChecklistItemDto[]>(db, $"SELECT body Value FROM task_stage_checklists WHERE stage={stage}", ct)).SingleOrDefault() ?? [];

    internal static Task<StageSlot[]> Slots(PlatformDbContext db, string ws, string task, CancellationToken ct) =>
        Rows<StageSlot>(db, $"SELECT body Value FROM task_stage_slots WHERE ws={ws} AND task={task}", ct);

    // Keep the old run even when rollback clears its identity or failover replaces it.
    // The reservation, pending cleanup and new stage state must commit together.
    internal static async Task<bool> ReleaseRunAsync(PlatformDbContext db, string ws, TaskStage old,
        string reason, CancellationToken ct)
    {
        if (old.RunId == null || old.AgentId == null) return false;
        var reservation = await db.AgentExecutionReservations.SingleOrDefaultAsync(r => r.WorkspaceId == ws &&
            r.TaskId == old.TaskId && r.OwnerId == "stage:" + old.StageId &&
            r.ReservationId == old.RunId && r.AgentId == old.AgentId, ct);
        // A timeout may have already expired the lease before the stage settled.
        if (old.TaskBound)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO task_stage_reclaims(ws,task,stage,run,agent)
                VALUES({ws},{old.TaskId},{old.StageId},{old.RunId},{old.AgentId})
                ON CONFLICT(ws,run) DO NOTHING
                """, ct);
            OutboxCommitInterceptor.Mark(db.Database.CurrentTransaction!.GetDbTransaction(), reconcileCrew: true);
        }
        if (reservation is not { Status: "active" }) return false;
        reservation.Status = "released";
        reservation.ReleasedAtUtc = reservation.UpdatedAtUtc = DateTimeOffset.UtcNow;
        reservation.ReleaseReason = reason;
        return true;
    }

    internal static async Task Save(PlatformDbContext db, string ws, TaskStage stage, string actor,
        StageChecklistItemDto[] checks, CancellationToken ct)
    {
        if (stage.Status != "running")
        {
            var old = (await Rows<TaskStage>(db, $"""
                SELECT body Value FROM task_stages
                WHERE ws={ws} AND task={stage.TaskId} AND id={stage.StageId} AND state='running'
                """, ct)).SingleOrDefault();
            if (old != null) await ReleaseRunAsync(db, ws, old, stage.Status, ct);
        }
        var index = Array.IndexOf(StagePolicy.Keys, stage.StageKey);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_stages(ws,task,ordinal,id,kind,state,agent,actor,body)
            VALUES({ws},{stage.TaskId},{index},{stage.StageId},{stage.StageKey},{stage.Status},{stage.AgentId},{actor},{Json(stage)})
            ON CONFLICT(ws,task,ordinal) DO UPDATE SET state=excluded.state,agent=excluded.agent,actor=excluded.actor,body=excluded.body
            """, ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_stage_checklists(stage,body) VALUES({stage.StageId},{Json(checks)})
            ON CONFLICT(stage) DO UPDATE SET body=excluded.body
            """, ct);
    }

    internal static async Task Emit(PlatformDbContext db, string ws, string task, string name, string actor,
        object snapshot, CancellationToken ct)
    {
        var at = DateTimeOffset.UtcNow;
        var body = Json(new { eventType = name, actorId = actor, createdAtUtc = at, snapshot });
        if (name == "stage.model_failover")
        {
            var entry = JsonNode.Parse(body)!.AsObject();
            foreach (var field in entry["snapshot"]!.AsObject()) entry[field.Key] = field.Value?.DeepClone();
            body = entry.ToJsonString();
        }
        await db.Database.ExecuteSqlAsync($"INSERT INTO task_stage_verdicts(ws,task,body) VALUES({ws},{task},{body})", ct);
        var seq = await db.TaskEvents.Where(e => e.TaskId == task).MaxAsync(e => (long?)e.Sequence, ct) ?? 0;
        var eventId = Id();
        db.TaskEvents.Add(new TaskEventEntity { WorkspaceId = ws, TaskId = task, Sequence = seq + 1,
            EventId = eventId, EventType = TaskEventType.TaskUpdated, DecisionCode = name, AgentId = actor, CreatedAtUtc = at });
        if (db.WorkspaceTasks.Local.FirstOrDefault(x => x.TaskId == task) is { } card)
        {
            await DomainEventOutboxWriter.AppendAsync(db, new("stage:" + eventId, ws, name, $"task/{task}/v{card.Version}",
                "system", actor, task, new() { ["status"] = card.Status.ToString() }, at), ct);
            if (card.Status == WorkspaceTaskStatus.Completed && snapshot is TaskStage { StageKey: "archive", Status: "passed" })
            {
                var completed = Id();
                db.TaskEvents.Add(new TaskEventEntity { WorkspaceId = ws, TaskId = task, Sequence = seq + 2,
                    EventId = completed, EventType = TaskEventType.TaskCompleted, DecisionCode = "stage_archive_passed", CreatedAtUtc = at });
                await DomainEventOutboxWriter.AppendAsync(db, new("task:" + completed, ws, "task.completed", $"task/{task}/v{card.Version}",
                    "system", actor, task, new() { ["status"] = "Completed" }, at), ct);
            }
        }
        await db.SaveChangesAsync(ct);
        if (snapshot is TaskStage { StageKey: "archive", Status: "passed" } &&
            db.WorkspaceTasks.Local.FirstOrDefault(t => t.TaskId == task) is { Status: WorkspaceTaskStatus.Completed } finished)
            await TaskDagEvents.OnTerminalAsync(db, finished, ct);
    }

    internal static void Version(int? expected, int actual)
    {
        if (expected != actual) throw new StageException("stage.version_conflict", 409);
    }
}
