using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// 工作项排期 / 里程碑存储。
/// 约束失败统一抛 <see cref="InvalidOperationException"/>（Message = 稳定错误码，见 <see cref="TaskMilestoneRules"/>）。
/// </summary>
public sealed class TaskMilestoneStore(
    IDbContextFactory<PlatformDbContext> dbFactory,
    TimeProvider timeProvider) : ITaskMilestoneStore
{
    public async Task<IReadOnlyList<TaskMilestone>> ListAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entities = await db.TaskMilestones.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId)
            .ToListAsync(ct);
        // SQLite/EF Core 不支持 DateTimeOffset ORDER BY 翻译，确定性排序放到客户端。
        return Sort(entities).Select(ToContract).ToArray();
    }

    public async Task<TaskMilestone?> GetAsync(
        string workspaceId,
        string milestoneId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(milestoneId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskMilestones.AsNoTracking()
            .FirstOrDefaultAsync(
                item => item.WorkspaceId == workspaceId && item.MilestoneId == milestoneId,
                ct);
        return entity is null ? null : ToContract(entity);
    }

    public async Task<TaskMilestone> CreateAsync(
        string workspaceId,
        string title,
        string? description = null,
        DateTimeOffset? targetDateUtc = null,
        string? status = null,
        long? sortOrder = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        var normalizedTitle = NormalizeTitle(title);
        var normalizedDescription = NormalizeDescription(description);
        var normalizedStatus = NormalizeStatus(status ?? TaskMilestoneRules.DefaultStatus);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var nextOrder = sortOrder ?? await NextSortOrderAsync(db, workspaceId, ct);

        var now = timeProvider.GetUtcNow();
        var entity = new WorkspaceTaskMilestoneEntity
        {
            MilestoneId = Guid.NewGuid().ToString("N"),
            WorkspaceId = workspaceId,
            Title = normalizedTitle,
            Description = normalizedDescription,
            TargetDateUtc = targetDateUtc,
            Status = normalizedStatus,
            SortOrder = nextOrder,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        db.TaskMilestones.Add(entity);
        await db.SaveChangesAsync(ct);
        return ToContract(entity);
    }

    public async Task<TaskMilestone> UpdateAsync(
        string workspaceId,
        string milestoneId,
        string? title = null,
        string? description = null,
        DateTimeOffset? targetDateUtc = null,
        bool clearTargetDate = false,
        string? status = null,
        long? sortOrder = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(milestoneId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskMilestones
            .FirstOrDefaultAsync(
                item => item.WorkspaceId == workspaceId && item.MilestoneId == milestoneId,
                ct)
            ?? throw new InvalidOperationException(TaskMilestoneRules.NotFound);

        if (title is not null)
        {
            entity.Title = NormalizeTitle(title);
        }

        if (description is not null)
        {
            entity.Description = NormalizeDescription(description);
        }

        if (clearTargetDate)
        {
            entity.TargetDateUtc = null;
        }
        else if (targetDateUtc.HasValue)
        {
            entity.TargetDateUtc = targetDateUtc.Value;
        }

        if (status is not null)
        {
            entity.Status = NormalizeStatus(status);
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
        string milestoneId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(milestoneId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TaskMilestones
            .FirstOrDefaultAsync(
                item => item.WorkspaceId == workspaceId && item.MilestoneId == milestoneId,
                ct);
        if (entity is null)
        {
            return false;
        }

        // 任务引用守卫：workspace_tasks.milestone_id 已落地，有任务归属此里程碑时拒绝删除（不自动解绑）。
        var hasTasks = await db.WorkspaceTasks.AsNoTracking()
            .AnyAsync(item => item.WorkspaceId == workspaceId && item.MilestoneId == milestoneId, ct);
        if (hasTasks)
        {
            throw new InvalidOperationException(TaskMilestoneRules.HasTasks);
        }

        db.TaskMilestones.Remove(entity);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<TaskMilestoneProgress?> GetProgressAsync(
        string workspaceId,
        string milestoneId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(milestoneId);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var milestone = await db.TaskMilestones.AsNoTracking()
            .FirstOrDefaultAsync(
                item => item.WorkspaceId == workspaceId && item.MilestoneId == milestoneId,
                ct);
        if (milestone is null)
        {
            return null;
        }

        // 只读聚合：仅取归属本里程碑的任务状态与完成时间，不加载整卡。
        var tasks = await db.WorkspaceTasks.AsNoTracking()
            .Where(task => task.WorkspaceId == workspaceId && task.MilestoneId == milestoneId)
            .Select(task => new { task.Status, task.CompletedAtUtc })
            .ToListAsync(ct);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var completed = 0;
        var open = 0;
        var otherTerminal = 0;
        foreach (var task in tasks)
        {
            var wire = TaskWireMaps.StatusToString(task.Status);
            counts[wire] = counts.GetValueOrDefault(wire) + 1;

            var isCompleted = task.Status == WorkspaceTaskStatus.Completed
                || (task.Status == WorkspaceTaskStatus.Archived && task.CompletedAtUtc != null);
            if (isCompleted)
            {
                completed++;
            }
            else if (TaskStateMachine.IsTerminal(task.Status))
            {
                otherTerminal++;
            }
            else
            {
                open++;
            }
        }

        var total = tasks.Count;
        var percent = total == 0
            ? 0
            : (int)Math.Round(100.0 * completed / total, MidpointRounding.AwayFromZero);

        return new TaskMilestoneProgress
        {
            MilestoneId = milestone.MilestoneId,
            WorkspaceId = milestone.WorkspaceId,
            Title = milestone.Title,
            Status = milestone.Status,
            TargetDateUtc = milestone.TargetDateUtc,
            TotalTasks = total,
            CompletedTasks = completed,
            OpenTasks = open,
            OtherTerminalTasks = otherTerminal,
            PercentComplete = percent,
            StatusCounts = counts,
        };
    }

    private static async Task<long> NextSortOrderAsync(
        PlatformDbContext db,
        string workspaceId,
        CancellationToken ct)
    {
        var orders = await db.TaskMilestones.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId)
            .Select(item => item.SortOrder)
            .ToListAsync(ct);
        return orders.DefaultIfEmpty(0).Max() + 1;
    }

    private static IEnumerable<WorkspaceTaskMilestoneEntity> Sort(
        IEnumerable<WorkspaceTaskMilestoneEntity> entities)
        => entities
            .OrderBy(item => item.SortOrder)
            .ThenBy(item => item.CreatedAtUtc)
            .ThenBy(item => item.MilestoneId, StringComparer.Ordinal);

    private static TaskMilestone ToContract(WorkspaceTaskMilestoneEntity entity) => new()
    {
        MilestoneId = entity.MilestoneId,
        WorkspaceId = entity.WorkspaceId,
        Title = entity.Title,
        Description = entity.Description,
        TargetDateUtc = entity.TargetDateUtc,
        Status = entity.Status,
        SortOrder = entity.SortOrder,
        CreatedAtUtc = entity.CreatedAtUtc,
        UpdatedAtUtc = entity.UpdatedAtUtc,
    };

    private static string NormalizeTitle(string? title)
    {
        var trimmed = title?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException(TaskMilestoneRules.TitleRequired);
        }

        if (trimmed.Length > TaskMilestoneRules.MaxTitleLength)
        {
            throw new InvalidOperationException(TaskMilestoneRules.TitleTooLong);
        }

        return trimmed;
    }

    private static string? NormalizeDescription(string? description)
    {
        if (description is null)
        {
            return null;
        }

        var trimmed = description.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (trimmed.Length > TaskMilestoneRules.MaxDescriptionLength)
        {
            throw new InvalidOperationException(TaskMilestoneRules.DescriptionTooLong);
        }

        return trimmed;
    }

    private static string NormalizeStatus(string? status)
    {
        var normalized = (status ?? string.Empty).Trim().ToLowerInvariant();
        if (!TaskMilestoneRules.IsAllowedStatus(normalized))
        {
            throw new InvalidOperationException(TaskMilestoneRules.StatusInvalid);
        }

        return normalized;
    }
}
