using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// TB-09: 管理者视角任务看板服务 — 实现 <see cref="IWorkspaceTaskAdminService"/>。
/// <para>
/// 复用 <see cref="SqliteWorkspaceTaskStore"/>（CRUD 持久化）+ <see cref="TaskCommandService"/>
/// （状态机校验 + CAS + Assignment + 事件原子提交）+ <see cref="TaskWireMaps"/>（wire ↔ 枚举），
/// 详情构造复用 <see cref="TaskAgentCommandService.GetAsync"/> 的等价映射逻辑。
/// </para>
/// <para>
/// 与 TB-06 的差异：无 mine 范围限制、无 Active Task Context 守卫、可跨 Agent 创建/查看/更新/
/// 删除/命令操作。Singleton 工具复用无状态的 store/command 实例。停止执行时按次创建
/// 作用域，使用与 HTTP 入口相同的执行控制依赖，避免 Singleton 捕获 Scoped 服务。
/// </para>
/// </summary>
public sealed class WorkspaceTaskAdminService : IWorkspaceTaskAdminService, ITaskDagActions, ITaskEvidenceActions
{
    public Task<object> ExecuteEvidenceAsync(string workspaceId, string taskId, string agentId,
        string action, TaskEvidenceInput input, CancellationToken ct) =>
        _commands.EvidenceAsync(workspaceId, taskId, agentId, true, action, input, ct);

    public async Task<string?> ReminderAsync(string workspaceId, string agentId, string sessionId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var task = await (from row in db.WorkspaceTasks.AsNoTracking()
            join attempt in db.TaskAssignmentAttempts on row.ActiveAssignmentId equals attempt.AttemptId
            join binding in db.TaskExecutionBindings on attempt.AttemptId equals binding.AssignmentId
            where row.WorkspaceId == workspaceId && attempt.WorkspaceId == workspaceId &&
                row.TaskId == binding.TaskId && row.TaskId == attempt.TaskId && binding.SessionId == sessionId &&
                attempt.AgentId == agentId && attempt.ReleasedAtUtc == null && row.TriageState == TaskTriage.Accepted &&
                row.Status == WorkspaceTaskStatus.InProgress
            orderby binding.Id descending select row).FirstOrDefaultAsync(ct);
        if (task == null || !TaskEvidence.Required(task)) return null;
        var state = await TaskEvidence.ReadAsync(db, task, ct);
        var missing = state.Missing(6);
        return missing.Length == 0 ? null : $"任务 {task.DisplayKey} 还需核对 " + string.Join("、", missing);
    }

    private const int DefaultEventsLimit = 20;

