using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// TB-02: SQLite 实现的 <see cref="ITaskStore"/>。落地 workspace_tasks + task_events 两张表，
/// 含 CAS 乐观并发、Task+Event 原子提交、归档字段持久化与硬删语义。
/// <para>
/// 全部走原始 SQL（参照 SqliteAgentOrchestrationStore / SqliteExecutionJournal 惯例），
/// 表结构由 EF Core 模型（WorkspaceTaskEntity / TaskEventEntity）+ EnsureCreated 建表。
/// 枚举写 int、时间写 DateTimeOffset（TEXT ISO8601 "O" 格式）、列名 snake_case。
/// </para>
/// </summary>
public sealed class SqliteWorkspaceTaskStore(
    IDbContextFactory<PlatformDbContext> dbFactory, IOutboxCommitSignal? signal = null,
    PuddingCode.Runtime.INodeBindings? nodes = null) : ITaskStore
{
    private WorkspaceTask WithNode(WorkspaceTask task) => nodes == null ? task :
        task with { NodeOverride = nodes.TaskNode(task.WorkspaceId, task.TaskId) };

    private const IsolationLevel TxLevel = IsolationLevel.Serializable;
    private const int TaskCreated = (int)TaskEventType.TaskCreated;
    private const long AutoSequence = 0;

    /// <summary>
    /// SELECT/MapTask 共享的列清单（<b>位置序契约</b>）：<see cref="MapTask"/> 按序号读列，
    /// 任何新列只能<b>追加到本清单末尾</b>，严禁在中间插入，否则其后所有字段静默错位。
    /// parent_task_id 保留序号 35，交付版本和验收关联追加到序号 36 至 38，写入计划为 39，工作项类型为 40，所属模块为 41，所属排期为 42，
    /// 结束结论（resolution）为 43，转化目标（converted_to_task_id）为 44，缺陷严重程度（defect_severity）为 45。
    /// 策略模板与规则包为 46、47，并行组为 48，任务号、子任务号和显示编号为 49 至 51，分诊与版本关联为 52 至 56。
    /// </summary>
    private const string TaskColumns = """
        task_id, workspace_id, title, description, acceptance_criteria, status, priority,
        execution_window, preferred_agent_id, task_type, required_capabilities_json,
        required_provider_id, required_model_id, allow_agent_fallback, auto_dispatch_enabled,
        active_assignment_id, not_before_utc, due_at_utc,
        next_eligible_at_utc, sort_order, progress_percent, progress_summary, blocker_kind,
        blocker_reason, failure_code, failure_reason, version, created_by, updated_by,
        created_at_utc, updated_at_utc, completed_at_utc, failed_at_utc, archived_at_utc, origin,
        parent_task_id, delivery_revision, current_gate_run_id, completion_receipt_id, write_plan_json, work_item_kind, module_id, milestone_id, resolution, converted_to_task_id, defect_severity, dispatch_policy_template_id, verification_rule_pack_ids, parallel_group,
        task_number, subtask_number, display_key,
        triage_state, reporter_user_id, found_in_release_id, found_in_artifact_id, fixed_in_release_id
        """;

    /// <inheritdoc />
    public Task<WorkspaceTask> CreateTaskAsync(CreateTaskRequest request, CancellationToken ct = default)
        => CreateWithParentAsync(request, null, ct);

    internal async Task<WorkspaceTask> CreateWithParentAsync(CreateTaskRequest request, string? parentTaskId,
        CancellationToken ct, string? clientRequestId = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(TxLevel, ct);
        await db.Database.UseTransactionAsync(tx, ct);

        // SQLite 非延迟写事务串行化同键请求。重放在分配编号、写事件、初始化阶段和唤醒派发之前返回。
        if (clientRequestId != null)
        {
            var existingId = await db.Database.SqlQuery<string>($"""
                SELECT task_id AS Value FROM task_create_requests
                WHERE workspace_id={request.WorkspaceId} AND actor_id={request.CreatedBy} AND request_id={clientRequestId}
                """).SingleOrDefaultAsync(ct);
            if (existingId != null)
                return await ReadTaskAsync(conn, tx, request.WorkspaceId, existingId, ct)
                    ?? throw new TaskStoreException(TaskErrorCode.TaskNotFound, "原任务已删除，请重新发起创建。", existingId);
        }

        var task = PrepareTask(request, DateTimeOffset.UtcNow);
        if (task.AutoDispatchEnabled || task.DispatchPolicyTemplateId != null)
            TaskTriage.RequireDispatch(task);
        if (task.ModuleId == null && task.WritePlan?.WriteScopes is { Length: > 0 } paths)
            task = task with { ModuleId = await TaskModuleStore.MatchAsync(db, task.WorkspaceId, paths, ct) };
        await EnsureModuleExistsAsync(db, task.WorkspaceId, task.ModuleId, ct);
        await EnsureMilestoneExistsAsync(db, task.WorkspaceId, task.MilestoneId, ct);
        task = await WriteCreatedTaskAsync(task with { ParentTaskId = parentTaskId }, tx, ct);
        if (clientRequestId != null)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO task_create_requests(workspace_id, actor_id, request_id, task_id)
                VALUES ({task.WorkspaceId}, {task.CreatedBy}, {clientRequestId}, {task.TaskId})
                """, ct);
        if (request.Dependencies != null)
            await TaskDependencyStore.ApplyAsync(db, task.WorkspaceId, task.TaskId, request.Dependencies, task.CreatedAtUtc, ct);
        if (task.DispatchPolicyTemplateId != null || task.VerificationRulePackIds?.Length > 0)
        {
            var row = await TaskStageService.Card(db, task.WorkspaceId, task.TaskId, ct);
            await TaskStageService.SyncPatch(db, row, task.CreatedBy, task.VerificationRulePackIds != null, ct);
        }
        await tx.CommitAsync(ct);
        if (task.TriageState == TaskTriage.Accepted && task.WorkItemKind != WorkItemKind.Issue) signal?.Notify();
        return task;
    }

    internal static string? ParallelGroup(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length <= 64 ? value.Trim()
            : throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "并行组名称最多 64 个字符。");

    internal static WorkspaceTask PrepareTask(CreateTaskRequest request, DateTimeOffset now) =>
        new()
        {
            TaskId = Guid.NewGuid().ToString("N"),
            WorkspaceId = request.WorkspaceId,
            Title = request.Title,
            Description = request.Description,
            AcceptanceCriteria = request.AcceptanceCriteria,
            WritePlan = TaskWritePlans.Merge(null, request.WritePlan),
            ParallelGroup = ParallelGroup(request.ParallelGroup),
            Status = WorkspaceTaskStatus.Backlog,
            Priority = request.Priority,
            ExecutionWindow = request.ExecutionWindow,
            PreferredAgentId = request.PreferredAgentId,
            TaskType = TaskRoutingMetadata.NormalizeTaskType(request.TaskType),
            WorkItemKind = request.WorkItemKind,
            TriageState = request.TriageState,
            ReporterUserId = request.ReporterUserId,
            FoundInReleaseId = request.FoundInReleaseId,
            FoundInArtifactId = request.FoundInArtifactId,
            ModuleId = string.IsNullOrWhiteSpace(request.ModuleId) ? null : request.ModuleId.Trim(),
            MilestoneId = string.IsNullOrWhiteSpace(request.MilestoneId) ? null : request.MilestoneId.Trim(),
            DefectSeverity = request.DefectSeverity,
            RequiredCapabilityIds = TaskRoutingMetadata.NormalizeCapabilityIds(request.RequiredCapabilityIds),
            RequiredProviderId = TaskRoutingMetadata.NormalizeOptionalIdentifier(request.RequiredProviderId, 64, "requiredProviderId"),
            RequiredModelId = TaskRoutingMetadata.NormalizeOptionalIdentifier(request.RequiredModelId, 128, "requiredModelId"),
            AllowAgentFallback = request.AllowAgentFallback,
            AutoDispatchEnabled = request.AutoDispatchEnabled,
            DispatchPolicyTemplateId = request.DispatchPolicyTemplateId,
            VerificationRulePackIds = request.VerificationRulePackIds,
            NotBeforeUtc = request.NotBeforeUtc,
            DueAtUtc = request.DueAtUtc,
            SortOrder = request.SortOrder,
            Origin = request.Origin,
            CreatedBy = request.CreatedBy,
            UpdatedBy = request.UpdatedBy,
            Version = 1,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };

    /// <summary>Writes the task and its first ledger event using the caller's transaction.</summary>
    internal static async Task<WorkspaceTask> WriteCreatedTaskAsync(WorkspaceTask task, SqliteTransaction tx, CancellationToken ct)
    {
        task = await AllocateNumberAsync(tx, task, ct);
        var createdEvent = new TaskEvent
        {
            EventId = Guid.NewGuid().ToString("N"),
            TaskId = task.TaskId,
            WorkspaceId = task.WorkspaceId,
            Sequence = 1,
            EventType = TaskEventType.TaskCreated,
            ActorId = task.CreatedBy ?? task.UpdatedBy,
            Origin = task.Origin,
            CreatedAtUtc = task.CreatedAtUtc,
        };

        var conn = tx.Connection ?? throw new InvalidOperationException("The task transaction is closed.");
        await InsertTaskAsync(conn, tx, task, ct);
        await InsertEventAsync(conn, tx, createdEvent, ct);
        await DomainEventOutboxWriter.AppendTaskAsync(conn, tx, task, createdEvent, task.CreatedBy ?? task.UpdatedBy, ct);
        return task;
    }

    /// <inheritdoc />
    public async Task<WorkspaceTask?> GetTaskAsync(string workspaceId, string taskId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync(ct);
        var task = await ReadTaskAsync(conn, null, workspaceId, taskId, ct);
        return task == null ? null : WithNode(task);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<WorkspaceTask>> QueryTasksAsync(TaskQuery query, CancellationToken ct = default)
        => await QueryTasksCoreAsync(query, statuses: null, ct);

    /// <summary>
    /// B2 boardColumn 过滤重载：<paramref name="statuses"/> 非空时生成 status IN (...) 子句，
    /// 与 <see cref="TaskQuery.Status"/>（单值）取交集；keyset 游标语义不变。不改变 ITaskStore 既有方法签名。
    /// </summary>
    public async Task<IReadOnlyList<WorkspaceTask>> QueryTasksAsync(
        TaskQuery query,
        IReadOnlyList<WorkspaceTaskStatus>? statuses,
        CancellationToken ct = default)
        => await QueryTasksCoreAsync(query, statuses, ct);

    internal async Task<IReadOnlyList<WorkspaceTask>> QueryTasksCoreAsync(
        TaskQuery query,
        IReadOnlyList<WorkspaceTaskStatus>? statuses,
        CancellationToken ct,
        TaskListOrder order = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = query.Limit <= 0 ? 100 : query.Limit;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {TaskColumns} FROM workspace_tasks
            WHERE {BuildFilters(query, statuses, cmd)}
            {order.PageSql(cmd, query.Cursor)}
            LIMIT @limit
            """;
        AddParam(cmd, "@limit", limit);

        var results = new List<WorkspaceTask>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(WithNode(MapTask(reader)));
        }

        return results.AsReadOnly();
    }

    private static string BuildFilters(TaskQuery query, IReadOnlyList<WorkspaceTaskStatus>? statuses, SqliteCommand cmd)
    {
        AddParam(cmd, "@workspaceId", query.WorkspaceId);
        AddParam(cmd, "@status", query.Status.HasValue ? (int)query.Status.Value : null);
        AddParam(cmd, "@agentId", query.AgentId);
        AddParam(cmd, "@priority", query.Priority.HasValue ? (int)query.Priority.Value : null);
        AddParam(cmd, "@parentId", query.ParentTaskId);
        AddParam(cmd, "@severity", query.DefectSeverity is { } severity ? TaskWireMaps.DefectSeverityToString(severity) : null);
        var where = $"""
            workspace_id = @workspaceId
            AND (@status IS NULL OR status = @status)
            AND {StatusInOrTrue(BuildStatusInClause(statuses, cmd))}
            AND (@agentId IS NULL OR preferred_agent_id = @agentId)
            AND (@priority IS NULL OR priority = @priority)
            AND (@parentId IS NULL OR parent_task_id = @parentId)
            AND (@severity IS NULL OR defect_severity = @severity)
            """;
        // instr treats the underscore in a child key literally.
        foreach (var term in (query.Query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var param = "@term" + cmd.Parameters.Count.ToString(CultureInfo.InvariantCulture);
            AddParam(cmd, param, term.ToLowerInvariant());
            where += $" AND (instr(display_key, {param}) OR instr(lower(title), {param}) OR instr(lower('#' || task_id), {param}))";
        }
        return where;
    }

    /// <summary>Count the full filtered set independently of the current page cursor.</summary>
    public async Task<int> CountTasksAsync(
        TaskQuery query,
        IReadOnlyList<WorkspaceTaskStatus>? statuses,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM workspace_tasks WHERE {BuildFilters(query, statuses, cmd)}";
        var scalar = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public async Task<WorkspaceTask> UpdateTaskAsync(UpdateTaskRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!request.ClearModule && !string.IsNullOrWhiteSpace(request.ModuleId))
        {
            var taskWorkspaceId = await db.WorkspaceTasks.AsNoTracking()
                .Where(t => t.TaskId == request.TaskId)
                .Select(t => t.WorkspaceId)
                .FirstOrDefaultAsync(ct);
            if (taskWorkspaceId is not null)
            {
                await EnsureModuleExistsAsync(db, taskWorkspaceId, request.ModuleId.Trim(), ct);
            }
        }

        if (!request.ClearMilestone && !string.IsNullOrWhiteSpace(request.MilestoneId))
        {
            var taskWorkspaceId = await db.WorkspaceTasks.AsNoTracking()
                .Where(t => t.TaskId == request.TaskId)
                .Select(t => t.WorkspaceId)
                .FirstOrDefaultAsync(ct);
            if (taskWorkspaceId is not null)
            {
                await EnsureMilestoneExistsAsync(db, taskWorkspaceId, request.MilestoneId.Trim(), ct);
            }
        }

        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(TxLevel, ct);
        try
        {
            // Both snapshots belong to the same writer transaction as the version check and ledger insert.
            var before = await ReadTaskAsync(conn, tx, null, request.TaskId, ct);
            if (before != null)
                TaskTriage.CheckEdit(before, request.WorkItemKind, request.AutoDispatchEnabled, request.DispatchPolicyTemplateId);
            if (request.AcceptanceCriteria != null && request.AcceptanceCriteria != before?.AcceptanceCriteria)
            {
                await using var locked = conn.CreateCommand();
                locked.Transaction = tx;
                locked.CommandText = "SELECT acceptance_criteria_markdown FROM workspace_tasks WHERE task_id=@id";
                AddParam(locked, "@id", request.TaskId);
                if (await locked.ExecuteScalarAsync(ct) is string)
                    throw TaskConclusionGate.Conflict(request.TaskId, "业务验收标准已锁定。");
            }
            var (sql, parameters) = BuildUpdateSql(request);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            foreach (var p in parameters)
            {
                AddParam(cmd, p.Name, p.Value);
            }

            AddParam(cmd, "@now", now.ToString("O"));
            AddParam(cmd, "@taskId", request.TaskId);
            AddParam(cmd, "@expectedVersion", request.ExpectedVersion);

            var affected = await cmd.ExecuteNonQueryAsync(ct);
            if (affected == 0)
            {
                var currentVersion = await ReadVersionAsync(conn, tx, request.TaskId, ct);
                if (currentVersion is null)
                {
                    throw new TaskStoreException(
                        TaskErrorCode.TaskNotFound,
                        $"Task '{request.TaskId}' not found.",
                        request.TaskId,
                        request.ExpectedVersion,
                        null);
                }

                throw new TaskStoreException(
                    TaskErrorCode.TaskVersionConflict,
                    $"Task '{request.TaskId}' version conflict: expected {request.ExpectedVersion}, actual {currentVersion}.",
                    request.TaskId,
                    request.ExpectedVersion,
                    currentVersion);
            }

            var updated = await ReadTaskAsync(conn, tx, null, request.TaskId, ct);
            if (request.Dependencies != null || request.DispatchPolicyTemplateId != null || request.VerificationRulePackIds != null)
                await db.Database.UseTransactionAsync(tx, ct);
            if (request.Dependencies != null)
                await TaskDependencyStore.ApplyAsync(db, updated!.WorkspaceId, request.TaskId, request.Dependencies, now, ct);
            if (request.DispatchPolicyTemplateId != null || request.VerificationRulePackIds != null)
            {
                var row = await TaskStageService.Card(db, updated!.WorkspaceId, request.TaskId, ct);
                await TaskStageService.SyncPatch(db, row, request.UpdatedBy, request.VerificationRulePackIds != null, ct);
            }

            var evt = new TaskEvent
            {
                EventId = Guid.NewGuid().ToString("N"),
                TaskId = request.TaskId,
                WorkspaceId = updated!.WorkspaceId,
                Sequence = AutoSequence,
                EventType = TaskEventType.TaskUpdated,
                ActorId = request.UpdatedBy,
                Changes = TaskEventSnapshot.From(before!).ChangesTo(TaskEventSnapshot.From(updated)),
                CreatedAtUtc = now,
            };
            await InsertEventAsync(conn, tx, evt, ct);
            await DomainEventOutboxWriter.AppendTaskAsync(conn, tx, updated, evt, request.UpdatedBy, ct);
            await tx.CommitAsync(ct);
            signal?.Notify();

            return updated;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// 同一写事务内校验层级、调整编号并按版本更新父子关系，保留状态和历史。
    /// </summary>
    /// <param name="taskId">子卡任务 ID。</param>
    /// <param name="parentTaskId">母任务 ID；null 或空字符串表示脱挂为顶层任务。</param>
    /// <param name="expectedVersion">CAS 期望版本。</param>
    /// <param name="updatedBy">最后更新者；null 时保留原值。</param>
    /// <param name="ct">取消令牌。</param>
    public Task<WorkspaceTask> SetParentTaskIdAsync(
        string taskId,
        string? parentTaskId,
        int expectedVersion,
        string? updatedBy = null,
        CancellationToken ct = default)
        => SetParentAsync(null, taskId, parentTaskId, expectedVersion, updatedBy, ct);

    // Check both directions under the writer lock so two simultaneous attachments cannot add a third level.
    private static async Task<long> ValidateParentAsync(SqliteTransaction tx, WorkspaceTask task, string parentId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(parentId))
            throw new TaskStoreException(TaskErrorCode.TaskHierarchyInvalid, "请选择要关联的任务。");
        var parent = await ReadTaskAsync(tx.Connection!, tx, task.WorkspaceId, parentId, ct);
        if (TaskHierarchyRules.ValidateParentAssignment(task.TaskId, parentId, parent == null ? [] : [parent]) is { } error)
            throw new TaskStoreException(error, "请选择同一工作区内的其他顶层任务。");
        await using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM workspace_tasks WHERE workspace_id = @ws AND parent_task_id = @id LIMIT 1";
        AddParam(cmd, "@ws", task.WorkspaceId);
        AddParam(cmd, "@id", task.TaskId);
        if (await cmd.ExecuteScalarAsync(ct) != null)
            throw new TaskStoreException(TaskErrorCode.TaskHierarchyInvalid, "请先移出已有子任务。");
        if (parent!.TaskNumber == 0)
            throw new TaskStoreException(TaskErrorCode.TaskHierarchyInvalid, "父任务尚未编号，请刷新后重试。");
        return parent.TaskNumber;
    }

    // The counter, task and event share the caller's write transaction. The indexed MAX also
    // accounts for numbered rows imported since bootstrap, but can never lower the counter.
    private static async Task<WorkspaceTask> AllocateNumberAsync(SqliteTransaction tx, WorkspaceTask task, CancellationToken ct)
    {
        long? parentNumber = task.ParentTaskId is { } parentId
            ? await ValidateParentAsync(tx, task, parentId, ct)
            : null;
        await using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        AddParam(cmd, "@ws", task.WorkspaceId);
        AddParam(cmd, "@parent", task.ParentTaskId ?? "");
        cmd.CommandText = """
            INSERT INTO workspace_task_number_counters (workspace_id, parent_task_id, last_number)
            VALUES (@ws, @parent, 1 + COALESCE(CASE WHEN @parent = '' THEN
                (SELECT MAX(task_number) FROM workspace_tasks WHERE workspace_id = @ws)
            ELSE
                (SELECT MAX(subtask_number) FROM workspace_tasks WHERE workspace_id = @ws AND parent_task_id = @parent)
            END, 0))
            ON CONFLICT (workspace_id, parent_task_id) DO UPDATE
                SET last_number = MAX(last_number + 1, excluded.last_number)
            RETURNING last_number
            """;
        var next = (long)(await cmd.ExecuteScalarAsync(ct))!;
        var number = parentNumber ?? next;
        long? sub = parentNumber.HasValue ? next : null;
        return task with
        {
            TaskNumber = number,
            SubtaskNumber = sub,
            DisplayKey = sub == null ? FormattableString.Invariant($"#{number}") : FormattableString.Invariant($"#{number}_{sub:D2}")
        };
    }

    private static void BindNumber(SqliteCommand cmd, WorkspaceTask task)
    {
        AddParam(cmd, "@number", task.TaskNumber);
        AddParam(cmd, "@sub", task.SubtaskNumber);
        AddParam(cmd, "@displayKey", task.DisplayKey);
    }

    internal async Task<WorkspaceTask> SetParentAsync(string? workspaceId, string taskId, string? parentTaskId,
        int expectedVersion, string? updatedBy, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(TxLevel, ct);
        try
        {
            var current = await ReadTaskAsync(conn, tx, workspaceId, taskId, ct)
                ?? throw new TaskStoreException(TaskErrorCode.TaskNotFound, "找不到该任务。", taskId, expectedVersion, null);
            if (current.Version != expectedVersion)
                throw new TaskStoreException(TaskErrorCode.TaskVersionConflict, "任务已更新，请刷新后重试。",
                    taskId, expectedVersion, current.Version);
            if (parentTaskId == "") parentTaskId = null;
            var numbered = current.ParentTaskId == parentTaskId
                ? current
                : await AllocateNumberAsync(tx, current with { ParentTaskId = parentTaskId }, ct);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE workspace_tasks
                SET parent_task_id = @parentTaskId,
                    task_number = @number, subtask_number = @sub, display_key = @displayKey,
                    updated_by = COALESCE(@updatedBy, updated_by),
                    version = version + 1,
                    updated_at_utc = @now
                WHERE task_id = @taskId AND version = @expectedVersion
                """;
            AddParam(cmd, "@parentTaskId", parentTaskId);
            BindNumber(cmd, numbered);
            AddParam(cmd, "@updatedBy", updatedBy);
            AddParam(cmd, "@now", now.ToString("O"));
            AddParam(cmd, "@taskId", taskId);
            AddParam(cmd, "@expectedVersion", expectedVersion);

            if (await cmd.ExecuteNonQueryAsync(ct) != 1)
                throw new TaskStoreException(TaskErrorCode.TaskVersionConflict, "任务已更新，请刷新后重试。", taskId, expectedVersion, current.Version);

            var updated = await ReadTaskAsync(conn, tx, null, taskId, ct);

            var evt = new TaskEvent
            {
                EventId = Guid.NewGuid().ToString("N"),
                TaskId = taskId,
                WorkspaceId = updated!.WorkspaceId,
                Sequence = AutoSequence,
                EventType = TaskEventType.TaskUpdated,
                ActorId = updatedBy,
                Changes = TaskEventSnapshot.From(current).ChangesTo(TaskEventSnapshot.From(updated)),
                CreatedAtUtc = now,
            };
            await InsertEventAsync(conn, tx, evt, ct);
            await DomainEventOutboxWriter.AppendTaskAsync(conn, tx, updated, evt, updatedBy, ct);
            await tx.CommitAsync(ct);
            signal?.Notify();

            return updated;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Stage 2（D2/D3 只读聚合）：按母卡读取直接子卡。
    /// <para>
    /// 只读原语：不写库、不触碰任何 Status / BoardColumn（D3 禁止母卡状态从子卡派生）。
    /// 母卡 ID 为空或空白工作区返回空集合；按子任务编号和任务 ID 升序排列。
    /// 本方法为<b>新增</b>，不改变既有方法签名。
    /// </para>
    /// </summary>
    public async Task<IReadOnlyList<WorkspaceTask>> ListChildrenAsync(
        string workspaceId,
        string? parentTaskId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrEmpty(parentTaskId))
        {
            return [];
        }

        return await QueryChildrenCoreAsync(workspaceId, [parentTaskId], ct);
    }

    /// <summary>
    /// Stage 2：批量读取多张母卡的子卡（列表页一次性聚合，避免 N+1 查询）。
    /// 返回的行按母卡混排；调用方按 <see cref="WorkspaceTask.ParentTaskId"/> 自行分组。
    /// </summary>
    public async Task<IReadOnlyList<WorkspaceTask>> ListChildrenAsync(
        string workspaceId,
        IReadOnlyCollection<string> parentTaskIds,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        if (parentTaskIds is null || parentTaskIds.Count == 0)
        {
            return [];
        }

        var distinctParentIds = parentTaskIds
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return await QueryChildrenCoreAsync(workspaceId, distinctParentIds, ct);
    }

    /// <summary>
    /// Stage 2（D3 只读聚合投影）：按母卡统计子卡总数 / 终态数 / 未终态数。
    /// 统计口径复用 <see cref="TaskHierarchyRules.CountChildren"/>，<b>不</b>写回也不派生母卡 Status。
    /// </summary>
    public async Task<TaskHierarchyCounts> CountChildrenAsync(
        string workspaceId,
        string? parentTaskId,
        CancellationToken ct = default)
    {
        var children = await ListChildrenAsync(workspaceId, parentTaskId, ct);
        return TaskHierarchyRules.CountChildren(parentTaskId, children);
    }

    private async Task<IReadOnlyList<WorkspaceTask>> QueryChildrenCoreAsync(
        string workspaceId,
        IReadOnlyCollection<string> parentTaskIds,
        CancellationToken ct)
    {
        if (parentTaskIds.Count == 0)
        {
            return [];
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        var placeholders = new List<string>(parentTaskIds.Count);
        var index = 0;
        AddParam(cmd, "@workspaceId", workspaceId);
        foreach (var parentTaskId in parentTaskIds)
        {
            var name = "@parent" + index++.ToString(CultureInfo.InvariantCulture);
            placeholders.Add(name);
            AddParam(cmd, name, parentTaskId);
        }

        cmd.CommandText = $"""
            SELECT {TaskColumns}
            FROM workspace_tasks
            WHERE workspace_id = @workspaceId
              AND parent_task_id IN ({string.Join(", ", placeholders)})
            ORDER BY subtask_number ASC, task_id ASC
            """;

        var results = new List<WorkspaceTask>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(WithNode(MapTask(reader)));
        }

        return results.AsReadOnly();
    }

    private static async Task<bool> ExistsChildAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string workspaceId,
        string taskId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM workspace_tasks
            WHERE workspace_id = @workspaceId AND parent_task_id = @taskId
            LIMIT 1
            """;
        AddParam(cmd, "@workspaceId", workspaceId);
        AddParam(cmd, "@taskId", taskId);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is not null && result is not DBNull;
    }

    /// <inheritdoc />
    public async Task<bool> HardDeleteTaskAsync(string workspaceId, string taskId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(TxLevel, ct);
        try
        {
            var task = await ReadTaskAsync(conn, tx, workspaceId, taskId, ct);
            if (task is null || task.Status != WorkspaceTaskStatus.Backlog || task.ActiveAssignmentId != null)
            {
                await tx.CommitAsync(ct);
                return false;
            }

            // Stage 2（D4）：禁止硬删除有子卡的任务。硬删母卡会让子卡的 parent_task_id 悬空，
            // 破坏「母子层级」这一持久化事实；force 语义只到 cancel/archive 级联，绝不到硬删。
            if (await ExistsChildAsync(conn, tx, workspaceId, taskId, ct))
            {
                await tx.CommitAsync(ct);
                return false;
            }

            var hasOtherEvents = await HasHistoryAsync(conn, tx, workspaceId, taskId, ct);
            if (hasOtherEvents)
            {
                await tx.CommitAsync(ct);
                return false;
            }

            await ExecuteAsync(
                conn, tx,
                "DELETE FROM task_events WHERE task_id = @taskId",
                ct,
                ("@taskId", taskId));
            await ExecuteAsync(
                conn, tx,
                "DELETE FROM workspace_tasks WHERE workspace_id = @workspaceId AND task_id = @taskId",
                ct,
                ("@workspaceId", workspaceId),
                ("@taskId", taskId));

            await tx.CommitAsync(ct);
            return true;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task AppendEventAsync(TaskEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(TxLevel, ct);
        try
        {
            var version = await ReadVersionAsync(conn, tx, evt.TaskId, ct);
            if (version is null)
            {
                throw new TaskStoreException(
                    TaskErrorCode.TaskNotFound,
                    $"Task '{evt.TaskId}' not found.",
                    evt.TaskId);
            }

            await InsertEventAsync(conn, tx, evt, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    // ── TB-11 comments ────────────────────────────────────────────

    /// <summary>新增任务评论/备注（单条 INSERT，返回领域记录 TaskComment）。</summary>
    public async Task<TaskComment> AddCommentAsync(
        string workspaceId,
        string taskId,
        TaskCommentAuthorKind authorKind,
        string? authorId,
        string content,
        CancellationToken ct = default)
    {
        var post = await new TaskDiscussionService(dbFactory).WriteAsync(
            workspaceId, taskId, authorKind, authorId, new TaskPostDraft(content), ct);
        return new TaskComment
        {
            CommentId = post.CommentId, TaskId = taskId, WorkspaceId = workspaceId,
            AuthorKind = authorKind, AuthorId = authorId, Content = post.Content, CreatedAtUtc = post.CreatedAtUtc,
        };
    }

    /// <summary>按创建时间升序返回任务评论/备注。</summary>
    public async Task<IReadOnlyList<TaskComment>> ListCommentsAsync(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT comment_id, task_id, workspace_id, author_kind, author_id, content, created_at_utc
            FROM task_comments
            WHERE workspace_id = @workspaceId AND task_id = @taskId
            ORDER BY created_at_utc ASC, id ASC
            """;
        AddParam(cmd, "@workspaceId", workspaceId);
        AddParam(cmd, "@taskId", taskId);

        var results = new List<TaskComment>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new TaskComment
            {
                CommentId = reader.GetString(0),
                TaskId = reader.GetString(1),
                WorkspaceId = reader.GetString(2),
                AuthorKind = (TaskCommentAuthorKind)reader.GetInt32(3),
                AuthorId = ReadStringNullable(reader, 4),
                Content = reader.GetString(5),
                CreatedAtUtc = ReadUtc(reader, 6),
            });
        }

        return results.AsReadOnly();
    }

    // ── SQL helpers ──────────────────────────────────────────────

    private static async Task InsertTaskAsync(
        SqliteConnection conn, SqliteTransaction tx, WorkspaceTask t, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO workspace_tasks
              (task_id, workspace_id, title, description, acceptance_criteria, status, priority,
               execution_window, preferred_agent_id, task_type, required_capabilities_json,
               required_provider_id, required_model_id, allow_agent_fallback, auto_dispatch_enabled,
               active_assignment_id, not_before_utc, due_at_utc,
               next_eligible_at_utc, sort_order, progress_percent, progress_summary, blocker_kind,
               blocker_reason, failure_code, failure_reason, version, created_by, updated_by,
               created_at_utc, updated_at_utc, completed_at_utc, failed_at_utc, archived_at_utc, origin,
               parent_task_id, write_plan_json, work_item_kind, module_id, milestone_id, resolution, converted_to_task_id, defect_severity, dispatch_policy_template_id, verification_rule_pack_ids, parallel_group,
               task_number, subtask_number, display_key,
               triage_state, reporter_user_id, found_in_release_id, found_in_artifact_id, fixed_in_release_id)
            VALUES
              (@taskId, @workspaceId, @title, @description, @acceptanceCriteria, @status, @priority,
               @executionWindow, @preferredAgentId, @taskType, @requiredCapabilitiesJson,
               @requiredProviderId, @requiredModelId, @allowAgentFallback, @autoDispatchEnabled,
               @activeAssignmentId, @notBeforeUtc, @dueAtUtc,
               @nextEligibleAtUtc, @sortOrder, @progressPercent, @progressSummary, @blockerKind,
               @blockerReason, @failureCode, @failureReason, @version, @createdBy, @updatedBy,
               @createdAtUtc, @updatedAtUtc, @completedAtUtc, @failedAtUtc, @archivedAtUtc, @origin,
               @parentTaskId, @writePlan, @workItemKind, @moduleId, @milestoneId, @resolution, @convertedToTaskId, @defectSeverity, @policy, @packs, @parallelGroup,
               @number, @sub, @displayKey,
               @triageState, @reporterUserId, @foundInReleaseId, @foundInArtifactId, @fixedInReleaseId)
            """;
        AddParam(cmd, "@taskId", t.TaskId);
        AddParam(cmd, "@workspaceId", t.WorkspaceId);
        AddParam(cmd, "@title", t.Title);
        AddParam(cmd, "@description", t.Description);
        AddParam(cmd, "@acceptanceCriteria", t.AcceptanceCriteria);
        AddParam(cmd, "@status", (int)t.Status);
        AddParam(cmd, "@priority", (int)t.Priority);
        AddParam(cmd, "@executionWindow", (int)t.ExecutionWindow);
        AddParam(cmd, "@preferredAgentId", t.PreferredAgentId);
        AddParam(cmd, "@taskType", t.TaskType);
        AddParam(cmd, "@requiredCapabilitiesJson", JsonSerializer.Serialize(t.RequiredCapabilityIds));
        AddParam(cmd, "@requiredProviderId", t.RequiredProviderId);
        AddParam(cmd, "@requiredModelId", t.RequiredModelId);
        AddParam(cmd, "@allowAgentFallback", t.AllowAgentFallback ? 1 : 0);
        AddParam(cmd, "@policy", t.DispatchPolicyTemplateId);
        AddParam(cmd, "@packs", JsonSerializer.Serialize(t.VerificationRulePackIds ?? []));
        AddParam(cmd, "@autoDispatchEnabled", t.AutoDispatchEnabled ? 1 : 0);
        AddParam(cmd, "@activeAssignmentId", t.ActiveAssignmentId);
        AddParam(cmd, "@notBeforeUtc", t.NotBeforeUtc?.ToString("O"));
        AddParam(cmd, "@dueAtUtc", t.DueAtUtc?.ToString("O"));
        AddParam(cmd, "@nextEligibleAtUtc", t.NextEligibleAtUtc?.ToString("O"));
        AddParam(cmd, "@sortOrder", t.SortOrder);
        AddParam(cmd, "@progressPercent", t.ProgressPercent);
        AddParam(cmd, "@progressSummary", t.ProgressSummary);
        AddParam(cmd, "@blockerKind", t.BlockerKind);
        AddParam(cmd, "@blockerReason", t.BlockerReason);
        AddParam(cmd, "@failureCode", t.FailureCode);
        AddParam(cmd, "@failureReason", t.FailureReason);
        AddParam(cmd, "@version", t.Version);
        AddParam(cmd, "@createdBy", t.CreatedBy);
        AddParam(cmd, "@updatedBy", t.UpdatedBy);
        AddParam(cmd, "@createdAtUtc", t.CreatedAtUtc.ToString("O"));
        AddParam(cmd, "@updatedAtUtc", t.UpdatedAtUtc.ToString("O"));
        AddParam(cmd, "@completedAtUtc", t.CompletedAtUtc?.ToString("O"));
        AddParam(cmd, "@failedAtUtc", t.FailedAtUtc?.ToString("O"));
        AddParam(cmd, "@archivedAtUtc", t.ArchivedAtUtc?.ToString("O"));
        AddParam(cmd, "@origin", t.Origin.HasValue ? (int)t.Origin.Value : null);
        AddParam(cmd, "@parallelGroup", t.ParallelGroup);
        BindNumber(cmd, t);
        AddParam(cmd, "@parentTaskId", t.ParentTaskId);
        AddParam(cmd, "@writePlan", TaskWritePlans.Serialize(t.WritePlan));
        AddParam(cmd, "@workItemKind", TaskWireMaps.WorkItemKindToString(t.WorkItemKind));
        AddParam(cmd, "@triageState", t.TriageState);
        AddParam(cmd, "@reporterUserId", t.ReporterUserId);
        AddParam(cmd, "@foundInReleaseId", t.FoundInReleaseId);
        AddParam(cmd, "@foundInArtifactId", t.FoundInArtifactId);
        AddParam(cmd, "@fixedInReleaseId", t.FixedInReleaseId);
        AddParam(cmd, "@moduleId", t.ModuleId);
        AddParam(cmd, "@milestoneId", t.MilestoneId);
        AddParam(cmd, "@resolution", t.Resolution.HasValue ? TaskWireMaps.ResolutionToString(t.Resolution.Value) : null);
        AddParam(cmd, "@convertedToTaskId", t.ConvertedToTaskId);
        AddParam(cmd, "@defectSeverity", t.DefectSeverity.HasValue ? TaskWireMaps.DefectSeverityToString(t.DefectSeverity.Value) : null);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertEventAsync(
        SqliteConnection conn, SqliteTransaction tx, TaskEvent e, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO task_events
              (event_id, task_id, workspace_id, sequence, event_type, assignment_id, agent_id,
               delivery_id, execution_id, session_id, origin, priority, decision_code,
               next_eligible_at_utc, trace_id, correlation_id, causation_id, created_at_utc, actor_id, detail_json)
            VALUES
              (@eventId, @taskId, @workspaceId,
               COALESCE(@sequence, (SELECT COALESCE(MAX(sequence), 0) + 1 FROM task_events WHERE task_id = @taskId)),
               @eventType, @assignmentId, @agentId,
               @deliveryId, @executionId, @sessionId, @origin, @priority, @decisionCode,
               @nextEligibleAtUtc, @traceId, @correlationId, @causationId, @createdAtUtc, @actorId, @detailJson)
            """;
        AddParam(cmd, "@eventId", e.EventId);
        AddParam(cmd, "@taskId", e.TaskId);
        AddParam(cmd, "@workspaceId", e.WorkspaceId);
        // Allocate after dependent edits have appended their own events, without a separate round trip.
        AddParam(cmd, "@sequence", e.Sequence > 0 ? e.Sequence : null);
        AddParam(cmd, "@eventType", (int)e.EventType);
        AddParam(cmd, "@assignmentId", e.AssignmentId);
        AddParam(cmd, "@agentId", e.AgentId);
        AddParam(cmd, "@actorId", e.ActorId);
        AddParam(cmd, "@detailJson", TaskEventEntity.WriteChanges(e.Changes));
        AddParam(cmd, "@deliveryId", e.DeliveryId);
        AddParam(cmd, "@executionId", e.ExecutionId);
        AddParam(cmd, "@sessionId", e.SessionId);
        AddParam(cmd, "@origin", e.Origin.HasValue ? (int)e.Origin.Value : null);
        AddParam(cmd, "@priority", e.Priority.HasValue ? (int)e.Priority.Value : null);
        AddParam(cmd, "@decisionCode", e.DecisionCode);
        AddParam(cmd, "@nextEligibleAtUtc", e.NextEligibleAtUtc?.ToString("O"));
        AddParam(cmd, "@traceId", e.TraceId);
        AddParam(cmd, "@correlationId", e.CorrelationId);
        AddParam(cmd, "@causationId", e.CausationId);
        AddParam(cmd, "@createdAtUtc", e.CreatedAtUtc.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int?> ReadVersionAsync(
        SqliteConnection conn, SqliteTransaction? tx, string taskId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT version FROM workspace_tasks WHERE task_id = @taskId";
        AddParam(cmd, "@taskId", taskId);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : Convert.ToInt32(result);
    }

    private static async Task<bool> HasHistoryAsync(
        SqliteConnection conn, SqliteTransaction tx, string workspaceId, string taskId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM task_events WHERE task_id = @taskId AND event_type != @taskCreated
            UNION ALL SELECT 1 FROM task_assignment_attempts WHERE task_id = @taskId
            UNION ALL SELECT 1 FROM task_comments WHERE task_id = @taskId LIMIT 1
            """;
        AddParam(cmd, "@taskId", taskId);
        AddParam(cmd, "@taskCreated", TaskCreated);
        if (await cmd.ExecuteScalarAsync(ct) is not null and not DBNull) return true;
        // These modules have independent bootstraps. Even a binding without a task event protects history.
        foreach (var table in new[] { "pipeline_runs", "task_execution_bindings", "task_goal_bindings",
                     "agent_execution_reservations", "task_acceptance_evidence" })
        {
            cmd.CommandText = $"SELECT 1 FROM sqlite_master WHERE type='table' AND name='{table}'";
            if (await cmd.ExecuteScalarAsync(ct) is null or DBNull) continue;
            cmd.CommandText = $"SELECT 1 FROM {table} WHERE task_id=@taskId LIMIT 1";
            if (await cmd.ExecuteScalarAsync(ct) is not null and not DBNull) return true;
        }
        return false;
    }

    internal static async Task<WorkspaceTask?> ReadTaskAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string? workspaceId,
        string taskId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {TaskColumns} FROM workspace_tasks WHERE task_id = @taskId";
        if (workspaceId is not null)
        {
            cmd.CommandText += " AND workspace_id = @workspaceId";
        }

        AddParam(cmd, "@taskId", taskId);
        if (workspaceId is not null)
        {
            AddParam(cmd, "@workspaceId", workspaceId);
        }

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapTask(reader) : null;
    }

    private static async Task<int> ExecuteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sql,
        CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var p in parameters)
        {
            AddParam(cmd, p.Name, p.Value);
        }

        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static (string Sql, List<(string Name, object? Value)> Parameters) BuildUpdateSql(
        UpdateTaskRequest request)
    {
        var sets = new List<string>();
        var parameters = new List<(string Name, object? Value)>();

        if (request.Title is not null)
        {
            sets.Add("title = @title");
            parameters.Add(("@title", request.Title));
        }

        if (request.Description is not null)
        {
            sets.Add("description = @description");
            parameters.Add(("@description", request.Description));
        }

        if (request.ParallelGroup != null)
        {
            sets.Add("parallel_group = @parallelGroup");
            parameters.Add(("@parallelGroup", ParallelGroup(request.ParallelGroup)));
        }
        if (request.WritePlan is not null)
        {
            sets.Add("write_plan_json = @writePlan");
            parameters.Add(("@writePlan", TaskWritePlans.Serialize(request.WritePlan)));
        }
        if (request.AcceptanceCriteria is not null)
        {
            sets.Add("acceptance_criteria = @acceptanceCriteria");
            parameters.Add(("@acceptanceCriteria", request.AcceptanceCriteria));
        }

        if (request.Priority.HasValue)
        {
            sets.Add("priority = @priority");
            parameters.Add(("@priority", (int)request.Priority.Value));
        }

        if (request.ExecutionWindow.HasValue)
        {
            sets.Add("execution_window = @executionWindow");
            parameters.Add(("@executionWindow", (int)request.ExecutionWindow.Value));
        }

        if (request.PreferredAgentId is not null)
        {
            sets.Add("preferred_agent_id = @preferredAgentId");
            parameters.Add(("@preferredAgentId", request.PreferredAgentId));
        }

        if (request.TaskType is not null)
        {
            sets.Add("task_type = @taskType");
            parameters.Add(("@taskType", TaskRoutingMetadata.NormalizeTaskType(request.TaskType)));
        }

        if (request.WorkItemKind.HasValue)
        {
            sets.Add("work_item_kind = @workItemKind");
            parameters.Add(("@workItemKind", TaskWireMaps.WorkItemKindToString(request.WorkItemKind.Value)));
        }

        if (request.ClearModule)
        {
            sets.Add("module_id = NULL");
        }
        else if (!string.IsNullOrWhiteSpace(request.ModuleId))
        {
            sets.Add("module_id = @moduleId");
            parameters.Add(("@moduleId", request.ModuleId.Trim()));
        }

        if (request.ClearMilestone)
        {
            sets.Add("milestone_id = NULL");
        }
        else if (!string.IsNullOrWhiteSpace(request.MilestoneId))
        {
            sets.Add("milestone_id = @milestoneId");
            parameters.Add(("@milestoneId", request.MilestoneId.Trim()));
        }

        if (request.Resolution.HasValue)
        {
            sets.Add("resolution = @resolution");
            parameters.Add(("@resolution", TaskWireMaps.ResolutionToString(request.Resolution.Value)));
        }

        if (!string.IsNullOrWhiteSpace(request.ConvertedToTaskId))
        {
            sets.Add("converted_to_task_id = @convertedToTaskId");
            parameters.Add(("@convertedToTaskId", request.ConvertedToTaskId.Trim()));
        }

        if (request.ClearDefectSeverity)
        {
            sets.Add("defect_severity = NULL");
        }
        else if (request.DefectSeverity.HasValue)
        {
            sets.Add("defect_severity = @defectSeverity");
            parameters.Add(("@defectSeverity", TaskWireMaps.DefectSeverityToString(request.DefectSeverity.Value)));
        }

        if (request.RequiredCapabilityIds is not null)
        {
            sets.Add("required_capabilities_json = @requiredCapabilitiesJson");
            parameters.Add(("@requiredCapabilitiesJson", JsonSerializer.Serialize(
                TaskRoutingMetadata.NormalizeCapabilityIds(request.RequiredCapabilityIds))));
        }

        if (request.RequiredProviderId is not null)
        {
            sets.Add("required_provider_id = @requiredProviderId");
            parameters.Add(("@requiredProviderId", TaskRoutingMetadata.NormalizeOptionalIdentifier(request.RequiredProviderId, 64, "requiredProviderId")));
        }

        if (request.RequiredModelId is not null)
        {
            sets.Add("required_model_id = @requiredModelId");
            parameters.Add(("@requiredModelId", TaskRoutingMetadata.NormalizeOptionalIdentifier(request.RequiredModelId, 128, "requiredModelId")));
        }

        if (request.AllowAgentFallback.HasValue)
        {
            sets.Add("allow_agent_fallback = @allowAgentFallback");
            parameters.Add(("@allowAgentFallback", request.AllowAgentFallback.Value ? 1 : 0));
        }

        if (request.DispatchPolicyTemplateId is { } policy)
        {
            sets.Add("dispatch_policy_template_id = @policy");
            parameters.Add(("@policy", policy));
        }
        if (request.VerificationRulePackIds is { } packs)
        {
            sets.Add("verification_rule_pack_ids = @packs");
            parameters.Add(("@packs", JsonSerializer.Serialize(packs)));
        }
        if (request.AutoDispatchEnabled.HasValue)
        {
            sets.Add("auto_dispatch_enabled = @autoDispatchEnabled");
            parameters.Add(("@autoDispatchEnabled", request.AutoDispatchEnabled.Value ? 1 : 0));
        }

        if (request.NotBeforeUtc.HasValue)
        {
            sets.Add("not_before_utc = @notBeforeUtc");
            parameters.Add(("@notBeforeUtc", request.NotBeforeUtc.Value.ToString("O")));
        }

        if (request.DueAtUtc.HasValue)
        {
            sets.Add("due_at_utc = @dueAtUtc");
            parameters.Add(("@dueAtUtc", request.DueAtUtc.Value.ToString("O")));
        }

        if (request.SortOrder.HasValue)
        {
            sets.Add("sort_order = @sortOrder");
            parameters.Add(("@sortOrder", request.SortOrder.Value));
        }

        if (request.UpdatedBy is not null)
        {
            sets.Add("updated_by = @updatedBy");
            parameters.Add(("@updatedBy", request.UpdatedBy));
        }

        // 恒定更新：版本 +1 与 updated_at_utc（CAS 语义）。
        sets.Add("version = version + 1");
        sets.Add("updated_at_utc = @now");

        // 刻意不含 parent_task_id：本路径由 UpdateTaskRequest 驱动，而该请求 DTO 不携带父子关系；
        // 父子关系仅管理者可写（D5），走专用原语 SetParentTaskIdAsync（带 TaskHierarchyRules 校验，Stage 2 接入）。
        var sql = $"""
            UPDATE workspace_tasks
            SET {string.Join(", ", sets)}
            WHERE task_id = @taskId AND version = @expectedVersion
            """;
        return (sql, parameters);
    }

    private static string? BuildStatusInClause(IReadOnlyList<WorkspaceTaskStatus>? statuses, SqliteCommand cmd)
    {
        if (statuses is null || statuses.Count == 0)
        {
            return null;
        }

        var names = new string[statuses.Count];
        for (var i = 0; i < statuses.Count; i++)
        {
            var name = $"@statusIn{i}";
            names[i] = name;
            AddParam(cmd, name, (int)statuses[i]);
        }

        return string.Join(", ", names);
    }

    private static string StatusInOrTrue(string? statusInSql)
        => statusInSql is null ? "1 = 1" : $"status IN ({statusInSql})";

    /// <summary>模块归属校验：指定了 moduleId 时它必须存在于同一工作区（不存在 → task.module_not_found 404）。</summary>
    internal static async Task EnsureModuleExistsAsync(
        PlatformDbContext db,
        string workspaceId,
        string? moduleId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(moduleId))
        {
            return;
        }

        var exists = await db.TaskModules.AsNoTracking()
            .AnyAsync(m => m.WorkspaceId == workspaceId && m.ModuleId == moduleId, ct);
        if (!exists)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskModuleNotFound,
                $"Module '{moduleId}' not found in workspace '{workspaceId}'.",
                taskId: null,
                expectedVersion: null,
                actualVersion: null);
        }
    }

    /// <summary>排期 / 里程碑归属校验：指定了 milestoneId 时它必须存在于同一工作区（不存在 → task.milestone_not_found 404）。</summary>
    internal static async Task EnsureMilestoneExistsAsync(
        PlatformDbContext db,
        string workspaceId,
        string? milestoneId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(milestoneId))
        {
            return;
        }

        var exists = await db.TaskMilestones.AsNoTracking()
            .AnyAsync(m => m.WorkspaceId == workspaceId && m.MilestoneId == milestoneId, ct);
        if (!exists)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskMilestoneNotFound,
                $"Milestone '{milestoneId}' not found in workspace '{workspaceId}'.",
                taskId: null,
                expectedVersion: null,
                actualVersion: null);
        }
    }

    internal async Task<IReadOnlyList<WorkspaceTask>> ReadFamiliesAsync(string workspace, string[] ids, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync(ct);
        await using var tx = conn.BeginTransaction(deferred: true);
        var page = await ReadPageAsync(tx, workspace, ids, ct, includeChildren: true);
        return page.Values.OrderByDescending(t => t.TaskNumber).ThenBy(t => t.SubtaskNumber)
            .ThenBy(t => t.TaskId, StringComparer.Ordinal).ToArray();
    }

    internal async Task<Dictionary<string, WorkspaceTask>> ReadByIdsAsync(
        string workspace, string[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync(ct);
        await using var tx = conn.BeginTransaction(deferred: true);
        return await ReadPageAsync(tx, workspace, ids, ct);
    }

    // Hydrate only the page selected by the catalog, inside its existing SQLite read snapshot.
    internal static async Task<Dictionary<string, WorkspaceTask>> ReadPageAsync(
        SqliteTransaction transaction, string workspace, string[] ids, CancellationToken ct, bool includeChildren = false)
    {
        if (ids.Length == 0) return [];
        await using var cmd = transaction.Connection!.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            SELECT {TaskColumns} FROM workspace_tasks
            WHERE workspace_id = @workspace AND (task_id IN (SELECT value FROM json_each(@ids))
                {(includeChildren ? "OR parent_task_id IN (SELECT value FROM json_each(@ids))" : "")})
            """;
        AddParam(cmd, "@workspace", workspace);
        AddParam(cmd, "@ids", JsonSerializer.Serialize(ids));
        Dictionary<string, WorkspaceTask> page = [];
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var task = MapTask(reader);
            page.Add(task.TaskId, task);
        }
        return page;
    }

    private static WorkspaceTask MapTask(SqliteDataReader reader)
    {
        return new WorkspaceTask
        {
            TaskId = reader.GetString(0),
            WorkspaceId = reader.GetString(1),
            Title = reader.GetString(2),
            Description = ReadStringNullable(reader, 3),
            AcceptanceCriteria = ReadStringNullable(reader, 4),
            Status = (WorkspaceTaskStatus)reader.GetInt32(5),
            Priority = (TaskPriority)reader.GetInt32(6),
            ExecutionWindow = (TaskExecutionWindow)reader.GetInt32(7),
            PreferredAgentId = ReadStringNullable(reader, 8),
            TaskType = reader.GetString(9),
            RequiredCapabilityIds = DeserializeCapabilities(reader.GetString(10)),
            RequiredProviderId = ReadStringNullable(reader, 11),
            RequiredModelId = ReadStringNullable(reader, 12),
            AllowAgentFallback = reader.GetInt32(13) != 0,
            AutoDispatchEnabled = reader.GetInt32(14) != 0,
            ActiveAssignmentId = ReadStringNullable(reader, 15),
            NotBeforeUtc = ReadUtcNullable(reader, 16),
            DueAtUtc = ReadUtcNullable(reader, 17),
            NextEligibleAtUtc = ReadUtcNullable(reader, 18),
            SortOrder = reader.GetInt64(19),
            ProgressPercent = ReadIntNullable(reader, 20),
            ProgressSummary = ReadStringNullable(reader, 21),
            BlockerKind = ReadStringNullable(reader, 22),
            BlockerReason = ReadStringNullable(reader, 23),
            FailureCode = ReadStringNullable(reader, 24),
            FailureReason = ReadStringNullable(reader, 25),
            Version = reader.GetInt32(26),
            CreatedBy = ReadStringNullable(reader, 27),
            UpdatedBy = ReadStringNullable(reader, 28),
            CreatedAtUtc = ReadUtc(reader, 29),
            UpdatedAtUtc = ReadUtc(reader, 30),
            CompletedAtUtc = ReadUtcNullable(reader, 31),
            FailedAtUtc = ReadUtcNullable(reader, 32),
            ArchivedAtUtc = ReadUtcNullable(reader, 33),
            Origin = ReadOriginNullable(reader, 34),
            // Stage 1（D1）：parent_task_id 是 TaskColumns 末尾第 36 列（序号 35），只能读 35。
            ParentTaskId = ReadStringNullable(reader, 35),
            ParallelGroup = ReadStringNullable(reader, 48),
            TaskNumber = reader.GetInt64(49),
            SubtaskNumber = reader.IsDBNull(50) ? null : reader.GetInt64(50),
            DisplayKey = reader.GetString(51),
            DispatchPolicyTemplateId = ReadStringNullable(reader, 46),
            VerificationRulePackIds = JsonSerializer.Deserialize<string[]>(ReadStringNullable(reader, 47) ?? "[]"),
            DeliveryRevision = reader.GetInt64(36),
            CurrentGateRunId = ReadStringNullable(reader, 37),
            CompletionReceiptId = ReadStringNullable(reader, 38),
            WritePlan = TaskWritePlans.Read(ReadStringNullable(reader, 39)),
            WorkItemKind = TaskWireMaps.WorkItemKindFromString(ReadStringNullable(reader, 40)),
            TriageState = reader.GetString(52),
            ReporterUserId = ReadStringNullable(reader, 53),
            FoundInReleaseId = ReadStringNullable(reader, 54),
            FoundInArtifactId = ReadStringNullable(reader, 55),
            FixedInReleaseId = ReadStringNullable(reader, 56),
            ModuleId = ReadStringNullable(reader, 41),
            MilestoneId = ReadStringNullable(reader, 42),
            Resolution = TaskWireMaps.ResolutionFromString(ReadStringNullable(reader, 43)),
            ConvertedToTaskId = ReadStringNullable(reader, 44),
            DefectSeverity = TaskWireMaps.DefectSeverityFromString(ReadStringNullable(reader, 45)),
        };
    }

    private static IReadOnlyList<string> DeserializeCapabilities(string json)
    {
        try
        {
            return TaskRoutingMetadata.NormalizeCapabilityIds(JsonSerializer.Deserialize<string[]>(json));
        }
        catch (JsonException)
        {
            return [];
        }
    }


    private static TaskOrigin? ReadOriginNullable(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : (TaskOrigin)reader.GetInt32(ordinal);

    private static string? ReadStringNullable(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static int? ReadIntNullable(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static DateTimeOffset ReadUtc(SqliteDataReader reader, int ordinal)
        => DateTimeOffset.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static DateTimeOffset? ReadUtcNullable(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal)
            ? null
            : DateTimeOffset.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static void AddParam(SqliteCommand cmd, string name, object? value)
        => cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
}

/// <summary>Shared allowlist for the SQL edit path and tracked status transitions.</summary>
internal sealed record TaskEventSnapshot(
    string Title, TaskPriority Priority, WorkspaceTaskStatus Status, string? PreferredAgentId,
    DateTimeOffset? DueAtUtc, string? Description, string? AcceptanceCriteria, bool AutoDispatchEnabled,
    string? ModuleId, string? MilestoneId, string? ParentTaskId, DateTimeOffset? NotBeforeUtc,
    TaskExecutionWindow ExecutionWindow)
{
    internal static TaskEventSnapshot From(WorkspaceTask t) => new(
        t.Title, t.Priority, t.Status, t.PreferredAgentId, t.DueAtUtc, t.Description, t.AcceptanceCriteria,
        t.AutoDispatchEnabled, t.ModuleId, t.MilestoneId, t.ParentTaskId, t.NotBeforeUtc, t.ExecutionWindow);

    internal static TaskEventSnapshot From(WorkspaceTaskEntity t) => new(
        t.Title, t.Priority, t.Status, t.PreferredAgentId, t.DueAtUtc, t.Description, t.AcceptanceCriteria,
        t.AutoDispatchEnabled, t.ModuleId, t.MilestoneId, t.ParentTaskId, t.NotBeforeUtc, t.ExecutionWindow);

    // Status commands use tracked entities instead of UpdateTaskAsync. Capture before SaveChanges accepts them.
    internal static void Capture(TaskEventEntity evt, string? actor, EntityEntry<WorkspaceTaskEntity> entry,
        WorkspaceTaskStatus status, IReadOnlyList<TaskEventEntity> events)
    {
        evt.ActorId ??= actor;
        if (evt.DetailJson != null || entry.State != EntityState.Modified) return;

        var previous = From((WorkspaceTaskEntity)entry.OriginalValues.ToObject());
        // Automatic dispatch may reserve and assign the same task within a single commit.
        if (evt.EventType == TaskEventType.TaskAssigned && events.Any(e =>
            e.TaskId == evt.TaskId && e.EventType == TaskEventType.TaskReserved))
            previous = previous with { Status = WorkspaceTaskStatus.Reserved };
        var current = From(entry.Entity) with { Status = status };
        evt.DetailJson = TaskEventEntity.WriteChanges(previous.ChangesTo(current));
    }

    internal IReadOnlyList<TaskFieldChange>? ChangesTo(TaskEventSnapshot next)
    {
        var changes = new List<TaskFieldChange>();
        void Add(string field, object? before, object? after)
        {
            if (!Equals(before, after)) changes.Add(new(field, before, after));
        }

        // Compare the original text before summarizing so same-length rewrites still produce an event.
        void TextLength(string field, string? before, string? after)
        {
            if (before != after) changes.Add(new(field, before?.Length, after?.Length));
        }

        Add("title", Title, next.Title);
        Add("priority", TaskWireMaps.PriorityToString(Priority), TaskWireMaps.PriorityToString(next.Priority));
        Add("status", TaskWireMaps.StatusToString(Status), TaskWireMaps.StatusToString(next.Status));
        Add("preferredAgentId", PreferredAgentId, next.PreferredAgentId);
        Add("dueAtUtc", DueAtUtc, next.DueAtUtc);
        TextLength("description", Description, next.Description);
        TextLength("acceptanceCriteria", AcceptanceCriteria, next.AcceptanceCriteria);
        Add("autoDispatchEnabled", AutoDispatchEnabled, next.AutoDispatchEnabled);
        Add("moduleId", ModuleId, next.ModuleId);
        Add("milestoneId", MilestoneId, next.MilestoneId);
        Add("parentTaskId", ParentTaskId, next.ParentTaskId);
        Add("notBeforeUtc", NotBeforeUtc, next.NotBeforeUtc);
        Add("executionWindow", TaskWireMaps.ExecutionWindowToString(ExecutionWindow),
            TaskWireMaps.ExecutionWindowToString(next.ExecutionWindow));
        return changes.Count == 0 ? null : changes;
    }
}
