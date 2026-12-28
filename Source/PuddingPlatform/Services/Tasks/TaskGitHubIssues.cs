using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

/// <summary>Local references only. Never cache remote titles, descriptions, credentials or check results.</summary>
public sealed class TaskGitHubIssues(PlatformDbContext db)
{
    internal Task<bool> OwnsAsync(GitWorkspace ws, string taskId, CancellationToken ct) =>
        db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == ws.Id && t.TaskId == taskId, ct);

    internal async Task<bool> LinkAsync(GitWorkspace ws, string repository, int number, string taskId,
        string actor, CancellationToken ct)
    {
        // Scope the insert itself. Concurrent retries collide on the same key, even across processes.
        int inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_github_issues(workspace_id,root_id,repository,issue_number,task_id,created_by,created_at_utc)
            SELECT workspace_id,{ws.RootId},{repository},{number},task_id,{actor},{DateTimeOffset.UtcNow}
            FROM workspace_tasks WHERE workspace_id={ws.Id} AND task_id={taskId}
            ON CONFLICT(workspace_id,root_id,repository,issue_number,task_id) DO NOTHING
            """, ct);
        return inserted == 1 || await OwnsAsync(ws, taskId, ct);
    }

    internal Task<List<int>> SourcesAsync(GitWorkspace ws, string repository, string taskId, CancellationToken ct) =>
        db.Database.SqlQuery<int>($"""
            SELECT i.issue_number AS Value FROM task_github_issues i
            JOIN workspace_tasks t ON i.task_id=t.task_id AND i.workspace_id=t.workspace_id
            WHERE i.workspace_id={ws.Id} AND i.root_id={ws.RootId} AND i.repository={repository}
              AND i.task_id={taskId} ORDER BY i.issue_number
            """).ToListAsync(ct);

    internal Task<List<string>> TaskIdsAsync(GitWorkspace ws, string repository, int number, CancellationToken ct) =>
        db.Database.SqlQuery<string>($"""
            SELECT i.task_id AS Value FROM task_github_issues i
            JOIN workspace_tasks t ON i.task_id=t.task_id AND i.workspace_id=t.workspace_id
            WHERE i.workspace_id={ws.Id} AND i.root_id={ws.RootId} AND i.repository={repository}
              AND i.issue_number={number} ORDER BY i.task_id
            """).ToListAsync(ct);
}
