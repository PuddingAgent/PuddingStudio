using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services;

/// <summary>
/// 幂等升级 Workspaces 表在存量 SQLite 数据库中新增的列（如 ProjectBasePath）。
/// 运行期仅执行 EnsureCreatedAsync 而不执行 MigrateAsync，因此必须通过此引导器
/// 在启动时以 PRAGMA table_info + ALTER TABLE 安全补列，避免存量库启动报错。
/// </summary>
public static class WorkspaceSchemaBootstrapper
{
    private const string TableName = "Workspaces";
    private const string ProjectBasePathColumn = "ProjectBasePath";

    public static async Task EnsureCreatedAsync(
        PlatformDbContext db,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        if (!db.Database.IsSqlite())
            return;

        await EnsureColumnAsync(db, ct);
        if (!await TableExistsAsync(db, TableName, ct))
            return;

        // EnsureCreated skips new tables on existing workspaces.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS AgentFolders (
                WorkspaceId TEXT NOT NULL REFERENCES Workspaces(WorkspaceId) ON DELETE CASCADE,
                Id TEXT NOT NULL, ParentId TEXT, Name TEXT NOT NULL, SortOrder INTEGER NOT NULL,
                PRIMARY KEY (WorkspaceId, Id),
                FOREIGN KEY (WorkspaceId, ParentId) REFERENCES AgentFolders(WorkspaceId, Id)
            );
            CREATE INDEX IF NOT EXISTS IX_AgentFolders_WorkspaceId_ParentId ON AgentFolders(WorkspaceId, ParentId);
            CREATE TABLE IF NOT EXISTS AgentFolderMembers (
                WorkspaceId TEXT NOT NULL, AgentId TEXT NOT NULL, FolderId TEXT NOT NULL,
                PRIMARY KEY (WorkspaceId, AgentId),
                FOREIGN KEY (WorkspaceId, FolderId) REFERENCES AgentFolders(WorkspaceId, Id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_AgentFolderMembers_WorkspaceId_FolderId ON AgentFolderMembers(WorkspaceId, FolderId);
            """, ct);

        if (!await ColumnExistsAsync(db, TableName, ProjectBasePathColumn, ct))
        {
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "Workspaces" ADD COLUMN "ProjectBasePath" TEXT NULL;""", ct);
            logger?.LogInformation("[WorkspaceSchema] Added {Table}.{Column}", TableName, ProjectBasePathColumn);
        }

        if (!await ColumnExistsAsync(db, TableName, nameof(Data.Entities.WorkspaceEntity.CompanySharingEnabled), ct))
        {
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "Workspaces" ADD COLUMN "CompanySharingEnabled" INTEGER NOT NULL DEFAULT 0;""", ct);
            logger?.LogInformation("[WorkspaceSchema] Added {Table}.CompanySharingEnabled", TableName);
        }
    }

    private static async Task EnsureColumnAsync(DbContext db, CancellationToken ct)
    {
        if (await TableExistsAsync(db, "WorkspaceMembers", ct) &&
            !await ColumnExistsAsync(db, "WorkspaceMembers", "role", ct))
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "WorkspaceMembers" ADD COLUMN "role" TEXT NOT NULL DEFAULT '';""", ct);
    }

    private static async Task<bool> TableExistsAsync(
        DbContext db,
        string tableName,
        CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
            await connection.OpenAsync(ct);

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
            var param = command.CreateParameter();
            param.ParameterName = "$name";
            param.Value = tableName;
            command.Parameters.Add(param);

            var result = await command.ExecuteScalarAsync(ct);
            return result is not null && result != DBNull.Value;
        }
        finally
        {
            if (shouldClose)
                await connection.CloseAsync();
        }
    }

    private static async Task<bool> ColumnExistsAsync(
        DbContext db,
        string tableName,
        string columnName,
        CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
            await connection.OpenAsync(ct);

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info({QuoteIdentifier(tableName)});";
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.FieldCount > 1
                    && string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            if (shouldClose)
                await connection.CloseAsync();
        }
    }

    private static string QuoteIdentifier(string identifier)
        => $"\"{identifier.Replace("\"", "\"\"")}\"";
}
