using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 工作项模块目录 CRUD：<c>api/workspaces/{workspaceId}/task-modules</c>。
/// 树形约束（限深 5 层、成环检测、有子节点拒绝删除）由 <see cref="ITaskModuleStore"/> 统一强制，
/// 控制器只做 wire 映射与错误码 → HTTP 状态映射（与 TaskSchedulingController 依赖端点同风格）。
/// </summary>
[ApiController]
[Route("api/workspaces/{workspaceId}/task-modules")]
[Authorize]
public sealed class TaskModuleController(ITaskModuleStore modules) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<TaskModuleDto>>> List(
        string workspaceId,
        CancellationToken ct = default)
    {
        var items = await modules.ListAsync(workspaceId, ct);
        return Ok(items.Select(ToDto).ToArray());
    }

    [HttpGet("{moduleId}")]
    public async Task<ActionResult<TaskModuleDto>> Get(
        string workspaceId,
        string moduleId,
        CancellationToken ct = default)
    {
        var module = await modules.GetAsync(workspaceId, moduleId, ct);
        return module is null
            ? NotFound(new { code = TaskModuleRules.NotFound })
            : Ok(ToDto(module));
    }

    [HttpPost]
    public async Task<ActionResult<TaskModuleDto>> Create(
        string workspaceId,
        [FromBody] CreateTaskModuleDto request,
        CancellationToken ct = default)
    {
        try
        {
            var created = await modules.CreateAsync(
                workspaceId,
                request.Name ?? string.Empty,
                request.ParentModuleId,
                request.Icon,
                request.SortOrder,
                request.DefaultWriteScopes,
                ct);
            return CreatedAtAction(
                nameof(Get),
                new { workspaceId, moduleId = created.ModuleId },
                ToDto(created));
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    [HttpPatch("{moduleId}")]
    public async Task<ActionResult<TaskModuleDto>> Patch(
        string workspaceId,
        string moduleId,
        [FromBody] PatchTaskModuleDto request,
        CancellationToken ct = default)
    {
        if (request.ClearParent && request.ParentModuleId is not null)
        {
            return BadRequest(new
            {
                code = "task_module_parent_conflict",
                message = "clearParent 与 parentModuleId 互斥。",
            });
        }

        // 未传 parentModuleId 且未 ClearParent ⇒ 不改父；parentModuleId:null 显式传 null 恒等于不改父，
        // 因此「提升为顶层」必须用 clearParent=true（与任务 ClearParent 语义一致）。
        var changeParent = request.ClearParent || request.ParentModuleId is not null;
        try
        {
            var updated = await modules.UpdateAsync(
                workspaceId,
                moduleId,
                request.Name,
                request.Icon,
                request.SortOrder,
                request.DefaultWriteScopes,
                changeParent,
                request.ClearParent ? null : request.ParentModuleId,
                ct);
            return Ok(ToDto(updated));
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    [HttpDelete("{moduleId}")]
    public async Task<IActionResult> Delete(
        string workspaceId,
        string moduleId,
        CancellationToken ct = default)
    {
        try
        {
            return await modules.DeleteAsync(workspaceId, moduleId, ct)
                ? NoContent()
                : NotFound(new { code = TaskModuleRules.NotFound });
        }
        catch (InvalidOperationException ex)
        {
            return MapProblem(ex);
        }
    }

    private ObjectResult MapProblem(InvalidOperationException ex) => ex.Message switch
    {
        TaskModuleRules.NotFound or TaskModuleRules.ParentNotFound =>
            NotFound(new { code = ex.Message }),
        _ => UnprocessableEntity(new { code = ex.Message }),
    };

    private static TaskModuleDto ToDto(TaskModule module) => new()
    {
        ModuleId = module.ModuleId,
        WorkspaceId = module.WorkspaceId,
        ParentModuleId = module.ParentModuleId,
        Name = module.Name,
        Icon = module.Icon,
        SortOrder = module.SortOrder,
        DefaultWriteScopes = module.DefaultWriteScopes,
        CreatedAtUtc = module.CreatedAtUtc,
        UpdatedAtUtc = module.UpdatedAtUtc,
    };
}

public sealed record TaskModuleDto
{
    public string ModuleId { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string? ParentModuleId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Icon { get; init; }
    public long SortOrder { get; init; }
    public IReadOnlyList<string> DefaultWriteScopes { get; init; } = [];
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record CreateTaskModuleDto
{
    public string? Name { get; init; }
    public string? ParentModuleId { get; init; }
    public string? Icon { get; init; }
    public long? SortOrder { get; init; }
    public IReadOnlyList<string>? DefaultWriteScopes { get; init; }
}

public sealed record PatchTaskModuleDto
{
    public string? Name { get; init; }
    public string? Icon { get; init; }
    public long? SortOrder { get; init; }
    public IReadOnlyList<string>? DefaultWriteScopes { get; init; }
    public string? ParentModuleId { get; init; }
    public bool ClearParent { get; init; }
}
