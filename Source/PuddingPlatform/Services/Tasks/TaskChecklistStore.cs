using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// 工作项结构化验收清单存储（逐条可勾验、可绑定实证）。
/// 约束失败统一抛 <see cref="InvalidOperationException"/>（Message = 稳定错误码，见 <see cref="TaskChecklistRules"/>）。
/// </summary>
public sealed class TaskChecklistStore(
    IDbContextFactory<PlatformDbContext> dbFactory,
    TimeProvider timeProvider) : ITaskChecklistStore
{
    public async Task<IReadOnlyList<TaskChecklistItem>> ListAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entities = await db.TaskChecklistItems.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && item.TaskId == taskId)
            .ToListAsync(ct);
        return Sort(entities).Select(ToContract).ToArray();
    }

    public async Task<TaskChecklistItem> CreateAsync(
        string workspaceId,
        string taskId,
        string title,
        string? checkKind = null,
        long? sortOrder = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        var normalizedTitle = NormalizeTitle(title);
        var kind = NormalizeKind(checkKind);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await EnsureTaskExistsAsync(db, workspaceId, taskId, ct);

        var existing = await db.TaskChecklistItems.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && item.TaskId == taskId)
            .Select(item => item.SortOrder)
            .ToListAsync(ct);
        var nextOrder = sortOrder ?? (existing.DefaultIfEmpty(0).Max() + 1);

        var now = timeProvider.GetUtcNow();
        var entity = new WorkspaceTaskChecklistItemEntity
        {
            ItemId = Guid.NewGuid().ToString("N"),
            WorkspaceId = workspaceId,
            TaskId = taskId,
            SortOrder = nextOrder,
            Title = normalizedTitle,
            CheckKind = kind,
            Status = TaskChecklistRules.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        db.TaskChecklistItems.Add(entity);
        await db.SaveChangesAsync(ct);
        return ToContract(entity);
    }

    public async Task<TaskChecklistItem> UpdateAsync(
        string workspaceId,
        string taskId,
        string itemId,
        string? title = null,
        string? checkKind = null,
        long? sortOrder = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await FindItemAsync(db, workspaceId, taskId, itemId, ct);

        if (title is not null)
        {
            entity.Title = NormalizeTitle(title);
        }

        if (checkKind is not null)
        {
            entity.CheckKind = NormalizeKind(checkKind);
        }

        if (sortOrder.HasValue)
        {
            entity.SortOrder = sortOrder.Value;
        }

        entity.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return ToContract(entity);
    }

    public async Task<bool> DeleteAsync(
        string workspaceId,
        string taskId,
        string itemId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskChecklistItems
            .FirstOrDefaultAsync(
                item => item.WorkspaceId == workspaceId && item.TaskId == taskId && item.ItemId == itemId,
                ct);
        if (entity is null)
        {
            return false;
        }

        db.TaskChecklistItems.Remove(entity);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<TaskChecklistItem> SetStatusAsync(
        string workspaceId,
        string taskId,
        string itemId,
        string status,
        string? evidenceRef = null,
        string? verifiedBy = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        var normalizedStatus = (status ?? string.Empty).Trim().ToLowerInvariant();
        if (!TaskChecklistRules.IsAllowedStatus(normalizedStatus))
        {
            throw new InvalidOperationException(TaskChecklistRules.StatusInvalid);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await FindItemAsync(db, workspaceId, taskId, itemId, ct);
        var now = timeProvider.GetUtcNow();

        entity.Status = normalizedStatus;
        if (normalizedStatus == TaskChecklistRules.Pending)
        {
            entity.EvidenceRef = null;
            entity.VerifiedBy = null;
            entity.VerifiedAtUtc = null;
        }
        else
        {
            if (evidenceRef is not null)
            {
                entity.EvidenceRef = evidenceRef.Trim();
            }

            if (verifiedBy is not null)
            {
                entity.VerifiedBy = verifiedBy.Trim();
            }

            entity.VerifiedAtUtc = now;
        }

        entity.UpdatedAtUtc = now;
        await db.SaveChangesAsync(ct);
        return ToContract(entity);
    }

    public async Task<IReadOnlyList<TaskChecklistItem>> SeedDefaultsAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var kind = await db.WorkspaceTasks.AsNoTracking()
            .Where(task => task.WorkspaceId == workspaceId && task.TaskId == taskId)
            .Select(task => task.WorkItemKind)
            .FirstOrDefaultAsync(ct);
        if (kind is null)
        {
            throw new InvalidOperationException(TaskChecklistRules.TaskNotFound);
        }

        var existing = await db.TaskChecklistItems
            .Where(item => item.WorkspaceId == workspaceId && item.TaskId == taskId)
            .ToListAsync(ct);
        if (existing.Count > 0)
        {
            return Sort(existing).Select(ToContract).ToArray();
        }

        var now = timeProvider.GetUtcNow();
        var templates = TaskChecklistRules.DefaultTemplatesFor(kind);
        var created = new List<WorkspaceTaskChecklistItemEntity>(templates.Count);
        for (var index = 0; index < templates.Count; index++)
        {
            var entity = new WorkspaceTaskChecklistItemEntity
            {
                ItemId = Guid.NewGuid().ToString("N"),
                WorkspaceId = workspaceId,
                TaskId = taskId,
                SortOrder = index + 1,
                Title = templates[index].Title,
                CheckKind = templates[index].CheckKind,
                Status = TaskChecklistRules.Pending,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            };
            created.Add(entity);
        }

        db.TaskChecklistItems.AddRange(created);
        await db.SaveChangesAsync(ct);
        return created.Select(ToContract).ToArray();
    }

    private static async Task EnsureTaskExistsAsync(
        PlatformDbContext db,
        string workspaceId,
        string taskId,
        CancellationToken ct)
    {
        var exists = await db.WorkspaceTasks.AsNoTracking()
            .AnyAsync(task => task.WorkspaceId == workspaceId && task.TaskId == taskId, ct);
        if (!exists)
        {
            throw new InvalidOperationException(TaskChecklistRules.TaskNotFound);
        }
    }

    private static async Task<WorkspaceTaskChecklistItemEntity> FindItemAsync(
        PlatformDbContext db,
        string workspaceId,
        string taskId,
        string itemId,
        CancellationToken ct)
    {
        var entity = await db.TaskChecklistItems
            .FirstOrDefaultAsync(
                item => item.WorkspaceId == workspaceId && item.TaskId == taskId && item.ItemId == itemId,
                ct);
        if (entity is not null)
        {
            return entity;
        }

        // 区分「条目不存在」与「整个任务不存在」：服务面可据此映射不同错误码。
        var taskExists = await db.WorkspaceTasks.AsNoTracking()
            .AnyAsync(task => task.WorkspaceId == workspaceId && task.TaskId == taskId, ct);
        throw new InvalidOperationException(
            taskExists ? TaskChecklistRules.ItemNotFound : TaskChecklistRules.TaskNotFound);
    }

    private static IEnumerable<WorkspaceTaskChecklistItemEntity> Sort(
        IEnumerable<WorkspaceTaskChecklistItemEntity> entities)
        => entities
            .OrderBy(item => item.SortOrder)
            .ThenBy(item => item.CreatedAtUtc)
            .ThenBy(item => item.ItemId, StringComparer.Ordinal);

    private static TaskChecklistItem ToContract(WorkspaceTaskChecklistItemEntity entity) => new()
    {
        ItemId = entity.ItemId,
        WorkspaceId = entity.WorkspaceId,
        TaskId = entity.TaskId,
        SortOrder = entity.SortOrder,
        Title = entity.Title,
        CheckKind = entity.CheckKind,
        Status = entity.Status,
        EvidenceRef = entity.EvidenceRef,
        VerifiedBy = entity.VerifiedBy,
        VerifiedAtUtc = entity.VerifiedAtUtc,
        CreatedAtUtc = entity.CreatedAtUtc,
        UpdatedAtUtc = entity.UpdatedAtUtc,
    };

    private static string NormalizeTitle(string? title)
    {
        var trimmed = title?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException(TaskChecklistRules.TitleRequired);
        }

        if (trimmed.Length > TaskChecklistRules.MaxTitleLength)
        {
            throw new InvalidOperationException(TaskChecklistRules.TitleTooLong);
        }

        return trimmed;
    }

    private static string NormalizeKind(string? checkKind)
    {
        if (string.IsNullOrWhiteSpace(checkKind))
        {
            return "manual";
        }

        var normalized = checkKind.Trim().ToLowerInvariant();
        if (!TaskChecklistRules.IsAllowedKind(normalized))
        {
            throw new InvalidOperationException(TaskChecklistRules.KindInvalid);
        }

        return normalized;
    }
}
