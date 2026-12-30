using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PuddingCode.Pipelines;
using PuddingPlatform.Data.Entities;
using PuddingPipelineDsl;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    // ─── Triggers & Multi-Source Event Routing (Phase 3) ──────────────────

    public async Task<IReadOnlyList<TaskPipelineTriggerRecord>> ListTriggersAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        return await ReadTriggersAsync(conn, null, workspaceId, ct);
    }

    private static async Task<IReadOnlyList<TaskPipelineTriggerRecord>> ReadTriggersAsync(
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
        AddParam(cmd, "$ws", workspaceId);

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

    public async Task<TaskPipelineTriggerRecord> UpsertTriggerAsync(
        TaskPipelineTriggerRecord trigger,
        CancellationToken ct = default)
    {
        var updated = trigger with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await UpsertTriggerInternalAsync(conn, tx, updated, ct);
        await tx.CommitAsync(ct);
        return updated;
    }

    public async Task<bool> DeleteTriggerAsync(string workspaceId, string triggerId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var deleted = await ExecAsync(conn, tx,
            "DELETE FROM pipeline_triggers WHERE workspace_id = $ws AND trigger_id = $tid;",
            ct, ("$ws", workspaceId), ("$tid", triggerId));
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    public async Task<IReadOnlyList<TaskPipelineTriggerDeliveryRecord>> ListTriggerDeliveriesAsync(
        string workspaceId,
        int limit = 50,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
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
        AddParam(cmd, "$ws", workspaceId);
        AddParam(cmd, "$lim", Math.Clamp(limit, 1, 200));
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

    public async Task<IReadOnlyList<TaskPipelineCustomEventRecord>> ListCustomEventsAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        var list = new List<TaskPipelineCustomEventRecord>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT workspace_id, event_type, display_name, description, sample_payload_json, updated_at
            FROM pipeline_custom_events
            WHERE workspace_id = $ws
            ORDER BY updated_at DESC;
            """;
        AddParam(cmd, "$ws", workspaceId);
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

    public async Task<TaskPipelineCustomEventRecord> UpsertCustomEventAsync(
        TaskPipelineCustomEventRecord customEvent,
        CancellationToken ct = default)
    {
        var updated = customEvent with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, """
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

    public async Task<bool> DeleteCustomEventAsync(string workspaceId, string eventType, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var deleted = await ExecAsync(conn, tx,
            "DELETE FROM pipeline_custom_events WHERE workspace_id = $ws AND event_type = $et;",
            ct, ("$ws", workspaceId), ("$et", eventType));
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    public async Task<IReadOnlyList<TaskPipelineCustomHookRecord>> ListCustomHooksAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        var list = new List<TaskPipelineCustomHookRecord>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT workspace_id, hook_id, name, lifecycle_event, action, target_event_type,
                   payload_template, description, enabled, updated_at
            FROM pipeline_custom_hooks
            WHERE workspace_id = $ws
            ORDER BY updated_at DESC;
            """;
        AddParam(cmd, "$ws", workspaceId);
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

    public async Task<TaskPipelineCustomHookRecord> UpsertCustomHookAsync(
        TaskPipelineCustomHookRecord customHook,
        CancellationToken ct = default)
    {
        var updated = customHook with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, """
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

    public async Task<bool> DeleteCustomHookAsync(string workspaceId, string hookId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var deleted = await ExecAsync(conn, tx,
            "DELETE FROM pipeline_custom_hooks WHERE workspace_id = $ws AND hook_id = $hid;",
            ct, ("$ws", workspaceId), ("$hid", hookId));
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    public Task<PipelineTriggerDispatchResult> DispatchTriggerEventAsync(
        PipelineTriggerEventEnvelope envelope, CancellationToken ct = default)
        => DispatchStartAsync(null, envelope, ct);

    private async Task<PipelineTriggerDispatchResult> DispatchStartAsync(TaskPipelineRunRecord? parent,
        PipelineTriggerEventEnvelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (PuddingCode.Abstractions.WorkflowEvents.IsReceipt(envelope.EventType)
            || envelope.SourceAdapter == "projection" || envelope.ActorKind == "projection"
            || parent?.TriggerEventId != null
            || parent == null && (envelope.SourceAdapter is "workflow_event_emit" or "component_hook"
                || envelope.ActorKind is "workflow" or "hook"))
            return new() { EventId = envelope.EventId };

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);

        // 先识别重投，再检查依赖。所有匹配的运行和投递记录一起提交，受阻时可原样重试。
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var tx = transaction.GetDbTransaction();
        await using (var dup = conn.CreateCommand())
        {
            dup.Transaction = tx;
            dup.CommandText = "SELECT event_id, triggered_runs_json FROM pipeline_trigger_deliveries WHERE workspace_id = $ws AND idempotency_key = $ik;";
            AddParam(dup, "$ws", envelope.WorkspaceId);
            AddParam(dup, "$ik", envelope.IdempotencyKey);
            await using var reader = await dup.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var prevRuns = JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? Array.Empty<string>();
                return new PipelineTriggerDispatchResult
                {
                    EventId = reader.GetString(0),
                    Deduplicated = true,
                    TriggeredRunIds = prevRuns
                };
            }
        }

        var current = EventCausationContext.Current;
        var depth = Math.Max(envelope.TriggerDepth, (parent?.TriggerDepth ?? current?.TriggerDepth ?? -1) + 1);
        var chain = parent?.CorrelationId ?? parent?.RunId ?? current?.CorrelationId ?? envelope.CorrelationId ?? envelope.EventId;
        using var cause = EventCausationContext.Push(chain, envelope.EventId, depth, parent?.GraphId);
        var triggers = await ReadTriggersAsync(conn, tx, envelope.WorkspaceId, ct);
        var matched = triggers.Where(t =>
            t.Enabled
            && t.GraphId != parent?.GraphId
            && t.SourceKind == envelope.SourceKind
            && (t.SourceAdapter == envelope.SourceAdapter ||
                t.SourceKind == PipelineTriggerSourceKind.InternalDomain && t.SourceAdapter == "event_hub")
            && string.Equals(t.EventType, envelope.EventType, StringComparison.OrdinalIgnoreCase)
            && MatchesFilter(t.Filter, envelope.Attributes)).ToArray();

        if (depth >= _maxTriggerDepth)
        {
            _logger.LogWarning("Trigger {EventId} stopped at depth {Depth} in chain {Chain}", envelope.EventId, depth, chain);
            matched = [];
        }
        else if (matched.Length > 0)
        {
            // Same SQLite writer lock as InsertRunAsync. A sibling or an indirect parent also counts.
            var previous = await db.Database.SqlQuery<string>($"""
                SELECT graph_id AS Value FROM pipeline_runs
                WHERE workspace_id={envelope.WorkspaceId} AND correlation_id={chain}
                """).ToListAsync(ct);
            var seen = previous.ToHashSet(StringComparer.Ordinal);
            var allowed = matched.Where(t => seen.Add(t.GraphId)).ToArray();
            if (allowed.Length != matched.Length)
                _logger.LogWarning("Trigger {EventId} blocked reentry in chain {Chain}", envelope.EventId, chain);
            matched = allowed;
        }

        var runIds = new List<string>();
        var slots = new List<Slot>();
        using var match = matched.Length > 0 ? TriggerActivities.StartActivity("trigger.matched") : null;
        match?.SetTag("event.kind", envelope.EventType);
        match?.SetTag("event.id", envelope.EventId);
        WorkspaceTaskEntity? task = null;
        if (matched.Length > 0)
        {
            if (envelope.TaskId is { } id)
            {
                task = await TaskStartCommand.RequireAvailableAsync(db, envelope.WorkspaceId, id, null, ct);
                if (Policy(_gates?.CurrentValue, envelope.WorkspaceId, id) != null)
                    throw new PipelineTriggerRejectedException("单卡模板不可由自定义触发器替换。");
            }
            await CheckTaskDependenciesAsync(db, envelope.WorkspaceId, envelope.TaskId, ct);
        }
        foreach (var trigger in matched)
        {
            var def = await ReadDefinitionAsync(conn, tx, envelope.WorkspaceId, trigger.GraphId, ct);
            if (def is null)
            {
                _logger.LogWarning("[TaskPipeline] Missing graph {GraphId} for event {EventId}", trigger.GraphId, envelope.EventId);
                continue;
            }
            if (trigger.GraphId == SingleGraph) throw new PipelineTriggerRejectedException("单卡模板不接受自定义触发器。");
            var request = new StartPipelineRunRequest
            {
                WorkspaceId = envelope.WorkspaceId,
                GraphId = trigger.GraphId,
                TaskId = envelope.TaskId,
                InputPayloadJson = envelope.PayloadJson,
                InitialPrompt = $"[触发事件 {envelope.EventType} / {envelope.SourceAdapter}]\n{envelope.PayloadJson ?? "(无附加载荷)"}",
                Actor = $"{envelope.ActorKind}:{envelope.ActorId}",
                TriggerEventId = envelope.EventId
            };
            if (IsTaskCreated(envelope.SourceKind, envelope.SourceAdapter, envelope.EventType)
                && def.Document.Nodes.Any(IsIssueIntake))
            {
                // 已保存的模板可能没有字段映射。只补本次运行的快照，不重存工作区定义或改变触发开关。
                var mapped = WithIssueInputMappings(def.Document);
                if (mapped != def.Document)
                    def = def with { Document = mapped, DefinitionJson = PipelineDslJson.Serialize(mapped) };
                request = request with
                {
                    Title = task?.Title,
                    InputPayloadJson = MapIssueInput(envelope.PayloadJson, task),
                    InitialPrompt = "请按任务正文和验收标准处理此问题。"
                };
            }
            runIds.Add(await InsertRunAsync(conn, tx, def, request, ct));
            slots.Add(new(trigger.TriggerId, true, runIds[^1], def.RevisionId));
        }
        if (slots.Count > 0 && envelope.TaskId != null)
            await BindAsync(db, envelope.WorkspaceId, envelope.TaskId, slots, null, ct);

        await using (var record = conn.CreateCommand())
        {
            record.Transaction = tx;
            record.CommandText = """
                INSERT INTO pipeline_trigger_deliveries (
                    workspace_id, idempotency_key, event_id, triggered_runs_json, occurred_at,
                    event_type, source_kind, source_adapter, payload_json)
                VALUES ($ws, $ik, $eid, $runs, $at, $et, $sk, $sa, $pj);
                """;
            AddParam(record, "$ws", envelope.WorkspaceId);
            AddParam(record, "$ik", envelope.IdempotencyKey);
            AddParam(record, "$eid", envelope.EventId);
            AddParam(record, "$runs", JsonSerializer.Serialize(runIds));
            AddParam(record, "$at", envelope.OccurredAtUtc.ToUnixTimeMilliseconds());
            AddParam(record, "$et", envelope.EventType);
            AddParam(record, "$sk", (int)envelope.SourceKind);
            AddParam(record, "$sa", envelope.SourceAdapter);
            AddParam(record, "$pj", envelope.PayloadJson);
            await record.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);

        return new PipelineTriggerDispatchResult
        {
            EventId = envelope.EventId,
            Deduplicated = false,
            TriggeredRunIds = runIds
        };
    }

    private static async Task UpsertTriggerInternalAsync(
        DbConnection conn,
        DbTransaction tx,
        TaskPipelineTriggerRecord trigger,
        CancellationToken ct)
    {
        await ExecAsync(conn, tx, """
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

    private static bool MatchesFilter(IReadOnlyDictionary<string, string> filter, IReadOnlyDictionary<string, string> attrs)
    {
        foreach (var (key, expected) in filter)
        {
            if (!attrs.TryGetValue(key, out var actual))
                return false;
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
