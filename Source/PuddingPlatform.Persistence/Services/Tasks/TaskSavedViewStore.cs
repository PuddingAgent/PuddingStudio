using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// 用户收藏的自定义任务组合筛选视图存储。
/// 约束失败统一抛 <see cref="InvalidOperationException"/>（Message = 稳定错误码，见 <see cref="TaskSavedViewRules"/>）。
/// </summary>
public sealed class TaskSavedViewStore(
    IDbContextFactory<PlatformDbContext> dbFactory,
    TimeProvider timeProvider) : ITaskSavedViewStore
{
    public async Task<IReadOnlyList<TaskSavedView>> ListAsync(
        string workspaceId,
        string ownerId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        var normalizedOwner = NormalizeOwner(ownerId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entities = await db.TaskSavedViews.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && item.OwnerId == normalizedOwner)
            .ToListAsync(ct);
        // SQLite/EF Core 不支持 DateTimeOffset ORDER BY 翻译，确定性排序放到客户端。
        return Sort(entities).Select(ToContract).ToArray();
    }

    public async Task<TaskSavedView?> GetAsync(
        string workspaceId,
        string viewId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(viewId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskSavedViews.AsNoTracking()
            .FirstOrDefaultAsync(
                item => item.WorkspaceId == workspaceId && item.ViewId == viewId,
                ct);
        return entity is null ? null : ToContract(entity);
    }

    public async Task<TaskSavedView> CreateAsync(
        string workspaceId,
        string ownerId,
        string name,
        string filterJson,
        long? sortOrder = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        var normalizedOwner = NormalizeOwner(ownerId);
        var normalizedName = NormalizeName(name);
        var normalizedFilter = NormalizeFilter(filterJson);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.TaskSavedViews.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && item.OwnerId == normalizedOwner)
            .Select(item => new { item.Name, item.SortOrder })
            .ToListAsync(ct);

        if (existing.Any(item => string.Equals(item.Name, normalizedName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(TaskSavedViewRules.NameDuplicate);
        }

        var nextOrder = sortOrder ?? (existing
            .Select(item => item.SortOrder)
            .DefaultIfEmpty(0)
            .Max() + 1);

        var now = timeProvider.GetUtcNow();
        var entity = new WorkspaceTaskSavedViewEntity
        {
            ViewId = Guid.NewGuid().ToString("N"),
            WorkspaceId = workspaceId,
            OwnerId = normalizedOwner,
            Name = normalizedName,
            FilterJson = normalizedFilter,
            SortOrder = nextOrder,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        db.TaskSavedViews.Add(entity);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            throw new InvalidOperationException(TaskSavedViewRules.NameDuplicate, ex);
        }
        return ToContract(entity);
    }

    public async Task<TaskSavedView> UpdateAsync(
        string workspaceId,
        string viewId,
        string? name = null,
        string? filterJson = null,
        long? sortOrder = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(viewId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskSavedViews
            .FirstOrDefaultAsync(
                item => item.WorkspaceId == workspaceId && item.ViewId == viewId,
                ct)
            ?? throw new InvalidOperationException(TaskSavedViewRules.NotFound);

        if (name is not null)
        {
            var normalizedName = NormalizeName(name);
            var others = await db.TaskSavedViews.AsNoTracking()
                .Where(item => item.WorkspaceId == workspaceId
                    && item.OwnerId == entity.OwnerId
                    && item.ViewId != viewId)
                .Select(item => item.Name)
                .ToListAsync(ct);
            if (others.Any(item => string.Equals(item, normalizedName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(TaskSavedViewRules.NameDuplicate);
            }

            entity.Name = normalizedName;
        }

        if (filterJson is not null)
        {
            entity.FilterJson = NormalizeFilter(filterJson);
        }

        if (sortOrder.HasValue)
        {
            entity.SortOrder = sortOrder.Value;
        }

        entity.UpdatedAtUtc = timeProvider.GetUtcNow();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            throw new InvalidOperationException(TaskSavedViewRules.NameDuplicate, ex);
        }
        return ToContract(entity);
    }

    public async Task<bool> DeleteAsync(
        string workspaceId,
        string viewId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(viewId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskSavedViews
            .FirstOrDefaultAsync(
                item => item.WorkspaceId == workspaceId && item.ViewId == viewId,
                ct);
        if (entity is null)
        {
            return false;
        }

        db.TaskSavedViews.Remove(entity);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
        => ex.InnerException is SqliteException { SqliteErrorCode: 19 } sqliteEx
           && sqliteEx.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<WorkspaceTaskSavedViewEntity> Sort(
        IEnumerable<WorkspaceTaskSavedViewEntity> entities)
        => entities
            .OrderBy(item => item.SortOrder)
            .ThenBy(item => item.CreatedAtUtc)
            .ThenBy(item => item.ViewId, StringComparer.Ordinal);

    private static TaskSavedView ToContract(WorkspaceTaskSavedViewEntity entity) => new()
    {
        ViewId = entity.ViewId,
        WorkspaceId = entity.WorkspaceId,
        OwnerId = entity.OwnerId,
        Name = entity.Name,
        FilterJson = entity.FilterJson,
        SortOrder = entity.SortOrder,
        CreatedAtUtc = entity.CreatedAtUtc,
        UpdatedAtUtc = entity.UpdatedAtUtc,
    };

    private static string NormalizeOwner(string? ownerId)
    {
        var trimmed = ownerId?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException(TaskSavedViewRules.OwnerRequired);
        }

        if (trimmed.Length > TaskSavedViewRules.MaxOwnerIdLength)
        {
            throw new InvalidOperationException(TaskSavedViewRules.OwnerTooLong);
        }

        return trimmed;
    }

    private static string NormalizeName(string? name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException(TaskSavedViewRules.NameRequired);
        }

        if (trimmed.Length > TaskSavedViewRules.MaxNameLength)
        {
            throw new InvalidOperationException(TaskSavedViewRules.NameTooLong);
        }

        return trimmed;
    }

    private static string NormalizeFilter(string? filterJson)
    {
        var trimmed = filterJson?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException(TaskSavedViewRules.FilterRequired);
        }

        if (trimmed.Length > TaskSavedViewRules.MaxFilterJsonLength)
        {
            throw new InvalidOperationException(TaskSavedViewRules.FilterTooLong);
        }

        try
        {
            using var _ = JsonDocument.Parse(trimmed);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(TaskSavedViewRules.FilterInvalidJson);
        }

        return trimmed;
    }
}
