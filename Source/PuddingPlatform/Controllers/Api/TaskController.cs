using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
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

    private static WorkspaceTaskStatus? ParseStatus(string? status)
        => string.IsNullOrWhiteSpace(status) ? null : TaskWireMaps.StatusFromString(status);

    private static TaskPriority? ParsePriority(string? priority)
        => string.IsNullOrWhiteSpace(priority) ? null : TaskWireMaps.PriorityFromString(priority);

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
            Code = ex.MissingSteps == null ? TaskWireMaps.ErrorCodeToString(ex.ErrorCode) : "task.checklist_incomplete",
            MissingSteps = ex.MissingSteps,
            Message = ex.Message,
            TraceId = HttpContext?.TraceIdentifier ?? Activity.Current?.Id ?? Guid.NewGuid().ToString("N"),
            Version = ex.ActualVersion,
            ExpectedVersion = ex.ExpectedVersion,
            ActualVersion = ex.ActualVersion,
        };
        return StatusCode(status, response);
    }
}
