using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public sealed record ReplaceTaskDependenciesDto(string[] DependsOnTaskIds, int? ExpectedVersion = null,
    bool AllowEarlyResearch = false);
public sealed record ValidateTaskDependenciesDto(string[] CandidatePredecessorIds);

public partial class TaskController
{
    [HttpGet("dag")]
    public async Task<ActionResult<TaskDagResponseDto>> Dag(string workspaceId, [FromQuery] string? parentTaskId = null,
        [FromQuery] bool includeTerminal = true, [FromQuery] bool includeExternalAnchors = true, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return Ok(await TaskDagReader.ReadAsync(db, workspaceId, parentTaskId, includeTerminal, includeExternalAnchors, ct));
    }

    [HttpPut("{taskId}/dependencies")]
    public async Task<IActionResult> ReplaceDependencies(string workspaceId, string taskId,
        [FromBody] ReplaceTaskDependenciesDto request, CancellationToken ct)
    {
        try
        {
            var result = await new TaskDependencyStore(_dbFactory, TimeProvider.System).ReplacePredecessorsAsync(
                workspaceId, taskId, request.DependsOnTaskIds, request.AllowEarlyResearch, ct, request.ExpectedVersion);
            var evaluation = result.Evaluation;
            return Ok(new { result.TaskId, result.Version, result.Dependencies, result.UnlockedTaskIds,
                evaluation = new { state = evaluation.State.ToString().ToLowerInvariant(),
                    evaluation.WaitingOnTaskIds, evaluation.BrokenByTaskIds } });
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpPost("{taskId}/dependencies/validate")]
    public async Task<IActionResult> ValidateDependencies(string workspaceId, string taskId,
        [FromBody] ValidateTaskDependenciesDto request, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var invalid = await TaskDependencyStore.ValidateAsync(db, workspaceId, taskId, request.CandidatePredecessorIds, ct);
            return Ok(new { valid = invalid.Length == 0, invalidItems = invalid.Select(e =>
                new { e.TaskId, code = TaskWireMaps.ErrorCodeToString(e.ErrorCode), e.CyclePath, e.Message }) });
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpPost("~/api/workspaces/{workspaceId}/dependencies")]
    public async Task<IActionResult> AddDependency(string workspaceId, [FromBody] AddTaskDependencyDto request, CancellationToken ct)
    {
        try
        {
            return Ok(await new TaskDependencyStore(_dbFactory, TimeProvider.System).AddAsync(workspaceId,
                request.PredecessorTaskId, request.SuccessorTaskId, request.AllowEarlyResearch, ct));
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpDelete("~/api/workspaces/{workspaceId}/dependencies/{dependencyId}")]
    public async Task<IActionResult> DeleteDependency(string workspaceId, string dependencyId, CancellationToken ct) =>
        await new TaskDependencyStore(_dbFactory, TimeProvider.System).RemoveAsync(workspaceId, dependencyId, ct)
            ? NoContent() : NotFound(new { code = "task.dependency_not_found" });
}
