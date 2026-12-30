using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// TB-03: WorkspaceTask Command 服务 — 封装「状态机校验 + Store CAS + Assignment 记录 + AppendEvent」原子语义。
/// <para>
/// 命令端点（Assign/RunNow/Cancel/Reopen/Archive/MarkFailed/Resume/Requeue）需要把状态迁移、
/// 版本递增、事件追加、Assignment 记录/释放放进同一提交单元。TB-01 冻结的 <see cref="ITaskStore"/>
/// 不含状态迁移方法（UpdateTaskRequest 无法改 status / active_assignment_id），故本服务对命令转换
/// 直接通过 <see cref="IDbContextFactory{TContext}"/> 操作 EF 模型，一次 SaveChanges 原子提交，
/// CAS 用「读当前 version → 比对 → 更新 version+1」实现（单写者语义，与 SqliteWorkspaceTaskStore 的 CAS 一致）。
/// </para>
/// </summary>
public sealed partial class TaskCommandService(
    ITaskStore store,
    IDbContextFactory<PlatformDbContext> dbFactory,
    PuddingCode.Pipelines.ITaskPipelineService? pipelines = null,
    PuddingCode.Platform.IExecutionControlService? controls = null,
    Goals.GoalRunStore? goals = null,
    PuddingCode.Scheduling.IAgentAvailabilityProjectionStore? availability = null,
    ILogger<TaskCommandService>? logger = null,
    WorkspaceAgentFileService? agents = null,
    IOptionsMonitor<TaskGateOptions>? gates = null)
{
    private readonly ITaskStore _store = store;
    private readonly IDbContextFactory<PlatformDbContext> _dbFactory = dbFactory;

    /// <summary>PATCH：状态机校验（非终态保持当前状态）+ Store CAS 更新（task.updated 事件）。
    /// <para>B1：可选 <paramref name="status"/> 非空且 != 当前状态时，经 <see cref="TaskStateMachine.CanTransition"/> 校验后原子迁移状态 + 字段更新 + 事件。</para>
    /// </summary>
    public async Task<WorkspaceTask> PatchAsync(
        string workspaceId,
        string taskId,
        int expectedVersion,
        string? title,
        string? description,
        string? acceptanceCriteria,
        TaskPriority? priority,
        TaskExecutionWindow? executionWindow,
        string? preferredAgentId,
        DateTimeOffset? notBeforeUtc,
        DateTimeOffset? dueAtUtc,
        long? sortOrder,
        WorkspaceTaskStatus? status = null,
        string? updatedBy = null,
        CancellationToken ct = default,
        string? taskType = null,
        IReadOnlyList<string>? requiredCapabilityIds = null,
        string? requiredProviderId = null,
        string? requiredModelId = null,
        bool? allowAgentFallback = null,
        bool? autoDispatchEnabled = null,
        TaskWritePlan? writePlan = null,
        WorkItemKind? workItemKind = null,
        string? moduleId = null,
        bool clearModule = false,
        string? milestoneId = null,
        bool clearMilestone = false,
        DefectSeverity? defectSeverity = null,
        bool clearDefectSeverity = false,
        string? dispatchPolicyTemplateId = null,
        string[]? verificationRulePackIds = null,
        string? parallelGroup = null,
        TaskDependencyEdit? dependencies = null)
    {
        var current = await _store.GetTaskAsync(workspaceId, taskId, ct);
        if (current is null)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskNotFound,
                $"Task '{taskId}' not found.",
                taskId,
                expectedVersion,
                null);
        }

        TaskTriage.CheckEdit(current, workItemKind, autoDispatchEnabled, dispatchPolicyTemplateId);
        if (current.TriageState != TaskTriage.Accepted && status.HasValue && status != current.Status &&
            status is not (WorkspaceTaskStatus.Cancelled or WorkspaceTaskStatus.Archived))
            throw TaskTriage.Required(taskId);
        var plan = TaskWritePlans.Merge(current.WritePlan, writePlan);
        // 无状态迁移（status 缺省或 target == current）：纯字段更新（现状不变，task.updated）。
        if (status is null || (status.Value == current.Status && status != WorkspaceTaskStatus.Completed))
        {
            if (!TaskStateMachine.TryApplyCommand(current.Status, TaskCommand.Update, out _))
            {
                throw new TaskStoreException(
                    TaskErrorCode.TaskInvalidTransition,
                    $"Task '{taskId}' in terminal status '{current.Status}' cannot be updated.",
                    taskId,
                    expectedVersion,
                    current.Version);
            }

            return await _store.UpdateTaskAsync(new UpdateTaskRequest
            {
                TaskId = taskId,
                ExpectedVersion = expectedVersion,
                Title = title,
                Description = description,
                AcceptanceCriteria = acceptanceCriteria,
                WritePlan = plan,
                ParallelGroup = parallelGroup,
                Dependencies = dependencies,
                Priority = priority,
                ExecutionWindow = executionWindow,
                PreferredAgentId = preferredAgentId,
                TaskType = taskType,
                WorkItemKind = workItemKind,
                ModuleId = moduleId,
                ClearModule = clearModule,
                MilestoneId = milestoneId,
                ClearMilestone = clearMilestone,
                DefectSeverity = defectSeverity,
                ClearDefectSeverity = clearDefectSeverity,
                RequiredCapabilityIds = requiredCapabilityIds,
                RequiredProviderId = requiredProviderId,
                RequiredModelId = requiredModelId,
                AllowAgentFallback = allowAgentFallback,
                AutoDispatchEnabled = autoDispatchEnabled,
                DispatchPolicyTemplateId = dispatchPolicyTemplateId,
                VerificationRulePackIds = verificationRulePackIds,
                NotBeforeUtc = notBeforeUtc,
                DueAtUtc = dueAtUtc,
                SortOrder = sortOrder,
                UpdatedBy = updatedBy,
            }, ct);
        }

        // 显式状态迁移：严格 CanTransition 校验（终态出边天然禁止，Failed→Ready 只能 Reopen）。
        var target = status.Value;
        if (target == WorkspaceTaskStatus.Completed)
        {
            await using var check = await _dbFactory.CreateDbContextAsync(ct);
            var row = await check.WorkspaceTasks.SingleAsync(t => t.TaskId == taskId && t.WorkspaceId == workspaceId, ct);
            await TaskEvidence.RequireCloseAsync(check, row, updatedBy ?? "", ct, record: false);
            var facts = await TaskConclusionGate.ReadAsync(check, row, ct);
            var (_, gap) = await TaskConclusionGate.InspectAsync(check, row, facts, ct);
            throw new TaskStoreException(TaskErrorCode.CompletionRequiresGate,
                (gap ?? "") + "不能直接改为已完成，请从详情发起验收。", taskId, expectedVersion, row.Version);
        }
        if (!TaskStateMachine.CanTransition(current.Status, target))
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskInvalidTransition,
                $"Task '{taskId}' cannot transition from '{current.Status}' to '{target}'.",
                taskId,
                expectedVersion,
                current.Version);
        }

        if (current.Version != expectedVersion)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskVersionConflict,
                $"Task '{taskId}' version conflict: expected {expectedVersion}, actual {current.Version}.",
                taskId,
                expectedVersion,
                current.Version);
        }

        var now = DateTimeOffset.UtcNow;
        var eventType = EventTypeForStatus(target);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var entity = await db.WorkspaceTasks
            .SingleOrDefaultAsync(t => t.TaskId == taskId && t.WorkspaceId == workspaceId, ct)
            ?? throw new TaskStoreException(
                TaskErrorCode.TaskNotFound,
                $"Task '{taskId}' not found.",
                taskId,
                expectedVersion,
                null);

        // 防御性二次 CAS（与读取同一上下文；单写者语义下与首次判定等价）。
        if (entity.Version != expectedVersion)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskVersionConflict,
                $"Task '{taskId}' version conflict: expected {expectedVersion}, actual {entity.Version}.",
                taskId,
                expectedVersion,
                entity.Version);
        }

        if (RequiresDispatch(target))
            throw TaskConclusionGate.Conflict(taskId, "请通过指派和认领开始执行，不能手动切换到执行状态。");
        if (target is WorkspaceTaskStatus.Cancelled or WorkspaceTaskStatus.Archived)
            await RequireEndableAsync(db, entity, false, ct);
        else
            await RequireNoOpenAssignmentAsync(db, entity, ct);
        if (target == WorkspaceTaskStatus.Failed)
            await RequireNoRunningProcessAsync(db, entity, ct);

        if (!clearModule && !string.IsNullOrWhiteSpace(moduleId))
            await SqliteWorkspaceTaskStore.EnsureModuleExistsAsync(db, workspaceId, moduleId.Trim(), ct);
        if (!clearMilestone && !string.IsNullOrWhiteSpace(milestoneId))
            await SqliteWorkspaceTaskStore.EnsureMilestoneExistsAsync(db, workspaceId, milestoneId.Trim(), ct);

        if (entity.LockedCriteria != null && acceptanceCriteria != null && acceptanceCriteria != entity.LockedCriteria)
            throw TaskConclusionGate.Conflict(taskId, "业务验收标准已锁定。");
        if (target == WorkspaceTaskStatus.Closed)
            await TaskEvidence.RequireCloseAsync(db, entity, updatedBy ?? "", ct);
        ApplyFieldUpdates(entity, title, description, acceptanceCriteria, priority, executionWindow,
            preferredAgentId, notBeforeUtc, dueAtUtc, sortOrder, taskType, requiredCapabilityIds,
            requiredProviderId, requiredModelId, allowAgentFallback, workItemKind, moduleId, clearModule,
            milestoneId, clearMilestone, defectSeverity, clearDefectSeverity);
        if (parallelGroup != null) entity.ParallelGroup = SqliteWorkspaceTaskStore.ParallelGroup(parallelGroup);
        if (plan != null) entity.WritePlanJson = TaskWritePlans.Serialize(plan);
        if (autoDispatchEnabled.HasValue)
            entity.AutoDispatchEnabled = autoDispatchEnabled.Value;
        if (dispatchPolicyTemplateId != null) entity.DispatchPolicyTemplateId = dispatchPolicyTemplateId;
        if (verificationRulePackIds != null) entity.VerificationRulePackIdsJson = System.Text.Json.JsonSerializer.Serialize(verificationRulePackIds);

        if (dispatchPolicyTemplateId != null || verificationRulePackIds != null)
            await TaskStageService.SyncPatch(db, entity, updatedBy, verificationRulePackIds != null, ct);
        entity.Status = target;
        entity.Version += 1;
        entity.UpdatedAtUtc = now;
        if (!string.IsNullOrWhiteSpace(updatedBy))
        {
            entity.UpdatedBy = updatedBy;
        }

        switch (target)
        {
            case WorkspaceTaskStatus.Failed:
                entity.FailedAtUtc = now;
                break;
            case WorkspaceTaskStatus.Archived:
                entity.ArchivedAtUtc = now;
                break;
        }

        var nextSequence = await db.TaskEvents
            .Where(e => e.TaskId == taskId)
            .MaxAsync(e => (long?)e.Sequence, ct) ?? 0;

        db.TaskEvents.Add(new TaskEventEntity
        {
            EventId = Guid.NewGuid().ToString("N"),
            TaskId = taskId,
            WorkspaceId = workspaceId,
            Sequence = nextSequence + 1,
            EventType = eventType,
            CreatedAtUtc = now,
        });

        await db.SaveTaskChangesAsync(updatedBy, ct);
        if (dependencies != null)
            await TaskDependencyStore.ApplyAsync(db, workspaceId, taskId, dependencies, now, ct);
        await tx.CommitAsync(ct);

        return (await _store.GetTaskAsync(workspaceId, taskId, ct))!;
    }

    /// <summary>命令原子流程（Assign/RunNow/Cancel/Reopen/Archive/MarkFailed/Resume/Requeue）。</summary>
    public async Task<WorkspaceTask> ApplyCommandAsync(
        string workspaceId,
        string taskId,
        TaskCommand command,
        int expectedVersion,
        string? agentId = null,
        string? windowDecision = null,
        string? reason = null,
        string? updatedBy = null,
        CancellationToken ct = default,
        bool force = false,
        string? launchInstruction = null,
        bool skipDispatch = false,
        string? worktree = null,
        string? branch = null)
    {
        if (skipDispatch && command != TaskCommand.Assign)
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "skip_dispatch 仅适用于 assign 命令。", taskId);
        string? normalizedWorktree = null;
        if (worktree != null || branch != null)
        {
            if (command != TaskCommand.Assign || !TaskStageCheckBinding.ValidPath(worktree) ||
                !TaskStageCheckBinding.ValidBranch(branch))
                throw new TaskStoreException(TaskErrorCode.PolicyInvalid,
                    "assign 绑定工作树时请同时填写工作树绝对路径和有效的分支名。", taskId);
            normalizedWorktree = TaskStageCheckBinding.Normalize(worktree!);
        }

        var current = await _store.GetTaskAsync(workspaceId, taskId, ct);
        if (current is null)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskNotFound,
                $"Task '{taskId}' not found.",
                taskId,
                expectedVersion,
                null);
        }

        if (command is TaskCommand.Assign or TaskCommand.RunNow or TaskCommand.Requeue or TaskCommand.Resume)
            TaskTriage.RequireDispatch(current);

        // Stage 2（D2/D4）：容器母卡语义。归档/取消母卡时若存在未终态子卡，
        // 默认 fail-closed 拒绝（task.has_non_terminal_children）；显式 force 才级联。
        // 只读快照：本判定不写库、不改任何 Status（D3 禁止母卡状态从子卡派生）。
        bool cascade = force && command is TaskCommand.Cancel or TaskCommand.Archive;
        List<WorkspaceTaskEntity> children = cascade
            ? []
            : await ListChildrenAsync(workspaceId, taskId, ct);
        if (command is TaskCommand.Close or TaskCommand.Cancel or TaskCommand.Archive)
        {
            var rejection = TaskHierarchyRules.ValidateArchiveOrCancel(taskId, ToHierarchyViews(children), cascade);
            if (rejection is not null)
            {
                var counts = TaskHierarchyRules.CountChildren(taskId, ToHierarchyViews(children));
                throw new TaskStoreException(
                    rejection.Value,
                    command == TaskCommand.Close
                        ? $"还有 {counts.NonTerminal} 个未结束子任务，请先处理。"
                        : $"Task '{taskId}' still has {counts.NonTerminal} non-terminal child task(s); pass force=true to cascade cancel them before {command}.",
                    taskId,
                    expectedVersion,
                    current.Version);
            }
        }

        WorkspaceTaskStatus next;
        if (command == TaskCommand.Assign && skipDispatch)
        {
            if (current.Status is not (WorkspaceTaskStatus.Backlog or WorkspaceTaskStatus.Ready))
            {
                throw new TaskStoreException(
                    TaskErrorCode.TaskInvalidTransition,
                    $"Command '{command}' (skip_dispatch) is not valid for task '{taskId}' in status '{current.Status}'.",
                    taskId,
                    expectedVersion,
                    current.Version);
            }
            next = WorkspaceTaskStatus.Assigned;
        }
        else if (!TaskStateMachine.TryApplyCommand(current.Status, command, out next))
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskInvalidTransition,
                $"Command '{command}' is not valid for task '{taskId}' in status '{current.Status}'.",
                taskId,
                expectedVersion,
                current.Version);
        }

        if (current.Version != expectedVersion)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskVersionConflict,
                $"Task '{taskId}' version conflict: expected {expectedVersion}, actual {current.Version}.",
                taskId,
                expectedVersion,
                current.Version);
        }

        var now = DateTimeOffset.UtcNow;
        var eventType = command == TaskCommand.Assign && skipDispatch
            ? TaskEventType.TaskAssigned
            : EventTypeFor(command);
        var assignmentId = command is TaskCommand.Assign or TaskCommand.RunNow
            ? Guid.NewGuid().ToString("N")
            : null;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var entity = await db.WorkspaceTasks
            .SingleOrDefaultAsync(t => t.TaskId == taskId && t.WorkspaceId == workspaceId, ct)
            ?? throw new TaskStoreException(
                TaskErrorCode.TaskNotFound,
                $"Task '{taskId}' not found.",
                taskId,
                expectedVersion,
                null);

        // 防御性二次 CAS（与读取同一上下文；单写者语义下与首次判定等价）。
        if (entity.Version != expectedVersion)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskVersionConflict,
                $"Task '{taskId}' version conflict: expected {expectedVersion}, actual {entity.Version}.",
                taskId,
                expectedVersion,
                entity.Version);
        }

        if (assignmentId != null && !TaskTriage.CanDispatch(entity)) throw TaskTriage.Required(taskId);
        if (assignmentId != null && await Pipelines.TaskStartCommand.HasPipelinesAsync(db, ct) &&
            await Pipelines.TaskStartCommand.OwnerAsync(db, entity, ct) is { Kind: "pipeline" } run)
            throw TaskConclusionGate.Conflict(taskId, $"已有工作流 {run.Id}，请打开该运行。");
        if (assignmentId != null && entity.CurrentGateRunId != null)
            throw TaskConclusionGate.Conflict(taskId, "当前交付正在验收，不能重复派发。");
        if (assignmentId != null || command is TaskCommand.Resume or TaskCommand.Requeue or TaskCommand.Reopen)
            await RequireNoOpenAssignmentAsync(db, entity, ct);
        if (command == TaskCommand.Close)
            await TaskEvidence.RequireCloseAsync(db, entity, updatedBy ?? "", ct);
        if (command == TaskCommand.Reopen && entity.LockedCriteria != null) entity.DeliveryRevision++;
        var retiring = command == TaskCommand.Close ? await StoppedPolicyWaitAsync(db, entity, ct) : null;
        if (command is TaskCommand.Close or TaskCommand.Cancel or TaskCommand.Archive)
            await RequireEndableAsync(db, entity, cascade, ct, retiring?.AttemptId);
        if (command == TaskCommand.MarkFailed)
            await RequireNoRunningProcessAsync(db, entity, ct);
        if (command == TaskCommand.Close)
        {
            RequireActor(taskId, updatedBy);
            if (string.IsNullOrWhiteSpace(reason))
                throw new TaskStoreException(TaskErrorCode.TaskReasonRequired, "请填写关闭原因。", taskId);
            if (retiring != null)
            {
                // The existing revision trigger supersedes the queued gate in the same commit.
                retiring.Status = AssignmentAttemptStatus.Cancelled;
                retiring.ReleasedAtUtc = retiring.UpdatedAtUtc = now;
                entity.ActiveAssignmentId = null;
                entity.AutoDispatchEnabled = false;
            }
        }
        entity.Status = next;
        entity.Version += 1;
        entity.UpdatedAtUtc = now;
        if (!string.IsNullOrWhiteSpace(updatedBy))
        {
            entity.UpdatedBy = updatedBy;
        }

        // Stage 2（D4）级联：先把母卡的未终态子卡走 cancel（单层：子卡即叶子），再归档/取消母卡。
        // 级联与母卡转换在同一 SaveChanges 内原子提交；级联只做状态迁移 + 事件，绝不做硬删。
        if (cascade)
        {
            await CascadeCancelNonTerminalChildrenAsync(db, workspaceId, taskId, now, updatedBy, ct);
        }

        switch (command)
        {
            case TaskCommand.Assign or TaskCommand.RunNow:
            {
                ArgumentNullException.ThrowIfNull(agentId);
                if (agents != null && agentId.StartsWith("crew.", StringComparison.Ordinal))
                {
                    if (await agents.CrewManifestAsync(workspaceId, agentId, ct) is not
                        { Lifecycle: "TaskBound", IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null,
                            BoundTaskId: { } bound, Crew: { OwnerId: not null } crew } ||
                        bound != taskId && bound != entity.ParentTaskId)
                        throw TaskConclusionGate.Conflict(taskId, "队员已停用或不属于当前任务。");
                    var plan = TaskWritePlans.Read(entity.WritePlanJson);
                    if (plan?.WriteScopes is not { Length: > 0 } && crew.WriteScopes.Length > 0)
                    {
                        plan = TaskWritePlans.Merge(plan, new(null, crew.WriteScopes, null, null));
                        entity.WritePlanJson = TaskWritePlans.Serialize(plan);
                        // 子卡可能在首次指派时才从队员继承目录，匹配仍以卡上的显式模块为先。
                        if (entity.ParentTaskId != null && entity.ModuleId == null && plan?.WriteScopes is { Length: > 0 } paths)
                            entity.ModuleId = await TaskModuleStore.MatchAsync(db, workspaceId, paths, ct);
                    }
                }
                // ── TB-05：同事务追加 DispatchOutbox（skipDispatch=true 时直接落 Assigned 不重复触发系统派单）──
                if (skipDispatch)
                {
                    entity.PreferredAgentId = agentId;
                    var last = await db.TaskAssignmentAttempts.Where(a => a.TaskId == entity.TaskId)
                        .MaxAsync(a => (int?)a.AttemptNumber, ct) ?? 0;
                    db.TaskAssignmentAttempts.Add(new()
                    {
                        AttemptId = assignmentId!,
                        TaskId = entity.TaskId,
                        WorkspaceId = entity.WorkspaceId,
                        AgentId = agentId,
                        AttemptNumber = last + 1,
                        Status = AssignmentAttemptStatus.Assigned,
                        WindowDecision = windowDecision,
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now
                    });
                    entity.ActiveAssignmentId = assignmentId;
                    // Peer ownership is resolved through the binding. A worktree is optional until claim.
                    db.TaskExecutionBindings.Add(new()
                    {
                        TaskId = entity.TaskId,
                        AssignmentId = assignmentId!,
                        DeliveryId = "direct:" + assignmentId,
                        Branch = normalizedWorktree == null ? null : branch,
                        Worktree = normalizedWorktree,
                        BoundAtUtc = now
                    });
                }
                else
                {
                    if (launchInstruction != null)
                    {
                        entity.PreferredAgentId = agentId;
                        await AgentSubscriptionStore.BindOwnerAsync(db, workspaceId, taskId, agentId, ct);
                    }
                    await ReserveDispatchAsync(db, entity, assignmentId!, agentId, now, windowDecision, ct, launchInstruction);
                }
                break;
            }
            case TaskCommand.Archive:
                entity.ArchivedAtUtc = now;
                break;
            case TaskCommand.MarkFailed:
                entity.FailedAtUtc = now;
                if (entity.ActiveAssignmentId is not null)
                {
                    var active = await db.TaskAssignmentAttempts
                        .SingleOrDefaultAsync(a => a.AttemptId == entity.ActiveAssignmentId, ct);
                    if (active is not null)
                    {
                        active.Status = AssignmentAttemptStatus.Failed;
                        active.ReleasedAtUtc = now;
                        active.UpdatedAtUtc = now;
                    }

                    entity.ActiveAssignmentId = null;
                }
                if (reason is not null)
                {
                    entity.FailureReason = reason;
                }

                break;
        }

        var nextSequence = await db.TaskEvents
            .Where(e => e.TaskId == taskId)
            .MaxAsync(e => (long?)e.Sequence, ct) ?? 0;

        db.TaskEvents.Add(new TaskEventEntity
        {
            EventId = Guid.NewGuid().ToString("N"),
            TaskId = taskId,
            WorkspaceId = workspaceId,
            Sequence = nextSequence + 1,
            EventType = eventType,
            AssignmentId = retiring?.AttemptId ?? assignmentId,
            CorrelationId = retiring == null ? null : entity.CurrentGateRunId,
            AgentId = agentId,
            NotifyUserId = command == TaskCommand.Close ? entity.ReporterUserId : null,
            DecisionCode = command == TaskCommand.Close ? "closed: " + reason!.Trim() : null,
            CreatedAtUtc = now,
        });

        await db.SaveTaskChangesAsync(updatedBy, ct);
        await tx.CommitAsync(ct);

        // Assignment and closure can advance the database-owned delivery revision.
        return (await _store.GetTaskAsync(workspaceId, taskId, ct))!;
    }

    /// <summary>
    /// 智能删除：无历史 Backlog 任务走硬删（返回 null），其余任意状态任务归档软删（返回归档后的任务）。
    /// <para>
    /// 删除是用户侧「移除无效任务」语义，不带 CAS（目标即移除，无需乐观锁）。归档路径从任意状态原子迁移到
    /// Archived：version+1、写 task.archived 事件、须先停止执行，保留完整审计历史。
    /// 已归档任务幂等成功（不重复写事件）。
    /// </para>
    /// </summary>
    public async Task<WorkspaceTask?> DeleteTaskAsync(
        string workspaceId,
        string taskId,
        string? updatedBy = null,
        CancellationToken ct = default,
        bool force = false)
    {
        var current = await _store.GetTaskAsync(workspaceId, taskId, ct);
        if (current is null)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskNotFound,
                $"Task '{taskId}' not found.",
                taskId);
        }

        // Stage 2（D4）：有子卡的母卡——fail-closed 拒绝或显式 force 级联；
        // 两条路都<b>禁止硬删</b>（硬删会让子卡 parent_task_id 悬空，破坏层级事实）。
        List<WorkspaceTaskEntity> children = force
            ? []
            : await ListChildrenAsync(workspaceId, taskId, ct);
        if (children.Count > 0)
        {
            var rejection = TaskHierarchyRules.ValidateArchiveOrCancel(taskId, ToHierarchyViews(children), force);
            if (rejection is not null)
            {
                var counts = TaskHierarchyRules.CountChildren(taskId, ToHierarchyViews(children));
                throw new TaskStoreException(
                    rejection.Value,
                    $"Task '{taskId}' still has {counts.NonTerminal} non-terminal child task(s); pass force=true to cascade cancel them before delete.",
                    taskId);
            }
        }

        // 无历史 Backlog 且无子卡 → 硬删（保留既有审计语义与 HardDeleteTaskAsync 判定）。
        if (children.Count == 0 && await _store.HardDeleteTaskAsync(workspaceId, taskId, ct))
        {
            return null;
        }

        // 已归档 → 幂等成功。
        if (current.Status == WorkspaceTaskStatus.Archived)
        {
            return current;
        }

        var now = DateTimeOffset.UtcNow;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var entity = await db.WorkspaceTasks
            .SingleOrDefaultAsync(t => t.TaskId == taskId && t.WorkspaceId == workspaceId, ct)
            ?? throw new TaskStoreException(
                TaskErrorCode.TaskNotFound,
                $"Task '{taskId}' not found.",
                taskId);

        await RequireEndableAsync(db, entity, force, ct);
        // Stage 2（D4）级联：force 时先把未终态子卡走 cancel（与母卡归档同一提交单元），
        // 然后母卡走归档（绝不硬删有子卡的任务）。
        if (force)
        {
            await CascadeCancelNonTerminalChildrenAsync(db, workspaceId, taskId, now, updatedBy, ct);
        }

        entity.Status = WorkspaceTaskStatus.Archived;
        entity.Version += 1;
        entity.UpdatedAtUtc = now;
        entity.ArchivedAtUtc = now;
        if (!string.IsNullOrWhiteSpace(updatedBy))
        {
            entity.UpdatedBy = updatedBy;
        }

        var nextSequence = await db.TaskEvents
            .Where(e => e.TaskId == taskId)
            .MaxAsync(e => (long?)e.Sequence, ct) ?? 0;

        db.TaskEvents.Add(new TaskEventEntity
        {
            EventId = Guid.NewGuid().ToString("N"),
            TaskId = taskId,
            WorkspaceId = workspaceId,
            Sequence = nextSequence + 1,
            EventType = TaskEventType.TaskArchived,
            CreatedAtUtc = now,
        });

        await db.SaveTaskChangesAsync(updatedBy, ct);
        await tx.CommitAsync(ct);

        return (await _store.GetTaskAsync(workspaceId, taskId, ct))!;
    }

    private static void RequireActor(string id, string? actor)
    {
        if (string.IsNullOrWhiteSpace(actor))
            throw new TaskStoreException(TaskErrorCode.CapabilityMissing, "请使用有权限的账号操作。", id);
    }

    private static bool RequiresDispatch(WorkspaceTaskStatus target) =>
        target is WorkspaceTaskStatus.Reserved or WorkspaceTaskStatus.Assigned or WorkspaceTaskStatus.InProgress;

    internal static List<string> ManualTransitions(WorkspaceTask task) =>
        task.ActiveAssignmentId != null ? [] : TaskStateMachine.GetAllowedTransitions(task.Status)
            .Where(target => !RequiresDispatch(target)).Select(TaskWireMaps.StatusToString).ToList();

    private static async Task RequireNoOpenAssignmentAsync(PlatformDbContext db, WorkspaceTaskEntity task, CancellationToken ct)
    {
        if (task.ActiveAssignmentId != null || await db.TaskAssignmentAttempts.AnyAsync(a =>
            a.WorkspaceId == task.WorkspaceId && a.TaskId == task.TaskId && a.ReleasedAtUtc == null, ct))
            throw TaskConclusionGate.Conflict(task.TaskId,
                "当前指派尚未结束。请在交付物中撤回未认领的指派，或由执行者提交验收。如需中止，请先停止执行。");
    }

    private static async Task RequireNoRunningProcessAsync(PlatformDbContext db, WorkspaceTaskEntity task, CancellationToken ct)
    {
        var facts = await TaskConclusionGate.ReadAsync(db, task, ct);
        if (facts.Executing || facts.Runs.Any(TaskConclusionGate.NeedsStop))
            throw TaskConclusionGate.Conflict(task.TaskId, "仍有执行在运行，请先停止执行。");
    }

    private static async Task RequireEndableAsync(PlatformDbContext db, WorkspaceTaskEntity task, bool cascade,
        CancellationToken ct, string? retiringAssignment = null)
    {
        var facts = await TaskConclusionGate.ReadAsync(db, task, ct, completingAssignment: retiringAssignment);
        facts.RequireStopped(task.TaskId);
        if (retiringAssignment != null && (facts.Approval || facts.WorkflowReady != null))
            throw TaskConclusionGate.Conflict(task.TaskId, "请先处理审批或工作流，再关闭任务。");
        if (!cascade && facts.OpenChildren > 0)
            throw new TaskStoreException(TaskErrorCode.TaskHasNonTerminalChildren,
                $"还有 {facts.OpenChildren} 个未结束子任务，请先处理。", task.TaskId);
    }

    internal static async Task ReserveDispatchAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        string assignmentId, string agentId, DateTimeOffset now, string? windowDecision, CancellationToken ct,
        string? launchInstruction = null)
    {
        if (!TaskTriage.CanDispatch(task)) throw TaskTriage.Required(task.TaskId);
        var last = await db.TaskAssignmentAttempts.Where(a => a.TaskId == task.TaskId)
            .MaxAsync(a => (int?)a.AttemptNumber, ct) ?? 0;
        db.TaskAssignmentAttempts.Add(new()
        {
            AttemptId = assignmentId, TaskId = task.TaskId, WorkspaceId = task.WorkspaceId,
            AgentId = agentId, AttemptNumber = last + 1, Status = AssignmentAttemptStatus.Reserved,
            WindowDecision = windowDecision, CreatedAtUtc = now, UpdatedAtUtc = now
        });
        task.ActiveAssignmentId = assignmentId;
        EnqueueDispatch(db, task, assignmentId, agentId, now, launchInstruction: launchInstruction);
    }

    internal static void EnqueueDispatch(PlatformDbContext db, WorkspaceTaskEntity entity, string assignmentId,
        string agentId, DateTimeOffset now, string? ticket = null, string? launchInstruction = null)
    {
        var taskId = entity.TaskId;
        var workspaceId = entity.WorkspaceId;
        var idempotencyKey = TaskDispatchIds.BuildIdempotencyKey(taskId, assignmentId);
        var envelope = new TaskInstructionEnvelope
        {
            IdempotencyKey = idempotencyKey,
            WorkspaceId = workspaceId,
            TaskId = taskId,
            DisplayKey = entity.DisplayKey,
            AssignmentId = assignmentId,
            AgentId = agentId,
            Origin = TaskInstructionEnvelope.OriginTaskManual,
            Priority = TaskWireMaps.PriorityToString(entity.Priority),
            ExecutionWindow = TaskWireMaps.ExecutionWindowToString(entity.ExecutionWindow),
            Title = entity.Title,
            Description = launchInstruction != null ? $"{entity.Description}\n\n{launchInstruction}" :
                ticket == null ? entity.Description : $"{entity.Description}\n自动验收退回单\n{ticket}",
            AcceptanceCriteria = entity.AcceptanceCriteria,
        };
        db.TaskDispatchOutbox.Add(new TaskDispatchOutboxEntity
        {
            IdempotencyKey = idempotencyKey,
            WorkspaceId = workspaceId,
            TaskId = taskId,
            AssignmentId = assignmentId,
            AgentId = agentId,
            Origin = TaskInstructionEnvelope.OriginTaskManual,
            EnvelopePayload = TaskDispatchSerialization.Serialize(envelope),
            Status = TaskDispatchOutboxStatuses.Pending,
            AttemptCount = 0,
            CreatedAtUtc = now,
        });
    }

    public async Task<TaskVerificationSubmission> SubmitVerificationAsync(string workspaceId, string taskId,
        int expectedVersion, string? actor, string? deliverableId = null, CancellationToken ct = default)
    {
        RequireActor(taskId, actor);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await LoadCurrentAsync(db, workspaceId, taskId, expectedVersion, ct);
        if (!TaskStateMachine.CanSubmitVerification(task.Status) || task.ActiveAssignmentId != null ||
            await db.TaskGoalBindings.AnyAsync(b => b.TaskId == taskId && b.WorkspaceId == workspaceId &&
                b.Status == "active", ct) ||
            await db.TaskAssignmentAttempts.AnyAsync(a => a.TaskId == taskId && a.WorkspaceId == workspaceId &&
                a.ReleasedAtUtc == null, ct))
            throw TaskConclusionGate.Conflict(taskId, "仅未指派的待办、待复盘任务可由管理者提交验收。");

        var requirements = TaskGateStore.Requirements(task);
        var post = await (from c in db.TaskComments join d in db.TaskPostDetails on c.CommentId equals d.CommentId
            where c.TaskId == taskId && c.WorkspaceId == workspaceId && d.Deliverable
            orderby c.Id descending
            select new { c.CommentId, c.AuthorId, c.Content, d.FileName, d.FileSize }).FirstOrDefaultAsync(ct);
        if (post == null || (deliverableId != null && deliverableId != post.CommentId) ||
            (string.IsNullOrWhiteSpace(post.Content) && post.FileSize == 0))
            throw TaskGateStore.Missing(task, "请提交本卡最新的正式交付留言或附件。");
        var result = await TaskGateStore.QueueAsync(db, task, actor!, "post", new { post, requirements },
            requirements.Select((_, index) => $"criterion-{index + 1}").ToArray(), ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<WorkspaceTask> CompleteTodoAsync(string workspaceId, string taskId, int version,
        string? actor, CancellationToken ct, bool undo = false)
    {
        RequireActor(taskId, actor);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await LoadCurrentAsync(db, workspaceId, taskId, version, ct);
        var facts = await TaskConclusionGate.ReadAsync(db, task, ct);
        if (!undo) await TaskEvidence.RequireCloseAsync(db, task, actor!, ct);
        if (await TaskConclusionGate.TodoRejectionAsync(db, task, facts, ct, undo) is { } rejected)
            throw rejected;

        if (undo)
        {
            // Never take a target status from the browser or rewind a newer conclusion.
            var previous = (WorkspaceTaskStatus?)await db.Database.SqlQuery<int?>($"""
                SELECT previous_status AS Value FROM task_todo_completions
                WHERE workspace_id={workspaceId} AND task_id={taskId} AND version={version}
                  AND delivery_revision={task.DeliveryRevision} AND actor_id={actor}
                """).SingleOrDefaultAsync(ct);
            if (previous is not (WorkspaceTaskStatus.Backlog or WorkspaceTaskStatus.Ready))
                throw TaskConclusionGate.Conflict(taskId, "无法撤销这次完成，请刷新并查看活动记录。");
            task.Status = previous.Value;
            task.CompletedAtUtc = null;
            await RecordActionAsync(db, task, actor!, TaskEventType.TaskReopened, "todo_reopened", null, ct);
        }
        else
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO task_todo_completions(workspace_id,task_id,version,previous_status,delivery_revision,actor_id)
                VALUES({workspaceId},{taskId},{version + 1},{(int)task.Status},{task.DeliveryRevision},{actor})
                """, ct);
            task.Status = WorkspaceTaskStatus.Completed;
            task.CompletedAtUtc = DateTimeOffset.UtcNow;
            await RecordActionAsync(db, task, actor!, TaskEventType.TaskCompleted, TaskConclusionGate.TodoCompleted, null, ct);
        }
        await tx.CommitAsync(ct);
        return (await _store.GetTaskAsync(workspaceId, taskId, ct))!;
    }

    public async Task<WorkspaceTask> ConcludeAsync(string workspaceId, string taskId, int version,
        string? actor, bool discussion, CancellationToken ct, string? expectedVerificationId = null)
    {
        RequireActor(taskId, actor);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await LoadCurrentAsync(db, workspaceId, taskId, version, ct);
        await TaskEvidence.RequireCloseAsync(db, task, actor!, ct);
        var facts = await TaskConclusionGate.ReadAsync(db, task, ct);
        string? receiptId = null;
        if (discussion)
        {
            await TaskConclusionGate.RequireDiscussionAsync(db, task, facts, ct);
            task.Status = WorkspaceTaskStatus.Closed;
        }
        else
        {
            var wait = await TaskGateQueue.WaitingForPolicyAsync(db, gates?.CurrentValue,
                workspaceId, taskId, task.CurrentGateRunId, ct);
            if (wait != null) throw TaskGateStore.Missing(task, wait.Message);
            var evidence = await TaskConclusionGate.InspectEvidenceAsync(db, task, facts, ct);
            var (verificationId, gap) = (evidence.Id, evidence.Gap);
            if (gap != null || verificationId == null)
                throw new TaskStoreException(TaskErrorCode.CompletionRequiresGate, gap ?? "缺少验收凭据。", taskId);
            if (task.Status is not (WorkspaceTaskStatus.Ready or WorkspaceTaskStatus.NeedsReview))
                throw TaskConclusionGate.Conflict(taskId, "只有待办或待复盘任务可以验收，请刷新任务。");
            if (expectedVerificationId != null && expectedVerificationId != verificationId)
                throw TaskConclusionGate.Conflict(taskId, "本次交付已变化，请刷新并重新核对证据。");
            await TaskGateStore.AcceptReceiptAsync(db, task, actor!, evidence, ct);
            receiptId = verificationId;
            task.Status = WorkspaceTaskStatus.Completed;
            task.CompletedAtUtc = DateTimeOffset.UtcNow;
        }
        await RecordActionAsync(db, task, actor!, discussion ? TaskEventType.TaskClosed : TaskEventType.TaskCompleted,
            discussion ? "discussion_resolved" : "acceptance_verified", receiptId, ct);
        await tx.CommitAsync(ct);
        return (await _store.GetTaskAsync(workspaceId, taskId, ct))!;
    }

    private static async Task<WorkspaceTaskEntity> LoadCurrentAsync(PlatformDbContext db, string ws, string id,
        int? version, CancellationToken ct)
    {
        var task = await db.WorkspaceTasks.SingleOrDefaultAsync(t => t.TaskId == id && t.WorkspaceId == ws, ct)
            ?? throw new TaskStoreException(TaskErrorCode.TaskNotFound, "任务不存在。", id);
        if (version.HasValue && task.Version != version)
            throw new TaskStoreException(TaskErrorCode.TaskVersionConflict, "任务已更新，请刷新重试。", id, version, task.Version);
        return task;
    }

    private static async Task RecordActionAsync(PlatformDbContext db, WorkspaceTaskEntity task, string actor,
        TaskEventType kind, string decision, string? receiptId, CancellationToken ct, string? notifyUserId = null)
    {
        task.Version++;
        task.UpdatedBy = actor;
        task.UpdatedAtUtc = DateTimeOffset.UtcNow;
        task.AutoDispatchEnabled = false;
        var head = await db.TaskEvents.Where(e => e.TaskId == task.TaskId).MaxAsync(e => (long?)e.Sequence, ct);
        db.TaskEvents.Add(new TaskEventEntity
        {
            EventId = Guid.NewGuid().ToString("N"), WorkspaceId = task.WorkspaceId, TaskId = task.TaskId,
            Sequence = (head ?? 0) + 1, EventType = kind, DecisionCode = decision, CorrelationId = receiptId,
            NotifyUserId = notifyUserId,
            CreatedAtUtc = task.UpdatedAtUtc
        });
        await db.SaveTaskChangesAsync(actor, ct);
    }

    private static TaskEventType EventTypeFor(TaskCommand command) => command switch
    {
        TaskCommand.Assign or TaskCommand.RunNow => TaskEventType.TaskReserved,
        TaskCommand.Close => TaskEventType.TaskClosed,
        TaskCommand.Cancel => TaskEventType.TaskCancelled,
        TaskCommand.Reopen => TaskEventType.TaskReopened,
        TaskCommand.Archive => TaskEventType.TaskArchived,
        TaskCommand.MarkFailed => TaskEventType.TaskFailed,
        TaskCommand.Resume or TaskCommand.Requeue => TaskEventType.TaskReady,
        _ => throw new ArgumentOutOfRangeException(nameof(command), command, "未知任务命令。"),
    };

    /// <summary>PATCH 状态迁移目标 → canonical event type.</summary>
    private static TaskEventType EventTypeForStatus(WorkspaceTaskStatus target) => target switch
    {
        WorkspaceTaskStatus.Ready => TaskEventType.TaskReady,
        WorkspaceTaskStatus.Blocked => TaskEventType.TaskBlocked,
        WorkspaceTaskStatus.Failed => TaskEventType.TaskFailed,
        WorkspaceTaskStatus.Cancelled => TaskEventType.TaskCancelled,
        WorkspaceTaskStatus.Archived => TaskEventType.TaskArchived,
        _ => TaskEventType.TaskUpdated,
    };

    private static void ApplyFieldUpdates(
        WorkspaceTaskEntity entity,
        string? title,
        string? description,
        string? acceptanceCriteria,
        TaskPriority? priority,
        TaskExecutionWindow? executionWindow,
        string? preferredAgentId,
        DateTimeOffset? notBeforeUtc,
        DateTimeOffset? dueAtUtc,
        long? sortOrder,
        string? taskType,
        IReadOnlyList<string>? requiredCapabilityIds,
        string? requiredProviderId,
        string? requiredModelId,
        bool? allowAgentFallback,
        WorkItemKind? workItemKind = null,
        string? moduleId = null,
        bool clearModule = false,
        string? milestoneId = null,
        bool clearMilestone = false,
        DefectSeverity? defectSeverity = null,
        bool clearDefectSeverity = false)
    {
        if (title is not null) entity.Title = title;
        if (description is not null) entity.Description = description;
        if (acceptanceCriteria is not null) entity.AcceptanceCriteria = acceptanceCriteria;
        if (priority.HasValue) entity.Priority = priority.Value;
        if (executionWindow.HasValue) entity.ExecutionWindow = executionWindow.Value;
        if (preferredAgentId is not null) entity.PreferredAgentId = preferredAgentId;
        if (taskType is not null) entity.TaskType = TaskRoutingMetadata.NormalizeTaskType(taskType);
        if (requiredCapabilityIds is not null)
        {
            entity.RequiredCapabilitiesJson = JsonSerializer.Serialize(
                TaskRoutingMetadata.NormalizeCapabilityIds(requiredCapabilityIds));
        }
        if (requiredProviderId is not null)
            entity.RequiredProviderId = TaskRoutingMetadata.NormalizeOptionalIdentifier(requiredProviderId, 64, "requiredProviderId");
        if (requiredModelId is not null)
            entity.RequiredModelId = TaskRoutingMetadata.NormalizeOptionalIdentifier(requiredModelId, 128, "requiredModelId");
        if (allowAgentFallback.HasValue) entity.AllowAgentFallback = allowAgentFallback.Value;
        if (notBeforeUtc.HasValue) entity.NotBeforeUtc = notBeforeUtc.Value;
        if (dueAtUtc.HasValue) entity.DueAtUtc = dueAtUtc.Value;
        if (sortOrder.HasValue) entity.SortOrder = sortOrder.Value;
        if (workItemKind.HasValue) entity.WorkItemKind = TaskWireMaps.WorkItemKindToString(workItemKind.Value);
        if (clearModule) entity.ModuleId = null;
        else if (!string.IsNullOrWhiteSpace(moduleId)) entity.ModuleId = moduleId.Trim();
        if (clearMilestone) entity.MilestoneId = null;
        else if (!string.IsNullOrWhiteSpace(milestoneId)) entity.MilestoneId = milestoneId.Trim();
        if (clearDefectSeverity) entity.DefectSeverity = null;
        else if (defectSeverity.HasValue) entity.DefectSeverity = TaskWireMaps.DefectSeverityToString(defectSeverity.Value);
    }

    // ── Stage 2：母/子层级（D2/D3/D4）────────────────────────

    /// <summary>
    /// Stage 2：把 EF 实体投影成 Core 层级视图——<see cref="TaskHierarchyRules"/> 的唯一输入面。
    /// 只映射规则真正读取的字段（TaskId/Status/ParentTaskId），不写库、不派生状态（D3）。
    /// </summary>
    private static IReadOnlyList<WorkspaceTask> ToHierarchyViews(IReadOnlyList<WorkspaceTaskEntity> entities)
        => entities
            .Select(entity => new WorkspaceTask
            {
                TaskId = entity.TaskId,
                WorkspaceId = entity.WorkspaceId,
                Title = entity.Title,
                Status = entity.Status,
                ParentTaskId = entity.ParentTaskId,
            })
            .ToList();

    /// <summary>
    /// 只读读取母卡的直接子卡（容器判定与 fail-closed 门禁的输入）。
    /// 不做任何写入，也不触碰 <see cref="WorkspaceTaskStatus"/>（D3）。
    /// </summary>
    private async Task<List<WorkspaceTaskEntity>> ListChildrenAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.WorkspaceTasks
            .AsNoTracking()
            .Where(t => t.WorkspaceId == workspaceId && t.ParentTaskId == taskId)
            .OrderBy(t => t.TaskId)
            .ToListAsync(ct);
    }

    /// <summary>
    /// D4 显式级联：把已停稳的未终态子卡逐张走 cancel（状态迁移 + task.cancelled 事件），
    /// 与母卡的归档/取消在<b>同一 SaveChanges</b> 内原子提交。
    /// 单层级（D1）⇒ 子卡即叶子；级联只做状态迁移，<b>绝不硬删</b>。
    /// </summary>
    private static async Task CascadeCancelNonTerminalChildrenAsync(
        PlatformDbContext db,
        string workspaceId,
        string parentTaskId,
        DateTimeOffset now,
        string? updatedBy,
        CancellationToken ct)
    {
        var children = await db.WorkspaceTasks
            .Where(t => t.WorkspaceId == workspaceId && t.ParentTaskId == parentTaskId)
            .OrderBy(t => t.TaskId)
            .ToListAsync(ct);

        foreach (var child in children)
        {
            if (TaskStateMachine.IsTerminal(child.Status))
            {
                continue;
            }

            (await TaskConclusionGate.ReadAsync(db, child, ct)).RequireStopped(child.TaskId);
            child.Status = WorkspaceTaskStatus.Cancelled;
            child.Version += 1;
            child.UpdatedAtUtc = now;
            if (!string.IsNullOrWhiteSpace(updatedBy))
            {
                child.UpdatedBy = updatedBy;
            }

            var sequence = await db.TaskEvents
                .Where(e => e.TaskId == child.TaskId)
                .MaxAsync(e => (long?)e.Sequence, ct) ?? 0;

            db.TaskEvents.Add(new TaskEventEntity
            {
                EventId = Guid.NewGuid().ToString("N"),
                TaskId = child.TaskId,
                WorkspaceId = workspaceId,
                Sequence = sequence + 1,
                EventType = TaskEventType.TaskCancelled,
                DecisionCode = "parent_cascade_cancel",
                CreatedAtUtc = now,
            });
        }
    }

}
