using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 工作项彩色标签与任务贴标：<c>api/workspaces/{workspaceId}/task-labels</c>
/// 与 <c>api/workspaces/{workspaceId}/tasks/{taskId}/labels</c>。
/// 约束（名称唯一、色板校验、任务存在）由 <see cref="ITaskLabelStore"/> 统一强制，
/// 控制器只做 wire 映射与错误码 → HTTP 状态映射（与 TaskModuleController 同风格）。
/// </summary>
[ApiController]
[Route("api/workspaces/{workspaceId}/task-labels")]
[Authorize]
public sealed class TaskLabelController(ITaskLabelStore labels) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<TaskLabelDto>>> List(
        string workspaceId,
        CancellationToken ct = default)
    {
        var items = await labels.ListAsync(workspaceId, ct);
        return Ok(items.Select(ToDto).ToArray());
    }

    [HttpGet("{labelId}")]
    public async Task<ActionResult<TaskLabelDto>> Get(
        string workspaceId,
        string labelId,
        CancellationToken ct = default)
    {
        var label = await labels.GetAsync(workspaceId, labelId, ct);
        return label is null
            ? NotFound(new { code = TaskLabelRules.NotFound })
            : Ok(ToDto(label));
    }

    [HttpPost]
    public async Task<ActionResult<TaskLabelDto>> Create(
        string workspaceId,
        [FromBody] CreateTaskLabelDto request,
        CancellationToken ct = default)
    {
        try
        {
            var created = await labels.CreateAsync(
                workspaceId,
                request.Name ?? string.Empty,
                request.ColorToken,
                request.SortOrder,
                ct);
            return CreatedAtAction(
                nameof(Get),
                new { workspaceId, labelId = created.LabelId },
                ToDto(created));
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    [HttpPatch("{labelId}")]
    public async Task<ActionResult<TaskLabelDto>> Patch(
        string workspaceId,
        string labelId,
        [FromBody] PatchTaskLabelDto request,
        CancellationToken ct = default)
    {
        try
        {
            var updated = await labels.UpdateAsync(
                workspaceId,
                labelId,
                request.Name,
                request.ColorToken,
                request.SortOrder,
                ct);
            return Ok(ToDto(updated));
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    [HttpDelete("{labelId}")]
    public async Task<IActionResult> Delete(
        string workspaceId,
        string labelId,
        CancellationToken ct = default)
    {
        return await labels.DeleteAsync(workspaceId, labelId, ct)
            ? NoContent()
            : NotFound(new { code = TaskLabelRules.NotFound });
    }

    /// <summary>列出某张任务已贴的标签。</summary>
    [HttpGet("~/api/workspaces/{workspaceId}/tasks/{taskId}/labels")]
    public async Task<ActionResult<IReadOnlyList<TaskLabelDto>>> ListForTask(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        var items = await labels.ListForTaskAsync(workspaceId, taskId, ct);
        return Ok(items.Select(ToDto).ToArray());
    }

    /// <summary>整组替换某张任务的标签集合（幂等）。</summary>
    [HttpPut("~/api/workspaces/{workspaceId}/tasks/{taskId}/labels")]
    public async Task<ActionResult<IReadOnlyList<TaskLabelDto>>> SetForTask(
        string workspaceId,
        string taskId,
        [FromBody] SetTaskLabelsDto request,
        CancellationToken ct = default)
    {
        try
        {
            var items = await labels.SetTaskLabelsAsync(
                workspaceId,
                taskId,
                request.LabelIds ?? [],
                ct);
            return Ok(items.Select(ToDto).ToArray());
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    private ObjectResult MapProblem(InvalidOperationException ex) => ex.Message switch
    {
        TaskLabelRules.NotFound or TaskLabelRules.TaskNotFound =>
            NotFound(new { code = ex.Message }),
        TaskLabelRules.NameDuplicate =>
            Conflict(new { code = ex.Message }),
        _ => UnprocessableEntity(new { code = ex.Message }),
    };

    private static TaskLabelDto ToDto(TaskLabel label) => new()
    {
        LabelId = label.LabelId,
        WorkspaceId = label.WorkspaceId,
        Name = label.Name,
        ColorToken = label.ColorToken,
        SortOrder = label.SortOrder,
        CreatedAtUtc = label.CreatedAtUtc,
        UpdatedAtUtc = label.UpdatedAtUtc,
    };
}

public sealed record TaskLabelDto
{
    public string LabelId { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string ColorToken { get; init; } = string.Empty;
    public long SortOrder { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record CreateTaskLabelDto
{
    public string? Name { get; init; }
    public string? ColorToken { get; init; }
    public long? SortOrder { get; init; }
}

public sealed record PatchTaskLabelDto
{
    public string? Name { get; init; }
    public string? ColorToken { get; init; }
    public long? SortOrder { get; init; }
}

public sealed record SetTaskLabelsDto
{
    public IReadOnlyList<string>? LabelIds { get; init; }
}
