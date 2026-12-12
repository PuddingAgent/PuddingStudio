using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services;

/// <summary>
/// Idempotently upgrades the durable ChatMessages schema for existing SQLite databases
/// (ADR-077 content_parts_json)。EF EnsureCreated 只覆盖全新库；本 bootstrap 覆盖已有库。
/// </summary>
public static class ChatMessageSchemaBootstrapper
{
    private const string TableName = "ChatMessages";
    private const string ContentPartsJsonColumn = "content_parts_json";

    public static async Task EnsureCreatedAsync(
        PlatformDbContext db,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        if (!db.Database.IsSqlite())
            return;

        if (!await ColumnExistsAsync(db, TableName, ContentPartsJsonColumn, ct))
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                ALTER TABLE "ChatMessages"
                ADD COLUMN "content_parts_json" TEXT NULL;
                """,
                ct);

            logger?.LogInformation(
                "[ChatMessageSchema] Added {Table}.{Column}",
                TableName,
                ContentPartsJsonColumn);
        }

        // Workspace history is ordered across all agents. The per-agent index cannot
        // serve that order or stop after the most recent page of matches.
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE INDEX IF NOT EXISTS "IX_ChatMessages_WorkspaceId_CreatedAt"
                ON "ChatMessages" ("WorkspaceId", "CreatedAt");
            """, ct);

        // Keep only the latest change per message, never a second copy of the body.
        // Install the initial inventory and triggers atomically before accepting writes.
        if (await ColumnExistsAsync(db, "ChatMessageIndexChanges", "Revision", ct)) return;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE ChatMessageIndexChanges (
                Revision INTEGER PRIMARY KEY AUTOINCREMENT,
                WorkspaceId TEXT NOT NULL, MessageId INTEGER NOT NULL,
                UNIQUE (WorkspaceId, MessageId)
            );
            CREATE INDEX IX_MessageChanges_Workspace_Revision ON ChatMessageIndexChanges(WorkspaceId, Revision);
            INSERT INTO ChatMessageIndexChanges (WorkspaceId, MessageId)
                SELECT WorkspaceId, Id FROM ChatMessages;
            CREATE TRIGGER chat_search_insert AFTER INSERT ON ChatMessages BEGIN
                INSERT INTO ChatMessageIndexChanges (WorkspaceId, MessageId) VALUES (new.WorkspaceId, new.Id)
                ON CONFLICT(WorkspaceId, MessageId) DO UPDATE SET Revision = excluded.Revision;
            END;
            CREATE TRIGGER chat_search_update AFTER UPDATE OF Content, Role, CreatedAt, WorkspaceId ON ChatMessages BEGIN
                INSERT INTO ChatMessageIndexChanges (WorkspaceId, MessageId) VALUES (new.WorkspaceId, new.Id)
                ON CONFLICT(WorkspaceId, MessageId) DO UPDATE SET Revision = excluded.Revision;
                INSERT INTO ChatMessageIndexChanges (WorkspaceId, MessageId)
                SELECT old.WorkspaceId, old.Id WHERE old.WorkspaceId != new.WorkspaceId
                ON CONFLICT(WorkspaceId, MessageId) DO UPDATE SET Revision = excluded.Revision;
            END;
            CREATE TRIGGER chat_search_delete AFTER DELETE ON ChatMessages BEGIN
                INSERT INTO ChatMessageIndexChanges (WorkspaceId, MessageId) VALUES (old.WorkspaceId, old.Id)
                ON CONFLICT(WorkspaceId, MessageId) DO UPDATE SET Revision = excluded.Revision;
            END;
            """, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task<bool> ColumnExistsAsync(
        PlatformDbContext db,
        string tableName,
        string columnName,
        CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        // EF does not open the connection for raw ADO.NET commands; opening it
        // here on demand keeps the bootstrap usable before any EF query ran.
        var openedConnection = connection.State != System.Data.ConnectionState.Open;
        if (openedConnection)
            await connection.OpenAsync(ct);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                SELECT COUNT(1) FROM pragma_table_info(@tableName)
                WHERE name = @columnName;
                """;
            var tableNameParam = command.CreateParameter();
            tableNameParam.ParameterName = "@tableName";
            tableNameParam.Value = tableName;
            command.Parameters.Add(tableNameParam);
            var columnNameParam = command.CreateParameter();
            columnNameParam.ParameterName = "@columnName";
            columnNameParam.Value = columnName;
            command.Parameters.Add(columnNameParam);

            var result = await command.ExecuteScalarAsync(ct);
            return result is not null && Convert.ToInt64(result) > 0;
        }
        finally
        {
            if (openedConnection)
                await connection.CloseAsync();
        }
    }
}
