using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Models;

/// <summary>One row per workspace definition. Removing a row also restores inheritance for a global ID.</summary>
public sealed class WorkspaceModelPoolStore(IDbContextFactory<PlatformDbContext> databases, IUnifiedModelCatalog catalog)
{
    private sealed record WorkspaceModelPoolRow(string PoolId, string Definition, long Version, DateTimeOffset UpdatedAtUtc);

    public async Task<IReadOnlyList<ModelPool>> ListAsync(string workspaceId, CancellationToken ct = default)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        var rows = await db.Database.SqlQuery<WorkspaceModelPoolRow>($"""
            SELECT pool_id AS PoolId, definition_json AS Definition, version AS Version, updated_at_utc AS UpdatedAtUtc
            FROM workspace_model_pools WHERE workspace_id = {workspaceId} ORDER BY pool_id
            """).ToListAsync(ct);
        return rows.Select(row =>
        {
            var pool = JsonSerializer.Deserialize<ModelPool>(row.Definition, JsonSerializerOptions.Web);
            if (pool == null || pool.PoolId != row.PoolId || pool.Scope != "workspace" || pool.IsSystem)
                throw new InvalidDataException();
            ModelPoolRules.Validate(pool);
            return pool with { Version = row.Version, UpdatedAtUtc = row.UpdatedAtUtc };
        }).ToArray();
    }

    // POST (id null, version 0) creates either a local pool or an override. PUT requires the current row version.
    public async Task<ModelPool> SaveAsync(string workspaceId, string? id, ModelPool input, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || (id == null ? input.Version != 0 :
            id != input.PoolId || input.Version <= 0 || input.Version == long.MaxValue))
            throw new ModelConfigException("请检查工作区、模型池标识和当前版本。");
        var pool = input with { Scope = "workspace", IsSystem = false, Version = 0, UpdatedAtUtc = null };
        ModelPoolRules.Validate(pool, await catalog.ListAsync(ct));
        var json = JsonSerializer.Serialize(pool, JsonSerializerOptions.Web);
        var now = DateTimeOffset.UtcNow;
        await using var db = await databases.CreateDbContextAsync(ct);
        var changed = id == null
            ? await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO workspace_model_pools (workspace_id, pool_id, definition_json, version, updated_at_utc)
                VALUES ({workspaceId}, {pool.PoolId}, {json}, 1, {now})
                ON CONFLICT(workspace_id, pool_id) DO NOTHING
                """, ct)
            : await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE workspace_model_pools SET definition_json = {json}, version = version + 1, updated_at_utc = {now}
                WHERE workspace_id = {workspaceId} AND pool_id = {id} AND version = {input.Version}
                """, ct);
        if (changed != 1) throw new ModelConfigConflictException();
        return pool with { Version = input.Version + 1, UpdatedAtUtc = now };
    }

    public async Task DeleteAsync(string workspaceId, string id, long expectedVersion, CancellationToken ct = default)
    {
        if (expectedVersion <= 0) throw new ModelConfigException("请选择当前工作区的模型池版本。");
        await using var db = await databases.CreateDbContextAsync(ct);
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM workspace_model_pools
            WHERE workspace_id = {workspaceId} AND pool_id = {id} AND version = {expectedVersion}
            """, ct);
        if (changed != 1) throw new ModelConfigConflictException();
    }
}

public sealed class ModelPoolResolver(GlobalModelPoolService global, WorkspaceModelPoolStore local,
    IUnifiedModelCatalog catalog) : IModelPoolResolver
{
    public async Task<IReadOnlyList<ModelPool>> ListAsync(string workspaceId, CancellationToken ct = default) =>
        ModelPoolRules.Merge(await global.ListAsync(ct), await local.ListAsync(workspaceId, ct));

    public async Task<ResolvedModelPool?> ResolveAsync(string workspaceId, string poolId, CancellationToken ct = default)
    {
        var pool = (await ListAsync(workspaceId, ct)).SingleOrDefault(p => p.PoolId == poolId);
        return pool == null ? null : ModelPoolRules.Expand(pool, await catalog.ListAsync(ct));
    }
}
