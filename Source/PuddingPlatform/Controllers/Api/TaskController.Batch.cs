using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public partial class TaskController
{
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
}
