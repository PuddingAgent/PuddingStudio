using System.Threading.RateLimiting;
using PuddingGit;

namespace PuddingPlatform.Services;

// Only server-issued identifiers, counts and commit IDs belong in this event. Never log the request body.
internal sealed class GitWriteAudit
{
    internal string? RootId { get; set; }
    internal string? WorktreeId { get; set; }
    internal string TargetSummary { get; set; } = "repository";
    internal string? BeforeRef { get; set; }
    internal string? AfterRef { get; set; }
}

internal enum BranchOperation { Create, Switch, Delete }
internal enum RemoteOperation { Create, Update, Delete }

internal sealed record GitWriteResult(GitStatus? Status, GitCommitResult? Commit);

/// <summary>Serialize host-side checks and snapshots too. GitWriteProcess itself owns the cross-process lifecycle lock.</summary>
internal sealed class WorkspaceGitWriter(WorkspaceGitReader reader, GitWorkspace ws, string actor, string root,
    GitRepository repo, GitStatus before, GitWriteAudit audit)
{
    // PartitionedRateLimiter retires idle partitions. All linked worktrees use the authorized project root.
    private static readonly PartitionedRateLimiter<string> Writes = PartitionedRateLimiter.Create<string, string>(
        project => RateLimitPartition.GetConcurrencyLimiter(project, _ => new ConcurrencyLimiterOptions
        {
            PermitLimit = 1, QueueLimit = 32, QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        }), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly GitWriteProcess _git = new(repo, ws.Visible);
    private GitCommitResult? _commit;

    internal static async Task<GitWriteResult> ExecuteAsync(WorkspaceGitReader reader, GitWorkspace ws, string actor,
        string? worktreeId, bool manage, GitWriteAudit audit, Func<WorkspaceGitWriter, CancellationToken, Task> change,
        CancellationToken request)
    {
        audit.RootId = ws.RootId;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(request);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        try
        {
            using var lease = await Writes.AcquireAsync(ws.Project, 1, ct);
            if (!lease.IsAcquired) throw new GitWriteException("repo_busy_locked");

            // A queued request may have lost its role, project or task lease while waiting.
            var current = await reader.AuthorizeAsync(ws.Id, actor, ct);
            if (current == null || !(manage ? current.CanManage : current.CanWrite))
                throw new GitWriteException(manage ? "git_manage_denied" : "git_write_denied");
            if (current.RootId != ws.RootId) throw new GitWriteException("invalid_worktree");
            var repo = await GitRepository.OpenAsync(current.Project, ct: ct)
                ?? throw new GitWriteException("invalid_worktree");
            var root = current.Project;
            if (worktreeId != null)
            {
                var tree = await reader.SelectCheckoutAsync(current, repo, worktreeId, ct)
                    ?? throw new GitWriteException("invalid_worktree");
                audit.WorktreeId = tree.WorktreeId;
                if (tree.Occupied) throw new GitWriteException("worktree_occupied");
                root = tree.Directory;
                repo = await GitRepository.OpenAsync(current.Project, root, ct: ct)
                    ?? throw new GitWriteException("invalid_worktree");
            }

            var before = await repo.StatusAsync(ct);
            audit.BeforeRef = before.Head;
            var writer = new WorkspaceGitWriter(reader, current, actor, root, repo, before, audit);
            try { await change(writer, ct); }
            finally { WorkspaceGitWorktreeService.InvalidateLists(current.Project); }
            audit.AfterRef = writer._commit?.Commit ?? before.Head;
            // A refresh failure must not invite a retry of an already completed mutation.
            try
            {
                var after = await repo.StatusAsync(ct);
                audit.AfterRef = after.Head;
                return new(after, writer._commit);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or TimeoutException)
            {
                return new(null, writer._commit);
            }
        }
        catch (OperationCanceledException) when (!request.IsCancellationRequested)
        {
            throw new GitWriteException("git_timeout");
        }
    }

    private bool WritablePath(string path)
    {
        if (!ws.Visible(path)) return false;
        var full = Path.Combine(root, path);
        // Allow deleted tracked files, but never traverse links or stage a second link to a hidden file.
        if (!DocumentPreviewPathPolicy.IsRegularPath(full, false, out var missing)) return missing;
        using var file = File.OpenRead(full);
        return DeliverablePathResolver.IsExpectedFile(file.SafeFileHandle, Path.GetFullPath(full));
    }

    internal Task StageAsync(string[]? paths, bool all, bool stage, CancellationToken ct)
    {
        if (all || paths is not { Length: > 0 and <= 200 } || !paths.All(WritablePath))
            throw new GitWriteException("invalid_git_argument");
        audit.TargetSummary = $"files={paths.Length}";
        return stage ? _git.StageAsync(paths, ct) : _git.UnstageAsync(paths, ct);
    }

    internal async Task CommitAsync(string? message, CancellationToken ct)
    {
        // A user may have staged files outside this API. Never implicitly commit a hidden file or rename.
        if (before.Truncated) throw new GitWriteException("worktree_dirty");
        var staged = before.Changes.Where(c => c.Index is not ("." or "?")).ToArray();
        foreach (var file in staged)
        {
            ct.ThrowIfCancellationRequested();
            if (!WritablePath(file.Path) || file.OriginalPath != null && !ws.Visible(file.OriginalPath))
                throw new GitWriteException("invalid_git_argument");
        }
        audit.TargetSummary = $"files={staged.Length}";
        var author = await reader.CommitAuthorAsync(actor, ct);
        _commit = await _git.CommitAsync(message ?? "", author.Name, author.Email, ct);
    }

    internal async Task BranchAsync(BranchOperation operation, string? name, CancellationToken ct,
        string? startPoint = null, bool checkout = false)
    {
        audit.TargetSummary = "branch";
        if (string.IsNullOrWhiteSpace(name)) throw new GitWriteException("invalid_branch_name");
        try
        {
            if (operation == BranchOperation.Switch || checkout && startPoint != null)
                await CheckManagedCheckoutAsync(startPoint ?? name, ct);

            await (operation switch
            {
                BranchOperation.Create => _git.AddBranchAsync(name, startPoint, checkout, ct),
                BranchOperation.Switch => _git.SwitchBranchAsync(name, ct),
                BranchOperation.Delete => _git.DeleteBranchAsync(name, ct),
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            });
            audit.TargetSummary = "branch=" + GitHubReader.Redact(name);
        }
        catch (GitWriteException ex) when (ex.Code == "invalid_git_argument")
        {
            throw new GitWriteException("invalid_branch_name");
        }
        catch (ArgumentException) { throw new GitWriteException("invalid_branch_name"); }
    }

    // Checking out an existing commit also writes files. Protect the managed agents directory
    // even when the change came from outside this API (including a rename out of that directory).
    private async Task CheckManagedCheckoutAsync(string target, CancellationToken ct)
    {
        if (!ws.Managed || before.Head == null) return;
        static bool Protected(string? path) => path != null &&
            path.Split('/')[0].Equals("agents", StringComparison.OrdinalIgnoreCase);
        var head = await repo.ResolveBranchAsync(target, ct);
        if (before.Head == head) return;
        for (int offset = 0; ; offset += 200)
        {
            var files = await repo.DiffFilesAsync("range", before.Head, head, offset, 200, ct);
            if (files.Truncated || files.Items.Any(f => Protected(f.Path) || Protected(f.OriginalPath)))
                throw new GitWriteException("worktree_protected");
            if (!files.HasMore) return;
        }
    }

    internal async Task RemoteAsync(RemoteOperation operation, string? name, CancellationToken ct,
        string? url = null, string? pushUrl = null)
    {
        audit.TargetSummary = "remote";
        if (string.IsNullOrWhiteSpace(name)) throw new GitWriteException("invalid_git_argument");
        await (operation switch
        {
            RemoteOperation.Create => _git.AddRemoteAsync(name, url ?? "", pushUrl, ct),
            RemoteOperation.Update => _git.SetRemoteUrlAsync(name, url ?? "", pushUrl, ct),
            RemoteOperation.Delete => _git.RemoveRemoteAsync(name, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        });
        audit.TargetSummary = "remote=" + GitHubReader.Redact(name);
    }
}
