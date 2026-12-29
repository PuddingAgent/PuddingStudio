using System.Data.Common;
using System.Globalization;

namespace PuddingScheduling;

/// <summary>
/// SQLite storage over a caller-owned open connection. The task writer must use the supplied
/// transaction for all writes, so SQLite can roll back a task, its firing and the cursor together.
/// Use a separate connection for concurrent ticks.
/// </summary>
public sealed partial class SqliteScheduleStore(
    DbConnection connection,
    ScheduleDispatcher dispatch)
    : IScheduleStore
{
    public SqliteScheduleStore(DbConnection connection,
        Func<AutomationScheduleRecord, ScheduleFireKey, DbTransaction, CancellationToken, Task<string>> createTask)
        : this(connection, async (schedule, fire, _, tx, ct) =>
            new ScheduleDispatch(ScheduleRunStatus.Dispatched, await createTask(schedule, fire, tx, ct))) { }

    private const string InsertSql = """
        INSERT INTO automation_schedules
            (id, name, cron_expression, time_zone_id, handler, payload_json, catch_up_policy,
             is_enabled, next_run_at_utc, last_run_at_utc, last_fire_time_utc, revision,
             workspace_id, description, concurrency_policy, created_by, updated_by, created_at_utc, updated_at_utc)
        VALUES
            ($id, $name, $cron, $zone, $handler, $payload, $policy,
             $enabled, $next, $lastRun, $lastFire, $revision,
             $workspace, $description, $concurrency, $creator, $editor, $created, $updated)
        """;

    public static async Task EnsureSchemaAsync(DbConnection connection, CancellationToken cancellationToken,
        Func<DbTransaction, CancellationToken, Task>? resolveLegacyRunOwners = null)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var backfillRunOwners = false;
        foreach (var statement in ScheduleStoreSchema.All)
        {
            if (statement == ScheduleStoreSchema.WorkspaceIndex)
            {
                // Add missing columns before creating indexes on them. Only schema constants enter DDL.
                foreach (var group in ScheduleStoreSchema.Additions.GroupBy(x => x.Table))
                {
                    command.CommandText = $"PRAGMA table_info({group.Key})";
                    var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                        while (await reader.ReadAsync(cancellationToken)) columns.Add(reader.GetString(1));
                    foreach (var (table, column, type) in group.Where(x => !columns.Contains(x.Column)))
                    {
                        command.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type}";
                        await command.ExecuteNonQueryAsync(cancellationToken);
                        backfillRunOwners |= table == ScheduleStoreSchema.RunsTable && column == "workspace_id";
                    }
                }
            }
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (backfillRunOwners)
        {
            // Snapshot ownership once, before any configured schedule can be rebound.
            command.CommandText = """
                UPDATE automation_runs SET workspace_id = s.workspace_id
                FROM automation_schedules s WHERE schedule_id = s.id
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            if (resolveLegacyRunOwners != null)
                await resolveLegacyRunOwners(transaction, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public Task InsertAsync(AutomationScheduleRecord schedule, CancellationToken cancellationToken) =>
        WriteDefinitionAsync(InsertSql, schedule, cancellationToken);

    /// <summary>Reconciles a configured definition. An identical definition preserves its persisted cursor.</summary>
    public Task SyncDefinitionAsync(AutomationScheduleRecord schedule, CancellationToken cancellationToken) =>
        WriteDefinitionAsync(InsertSql + "\n" + """
            ON CONFLICT (id) DO UPDATE SET
                last_run_at_utc = CASE WHEN workspace_id = excluded.workspace_id THEN last_run_at_utc ELSE (
                    SELECT started_at_utc FROM automation_runs
                    WHERE schedule_id = excluded.id AND workspace_id = excluded.workspace_id
                    ORDER BY started_at_utc DESC, rowid DESC LIMIT 1) END,
                last_fire_time_utc = CASE WHEN workspace_id = excluded.workspace_id THEN last_fire_time_utc ELSE (
                    SELECT scheduled_fire_time_utc FROM automation_runs
                    WHERE schedule_id = excluded.id AND workspace_id = excluded.workspace_id AND trigger_mode = 0
                    ORDER BY started_at_utc DESC, rowid DESC LIMIT 1) END,
                workspace_id = excluded.workspace_id, concurrency_policy = excluded.concurrency_policy,
                name = excluded.name, cron_expression = excluded.cron_expression,
                time_zone_id = excluded.time_zone_id, handler = excluded.handler, payload_json = excluded.payload_json,
                catch_up_policy = excluded.catch_up_policy, is_enabled = excluded.is_enabled,
                next_run_at_utc = excluded.next_run_at_utc, revision = automation_schedules.revision + 1
            WHERE automation_schedules.workspace_id IS NOT excluded.workspace_id
               OR automation_schedules.concurrency_policy IS NOT excluded.concurrency_policy
               OR automation_schedules.name IS NOT excluded.name
               OR automation_schedules.cron_expression IS NOT excluded.cron_expression
               OR automation_schedules.time_zone_id IS NOT excluded.time_zone_id
               OR automation_schedules.handler IS NOT excluded.handler
               OR automation_schedules.payload_json IS NOT excluded.payload_json
               OR automation_schedules.catch_up_policy IS NOT excluded.catch_up_policy
               OR automation_schedules.is_enabled IS NOT excluded.is_enabled
            """, schedule, cancellationToken);

    private async Task<int> WriteDefinitionAsync(string sql, AutomationScheduleRecord schedule, CancellationToken cancellationToken, DbTransaction? tx = null)
    {
        await using var command = CreateCommand(sql, tx,
            ("$id", schedule.Id.ToString("D")), ("$name", schedule.Name),
            ("$cron", schedule.CronExpression), ("$zone", schedule.TimeZoneId), ("$handler", schedule.Handler),
            ("$payload", schedule.PayloadJson), ("$policy", (int)schedule.CatchUp), ("$enabled", schedule.IsEnabled),
            ("$next", FormatUtc(schedule.NextRunAtUtc)), ("$lastRun", FormatUtc(schedule.LastRunAtUtc)),
            ("$lastFire", FormatUtc(schedule.LastFireTimeUtc)), ("$revision", schedule.Revision),
            ("$workspace", schedule.WorkspaceId), ("$description", schedule.Description),
            ("$concurrency", (int)schedule.Concurrency), ("$creator", schedule.CreatedBy),
            ("$editor", schedule.UpdatedBy), ("$created", FormatUtc(schedule.CreatedAtUtc)),
            ("$updated", FormatUtc(schedule.UpdatedAtUtc)));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AutomationScheduleRecord>> ListDueAsync(
        DateTimeOffset nowUtc,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await using var command = CreateCommand(SelectSchedule + """

            FROM automation_schedules s
            WHERE is_enabled = 1 AND next_run_at_utc <= $now
            ORDER BY next_run_at_utc, id
            LIMIT $limit
            """, null, ("$now", FormatUtc(nowUtc)), ("$limit", limit));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var schedules = new List<AutomationScheduleRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            schedules.Add(ReadSchedule(reader));
        }
        return schedules;
    }

    public async Task<ScheduleTickWrite> TryApplyTickAsync(
        AutomationScheduleRecord schedule,
        TickPlan plan,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (plan.NextRunAtUtc <= nowUtc)
            throw new ArgumentException("The next cursor must be in the future.", nameof(plan));

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var scheduleId = schedule.Id.ToString("D");
        await using var advance = CreateCommand("""
            UPDATE automation_schedules
            SET next_run_at_utc = $next, revision = revision + 1
            WHERE id = $id AND workspace_id = $workspace AND revision = $revision AND is_enabled = 1 AND next_run_at_utc = $expected
                AND next_run_at_utc <= $now
            """, transaction, ("$next", FormatUtc(plan.NextRunAtUtc)), ("$id", scheduleId),
            ("$workspace", schedule.WorkspaceId), ("$revision", schedule.Revision), ("$expected", FormatUtc(schedule.NextRunAtUtc)),
            ("$now", FormatUtc(nowUtc)));
        if (await advance.ExecuteNonQueryAsync(cancellationToken) == 0)
            return new ScheduleTickWrite(false, 0, 0);

        var created = 0;
        var alreadyRecorded = 0;
        DateTime? lastFire = null;
        foreach (var fireTime in plan.FireTimes)
        {
            var key = ScheduleFireKey.Create(schedule.Id, fireTime);
            var run = await FireAsync(schedule, key, nowUtc, ScheduleTriggerMode.Scheduled, false, transaction, cancellationToken);
            if (run == null)
            {
                alreadyRecorded++;
                continue;
            }
            if (run.Result.Status == ScheduleRunStatus.Dispatched) created++;
            if (lastFire is null || key.FireTimeUtc > lastFire)
                lastFire = key.FireTimeUtc;
        }

        if (lastFire is { } firedAt)
        {
            await using var updateLast = CreateCommand("""
                UPDATE automation_schedules SET last_run_at_utc = $now, last_fire_time_utc = $fire WHERE id = $id
                """, transaction, ("$now", FormatUtc(nowUtc)), ("$fire", firedAt.ToString("O", CultureInfo.InvariantCulture)),
                ("$id", scheduleId));
            await updateLast.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new ScheduleTickWrite(true, created, alreadyRecorded);
    }

    public async Task<ScheduleRun?> TriggerAsync(AutomationScheduleRecord schedule, DateTimeOffset nowUtc,
        bool ignoreConcurrency, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var update = CreateCommand("""
            UPDATE automation_schedules SET last_run_at_utc = $now
            WHERE id = $id AND workspace_id = $workspace AND revision = $revision
            """, tx, ("$now", FormatUtc(nowUtc)), ("$id", schedule.Id.ToString("D")),
            ("$workspace", schedule.WorkspaceId), ("$revision", schedule.Revision));
        if (await update.ExecuteNonQueryAsync(ct) == 0) return null;

        // Reserve whole minutes for cron, even with a frozen test clock or a simultaneous manual click.
        var instant = nowUtc.UtcDateTime;
        ScheduleRun? run;
        do
        {
            if (instant.Ticks % TimeSpan.TicksPerMinute == 0) instant = instant.AddTicks(1);
            run = await FireAsync(schedule, new(schedule.Id, instant), nowUtc, ScheduleTriggerMode.Manual,
                ignoreConcurrency, tx, ct);
            instant = instant.AddTicks(1);
        } while (run == null);
        await tx.CommitAsync(ct);
        return run;
    }

    private async Task<ScheduleRun?> FireAsync(AutomationScheduleRecord schedule, ScheduleFireKey key,
        DateTimeOffset now, ScheduleTriggerMode mode, bool ignoreConcurrency, DbTransaction tx, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await using var reserve = CreateCommand("""
            INSERT INTO automation_runs (id, schedule_id, workspace_id, scheduled_fire_time_utc, started_at_utc, trigger_mode, status)
            VALUES ($run, $schedule, $workspace, $fire, $now, $mode, $pending)
            ON CONFLICT (schedule_id, scheduled_fire_time_utc) DO NOTHING
            """, tx, ("$run", id.ToString("D")), ("$schedule", schedule.Id.ToString("D")),
            ("$fire", FormatUtc(key.FireTimeUtc)), ("$now", FormatUtc(now)), ("$mode", (int)mode),
            ("$workspace", schedule.WorkspaceId), ("$pending", (int)ScheduleRunStatus.Failed));
        if (await reserve.ExecuteNonQueryAsync(ct) == 0) return null;

        var result = await dispatch(schedule, key, ignoreConcurrency, tx, ct);
        if (result.Status == ScheduleRunStatus.Dispatched &&
            string.IsNullOrWhiteSpace(result.TaskId) == string.IsNullOrWhiteSpace(result.WorkflowRunId))
            throw new InvalidOperationException("Dispatch requires exactly one task or workflow run ID.");

        await using var link = CreateCommand("""
            UPDATE automation_runs SET task_id = $task, workflow_run_id = $workflow, status = $status, error = $error
            WHERE id = $run
            """, tx, ("$task", result.TaskId), ("$workflow", result.WorkflowRunId), ("$status", (int)result.Status),
            ("$error", result.Error), ("$run", id.ToString("D")));
        await link.ExecuteNonQueryAsync(ct);
        return new(id, schedule.Id, key.FireTimeUtc, now, mode, result);
    }

    private DbCommand CreateCommand(string sql, DbTransaction? transaction, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
        return command;
    }

    private static string? FormatUtc(DateTimeOffset? value) =>
        value?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ReadTimestamp(DbDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : DateTimeOffset.Parse(
            reader.GetString(index), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
