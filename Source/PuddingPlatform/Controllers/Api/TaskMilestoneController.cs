using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 工作项排期 / 里程碑：<c>api/workspaces/{workspaceId}/task-milestones</c>。
/// 约束（标题、描述长度、状态合法）由 <see cref="ITaskMilestoneStore"/> 统一强制，
/// 控制器只做 wire 映射与错误码 → HTTP 状态映射（与 TaskLabelController 同风格）。
/// </summary>
[ApiController]
[Route("api/workspaces/{workspaceId}/task-milestones")]
[Authorize]
public sealed class TaskMilestoneController(ITaskMilestoneStore milestones) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<TaskMilestoneDto>>> List(
        string workspaceId,
        CancellationToken ct = default)
    {
        var items = await milestones.ListAsync(workspaceId, ct);
        return Ok(items.Select(ToDto).ToArray());
    }

    [HttpGet("{milestoneId}")]
    public async Task<ActionResult<TaskMilestoneDto>> Get(
        string workspaceId,
        string milestoneId,
        CancellationToken ct = default)
    {
        var milestone = await milestones.GetAsync(workspaceId, milestoneId, ct);
        return milestone is null
            ? NotFound(new { code = TaskMilestoneRules.NotFound })
            : Ok(ToDto(milestone));
    }

    [HttpPost]
    public async Task<ActionResult<TaskMilestoneDto>> Create(
        string workspaceId,
        [FromBody] CreateTaskMilestoneDto request,
        CancellationToken ct = default)
    {
        try
        {
            var created = await milestones.CreateAsync(
                workspaceId,
                request.Title ?? string.Empty,
                request.Description,
                request.TargetDateUtc,
                request.Status,
                request.SortOrder,
                ct);
            return CreatedAtAction(
                nameof(Get),
                new { workspaceId, milestoneId = created.MilestoneId },
                ToDto(created));
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    [HttpPatch("{milestoneId}")]
    public async Task<ActionResult<TaskMilestoneDto>> Patch(
        string workspaceId,
        string milestoneId,
        [FromBody] PatchTaskMilestoneDto request,
        CancellationToken ct = default)
    {
        if (request.TargetDateUtc.HasValue && request.ClearTargetDate)
        {
            return UnprocessableEntity(new { code = "task_milestone_patch_conflict" });
        }

        try
        {
            var updated = await milestones.UpdateAsync(
                workspaceId,
                milestoneId,
                request.Title,
                request.Description,
                request.TargetDateUtc,
                request.ClearTargetDate,
                request.Status,
                request.SortOrder,
                ct);
            return Ok(ToDto(updated));
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    [HttpDelete("{milestoneId}")]
    public async Task<IActionResult> Delete(
        string workspaceId,
        string milestoneId,
        CancellationToken ct = default)
    {
        return await milestones.DeleteAsync(workspaceId, milestoneId, ct)
            ? NoContent()
            : NotFound(new { code = TaskMilestoneRules.NotFound });
    }

    private ObjectResult MapProblem(InvalidOperationException ex) => ex.Message switch
    {
        TaskMilestoneRules.NotFound => NotFound(new { code = ex.Message }),
        _ => UnprocessableEntity(new { code = ex.Message }),
    };

    private static TaskMilestoneDto ToDto(TaskMilestone milestone) => new()
    {
        MilestoneId = milestone.MilestoneId,
        WorkspaceId = milestone.WorkspaceId,
        Title = milestone.Title,
        Description = milestone.Description,
        TargetDateUtc = milestone.TargetDateUtc,
        Status = milestone.Status,
        SortOrder = milestone.SortOrder,
        CreatedAtUtc = milestone.CreatedAtUtc,
        UpdatedAtUtc = milestone.UpdatedAtUtc,
    };
}

public sealed record TaskMilestoneDto
{
    public string MilestoneId { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? Description { get; init; }
    public DateTimeOffset? TargetDateUtc { get; init; }
    public string Status { get; init; } = string.Empty;
    public long SortOrder { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record CreateTaskMilestoneDto
{
    public string? Title { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset? TargetDateUtc { get; init; }
    public string? Status { get; init; }
    public long? SortOrder { get; init; }
}

public sealed record PatchTaskMilestoneDto
{
    public string? Title { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset? TargetDateUtc { get; init; }
    public bool ClearTargetDate { get; init; }
    public string? Status { get; init; }
    public long? SortOrder { get; init; }
}
