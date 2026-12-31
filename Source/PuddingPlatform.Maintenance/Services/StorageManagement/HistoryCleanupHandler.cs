using PuddingCode.Configuration;
using PuddingCode.Storage;
using PuddingHost.Storage;

namespace PuddingPlatform.Services.StorageManagement;

/// <summary>Automatic only. Preview and execution share the same row eligibility predicate.</summary>
internal sealed class HistoryCleanupHandler(PuddingDataPaths paths, string targetId) : IStorageDerivedTargetHandler
{
    internal const int ProbeLimit = 5000;
    private const int BatchSize = 500;
    internal static readonly string[] Targets =
        [StorageAdminTargetIds.ConsumedOutbox, StorageAdminTargetIds.CompositionHistory];

    public string HandlerId => targetId;

    public async Task<StorageDerivedEstimate> EstimateAsync(DateTimeOffset cutoffUtc, CancellationToken ct)
        => new() { CandidateCount = await RunAsync(cutoffUtc, preview: true, ct) };

    public async Task<StorageDerivedExecution> ExecuteRoundAsync(DateTimeOffset cutoffUtc, CancellationToken ct)
    {
        var deleted = await RunAsync(cutoffUtc, preview: false, ct);
        if (deleted == BatchSize) await Task.Delay(250, ct);
        return new() { ProcessedCount = deleted, Complete = deleted < BatchSize };
    }

    private async Task<long> RunAsync(DateTimeOffset cutoff, bool preview, CancellationToken ct)
    {
        var definition = StorageDataClassCatalog.Require(targetId);
        var path = Path.Combine(paths.DatabasesRoot, definition.DatabaseFile!);
        if (!File.Exists(path)) return 0;

        var (table, candidates) = targetId switch
        {
            StorageAdminTargetIds.CompositionHistory => ("CompositionSnapshots", Snapshots),
            StorageAdminTargetIds.ConsumedOutbox => ("event_outbox", Outbox),
            _ => throw new InvalidOperationException("Unknown history target."),
        };
        await using var connection = preview
            ? await StorageMaintenanceQueries.OpenConnectionAsync(path, readOnly: true, ct)
            : await StorageCleanupExecutor.OpenReadWriteConnectionAsync(path, ct);
        if (!await StorageMaintenanceQueries.TableExistsAsync(connection, table, ct)) return 0;
        await using var command = connection.CreateCommand();
        // The eligibility check is part of the DELETE statement, so a subscription or
        // head change cannot race a previous preview. Never trust a caller-supplied age.
        command.CommandText = preview
            ? $"SELECT count(*) FROM ({candidates})"
            : $"DELETE FROM {table} WHERE rowid IN ({candidates})";
        var latest = DateTimeOffset.UtcNow.AddDays(-definition.MinRetentionDays!.Value);
        command.Parameters.AddWithValue("$cutoff", (cutoff < latest ? cutoff : latest).ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$limit", preview ? ProbeLimit : BatchSize);
        return preview ? Convert.ToInt64(await command.ExecuteScalarAsync(ct)) : await command.ExecuteNonQueryAsync(ct);
    }

    // Sequence numbers are allocated from MAX(sequence). Keep the head even when all
    // consumers have moved on. Missing checkpoints fail closed. Crew, gate and dream
    // events are also read independently of these cursors and must survive pruning.
    private const string Outbox = """
        WITH checkpoints(ws, pos) AS (
            SELECT workspace_id, cursor_sequence FROM event_consumer_cursors
            UNION ALL SELECT workspace_id, cursor_sequence FROM event_subscriptions WHERE cancelled=0
            UNION ALL SELECT workspace, cursor_sequence FROM agent_event_subscriptions
        ), floors AS MATERIALIZED (
            SELECT ws, min(pos) AS floor FROM checkpoints GROUP BY ws
        )
        SELECT e.rowid FROM floors f JOIN event_outbox e ON e.stream_id=f.ws
        WHERE e.workspace_id=f.ws AND e.sequence < f.floor AND e.occurred_at_ms < $cutoff
          AND e.kind NOT IN ('agent.spawned','agent.reclaimed','ContextCompacted','SessionSwitched')
          AND e.event_id NOT LIKE 'gate:%'
          AND e.sequence < (SELECT max(sequence) FROM event_outbox WHERE stream_id=f.ws)
          AND e.event_id NOT IN (SELECT event_id FROM event_deliveries)
        LIMIT $limit
        """;

    // The compound primary key makes both lookups bounded even with sparse revisions.
    private const string Snapshots = """
        SELECT s.rowid FROM CompositionSnapshots s
        WHERE s.CompositionVersion < (
            SELECT h.CompositionVersion FROM CompositionSnapshots h
            WHERE h.SessionId=s.SessionId ORDER BY h.CompositionVersion DESC LIMIT 1)
          AND (s.SessionId LIKE 'periodic:%'
            OR (SELECT h.CreatedAtUtc FROM CompositionSnapshots h WHERE h.SessionId=s.SessionId
                ORDER BY h.CompositionVersion DESC LIMIT 1) < $cutoff
            OR s.CompositionVersion < (SELECT h.CompositionVersion FROM CompositionSnapshots h
                WHERE h.SessionId=s.SessionId ORDER BY h.CompositionVersion DESC LIMIT 1 OFFSET 9))
        LIMIT $limit
        """;
}
