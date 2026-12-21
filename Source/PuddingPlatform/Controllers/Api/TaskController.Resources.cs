using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public partial class TaskController
{
    // The board also returns execution history. Apply the same directory boundary there,
    // including when an old task-only instance has since been reclaimed or deleted.
    private async Task ProtectExecutionPathsAsync(List<TaskDto> items, CancellationToken ct)
    {
        if (items.Count == 0) return;
        var executions = items.Select(i => i.ExecutionView).OfType<TaskExecutionView>()
            .SelectMany(v => v.ActiveExecutions.Append(v.LastExecution).OfType<TaskExecutionInfo>())
            .Where(e => e.Worktree != null || e.Branch != null);
        var withPaths = executions.ToArray();
        if (withPaths.Length == 0) return;
        var allowed = await _resources.ResidentsAsync(items[0].WorkspaceId, withPaths, ct);
        TaskExecutionInfo Protect(TaskExecutionInfo e) => e.AgentId != null && allowed.Contains(e.AgentId)
            ? e : e with { Worktree = null, Branch = null };
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].ExecutionView is not { } view) continue;
            items[i] = items[i] with
            {
                ExecutionView = view with
                {
                    ActiveExecutions = view.ActiveExecutions.Select(Protect).ToArray(),
                    LastExecution = view.LastExecution == null ? null : Protect(view.LastExecution)
                }
            };
        }
    }

    [HttpGet("agent-activity")]
    [ResponseCache(NoStore = true)]
    public async Task<ActionResult<AgentTaskActivity[]>> AgentActivity(string workspaceId, CancellationToken ct = default)
    {
        var result = await _resources.ActivitiesAsync(workspaceId, ct);
        return result == null ? StatusCode(503) : Ok(result);
    }

    [HttpGet("{taskId}/conflicts")]
    [ResponseCache(NoStore = true)]
    public async Task<ActionResult<TaskResourceConflict[]>> Conflicts(string workspaceId, string taskId,
        [FromServices] IOptionsSnapshot<TaskGateOptions> gates,
        CancellationToken ct = default)
    {
        if (await _store.GetTaskAsync(workspaceId, taskId, ct) == null) return NotFound();
        var result = await _resources.ConflictsAsync(workspaceId, taskId, gates.Value, ct);
        return result == null ? StatusCode(503) : Ok(result);
    }
}