    public async Task<string> ResolveDisplayKeyAsync(string workspaceId, TaskDisplayKey key, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await TaskDisplayLookup.ResolveAsync(
            db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == workspaceId), key, ct);
    }

    public async Task<object> DagGraphAsync(string workspaceId, string? parent, bool includeTerminal, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var graph = await TaskDagReader.ReadAsync(db, workspaceId, parent, includeTerminal, true, ct);
        return new { graph.WorkspaceId, graph.ParentTaskId, graph.Waves, graph.ReadyFrontier, graph.CriticalPath,
            graph.ForkJoin, graph.Summary,
            Nodes = graph.Nodes.Select(n => new { n.TaskId, n.TaskNumber, n.SubtaskNumber, n.DisplayKey, n.DefectSeverity }),
            BlockingEdges = graph.Edges.Where(e => !e.Satisfied)
                .Select(e => new { e.PredecessorTaskId, e.SuccessorTaskId, e.PredecessorDisplayKey, e.SuccessorDisplayKey, e.Broken, e.AllowEarlyResearch }) };
    }

    public Task<TaskDependencyResult> ReplaceDependenciesAsync(string workspaceId, string taskId,
        IReadOnlyList<string> ids, bool early, int? expectedVersion, CancellationToken ct) =>
        _dependencies.ReplacePredecessorsAsync(workspaceId, taskId, ids, early, ct, expectedVersion);

    public Task<bool> RemoveDependencyAsync(string workspaceId, string taskId, string predecessor, CancellationToken ct) =>
        _dependencies.RemoveEdgeAsync(workspaceId, taskId, predecessor, ct);

    /// <summary>依赖树文本前置链展开的最大深度（防御上限；环由渲染期 onPath 检测截断，超深节点按叶行呈现）。</summary>
    private const int DependencyTreeMaxDepth = 8;

    private readonly SqliteWorkspaceTaskStore _store;
    private readonly TaskCommandService _commands;
    private readonly IDbContextFactory<PlatformDbContext> _dbFactory;
    private readonly TaskDependencyStore _dependencies;
    private readonly TaskConversionService _conversion;
    private readonly TaskLabelStore _labels;
    private readonly TaskChecklistStore _checklists;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly IOptionsMonitor<TaskGateOptions>? _gates;

    public WorkspaceTaskAdminService(IDbContextFactory<PlatformDbContext> dbFactory, TimeProvider? timeProvider = null,
        IServiceScopeFactory? scopeFactory = null, WorkspaceAgentFileService? agents = null,
        IOutboxCommitSignal? signal = null, PuddingCode.Runtime.INodeBindings? nodes = null,
        IOptionsMonitor<TaskGateOptions>? gates = null)
    {
        _dbFactory = dbFactory;
        _scopeFactory = scopeFactory;
        _gates = gates;
        _store = new SqliteWorkspaceTaskStore(dbFactory, signal, nodes);
        _commands = new TaskCommandService(_store, dbFactory, agents: agents, gates: gates);
        var clock = timeProvider ?? TimeProvider.System;
        _dependencies = new TaskDependencyStore(dbFactory, clock);
        _conversion = new TaskConversionService(_store, dbFactory);
        _labels = new TaskLabelStore(dbFactory, clock);
        _checklists = new TaskChecklistStore(dbFactory, clock);
    }

    // ── 创建 ────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<TaskAdminGetResult> CreateTaskAsync(TaskAdminCreateRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Title);

        if (request.WorkItemKind == "issue" && request.AutoDispatchEnabled)
            throw TaskTriage.Required("");
        var priority = TaskWireMaps.PriorityFromString(request.Priority ?? "p3");
        var executionWindow = TaskWireMaps.ExecutionWindowFromString(request.ExecutionWindow ?? "inherit");
        var origin = TaskWireMaps.OriginFromString(request.Origin);

        // WM-1R #7：标签名 / 清单标题先于建卡校验——失败不留孤儿卡。
        ValidateLabelAndChecklistInputs(taskId: null, request.LabelNames, request.ChecklistItems);

        // Stage 2（D1/D5）：挂父校验先于创建——失败不留孤儿卡；
        // 错误码由 TaskHierarchyRules 决定（task.parent_not_found / task.hierarchy_invalid），不抛裸异常。
        await ValidateParentOrThrowAsync(request.WorkspaceId, taskId: null, request.ParentTaskId, ct);

        // 看板卡依赖：与挂父同序 fail-closed——先校验全部前置存在（缺前置 → task.dependency_task_not_found），
        // 校验先于建卡，不留孤儿卡；自引用在建卡场景不可能（taskId 尚未生成），成环亦不可能（新卡无出边）。
        if (request.DependsOnTaskIds is { Count: > 0 })
        {
            await ValidateDependencyPredecessorsAsync(request.WorkspaceId, request.DependsOnTaskIds, ct);
        }

        // 父子关系与依赖随主字段原子写入，清单分步提交。最后一次 CAS 才发布自动派发资格，
        // 避免轮询或事件消费者在前置边尚未写入时启动后继任务。
        var publishLast = request.AutoDispatchEnabled &&
            (!string.IsNullOrEmpty(request.ParentTaskId) || request.DependsOnTaskIds is { Count: > 0 }
             || request.ChecklistItems is { Count: > 0 } || request.LabelNames is { Count: > 0 });
        var task = await _store.CreateWithParentAsync(new CreateTaskRequest
        {
            WorkspaceId = request.WorkspaceId,
            Title = request.Title,
            Description = request.Description,
            AcceptanceCriteria = request.AcceptanceCriteria,
            WritePlan = request.WriteScopes == null ? null : new(null, request.WriteScopes, null, null),
            Priority = priority,
            ExecutionWindow = executionWindow,
            PreferredAgentId = request.PreferredAgentId,
            TaskType = request.TaskType ?? "general",
            ParallelGroup = request.ParallelGroup,
            Dependencies = TaskDependencyEdit.From(request.DependsOnTaskIds, request.ReplaceDependencies, request.AllowEarlyResearch),
            WorkItemKind = TaskWireMaps.WorkItemKindFromString(request.WorkItemKind),
            ModuleId = request.ModuleId,
            MilestoneId = request.MilestoneId,
            DefectSeverity = TaskWireMaps.DefectSeverityFromString(request.DefectSeverity),
            RequiredCapabilityIds = request.RequiredCapabilityIds ?? [],
            RequiredProviderId = request.RequiredProviderId,
            RequiredModelId = request.RequiredModelId,
            AllowAgentFallback = request.AllowAgentFallback,
            AutoDispatchEnabled = request.AutoDispatchEnabled && !publishLast,
            DispatchPolicyTemplateId = request.DispatchPolicyTemplateId,
            VerificationRulePackIds = request.VerificationRulePackIds,
            NotBeforeUtc = request.NotBeforeUtc,
            DueAtUtc = request.DueAtUtc,
            SortOrder = request.SortOrder ?? 0,
            Origin = origin,
            CreatedBy = request.ActorId,
            UpdatedBy = request.ActorId,
        }, string.IsNullOrEmpty(request.ParentTaskId) ? null : request.ParentTaskId, ct);

        if (request.LabelNames is not null)
        {
            await ApplyLabelNamesAsync(request.WorkspaceId, task.TaskId, request.LabelNames, ct);
        }

        if (request.ChecklistItems is { Count: > 0 })
        {
            await AppendChecklistItemsAsync(request.WorkspaceId, task.TaskId, request.ChecklistItems, ct);
        }

        var created = publishLast
            ? await PublishDispatchAsync(task.TaskId, task.Version, request.ActorId, ct)
            : await _store.GetTaskAsync(request.WorkspaceId, task.TaskId, ct) ?? task;
        return await BuildGetResultAsync(created, DefaultEventsLimit, ct, includeDependencies: true);
    }

    private Task<WorkspaceTask> PublishDispatchAsync(string id, int version, string? actor, CancellationToken ct) =>
        _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = id, ExpectedVersion = version, AutoDispatchEnabled = true, UpdatedBy = actor
        }, ct);

    // ── 列表 ────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<TaskAdminListResult> ListTasksAsync(TaskAdminListQuery query, CancellationToken ct = default)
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

        if (query.Query?.Length > 300)
            throw new TaskStoreException(TaskErrorCode.TaskInvalidTransition, "请将搜索关键词缩短到 300 字以内。");
        var order = TaskListOrder.Parse(query.SortBy, query.SortDir);
        // children_of is a structural view independent of the preferred agent.
        var parent = string.IsNullOrEmpty(query.ParentTaskId) ? null : query.ParentTaskId;
        var storeQuery = new TaskQuery
        {
            WorkspaceId = query.WorkspaceId,
            Status = status,
            AgentId = parent == null ? query.AgentId : null,
            ParentTaskId = parent,
            Query = query.Query,
            DefectSeverity = TaskWireMaps.DefectSeverityFromString(query.DefectSeverity),
            Priority = priority,
            Cursor = query.Cursor,
            Limit = query.Limit + 1,
        };

        var tasks = await _store.QueryTasksCoreAsync(storeQuery, boardStatuses, ct, order);
        var page = tasks.Take(query.Limit).ToList();
        var nextCursor = tasks.Count > query.Limit ? order.Next(page[^1]) : null;

        // Stage 2（D3 只读聚合投影）：列表页的子卡计数一次批量查询完成（避免 N+1）。
        var childrenByParent = await LoadChildrenByParentAsync(query.WorkspaceId, page, ct);

        return new TaskAdminListResult
        {
            Total = page.Count,
            NextCursor = nextCursor,
            Items = page
                .Select(t => ToListItem(
                    t,
                    childrenByParent.TryGetValue(t.TaskId, out var children) ? children : null,
                    includeChildSummary: query.IncludeChildSummary))
                .ToList(),
        };
    }

    /// <summary>批量装载列表页各卡的子卡（Step 2 只读投影；不写回任何状态，D3）。</summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<WorkspaceTask>>> LoadChildrenByParentAsync(
        string workspaceId,
        IReadOnlyList<WorkspaceTask> page,
        CancellationToken ct)
    {
        if (page.Count == 0)
        {
            return new Dictionary<string, IReadOnlyList<WorkspaceTask>>(StringComparer.Ordinal);
        }

        var children = await _store.ListChildrenAsync(
            workspaceId,
            page.Select(t => t.TaskId).ToList(),
            ct);

        return children
            .GroupBy(child => child.ParentTaskId!, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<WorkspaceTask>)group.ToList().AsReadOnly(),
                StringComparer.Ordinal);
    }

    // ── 详情 ────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<TaskAdminGetResult?> GetTaskAsync(string workspaceId, string taskId, bool includeChildren = false,
        bool includeVerification = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        var task = await _store.GetTaskAsync(workspaceId, taskId, ct);
        if (task is null)
        {
            return null;
        }

        return await BuildGetResultAsync(task, DefaultEventsLimit, ct, includeChildren: includeChildren,
            includeDependencies: true, includeVerification: includeVerification);
    }

    // ── 更新 ────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<TaskAdminGetResult> UpdateTaskAsync(TaskAdminUpdateRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TaskId);

        var current = await _store.GetTaskAsync(request.WorkspaceId, request.TaskId, ct)
            ?? throw new TaskStoreException(
                TaskErrorCode.TaskNotFound,
                $"Task '{request.TaskId}' not found.",
                request.TaskId,
                request.ExpectedVersion,
                null);

        var expectedVersion = request.ExpectedVersion ?? current.Version;
        var priority = request.Priority is null ? (TaskPriority?)null : TaskWireMaps.PriorityFromString(request.Priority);
        var executionWindow = request.ExecutionWindow is null ? (TaskExecutionWindow?)null : TaskWireMaps.ExecutionWindowFromString(request.ExecutionWindow);
        var targetStatus = request.Status is null ? (WorkspaceTaskStatus?)null : TaskWireMaps.StatusFromString(request.Status);

        // WM-1R #7：标签名 / 清单标题先于 PatchAsync 校验——失败不改主字段、不递增 version。
        ValidateLabelAndChecklistInputs(request.TaskId, request.LabelNames, request.ChecklistItems);

        // Stage 2（D1/D5）：父关系是独立写路径，三者语义必须泾渭分明：
        // 不传 parent_task_id = 不变更；parent_task_id = 设置/改挂；clear_parent = 显式置 null（脱挂）。
        if (request.ClearParent && !string.IsNullOrEmpty(request.ParentTaskId))
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskHierarchyInvalid,
                "clear_parent and parent_task_id are mutually exclusive.",
                request.TaskId,
                expectedVersion,
                current.Version);
        }

        if (request.ClearModule && !string.IsNullOrWhiteSpace(request.ModuleId))
        {
            throw new TaskStoreException(
                TaskErrorCode.PolicyInvalid,
                "clear_module and module_id are mutually exclusive.",
                request.TaskId,
                expectedVersion,
                current.Version);
        }

        if (request.ClearMilestone && !string.IsNullOrWhiteSpace(request.MilestoneId))
        {
            throw new TaskStoreException(
                TaskErrorCode.PolicyInvalid,
                "clear_milestone and milestone_id are mutually exclusive.",
                request.TaskId,
                expectedVersion,
                current.Version);
        }

        if (request.ClearDefectSeverity && !string.IsNullOrWhiteSpace(request.DefectSeverity))
        {
            throw new TaskStoreException(
                TaskErrorCode.PolicyInvalid,
                "clear_defect_severity and defect_severity are mutually exclusive.",
                request.TaskId,
                expectedVersion,
                current.Version);
        }

        if (!request.ClearParent)
        {
            await ValidateParentOrThrowAsync(request.WorkspaceId, request.TaskId, request.ParentTaskId, ct);
        }

        var publishLast = (request.AutoDispatchEnabled ?? current.AutoDispatchEnabled) &&
            (request.ClearParent || !string.IsNullOrEmpty(request.ParentTaskId)
             || request.DependsOnTaskIds is { Count: > 0 } || request.ChecklistItems is { Count: > 0 }
             || request.LabelNames != null);
        var patched = await _commands.PatchAsync(
            request.WorkspaceId,
            request.TaskId,
            expectedVersion,
            request.Title,
            request.Description,
            request.AcceptanceCriteria,
            priority,
            executionWindow,
            request.PreferredAgentId,
            request.NotBeforeUtc,
            request.DueAtUtc,
            request.SortOrder,
            status: targetStatus,
            updatedBy: request.ActorId,
            ct,
            taskType: request.TaskType,
            parallelGroup: request.ParallelGroup,
            dependencies: TaskDependencyEdit.From(request.DependsOnTaskIds, request.ReplaceDependencies, request.AllowEarlyResearch),
            requiredCapabilityIds: request.RequiredCapabilityIds,
            requiredProviderId: request.RequiredProviderId,
            requiredModelId: request.RequiredModelId,
            allowAgentFallback: request.AllowAgentFallback,
            autoDispatchEnabled: publishLast ? false : request.AutoDispatchEnabled,
            dispatchPolicyTemplateId: request.DispatchPolicyTemplateId,
            verificationRulePackIds: request.VerificationRulePackIds,
            workItemKind: request.WorkItemKind is null ? null : TaskWireMaps.WorkItemKindFromString(request.WorkItemKind),
            moduleId: request.ModuleId,
            clearModule: request.ClearModule,
            milestoneId: request.MilestoneId,
            clearMilestone: request.ClearMilestone,
            defectSeverity: TaskWireMaps.DefectSeverityFromString(request.DefectSeverity),
            clearDefectSeverity: request.ClearDefectSeverity);

        // Stage 2：在字段更新之后、重新读取结果之前写父关系（已校验），
        // 以 patched.Version 作为 CAS；本写入同步调整父任务和编号（D3：不碰 Status）。
        if (request.ClearParent || !string.IsNullOrEmpty(request.ParentTaskId))
        {
            patched = await _store.SetParentTaskIdAsync(
                request.TaskId,
                request.ClearParent ? null : request.ParentTaskId,
                patched.Version,
                request.ActorId,
                ct);
        }

        if (request.LabelNames is not null)
        {
            await ApplyLabelNamesAsync(request.WorkspaceId, request.TaskId, request.LabelNames, ct);
        }

        if (request.ChecklistItems is { Count: > 0 })
        {
            await AppendChecklistItemsAsync(request.WorkspaceId, request.TaskId, request.ChecklistItems, ct);
        }

        var updated = publishLast
            ? await PublishDispatchAsync(request.TaskId, patched.Version, request.ActorId, ct)
            : await _store.GetTaskAsync(request.WorkspaceId, request.TaskId, ct) ?? current;
        return await BuildGetResultAsync(updated, DefaultEventsLimit, ct, includeDependencies: true);
    }

    // ── 问题转化（WM-1：问题单 → 缺陷 / 需求）────────────────────

    /// <inheritdoc />
    public async Task<TaskAdminConvertResult> ConvertIssueAsync(TaskAdminConvertRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TaskId);

        var targetKind = TaskWireMaps.WorkItemKindFromString(request.ConvertToKind);
        var priority = string.IsNullOrWhiteSpace(request.Priority)
            ? (TaskPriority?)null
            : TaskWireMaps.PriorityFromString(request.Priority);

        var result = await _conversion.ConvertIssueAsync(new ConvertIssueRequest
        {
            WorkspaceId = request.WorkspaceId,
            TaskId = request.TaskId,
            TargetKind = targetKind,
            Title = request.Title,
            Description = request.Description,
            Priority = priority,
            ActorId = request.ActorId,
            ExpectedVersion = request.ExpectedVersion,
        }, ct);

        return new TaskAdminConvertResult
        {
            Source = await BuildGetResultAsync(result.Source, DefaultEventsLimit, ct, includeDependencies: true),
            Target = await BuildGetResultAsync(result.Target, DefaultEventsLimit, ct, includeDependencies: true),
        };
    }

    // ── 批量字段变更（WM-1）────────────────────────────────

    /// <inheritdoc />
    public async Task<TaskAdminBatchUpdateResult> BatchUpdateAsync(TaskAdminBatchUpdateRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkspaceId);

        if (request.ClearModule && !string.IsNullOrWhiteSpace(request.ModuleId))
        {
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "clear_module and module_id are mutually exclusive.");
        }

        if (request.ClearMilestone && !string.IsNullOrWhiteSpace(request.MilestoneId))
        {
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "clear_milestone and milestone_id are mutually exclusive.");
        }

        var hasChange = !string.IsNullOrWhiteSpace(request.Priority)
            || !string.IsNullOrWhiteSpace(request.ModuleId) || request.ClearModule
            || !string.IsNullOrWhiteSpace(request.MilestoneId) || request.ClearMilestone;
        if (!hasChange)
        {
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid,
                "batch_update requires at least one change field (priority / module_id / milestone_id).");
        }

        var taskIds = (request.TaskIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (taskIds.Count == 0 || taskIds.Count > 200)
        {
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid,
                "task_ids requires 1..200 non-empty task identifiers.");
        }

        var priority = string.IsNullOrWhiteSpace(request.Priority)
            ? (TaskPriority?)null
            : TaskWireMaps.PriorityFromString(request.Priority);

        var items = new List<TaskAdminBatchUpdateItem>(taskIds.Count);
        foreach (var taskId in taskIds)
        {
            try
            {
                var current = await _store.GetTaskAsync(request.WorkspaceId, taskId, ct);
                if (current is null)
                {
                    items.Add(new TaskAdminBatchUpdateItem
                    {
                        TaskId = taskId,
                        Succeeded = false,
                        Code = TaskWireMaps.ErrorCodeToString(TaskErrorCode.TaskNotFound),
                        Message = $"Task '{taskId}' not found.",
                    });
                    continue;
                }

                var updated = await _commands.PatchAsync(
                    request.WorkspaceId,
                    taskId,
                    current.Version,
                    title: null,
                    description: null,
                    acceptanceCriteria: null,
                    priority: priority,
                    executionWindow: null,
                    preferredAgentId: null,
                    notBeforeUtc: null,
                    dueAtUtc: null,
                    sortOrder: null,
                    status: null,
                    updatedBy: request.ActorId,
                    ct: ct,
                    moduleId: request.ModuleId,
                    clearModule: request.ClearModule,
                    milestoneId: request.MilestoneId,
                    clearMilestone: request.ClearMilestone);

                items.Add(new TaskAdminBatchUpdateItem
                {
                    TaskId = taskId,
                    Succeeded = true,
                    Version = updated.Version,
                });
            }
            catch (TaskStoreException ex)
            {
                items.Add(new TaskAdminBatchUpdateItem
                {
                    TaskId = taskId,
                    Succeeded = false,
                    Code = TaskWireMaps.ErrorCodeToString(ex.ErrorCode),
                    Message = ex.Message,
                });
            }
        }

        var succeeded = items.Count(item => item.Succeeded);
        return new TaskAdminBatchUpdateResult
        {
            SucceededCount = succeeded,
            SkippedCount = items.Count - succeeded,
            Items = items,
        };
    }

    // ── 删除 ────────────────────────────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// Stage 2（D4）：有子卡的母卡一律 fail-closed 拒结硬删——
    /// 存在未终态子卡 → <see cref="TaskErrorCode.TaskHasNonTerminalChildren"/>（409）；
    /// 仅有终态子卡 → 返回 false（工具层转 task.cannot_hard_delete）。
    /// 硬删母卡会让子卡的 parent_task_id 悬空，破坏层级事实，故本条<b>不提供 force 旁路</b>：
    /// force/级联语义只到 archive 与 cancel。
    /// </remarks>
    public async Task<bool> DeleteTaskAsync(string workspaceId, string taskId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        var children = await _store.ListChildrenAsync(workspaceId, taskId, ct);
        if (children.Count > 0)
        {
            var rejection = TaskHierarchyRules.ValidateArchiveOrCancel(taskId, children);
            if (rejection is not null)
            {
                throw new TaskStoreException(
                    rejection.Value,
                    $"Task '{taskId}' still has non-terminal children and cannot be hard deleted.",
                    taskId);
            }

            return false;
        }

        return await _store.HardDeleteTaskAsync(workspaceId, taskId, ct);
    }

    // ── 命令 ────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<TaskAdminGetResult> ApplyCommandAsync(TaskAdminCommandRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TaskId);

        if (request.Command == "accept")
        {
            if (request.ExpectedVersion is not > 0 || string.IsNullOrWhiteSpace(request.ExpectedVerificationId))
                throw new TaskStoreException(TaskErrorCode.PolicyInvalid,
                    "请先查卡，核对当前版本和验收凭据编号再签收。", request.TaskId);
            var accepted = await _commands.ConcludeAsync(request.WorkspaceId, request.TaskId,
                request.ExpectedVersion.Value, request.ActorId, false, ct, request.ExpectedVerificationId);
            return await BuildGetResultAsync(accepted, DefaultEventsLimit, ct, includeDependencies: true);
        }

        if (request.Command == "submit_verification")
        {
            var result = await _commands.SubmitVerificationAsync(request.WorkspaceId, request.TaskId,
                request.ExpectedVersion ?? throw new TaskStoreException(TaskErrorCode.TaskVersionConflict,
                    "提交验收需要当前版本。", request.TaskId), request.ActorId, request.DeliverableId, ct);
            var task = await _store.GetTaskAsync(request.WorkspaceId, request.TaskId, ct)
                ?? throw new TaskStoreException(TaskErrorCode.TaskNotFound, "找不到任务。", request.TaskId);
            return (await BuildGetResultAsync(task, DefaultEventsLimit, ct)) with { Verification = result };
        }

        // 停止需要先请求取消、再核实退出，不能当作普通状态迁移或事后补写操作者。
        if (request.Command == "stop_execution")
        {
            var version = request.ExpectedVersion
                ?? (await _store.GetTaskAsync(request.WorkspaceId, request.TaskId, ct))?.Version
                ?? throw new TaskStoreException(TaskErrorCode.TaskNotFound, "任务不存在。", request.TaskId);
            await using var scope = _scopeFactory?.CreateAsyncScope();
            var commands = scope?.ServiceProvider.GetRequiredService<TaskCommandService>() ?? _commands;
            var stopped = await commands.StopAsync(request.WorkspaceId, request.TaskId, version, request.ActorId, ct);
            return await BuildGetResultAsync(stopped, DefaultEventsLimit, ct, includeDependencies: true);
        }

        var command = ParseCommand(request.Command);

        var current = await _store.GetTaskAsync(request.WorkspaceId, request.TaskId, ct)
            ?? throw new TaskStoreException(
                TaskErrorCode.TaskNotFound,
                $"Task '{request.TaskId}' not found.",
                request.TaskId,
                request.ExpectedVersion,
                null);

        var expectedVersion = request.ExpectedVersion ?? current.Version;

        await _commands.ApplyCommandAsync(
            request.WorkspaceId,
            request.TaskId,
            command,
            expectedVersion,
            request.AgentId,
            request.WindowDecision,
            request.Reason,
            updatedBy: request.ActorId,
            ct: ct,
            force: request.Force,
            skipDispatch: request.SkipDispatch,
            worktree: request.Worktree,
            branch: request.Branch);

        await BackfillActorAsync(request.WorkspaceId, request.TaskId, request.ActorId, ct);

        var updated = await _store.GetTaskAsync(request.WorkspaceId, request.TaskId, ct) ?? current;
        return await BuildGetResultAsync(updated, DefaultEventsLimit, ct, includeDependencies: true);
    }

    // ── 映射与帮助 ──────────────────────────────────────────

    private static TaskCommand ParseCommand(string? command) => command switch
    {
        "assign" => TaskCommand.Assign,
        "run_now" => TaskCommand.RunNow,
        "close" => TaskCommand.Close,
        "cancel" => TaskCommand.Cancel,
        "reopen" => TaskCommand.Reopen,
        "archive" => TaskCommand.Archive,
        "mark_failed" => TaskCommand.MarkFailed,
        "resume" => TaskCommand.Resume,
        "requeue" => TaskCommand.Requeue,
        _ => throw new TaskStoreException(
            TaskErrorCode.TaskInvalidTransition,
            $"Unknown command wire value '{command}'."),
    };

    private async Task BackfillActorAsync(
        string workspaceId,
        string taskId,
        string? actorId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            return;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.WorkspaceTasks
            .SingleOrDefaultAsync(t => t.WorkspaceId == workspaceId && t.TaskId == taskId, ct);
        if (entity is null)
        {
            return;
        }

        entity.UpdatedBy = actorId;
        await db.SaveChangesAsync(ct);
    }

    private async Task<TaskAdminGetResult> BuildGetResultAsync(
        WorkspaceTask task,
        int eventsLimit,
        CancellationToken ct,
        bool includeChildren = false,
        bool includeDependencies = false,
        bool includeVerification = false)
    {
        var allowedTransitions = TaskCommandService.ManualTransitions(task);

        var allowedDispositions = Enum.GetValues<TaskDisposition>()
            .Where(d => TaskStateMachine.TryInterpretDisposition(task.Status, d, out _))
            .Select(DispositionToString)
            .ToList();

        // Stage 2（D3 只读聚合投影）：容器判定 + 子卡计数。只读：不写回、不派生母卡 Status。
        var children = await _store.ListChildrenAsync(task.WorkspaceId, task.TaskId, ct);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var assignment = await BuildAssignmentSummaryAsync(db, task, ct);
        // Expose only the receipt reference. ConcludeAsync rechecks the full evidence inside its transaction.
        string? verificationId = null;
        var wait = includeVerification && task.CurrentGateRunId != null
            ? await TaskGateQueue.WaitingForPolicyAsync(db, _gates?.CurrentValue,
                task.WorkspaceId, task.TaskId, task.CurrentGateRunId, ct) : null;
        if (includeVerification && task.CurrentGateRunId == null &&
            task.Status is WorkspaceTaskStatus.Ready or WorkspaceTaskStatus.NeedsReview)
            verificationId = await db.Database.SqlQuery<string>($"""
                SELECT verification_id AS Value FROM task_acceptance_evidence
                WHERE workspace_id={task.WorkspaceId} AND task_id={task.TaskId} AND revoked=0
                  AND task_version={task.Version} AND delivery_revision={task.DeliveryRevision}
                """).SingleOrDefaultAsync(ct);

        var events = await db.TaskEvents
            .AsNoTracking()
            .Where(e => e.TaskId == task.TaskId)
            .OrderByDescending(e => e.Sequence)
            .Take(Math.Clamp(eventsLimit, 1, 100))
            .OrderBy(e => e.Sequence)
            .ToListAsync(ct);

        // 看板卡依赖读投影（与父子层级正交：只读，不派生 Status）。
        TaskAdminDependencyInfo? dependencies = null;
        string? dependencyTree = null;
        if (includeDependencies)
        {
            (dependencies, dependencyTree) = await BuildDependencyProjectionAsync(task.WorkspaceId, task.TaskId, ct);
        }

        return new TaskAdminGetResult
        {
            Task = ToTaskDetail(task, children),
            VerificationId = verificationId,
            VerificationHint = wait?.Message,
            CanSubmitVerification = TaskStateMachine.CanSubmitVerification(task.Status) && task.ActiveAssignmentId == null && task.CurrentGateRunId == null,
            AllowedTransitions = allowedTransitions,
            AllowedDispositions = allowedDispositions,
            ActiveAssignment = assignment,
            RecentEvents = events.Select(ToEventSummary).ToList(),
            Dependencies = dependencies,
            DependencyTree = dependencyTree,
            Children = includeChildren ? children.Select(ToChildCard).ToList() : null,
            Labels = await _labels.ListForTaskAsync(task.WorkspaceId, task.TaskId, ct),
            Checklist = await _checklists.ListAsync(task.WorkspaceId, task.TaskId, ct),
        };
    }

    private static async Task<TaskAgentAssignmentSummary?> BuildAssignmentSummaryAsync(
        PlatformDbContext db,
        WorkspaceTask task,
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

    // ── 标签 / 验收清单（WM-1：人类与管理智能体同源写入）────────────────

    /// <summary>
    /// WM-1R #7：标签名与清单标题的输入前置校验（与 TaskLabelStore / TaskChecklistStore 同口径：
    /// trim 后非空且不超长）。必须在任务主写入（CreateTaskAsync / PatchAsync）之前调用——
    /// 校验失败不留孤儿卡，也不让 update 先改字段并递增 version 再报错。
    /// 说明：存储层故障（DB 错误 / 并发唯一冲突）仍可能发生在主写入之后，不在本校验保证范围内。
    /// </summary>
    private static void ValidateLabelAndChecklistInputs(
        string? taskId,
        IReadOnlyList<string>? labelNames,
        IReadOnlyList<string>? checklistItems)
    {
        if (labelNames is not null)
        {
            foreach (var raw in labelNames)
            {
                var name = raw?.Trim() ?? string.Empty;
                if (name.Length == 0)
                {
                    throw new TaskStoreException(TaskErrorCode.PolicyInvalid, TaskLabelRules.NameRequired, taskId);
                }

                if (name.Length > TaskLabelRules.MaxNameLength)
                {
                    throw new TaskStoreException(TaskErrorCode.PolicyInvalid, TaskLabelRules.NameTooLong, taskId);
                }
            }
        }

        if (checklistItems is { Count: > 0 })
        {
            foreach (var raw in checklistItems)
            {
                var title = raw?.Trim() ?? string.Empty;
                if (title.Length == 0)
                {
                    throw new TaskStoreException(TaskErrorCode.PolicyInvalid, TaskChecklistRules.TitleRequired, taskId);
                }

                if (title.Length > TaskChecklistRules.MaxTitleLength)
                {
                    throw new TaskStoreException(TaskErrorCode.PolicyInvalid, TaskChecklistRules.TitleTooLong, taskId);
                }
            }
        }
    }

    /// <summary>
    /// 按名称整组替换任务标签：工作区内不存在则自动建标签（默认灰色），同名的忽略大小写去重；
    /// 空数组 = 清空任务标签。名称校验失败（空 / 超长 / 标签存储错误）转 policy.invalid。
    /// </summary>
    private async Task ApplyLabelNamesAsync(string workspaceId, string taskId, IReadOnlyList<string> names, CancellationToken ct)
    {
        var existing = await _labels.ListAsync(workspaceId, ct);
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var label in existing)
        {
            byName.TryAdd(label.Name, label.LabelId);
        }

        var ids = new List<string>();
        foreach (var raw in names)
        {
            var name = raw?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                throw new TaskStoreException(TaskErrorCode.PolicyInvalid, TaskLabelRules.NameRequired, taskId);
            }

            if (!byName.TryGetValue(name, out var labelId))
            {
                try
                {
                    var created = await _labels.CreateAsync(workspaceId, name, ct: ct);
                    labelId = created.LabelId;
                }
                catch (InvalidOperationException ex)
                {
                    throw new TaskStoreException(TaskErrorCode.PolicyInvalid, ex.Message, taskId);
                }

                byName[name] = labelId;
            }

            if (!ids.Contains(labelId, StringComparer.Ordinal))
            {
                ids.Add(labelId);
            }
        }

        try
        {
            await _labels.SetTaskLabelsAsync(workspaceId, taskId, ids, ct);
        }
        catch (InvalidOperationException ex)
        {
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, ex.Message, taskId);
        }
    }

    /// <summary>
    /// 按标题幂等追加验收清单条目（已存在同标题的跳过，不清空已有条目）；check_kind 用存储层默认（manual）。
    /// 标题校验失败转 policy.invalid。
    /// </summary>
    private async Task AppendChecklistItemsAsync(string workspaceId, string taskId, IReadOnlyList<string> titles, CancellationToken ct)
    {
        var existing = await _checklists.ListAsync(workspaceId, taskId, ct);
        var seen = new HashSet<string>(existing.Select(item => item.Title), StringComparer.Ordinal);

        foreach (var raw in titles)
        {
            var title = raw?.Trim() ?? string.Empty;
            if (title.Length == 0)
            {
                throw new TaskStoreException(TaskErrorCode.PolicyInvalid, TaskChecklistRules.TitleRequired, taskId);
            }

            if (seen.Contains(title))
            {
                continue;
            }

            try
            {
                await _checklists.CreateAsync(workspaceId, taskId, title, ct: ct);
            }
            catch (InvalidOperationException ex)
            {
                throw new TaskStoreException(TaskErrorCode.PolicyInvalid, ex.Message, taskId);
            }

            seen.Add(title);
        }
    }

    private static TaskAdminListItem ToListItem(
        WorkspaceTask t,
        IReadOnlyList<WorkspaceTask>? children = null,
        bool includeChildSummary = false)
    {
        // Stage 2（D2/D3）：IsContainer 由子卡存在性直接判定（只读）；
        // 计数摘要仅在显式请求时输出（保持既有 wire 向后兼容），且<strong>不</strong>回写任何状态。
        var counts = TaskHierarchyRules.CountChildren(t.TaskId, children);
        return new TaskAdminListItem
        {
            TaskId = t.TaskId,
            TaskNumber = t.TaskNumber, SubtaskNumber = t.SubtaskNumber, DisplayKey = t.DisplayKey,
            Title = t.Title,
            Status = TaskWireMaps.StatusToString(t.Status),
            BoardColumn = SafeProjectBoardColumn(t.Status),
            Priority = TaskWireMaps.PriorityToString(t.Priority),
            ExecutionWindow = TaskWireMaps.ExecutionWindowToString(t.ExecutionWindow),
            PreferredAgentId = t.PreferredAgentId,
            ParallelGroup = t.ParallelGroup,
            TaskType = t.TaskType,
            WorkItemKind = TaskWireMaps.WorkItemKindToString(t.WorkItemKind),
            ModuleId = t.ModuleId,
            MilestoneId = t.MilestoneId,
            Resolution = t.Resolution.HasValue ? TaskWireMaps.ResolutionToString(t.Resolution.Value) : null,
            ConvertedToTaskId = t.ConvertedToTaskId,
            DefectSeverity = t.DefectSeverity.HasValue ? TaskWireMaps.DefectSeverityToString(t.DefectSeverity.Value) : null,
            RequiredCapabilityIds = t.RequiredCapabilityIds,
            RequiredProviderId = t.RequiredProviderId,
            RequiredModelId = t.RequiredModelId,
            AllowAgentFallback = t.AllowAgentFallback,
            AutoDispatchEnabled = t.AutoDispatchEnabled,
            DispatchPolicyTemplateId = t.DispatchPolicyTemplateId,
            VerificationRulePackIds = t.VerificationRulePackIds,
            ActiveAssignmentId = t.ActiveAssignmentId,
            ProgressPercent = t.ProgressPercent,
            DueAtUtc = t.DueAtUtc,
            UpdatedAtUtc = t.UpdatedAtUtc,
            Version = t.Version,
            ParentTaskId = t.ParentTaskId,
            IsContainer = counts.Total > 0,
            ChildCount = includeChildSummary ? counts.Total : null,
            CompletedChildCount = includeChildSummary ? counts.Terminal : null,
        };
    }

    private static TaskAgentTaskDetail ToTaskDetail(WorkspaceTask t, IReadOnlyList<WorkspaceTask>? children = null)
    {
        var counts = TaskHierarchyRules.CountChildren(t.TaskId, children);
        return new TaskAgentTaskDetail
        {
            TaskId = t.TaskId,
            TaskNumber = t.TaskNumber, SubtaskNumber = t.SubtaskNumber, DisplayKey = t.DisplayKey,
            WorkspaceId = t.WorkspaceId,
            Title = t.Title,
            Description = t.Description,
            AcceptanceCriteria = t.AcceptanceCriteria,
            DeliveryRevision = t.DeliveryRevision,
            CurrentGateRunId = t.CurrentGateRunId,
            HistoricalUnverified = t.HistoricalUnverified,
            Status = TaskWireMaps.StatusToString(t.Status),
            BoardColumn = SafeProjectBoardColumn(t.Status),
            Archived = TaskStateMachine.IsHistoryOnly(t.Status),
            Priority = TaskWireMaps.PriorityToString(t.Priority),
            ExecutionWindow = TaskWireMaps.ExecutionWindowToString(t.ExecutionWindow),
            PreferredAgentId = t.PreferredAgentId,
            ParallelGroup = t.ParallelGroup,
            TaskType = t.TaskType,
            WorkItemKind = TaskWireMaps.WorkItemKindToString(t.WorkItemKind),
            ModuleId = t.ModuleId,
            MilestoneId = t.MilestoneId,
            Resolution = t.Resolution.HasValue ? TaskWireMaps.ResolutionToString(t.Resolution.Value) : null,
            ConvertedToTaskId = t.ConvertedToTaskId,
            DefectSeverity = t.DefectSeverity.HasValue ? TaskWireMaps.DefectSeverityToString(t.DefectSeverity.Value) : null,
            RequiredCapabilityIds = t.RequiredCapabilityIds,
            RequiredProviderId = t.RequiredProviderId,
            RequiredModelId = t.RequiredModelId,
            AllowAgentFallback = t.AllowAgentFallback,
            AutoDispatchEnabled = t.AutoDispatchEnabled,
            DispatchPolicyTemplateId = t.DispatchPolicyTemplateId,
            VerificationRulePackIds = t.VerificationRulePackIds,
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
            ParentTaskId = t.ParentTaskId,
            IsContainer = counts.Total > 0,
            ChildTaskCount = counts.Total,
            CompletedChildCount = counts.Terminal,
        };
    }

    private static TaskAdminChildCard ToChildCard(WorkspaceTask child) => new()
    {
        TaskId = child.TaskId,
        TaskNumber = child.TaskNumber, SubtaskNumber = child.SubtaskNumber, DisplayKey = child.DisplayKey,
        DefectSeverity = child.DefectSeverity.HasValue ? TaskWireMaps.DefectSeverityToString(child.DefectSeverity.Value) : null,
        Title = child.Title,
        Status = TaskWireMaps.StatusToString(child.Status),
        BoardColumn = SafeProjectBoardColumn(child.Status),
        Priority = TaskWireMaps.PriorityToString(child.Priority),
        Version = child.Version,
        UpdatedAtUtc = child.UpdatedAtUtc,
    };

    // ── 看板卡依赖（depends_on 读写投影；与父子层级语义正交，不派生 Status）─────

    /// <summary>
    /// create 路径的前置存在性预校验（先校验后建卡，不留孤儿卡）：任一前置不存在 →
    /// <see cref="TaskErrorCode.TaskDependencyTaskNotFound"/>（task.dependency_task_not_found）。
    /// </summary>
    private async Task ValidateDependencyPredecessorsAsync(
        string workspaceId,
        IReadOnlyList<string> predecessorIds,
        CancellationToken ct)
    {
        var distinct = predecessorIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (distinct.Count == 0)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskDependencyInvalid,
                "depends_on_task_ids must contain at least one non-empty task id.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var found = await db.WorkspaceTasks.AsNoTracking()
            .Where(t => t.WorkspaceId == workspaceId && distinct.Contains(t.TaskId))
            .Select(t => t.TaskId)
            .ToListAsync(ct);
        var missing = distinct.Except(found, StringComparer.Ordinal).ToList();
        if (missing.Count > 0)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskDependencyTaskNotFound,
                $"Dependency predecessor task '{missing[0]}' not found in workspace '{workspaceId}'.",
                missing[0]);
        }
    }

    /// <summary>
    /// 单卡依赖读投影：边 = <see cref="ITaskDependencyStore.ListAsync"/>（双向）；
    /// 整体评估 = <see cref="ITaskDependencyStore.EvaluateAsync"/>（本卡）；后继每项的贡献状态
    /// 也取自 EvaluateAsync(后继)（本卡是否在其 broken/waiting 集合中），单一事实源，不复制围栏逻辑。
    /// </summary>
    private async Task<(TaskAdminDependencyInfo Info, string Tree)> BuildDependencyProjectionAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct)
    {
        var edges = await _dependencies.ListAsync(workspaceId, taskId, ct);
        var predecessorIds = edges.Where(e => e.SuccessorTaskId == taskId)
            .Select(e => e.PredecessorTaskId).Distinct(StringComparer.Ordinal).ToList();
        var successorIds = edges.Where(e => e.PredecessorTaskId == taskId)
            .Select(e => e.SuccessorTaskId).Distinct(StringComparer.Ordinal).ToList();

        var evaluation = await _dependencies.EvaluateAsync(workspaceId, taskId, ct);

        // 前置链展开（BFS，深度上限 + 全局去重；环在渲染期由 onPath 标注，此处不抛异常）。
        var adjacency = new Dictionary<string, List<TaskDependency>>(StringComparer.Ordinal)
        {
            [taskId] = edges.ToList(),
        };
        var knownIds = new HashSet<string>(StringComparer.Ordinal) { taskId };
        var queue = new Queue<(string Id, int Depth)>();
        foreach (var id in predecessorIds)
        {
            if (knownIds.Add(id))
            {
                queue.Enqueue((id, 1));
            }
        }

        while (queue.Count > 0)
        {
            var (current, depth) = queue.Dequeue();
            if (depth >= DependencyTreeMaxDepth || adjacency.ContainsKey(current))
            {
                continue;
            }

            var currentEdges = await _dependencies.ListAsync(workspaceId, current, ct);
            adjacency[current] = currentEdges.ToList();
            foreach (var parentId in currentEdges.Where(e => e.SuccessorTaskId == current)
                         .Select(e => e.PredecessorTaskId).Distinct(StringComparer.Ordinal))
            {
                if (knownIds.Add(parentId))
                {
                    queue.Enqueue((parentId, depth + 1));
                }
            }
        }

        // 涉及任务（链上全部 + 直接后继）的 title/status 一次批量查询。
        var allIds = adjacency.Keys.Concat(successorIds).ToList();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var cards = await db.WorkspaceTasks.AsNoTracking()
            .Where(t => t.WorkspaceId == workspaceId && allIds.Contains(t.TaskId))
            .Select(t => new { t.TaskId, t.Title, t.Status, t.DisplayKey })
            .ToDictionaryAsync(
                t => t.TaskId,
                t => (Title: (string?)t.Title, t.Status, t.DisplayKey),
                StringComparer.Ordinal);

        var brokenSet = evaluation.BrokenByTaskIds.ToHashSet(StringComparer.Ordinal);
        var waitingSet = evaluation.WaitingOnTaskIds.ToHashSet(StringComparer.Ordinal);

        var predecessors = predecessorIds
            .Select(id => ToDependencyEdge(
                id,
                cards,
                brokenSet.Contains(id) ? "broken" : waitingSet.Contains(id) ? "waiting" : "satisfied"))
            .ToList();

        var successors = new List<TaskAdminDependencyEdge>();
        foreach (var successorId in successorIds)
        {
            string state;
            if (!cards.ContainsKey(successorId))
            {
                // 后继卡已被硬删（防御；正常数据下依赖边随卡硬删不可达）：按 broken 呈现，不抛异常。
                state = "broken";
            }
            else
            {
                var successorEvaluation = await _dependencies.EvaluateAsync(workspaceId, successorId, ct);
                state = successorEvaluation.BrokenByTaskIds.Contains(taskId) ? "broken"
                    : successorEvaluation.WaitingOnTaskIds.Contains(taskId) ? "waiting"
                    : "satisfied";
            }

            successors.Add(ToDependencyEdge(successorId, cards, state));
        }

        var info = new TaskAdminDependencyInfo
        {
            State = evaluation.State.ToString().ToLowerInvariant(),
            ReasonCode = evaluation.ReasonCode,
            Predecessors = predecessors,
            Successors = successors,
        };
        var tree = BuildDependencyTreeText(taskId, cards, adjacency, predecessors, successors);
        return (info, tree);
    }

    private static TaskAdminDependencyEdge ToDependencyEdge(
        string taskId,
        Dictionary<string, (string? Title, WorkspaceTaskStatus Status, string DisplayKey)> cards,
        string evaluationState)
    {
        if (!cards.TryGetValue(taskId, out var card))
        {
            return new TaskAdminDependencyEdge
            {
                TaskId = taskId,
                Title = null,
                Status = null,
                EvaluationState = evaluationState,
            };
        }

        return new TaskAdminDependencyEdge
        {
            TaskId = taskId,
            Title = card.Title,
            DisplayKey = card.DisplayKey,
            Status = TaskWireMaps.StatusToString(card.Status),
            EvaluationState = evaluationState,
        };
    }

    /// <summary>
    /// 服务端生成的多行缩进依赖树文本（确定性）：无依赖 → "(no dependencies)"；
    /// 前置链递展开（深度上限内），行尾标注卡状态与评估状态；遇环 → "(cycle detected)"，不抛异常。
    /// </summary>
    private static string BuildDependencyTreeText(
        string rootId,
        Dictionary<string, (string? Title, WorkspaceTaskStatus Status, string DisplayKey)> cards,
        Dictionary<string, List<TaskDependency>> adjacency,
        IReadOnlyList<TaskAdminDependencyEdge> predecessors,
        IReadOnlyList<TaskAdminDependencyEdge> successors)
    {
        if (predecessors.Count == 0 && successors.Count == 0)
        {
            return "(no dependencies)";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"self: {rootId} | {TitleOf(cards, rootId)} | {StatusOf(cards, rootId)}");
        sb.AppendLine("predecessors:");
        var onPath = new HashSet<string>(StringComparer.Ordinal) { rootId };
        foreach (var edge in predecessors)
        {
            AppendEdgeLine(sb, edge, "<-", "  ");
            RenderAncestors(sb, edge.TaskId, adjacency, cards, onPath, depth: 2);
        }

        sb.AppendLine("successors:");
        foreach (var edge in successors)
        {
            AppendEdgeLine(sb, edge, "->", "  ");
        }

        return sb.ToString().TrimEnd();
    }

    private static void RenderAncestors(
        StringBuilder sb,
        string id,
        Dictionary<string, List<TaskDependency>> adjacency,
        Dictionary<string, (string? Title, WorkspaceTaskStatus Status, string DisplayKey)> cards,
        HashSet<string> onPath,
        int depth)
    {
        var parents = adjacency.TryGetValue(id, out var edges)
            ? edges.Where(e => e.SuccessorTaskId == id)
                .Select(e => e.PredecessorTaskId)
                .Distinct(StringComparer.Ordinal)
                .ToList()
            : [];
        var indent = new string(' ', depth * 2);
        foreach (var parentId in parents)
        {
            sb.AppendLine($"{indent}<- {parentId} | {TitleOf(cards, parentId)} | {StatusOf(cards, parentId)}");
            if (onPath.Contains(parentId))
            {
                sb.AppendLine($"{indent}  (cycle detected)");
                continue;
            }

            onPath.Add(parentId);
            RenderAncestors(sb, parentId, adjacency, cards, onPath, depth + 1);
            onPath.Remove(parentId);
        }
    }

    private static void AppendEdgeLine(
        StringBuilder sb,
        TaskAdminDependencyEdge edge,
        string arrow,
        string indent) => sb.AppendLine(
        $"{indent}{arrow} {edge.TaskId} | {edge.Title ?? "-"} | {edge.Status ?? "-"} | {edge.EvaluationState}");

    private static string TitleOf(
        Dictionary<string, (string? Title, WorkspaceTaskStatus Status, string DisplayKey)> cards,
        string taskId) => cards.TryGetValue(taskId, out var card) ? card.Title ?? "-" : "-";

    private static string StatusOf(
        Dictionary<string, (string? Title, WorkspaceTaskStatus Status, string DisplayKey)> cards,
        string taskId) => cards.TryGetValue(taskId, out var card) ? TaskWireMaps.StatusToString(card.Status) : "-";

    // ── Stage 2：父子层级校验与只读聚合（D1/D3/D5）────────────

    /// <summary>
    /// 挂父校验（单层，D1）：复用 <see cref="TaskHierarchyRules"/>，<b>不另造一套规则</b>。
    /// 失败抛 <see cref="TaskStoreException"/>（结构化错误码，由工具层转 wire code），
    /// 绝不让裸 ArgumentException 逃到调用方。
    /// </summary>
    private async Task ValidateParentOrThrowAsync(
        string workspaceId,
        string? taskId,
        string? parentTaskId,
        CancellationToken ct)
    {
        var rejection = await ValidateParentAsync(workspaceId, taskId, parentTaskId, ct);
        if (rejection is null)
        {
            return;
        }

        throw new TaskStoreException(
            rejection.Value,
            rejection.Value == TaskErrorCode.TaskParentNotFound
                ? $"Parent task '{parentTaskId}' not found in workspace '{workspaceId}'."
                : $"Parent '{parentTaskId}' violates the single-level hierarchy rule (self reference or parent already has a parent).",
            taskId,
            expectedVersion: null,
            actualVersion: null);
    }

    /// <summary>
    /// 返回 null = 合法；否则返回契约错误码。
    /// <paramref name="taskId"/> 为 null（create 尚未生成子卡 ID）时只校验「父存在 + 单层」，
    /// 与 <see cref="TaskHierarchyRules.ValidateParentAssignment"/> 同一口径。
    /// </summary>
    private async Task<TaskErrorCode?> ValidateParentAsync(
        string workspaceId,
        string? taskId,
        string? parentTaskId,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(parentTaskId))
        {
            return null;
        }

        var parent = await _store.GetTaskAsync(workspaceId, parentTaskId, ct);
        if (string.IsNullOrEmpty(taskId))
        {
            if (parent is null)
            {
                return TaskErrorCode.TaskParentNotFound;
            }

            return string.IsNullOrEmpty(parent.ParentTaskId) ? null : TaskErrorCode.TaskHierarchyInvalid;
        }

        var candidates = new List<WorkspaceTask>(2);
        var self = await _store.GetTaskAsync(workspaceId, taskId, ct);
        if (self is not null)
        {
            candidates.Add(self);
        }

        if (parent is not null)
        {
            candidates.Add(parent);
        }

        return TaskHierarchyRules.ValidateParentAssignment(taskId, parentTaskId, candidates);
    }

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
}
