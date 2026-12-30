using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services;

/// <summary>
/// Idempotently upgrades AppUsers fields that were added after the initial SQLite database was created.
/// EF EnsureCreated creates clean databases but does not add columns to existing tables.
/// </summary>
public static class AppUserSchemaBootstrapper
{
    private const string TableName = "AppUsers";
    private const string AvatarColumn = "Avatar";

    public static async Task EnsureCreatedAsync(
        PlatformDbContext db,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        if (!db.Database.IsSqlite())
            return;

        if (!await ColumnExistsAsync(db, TableName, "TokenVersion", ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync(
                """
                ALTER TABLE "AppUsers" ADD COLUMN "TokenVersion" TEXT NOT NULL DEFAULT '';
                UPDATE "AppUsers" SET "TokenVersion" = lower(hex(randomblob(16)));
                """, ct);
            await tx.CommitAsync(ct);
        }

        if (await ColumnExistsAsync(db, TableName, AvatarColumn, ct))
            return;

        await db.Database.ExecuteSqlRawAsync(
            """
            ALTER TABLE "AppUsers"
            ADD COLUMN "Avatar" TEXT NULL;
            """,
            ct);

        logger?.LogInformation(
            "[AppUserSchema] Added {Table}.{Column}",
            TableName,
            AvatarColumn);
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
