using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

internal sealed class ProjectContextHub(PuddingDataPaths? paths, string workspace, string? root)
{
    internal string? RootId { get; } = root is null ? null : WorkspaceFileBrowserFactory.ComputeRootId(workspace, root);
    internal static async Task<ProjectContextHub> OpenAsync(PlatformDbContext db, PuddingDataPaths? paths,
        string workspace, CancellationToken ct)
    {
        var project = await db.Workspaces.AsNoTracking().Where(x => x.WorkspaceId == workspace)
            .Select(x => new { x.ProjectBasePath }).SingleOrDefaultAsync(ct);
        string? root = null;
        if (paths != null && project != null)
        {
            var candidate = string.IsNullOrWhiteSpace(project.ProjectBasePath)
                ? paths.WorkspaceRoot(workspace)
                : DocumentPreviewPathPolicy.ResolveWorkspaceRoot(project.ProjectBasePath, new WorkspacePathValidator(paths));
            if (candidate != null && DocumentPreviewPathPolicy.IsRegularPath(candidate, true, out _)) root = candidate;
        }
        return new(paths, workspace, root);
    }

    internal async Task<SourcePreview[]> InspectAsync(ProjectProfile profile, string? boundRoot, CancellationToken ct)
    {
        List<SourcePreview> previews = [];
        foreach (var source in profile.Sources ?? [])
        {
            ct.ThrowIfCancellationRequested();
            var path = source.Path;
            if (source.Archived || path.StartsWith("Docs/90_archive/", StringComparison.OrdinalIgnoreCase))
            {
                previews.Add(new(path, "archived"));
                continue;
            }
            try
            {
                if (root != null && RootId == boundRoot &&
                    DocumentPreviewPathPolicy.TryNormalize(path, out var normalized, out _, out _) &&
                    DocumentPreviewPathPolicy.TryResolveFullPath(root, normalized, out var file) &&
                    DocumentPreviewPathPolicy.IsRegularFile(root, normalized))
                {
                    await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (stream.Length is > 0 and <= DocumentPreviewPathPolicy.MaxContentBytes)
                    {
                        var bytes = new byte[stream.Length];
                        await stream.ReadExactlyAsync(bytes, ct);
                        var revision = Convert.ToHexStringLower(SHA256.HashData(bytes))[..12];
                        previews.Add(ProjectContextPolicy.Preview(path, new UTF8Encoding(false, true).GetString(bytes), revision));
                        continue;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                // A changed or unreadable source never falls back to an earlier revision.
            }
            previews.Add(new(path, "unavailable"));
        }
        return previews.ToArray();
    }

    internal async Task<string> AssembleAsync(PlatformDbContext db, string? task, CancellationToken ct,
        bool includeBody = false)
    {
        var saved = ProjectProfileStore.Read(paths, workspace);
        var sources = await InspectAsync(saved.Profile, saved.RootId, ct);
        var card = !includeBody || task == null ? null : await db.WorkspaceTasks.AsNoTracking()
            .Where(x => x.WorkspaceId == workspace && x.TaskId == task)
            .Select(x => new { x.Description, x.AcceptanceCriteria }).SingleOrDefaultAsync(ct);
        List<string> previous = [], links = [];
        if (task != null)
        {
            var predecessors = await (from edge in db.TaskDependencies
                join item in db.WorkspaceTasks on edge.PredecessorTaskId equals item.TaskId
                where edge.WorkspaceId == workspace && edge.SuccessorTaskId == task && item.WorkspaceId == workspace
                orderby item.TaskId
                select new
                {
                    item.TaskId, item.Title, item.ProgressSummary,
                    Delivery = (from post in db.TaskComments
                        join detail in db.TaskPostDetails on post.CommentId equals detail.CommentId
                        where post.WorkspaceId == workspace && post.TaskId == item.TaskId && detail.Deliverable
                        orderby post.Id descending select post.Content).FirstOrDefault()
                }).Take(8).ToListAsync(ct);
            previous.AddRange(predecessors.Select(x => $"{x.TaskId} {x.Title} · {x.Delivery ?? x.ProgressSummary ?? "暂无交付记录"}"));
            if (RootId != null && await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS Value FROM sqlite_master WHERE name='task_github_issues' AND type='table'
                """).SingleAsync(ct) == 1)
            {
                links = await db.Database.SqlQuery<string>($"""
                    SELECT repository || ' ' || item_kind || ' #' || issue_number AS Value FROM task_github_issues
                    WHERE workspace_id={workspace} AND root_id={RootId} AND task_id={task}
                    ORDER BY repository, item_kind, issue_number LIMIT 12
                    """).ToListAsync(ct);
            }
        }
        return ProjectContextPolicy.Assemble(saved.Profile, sources, card?.Description, card?.AcceptanceCriteria, previous, links);
    }
}
