using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public partial class TaskController
{
    [HttpGet("hierarchy")]
    public async Task<ActionResult<IReadOnlyList<TaskDto>>> Hierarchy(string workspaceId, [FromQuery] string ids, CancellationToken ct)
    {
        var keys = ids.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (keys.Length is 0 or > 100) return BadRequest();
        return Ok(await ToDtosAsync(await _store.ReadFamiliesAsync(workspaceId, keys, ct), ct));
    }

    [HttpPut("{taskId}/parent")]
    public async Task<ActionResult<TaskDto>> SetParent(string workspaceId, string taskId, [FromBody] SetTaskParentDto dto, CancellationToken ct)
    {
        try
        {
            var task = await _store.SetParentAsync(workspaceId, taskId, dto.ParentTaskId, dto.ExpectedVersion, ResolveAuthorId(), ct);
            return Ok(await ToDtoAsync(task, ct));
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    // Include completed and off-page children without changing catalog membership or counts.
    private async Task AddChildCountsAsync(List<TaskDto> items, CancellationToken ct)
    {
        var ids = items.Where(t => t.ParentTaskId == null).Select(t => t.TaskId).ToArray();
        if (ids.Length == 0) return;
        var workspace = items[0].WorkspaceId;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var children = await db.WorkspaceTasks
            .Where(t => t.WorkspaceId == workspace && t.ParentTaskId != null && ids.Contains(t.ParentTaskId))
            .Select(t => new { t.TaskId, t.ParentTaskId, t.Status }).ToArrayAsync(ct);
        // Match the DAG and dependency evaluator: only a verified archive counts as completed.
        var verified = await TaskDependencyStore.VerifiedArchivesAsync(db, workspace,
            children.Where(t => t.Status == WorkspaceTaskStatus.Archived).Select(t => t.TaskId).ToArray(), ct);
        var counts = children.GroupBy(t => t.ParentTaskId!).ToDictionary(g => g.Key,
            g => (Total: g.Count(), Done: g.Count(t => t.Status == WorkspaceTaskStatus.Completed || verified.Contains(t.TaskId))));
        for (var i = 0; i < items.Count; i++)
            if (counts.TryGetValue(items[i].TaskId, out var count))
                items[i] = items[i] with { ChildCount = count.Total, CompletedChildCount = count.Done };
    }
}
