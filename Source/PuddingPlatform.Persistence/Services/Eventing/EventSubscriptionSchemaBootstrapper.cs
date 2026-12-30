using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Eventing;

/// <summary>PA-07A S5 idempotent SQLite schema bootstrap for subscriptions and their checkpoint/deliveries.</summary>
public static class EventSubscriptionSchemaBootstrapper
{
    private static readonly string[] Ddl =
    [
        """
        CREATE TABLE IF NOT EXISTS agent_event_subscriptions(
            id TEXT PRIMARY KEY, workspace TEXT NOT NULL, agent TEXT NOT NULL, pattern TEXT NOT NULL,
            filter TEXT, created INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_agent_subscriptions ON agent_event_subscriptions(workspace,agent);
        CREATE TABLE IF NOT EXISTS event_subscriptions (
            subscription_id   TEXT    NOT NULL PRIMARY KEY,
            plugin_id         TEXT    NOT NULL,
            generation        INTEGER NOT NULL,
            workspace_id      TEXT    NOT NULL,
            kinds             TEXT    NOT NULL,
            cursor_sequence   INTEGER NOT NULL DEFAULT 0,
            scanned_through_sequence INTEGER NOT NULL DEFAULT 0,
            revision          INTEGER NOT NULL DEFAULT 0,
            created_at        TEXT    NOT NULL,
            cancelled         INTEGER NOT NULL DEFAULT 0
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS event_deliveries (
            delivery_id       TEXT    NOT NULL PRIMARY KEY,
            subscription_id   TEXT    NOT NULL,
            event_id          TEXT    NOT NULL,
            event_sequence    INTEGER NOT NULL,
            envelope_json     TEXT    NOT NULL,
            attempt           INTEGER NOT NULL DEFAULT 0,
            claimed_at        TEXT    NOT NULL,
            failure_code      TEXT,
            dead_lettered     INTEGER NOT NULL DEFAULT 0,
            lease_owner_id    TEXT,
            lease_until_unix_ms INTEGER
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS event_outbox (
            event_id          TEXT    NOT NULL PRIMARY KEY,
            stream_id         TEXT    NOT NULL,
            sequence          INTEGER NOT NULL,
            kind              TEXT    NOT NULL,
            schema_version    INTEGER NOT NULL,
            occurred_at       TEXT    NOT NULL,
            occurred_at_ms    INTEGER NOT NULL,
            workspace_id      TEXT    NOT NULL,
            payload_ref       TEXT    NOT NULL,
            payload_hash      TEXT    NOT NULL,
            payload_json      TEXT,
            trigger_depth     INTEGER NOT NULL DEFAULT 0,
            producer          TEXT    NOT NULL,
            causation_id      TEXT,
            correlation_id    TEXT,
            business_ref      TEXT,
            published         INTEGER NOT NULL DEFAULT 0
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS event_consumer_cursors (
            consumer_id TEXT NOT NULL, workspace_id TEXT NOT NULL,
            cursor_sequence INTEGER NOT NULL, revision INTEGER NOT NULL, updated_at_ms INTEGER NOT NULL,
            PRIMARY KEY(consumer_id, workspace_id)
        );
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS UX_event_outbox_stream_sequence ON event_outbox(stream_id, sequence);",
        "CREATE UNIQUE INDEX IF NOT EXISTS UX_event_deliveries_sub_event ON event_deliveries(subscription_id, event_id);",
        "CREATE INDEX IF NOT EXISTS IX_event_deliveries_sub ON event_deliveries(subscription_id, event_sequence);",
        "CREATE INDEX IF NOT EXISTS IX_event_subscriptions_ws ON event_subscriptions(workspace_id);",
    ];

    public static async Task EnsureCreatedAsync(PlatformDbContext db, ILogger? logger, CancellationToken ct = default)
    {
        foreach (var ddl in Ddl)
            await db.Database.ExecuteSqlRawAsync(ddl, ct).ConfigureAwait(false);
        var columns = await db.Database.SqlQueryRaw<string>(
            "SELECT name AS Value FROM pragma_table_info('event_outbox')").ToListAsync(ct);
        if (!columns.Contains("payload_json"))
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE event_outbox ADD COLUMN payload_json TEXT", ct);
        if (!columns.Contains("trigger_depth"))
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE event_outbox ADD COLUMN trigger_depth INTEGER NOT NULL DEFAULT 0", ct);
        if (columns.Contains("business_ref") && columns.Contains("workspace_id") &&
            columns.Contains("payload_ref") && columns.Contains("kind"))
            await db.Database.ExecuteSqlRawAsync("""
                CREATE INDEX IF NOT EXISTS IX_event_outbox_crew_spawn ON event_outbox(workspace_id,business_ref,payload_ref) WHERE kind='agent.spawned';
                CREATE INDEX IF NOT EXISTS IX_event_outbox_crew_reclaim ON event_outbox(workspace_id,business_ref,payload_ref) WHERE kind='agent.reclaimed';
                CREATE INDEX IF NOT EXISTS IX_event_outbox_task_sequence ON event_outbox(stream_id,business_ref,sequence);
                """, ct);
        var subscriptions = await db.Database.SqlQueryRaw<string>(
            "SELECT name AS Value FROM pragma_table_info('agent_event_subscriptions')").ToListAsync(ct);
        if (!subscriptions.Contains("bound_task_id"))
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE agent_event_subscriptions ADD COLUMN bound_task_id TEXT", ct);
        if (!subscriptions.Contains("cursor_sequence"))
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE agent_event_subscriptions ADD COLUMN cursor_sequence INTEGER NOT NULL DEFAULT 0", ct);
        if (!subscriptions.Contains("coalesce_window_ms"))
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE agent_event_subscriptions ADD COLUMN coalesce_window_ms INTEGER NOT NULL DEFAULT 5000", ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_task_subscription
                ON agent_event_subscriptions(workspace,bound_task_id,agent) WHERE bound_task_id IS NOT NULL;
            """, ct);
        logger?.LogInformation("PA-07A subscription schema bootstrap completed ({Count} statements).", Ddl.Length);
    }
}
