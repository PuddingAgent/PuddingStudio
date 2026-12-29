using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

/// <summary>Local references only. Never persist remote titles, descriptions, credentials or check results.</summary>
public sealed class TaskGitHubIssues(PlatformDbContext db)
{
    internal const string Issue = "issue";
    internal const string Pull = "pull";

    internal Task<bool> OwnsAsync(GitWorkspace ws, string taskId, CancellationToken ct) =>
        db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == ws.Id && t.TaskId == taskId, ct);

    internal async Task<bool> LinkAsync(GitWorkspace ws, string repository, string kind, int number, string taskId,
        string actor, CancellationToken ct)
    {
        // Check ownership inside the insert. Concurrent retries collide on the same key, even across processes.
        int inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_github_issues(workspace_id,root_id,repository,item_kind,issue_number,task_id,created_by,created_at_utc)
            SELECT workspace_id,{ws.RootId},{repository},{kind},{number},task_id,{actor},{DateTimeOffset.UtcNow}
            FROM workspace_tasks WHERE workspace_id={ws.Id} AND task_id={taskId}
            ON CONFLICT(workspace_id,root_id,repository,issue_number,task_id) DO NOTHING
            """, ct);
        return inserted == 1 || (await TaskIdsAsync(ws, repository, kind, [number], ct))[number].Contains(taskId);
    }

    internal Task<int> UnlinkAsync(GitWorkspace ws, string repository, string kind, int number, string taskId,
        CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            DELETE FROM task_github_issues
            WHERE workspace_id={ws.Id} AND root_id={ws.RootId} AND repository={repository} AND item_kind={kind}
              AND issue_number={number} AND task_id={taskId}
              AND EXISTS (SELECT 1 FROM workspace_tasks WHERE workspace_id={ws.Id} AND task_id={taskId})
            """, ct);

    internal Task<List<int>> SourcesAsync(GitWorkspace ws, string repository, string kind, string taskId, CancellationToken ct) =>
        db.Database.SqlQuery<int>($"""
            SELECT i.issue_number AS Value FROM task_github_issues i
            JOIN workspace_tasks t ON i.task_id=t.task_id AND i.workspace_id=t.workspace_id
            WHERE i.workspace_id={ws.Id} AND i.root_id={ws.RootId} AND i.repository={repository}
              AND i.item_kind={kind} AND i.task_id={taskId} ORDER BY i.issue_number
            """).ToListAsync(ct);

    private sealed record GitHubTaskReference(int Number, string TaskId);

    internal async Task<ILookup<int, string>> TaskIdsAsync(GitWorkspace ws, string repository, string kind,
        IEnumerable<int> numbers, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<GitHubTaskReference>($"""
            SELECT i.issue_number AS Number, i.task_id AS TaskId FROM task_github_issues i
            JOIN workspace_tasks t ON i.task_id=t.task_id AND i.workspace_id=t.workspace_id
            WHERE i.workspace_id={ws.Id} AND i.root_id={ws.RootId} AND i.repository={repository}
              AND i.item_kind={kind} AND i.issue_number IN (SELECT value FROM json_each({JsonSerializer.Serialize(numbers)}))
            ORDER BY i.task_id
            """).ToListAsync(ct);
        return rows.ToLookup(row => row.Number, row => row.TaskId);
    }
}
