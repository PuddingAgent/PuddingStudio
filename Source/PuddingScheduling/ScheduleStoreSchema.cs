namespace PuddingScheduling;

/// <summary>
/// The DDL for the two automation tables, kept in the component rather than in the persistence
/// adapter or in a test fixture.
///
/// <para>
/// The reason is the same one that drove <see cref="ScheduleFireKey"/>: the unique index is the
/// only thing stopping a schedule from firing twice, so its definition must exist in exactly one
/// place. If the test declared its own CREATE TABLE, the test would keep passing while the shipped
/// schema dropped the constraint — the classic "the test proves the fixture, not the product" trap.
/// </para>
///
/// <para>
/// Timestamps are stored as ISO-8601 UTC text, matching how the rest of this codebase persists
/// <c>DateTimeOffset</c> in SQLite.
/// </para>
/// </summary>
public static class ScheduleStoreSchema
{
    /// <summary>Table holding schedule definitions.</summary>
    public const string SchedulesTable = "automation_schedules";

    /// <summary>Table holding one row per attempted firing; the unique index lives here.</summary>
    public const string RunsTable = "automation_runs";

    /// <summary>Name of the constraint that makes a firing unique. Asserted by name so a rename is a test failure.</summary>
    public const string FireUniquenessIndexName = "ux_automation_runs_fire";

    /// <summary>Creates the schedules table.</summary>
    public const string CreateSchedulesSql = """
        CREATE TABLE IF NOT EXISTS automation_schedules (
            id                 TEXT    NOT NULL PRIMARY KEY,
            name               TEXT    NOT NULL,
            cron_expression    TEXT    NOT NULL,
            time_zone_id       TEXT    NOT NULL,
            handler            TEXT    NOT NULL,
            payload_json       TEXT    NULL,
            catch_up_policy    INTEGER NOT NULL,
            is_enabled         INTEGER NOT NULL,
            next_run_at_utc    TEXT    NULL,
            last_run_at_utc    TEXT    NULL,
            last_fire_time_utc TEXT    NULL,
            revision           INTEGER NOT NULL DEFAULT 0,
            workspace_id       TEXT NOT NULL DEFAULT 'default',
            description        TEXT,
            concurrency_policy INTEGER NOT NULL DEFAULT 1,
            created_by         TEXT,
            updated_by         TEXT,
            created_at_utc     TEXT,
            updated_at_utc     TEXT
        );
        """;

    /// <summary>
    /// SQLite gives inline constraints generated index names. Create the named index explicitly
    /// so the same initialization also enforces uniqueness on a pre-existing table.
    /// </summary>
    public const string CreateRunsSql = """
        CREATE TABLE IF NOT EXISTS automation_runs (
            id                      TEXT    NOT NULL PRIMARY KEY,
            schedule_id             TEXT    NOT NULL,
            scheduled_fire_time_utc TEXT    NOT NULL,
            task_id                 TEXT    NULL,
            started_at_utc          TEXT    NOT NULL,
            status                  INTEGER NOT NULL,
            error                   TEXT    NULL,
            trigger_mode            INTEGER NOT NULL DEFAULT 0,
            workflow_run_id         TEXT,
            workspace_id            TEXT    NOT NULL DEFAULT 'default'
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_automation_runs_fire
            ON automation_runs (schedule_id, scheduled_fire_time_utc);
        """;

    private const string CreateDueIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_automation_schedules_due ON automation_schedules (next_run_at_utc, id)
        WHERE is_enabled = 1 AND next_run_at_utc IS NOT NULL;
        """;

    internal static readonly (string Table, string Column, string Type)[] Additions =
    [
        (SchedulesTable, "workspace_id", "TEXT NOT NULL DEFAULT 'default'"),
        (SchedulesTable, "description", "TEXT"),
        (SchedulesTable, "concurrency_policy", "INTEGER NOT NULL DEFAULT 1"),
        (SchedulesTable, "created_by", "TEXT"),
        (SchedulesTable, "updated_by", "TEXT"),
        (SchedulesTable, "created_at_utc", "TEXT"),
        (SchedulesTable, "updated_at_utc", "TEXT"),
        (RunsTable, "trigger_mode", "INTEGER NOT NULL DEFAULT 0"),
        (RunsTable, "workflow_run_id", "TEXT"),
        (RunsTable, "workspace_id", "TEXT NOT NULL DEFAULT 'default'")
    ];

    internal const string WorkspaceIndex = """
        CREATE INDEX IF NOT EXISTS ix_automation_schedules_workspace ON automation_schedules (workspace_id, is_enabled);
        CREATE INDEX IF NOT EXISTS ix_automation_runs_recent ON automation_runs (schedule_id, started_at_utc DESC);
        """;

    /// <summary>Every statement needed to bring an empty database to the current schema.</summary>
    public static IReadOnlyList<string> All { get; } = new[] { CreateSchedulesSql, CreateRunsSql, CreateDueIndexSql, WorkspaceIndex };
}
