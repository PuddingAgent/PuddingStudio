using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingGit;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services;

internal sealed record GitWorkspace(string Id, string Project, string RootId, bool Managed, bool Physical)
{
    internal bool CanWrite { get; init; }
    internal bool CanManage { get; init; }
    internal bool CanGitHubWrite { get; init; }

    // A patch, task title or commit subject may itself contain a local absolute path.
    private static readonly Regex Absolute = new(
        @"(?:[A-Za-z]:[\\/]|\\\\|(?<![\p{L}\p{N}_.:/\\])/(?!dev/null(?:\s|$))[^\s/]|(?<!:)//(?=\w))[^\r\n]*",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal string Display(string value) => Physical ? value : Absolute.Replace(value, "[路径已隐藏]");
    internal string? PhysicalPath(string root, string path) => Physical
        ? Path.GetFullPath(Path.Combine(root, path)) : null;

    internal bool Visible(string path) => path is { Length: > 0 and <= 1024 } &&
        path.Split('/').All(DeliverablePathResolver.ValidSegment) &&
        !(Managed && path.Split('/')[0].Equals("agents", StringComparison.OrdinalIgnoreCase));
}

internal sealed record GitCheckout(string WorktreeId, string TaskId, string Title, string AssignmentId,
    string? AgentId, string Branch, string? BaseCommit, string Head, bool Occupied, bool Locked, [property: JsonIgnore] string Directory,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorktreePath);

internal sealed record GitDelivery(string DeliveryId, long Revision, string BaseCommit, string HeadCommit, string FrozenAt);

/// <summary>Every read starts with a live account, a workspace grant and an explicit operation grant.</summary>
public sealed class WorkspaceGitReader(PlatformDbContext db, PuddingDataPaths paths, WorkspacePathValidator validator,
    TaskCrewWorktrees trees)
{
    public const string ReadPermission = "ws:git.read";
    public const string WritePermission = "ws:git.write";
    public const string ManagePermission = "ws:git.manage";
    public const string PhysicalPermission = "ws:files.physical_path.view";

    internal async Task<GitWorkspace?> AuthorizeAsync(string workspaceId, string actor, CancellationToken ct)
    {
        if (!DeliverablePathResolver.ValidSegment(workspaceId)) return null;
        var type = await WorkspaceAccessQuery.FindUserTypeAsync(db, workspaceId, actor, WorkspaceAccessPolicy.ReadOnly, ct);
        if (type == null) return null;
        var level = await WorkspaceAccessQuery.GetEffectiveAccessAsync(db, workspaceId, actor, ct);
        bool read = type == UserType.Admin, physical = read, write = read, manage = read, githubWrite = read;
        if (!read)
        {
            var permissions = await db.AppUserRoles.AsNoTracking()
                .Where(r => r.User.UserId == actor && r.User.IsEnabled).Select(r => r.Role.PermissionsJson).ToListAsync(ct);
            foreach (var json in permissions)
            {
                try
                {
                    var codes = JsonSerializer.Deserialize<string[]>(json) ?? [];
                    read |= codes.Contains(ReadPermission);
                    physical |= codes.Contains(PhysicalPermission);
                    write |= codes.Contains(WritePermission);
                    manage |= codes.Contains(ManagePermission);
                    githubWrite |= codes.Contains("ws:github.write");
                }
                catch (JsonException) { } // Invalid role data grants nothing.
            }
        }
        if (!read) return null;
        var workspace = await WorkspaceAccessQuery.FilterAccessibleWorkspaces(db, actor)
            .Where(w => w.WorkspaceId == workspaceId && w.IsEnabled)
            .Select(w => new { w.WorkspaceId, w.ProjectBasePath }).SingleOrDefaultAsync(ct);
        if (workspace == null) return null;
        var managed = string.IsNullOrWhiteSpace(workspace.ProjectBasePath);
        var root = managed ? paths.WorkspaceRoot(workspace.WorkspaceId)
            : DocumentPreviewPathPolicy.ResolveWorkspaceRoot(workspace.ProjectBasePath, validator);
        if (root == null || !DocumentPreviewPathPolicy.IsRegularPath(root, true, out _))
            throw new DirectoryNotFoundException();
        return new(workspaceId, root, WorkspaceFileBrowserFactory.ComputeRootId(workspaceId, root), managed, physical)
        {
            CanWrite = write && level >= WorkspaceAccessPolicy.Write,
            CanManage = manage && level >= WorkspaceAccessPolicy.Manage,
            CanGitHubWrite = githubWrite && level >= WorkspaceAccessPolicy.Write
        };
    }

    internal async Task<(string Name, string Email)> CommitAuthorAsync(string actor, CancellationToken ct)
    {
        var user = await db.AppUsers.AsNoTracking().Where(u => u.UserId == actor && u.IsEnabled)
            .Select(u => new { u.Id, u.Username, u.DisplayName }).SingleAsync(ct);
        var name = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName;
        return (name, $"user-{user.Id}@users.pudding.invalid");
    }

    internal async Task<GitCheckout?> SelectCheckoutAsync(GitWorkspace ws, GitRepository project,
        string worktreeId, CancellationToken ct)
    {
        var matches = (await CheckoutsAsync(ws, project, ct)).Items.Where(t => t.WorktreeId == worktreeId).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private sealed record Owner(string TaskId, string Title, string AssignmentId, string? AgentId, bool Occupied,
        string? StageKind = null);

    internal async Task<GitList<GitCheckout>> CheckoutsAsync(GitWorkspace ws, GitRepository repo, CancellationToken ct)
    {
        var registry = await repo.WorktreesAsync(ct);
        var branches = registry.Items.Where(t => t.Branch != null).ToLookup(t => t.Branch!);
        var owners = await (from a in db.TaskAssignmentAttempts.AsNoTracking()
            join t in db.WorkspaceTasks on a.TaskId equals t.TaskId
            where a.WorkspaceId == ws.Id && t.WorkspaceId == ws.Id
            select new Owner(t.TaskId, t.Title, a.AttemptId, a.AgentId,
                t.ActiveAssignmentId == a.AttemptId && a.ReleasedAtUtc == null, null)).ToListAsync(ct);
        owners.AddRange(await db.Database.SqlQuery<Owner>($"""
            SELECT t.task_id TaskId, t.title Title, s.id AssignmentId, s.agent AgentId,
                s.state='running' Occupied, s.kind StageKind
            FROM task_stages s JOIN workspace_tasks t ON s.task=t.task_id AND s.ws=t.workspace_id
            WHERE s.ws={ws.Id} AND s.kind IN ('implement','research','plan')
            """).ToListAsync(ct));

        List<GitCheckout> result = [];
        foreach (var owner in owners)
        {
            ct.ThrowIfCancellationRequested();
            var branch = TaskCrewWorktrees.BuildTaskBranchName(owner.TaskId, owner.AssignmentId);
            if (!branches.Contains(branch)) continue;
            string[] keys = owner.StageKind switch
            {
                "implement" => ["stage:" + owner.TaskId],
                not null => ["stage:" + owner.TaskId + ":" + owner.AssignmentId],
                _ => [TaskCrewWorktrees.OwnerKey(false, owner.AgentId!, owner.TaskId, owner.AssignmentId),
                      TaskCrewWorktrees.OwnerKey(true, owner.AgentId!, owner.TaskId, owner.AssignmentId)]
            };
            foreach (var key in keys)
            foreach (var lease in await trees.ReadLeasesAsync(ws.Id, key, ct))
            {
                if (lease.GitBranchName != branch || lease.DegradedToFallback ||
                    !TaskStageCheckBinding.SamePath(ws.Project, lease.GitRepositoryRoot)) continue;
                var root = lease.WorkingDirectoryPath;
                var registered = branches[branch].FirstOrDefault(t => TaskStageCheckBinding.SamePath(t.Directory, root));
                if (registered == null || !MatchesRegistry(ws.Project, root))
                    continue;
                var id = WorkspaceFileBrowserFactory.ComputeRootId(ws.Id, ws.RootId + "\0" + lease.LeaseId);
                result.Add(new(id, owner.TaskId, ws.Display(owner.Title), owner.AssignmentId,
                    owner.AgentId, branch, lease.BaseCommitSha, registered.Head, owner.Occupied, registered.Locked,
                    root, ws.Physical ? root : null));
            }
        }
        return new(result, registry.Truncated);
    }

    // The registry is read from the project. Only trust its pointer if the leased checkout points back.
    // A managed checkout is under RuntimeRoot, so the general project-directory allowlist cannot be used here.
    private static bool MatchesRegistry(string project, string root)
    {
        static string? Pointer(string path)
        {
            if (!DocumentPreviewPathPolicy.IsRegularPath(path, false, out _)) return null;
            using var stream = File.OpenRead(path);
            var length = stream.Length;
            if (length is <= 0 or > 4096 || !DeliverablePathResolver.IsExpectedFile(stream.SafeFileHandle, path))
                return null;
            byte[] bytes = new byte[length];
            stream.ReadExactly(bytes);
            return new UTF8Encoding(false, true).GetString(bytes).TrimEnd('\r', '\n');
        }

        try
        {
            string marker = Path.Combine(root, ".git");
            var line = Pointer(marker);
            if (line == null || !line.StartsWith("gitdir: ", StringComparison.Ordinal)) return false;
            var entry = line[8..];
            if (!TaskStageCheckBinding.ValidPath(entry) ||
                !TaskStageCheckBinding.SamePath(Path.GetDirectoryName(entry), Path.Combine(project, ".git", "worktrees")))
                return false;
            return TaskStageCheckBinding.SamePath(Pointer(Path.Combine(Path.GetFullPath(entry), "gitdir")), marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    // Git diff omits untracked files. Read a single listed file via a verified handle, never git add or --no-index.
    internal static async Task<GitDiff?> UntrackedAsync(GitRepository repo, string root, string path, CancellationToken ct)
    {
        if (!(await repo.StatusAsync(ct)).Changes.Any(c => c.Index == "?" && c.Path == path) ||
            !DocumentPreviewPathPolicy.TryResolveFullPath(root, path, out var full) ||
            !DocumentPreviewPathPolicy.IsRegularPath(full, false, out _)) return null;
        await using var stream = File.OpenRead(full);
        if (!DeliverablePathResolver.IsExpectedFile(stream.SafeFileHandle, full)) return null;

        GitDiff Result(string patch, bool truncated = false) => new("untracked", null, null, [path], patch, truncated)
            { FileStatus = "?" };
        const int limit = 2 * 1024 * 1024;
        var length = stream.Length;
        if (length > limit) return Result("", true);
        byte[] bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, ct);
        string text;
        try { text = DeliverablePreview.DecodeText(bytes); }
        catch (DecoderFallbackException) { return Result($"Binary files /dev/null and b/{path} differ\n") with { Binary = true }; }
        if (text.Length == 0) return Result("");
        bool newline = text.EndsWith('\n');
        var lines = text.Count(c => c == '\n') + (newline ? 0 : 1);
        var body = (newline ? text[..^1] : text).Replace("\n", "\n+");
        var patch = $"--- /dev/null\n+++ b/{path}\n@@ -0,0 +1,{lines} @@\n+{body}\n" +
            (newline ? "" : "\\ No newline at end of file\n");
        return Encoding.UTF8.GetByteCount(patch) > limit ? Result("", true) : Result(patch);
    }

    // Project only immutable, scoped gate records. A post, branch, or live checkout cannot select the commit pair.
    internal async Task<List<GitDelivery>> DeliveriesAsync(GitWorkspace ws, string taskId, CancellationToken ct,
        string? deliveryId = null, string? previousId = null) =>
        await db.Database.SqlQuery<GitDelivery>($"""
            SELECT g.gate_run_id DeliveryId, g.delivery_revision Revision,
                json_extract(s.frozen,'$.policy.baseCommit') BaseCommit, json_extract(s.frozen,'$.commit') HeadCommit,
                s.frozen_at FrozenAt
            FROM gate_runs g JOIN gate_task_snapshots s ON g.gate_run_id=s.run_id
            JOIN workspace_tasks t ON t.task_id=g.target_id AND t.workspace_id=g.workspace_id
            WHERE g.workspace_id={ws.Id} AND g.target_id={taskId} AND g.target_kind='task' AND g.action='complete'
              AND json_extract(s.frozen,'$.policy.workspaceId')={ws.Id} AND json_extract(s.frozen,'$.policy.taskId')={taskId}
              AND ({deliveryId} IS NULL OR g.gate_run_id={deliveryId} OR g.gate_run_id={previousId})
            ORDER BY g.delivery_revision DESC, s.frozen_at DESC LIMIT 100
            """).ToListAsync(ct);

    internal async Task<GitDiff?> FrozenAsync(GitWorkspace ws, string taskId, string deliveryId,
        string? previousDeliveryId, GitRepository repo, CancellationToken ct)
    {
        var deliveries = await DeliveriesAsync(ws, taskId, ct, deliveryId, previousDeliveryId);
        var current = deliveries.SingleOrDefault(d => d.DeliveryId == deliveryId);
        if (current == null || !GitRepository.IsCommitId(current.HeadCommit) ||
            !GitRepository.IsCommitId(current.BaseCommit)) return null;
        if (previousDeliveryId != null)
        {
            var previous = deliveries.SingleOrDefault(d => d.DeliveryId == previousDeliveryId && d.Revision < current.Revision);
            if (previous == null) return null;
            return (await repo.DiffAsync("range", previous.HeadCommit, current.HeadCommit, ct: ct))
                with { Kind = "delivery-comparison" };
        }
        var snapshot = await TaskGateQueue.SnapshotAsync(db, current.DeliveryId, ct);
        if (snapshot?.Policy?.WorkspaceId != ws.Id || snapshot.Policy.TaskId != taskId ||
            snapshot.Files == null || snapshot.Diff is not { Length: > 0 and <= 180000 }) return null;
        return new("delivery", current.BaseCommit, current.HeadCommit, snapshot.Files, snapshot.Diff, false);
    }
}
