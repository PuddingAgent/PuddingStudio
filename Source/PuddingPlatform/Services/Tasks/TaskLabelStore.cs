using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// 工作项彩色标签存储（多选正交：与模块目录的单归属空间维互不替代）。
/// 约束失败统一抛 <see cref="InvalidOperationException"/>（Message = 稳定错误码，见 <see cref="TaskLabelRules"/>）。
/// </summary>
public sealed class TaskLabelStore(
    IDbContextFactory<PlatformDbContext> dbFactory,
    TimeProvider timeProvider) : ITaskLabelStore
{
    public async Task<IReadOnlyList<TaskLabel>> ListAsync(string workspaceId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entities = await db.TaskLabels.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId)
            .ToListAsync(ct);
        // SQLite/EF Core 不支持 DateTimeOffset ORDER BY 翻译，确定性排序放到客户端。
        return Sort(entities).Select(ToContract).ToArray();
    }

    public async Task<TaskLabel?> GetAsync(string workspaceId, string labelId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(labelId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskLabels.AsNoTracking()
            .FirstOrDefaultAsync(item => item.WorkspaceId == workspaceId && item.LabelId == labelId, ct);
        return entity is null ? null : ToContract(entity);
    }

    public async Task<TaskLabel> CreateAsync(
        string workspaceId,
        string name,
        string? colorToken = null,
        long? sortOrder = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        var normalizedName = NormalizeName(name);
        var color = NormalizeColor(colorToken);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.TaskLabels.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId)
            .Select(item => new { item.Name, item.SortOrder })
            .ToListAsync(ct);

        if (existing.Any(item => string.Equals(item.Name, normalizedName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(TaskLabelRules.NameDuplicate);
        }

        var nextOrder = sortOrder ?? (existing
            .Select(item => item.SortOrder)
            .DefaultIfEmpty(0)
            .Max() + 1);

        var now = timeProvider.GetUtcNow();
        var entity = new WorkspaceTaskLabelEntity
        {
            LabelId = Guid.NewGuid().ToString("N"),
            WorkspaceId = workspaceId,
            Name = normalizedName,
            ColorToken = color,
            SortOrder = nextOrder,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        db.TaskLabels.Add(entity);
        await db.SaveChangesAsync(ct);
        return ToContract(entity);
    }

    public async Task<TaskLabel> UpdateAsync(
        string workspaceId,
        string labelId,
        string? name = null,
        string? colorToken = null,
        long? sortOrder = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(labelId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskLabels
            .FirstOrDefaultAsync(item => item.WorkspaceId == workspaceId && item.LabelId == labelId, ct)
            ?? throw new InvalidOperationException(TaskLabelRules.NotFound);

        if (name is not null)
        {
            var normalizedName = NormalizeName(name);
            var duplicate = await db.TaskLabels.AsNoTracking()
                .Where(item => item.WorkspaceId == workspaceId && item.LabelId != labelId)
                .Select(item => item.Name)
                .ToListAsync(ct);
            if (duplicate.Any(item => string.Equals(item, normalizedName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(TaskLabelRules.NameDuplicate);
            }

            entity.Name = normalizedName;
        }

        if (colorToken is not null)
        {
            entity.ColorToken = NormalizeColor(colorToken);
        }

        if (sortOrder.HasValue)
        {
            entity.SortOrder = sortOrder.Value;
        }

        entity.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return ToContract(entity);
    }

    public async Task<bool> DeleteAsync(string workspaceId, string labelId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(labelId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskLabels
            .FirstOrDefaultAsync(item => item.WorkspaceId == workspaceId && item.LabelId == labelId, ct);
        if (entity is null)
        {
            return false;
        }

        // 删除标签时清理其全部任务关联（不依赖 SQLite 外键级联开关）。
        var links = await db.TaskLabelLinks
            .Where(item => item.WorkspaceId == workspaceId && item.LabelId == labelId)
            .ToListAsync(ct);
        if (links.Count > 0)
        {
            db.TaskLabelLinks.RemoveRange(links);
        }

        db.TaskLabels.Remove(entity);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<TaskLabel>> ListForTaskAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var labelIds = await db.TaskLabelLinks.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && item.TaskId == taskId)
            .Select(item => item.LabelId)
            .ToListAsync(ct);
        if (labelIds.Count == 0)
        {
            return [];
        }

        var labels = await db.TaskLabels.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && labelIds.Contains(item.LabelId))
            .ToListAsync(ct);
        return Sort(labels).Select(ToContract).ToArray();
    }

    public async Task<IReadOnlyList<TaskLabel>> SetTaskLabelsAsync(
        string workspaceId,
        string taskId,
        IReadOnlyCollection<string> labelIds,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        var ids = labelIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var taskExists = await db.WorkspaceTasks.AsNoTracking()
            .AnyAsync(item => item.WorkspaceId == workspaceId && item.TaskId == taskId, ct);
        if (!taskExists)
        {
            throw new InvalidOperationException(TaskLabelRules.TaskNotFound);
        }

        var labels = ids.Length == 0
            ? new List<WorkspaceTaskLabelEntity>()
            : await db.TaskLabels
                .Where(item => item.WorkspaceId == workspaceId && ids.Contains(item.LabelId))
                .ToListAsync(ct);
        if (labels.Count != ids.Length)
        {
            // fail-closed：任一 labelId 缺失或属于其他工作区都整组拒绝（不静默过滤）。
            throw new InvalidOperationException(TaskLabelRules.NotFound);
        }

        var existingLinks = await db.TaskLabelLinks
            .Where(item => item.WorkspaceId == workspaceId && item.TaskId == taskId)
            .ToListAsync(ct);
        if (existingLinks.Count > 0)
        {
            db.TaskLabelLinks.RemoveRange(existingLinks);
        }

        var now = timeProvider.GetUtcNow();
        foreach (var id in ids)
        {
            db.TaskLabelLinks.Add(new WorkspaceTaskLabelLinkEntity
            {
                WorkspaceId = workspaceId,
                TaskId = taskId,
                LabelId = id,
                CreatedAtUtc = now,
            });
        }

        await db.SaveChangesAsync(ct);
        return Sort(labels).Select(ToContract).ToArray();
    }

    private static IEnumerable<WorkspaceTaskLabelEntity> Sort(IEnumerable<WorkspaceTaskLabelEntity> entities)
        => entities
            .OrderBy(item => item.SortOrder)
            .ThenBy(item => item.CreatedAtUtc)
            .ThenBy(item => item.LabelId, StringComparer.Ordinal);

    private static TaskLabel ToContract(WorkspaceTaskLabelEntity entity) => new()
    {
        LabelId = entity.LabelId,
        WorkspaceId = entity.WorkspaceId,
        Name = entity.Name,
        ColorToken = entity.ColorToken,
        SortOrder = entity.SortOrder,
        CreatedAtUtc = entity.CreatedAtUtc,
        UpdatedAtUtc = entity.UpdatedAtUtc,
    };

    private static string NormalizeName(string? name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException(TaskLabelRules.NameRequired);
        }

        if (trimmed.Length > TaskLabelRules.MaxNameLength)
        {
            throw new InvalidOperationException(TaskLabelRules.NameTooLong);
        }

        return trimmed;
    }

    private static string NormalizeColor(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return TaskLabelRules.DefaultColorToken;
        }

        var normalized = token.Trim().ToLowerInvariant();
        if (!TaskLabelRules.IsAllowedColor(normalized))
        {
            throw new InvalidOperationException(TaskLabelRules.ColorInvalid);
        }

        return normalized;
    }
}
