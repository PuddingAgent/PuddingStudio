using PuddingPlatform.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public partial class TaskController
{
    /// <summary>
    /// POST /api/workspaces/{workspaceId}/tasks/{taskId}/convert — 问题单转缺陷 / 需求。
    /// 生成目标类型新单（继承标题/描述/优先级/模块/排期），源问题单置 resolution=converted 并记录 converted_to_task_id。
    /// </summary>
    [HttpPost("{taskId}/convert")]
    [RequireWorkspaceCapability(WorkspaceCapability.IssueTriage)]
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
}
