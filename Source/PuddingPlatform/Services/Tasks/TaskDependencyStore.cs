using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

public sealed class TaskDependencyStore(
    IDbContextFactory<PlatformDbContext> dbFactory,
    TimeProvider timeProvider) : ITaskDependencyStore
{
    public Task<TaskDependency> AddAsync(string workspaceId, string predecessorTaskId, string successorTaskId,
        CancellationToken ct = default) => AddAsync(workspaceId, predecessorTaskId, successorTaskId, false, ct);

    public async Task<TaskDependency> AddAsync(string workspaceId, string predecessorTaskId, string successorTaskId,
        bool allowEarlyResearch, CancellationToken ct = default)
    {
        var result = await ChangeAsync(workspaceId, successorTaskId,
            new([predecessorTaskId], false, allowEarlyResearch), null, ct);
        return result.Dependencies.Single(d => d.PredecessorTaskId == predecessorTaskId);
    }

    public Task<TaskDependencyResult> ReplacePredecessorsAsync(string workspaceId, string taskId,
        IReadOnlyList<string> predecessorIds, bool allowEarlyResearch = false, CancellationToken ct = default,
        int? expectedVersion = null) => ChangeAsync(workspaceId, taskId,
            new(predecessorIds, true, allowEarlyResearch), expectedVersion, ct);

    private async Task<TaskDependencyResult> ChangeAsync(string ws, string id, TaskDependencyEdit edit,
        int? expected, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var result = await ApplyAsync(db, ws, id, edit, timeProvider.GetUtcNow(), ct, true, expected);
        await tx.CommitAsync(ct);
        return result;
    }

    public Task<bool> RemoveAsync(string workspaceId, string dependencyId, CancellationToken ct = default) =>
        RemoveAsync(workspaceId, dependencyId, null, null, ct);

    internal Task<bool> RemoveEdgeAsync(string ws, string task, string predecessor, CancellationToken ct) =>
        RemoveAsync(ws, null, task, predecessor, ct);

    private async Task<bool> RemoveAsync(string ws, string? dependencyId, string? task,
        string? predecessor, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var edge = await db.TaskDependencies.SingleOrDefaultAsync(d => d.WorkspaceId == ws &&
            (dependencyId != null ? d.DependencyId == dependencyId :
                d.SuccessorTaskId == task && d.PredecessorTaskId == predecessor), ct);
        if (edge == null) return false;
        var card = await db.WorkspaceTasks.SingleOrDefaultAsync(x =>
            x.WorkspaceId == ws && x.TaskId == edge.SuccessorTaskId, ct);
        db.TaskDependencies.Remove(edge);
        if (card != null)
        {
            card.Version++;
            card.UpdatedAtUtc = timeProvider.GetUtcNow();
        }
        await db.SaveChangesAsync(ct);
        if (card != null) await NotifyAsync(db, card, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<TaskDependency>> ListWorkspaceDependenciesAsync(string workspaceId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await EdgesAsync(db, workspaceId, ct);
    }

    internal static async Task<TaskDependency[]> EdgesAsync(PlatformDbContext db, string ws, CancellationToken ct) =>
        await ReadEdges(db, ws).OrderBy(e => e.PredecessorTaskId).ThenBy(e => e.SuccessorTaskId).ToArrayAsync(ct);

    internal static async Task<TaskStoreException[]> ValidateAsync(PlatformDbContext db, string ws, string id,
        IReadOnlyList<string> candidates, CancellationToken ct)
    {
        var ids = candidates.Distinct().ToArray();
        var known = (await db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws &&
            (t.TaskId == id || ids.Contains(t.TaskId))).Select(t => t.TaskId).ToListAsync(ct)).ToHashSet();
        if (!known.Contains(id)) throw Missing(id);
        if (ids.Length == 0) return [];
        var paths = TaskDagAnalyzer.FindCyclePaths(await EdgesAsync(db, ws, ct), ids, id);
        var errors = new List<TaskStoreException>();
        // All proposed edges enter id. Removing the old incoming edges cannot alter any simple path out of id.
        foreach (var pred in ids)
        {
            if (pred == id) errors.Add(new(TaskErrorCode.TaskDependencySelfReference, "任务不能依赖自身。", id));
            else if (!known.Contains(pred)) errors.Add(Missing(pred));
            else if (paths.TryGetValue(pred, out var path))
                errors.Add(new(TaskErrorCode.TaskDependencyCycle, "这条依赖会形成循环，请选择其他前置任务。", pred)
                    { CyclePath = path });
        }
        return errors.ToArray();
    }

    private static TaskStoreException Missing(string id) =>
        new(TaskErrorCode.TaskDependencyTaskNotFound, "当前工作区找不到该任务，请刷新任务列表。", id);

    // Create and PATCH already own both the SQLite transaction and the card version.
    internal static async Task<TaskDependencyResult> ApplyAsync(PlatformDbContext db, string ws, string id,
        TaskDependencyEdit edit, DateTimeOffset now, CancellationToken ct, bool bumpVersion = false, int? expected = null)
    {
        var card = await db.WorkspaceTasks.SingleOrDefaultAsync(t => t.WorkspaceId == ws && t.TaskId == id, ct)
            ?? throw Missing(id);
        if (expected != null && card.Version != expected)
            throw new TaskStoreException(TaskErrorCode.TaskVersionConflict, "任务已更新，请刷新后重试。", id, expected, card.Version);
        if ((await ValidateAsync(db, ws, id, edit.Ids, ct)).FirstOrDefault() is { } error) throw error;
        var before = await EvaluateInContextAsync(db, ws, id, ct);
        var existing = await db.TaskDependencies.Where(e => e.WorkspaceId == ws && e.SuccessorTaskId == id)
            .ToDictionaryAsync(e => e.PredecessorTaskId, ct);
        var wanted = edit.Ids.ToHashSet();
        var changed = false;
        foreach (var (pred, edge) in existing)
        {
            if (!edit.Replace) continue;
            if (!wanted.Contains(pred)) db.TaskDependencies.Remove(edge);
            else if (edge.AllowEarlyResearch != edit.AllowEarlyResearch) edge.AllowEarlyResearch = edit.AllowEarlyResearch;
            else continue;
            changed = true;
        }
        foreach (var pred in wanted.Except(existing.Keys))
        {
            db.TaskDependencies.Add(new TaskDependencyEntity
            {
                DependencyId = Guid.NewGuid().ToString("N"), WorkspaceId = ws, PredecessorTaskId = pred,
                SuccessorTaskId = id, AllowEarlyResearch = edit.AllowEarlyResearch, CreatedAtUtc = now
            });
            changed = true;
        }
        if (changed)
        {
            if (bumpVersion)
            {
                card.Version++;
                card.UpdatedAtUtc = now;
            }
            await db.SaveChangesAsync(ct);
        }
        var after = changed ? await NotifyAsync(db, card, ct) : before!;
        var dependencies = await ReadEdges(db, ws).Where(e => e.SuccessorTaskId == id)
            .OrderBy(e => e.PredecessorTaskId).ToArrayAsync(ct);
        return new(id, card.Version, dependencies, after,
            before!.State != after.State && after.State == TaskDependencyEvaluationState.Satisfied ? [id] : []);
    }

    private static async Task<TaskDependencyEvaluation> NotifyAsync(PlatformDbContext db, WorkspaceTaskEntity card, CancellationToken ct)
    {
        var result = (await EvaluateInContextAsync(db, card.WorkspaceId, card.TaskId, ct))!;
        await TaskDagEvents.EmitAsync(db, card.WorkspaceId, card.TaskId, "task.dependencies.updated", ct);
        await TaskDagEvents.EmitAsync(db, card.WorkspaceId, card.TaskId, "task.dag.frontier_changed", ct);
        return result;
    }

    public async Task<IReadOnlyList<TaskDependency>> ListAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entities = await ReadEdges(db, workspaceId)
            .Where(item => item.PredecessorTaskId == taskId || item.SuccessorTaskId == taskId)
            .ToListAsync(ct);
        // SQLite/EF Core 不支持 DateTimeOffset 的 ORDER BY 翻译（运行时 NotSupportedException），
        // 确定性排序移到客户端完成（排序语义不变：按 CreatedAtUtc 升序）。
        return entities
            .OrderBy(item => item.CreatedAtUtc)
            .ToArray();
    }

    public async Task<TaskDependencyEvaluation> EvaluateAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await EvaluateInContextAsync(db, workspaceId, taskId, ct)
            ?? throw new InvalidOperationException("task_dependency_task_not_found");
    }

    // 调用方有写事务时，依赖判定与创建运行须共享同一份数据库快照。
    internal static async Task<TaskDependencyEvaluation?> EvaluateInContextAsync(
        PlatformDbContext db, string workspaceId, string taskId, CancellationToken ct)
    {
        if (!await db.WorkspaceTasks.AsNoTracking().AnyAsync(
                item => item.WorkspaceId == workspaceId && item.TaskId == taskId,
                ct))
        {
            return null;
        }

        var predecessorIds = await db.TaskDependencies.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId
                && item.SuccessorTaskId == taskId)
            .Select(item => item.PredecessorTaskId)
            .ToListAsync(ct);
        if (predecessorIds.Count == 0)
            return Evaluation(workspaceId, taskId, [], []);

        var predecessors = await db.WorkspaceTasks.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId
                && predecessorIds.Contains(item.TaskId))
            .Select(item => new { item.TaskId, item.Status })
            .ToDictionaryAsync(item => item.TaskId, ct);
        var completed = await VerifiedArchivesAsync(db, workspaceId, predecessors.Values
            .Where(t => t.Status == WorkspaceTaskStatus.Archived).Select(t => t.TaskId).ToArray(), ct);
        var waiting = new List<string>();
        var broken = new List<string>();
        foreach (var predecessorId in predecessorIds)
        {
            if (!predecessors.TryGetValue(predecessorId, out var predecessor))
            {
                broken.Add(predecessorId);
                continue;
            }

            if (predecessor.Status == WorkspaceTaskStatus.Completed || completed.Contains(predecessorId)) continue;

            if (predecessor.Status is WorkspaceTaskStatus.Failed
                or WorkspaceTaskStatus.Closed
                or WorkspaceTaskStatus.Cancelled
                or WorkspaceTaskStatus.Archived)
            {
                broken.Add(predecessorId);
            }
            else
            {
                waiting.Add(predecessorId);
            }
        }

        return Evaluation(workspaceId, taskId, waiting, broken);
    }

    internal static async Task<HashSet<string>> VerifiedArchivesAsync(PlatformDbContext db, string ws,
        string[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var receipts = await db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws && ids.Contains(t.TaskId)
            && t.CompletionReceiptId != null).Select(t => t.TaskId).ToArrayAsync(ct);
        var verified = await TaskGateStore.VerifiedDeliveriesAsync(db, ws, receipts, ct);
        verified.UnionWith(await db.TaskEvents.AsNoTracking().Where(e => e.WorkspaceId == ws && ids.Contains(e.TaskId)
            && e.EventType == TaskEventType.TaskCompleted && e.DecisionCode == "stage_archive_passed")
            .Select(e => e.TaskId).ToListAsync(ct));
        return verified;
    }

    private static TaskDependencyEvaluation Evaluation(
        string workspaceId,
        string taskId,
        IReadOnlyList<string> waiting,
        IReadOnlyList<string> broken) => new()
    {
        WorkspaceId = workspaceId,
        TaskId = taskId,
        State = broken.Count > 0
            ? TaskDependencyEvaluationState.Broken
            : waiting.Count > 0
                ? TaskDependencyEvaluationState.Waiting
                : TaskDependencyEvaluationState.Satisfied,
        WaitingOnTaskIds = waiting,
        BrokenByTaskIds = broken,
    };

    // Project live keys in the same query: moving a card never requires rewriting its edges.
    private static IQueryable<TaskDependency> ReadEdges(PlatformDbContext db, string ws)
    {
        var tasks = db.WorkspaceTasks.Where(t => t.WorkspaceId == ws);
        return db.TaskDependencies.AsNoTracking().Where(e => e.WorkspaceId == ws).Select(e => new TaskDependency
        {
            DependencyId = e.DependencyId,
            WorkspaceId = e.WorkspaceId,
            PredecessorTaskId = e.PredecessorTaskId,
            SuccessorTaskId = e.SuccessorTaskId,
            PredecessorDisplayKey = tasks.Where(t => t.TaskId == e.PredecessorTaskId).Select(t => t.DisplayKey).FirstOrDefault(),
            SuccessorDisplayKey = tasks.Where(t => t.TaskId == e.SuccessorTaskId).Select(t => t.DisplayKey).FirstOrDefault(),
            Kind = e.Kind,
            Condition = e.Condition,
            AllowEarlyResearch = e.AllowEarlyResearch,
            CreatedAtUtc = e.CreatedAtUtc,
        });
    }
}
