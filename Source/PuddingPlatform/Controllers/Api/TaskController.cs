using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// TB-03: WorkspaceTask Control Plane API — 任务查询/CRUD + Command API。
/// 关联 ADR-072 ST-03.1/ST-03.2。ARCH-HARDEN-004：所有端点返回专用 DTO，不直接暴露 EF Entity。
/// </summary>
[ApiController]
[WorkspaceEvidenceAccess()]
[Route("api/workspaces/{workspaceId}/tasks")]
[Authorize]
public partial class TaskController : ControllerBase
{
    private readonly SqliteWorkspaceTaskStore _store;
    private readonly TaskCommandService _commands;
    private readonly IDbContextFactory<PlatformDbContext> _dbFactory;

    private readonly TaskExecutionViewReader _views;
    private readonly TaskWatchFeed _watch;
    private readonly SqliteTaskPipelineService? _pipelines;
    private readonly TaskInboxReader _inbox;
    private readonly TaskResourceReader _resources;
    private readonly TaskPostAuthors _postAuthors;
    private readonly WorkspaceAgentFileService? _ownerFiles;
    private readonly ITaskConversionService? _conversions;

    public TaskController(
        SqliteWorkspaceTaskStore store,
        TaskCommandService commands,
        IDbContextFactory<PlatformDbContext> dbFactory,
        SqliteTaskPipelineService? pipelines = null,
        IOptions<TaskAutoDispatchOptions>? dispatch = null,
        ILogger<TaskController>? logger = null,
        IWorkspaceAgentCatalog? agents = null,
        ITaskConversionService? conversions = null,
        PuddingMcpHub.ExternalAgentBindingStore? externalClients = null,
        IOptionsMonitor<TaskGateOptions>? gates = null,
        TaskWatchFeed? watch = null)
    {
        _store = store;
        _commands = commands;
        _dbFactory = dbFactory;
        _watch = watch ?? new(dbFactory);
        var options = dispatch?.Value ?? new TaskAutoDispatchOptions();
        _views = new(dbFactory, pipelines, options.TrackerStallThreshold, logger);
        _pipelines = pipelines;
        _inbox = new(dbFactory, options, pipelines, gates?.CurrentValue);
        _resources = new(dbFactory, _views, agents);
        _postAuthors = new(dbFactory, externalClients);
        _ownerFiles = agents as WorkspaceAgentFileService;
        _conversions = conversions;
    }

    [HttpGet("inbox")]
    public async Task<ActionResult<TaskInboxSnapshot>> Inbox(string workspaceId, CancellationToken ct = default)
    {
        if (ResolveAuthorId() is not { Length: > 0 } actor) return Forbid();
        return Ok(await _inbox.ReadAsync(workspaceId, actor, User.IsInRole("admin"), ct));
    }

    [HttpPost("{taskId}/confirm/{runId}/{nodeId}")]
    public async Task<IActionResult> ConfirmRequest(string workspaceId, string taskId, string runId, string nodeId,
        [FromBody] TaskInboxChoice choice, CancellationToken ct)
    {
        if (ResolveAuthorId() is not { Length: > 0 } actor) return Forbid();
        if (_pipelines == null || choice.TaskId != taskId) return Conflict();
        try
        {
            await _pipelines.ConfirmAsync(_inbox, workspaceId, runId, nodeId, actor, choice, ct);
            return NoContent();
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException) { return Conflict(); }
    }

