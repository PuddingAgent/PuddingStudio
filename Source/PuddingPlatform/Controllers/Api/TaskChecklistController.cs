using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using System.Security.Claims;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 工作项结构化验收清单：<c>api/workspaces/{workspaceId}/tasks/{taskId}/checklist</c>。
/// 约束（标题长度、验证方式、状态合法、任务存在）由 <see cref="ITaskChecklistStore"/> 统一强制，
/// 控制器只做 wire 映射与错误码 → HTTP 状态映射（与 TaskLabelController 同风格）。
/// </summary>
[ApiController]
[Route("api/workspaces/{workspaceId}/tasks/{taskId}/checklist")]
[Authorize]
public sealed class TaskChecklistController(ITaskChecklistStore items, TaskCommandService? commands = null) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<TaskChecklistItemDto>>> List(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        if (HttpContext?.Request.Query["view"].ToString() == "evidence")
        {
            try
            {
                if (commands == null) return StatusCode(503);
                return Ok(await commands.EvidenceAsync(workspaceId, taskId,
                    User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), false, "checklist_get", new(), ct));
            }
            catch (TaskStoreException ex) { return StatusCode(TaskWireMaps.ErrorCodeToHttpStatus(ex.ErrorCode), new { ex.Message }); }
        }
        var list = await items.ListAsync(workspaceId, taskId, ct);
        return Ok(list.Select(ToDto).ToArray());
    }

    [HttpPost]
    public async Task<ActionResult<TaskChecklistItemDto>> Create(
        string workspaceId,
        string taskId,
        [FromBody] CreateTaskChecklistItemDto request,
        CancellationToken ct = default)
    {
        try
        {
            var created = await items.CreateAsync(
                workspaceId,
                taskId,
                request.Title ?? string.Empty,
                request.CheckKind,
                request.SortOrder,
                ct);
            return StatusCode(
                StatusCodes.Status201Created,
                ToDto(created));
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    [HttpPatch("{itemId}")]
    public async Task<ActionResult<TaskChecklistItemDto>> Patch(
        string workspaceId,
        string taskId,
        string itemId,
        [FromBody] PatchTaskChecklistItemDto request,
        CancellationToken ct = default)
    {
        try
        {
            var updated = await items.UpdateAsync(
                workspaceId,
                taskId,
                itemId,
                request.Title,
                request.CheckKind,
                request.SortOrder,
                ct);
            return Ok(ToDto(updated));
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    [HttpDelete("{itemId}")]
    public async Task<IActionResult> Delete(
        string workspaceId,
        string taskId,
        string itemId,
        CancellationToken ct = default)
    {
        return await items.DeleteAsync(workspaceId, taskId, itemId, ct)
            ? NoContent()
            : NotFound(new { code = TaskChecklistRules.ItemNotFound });
    }

    /// <summary>勾验/退回/重置某条验收项。</summary>
    [HttpPost("{itemId}/status")]
    public async Task<ActionResult<TaskChecklistItemDto>> SetStatus(
        string workspaceId,
        string taskId,
        string itemId,
        [FromBody] SetTaskChecklistStatusDto request,
        CancellationToken ct = default)
    {
        try
        {
            var updated = await items.SetStatusAsync(
                workspaceId,
                taskId,
                itemId,
                request.Status ?? string.Empty,
                request.EvidenceRef,
                request.VerifiedBy,
                ct);
            return Ok(ToDto(updated));
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    /// <summary>按任务的 workItemKind 自动带出默认验收清单（幂等：已有条目原样返回）。</summary>
    [HttpPost("defaults")]
    public async Task<ActionResult<IReadOnlyList<TaskChecklistItemDto>>> SeedDefaults(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        try
        {
            var list = await items.SeedDefaultsAsync(workspaceId, taskId, ct);
            return Ok(list.Select(ToDto).ToArray());
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    private ObjectResult MapProblem(InvalidOperationException ex) => ex.Message switch
    {
        TaskChecklistRules.ItemNotFound or TaskChecklistRules.TaskNotFound =>
            NotFound(new { code = ex.Message }),
        _ => UnprocessableEntity(new { code = ex.Message }),
    };

    private static TaskChecklistItemDto ToDto(TaskChecklistItem item) => new()
    {
        ItemId = item.ItemId,
        WorkspaceId = item.WorkspaceId,
        TaskId = item.TaskId,
        SortOrder = item.SortOrder,
        Title = item.Title,
        CheckKind = item.CheckKind,
        Status = item.Status,
        EvidenceRef = item.EvidenceRef,
        VerifiedBy = item.VerifiedBy,
        VerifiedAtUtc = item.VerifiedAtUtc,
        CreatedAtUtc = item.CreatedAtUtc,
        UpdatedAtUtc = item.UpdatedAtUtc,
    };
}

public sealed record TaskChecklistItemDto
{
    public string ItemId { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string TaskId { get; init; } = string.Empty;
    public long SortOrder { get; init; }
    public string Title { get; init; } = string.Empty;
    public string CheckKind { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string? EvidenceRef { get; init; }
    public string? VerifiedBy { get; init; }
    public DateTimeOffset? VerifiedAtUtc { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record CreateTaskChecklistItemDto
{
    public string? Title { get; init; }
    public string? CheckKind { get; init; }
    public long? SortOrder { get; init; }
}

public sealed record PatchTaskChecklistItemDto
{
    public string? Title { get; init; }
    public string? CheckKind { get; init; }
    public long? SortOrder { get; init; }
}

public sealed record SetTaskChecklistStatusDto
{
    public string? Status { get; init; }
    public string? EvidenceRef { get; init; }
    public string? VerifiedBy { get; init; }
}
