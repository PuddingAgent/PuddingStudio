using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// 工作项模块目录存储（单归属多级树，限深 <see cref="TaskModuleRules.MaxDepth"/> 层）。
/// 约束失败统一抛 <see cref="InvalidOperationException"/>（Message = 稳定错误码，见 <see cref="TaskModuleRules"/>）。
/// </summary>
public sealed class TaskModuleStore(
    IDbContextFactory<PlatformDbContext> dbFactory,
    TimeProvider timeProvider) : ITaskModuleStore
{
    public async Task<IReadOnlyList<TaskModule>> ListAsync(string workspaceId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entities = await db.TaskModules.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId)
            .ToListAsync(ct);
        // SQLite/EF Core 不支持 DateTimeOffset ORDER BY 翻译，确定性排序放到客户端。
        return entities
            .OrderBy(item => item.SortOrder)
            .ThenBy(item => item.CreatedAtUtc)
            .ThenBy(item => item.ModuleId, StringComparer.Ordinal)
            .Select(ToContract)
            .ToArray();
    }

    // 单归属要求覆盖全部写入范围。按每条路径的最长目录前缀计分，并列时留给用户选择。
    internal static async Task<string?> MatchAsync(PlatformDbContext db, string workspaceId,
        string[] paths, CancellationToken ct)
    {
        var modules = await db.TaskModules.AsNoTracking().Where(m => m.WorkspaceId == workspaceId)
            .Select(m => new { m.ModuleId, m.DefaultWriteScopesJson }).ToListAsync(ct);
        string? match = null;
        var best = -1;
        foreach (var module in modules)
        {
            var roots = new List<string>();
            foreach (var raw in DeserializeScopes(module.DefaultWriteScopesJson))
            {
                try { roots.Add(TaskWritePlans.Scope(raw)); }
                catch (TaskStoreException) { /* 历史模块允许自由文本，跳过不合法的目录。 */ }
            }
            var score = 0;
            foreach (var path in paths)
            {
                var depth = roots.Where(root => TaskWritePlans.Contains(root, path))
                    .Select(root => root == "." ? 0 : root.Count(ch => ch == '/') + 1)
                    .DefaultIfEmpty(-1).Max();
                if (depth < 0) { score = -1; break; }
                score += depth;
            }
            if (score < 0 || score < best) continue;
            match = score == best ? null : module.ModuleId;
            best = score;
        }
        return match;
    }

    public async Task<TaskModule?> GetAsync(string workspaceId, string moduleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskModules.AsNoTracking()
            .FirstOrDefaultAsync(item => item.WorkspaceId == workspaceId && item.ModuleId == moduleId, ct);
        return entity is null ? null : ToContract(entity);
    }

    public async Task<TaskModule> CreateAsync(
        string workspaceId,
        string name,
        string? parentModuleId = null,
        string? icon = null,
        long? sortOrder = null,
        IReadOnlyList<string>? defaultWriteScopes = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        var normalizedName = NormalizeName(name);
        var parentId = NormalizeOptionalId(parentModuleId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var all = await db.TaskModules.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId)
            .Select(item => new ModuleNode(item.ModuleId, item.ParentModuleId, item.SortOrder))
            .ToListAsync(ct);

        if (parentId is not null)
        {
            if (!all.Any(item => item.ModuleId == parentId))
            {
                throw new InvalidOperationException(TaskModuleRules.ParentNotFound);
            }

            var depth = DepthOf(all, parentId);
            if (depth + 1 > TaskModuleRules.MaxDepth)
            {
                throw new InvalidOperationException(TaskModuleRules.DepthExceeded);
            }
        }

        var nextOrder = sortOrder ?? (all
            .Where(item => item.ParentModuleId == parentId)
            .Select(item => item.SortOrder)
            .DefaultIfEmpty(0)
            .Max() + 1);

        var now = timeProvider.GetUtcNow();
        var entity = new WorkspaceTaskModuleEntity
        {
            ModuleId = Guid.NewGuid().ToString("N"),
            WorkspaceId = workspaceId,
            ParentModuleId = parentId,
            Name = normalizedName,
            Icon = NormalizeOptionalText(icon),
            SortOrder = nextOrder,
            DefaultWriteScopesJson = SerializeScopes(defaultWriteScopes),
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        db.TaskModules.Add(entity);
        await db.SaveChangesAsync(ct);
        return ToContract(entity);
    }

    public async Task<TaskModule> UpdateAsync(
        string workspaceId,
        string moduleId,
        string? name = null,
        string? icon = null,
        long? sortOrder = null,
        IReadOnlyList<string>? defaultWriteScopes = null,
        bool changeParent = false,
        string? parentModuleId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskModules
            .FirstOrDefaultAsync(item => item.WorkspaceId == workspaceId && item.ModuleId == moduleId, ct)
            ?? throw new InvalidOperationException(TaskModuleRules.NotFound);

        if (name is not null)
        {
            entity.Name = NormalizeName(name);
        }

        if (icon is not null)
        {
            entity.Icon = NormalizeOptionalText(icon);
        }

        if (sortOrder.HasValue)
        {
            entity.SortOrder = sortOrder.Value;
        }

        if (defaultWriteScopes is not null)
        {
            entity.DefaultWriteScopesJson = SerializeScopes(defaultWriteScopes);
        }

        if (changeParent)
        {
            var newParentId = NormalizeOptionalId(parentModuleId);
            if (newParentId is not null)
            {
                if (newParentId == moduleId)
                {
                    throw new InvalidOperationException(TaskModuleRules.Cycle);
                }

                var all = await db.TaskModules.AsNoTracking()
                    .Where(item => item.WorkspaceId == workspaceId)
                    .Select(item => new ModuleNode(item.ModuleId, item.ParentModuleId, item.SortOrder))
                    .ToListAsync(ct);
                if (!all.Any(item => item.ModuleId == newParentId))
                {
                    throw new InvalidOperationException(TaskModuleRules.ParentNotFound);
                }

                // 新父不能是自己的后代（沿新父向上回溯，撞到自己即成环）。
                if (IsAncestorOf(all, moduleId, newParentId))
                {
                    throw new InvalidOperationException(TaskModuleRules.Cycle);
                }

                // 子树整体下移：新父深度 + 1 + 自身子树高度 ≤ MaxDepth。
                var newParentDepth = DepthOf(all, newParentId);
                var subtreeHeight = SubtreeHeight(all, moduleId);
                if (newParentDepth + subtreeHeight > TaskModuleRules.MaxDepth)
                {
                    throw new InvalidOperationException(TaskModuleRules.DepthExceeded);
                }
            }

            entity.ParentModuleId = newParentId;
        }

        entity.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return ToContract(entity);
    }

    public async Task<bool> DeleteAsync(string workspaceId, string moduleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskModules
            .FirstOrDefaultAsync(item => item.WorkspaceId == workspaceId && item.ModuleId == moduleId, ct);
        if (entity is null)
        {
            return false;
        }

        var hasChildren = await db.TaskModules.AsNoTracking()
            .AnyAsync(item => item.WorkspaceId == workspaceId && item.ParentModuleId == moduleId, ct);
        if (hasChildren)
        {
            throw new InvalidOperationException(TaskModuleRules.HasChildren);
        }

        // 任务引用守卫（HasTasks）：workspace_tasks.module_id 已落地，有任务归属此模块时拒绝删除（不自动改挂）。
        var hasTasks = await db.WorkspaceTasks.AsNoTracking()
            .AnyAsync(item => item.WorkspaceId == workspaceId && item.ModuleId == moduleId, ct);
        if (hasTasks)
        {
            throw new InvalidOperationException(TaskModuleRules.HasTasks);
        }

        db.TaskModules.Remove(entity);
        return await db.SaveChangesAsync(ct) == 1;
    }

    private static TaskModule ToContract(WorkspaceTaskModuleEntity entity) => new()
    {
        ModuleId = entity.ModuleId,
        WorkspaceId = entity.WorkspaceId,
        ParentModuleId = entity.ParentModuleId,
        Name = entity.Name,
        Icon = entity.Icon,
        SortOrder = entity.SortOrder,
        DefaultWriteScopes = DeserializeScopes(entity.DefaultWriteScopesJson),
        CreatedAtUtc = entity.CreatedAtUtc,
        UpdatedAtUtc = entity.UpdatedAtUtc,
    };

    private static string NormalizeName(string name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException(TaskModuleRules.NameRequired);
        }

        if (trimmed.Length > TaskModuleRules.MaxNameLength)
        {
            throw new InvalidOperationException(TaskModuleRules.NameTooLong);
        }

        return trimmed;
    }

    private static string? NormalizeOptionalId(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeOptionalText(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string SerializeScopes(IReadOnlyList<string>? scopes)
    {
        if (scopes is null || scopes.Count == 0)
        {
            return "[]";
        }

        var normalized = scopes
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return JsonSerializer.Serialize(normalized);
    }

    private static IReadOnlyList<string> DeserializeScopes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed record ModuleNode(string ModuleId, string? ParentModuleId, long SortOrder);

    /// <summary>节点深度：根 = 1。用「沿父回溯」计数，防御性封顶防止损坏数据死循环。</summary>
    private static int DepthOf(IReadOnlyList<ModuleNode> nodes, string moduleId)
    {
        var parents = ToParentMap(nodes);
        var depth = 1;
        var cursor = moduleId;
        while (parents.TryGetValue(cursor, out var parent) && parent is not null && depth <= TaskModuleRules.MaxDepth + 1)
        {
            depth++;
            cursor = parent;
        }

        return depth;
    }

    private static bool IsAncestorOf(IReadOnlyList<ModuleNode> nodes, string candidateAncestorId, string nodeId)
    {
        var parents = ToParentMap(nodes);
        var cursor = nodeId;
        var guard = 0;
        while (cursor is not null && guard++ <= TaskModuleRules.MaxDepth + 1)
        {
            if (cursor == candidateAncestorId)
            {
                return true;
            }

            cursor = parents.TryGetValue(cursor, out var parent) ? parent : null;
        }

        return false;
    }

    /// <summary>以 nodeId 为根的子树高度（叶子 = 1）。</summary>
    private static int SubtreeHeight(IReadOnlyList<ModuleNode> nodes, string nodeId)
        => SubtreeHeight(ToChildrenMap(nodes), nodeId, 1);

    private static int SubtreeHeight(Dictionary<string, List<string>> children, string nodeId, int guard)
    {
        if (guard > TaskModuleRules.MaxDepth + 1 || !children.TryGetValue(nodeId, out var kids) || kids.Count == 0)
        {
            return 1;
        }

        return 1 + kids.Max(kid => SubtreeHeight(children, kid, guard + 1));
    }

    private static Dictionary<string, string?> ToParentMap(IReadOnlyList<ModuleNode> nodes)
    {
        var map = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            map[node.ModuleId] = node.ParentModuleId;
        }

        return map;
    }

    private static Dictionary<string, List<string>> ToChildrenMap(IReadOnlyList<ModuleNode> nodes)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (node.ParentModuleId is null)
            {
                continue;
            }

            if (!map.TryGetValue(node.ParentModuleId, out var list))
            {
                list = [];
                map[node.ParentModuleId] = list;
            }

            list.Add(node.ModuleId);
        }

        return map;
    }
}
