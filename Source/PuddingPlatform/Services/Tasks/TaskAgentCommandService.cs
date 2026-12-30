using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Goals;
using PuddingCode.Platform;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Scheduling;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// TB-06: Agent Task 命令服务（ClaimAsync / ApplyDispositionAsync / ListMineAsync / GetAsync）。
/// <para>
/// 复用 <see cref="TaskStateMachine.TryInterpretDisposition"/> + TB-03 原子模式
/// （<see cref="IDbContextFactory{TContext}"/> 单 SaveChanges 提交 Task + Attempt + Event + Binding 回填，
/// 不变量 #6）。不修改 TB-01 冻结的 <see cref="ITaskStore"/>。claim 与 update(accept) 共用
/// <see cref="ClaimAsync"/> 单路径，<c>task.accepted</c> 事件仅 Assigned→InProgress 时产生一次（状态守卫）。
/// </para>
/// </summary>
public sealed class TaskAgentCommandService(
    IDbContextFactory<PlatformDbContext> dbFactory,
    IWorkAdmissionFence fence,
    IAgentManagementGrantChecker? grants = null, TaskCostGuard? costs = null) : ITaskAgentCommandService
{
    private readonly IDbContextFactory<PlatformDbContext> _dbFactory = dbFactory;
    private readonly IWorkAdmissionFence _fence = fence;

    // ── 查询 ────────────────────────────────────────────────

    public async Task<string> ResolveDisplayKeyAsync(string workspaceId, TaskDisplayKey key, string agentId,
        ActiveTaskRuntimeContext? active, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var mine = db.WorkspaceTasks.Where(TaskTriage.Eligible).AsNoTracking().Where(t => t.WorkspaceId == workspaceId &&
            db.TaskAssignmentAttempts.Any(a => a.AttemptId == t.ActiveAssignmentId &&
                a.WorkspaceId == workspaceId && a.TaskId == t.TaskId && a.AgentId == agentId));
        if (agentId.StartsWith("crew.", StringComparison.Ordinal))
        {
            var caller = grants == null ? null : await grants.ReadCallerAsync(workspaceId, agentId, ct);
            if (!CrewTaskAccess.IsWorker(caller, workspaceId, agentId))
                throw new TaskStoreException(TaskErrorCode.TaskNotFound, "找不到此任务。");
            var bound = caller!.BoundTaskId;
            mine = TaskDiscussionService.Assigned(db, workspaceId, agentId).Where(TaskTriage.Eligible)
                .Where(t => t.TaskId == bound || t.ParentTaskId == bound);
        }
        if (active != null)
            mine = mine.Where(t => t.TaskId == active.TaskId && t.ActiveAssignmentId == active.AssignmentId);
        return await TaskDisplayLookup.ResolveAsync(mine, key, ct);
    }

    /// <inheritdoc />
    public async Task<TaskAgentListResult> ListMineAsync(TaskAgentListQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (query.Limit < 1 || query.Limit > 100)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskInvalidCursor,
                "limit must be between 1 and 100.");
        }

        if (query.Status is not null && query.BoardColumn is not null)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskInvalidTransition,
                "status and board_column are mutually exclusive; provide only one.");
        }

        WorkspaceTaskStatus? status = query.Status is null ? null : TaskWireMaps.StatusFromString(query.Status);
        TaskPriority? priority = query.Priority is null ? null : TaskWireMaps.PriorityFromString(query.Priority);
        IReadOnlyList<WorkspaceTaskStatus>? boardStatuses = query.BoardColumn is null
            ? null
            : TaskWireMaps.BoardColumnToStatuses(TaskWireMaps.BoardColumnFromString(query.BoardColumn));

        var cursor = ParseCursor(query.Cursor);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // mine：active_assignment_id 非空，且对应 attempt.agent_id == me（不按 released_at_utc 过滤，保证 Completed 历史可见）。
        var mine = db.WorkspaceTasks.Where(TaskTriage.Eligible)
            .AsNoTracking()
            .Where(t => t.WorkspaceId == query.WorkspaceId && t.ActiveAssignmentId != null)
            .Join(
                db.TaskAssignmentAttempts.AsNoTracking().Where(a => a.AgentId == query.AgentId),
                t => t.ActiveAssignmentId,
                a => a.AttemptId,
                (t, _) => t);

        // 默认排除 Archived/Cancelled；显式 status 或 board_column 过滤时按过滤条件（历史筛选语义）。
        if (status.HasValue)
        {
            mine = mine.Where(t => t.Status == status.Value);
        }
        else if (boardStatuses is not null)
        {
            mine = mine.Where(t => boardStatuses.Contains(t.Status));
        }
        else
        {
            mine = mine.Where(t => t.Status != WorkspaceTaskStatus.Archived
                                   && t.Status != WorkspaceTaskStatus.Cancelled
                                   && t.Status != WorkspaceTaskStatus.Closed);
        }

        if (priority.HasValue)
        {
            mine = mine.Where(t => t.Priority == priority.Value);
        }

        var ordered = await mine
            .OrderBy(t => t.SortOrder)
            .ThenBy(t => t.TaskId)
            .ToListAsync(ct);

        // keyset 游标（sortOrder|taskId）。
        IEnumerable<WorkspaceTaskEntity> scoped = ordered;
        if (cursor is not null)
        {
            scoped = ordered.Where(t =>
                t.SortOrder > cursor.Value.SortOrder
                || (t.SortOrder == cursor.Value.SortOrder
                    && string.CompareOrdinal(t.TaskId, cursor.Value.TaskId) > 0));
        }

        var all = scoped.ToList();
        var total = all.Count;
        var page = all.Take(query.Limit).ToList();
        string? nextCursor = null;
        if (page.Count > 0 && page.Count < total)
        {
            var last = page[^1];
            nextCursor = $"{last.SortOrder.ToString(CultureInfo.InvariantCulture)}|{last.TaskId}";
        }

        // Stage 2（D2/D5）：执行者侧只读父层级投影——父 ID 直接取列值，容器标记由「存在直接子卡」
        // 的<b>单次批量查询</b>得出（避免 N+1，与管理者侧 LoadChildrenByParentAsync 同语义）；
        // 纯只读，不写库、不派生任何状态（D3）。
        var containerIds = await LoadContainerTaskIdsAsync(db, query.WorkspaceId, page, ct);

        return new TaskAgentListResult
        {
            Total = total,
            NextCursor = nextCursor,
            Items = page.Select(t => ToListItem(t, containerIds.Contains(t.TaskId))).ToList(),
        };
    }

    /// <summary>
    /// Stage 2（D2/D5）：批量判定列表页中哪些任务是容器（存在直接子卡）。
    /// 只读查询、一次覆盖整页；容器不可被 claim，故执行者需要该标记来避免无效认领。
    /// </summary>
    private static async Task<IReadOnlySet<string>> LoadContainerTaskIdsAsync(
        PlatformDbContext db,
        string workspaceId,
        IReadOnlyList<WorkspaceTaskEntity> page,
        CancellationToken ct)
    {
        if (page.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var pageTaskIds = page.Select(t => t.TaskId).ToList();
        var parentIds = await db.WorkspaceTasks
            .AsNoTracking()
            .Where(t => t.WorkspaceId == workspaceId
                        && t.ParentTaskId != null
                        && pageTaskIds.Contains(t.ParentTaskId))
            .Select(t => t.ParentTaskId!)
            .Distinct()
            .ToListAsync(ct);

        return parentIds.ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<TaskAgentGetResult?> GetAsync(
        string workspaceId,
        string taskId,
        string agentId,
        int eventsLimit,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var task = await db.WorkspaceTasks
            .AsNoTracking()
            .SingleOrDefaultAsync(t => t.WorkspaceId == workspaceId && t.TaskId == taskId, ct);
        if (task is null || !TaskTriage.CanDispatch(task) || task.ActiveAssignmentId is null)
        {
            return null;
        }

        // mine 校验（非 mine 与不存在统一返回 null，信息隐藏）。
        var isMine = agentId.StartsWith("crew.", StringComparison.Ordinal)
            ? grants != null && CrewTaskAccess.CanExecute(await grants.ReadCallerAsync(workspaceId, agentId, ct),
                workspaceId, agentId, taskId, task.ParentTaskId) &&
                await TaskDiscussionService.Assigned(db, workspaceId, agentId)
                .AnyAsync(t => t.TaskId == taskId && t.ActiveAssignmentId == task.ActiveAssignmentId, ct)
            : await db.TaskAssignmentAttempts.AsNoTracking()
                .AnyAsync(a => a.AttemptId == task.ActiveAssignmentId && a.AgentId == agentId, ct);
        if (!isMine)
        {
            return null;
        }

        // Stage 2（D2/D3/D5）：执行者侧只读父层级投影（父 ID + 容器标记 + 只读子卡计数）。
        // 复用 TaskHierarchyRules.CountChildren 判定终态（不另造规则），不写库、不派生母卡状态。
        var childRows = await db.WorkspaceTasks
            .AsNoTracking()
            .Where(t => t.WorkspaceId == task.WorkspaceId && t.ParentTaskId == task.TaskId)
            .Select(t => new { t.TaskId, t.Status, t.ParentTaskId })
            .ToListAsync(ct);
        var childCounts = TaskHierarchyRules.CountChildren(
            task.TaskId,
            childRows.Select(c => new WorkspaceTask
            {
                TaskId = c.TaskId,
                WorkspaceId = task.WorkspaceId,
                Title = string.Empty,
                Status = c.Status,
                ParentTaskId = c.ParentTaskId,
            }).ToList());

        var allowedTransitions = TaskStateMachine.GetAllowedTransitions(task.Status)
            .Select(TaskWireMaps.StatusToString)
            .ToList();

        var allowedDispositions = Enum.GetValues<TaskDisposition>()
            .Where(d => TaskStateMachine.TryInterpretDisposition(task.Status, d, out _))
            .Select(DispositionToString)
            .ToList();

        var assignment = await BuildAssignmentSummaryAsync(db, task, ct);

        var events = await db.TaskEvents
            .AsNoTracking()
            .Where(e => e.TaskId == taskId)
            .OrderByDescending(e => e.Sequence)
            .Take(Math.Clamp(eventsLimit, 1, 100))
            .OrderBy(e => e.Sequence)
            .ToListAsync(ct);

        return new TaskAgentGetResult
        {
            Task = ToTaskDetail(task, childCounts),
            AllowedTransitions = allowedTransitions,
            AllowedDispositions = allowedDispositions,
            ActiveAssignment = assignment,
            RecentEvents = events.Select(ToEventSummary).ToList(),
        };
    }

    // ── 命令 ────────────────────────────────────────────────

    // The Hub supplies the live lease, never an assignment or execution id from the peer.
    public async Task<string?> FindPeerAssignmentAsync(string workspaceId, string agentId, string taskId,
        string sessionId, string runId, CancellationToken ct, bool requireDirectClaim = false)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await (
            from t in db.WorkspaceTasks
            join a in db.TaskAssignmentAttempts on t.ActiveAssignmentId equals a.AttemptId
            join b in db.TaskExecutionBindings on a.AttemptId equals b.AssignmentId
            where t.WorkspaceId == workspaceId && t.TaskId == taskId && a.WorkspaceId == workspaceId
                && a.TaskId == taskId && b.TaskId == taskId && a.AgentId == agentId && a.ReleasedAtUtc == null
                && ((!requireDirectClaim && t.Status == WorkspaceTaskStatus.Assigned && a.Status == AssignmentAttemptStatus.Assigned)
                 || (t.Status == WorkspaceTaskStatus.InProgress && a.Status == AssignmentAttemptStatus.InProgress
                     && (!requireDirectClaim || b.DeliveryId == "direct:" + a.AttemptId)
                     && b.ExecutionId == runId && b.SessionId == sessionId))
            select a.AttemptId).SingleOrDefaultAsync(ct);
    }

    public async Task<TaskAgentMutationResult?> ClaimPeerAsync(
        string workspaceId, string agentId, string taskId, int expectedVersion,
        string sessionId, string runId, string? worktree, string? branch, CancellationToken ct,
        string? boundAssignmentId = null)
    {
        var owned = await FindPeerAssignmentAsync(workspaceId, agentId, taskId, sessionId, runId, ct);
        if (owned == null || boundAssignmentId != null && owned != boundAssignmentId) return null;
        return await ClaimAsync(new TaskAgentClaimRequest
        {
            WorkspaceId = workspaceId, TaskId = taskId, AgentId = agentId, AssignmentId = owned,
            ExpectedVersion = expectedVersion, SessionId = sessionId, ExecutionId = runId,
            Worktree = worktree, Branch = branch
        }, ct);
    }

    /// <summary>
    /// 只接受本轮绑定的指派，或本轮已认领的私信直派，并强制引用本执行者在本卡发出的交付留言。
    /// 复用 ApplyDispositionAsync(completed) 的验收门禁，不绕过任何检查。
    /// </summary>
    public async Task<TaskAgentMutationResult?> SubmitVerificationPeerAsync(
        string workspaceId, string agentId, string taskId, int expectedVersion,
        string sessionId, string runId, string? boundAssignmentId, string resultSummary,
        string deliverableCommentId, IReadOnlyList<string>? artifacts, CancellationToken ct = default)
    {
        var owned = await FindPeerAssignmentAsync(workspaceId, agentId, taskId, sessionId, runId, ct);
        if (owned == null || boundAssignmentId == null || owned != boundAssignmentId) return null;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var authored = await db.TaskComments.AnyAsync(c => c.WorkspaceId == workspaceId && c.TaskId == taskId &&
                c.CommentId == deliverableCommentId && c.AuthorKind == TaskCommentAuthorKind.Agent &&
                c.AuthorId == agentId && db.TaskPostDetails.Any(d => d.CommentId == c.CommentId && d.Deliverable), ct);
            if (!authored)
                throw new TaskStoreException(TaskErrorCode.TaskResultRequired,
                    "deliverable_id 必须是本执行者在本卡发出的交付留言。", taskId);
        }
        return await ApplyDispositionAsync(new TaskAgentUpdateRequest
        {
            WorkspaceId = workspaceId, TaskId = taskId, AssignmentId = owned, ExpectedVersion = expectedVersion,
            Disposition = "completed", AgentId = agentId, ResultSummary = resultSummary, Artifacts = artifacts,
            ExecutionId = runId, SessionId = sessionId,
        }, ct);
    }

    // Repeat ownership inside the write transaction, including idempotent claim and progress.
    private static async Task RequireCrewAssignmentAsync(PlatformDbContext db, string workspace, string agent,
        string task, string assignment, CancellationToken ct)
    {
        if (agent.StartsWith("crew.", StringComparison.Ordinal) &&
            !await TaskDiscussionService.Assigned(db, workspace, agent)
                .AnyAsync(t => t.TaskId == task && t.ActiveAssignmentId == assignment, ct))
            throw new TaskStoreException(TaskErrorCode.TaskNotFound, "找不到此任务。", task);
    }

    /// <inheritdoc />
    public Task<TaskAgentMutationResult> ClaimAsync(TaskAgentClaimRequest request, CancellationToken ct = default)
        => ClaimCoreAsync(request, null, ct);

    internal Task<TaskAgentMutationResult> ClaimOwnerTurnAsync(TaskAgentClaimRequest request, ExecutionLease lease,
        CancellationToken ct) => ClaimCoreAsync(request, lease, ct);

    private async Task<TaskAgentMutationResult> ClaimCoreAsync(TaskAgentClaimRequest request, ExecutionLease? lease,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var submission = await db.Database.BeginTransactionAsync(ct);
        await RequireCrewAssignmentAsync(db, request.WorkspaceId, request.AgentId, request.TaskId, request.AssignmentId, ct);
        var task = await db.WorkspaceTasks
            .SingleOrDefaultAsync(t => t.WorkspaceId == request.WorkspaceId && t.TaskId == request.TaskId, ct)
            ?? throw new TaskStoreException(
                TaskErrorCode.TaskNotFound,
                $"Task '{request.TaskId}' not found.",
                request.TaskId,
                request.ExpectedVersion,
                null);

        if (!TaskTriage.CanDispatch(task)) throw TaskTriage.Required(task.TaskId);

        // Stage 2（D2）：容器母卡不可被 claim——母卡是容器，不是可执行的工位。
        // 本拦截放在最前（含幂等 no-op 之前），避免历史脏数据把母卡幂等放行。
        var isContainer = await db.WorkspaceTasks
            .AsNoTracking()
            .AnyAsync(t => t.WorkspaceId == task.WorkspaceId && t.ParentTaskId == task.TaskId, ct);
        if (isContainer)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskHierarchyInvalid,
                $"Task '{request.TaskId}' is a container (it has child tasks) and cannot be claimed.",
                request.TaskId,
                request.ExpectedVersion,
                task.Version);
        }

        if (request.Worktree?.Length > 2048 || request.Branch?.Length > 256)
            throw new TaskStoreException(TaskErrorCode.TaskInvalidTransition, "执行环境信息过长。", request.TaskId);

        if (lease != null)
        {
            var rebound = await TaskOwnerTurn.CheckLeaseAsync(db, task, request, lease, ct);
            if (rebound)
            {
                await db.SaveChangesAsync(ct);
                await submission.CommitAsync(ct);
            }
        }

        // 幂等 no-op：已 InProgress 且 active assignment 相同（claim 与 accept 重复调用）。
        if (task.Status == WorkspaceTaskStatus.InProgress && task.ActiveAssignmentId == request.AssignmentId)
        {
            return BuildMutationResult(task, request.AssignmentId, "accept", "task.accepted", "InProgress", isContainer);
        }

        // 迟到调用三守卫：stale assignment / version / state。
        if (task.ActiveAssignmentId != request.AssignmentId)
        {
            throw new TaskStoreException(
                TaskErrorCode.AssignmentStale,
                $"Assignment '{request.AssignmentId}' is not the active assignment for task '{request.TaskId}'.",
                request.TaskId,
                request.ExpectedVersion,
                task.Version);
        }

        if (task.Version != request.ExpectedVersion)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskVersionConflict,
                $"Task '{request.TaskId}' version conflict: expected {request.ExpectedVersion}, actual {task.Version}.",
                request.TaskId,
                request.ExpectedVersion,
                task.Version);
        }

        if (task.Status != WorkspaceTaskStatus.Assigned)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskStateConflict,
                $"Task '{request.TaskId}' is not Assigned (current: {TaskWireMaps.StatusToString(task.Status)}).",
                request.TaskId,
                request.ExpectedVersion,
                task.Version);
        }

        if (costs != null && await costs.CheckAsync(db, task, DateTimeOffset.UtcNow, ct) is { } budget)
        {
            if (budget.Pause)
                throw new TaskStoreException(TaskErrorCode.TaskStateConflict, budget.Message, task.TaskId);
            await costs.WarnAsync(db, task, budget, DateTimeOffset.UtcNow, ct);
        }

        // Fence(execute) 检查点：本阶段 ManualAlwaysAllowFence 恒 allow。
        var decision = await _fence.EvaluateAsync(new WorkAdmissionFenceInput
        {
            WorkspaceId = request.WorkspaceId,
            TaskId = request.TaskId,
            AssignmentId = request.AssignmentId,
            AgentId = request.AgentId,
            TaskStatus = task.Status,
            Priority = task.Priority,
            ExecutionWindow = task.ExecutionWindow,
            EvaluatedAtUtc = DateTimeOffset.UtcNow,
        }, ct);
        if (decision.Verdict != FenceVerdict.Allow)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskStateConflict,
                $"Task '{request.TaskId}' not admitted by fence: {decision.Code}.",
                request.TaskId,
                request.ExpectedVersion,
                task.Version);
        }

        var now = DateTimeOffset.UtcNow;
        task.Status = WorkspaceTaskStatus.InProgress;
        task.Version += 1;
        task.UpdatedAtUtc = now;

        var attempt = await db.TaskAssignmentAttempts
            .SingleOrDefaultAsync(a => a.AttemptId == request.AssignmentId, ct);
        if (attempt is not null && attempt.Status == AssignmentAttemptStatus.Assigned)
        {
            attempt.Status = AssignmentAttemptStatus.InProgress;
            attempt.UpdatedAtUtc = now;
        }

        await TrackGoalVersionAsync(db, task, request.AssignmentId, request.AgentId, ct);
        await AppendEventAsync(db, task, request.AgentId, request.AssignmentId,
            request.ExecutionId, request.SessionId, request.TraceId, TaskEventType.TaskAccepted, now, ct);
        await BackfillBindingAsync(db, task.TaskId, request.AssignmentId, request.ExecutionId, request.SessionId, ct,
            now, request.Worktree, request.Branch);

        await db.SaveTaskChangesAsync(request.AgentId, ct, "agent");
        await submission.CommitAsync(ct);

        return BuildMutationResult(task, request.AssignmentId, "accept", "task.accepted",
            attempt?.Status.ToString() ?? AssignmentAttemptStatus.InProgress.ToString(), isContainer);
    }

    /// <inheritdoc />
    public async Task<TaskAgentMutationResult> ApplyDispositionAsync(TaskAgentUpdateRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var disposition = ParseDisposition(request.Disposition);

        // claim 与 update(accept) 共享单路径。
        if (disposition == TaskDisposition.Accept)
        {
            return await ClaimAsync(new TaskAgentClaimRequest
            {
                WorkspaceId = request.WorkspaceId,
                TaskId = request.TaskId,
                AssignmentId = request.AssignmentId,
                ExpectedVersion = request.ExpectedVersion,
                AgentId = request.AgentId,
                ExecutionId = request.ExecutionId,
                SessionId = request.SessionId,
                TraceId = request.TraceId,
            }, ct);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var submission = await db.Database.BeginTransactionAsync(ct);
        await RequireCrewAssignmentAsync(db, request.WorkspaceId, request.AgentId, request.TaskId, request.AssignmentId, ct);
        var task = await db.WorkspaceTasks
            .SingleOrDefaultAsync(t => t.WorkspaceId == request.WorkspaceId && t.TaskId == request.TaskId, ct)
            ?? throw new TaskStoreException(
                TaskErrorCode.TaskNotFound,
                $"Task '{request.TaskId}' not found.",
                request.TaskId,
                request.ExpectedVersion,
                null);

        if (task.ActiveAssignmentId != request.AssignmentId)
        {
            throw new TaskStoreException(
                TaskErrorCode.AssignmentStale,
                $"Assignment '{request.AssignmentId}' is not the active assignment for task '{request.TaskId}'.",
                request.TaskId,
                request.ExpectedVersion,
                task.Version);
        }

        if (task.Version != request.ExpectedVersion)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskVersionConflict,
                $"Task '{request.TaskId}' version conflict: expected {request.ExpectedVersion}, actual {task.Version}.",
                request.TaskId,
                request.ExpectedVersion,
                task.Version);
        }

        // ADR-092 §6.2（G92-1 刀 B / P5）：封闭 task_update 旁路——绑定中的 Task（存在 active 绑定
        // 且其 GoalRun 仍非终态）的完成权属于 Goal 结算事务。agent 直接提交 Completed 会释放结算
        // 即将重验的 active reservation，使 Complete 被 reservation_fence_lost 覆盖（互锁）。
        // 此处 fail-closed：不写状态、不释放 reservation，只回一个可识别的冲突码
        //（task.state_conflict + completion_owned_by_goal_settlement）。
        if (disposition == TaskDisposition.Completed
            && await IsCompletionOwnedByGoalSettlementAsync(db, task, ct))
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskStateConflict,
                $"completion_owned_by_goal_settlement: task '{request.TaskId}' is bound to a non-terminal GoalRun; "
                + "its canonical completion is written by the Goal settlement transaction. To signal completion, "
                + "submit the current WorkUnit's acceptance evidence and let the iteration end normally — "
                + "that evidence is the completion proposal the settlement consumes.",
                request.TaskId,
                request.ExpectedVersion,
                task.Version);
        }

        // 已知 disposition 但不适用于当前状态 → state_conflict（迟到调用拒绝）。
        if (!TaskStateMachine.TryInterpretDisposition(task.Status, disposition, out var next))
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskStateConflict,
                $"Disposition '{request.Disposition}' is not valid for task '{request.TaskId}' in status '{TaskWireMaps.StatusToString(task.Status)}'.",
                request.TaskId,
                request.ExpectedVersion,
                task.Version);
        }

        if (disposition == TaskDisposition.Completed)
        {
            if (!await db.TaskAssignmentAttempts.AnyAsync(a => a.WorkspaceId == request.WorkspaceId &&
                a.TaskId == task.TaskId && a.AttemptId == request.AssignmentId && a.AgentId == request.AgentId &&
                a.ReleasedAtUtc == null && a.Status == AssignmentAttemptStatus.InProgress, ct))
                throw new TaskStoreException(TaskErrorCode.AssignmentStale, "当前指派不属于此执行者。", task.TaskId);
            var requirements = TaskGateStore.Requirements(task);
            if (string.IsNullOrWhiteSpace(request.ResultSummary) || request.Artifacts?.Any(string.IsNullOrWhiteSpace) == true)
                throw TaskGateStore.Missing(task, "请提供交付摘要和有效的产物引用。");
            var run = await TaskGateStore.QueueAsync(db, task, request.AgentId, "assignment", new
            {
                request.AssignmentId, request.ExecutionId, request.ResultSummary,
                Artifacts = request.Artifacts ?? [], requirements
            }, requirements.Select((_, index) => $"criterion-{index + 1}").ToArray(), ct);
            await submission.CommitAsync(ct);
            return BuildMutationResult(task, request.AssignmentId, "completed", "verification_queued", "InProgress", false)
                with { GateRunId = run.GateRunId, DeliveryRevision = run.DeliveryRevision };
        }

        var now = DateTimeOffset.UtcNow;
        var eventType = EventTypeForDisposition(disposition);

        // ── Task 字段与状态推进 ──
        switch (disposition)
        {
            case TaskDisposition.Progress:
                task.ProgressPercent = request.ProgressPercent;
                task.ProgressSummary = request.ProgressSummary;
                break;
            case TaskDisposition.Blocked:
                task.BlockerKind = request.NeedsUserInput ? "needs_input" : "agent_requested";
                task.BlockerReason = request.Reason;
                break;
            case TaskDisposition.NeedsApproval:
                task.BlockerKind = "approval_required";
                task.BlockerReason = request.Reason;
                break;
            case TaskDisposition.Todo:
                task.ActiveAssignmentId = null;
                break;
            case TaskDisposition.Rejected:
                task.ActiveAssignmentId = null;
                break;
        }

        task.Status = next;
        task.Version += 1;
        task.UpdatedAtUtc = now;

        // ── Attempt 推进 ──
        var attempt = await db.TaskAssignmentAttempts
            .SingleOrDefaultAsync(a => a.AttemptId == request.AssignmentId, ct);
        switch (disposition)
        {
            case TaskDisposition.Progress:
            case TaskDisposition.Blocked:
            case TaskDisposition.NeedsApproval:
                if (attempt is not null)
                {
                    attempt.UpdatedAtUtc = now;
                }

                break;
            case TaskDisposition.Todo:
                if (attempt is not null)
                {
                    attempt.ReleasedAtUtc = now;
                    attempt.UpdatedAtUtc = now;
                }

                break;
            case TaskDisposition.Rejected:
                if (attempt is not null)
                {
                    attempt.Status = AssignmentAttemptStatus.Rejected;
                    attempt.ReleasedAtUtc = now;
                    attempt.UpdatedAtUtc = now;
                }

                break;
        }

        if (disposition == TaskDisposition.Progress)
            await TrackGoalVersionAsync(db, task, request.AssignmentId, request.AgentId, ct);
        await AppendEventAsync(db, task, request.AgentId, request.AssignmentId,
            request.ExecutionId, request.SessionId, request.TraceId, eventType, now, ct);
        await BackfillBindingAsync(db, task.TaskId, request.AssignmentId, request.ExecutionId, request.SessionId, ct);

        await db.SaveTaskChangesAsync(request.AgentId, ct, "agent");
        await submission.CommitAsync(ct);

        var isContainer = await db.WorkspaceTasks
            .AsNoTracking()
            .AnyAsync(t => t.WorkspaceId == task.WorkspaceId && t.ParentTaskId == task.TaskId, ct);

        return BuildMutationResult(task, request.AssignmentId, request.Disposition,
            TaskWireMaps.EventTypeToString(eventType), attempt?.Status.ToString() ?? string.Empty, isContainer);
    }

    /// <summary>
    /// ADR-092 §6.2（G92-1 刀 B / P5）：判断该 Task 的完成权是否属于 Goal 结算事务——存在
    /// status=active 的 task_goal_bindings，且其 GoalRun 尚未进入终态。绑定终结（结算完成或
    /// 结算失败）后该旁路自动重新开放：那时的 Task 不再被任何运行中的 Goal 持有。
    /// </summary>
    private static async Task<bool> IsCompletionOwnedByGoalSettlementAsync(
        PlatformDbContext db,
        WorkspaceTaskEntity task,
        CancellationToken ct)
    {
        var boundGoalRunIds = await db.TaskGoalBindings
            .Where(b => b.WorkspaceId == task.WorkspaceId
                && b.TaskId == task.TaskId
                && b.Status == "active")
            .Select(b => b.GoalRunId)
            .ToListAsync(ct);
        if (boundGoalRunIds.Count == 0)
            return false;

        var goalStatuses = await db.GoalRuns
            .Where(g => boundGoalRunIds.Contains(g.GoalRunId))
            .Select(g => g.Status)
            .ToListAsync(ct);
        return goalStatuses.Any(status => !GoalStateMachine.IsTerminal(status));
    }

    // ── 映射与帮助 ──────────────────────────────────────────

    private static async Task AppendEventAsync(
        PlatformDbContext db,
        WorkspaceTaskEntity task,
        string? agentId,
        string assignmentId,
        string? executionId,
        string? sessionId,
        string? traceId,
        TaskEventType eventType,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var nextSequence = await db.TaskEvents
            .Where(e => e.TaskId == task.TaskId)
            .MaxAsync(e => (long?)e.Sequence, ct) ?? 0;

        db.TaskEvents.Add(new TaskEventEntity
        {
            EventId = Guid.NewGuid().ToString("N"),
            TaskId = task.TaskId,
            WorkspaceId = task.WorkspaceId,
            Sequence = nextSequence + 1,
            EventType = eventType,
            AssignmentId = assignmentId,
            AgentId = agentId,
            ExecutionId = executionId,
            SessionId = sessionId,
            TraceId = traceId,
            CreatedAtUtc = now,
        });
    }

    // A claim or progress report changes the CAS version without revising the delivery contract.
    private static async Task TrackGoalVersionAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        string assignment, string agent, CancellationToken ct)
    {
        var binding = await db.TaskGoalBindings.SingleOrDefaultAsync(b => b.WorkspaceId == task.WorkspaceId &&
            b.TaskId == task.TaskId && b.Status == "active" && b.AssignmentId == assignment &&
            b.AgentInstanceId == agent && b.ExpectedTaskVersion == task.Version - 1, ct);
        if (binding != null) binding.ExpectedTaskVersion = task.Version;
    }

    private static async Task BackfillBindingAsync(
        PlatformDbContext db,
        string taskId,
        string assignmentId,
        string? executionId,
        string? sessionId,
        CancellationToken ct,
        DateTimeOffset? startedAt = null,
        string? worktree = null,
        string? branch = null)
    {
        if (executionId is null && sessionId is null && startedAt is null)
        {
            return;
        }

        var binding = await db.TaskExecutionBindings
            .SingleOrDefaultAsync(b => b.TaskId == taskId && b.AssignmentId == assignmentId, ct);
        if (binding is null)
        {
            return;
        }

        binding.StartedAtUtc ??= startedAt;
        binding.Worktree ??= worktree;
        binding.Branch ??= branch;

        // 幂等回填：仅在 null 时写入（重复 update 不覆盖）。
        if (executionId is not null && binding.ExecutionId is null)
        {
            binding.ExecutionId = executionId;
        }

        if (sessionId is not null && binding.SessionId is null)
        {
            binding.SessionId = sessionId;
        }
    }

    private static async Task<TaskAgentAssignmentSummary?> BuildAssignmentSummaryAsync(
        PlatformDbContext db,
        WorkspaceTaskEntity task,
        CancellationToken ct)
    {
        if (task.ActiveAssignmentId is null)
        {
            return null;
        }

        var attempt = await db.TaskAssignmentAttempts
            .AsNoTracking()
            .SingleOrDefaultAsync(a => a.AttemptId == task.ActiveAssignmentId, ct);
        if (attempt is null)
        {
            return null;
        }

        var binding = await db.TaskExecutionBindings
            .AsNoTracking()
            .SingleOrDefaultAsync(b => b.TaskId == task.TaskId && b.AssignmentId == task.ActiveAssignmentId, ct);

        return new TaskAgentAssignmentSummary
        {
            AssignmentId = attempt.AttemptId,
            AgentId = attempt.AgentId,
            Status = attempt.Status.ToString(),
            RejectionReason = null,
            DeliveryId = binding?.DeliveryId,
            ExecutionId = binding?.ExecutionId,
            SessionId = binding?.SessionId,
            RunId = null,
            TraceId = null,
        };
    }

    private static TaskAgentMutationResult BuildMutationResult(
        WorkspaceTaskEntity task,
        string assignmentId,
        string disposition,
        string eventWire,
        string assignmentStatus,
        bool isContainer)
        => new()
        {
            TaskId = task.TaskId,
            TaskNumber = task.TaskNumber, SubtaskNumber = task.SubtaskNumber, DisplayKey = task.DisplayKey,
            DefectSeverity = task.DefectSeverity,
            Disposition = disposition,
            Status = TaskWireMaps.StatusToString(task.Status),
            Version = task.Version,
            AssignmentId = assignmentId,
            AssignmentStatus = assignmentStatus,
            Event = eventWire,
            BoardColumn = TaskWireMaps.BoardColumnToString(TaskStateMachine.ProjectBoardColumn(task.Status)),
            BlockerKind = task.BlockerKind,
            BlockerReason = task.BlockerReason,
            ProgressPercent = task.ProgressPercent,
            ProgressSummary = task.ProgressSummary,
            // Stage 3（D5/D2 收口）：执行者侧（task_claim / task_update）只读父层级投影；
            // 写入口仍仅在管理者侧 ManageTasksTool（D5）。
            ParentTaskId = task.ParentTaskId,
            IsContainer = isContainer,
        };

    private static TaskAgentListItem ToListItem(WorkspaceTaskEntity t, bool isContainer)
        => new()
        {
            TaskId = t.TaskId,
            TaskNumber = t.TaskNumber, SubtaskNumber = t.SubtaskNumber, DisplayKey = t.DisplayKey,
            Title = t.Title,
            DefectSeverity = t.DefectSeverity,
            Status = TaskWireMaps.StatusToString(t.Status),
            BoardColumn = SafeProjectBoardColumn(t.Status),
            Priority = TaskWireMaps.PriorityToString(t.Priority),
            ExecutionWindow = TaskWireMaps.ExecutionWindowToString(t.ExecutionWindow),
            ActiveAssignmentId = t.ActiveAssignmentId,
            ProgressPercent = t.ProgressPercent,
            DueAtUtc = t.DueAtUtc,
            UpdatedAtUtc = t.UpdatedAtUtc,
            Version = t.Version,
            // Stage 2（D5/D2）：执行者侧只读暴露——父 ID 与容器标记；执行者侧无任何父子关系写参数。
            ParentTaskId = t.ParentTaskId,
            IsContainer = isContainer,
        };

    private static TaskAgentTaskDetail ToTaskDetail(WorkspaceTaskEntity t, TaskHierarchyCounts childCounts)
        => new()
        {
            TaskId = t.TaskId,
            TaskNumber = t.TaskNumber, SubtaskNumber = t.SubtaskNumber, DisplayKey = t.DisplayKey,
            WorkspaceId = t.WorkspaceId,
            Title = t.Title,
            Description = t.Description,
            AcceptanceCriteria = t.AcceptanceCriteria,
            DeliveryRevision = t.DeliveryRevision,
            CurrentGateRunId = t.CurrentGateRunId,
            HistoricalUnverified = t.CompletionReceiptId == null && (t.Status == WorkspaceTaskStatus.Completed ||
                (t.Status == WorkspaceTaskStatus.Archived && t.CompletedAtUtc != null)),
            Status = TaskWireMaps.StatusToString(t.Status),
            BoardColumn = SafeProjectBoardColumn(t.Status),
            Archived = TaskStateMachine.IsHistoryOnly(t.Status),
            Priority = TaskWireMaps.PriorityToString(t.Priority),
            ExecutionWindow = TaskWireMaps.ExecutionWindowToString(t.ExecutionWindow),
            PreferredAgentId = t.PreferredAgentId,
            TaskType = t.TaskType,
            ParallelGroup = t.ParallelGroup,
            WorkItemKind = string.IsNullOrWhiteSpace(t.WorkItemKind) ? "task" : t.WorkItemKind,
            ModuleId = t.ModuleId,
            MilestoneId = t.MilestoneId,
            Resolution = t.Resolution,
            ConvertedToTaskId = t.ConvertedToTaskId,
            DefectSeverity = t.DefectSeverity,
            RequiredCapabilityIds = DeserializeCapabilities(t.RequiredCapabilitiesJson),
            RequiredProviderId = t.RequiredProviderId,
            RequiredModelId = t.RequiredModelId,
            AllowAgentFallback = t.AllowAgentFallback,
            AutoDispatchEnabled = t.AutoDispatchEnabled,
            DispatchPolicyTemplateId = t.DispatchPolicyTemplateId,
            VerificationRulePackIds = StageStorage.Read<string[]>(t.VerificationRulePackIdsJson ?? "[]"),
            ActiveAssignmentId = t.ActiveAssignmentId,
            NotBeforeUtc = t.NotBeforeUtc,
            DueAtUtc = t.DueAtUtc,
            NextEligibleAtUtc = t.NextEligibleAtUtc,
            SortOrder = t.SortOrder,
            ProgressPercent = t.ProgressPercent,
            ProgressSummary = t.ProgressSummary,
            BlockerKind = t.BlockerKind,
            BlockerReason = t.BlockerReason,
            FailureCode = t.FailureCode,
            FailureReason = t.FailureReason,
            Origin = t.Origin.HasValue ? TaskWireMaps.OriginToString(t.Origin.Value) : null,
            Version = t.Version,
            CreatedBy = t.CreatedBy,
            UpdatedBy = t.UpdatedBy,
            CreatedAtUtc = t.CreatedAtUtc,
            UpdatedAtUtc = t.UpdatedAtUtc,
            CompletedAtUtc = t.CompletedAtUtc,
            FailedAtUtc = t.FailedAtUtc,
            ArchivedAtUtc = t.ArchivedAtUtc,
            // Stage 2（D5/D2/D3）：执行者侧只读父层级投影；计数仅展示，不参与任何状态派生。
            ParentTaskId = t.ParentTaskId,
            IsContainer = childCounts.Total > 0,
            ChildTaskCount = childCounts.Total,
            CompletedChildCount = childCounts.Terminal,
        };

    private static TaskAgentEventSummary ToEventSummary(TaskEventEntity e)
        => new()
        {
            EventId = e.EventId,
            Sequence = e.Sequence,
            EventType = TaskWireMaps.EventTypeToString(e.EventType),
            AssignmentId = e.AssignmentId,
            ActorId = e.ActorId,
            Changes = TaskEventEntity.ReadChanges(e.DetailJson),
            CreatedAtUtc = e.CreatedAtUtc,
        };

    private static string? SafeProjectBoardColumn(WorkspaceTaskStatus status)
        => TaskStateMachine.IsHistoryOnly(status)
            ? null
            : TaskWireMaps.BoardColumnToString(TaskStateMachine.ProjectBoardColumn(status));

    private static IReadOnlyList<string> DeserializeCapabilities(string json)
    {
        try
        {
            return (JsonSerializer.Deserialize<string[]>(json) ?? [])
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static TaskEventType EventTypeForDisposition(TaskDisposition disposition) => disposition switch
    {
        TaskDisposition.Accept => TaskEventType.TaskAccepted,
        TaskDisposition.Progress => TaskEventType.TaskProgressed,
        TaskDisposition.Todo => TaskEventType.TaskReady,
        TaskDisposition.Blocked or TaskDisposition.NeedsApproval => TaskEventType.TaskBlocked,
        TaskDisposition.Rejected => TaskEventType.TaskAssignmentRejected,
        _ => throw new ArgumentOutOfRangeException(nameof(disposition), disposition, "未知 disposition。"),
    };

    private static string DispositionToString(TaskDisposition disposition) => disposition switch
    {
        TaskDisposition.Accept => "accept",
        TaskDisposition.Progress => "progress",
        TaskDisposition.Todo => "todo",
        TaskDisposition.Blocked => "blocked",
        TaskDisposition.NeedsApproval => "needs_approval",
        TaskDisposition.Rejected => "rejected",
        TaskDisposition.Completed => "completed",
        _ => throw new ArgumentOutOfRangeException(nameof(disposition), disposition, "未知 disposition。"),
    };

    private static TaskDisposition ParseDisposition(string? value) => value switch
    {
        "accept" => TaskDisposition.Accept,
        "progress" => TaskDisposition.Progress,
        "todo" => TaskDisposition.Todo,
        "blocked" => TaskDisposition.Blocked,
        "needs_approval" => TaskDisposition.NeedsApproval,
        "rejected" => TaskDisposition.Rejected,
        "completed" => TaskDisposition.Completed,
        _ => throw new TaskStoreException(
            TaskErrorCode.TaskInvalidDisposition,
            $"Unknown disposition wire value '{value}'."),
    };

    private static (long SortOrder, string TaskId)? ParseCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return null;
        }

        var parts = cursor.Split('|', 2);
        if (parts.Length != 2
            || !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sortOrder)
            || string.IsNullOrWhiteSpace(parts[1]))
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskInvalidCursor,
                $"Invalid cursor '{cursor}'. Expected format '{{sortOrder}}|{{taskId}}'.");
        }

        return (sortOrder, parts[1]);
    }
}
