using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Files;

/// <summary>Idempotent SQLite schema bootstrap for versioned workspace artifacts.</summary>
public static class WorkspaceArtifactSchemaBootstrapper
{
    private static readonly string[] Ddl =
    [
        """
        CREATE TABLE IF NOT EXISTS workspace_artifact_versions (
            artifact_version_id TEXT NOT NULL PRIMARY KEY,
            workspace_id        TEXT NOT NULL,
            artifact_id         TEXT NOT NULL,
            version             TEXT NOT NULL,
            content_ref         TEXT NOT NULL,
            payload_hash        TEXT NOT NULL,
            created_at          TEXT NOT NULL
        );
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS ix_workspace_artifacts_identity ON workspace_artifact_versions(workspace_id, artifact_id, version);",
        """
        CREATE TABLE IF NOT EXISTS workspace_releases (
            release_id TEXT PRIMARY KEY NOT NULL, workspace_id TEXT NOT NULL, tag TEXT NOT NULL,
            title TEXT NOT NULL, notes_markdown TEXT NOT NULL, is_prerelease INTEGER NOT NULL,
            published_by TEXT, published_at_utc INTEGER
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ix_release_tag ON workspace_releases(workspace_id, tag);
        CREATE TABLE IF NOT EXISTS workspace_artifacts (
            artifact_id TEXT PRIMARY KEY NOT NULL, workspace_id TEXT NOT NULL, task_id TEXT, release_id TEXT,
            name TEXT NOT NULL, platform TEXT NOT NULL, version TEXT, commit_sha TEXT,
            size_bytes INTEGER NOT NULL, sha256 TEXT NOT NULL, content_type TEXT NOT NULL,
            storage_rel_path TEXT NOT NULL, channel TEXT NOT NULL, uploaded_by TEXT NOT NULL,
            created_at_utc INTEGER NOT NULL, expires_at_utc INTEGER
        );
        CREATE INDEX IF NOT EXISTS ix_artifact_list ON workspace_artifacts(workspace_id, created_at_utc);
        CREATE INDEX IF NOT EXISTS ix_artifact_release ON workspace_artifacts(workspace_id, release_id);
        CREATE TABLE IF NOT EXISTS workspace_artifact_share_links (
            share_id TEXT PRIMARY KEY NOT NULL, workspace_id TEXT NOT NULL, artifact_id TEXT NOT NULL,
            token_hash TEXT NOT NULL, max_downloads INTEGER, download_count INTEGER NOT NULL,
            expires_at_utc INTEGER NOT NULL, created_by TEXT NOT NULL, revoked_at_utc INTEGER
        );
        CREATE INDEX IF NOT EXISTS ix_artifact_links ON workspace_artifact_share_links(workspace_id, artifact_id);
        """,
    ];

    public static async Task EnsureCreatedAsync(PlatformDbContext db,
        Microsoft.Extensions.Logging.ILogger? logger = null, CancellationToken ct = default)
    {
        // The plugin ledger permits different versions of the same artifact_id. Keep those
        // identities and their outbox references intact before claiming the catalog table name.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await db.Database.SqlQueryRaw<int>(
                "SELECT 1 AS Value FROM pragma_table_info('workspace_artifacts') WHERE name='artifact_version_id'")
            .AnyAsync(ct))
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE workspace_artifacts RENAME TO workspace_artifact_versions", ct);
        foreach (var statement in Ddl)
        {
            logger?.LogDebug("Ensuring workspace artifact schema: {Statement}", statement);
            await db.Database.ExecuteSqlRawAsync(statement, ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct);
    }
}
