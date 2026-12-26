using PuddingCode.Configuration;

namespace PuddingPlatform.Services.Models;

public sealed class GlobalModelPoolService(PuddingDataPaths paths, IUnifiedModelCatalog catalog)
{
    private readonly ModelConfigFile<ModelPoolsConfig> file = new(paths.SystemConfigFile("model.pools.json"),
        ModelPoolRules.Defaults, config =>
        {
            if (config.Pools == null) throw new InvalidDataException();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var reserved = ModelPoolRules.Defaults().Pools.Select(p => p.PoolId).ToHashSet(StringComparer.Ordinal);
            foreach (var pool in config.Pools)
            {
                if (pool == null || pool.Scope != "global" || pool.Version != 0 || !ids.Add(pool.PoolId) ||
                    pool.IsSystem != reserved.Contains(pool.PoolId)) throw new InvalidDataException();
                ModelPoolRules.Validate(pool);
            }
            if (!reserved.IsSubsetOf(ids)) throw new InvalidDataException();
        });

    public async Task<IReadOnlyList<ModelPool>> ListAsync(CancellationToken ct = default) =>
        (await file.ReadAsync(ct)).Pools;

    public async Task<ModelPool> SaveAsync(string? id, ModelPool input, CancellationToken ct = default)
    {
        if (id != null && id != input.PoolId) throw new ModelConfigException("模型池标识不可修改。");
        var pool = input with { Scope = "global", IsSystem = false, Version = 0, UpdatedAtUtc = null };
        ModelPoolRules.Validate(pool, await catalog.ListAsync(ct));
        await file.AccessAsync(config =>
        {
            var index = config.Pools.FindIndex(x => x.PoolId == pool.PoolId);
            if (id == null)
            {
                if (index >= 0) throw new ModelConfigConflictException();
                config.Pools.Add(pool);
            }
            else
            {
                if (index < 0) throw new KeyNotFoundException();
                pool = pool with { IsSystem = config.Pools[index].IsSystem };
                config.Pools[index] = pool;
            }
        }, ct);
        return pool;
    }

    public Task DeleteAsync(string id, CancellationToken ct = default) =>
        file.AccessAsync(config =>
        {
            var pool = config.Pools.SingleOrDefault(x => x.PoolId == id) ?? throw new KeyNotFoundException();
            if (pool.IsSystem) throw new ModelConfigException("系统默认池不可删除，可以将它停用。");
            config.Pools.Remove(pool);
        }, ct);
}
