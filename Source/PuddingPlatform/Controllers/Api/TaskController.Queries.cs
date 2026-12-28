using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public partial class TaskController
{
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
            outcome is not (null or "验收通过" or "已办结" or "历史未核验" or "讨论已结束" or "已关闭" or "已取消") || q?.Length > 300)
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
                HistoricalUnverified = row.Task.HistoricalUnverified && !row.StageArchivePassed && row.CloseDecision != TaskConclusionGate.TodoCompleted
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
}
