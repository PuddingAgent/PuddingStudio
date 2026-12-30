using PuddingPlatform.Services;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public partial class TaskController
{
    /// <summary>POST /api/workspaces/{workspaceId}/tasks — 创建 → Backlog。</summary>
    [HttpPost]
    [HttpPost("~/api/workspaces/{workspaceId}/issues")]
    [RequireWorkspaceCapability(WorkspaceCapability.IssueCreate)]
    public async Task<ActionResult<TaskDto>> Create(
        string workspaceId,
        [FromBody] CreateTaskDto dto,
        CancellationToken ct = default)
    {
        try
        {
            var actorId = ResolveAuthorId();
            if (dto.ClientRequestId is { } key)
            {
                if (string.IsNullOrWhiteSpace(actorId)) return Forbid();
                if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
                    return BadRequest(new { code = "task.invalid_request_id", message = "请使用 1 至 128 个字符的非空提交标识。" });
            }

            var grant = HttpContext.Features.Get<AuthorizedWorkspace>();
            if (grant != null && !grant.Allows(WorkspaceCapability.IssueTriage))
            {
                var feedback = TaskTriage.Feedback(workspaceId, grant.Actor,
                    grant.Allows(WorkspaceCapability.DefectCreateTriage), dto.WorkItemKind,
                    dto.Title, dto.Description, dto.DefectSeverity, dto.FoundInReleaseId, dto.FoundInArtifactId);
                var item = await _store.CreateWithParentAsync(feedback, null, ct, dto.ClientRequestId);
                return CreatedAtAction(nameof(Get), new { workspaceId, taskId = item.TaskId }, await ToDtoAsync(item, ct));
            }

            var alias = Request.Path.Value?.TrimEnd('/').EndsWith("/issues", StringComparison.OrdinalIgnoreCase) == true;
            var priority = TaskWireMaps.PriorityFromString(dto.Priority ?? "p3");
            var executionWindow = TaskWireMaps.ExecutionWindowFromString(dto.ExecutionWindow ?? "inherit");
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
                WorkItemKind = alias ? WorkItemKind.Issue : TaskWireMaps.WorkItemKindFromString(dto.WorkItemKind),
                ReporterUserId = alias || dto.WorkItemKind is "issue" or "defect" ? actorId : null,
                FoundInReleaseId = dto.FoundInReleaseId,
                FoundInArtifactId = dto.FoundInArtifactId,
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
            }, dto.ParentTaskId, ct, dto.ClientRequestId);

            return CreatedAtAction(nameof(Get), new { workspaceId, taskId = created.TaskId }, await ToDtoAsync(created, ct));
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    /// <summary>PATCH /api/workspaces/{workspaceId}/tasks/{taskId} — 更新（CAS）；可选 status 字段为显式状态迁移（B1）。</summary>
    [HttpPatch("{taskId}")]
    [RequireWorkspaceCapability(WorkspaceCapability.IssueEditOwn)]
    public async Task<ActionResult<TaskDto>> Patch(
        string workspaceId,
        string taskId,
        [FromBody] PatchTaskDto dto,
        CancellationToken ct = default)
    {
        try
        {
            if (HttpContext.Features.Get<AuthorizedWorkspace>() is { } grant && !grant.Allows(WorkspaceCapability.TaskWrite))
            {
                var current = await _store.GetTaskAsync(workspaceId, taskId, ct);
                if (current == null || current.ReporterUserId != grant.Actor ||
                    current.TriageState is not (TaskTriage.Pending or TaskTriage.NeedInfo))
                    return Forbid();
                // Keep the version check so acceptance cannot race a reporter edit.
                dto = new PatchTaskDto { ExpectedVersion = dto.ExpectedVersion, Title = dto.Title, Description = dto.Description };
            }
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
}
