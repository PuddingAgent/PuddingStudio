using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Pipelines;

namespace PuddingPlatform.Services.Eventing;

/// <summary>Independent of plugin grants. A delivery and its runs commit together before a cursor can advance.</summary>
public sealed class PipelineTriggerOutboxConsumer(IDbContextFactory<PlatformDbContext> factory,
    ITaskPipelineService pipelines, EventDispatchOptions options, ILogger<PipelineTriggerOutboxConsumer>? logger = null)
{
    private const int BatchSize = 64;
    private bool _initialized;
    private sealed record Cursor(string Workspace, long Sequence, long Revision);

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized) return;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Anchor existing streams once. The same writer lock installs registration for future streams,
        // including the first event of a workspace that did not exist when the host started.
        await db.Database.ExecuteSqlAsync($"""
            INSERT OR IGNORE INTO event_consumer_cursors(consumer_id,workspace_id,cursor_sequence,revision,updated_at_ms)
            SELECT 'pipeline_triggers',stream_id,CASE WHEN {options.StartFromBeginning} THEN 0 ELSE MAX(sequence) END,
                0,{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}
            FROM event_outbox WHERE stream_id=workspace_id GROUP BY stream_id
            """, ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER IF NOT EXISTS register_pipeline_trigger_stream AFTER INSERT ON event_outbox
            WHEN NEW.stream_id=NEW.workspace_id AND NOT EXISTS (
                SELECT 1 FROM event_consumer_cursors WHERE consumer_id='pipeline_triggers' AND workspace_id=NEW.stream_id)
            BEGIN
                INSERT INTO event_consumer_cursors(consumer_id,workspace_id,cursor_sequence,revision,updated_at_ms)
                VALUES ('pipeline_triggers',NEW.stream_id,0,0,NEW.occurred_at_ms);
            END;
            """, ct);
        await tx.CommitAsync(ct);
        _initialized = true;
    }

    /// <returns>True if another batch may already be waiting.</returns>
    public async Task<bool> PollOnceAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        // Keep one read connection for the entire batch, including the gaps between deliveries.
        await db.Database.OpenConnectionAsync(ct);
        // A last writer closing the WAL can briefly hold an exclusive lock after commit. Let SQLite
        // retry that overlap in milliseconds instead of falling back to the provider's 150 ms retry.
        // Keep the host's existing busy handler when configured by PlatformSqliteConnectionInterceptor.
        await using (var busy = db.Database.GetDbConnection().CreateCommand())
        {
            busy.CommandText = "PRAGMA busy_timeout";
            if (Convert.ToInt64(await busy.ExecuteScalarAsync(ct)) == 0)
            {
                busy.CommandText = "PRAGMA busy_timeout=50";
                await busy.ExecuteNonQueryAsync(ct);
            }
        }
        var streams = await db.Database.SqlQueryRaw<Cursor>("""
            SELECT workspace_id Workspace, cursor_sequence Sequence, revision Revision FROM event_consumer_cursors c
            WHERE consumer_id='pipeline_triggers' AND EXISTS (
                SELECT 1 FROM event_outbox WHERE stream_id=c.workspace_id AND sequence>c.cursor_sequence)
            """).ToListAsync(ct);
        bool more = false;
        Exception? failure = null;
        foreach (var stream in streams)
        {
            try { more |= await PollStreamAsync(db, stream, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger?.LogWarning(ex, "Trigger stream {Workspace} retained checkpoint {Cursor}", stream.Workspace, stream.Sequence);
                failure ??= ex;
            }
        }
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        return more;
    }

    private async Task<bool> PollStreamAsync(PlatformDbContext db, Cursor cursor, CancellationToken ct)
    {
        var ws = cursor.Workspace;
        var rows = await db.EventOutbox.AsNoTracking().Where(e => e.StreamId == ws && e.Sequence > cursor.Sequence)
            .OrderBy(e => e.Sequence).Take(BatchSize).ToListAsync(ct);
        if (rows.Count == 0) return false;
        var enabled = await db.Database.SqlQuery<string>($"""
            SELECT DISTINCT event_type AS Value FROM pipeline_triggers WHERE workspace_id={ws}
            AND enabled=1 AND source_kind={(int)PipelineTriggerSourceKind.InternalDomain}
            """).ToListAsync(ct);
        foreach (var row in rows)
        {
            if (row.WorkspaceId != ws || row.PayloadJson == null || WorkflowEvents.IsReceipt(row.Kind) ||
                !enabled.Contains(row.Kind, StringComparer.OrdinalIgnoreCase)) continue;
            var adapter = row.Kind.Split('.')[0] switch
            {
                "task" => "task_ledger", "gate" => "task_gate", "agent" => "agent_crew", _ => null
            };
            if (adapter != null) await DispatchAsync(db, row, adapter, ct);
        }

        // CAS never rewinds a concurrent consumer. A crash here replays stable delivery keys.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE event_consumer_cursors SET cursor_sequence={rows[^1].Sequence},revision=revision+1,
              updated_at_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}
            WHERE consumer_id='pipeline_triggers' AND workspace_id={ws} AND revision={cursor.Revision}
            """, ct);
        return rows.Count == BatchSize;
    }

    private async Task DispatchAsync(PlatformDbContext db, OutboxEventEntity row, string adapter, CancellationToken ct)
    {
        var key = "outbox:" + row.EventId;
        if (row.TriggerDepth >= options.MaxTriggerDepth)
        {
            await RejectAsync("depth_limit");
            return;
        }

        DomainPayload? payload;
        try { payload = JsonSerializer.Deserialize<DomainPayload>(row.PayloadJson!, JsonSerializerOptions.Web); }
        catch (JsonException) { payload = null; }
        if (payload?.Attributes == null || string.IsNullOrWhiteSpace(payload.ActorId) || string.IsNullOrWhiteSpace(payload.ActorKind))
        {
            await RejectAsync("invalid_payload");
            return;
        }
        try
        {
            await pipelines.DispatchTriggerEventAsync(new()
            {
                EventId = row.EventId, IdempotencyKey = key, WorkspaceId = row.WorkspaceId,
                SourceKind = PipelineTriggerSourceKind.InternalDomain, SourceAdapter = adapter,
                EventType = row.Kind, TaskId = payload.TaskId, ActorKind = payload.ActorKind, ActorId = payload.ActorId,
                Attributes = payload.Attributes, PayloadJson = row.PayloadJson, OccurredAtUtc = row.OccurredAt,
                CorrelationId = row.CorrelationId, CausationId = row.CausationId, TriggerDepth = row.TriggerDepth
            }, ct);
        }
        catch (Exception ex) when (ex is TaskStartConflict or PipelineTriggerRejectedException
            or PipelineTaskBlockedException or KeyNotFoundException)
        {
            await RejectAsync(ex.GetType().Name);
        }

        async Task RejectAsync(string reason)
        {
            logger?.LogWarning("Trigger {EventId} rejected in {Workspace} at depth {Depth}: {Reason}",
                row.EventId, row.WorkspaceId, row.TriggerDepth, reason);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO pipeline_trigger_deliveries(workspace_id,idempotency_key,event_id,triggered_runs_json,
                    occurred_at,event_type,source_kind,source_adapter,payload_json)
                VALUES({row.WorkspaceId},{key},{row.EventId},'[]',{row.OccurredAtUnixMs},{row.Kind},
                    {(int)PipelineTriggerSourceKind.InternalDomain},{adapter},{row.PayloadJson})
                ON CONFLICT(workspace_id,idempotency_key) DO NOTHING
                """, ct);
        }
    }
}
