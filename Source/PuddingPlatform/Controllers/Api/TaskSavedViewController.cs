using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 工作项收藏视图：<c>api/workspaces/{workspaceId}/task-saved-views</c>。
/// 约束（属主 / 名称 / filter JSON 校验）由 <see cref="ITaskSavedViewStore"/> 统一强制，
/// 控制器只做 wire 映射与错误码 → HTTP 状态映射（与 TaskMilestoneController 同风格）。
/// </summary>
[ApiController]
[Route("api/workspaces/{workspaceId}/task-saved-views")]
[Authorize]
public sealed class TaskSavedViewController(ITaskSavedViewStore views) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<TaskSavedViewDto>>> List(
        string workspaceId,
        [FromQuery] string? ownerId = null,
        CancellationToken ct = default)
    {
        var caller = ResolveOwnerId();
        if (string.IsNullOrWhiteSpace(caller))
        {
            return UnprocessableEntity(new { code = TaskSavedViewRules.OwnerRequired });
        }

        if (!string.IsNullOrWhiteSpace(ownerId) && !string.Equals(ownerId.Trim(), caller, StringComparison.Ordinal))
        {
            return Forbid();
        }

        try
        {
            var items = await views.ListAsync(workspaceId, caller, ct);
            return Ok(items.Select(ToDto).ToArray());
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    [HttpGet("{viewId}")]
    public async Task<ActionResult<TaskSavedViewDto>> Get(
        string workspaceId,
        string viewId,
        CancellationToken ct = default)
    {
        var caller = ResolveOwnerId();
        if (string.IsNullOrWhiteSpace(caller))
        {
            return UnprocessableEntity(new { code = TaskSavedViewRules.OwnerRequired });
        }

        var view = await views.GetAsync(workspaceId, viewId, ct);
        if (view is null)
        {
            return NotFound(new { code = TaskSavedViewRules.NotFound });
        }

        return string.Equals(view.OwnerId, caller, StringComparison.Ordinal)
            ? Ok(ToDto(view))
            : Forbid();
    }

    [HttpPost]
    public async Task<ActionResult<TaskSavedViewDto>> Create(
        string workspaceId,
        [FromBody] CreateTaskSavedViewDto request,
        CancellationToken ct = default)
    {
        var caller = ResolveOwnerId();
        if (string.IsNullOrWhiteSpace(caller))
        {
            return UnprocessableEntity(new { code = TaskSavedViewRules.OwnerRequired });
        }

        if (!string.IsNullOrWhiteSpace(request.OwnerId)
            && !string.Equals(request.OwnerId.Trim(), caller, StringComparison.Ordinal))
        {
            return Forbid();
        }

        try
        {
            var created = await views.CreateAsync(
                workspaceId,
                caller,
                request.Name ?? string.Empty,
                request.FilterJson ?? string.Empty,
                request.SortOrder,
                ct);
            return CreatedAtAction(
                nameof(Get),
                new { workspaceId, viewId = created.ViewId },
                ToDto(created));
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    [HttpPatch("{viewId}")]
    public async Task<ActionResult<TaskSavedViewDto>> Patch(
        string workspaceId,
        string viewId,
        [FromBody] PatchTaskSavedViewDto request,
        CancellationToken ct = default)
    {
        var caller = ResolveOwnerId();
        if (string.IsNullOrWhiteSpace(caller))
        {
            return UnprocessableEntity(new { code = TaskSavedViewRules.OwnerRequired });
        }

        var existing = await views.GetAsync(workspaceId, viewId, ct);
        if (existing is null)
        {
            return NotFound(new { code = TaskSavedViewRules.NotFound });
        }

        if (!string.Equals(existing.OwnerId, caller, StringComparison.Ordinal))
        {
            return Forbid();
        }

        try
        {
            var updated = await views.UpdateAsync(
                workspaceId,
                viewId,
                request.Name,
                request.FilterJson,
                request.SortOrder,
                ct);
            return Ok(ToDto(updated));
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    [HttpDelete("{viewId}")]
    public async Task<IActionResult> Delete(
        string workspaceId,
        string viewId,
        CancellationToken ct = default)
    {
        var caller = ResolveOwnerId();
        if (string.IsNullOrWhiteSpace(caller))
        {
            return UnprocessableEntity(new { code = TaskSavedViewRules.OwnerRequired });
        }

        var existing = await views.GetAsync(workspaceId, viewId, ct);
        if (existing is null)
        {
            return NotFound(new { code = TaskSavedViewRules.NotFound });
        }

        if (!string.Equals(existing.OwnerId, caller, StringComparison.Ordinal))
        {
            return Forbid();
        }

        return await views.DeleteAsync(workspaceId, viewId, ct)
            ? NoContent()
            : NotFound(new { code = TaskSavedViewRules.NotFound });
    }

    private string? ResolveOwnerId()
        => (HttpContext?.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
           ?? HttpContext?.User?.FindFirst("sub")?.Value)?.Trim();

    private ObjectResult MapProblem(InvalidOperationException ex) => ex.Message switch
    {
        TaskSavedViewRules.NotFound => NotFound(new { code = ex.Message }),
        _ => UnprocessableEntity(new { code = ex.Message }),
    };

    private static TaskSavedViewDto ToDto(TaskSavedView view) => new()
    {
        ViewId = view.ViewId,
        WorkspaceId = view.WorkspaceId,
        OwnerId = view.OwnerId,
        Name = view.Name,
        FilterJson = view.FilterJson,
        SortOrder = view.SortOrder,
        CreatedAtUtc = view.CreatedAtUtc,
        UpdatedAtUtc = view.UpdatedAtUtc,
    };
}

public sealed record TaskSavedViewDto
{
    public string ViewId { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string OwnerId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string FilterJson { get; init; } = string.Empty;
    public long SortOrder { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record CreateTaskSavedViewDto
{
    public string? OwnerId { get; init; }
    public string? Name { get; init; }
    public string? FilterJson { get; init; }
    public long? SortOrder { get; init; }
}

public sealed record PatchTaskSavedViewDto
{
    public string? Name { get; init; }
    public string? FilterJson { get; init; }
    public long? SortOrder { get; init; }
}