    [HttpGet("catalog")]
    public async Task<ActionResult<TaskCatalogPageDto>> Catalog(string workspaceId,
        [FromQuery] string scope = "active", [FromQuery] string? q = null,
        [FromQuery] string? executorId = null, [FromQuery] string? outcome = null,
        [FromQuery] string? priority = null, [FromQuery] int limit = 50,
        [FromQuery] string? cursor = null, CancellationToken ct = default,
        [FromQuery] bool onlyBlocked = false, [FromQuery] bool onlyAutoDispatch = false,
        [FromQuery] string? preferredAgentId = null, [FromQuery] string? boardBucket = null,
        [FromQuery] string? status = null, [FromQuery] bool onlyPendingForMe = false,
        [FromQuery] string? branch = null, [FromQuery] string? workflow = null,
        [FromQuery] DateTimeOffset? updatedFromUtc = null, [FromQuery] DateTimeOffset? updatedBeforeUtc = null,
        [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null,
        [FromQuery] string? defectSeverity = null)
    {
        if (scope is not ("active" or "ended" or "all") || limit is < 1 or > 500 ||
            outcome is not (null or "验收通过" or "历史未核验" or "讨论已结束" or "已关闭" or "已取消") || q?.Length > 300)
            return BadRequest(new { message = "请检查搜索范围、关键词、结果或每页条数。" });
        boardBucket = boardBucket?.ToLowerInvariant();
        if (boardBucket is not (null or "waiting" or "attention" or "running" or "ready") ||
            updatedFromUtc >= updatedBeforeUtc || branch?.Length > 300 || workflow?.Length > 300)
            return BadRequest(new { message = "请检查看板列、更新时间范围、分支或工作流。" });
        var actor = onlyPendingForMe ? ResolveAuthorId() : null;
        if (onlyPendingForMe && string.IsNullOrWhiteSpace(actor)) return Forbid();
        try
        {
            var order = TaskListOrder.Parse(sortBy, sortDir);
            var after = order.ReadCursor(cursor);
            var severity = TaskWireMaps.DefectSeverityFromString(defectSeverity);
            var filters = new TaskCatalogFilters(
                Query: q, ExecutorId: executorId, Outcome: outcome, Priority: ParsePriority(priority),
                OnlyBlocked: onlyBlocked, OnlyAutoDispatch: onlyAutoDispatch, PreferredAgentId: preferredAgentId,
                BoardBucket: boardBucket, Status: ParseStatus(status),
                InboxActor: actor, InboxAdmin: actor != null && User.IsInRole("admin"),
                Branch: branch?.Trim(), Workflow: workflow?.Trim(),
                UpdatedFromUtc: updatedFromUtc, UpdatedBeforeUtc: updatedBeforeUtc,
                DefectSeverity: severity.HasValue ? TaskWireMaps.DefectSeverityToString(severity.Value) : null, Order: order);
            var snapshot = await new TaskCatalogReader(_dbFactory, _views, _inbox)
                .ReadAsync(workspaceId, scope, filters, limit, after, ct);
            var items = snapshot.Items.Select(row => ToDto(row.Task) with
            {
                ExecutionView = row.View, CloseDecision = row.CloseDecision, EndOutcome = row.Outcome,
                HistoricalUnverified = row.Task.HistoricalUnverified && !row.StageArchivePassed
            }).ToList();
            await AddChildCountsAsync(items, ct);
            await ProtectExecutionPathsAsync(items, ct);
            return Ok(new TaskCatalogPageDto(items, snapshot.NextCursor, snapshot.Counts, snapshot.IsComplete));
        }
        catch (TaskStoreException ex) when (ex.ErrorCode == TaskErrorCode.TaskInvalidCursor)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    /// <summary>GET /api/workspaces/{workspaceId}/tasks — keyset 分页 + 筛选（含 boardColumn 五列过滤）。</summary>
    [HttpGet]
    public async Task<ActionResult<TaskPageDto>> List(
        string workspaceId,
        [FromQuery] string? status,
        [FromQuery] string? boardColumn,
        [FromQuery] string? agentId,
        [FromQuery] string? priority,
        [FromQuery] int limit = 100,
        [FromQuery] string? cursor = null,
        CancellationToken ct = default,
        [FromQuery] string? q = null,
        [FromQuery] string? sortBy = null, [FromQuery] string? sortDir = null,
        [FromQuery] string? defectSeverity = null)
    {
        if (limit < 1 || limit > 500 || q?.Length > 300)
            return BadRequest(new { message = "请检查关键词或每页条数。" });

        try
        {
            var order = TaskListOrder.Parse(sortBy, sortDir);
            var statusFilter = ParseStatus(status);
            var priorityFilter = ParsePriority(priority);
            var agentFilter = string.IsNullOrWhiteSpace(agentId) ? null : agentId;
            var boardStatuses = string.IsNullOrWhiteSpace(boardColumn)
                ? null
                : TaskWireMaps.BoardColumnToStatuses(TaskWireMaps.BoardColumnFromString(boardColumn));

            // 多取一条用于判断是否还有下一页（keyset）。
            var query = new TaskQuery
            {
                WorkspaceId = workspaceId,
                Status = statusFilter,
                AgentId = agentFilter,
                Priority = priorityFilter,
                Query = q,
                DefectSeverity = TaskWireMaps.DefectSeverityFromString(defectSeverity),
                Cursor = cursor,
                Limit = limit + 1,
            };
            var results = await _store.QueryTasksCoreAsync(query, boardStatuses, ct, order);

            var items = await ToDtosAsync(results.Take(limit).ToList(), ct);
            var nextCursor = results.Count > limit ? order.Next(results[limit - 1]) : null;
            var totalCount = await _store.CountTasksAsync(query, boardStatuses, ct);

            return Ok(new TaskPageDto { Items = items, NextCursor = nextCursor, TotalCount = totalCount });
        }
        catch (TaskStoreException ex) when (ex.ErrorCode == TaskErrorCode.TaskInvalidCursor)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    /// <summary>POST /api/workspaces/{workspaceId}/tasks — 创建 → Backlog。</summary>
    [HttpPost]
    public async Task<ActionResult<TaskDto>> Create(
        string workspaceId,
        [FromBody] CreateTaskDto dto,
        CancellationToken ct = default)
    {
        try
        {
            var priority = TaskWireMaps.PriorityFromString(dto.Priority ?? "p3");
            var executionWindow = TaskWireMaps.ExecutionWindowFromString(dto.ExecutionWindow ?? "inherit");
            var actorId = ResolveAuthorId();

            var created = await _store.CreateWithParentAsync(new CreateTaskRequest
            {
                WorkspaceId = workspaceId,
                Title = dto.Title,
                Description = dto.Description,
                AcceptanceCriteria = dto.AcceptanceCriteria,
                WritePlan = dto.WriteIntent(),
                ParallelGroup = dto.ParallelGroup,
                Dependencies = TaskDependencyEdit.From(dto.DependsOnTaskIds, dto.ReplaceDependencies, dto.AllowEarlyResearch),
                Priority = priority,
                ExecutionWindow = executionWindow,
                PreferredAgentId = dto.PreferredAgentId,
                TaskType = dto.TaskType ?? "general",
                WorkItemKind = TaskWireMaps.WorkItemKindFromString(dto.WorkItemKind),
                ModuleId = dto.ModuleId,
                MilestoneId = dto.MilestoneId,
                DefectSeverity = dto.DefectSeverity is null ? null : TaskWireMaps.DefectSeverityFromString(dto.DefectSeverity),
                RequiredCapabilityIds = dto.RequiredCapabilityIds ?? [],
                RequiredProviderId = dto.RequiredProviderId,
                RequiredModelId = dto.RequiredModelId,
                AllowAgentFallback = dto.AllowAgentFallback,
                AutoDispatchEnabled = dto.AutoDispatchEnabled,
                DispatchPolicyTemplateId = dto.DispatchPolicyTemplateId,
                VerificationRulePackIds = dto.VerificationRulePackIds,
                NotBeforeUtc = dto.NotBeforeUtc,
                DueAtUtc = dto.DueAtUtc,
                SortOrder = dto.SortOrder ?? 0,
                Origin = TaskOrigin.Manual,
                CreatedBy = actorId,
                UpdatedBy = actorId,
            }, dto.ParentTaskId, ct);

            return CreatedAtAction(nameof(Get), new { workspaceId, taskId = created.TaskId }, await ToDtoAsync(created, ct));
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    /// <summary>GET /api/workspaces/{workspaceId}/tasks/{taskId} — 详情。</summary>
    [HttpGet("{taskId}")]
    public async Task<ActionResult<TaskDto>> Get(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        try
        {
            var task = await _store.GetTaskAsync(workspaceId, taskId, ct);
            if (task is null)
            {
                throw new TaskStoreException(
                    TaskErrorCode.TaskNotFound,
                    $"Task '{taskId}' not found.",
                    taskId);
            }

            var detail = await ToDtoAsync(task, ct);
            if (_ownerFiles == null) return Ok(detail);
            // Launch receipts are client-local. Resolve the actual assignee, never a
            // preferred agent or a workflow node that happens to be running now.
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var owner = await db.TaskAssignmentAttempts.AsNoTracking()
                .Where(a => a.WorkspaceId == workspaceId && a.TaskId == taskId &&
                    (task.ActiveAssignmentId != null
                        ? a.AttemptId == task.ActiveAssignmentId && a.ReleasedAtUtc == null
                        : a.ReleasedAtUtc != null))
                .OrderByDescending(a => a.AttemptNumber).Select(a => a.AgentId).FirstOrDefaultAsync(ct);
            return Ok(owner == null ? detail : detail with
            {
                OwnerProfile = await _ownerFiles.ReadTaskOwnerAsync(workspaceId, taskId, owner, ct)
            });
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    /// <summary>PATCH /api/workspaces/{workspaceId}/tasks/{taskId} — 更新（CAS）；可选 status 字段为显式状态迁移（B1）。</summary>
    [HttpPatch("{taskId}")]
    public async Task<ActionResult<TaskDto>> Patch(
        string workspaceId,
        string taskId,
        [FromBody] PatchTaskDto dto,
        CancellationToken ct = default)
    {
        try
        {
            if (dto.ClearModule && !string.IsNullOrWhiteSpace(dto.ModuleId))
            {
                return BadRequest(new { code = "task_module_param_conflict", message = "clearModule 与 moduleId 互斥。" });
            }

            if (dto.ClearMilestone && !string.IsNullOrWhiteSpace(dto.MilestoneId))
            {
                return BadRequest(new { code = "task_milestone_param_conflict", message = "clearMilestone 与 milestoneId 互斥。" });
            }

            if (dto.ClearDefectSeverity && !string.IsNullOrWhiteSpace(dto.DefectSeverity))
            {
                return BadRequest(new { code = "task_defect_severity_param_conflict", message = "clearDefectSeverity 与 defectSeverity 互斥。" });
            }

            var priority = string.IsNullOrWhiteSpace(dto.Priority)
                ? null
                : (TaskPriority?)TaskWireMaps.PriorityFromString(dto.Priority);
            var executionWindow = string.IsNullOrWhiteSpace(dto.ExecutionWindow)
                ? null
                : (TaskExecutionWindow?)TaskWireMaps.ExecutionWindowFromString(dto.ExecutionWindow);
            var targetStatus = string.IsNullOrWhiteSpace(dto.Status)
                ? null
                : (WorkspaceTaskStatus?)TaskWireMaps.StatusFromString(dto.Status);

            var updated = await _commands.PatchAsync(
                workspaceId,
                taskId,
                dto.ExpectedVersion,
                dto.Title,
                dto.Description,
                dto.AcceptanceCriteria,
                priority,
                executionWindow,
                dto.PreferredAgentId,
                dto.NotBeforeUtc,
                dto.DueAtUtc,
                dto.SortOrder,
                targetStatus,
                ResolveAuthorId(),
                ct,
                taskType: dto.TaskType,
                requiredCapabilityIds: dto.RequiredCapabilityIds,
                requiredProviderId: dto.RequiredProviderId,
                requiredModelId: dto.RequiredModelId,
                allowAgentFallback: dto.AllowAgentFallback,
                autoDispatchEnabled: dto.AutoDispatchEnabled,
                dispatchPolicyTemplateId: dto.DispatchPolicyTemplateId,
                verificationRulePackIds: dto.VerificationRulePackIds,
                writePlan: dto.WriteIntent(),
                parallelGroup: dto.HasParallelGroup ? dto.ParallelGroup ?? "" : null,
                dependencies: TaskDependencyEdit.From(dto.DependsOnTaskIds, dto.ReplaceDependencies, dto.AllowEarlyResearch),
                workItemKind: string.IsNullOrWhiteSpace(dto.WorkItemKind) ? null : TaskWireMaps.WorkItemKindFromString(dto.WorkItemKind),
                moduleId: dto.ModuleId,
                clearModule: dto.ClearModule,
                milestoneId: dto.MilestoneId,
                clearMilestone: dto.ClearMilestone,
                defectSeverity: string.IsNullOrWhiteSpace(dto.DefectSeverity) ? null : TaskWireMaps.DefectSeverityFromString(dto.DefectSeverity),
                clearDefectSeverity: dto.ClearDefectSeverity);

            return Ok(await ToDtoAsync(updated, ct));
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    /// <summary>
    /// POST /api/workspaces/{workspaceId}/tasks/batch — 批量字段变更（优先级 / 模块 / 里程碑）。
    /// 逐单走 CAS 状态机与引用校验；单张失败记入跳过明细，不中断其余任务（HTTP 200）。
    /// </summary>
    [HttpPost("batch")]
    public async Task<ActionResult<BatchTaskUpdateResultDto>> BatchUpdate(
        string workspaceId,
        [FromBody] BatchTaskUpdateDto dto,
        CancellationToken ct = default)
    {
        if (dto.ClearModule && !string.IsNullOrWhiteSpace(dto.ModuleId))
        {
            return BadRequest(new { code = "task_module_param_conflict", message = "clearModule 与 moduleId 互斥。" });
        }

        if (dto.ClearMilestone && !string.IsNullOrWhiteSpace(dto.MilestoneId))
        {
            return BadRequest(new { code = "task_milestone_param_conflict", message = "clearMilestone 与 milestoneId 互斥。" });
        }

        var hasChange = !string.IsNullOrWhiteSpace(dto.Status) || !string.IsNullOrWhiteSpace(dto.Priority)
            || !string.IsNullOrWhiteSpace(dto.ModuleId) || dto.ClearModule
            || !string.IsNullOrWhiteSpace(dto.MilestoneId) || dto.ClearMilestone;
        if (!hasChange)
        {
            return BadRequest(new { code = "task_batch_no_changes", message = "至少需要指定一项变更字段（status / priority / moduleId / milestoneId）。" });
        }

        var taskIds = dto.TaskIds?
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? [];
        if (taskIds.Count == 0 || taskIds.Count > 200)
        {
            return BadRequest(new { code = "task_batch_invalid_task_ids", message = "taskIds 需要 1..200 个非空任务 ID。" });
        }

        TaskPriority? priority;
        WorkspaceTaskStatus? status;
        try
        {
            status = ParseStatus(dto.Status);
            priority = string.IsNullOrWhiteSpace(dto.Priority)
                ? null
                : TaskWireMaps.PriorityFromString(dto.Priority);
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }

        var versions = dto.ExpectedVersions;
        if (versions is null)
        {
            // Callers without a client snapshot still get a fixed version per task for this batch.
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            versions = await db.WorkspaceTasks.AsNoTracking()
                .Where(t => t.WorkspaceId == workspaceId && taskIds.Contains(t.TaskId))
                .Select(t => new { t.TaskId, t.Version })
                .ToDictionaryAsync(t => t.TaskId, t => t.Version, ct);
        }
        else if (versions.Count != taskIds.Count ||
                 taskIds.Any(id => !versions.TryGetValue(id, out var version) || version < 1))
        {
            return BadRequest(new { code = "task_batch_invalid_versions", message = "任务版本不完整，请刷新列表后重试。" });
        }

        var actorId = ResolveAuthorId();
        var items = new List<BatchTaskUpdateItemDto>(taskIds.Count);

        foreach (var taskId in taskIds)
        {
            try
            {
                if (!versions.TryGetValue(taskId, out var expectedVersion))
                {
                    items.Add(new BatchTaskUpdateItemDto
                    {
                        TaskId = taskId,
                        Succeeded = false,
                        Code = TaskWireMaps.ErrorCodeToString(TaskErrorCode.TaskNotFound),
                        Message = $"Task '{taskId}' not found.",
                    });
                    continue;
                }

                var updated = await _commands.PatchAsync(
                    workspaceId,
                    taskId,
                    expectedVersion,
                    title: null,
                    description: null,
                    acceptanceCriteria: null,
                    priority: priority,
                    executionWindow: null,
                    preferredAgentId: null,
                    notBeforeUtc: null,
                    dueAtUtc: null,
                    sortOrder: null,
                    status: status,
                    updatedBy: actorId,
                    ct: ct,
                    moduleId: dto.ModuleId,
                    clearModule: dto.ClearModule,
                    milestoneId: dto.MilestoneId,
                    clearMilestone: dto.ClearMilestone);

                items.Add(new BatchTaskUpdateItemDto
                {
                    TaskId = taskId,
                    Succeeded = true,
                    Version = updated.Version,
                });
            }
            catch (TaskStoreException ex)
            {
                items.Add(new BatchTaskUpdateItemDto
                {
                    TaskId = taskId,
                    Succeeded = false,
                    Code = TaskWireMaps.ErrorCodeToString(ex.ErrorCode),
                    Message = ex.Message,
                });
            }
        }

        var succeeded = items.Count(item => item.Succeeded);
        return Ok(new BatchTaskUpdateResultDto
        {
            SucceededCount = succeeded,
            SkippedCount = items.Count - succeeded,
            Items = items,
        });
    }

    /// <summary>
    /// POST /api/workspaces/{workspaceId}/tasks/{taskId}/convert — 问题单转缺陷 / 需求。
    /// 生成目标类型新单（继承标题/描述/优先级/模块/排期），源问题单置 resolution=converted 并记录 converted_to_task_id。
    /// </summary>
    [HttpPost("{taskId}/convert")]
    public async Task<ActionResult<ConvertIssueResultDto>> ConvertIssue(
        string workspaceId,
        string taskId,
        [FromBody] ConvertIssueDto dto,
        CancellationToken ct = default)
    {
        if (_conversions is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { code = "task.conversion_unavailable", message = "TaskConversionService 未注册。" });
        }

        try
        {
            var result = await _conversions.ConvertIssueAsync(new ConvertIssueRequest
            {
                WorkspaceId = workspaceId,
                TaskId = taskId,
                TargetKind = TaskWireMaps.WorkItemKindFromString(dto.TargetKind),
                Title = dto.Title,
                Description = dto.Description,
                Priority = string.IsNullOrWhiteSpace(dto.Priority) ? null : TaskWireMaps.PriorityFromString(dto.Priority),
                ActorId = ResolveAuthorId(),
                ExpectedVersion = dto.ExpectedVersion,
            }, ct);

            return Ok(new ConvertIssueResultDto
            {
                Source = await ToDtoAsync(result.Source, ct),
                Target = await ToDtoAsync(result.Target, ct),
            });
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    /// <summary>GET /api/workspaces/{workspaceId}/tasks/{taskId}/converted-from — 反向跳转：哪张问题单转化成了本单。</summary>
    [HttpGet("{taskId}/converted-from")]
    public async Task<ActionResult<ConvertedFromDto>> GetConvertedFrom(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        if (_conversions is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { code = "task.conversion_unavailable", message = "TaskConversionService 未注册。" });
        }

        return Ok(new ConvertedFromDto
        {
            SourceTaskId = await _conversions.FindConvertedFromAsync(workspaceId, taskId, ct),
        });
    }

    /// <summary>
    /// DELETE /api/workspaces/{workspaceId}/tasks/{taskId} — 智能删除：无历史 Backlog 硬删（200 deleted），
    /// 其余任务归档软删（200 archived，保留审计语义）。不再返回 422 task.cannot_hard_delete。
    /// </summary>
    [HttpDelete("{taskId}")]
    public async Task<ActionResult<TaskDeleteResultDto>> Delete(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        try
        {
            var archived = await _commands.DeleteTaskAsync(workspaceId, taskId, ResolveAuthorId(), ct);
            return Ok(new TaskDeleteResultDto
            {
                Action = archived is null ? "deleted" : "archived",
                Task = archived is null ? null : await ToDtoAsync(archived, ct),
            });
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    /// <summary>GET /api/workspaces/{workspaceId}/tasks/{taskId}/comments — 按创建时间升序。</summary>
    [HttpGet("{taskId}/comments")]
    public async Task<ActionResult<IReadOnlyList<TaskCommentDto>>> ListComments(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        try
        {
            var task = await _store.GetTaskAsync(workspaceId, taskId, ct);
            if (task is null)
            {
                throw new TaskStoreException(
                    TaskErrorCode.TaskNotFound,
                    $"Task '{taskId}' not found.",
                    taskId);
            }

            var comments = await _store.ListCommentsAsync(workspaceId, taskId, ct);
            return Ok(comments.Select(ToCommentDto).ToList());
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    /// <summary>POST /api/workspaces/{workspaceId}/tasks/{taskId}/comments — 新增评论/备注。</summary>
    [HttpPost("{taskId}/comments")]
    public async Task<ActionResult<TaskCommentDto>> AddComment(
        string workspaceId,
        string taskId,
        [FromBody] CreateTaskCommentDto dto,
        CancellationToken ct = default)
    {
        try
        {
            var task = await _store.GetTaskAsync(workspaceId, taskId, ct);
            if (task is null)
            {
                throw new TaskStoreException(
                    TaskErrorCode.TaskNotFound,
                    $"Task '{taskId}' not found.",
                    taskId);
            }

            // The authenticated browser cannot impersonate a participant. Agents post through their own identities.
            var authorKind = TaskCommentAuthorKind.User;
            var authorId = ResolveAuthorId();

            var comment = await _store.AddCommentAsync(
                workspaceId, taskId, authorKind, authorId, dto.Content, ct);

            return Ok(ToCommentDto(comment));
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    /// <summary>POST /tasks/{taskId}/assign — 指派（Ready→Reserved，建 Assignment）。</summary>
    [HttpPost("{taskId}/assign")]
    public Task<ActionResult<TaskDto>> Assign(
        string workspaceId,
        string taskId,
        [FromBody] AssignDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.Assign, dto.ExpectedVersion, dto.AgentId, null, null, ct);

    /// <summary>POST /tasks/{taskId}/run-now — 立即执行（Ready/Deferred→Reserved，建 Assignment）。</summary>
    [HttpPost("{taskId}/run-now")]
    public Task<ActionResult<TaskDto>> RunNow(
        string workspaceId,
        string taskId,
        [FromBody] RunNowDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.RunNow, dto.ExpectedVersion, dto.AgentId, dto.WindowDecision, null, ct);

    /// <summary>关闭任务，保留讨论和执行历史，不写入完成事实。</summary>
    [HttpPost("{taskId}/close")]
    public async Task<ActionResult<TaskDto>> Close(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
    {
        if (!await CanWriteTaskAsync(workspaceId, ct)) return Forbid();
        return await ApplyCommandAsync(workspaceId, taskId, TaskCommand.Close, dto.ExpectedVersion, null, null, dto.Reason, ct);
    }

    /// <summary>停止执行，确认退出后释放占用并保留任务。</summary>
    [HttpPost("{taskId}/stop-execution")]
    public async Task<ActionResult<TaskDto>> StopExecution(string workspaceId, string taskId,
        [FromBody] CommandDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ResolveAuthorId())) return Forbid();
        try
        {
            var task = await _commands.StopAsync(workspaceId, taskId, dto.ExpectedVersion, ResolveAuthorId(), ct);
            return Ok(await ToDtoAsync(task, ct));
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpPost("{taskId}/cancel")]
    public Task<ActionResult<TaskDto>> Cancel(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.Cancel, dto.ExpectedVersion, null, null, dto.Reason, ct);

    /// <summary>POST /tasks/{taskId}/reopen — 重开（Failed→Ready 或 Closed→Backlog）。</summary>
    [HttpPost("{taskId}/reopen")]
    public Task<ActionResult<TaskDto>> Reopen(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.Reopen, dto.ExpectedVersion, null, null, dto.Reason, ct);

    /// <summary>POST /tasks/{taskId}/archive — 归档（Completed/Cancelled/Closed/Failed→Archived）。</summary>
    [HttpPost("{taskId}/archive")]
    public Task<ActionResult<TaskDto>> Archive(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.Archive, dto.ExpectedVersion, null, null, dto.Reason, ct);

    /// <summary>POST /tasks/{taskId}/mark-failed — 标记失败。</summary>
    [HttpPost("{taskId}/mark-failed")]
    public Task<ActionResult<TaskDto>> MarkFailed(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.MarkFailed, dto.ExpectedVersion, null, null, dto.Reason, ct);

    /// <summary>POST /tasks/{taskId}/resume — 恢复（Blocked/NeedsReview→Ready）。</summary>
    [HttpPost("{taskId}/resume")]
    public Task<ActionResult<TaskDto>> Resume(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.Resume, dto.ExpectedVersion, null, null, dto.Reason, ct);

    /// <summary>POST /tasks/{taskId}/requeue — 重新排队（Deferred/Ready→Ready）。</summary>
    [HttpPost("{taskId}/requeue")]
    public Task<ActionResult<TaskDto>> Requeue(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.Requeue, dto.ExpectedVersion, null, null, dto.Reason, ct);

    /// <summary>
    /// GET /tasks/watch — Snapshot + Cursor Watch SSE。
    /// 默认发送首帧快照和任务详情。eventsOnly 只推送事件元数据，保留相同的全局游标和顺序。
    /// 支持 Last-Event-ID 请求头续传（断线重连不丢事件）；每 15s 发一次 : ping 心跳保活。
    /// </summary>
    [HttpGet("watch")]
    public async Task Watch(
        string workspaceId,
        [FromQuery] long? afterId = null,
        CancellationToken ct = default,
        [FromQuery] bool eventsOnly = false)
    {
        var cursor = ResolveCursor(afterId);
        if (cursor is null || cursor < 0)
        {
            await WriteSseJsonErrorAsync(
                StatusCodes.Status400BadRequest,
                "task.invalid_cursor",
                "afterId 和 Last-Event-ID 必须为非负整数。",
                ct);
            return;
        }

        ConfigureSseResponse(Response);

        try
        {
            using var subscription = _watch.Subscribe(workspaceId);
            if (eventsOnly)
            {
                await Response.Body.WriteAsync(": ready\n\n"u8.ToArray(), ct);
                await Response.Body.FlushAsync(ct);
            }
            else
            {
                var snapshot = await _store.QueryTasksAsync(
                    new TaskQuery { WorkspaceId = workspaceId, Limit = 500 }, ct);
                await WriteSseFrameAsync(Response, "task.snapshot",
                    JsonSerializer.Serialize(await ToDtosAsync(snapshot, ct)), id: null, ct);
            }

            var lastId = cursor.Value;
            var lastHeartbeat = DateTime.UtcNow;

            while (!ct.IsCancellationRequested)
            {
                var events = await subscription.ReadAsync(lastId, ct);
                Dictionary<string, TaskDto>? details = null;
                if (!eventsOnly && events.Count > 0)
                {
                    var ids = events.Select(e => e.TaskId).Distinct(StringComparer.Ordinal).ToArray();
                    var tasks = await _store.ReadByIdsAsync(workspaceId, ids, ct);
                    details = (await ToDtosAsync(tasks.Values.ToArray(), ct)).ToDictionary(t => t.TaskId);
                }
                foreach (var evt in events)
                {
                    var payload = BuildEventPayload(evt, details?.GetValueOrDefault(evt.TaskId));
                    await WriteSseFrameAsync(
                        Response,
                        payload.EventType,
                        JsonSerializer.Serialize(payload, IsStageEvent(evt.DecisionCode)
                            ? JsonSerializerOptions.Web : JsonSerializerOptions.Default),
                        evt.Id,
                        ct);
                    lastId = evt.Id;
                }

                if (DateTime.UtcNow - lastHeartbeat >= TimeSpan.FromSeconds(15))
                {
                    await Response.Body.WriteAsync(Encoding.UTF8.GetBytes(": ping\n\n"), ct);
                    await Response.Body.FlushAsync(ct);
                    lastHeartbeat = DateTime.UtcNow;
                }

                if (events.Count < TaskWatchFeed.PageSize)
                    await Task.Delay(TaskWatchFeed.PollInterval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 客户端断开（正常退出）。
        }
        catch (IOException)
        {
            // 客户端断开导致的写失败（正常退出）。
        }
    }

    // ── helpers ─────────────────────────────────────────────

    private async Task<ActionResult<TaskDto>> ApplyCommandAsync(
        string workspaceId,
        string taskId,
        TaskCommand command,
        int expectedVersion,
        string? agentId,
        string? windowDecision,
        string? reason,
        CancellationToken ct)
    {
        try
        {
            var result = await _commands.ApplyCommandAsync(
                workspaceId, taskId, command, expectedVersion, agentId, windowDecision, reason, ResolveAuthorId(), ct);
            return Ok(await ToDtoAsync(result, ct));
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    private static WorkspaceTaskStatus? ParseStatus(string? status)
        => string.IsNullOrWhiteSpace(status) ? null : TaskWireMaps.StatusFromString(status);

    private static TaskPriority? ParsePriority(string? priority)
        => string.IsNullOrWhiteSpace(priority) ? null : TaskWireMaps.PriorityFromString(priority);

    private long? ResolveCursor(long? afterId)
    {
        if (afterId.HasValue)
        {
            return afterId.Value;
        }

        var value = Request.Headers["Last-Event-ID"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        return long.TryParse(value, out var parsed) ? parsed : null;
    }

    // Board events retain their existing wire format. Stage feeds use the camelCase room contract.
    private static bool IsStageEvent(string? code) => code is
        "task.dependencies.updated" or "task.dag.frontier_changed" or "task.stage.updated" or "task.stage.checklist_updated" or "task.stage.delivered" or "task.stage.verdict"
        or "task.stage.rolled_back" or "task.crew.slot_changed" or "workspace.throttling.updated";

    private static TaskWatchEventDto BuildEventPayload(TaskEventEntity evt, TaskDto? task)
    {
        return new TaskWatchEventDto
        {
            Id = evt.Id,
            EventId = evt.EventId,
            TaskId = evt.TaskId,
            WorkspaceId = evt.WorkspaceId,
            Sequence = evt.Sequence,
            EventType = IsStageEvent(evt.DecisionCode) ? evt.DecisionCode! : TaskWireMaps.EventTypeToString(evt.EventType),
            CreatedAtUtc = evt.CreatedAtUtc,
            Task = task,
        };
    }

    private static void ConfigureSseResponse(HttpResponse response)
    {
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache, no-store";
        response.Headers.Connection = "keep-alive";
        response.Headers["X-Accel-Buffering"] = "no";
    }

    private static async Task WriteSseFrameAsync(
        HttpResponse response, string eventName, string data, long? id, CancellationToken ct)
    {
        var sb = new StringBuilder();
        if (id.HasValue)
        {
            sb.Append("id: ").Append(id.Value).Append('\n');
        }

        sb.Append("event: ").Append(eventName).Append('\n');
        sb.Append("data: ").Append(data).Append("\n\n");
        await response.Body.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ct);
        await response.Body.FlushAsync(ct);
    }

    private async Task WriteSseJsonErrorAsync(int statusCode, string code, string message, CancellationToken ct)
    {
        Response.StatusCode = statusCode;
        Response.ContentType = "application/json";
        await Response.WriteAsync(JsonSerializer.Serialize(new { code, message }), ct);
    }

    [HttpGet("hierarchy")]
    public async Task<ActionResult<IReadOnlyList<TaskDto>>> Hierarchy(string workspaceId, [FromQuery] string ids, CancellationToken ct)
    {
        var keys = ids.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (keys.Length is 0 or > 100) return BadRequest();
        return Ok(await ToDtosAsync(await _store.ReadFamiliesAsync(workspaceId, keys, ct), ct));
    }

    [HttpPut("{taskId}/parent")]
    public async Task<ActionResult<TaskDto>> SetParent(string workspaceId, string taskId, [FromBody] SetTaskParentDto dto, CancellationToken ct)
    {
        try
        {
            var task = await _store.SetParentAsync(workspaceId, taskId, dto.ParentTaskId, dto.ExpectedVersion, ResolveAuthorId(), ct);
            return Ok(await ToDtoAsync(task, ct));
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    // Include completed and off-page children without changing catalog membership or counts.
    private async Task AddChildCountsAsync(List<TaskDto> items, CancellationToken ct)
    {
        var ids = items.Where(t => t.ParentTaskId == null).Select(t => t.TaskId).ToArray();
        if (ids.Length == 0) return;
        var workspace = items[0].WorkspaceId;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var children = await db.WorkspaceTasks
            .Where(t => t.WorkspaceId == workspace && t.ParentTaskId != null && ids.Contains(t.ParentTaskId))
            .Select(t => new { t.TaskId, t.ParentTaskId, t.Status }).ToArrayAsync(ct);
        // Match the DAG and dependency evaluator: only a verified archive counts as completed.
        var verified = await TaskDependencyStore.VerifiedArchivesAsync(db, workspace,
            children.Where(t => t.Status == WorkspaceTaskStatus.Archived).Select(t => t.TaskId).ToArray(), ct);
        var counts = children.GroupBy(t => t.ParentTaskId!).ToDictionary(g => g.Key,
            g => (Total: g.Count(), Done: g.Count(t => t.Status == WorkspaceTaskStatus.Completed || verified.Contains(t.TaskId))));
        for (var i = 0; i < items.Count; i++)
            if (counts.TryGetValue(items[i].TaskId, out var count))
                items[i] = items[i] with { ChildCount = count.Total, CompletedChildCount = count.Done };
    }

    private async Task<TaskDto> ToDtoAsync(WorkspaceTask task, CancellationToken ct) =>
        (await ToDtosAsync([task], ct))[0];

    private async Task<List<TaskDto>> ToDtosAsync(IReadOnlyList<WorkspaceTask> tasks, CancellationToken ct)
    {
        var views = await _views.ReadAsync(tasks, ct);
        var closed = tasks.Where(t => t.Status is WorkspaceTaskStatus.Closed or WorkspaceTaskStatus.Archived ||
                t.HistoricalUnverified && t.DispatchPolicyTemplateId != null)
            .Select(t => t.TaskId).ToArray();
        Dictionary<string, string?> decisions = [];
        if (closed.Length != 0)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            decisions = await db.TaskEvents.Where(e => closed.Contains(e.TaskId) &&
                    (e.EventType == TaskEventType.TaskClosed || e.EventType == TaskEventType.TaskReopened ||
                     e.EventType == TaskEventType.TaskCompleted && e.DecisionCode == "stage_archive_passed"))
                .GroupBy(e => e.TaskId).Select(g => new { Id = g.Key, Code = g.OrderByDescending(e => e.Sequence).First().DecisionCode })
                .ToDictionaryAsync(e => e.Id, e => e.Code, ct);
        }
        var items = tasks.Select(t =>
        {
            var decision = decisions.GetValueOrDefault(t.TaskId);
            var dto = ToDto(t) with { ExecutionView = views[t.TaskId] };
            return decision == "stage_archive_passed"
                ? dto with { HistoricalUnverified = false, EndOutcome = "验收通过" }
                : dto with { CloseDecision = decision };
        }).ToList();
        await AddChildCountsAsync(items, ct);
        await ProtectExecutionPathsAsync(items, ct);
        return items;
    }

    internal static TaskDto ToDto(WorkspaceTask t) => new()
    {
        TaskId = t.TaskId,
        TaskNumber = t.TaskNumber, SubtaskNumber = t.SubtaskNumber, DisplayKey = t.DisplayKey,
        WorkspaceId = t.WorkspaceId,
        Title = t.Title,
        Description = t.Description,
        AcceptanceCriteria = t.AcceptanceCriteria,
        RepositoryId = t.WritePlan?.RepositoryId,
        WriteScopes = t.WritePlan?.WriteScopes,
        Worktree = t.WritePlan?.Worktree,
        Branch = t.WritePlan?.Branch,
        DeliveryRevision = t.DeliveryRevision,
        CurrentGateRunId = t.CurrentGateRunId,
        HistoricalUnverified = t.HistoricalUnverified,
        CanSubmitVerification = TaskStateMachine.CanSubmitVerification(t.Status) && t.ActiveAssignmentId == null && t.CurrentGateRunId == null,
        EndOutcome = t.HistoricalUnverified ? "历史未核验" : null,
        Status = TaskWireMaps.StatusToString(t.Status),
        AllowedTransitions = TaskCommandService.ManualTransitions(t),
        BoardColumn = ToBoardColumn(t.Status),
        Priority = TaskWireMaps.PriorityToString(t.Priority),
        ExecutionWindow = TaskWireMaps.ExecutionWindowToString(t.ExecutionWindow),
        PreferredAgentId = t.PreferredAgentId,
        TaskType = t.TaskType,
        WorkItemKind = TaskWireMaps.WorkItemKindToString(t.WorkItemKind),
        ModuleId = t.ModuleId,
        MilestoneId = t.MilestoneId,
        Resolution = t.Resolution.HasValue ? TaskWireMaps.ResolutionToString(t.Resolution.Value) : null,
        ConvertedToTaskId = t.ConvertedToTaskId,
        DefectSeverity = t.DefectSeverity.HasValue ? TaskWireMaps.DefectSeverityToString(t.DefectSeverity.Value) : null,
        ParentTaskId = t.ParentTaskId,
        ParallelGroup = t.ParallelGroup,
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
    };

    /// <summary>Cancelled/Closed/Archived 不占五列，看板列回退为状态 wire；其余走状态机五列投影。</summary>
    private static string ToBoardColumn(WorkspaceTaskStatus status)
        => TaskStateMachine.IsHistoryOnly(status)
            ? TaskWireMaps.StatusToString(status)
            : TaskWireMaps.BoardColumnToString(TaskStateMachine.ProjectBoardColumn(status));

    private static TaskCommentDto ToCommentDto(TaskComment c) => new()
    {
        CommentId = c.CommentId,
        TaskId = c.TaskId,
        WorkspaceId = c.WorkspaceId,
        AuthorKind = TaskWireMaps.CommentAuthorKindToString(c.AuthorKind),
        AuthorId = c.AuthorId,
        Content = c.Content,
        CreatedAtUtc = c.CreatedAtUtc,
    };

    private string? ResolveAuthorId()
        => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");

    private ObjectResult ToError(TaskStoreException ex)
    {
        if (ex.ErrorCode == TaskErrorCode.PolicyInvalid && ex.Message.StartsWith("stage.", StringComparison.Ordinal))
            return StatusCode(ex.Message is "stage.agent_busy" or "stage.version_conflict" ? 409 : 400, new { code = ex.Message });
        if (ex.CyclePath != null)
            return BadRequest(new { code = "task.dependency_cycle", ex.CyclePath, ex.Message });
        var status = TaskWireMaps.ErrorCodeToHttpStatus(ex.ErrorCode);
        var response = new TaskErrorResponse
        {
            Code = TaskWireMaps.ErrorCodeToString(ex.ErrorCode),
            Message = ex.Message,
            TraceId = HttpContext?.TraceIdentifier ?? Activity.Current?.Id ?? Guid.NewGuid().ToString("N"),
            Version = ex.ActualVersion,
            ExpectedVersion = ex.ExpectedVersion,
            ActualVersion = ex.ActualVersion,
        };
        return StatusCode(status, response);
    }
}
