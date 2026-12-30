using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPlatform.Data;
using System.Data.Common;
using System.Text.Json;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class PipelineTriggerStore(IDbContextFactory<PlatformDbContext> dbFactory)
{
    // ─── Triggers & Multi-Source Event Routing (Phase 3) ──────────────────

    internal async Task<IReadOnlyList<TaskPipelineTriggerRecord>> ListTriggersAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        return await ReadTriggersAsync(conn, null, workspaceId, ct);
    }

    internal static async Task<IReadOnlyList<TaskPipelineTriggerRecord>> ReadTriggersAsync(
        DbConnection conn, DbTransaction? tx, string workspaceId, CancellationToken ct)
    {
        var list = new List<TaskPipelineTriggerRecord>();

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT workspace_id, trigger_id, graph_id, source_kind, source_adapter,
                   event_type, filter_json, enabled, updated_at
            FROM pipeline_triggers
            WHERE workspace_id = $ws
            ORDER BY updated_at DESC;
            """;
        TaskPipelineStore.AddParam(cmd, "$ws", workspaceId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var filter = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(6), PipelineDslJson.Options)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            list.Add(new TaskPipelineTriggerRecord
            {
                WorkspaceId = reader.GetString(0),
                TriggerId = reader.GetString(1),
                GraphId = reader.GetString(2),
                SourceKind = (PipelineTriggerSourceKind)reader.GetInt32(3),
                SourceAdapter = reader.GetString(4),
                EventType = reader.GetString(5),
                Filter = filter,
                Enabled = reader.GetInt32(7) != 0,
                UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8))
            });
        }
        return list;
    }

    internal async Task<TaskPipelineTriggerRecord> UpsertTriggerAsync(
        TaskPipelineTriggerRecord trigger,
        CancellationToken ct = default)
    {
        var updated = trigger with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await UpsertTriggerInternalAsync(conn, tx, updated, ct);
        await tx.CommitAsync(ct);
        return updated;
    }

    internal async Task<bool> DeleteTriggerAsync(string workspaceId, string triggerId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var deleted = await TaskPipelineStore.ExecAsync(conn, tx,
            "DELETE FROM pipeline_triggers WHERE workspace_id = $ws AND trigger_id = $tid;",
            ct, ("$ws", workspaceId), ("$tid", triggerId));
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    internal async Task<IReadOnlyList<TaskPipelineTriggerDeliveryRecord>> ListTriggerDeliveriesAsync(
        string workspaceId,
        int limit = 50,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        var list = new List<TaskPipelineTriggerDeliveryRecord>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT workspace_id, idempotency_key, event_id, triggered_runs_json, occurred_at,
                   event_type, source_kind, source_adapter, payload_json
            FROM pipeline_trigger_deliveries
            WHERE workspace_id = $ws
            ORDER BY occurred_at DESC
            LIMIT $lim;
            """;
        TaskPipelineStore.AddParam(cmd, "$ws", workspaceId);
        TaskPipelineStore.AddParam(cmd, "$lim", Math.Clamp(limit, 1, 200));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new TaskPipelineTriggerDeliveryRecord
            {
                WorkspaceId = r.GetString(0),
                IdempotencyKey = r.GetString(1),
                EventId = r.GetString(2),
                TriggeredRunIds = JsonSerializer.Deserialize<string[]>(r.GetString(3)) ?? Array.Empty<string>(),
                OccurredAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(4)),
                EventType = r.IsDBNull(5) ? string.Empty : r.GetString(5),
                SourceKind = (PipelineTriggerSourceKind)(r.IsDBNull(6) ? 0 : r.GetInt32(6)),
                SourceAdapter = r.IsDBNull(7) ? string.Empty : r.GetString(7),
                PayloadJson = r.IsDBNull(8) ? null : r.GetString(8)
            });
        }
        return list;
    }

    // ─── Custom Events & Custom Hooks Registry ────────────────────────────

    internal async Task<IReadOnlyList<TaskPipelineCustomEventRecord>> ListCustomEventsAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        var list = new List<TaskPipelineCustomEventRecord>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT workspace_id, event_type, display_name, description, sample_payload_json, updated_at
            FROM pipeline_custom_events
            WHERE workspace_id = $ws
            ORDER BY updated_at DESC;
            """;
        TaskPipelineStore.AddParam(cmd, "$ws", workspaceId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new TaskPipelineCustomEventRecord
            {
                WorkspaceId = r.GetString(0),
                EventType = r.GetString(1),
                DisplayName = r.GetString(2),
                Description = r.GetString(3),
                SamplePayloadJson = r.GetString(4),
                UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(5))
            });
        }
        return list;
    }

    internal async Task<TaskPipelineCustomEventRecord> UpsertCustomEventAsync(
        TaskPipelineCustomEventRecord customEvent,
        CancellationToken ct = default)
    {
        var updated = customEvent with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await TaskPipelineStore.ExecAsync(conn, tx, """
            INSERT INTO pipeline_custom_events (
                workspace_id, event_type, display_name, description, sample_payload_json, updated_at)
            VALUES ($ws, $et, $dn, $desc, $sample, $uat)
            ON CONFLICT(workspace_id, event_type) DO UPDATE SET
                display_name = excluded.display_name,
                description = excluded.description,
                sample_payload_json = excluded.sample_payload_json,
                updated_at = excluded.updated_at;
            """, ct,
            ("$ws", updated.WorkspaceId),
            ("$et", updated.EventType.Trim()),
            ("$dn", updated.DisplayName.Trim()),
            ("$desc", updated.Description ?? string.Empty),
            ("$sample", string.IsNullOrWhiteSpace(updated.SamplePayloadJson) ? "{}" : updated.SamplePayloadJson),
            ("$uat", updated.UpdatedAtUtc.ToUnixTimeMilliseconds()));
        await tx.CommitAsync(ct);
        return updated;
    }

    internal async Task<bool> DeleteCustomEventAsync(string workspaceId, string eventType, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var deleted = await TaskPipelineStore.ExecAsync(conn, tx,
            "DELETE FROM pipeline_custom_events WHERE workspace_id = $ws AND event_type = $et;",
            ct, ("$ws", workspaceId), ("$et", eventType));
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    internal async Task<IReadOnlyList<TaskPipelineCustomHookRecord>> ListCustomHooksAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        var list = new List<TaskPipelineCustomHookRecord>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT workspace_id, hook_id, name, lifecycle_event, action, target_event_type,
                   payload_template, description, enabled, updated_at
            FROM pipeline_custom_hooks
            WHERE workspace_id = $ws
            ORDER BY updated_at DESC;
            """;
        TaskPipelineStore.AddParam(cmd, "$ws", workspaceId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new TaskPipelineCustomHookRecord
            {
                WorkspaceId = r.GetString(0),
                HookId = r.GetString(1),
                Name = r.GetString(2),
                LifecycleEvent = r.GetString(3),
                Action = r.GetString(4),
                TargetEventType = r.IsDBNull(5) ? null : r.GetString(5),
                PayloadTemplate = r.IsDBNull(6) ? null : r.GetString(6),
                Description = r.GetString(7),
                Enabled = r.GetInt32(8) != 0,
                UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(9))
            });
        }
        return list;
    }

    internal async Task<TaskPipelineCustomHookRecord> UpsertCustomHookAsync(
        TaskPipelineCustomHookRecord customHook,
        CancellationToken ct = default)
    {
        var updated = customHook with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await TaskPipelineStore.ExecAsync(conn, tx, """
            INSERT INTO pipeline_custom_hooks (
                workspace_id, hook_id, name, lifecycle_event, action, target_event_type,
                payload_template, description, enabled, updated_at)
            VALUES ($ws, $hid, $name, $le, $act, $tet, $pt, $desc, $en, $uat)
            ON CONFLICT(workspace_id, hook_id) DO UPDATE SET
                name = excluded.name,
                lifecycle_event = excluded.lifecycle_event,
                action = excluded.action,
                target_event_type = excluded.target_event_type,
                payload_template = excluded.payload_template,
                description = excluded.description,
                enabled = excluded.enabled,
                updated_at = excluded.updated_at;
            """, ct,
            ("$ws", updated.WorkspaceId),
            ("$hid", updated.HookId.Trim()),
            ("$name", updated.Name.Trim()),
            ("$le", updated.LifecycleEvent),
            ("$act", updated.Action),
            ("$tet", updated.TargetEventType),
            ("$pt", updated.PayloadTemplate),
            ("$desc", updated.Description ?? string.Empty),
            ("$en", updated.Enabled ? 1 : 0),
            ("$uat", updated.UpdatedAtUtc.ToUnixTimeMilliseconds()));
        await tx.CommitAsync(ct);
        return updated;
    }

    internal async Task<bool> DeleteCustomHookAsync(string workspaceId, string hookId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var deleted = await TaskPipelineStore.ExecAsync(conn, tx,
            "DELETE FROM pipeline_custom_hooks WHERE workspace_id = $ws AND hook_id = $hid;",
            ct, ("$ws", workspaceId), ("$hid", hookId));
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    internal static async Task UpsertTriggerInternalAsync(
        DbConnection conn,
        DbTransaction tx,
        TaskPipelineTriggerRecord trigger,
        CancellationToken ct)
    {
        await TaskPipelineStore.ExecAsync(conn, tx, """
            INSERT INTO pipeline_triggers (
                workspace_id, trigger_id, graph_id, source_kind, source_adapter,
                event_type, filter_json, enabled, updated_at)
            VALUES ($ws, $tid, $gid, $sk, $sa, $et, $fj, $en, $uat)
            ON CONFLICT(workspace_id, trigger_id) DO UPDATE SET
                graph_id = excluded.graph_id,
                source_kind = excluded.source_kind,
                source_adapter = excluded.source_adapter,
                event_type = excluded.event_type,
                filter_json = excluded.filter_json,
                enabled = excluded.enabled,
                updated_at = excluded.updated_at;
            """, ct,
            ("$ws", trigger.WorkspaceId),
            ("$tid", trigger.TriggerId),
            ("$gid", trigger.GraphId),
            ("$sk", (int)trigger.SourceKind),
            ("$sa", trigger.SourceAdapter),
            ("$et", trigger.EventType),
            ("$fj", JsonSerializer.Serialize(trigger.Filter)),
            ("$en", trigger.Enabled ? 1 : 0),
            ("$uat", trigger.UpdatedAtUtc.ToUnixTimeMilliseconds()));
    }
}
