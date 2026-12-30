using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Models;

public static class WorkspaceModelPoolSchemaBootstrapper
{
    public static async Task EnsureCreatedAsync(PlatformDbContext db, ILogger logger, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS workspace_model_pools (
                workspace_id TEXT NOT NULL,
                pool_id TEXT NOT NULL,
                definition_json TEXT NOT NULL,
                version INTEGER NOT NULL CHECK (version > 0),
                updated_at_utc TEXT NOT NULL,
                PRIMARY KEY (workspace_id, pool_id)
            );
            """, ct);
        logger.LogDebug("Workspace model pools schema ready");
    }
}
