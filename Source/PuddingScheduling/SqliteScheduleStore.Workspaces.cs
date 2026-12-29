using System.Data.Common;

namespace PuddingScheduling;

public sealed partial class SqliteScheduleStore
{
    private const string SelectSchedule = """
        SELECT s.id, s.name, s.cron_expression, s.time_zone_id, s.handler, s.payload_json, s.catch_up_policy,
               s.is_enabled, s.next_run_at_utc, s.last_run_at_utc, s.last_fire_time_utc, s.revision,
               s.workspace_id, s.description, s.concurrency_policy, s.created_by, s.updated_by, s.created_at_utc, s.updated_at_utc
        """;

    private static string? Text(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static AutomationScheduleRecord ReadSchedule(DbDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), Text(r, 5),
        (CatchUpPolicy)r.GetInt32(6), r.GetBoolean(7), ReadTimestamp(r, 8), ReadTimestamp(r, 9),
        ReadTimestamp(r, 10), r.GetInt64(11), r.GetString(12), Text(r, 13), (ConcurrencyPolicy)r.GetInt32(14),
        Text(r, 15), Text(r, 16), ReadTimestamp(r, 17), ReadTimestamp(r, 18));

    private static ScheduleDispatch ReadResult(DbDataReader r, int i) =>
        new((ScheduleRunStatus)r.GetInt32(i), Text(r, i + 1), Text(r, i + 2), Text(r, i + 3));

    public async Task<IReadOnlyList<(AutomationScheduleRecord Schedule, ScheduleDispatch? Latest)>> ListAsync(
        string workspaceId, Guid? id, CancellationToken ct)
    {
        await using var command = CreateCommand(SelectSchedule + """
            , r.status, r.task_id, r.workflow_run_id, r.error
            FROM automation_schedules s
            LEFT JOIN automation_runs r ON r.rowid = (
                SELECT rowid FROM automation_runs WHERE schedule_id = s.id AND workspace_id = s.workspace_id
                ORDER BY started_at_utc DESC, rowid DESC LIMIT 1)
            WHERE s.workspace_id = $workspace AND ($id IS NULL OR s.id = $id)
            ORDER BY s.created_at_utc DESC, s.id
            """, null, ("$workspace", workspaceId), ("$id", id?.ToString("D")));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<(AutomationScheduleRecord, ScheduleDispatch?)>();
        while (await reader.ReadAsync(ct))
            rows.Add((ReadSchedule(reader), reader.IsDBNull(19) ? null : ReadResult(reader, 19)));
        return rows;
    }

    public async Task<string?> OwnerAsync(Guid id, CancellationToken ct)
    {
        await using var command = CreateCommand("SELECT workspace_id FROM automation_schedules WHERE id = $id",
            null, ("$id", id.ToString("D")));
        return await command.ExecuteScalarAsync(ct) as string;
    }

    public async Task<(IReadOnlyList<ScheduleRun> Items, long Total)> RunsAsync(
        string workspaceId, Guid id, int limit, CancellationToken ct, int offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        // Count and page share one snapshot. A left join preserves the total past the last page.
        await using var command = CreateCommand("""
            WITH scoped AS NOT MATERIALIZED (
                SELECT r.*, r.rowid AS seq FROM automation_runs r
                JOIN automation_schedules s ON s.id = r.schedule_id AND s.workspace_id = r.workspace_id
                WHERE r.workspace_id = $workspace AND r.schedule_id = $id
            ), page AS (
                SELECT * FROM scoped ORDER BY started_at_utc DESC, seq DESC LIMIT $limit OFFSET $offset
            )
            SELECT p.id, p.scheduled_fire_time_utc, p.started_at_utc, p.trigger_mode, p.status, p.task_id,
                   p.workflow_run_id, p.error, counts.total
            FROM (SELECT COUNT(*) AS total FROM scoped) counts LEFT JOIN page p ON TRUE
            ORDER BY p.started_at_utc DESC, p.seq DESC
            """, null, ("$workspace", workspaceId), ("$id", id.ToString("D")), ("$limit", limit), ("$offset", offset));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var runs = new List<ScheduleRun>();
        long total = 0;
        while (await reader.ReadAsync(ct))
        {
            total = reader.GetInt64(8);
            if (reader.IsDBNull(0)) break;
            runs.Add(new(reader.GetGuid(0), id, ReadTimestamp(reader, 1)!.Value, ReadTimestamp(reader, 2)!.Value,
                (ScheduleTriggerMode)reader.GetInt32(3), ReadResult(reader, 4)));
        }
        return (runs, total);
    }

    /// <summary>The write lock covers the quota check as well as the compare-and-swap.</summary>
    public async Task<ScheduleSaveResult> SaveAsync(AutomationScheduleRecord schedule, bool create, int enabledLimit,
        CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (schedule.IsEnabled)
        {
            await using var count = CreateCommand("""
                SELECT COUNT(*) FROM automation_schedules WHERE workspace_id = $workspace AND is_enabled = 1 AND id != $id
                """, tx, ("$workspace", schedule.WorkspaceId), ("$id", schedule.Id.ToString("D")));
            if ((long)(await count.ExecuteScalarAsync(ct))! >= enabledLimit) return ScheduleSaveResult.QuotaExceeded;
        }
        const string update = """
            UPDATE automation_schedules SET name = $name, description = $description, cron_expression = $cron,
                time_zone_id = $zone, handler = $handler, payload_json = $payload, catch_up_policy = $policy,
                is_enabled = $enabled, next_run_at_utc = $next, concurrency_policy = $concurrency,
                updated_at_utc = $updated, updated_by = $editor, revision = revision + 1
            WHERE workspace_id = $workspace AND id = $id AND revision = $revision
            """;
        if (await WriteDefinitionAsync(create ? InsertSql : update, schedule, ct, tx) == 0)
            return ScheduleSaveResult.Conflict;
        await tx.CommitAsync(ct);
        return ScheduleSaveResult.Saved;
    }

    public async Task<bool> DeleteAsync(string workspaceId, Guid id, CancellationToken ct)
    {
        await using var command = CreateCommand("DELETE FROM automation_schedules WHERE workspace_id = $ws AND id = $id",
            null, ("$ws", workspaceId), ("$id", id.ToString("D")));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }
}
