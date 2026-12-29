namespace PuddingGit;

public sealed record GitLifecycleRegistration(string Task, string Agent, string Purpose);

public sealed partial class GitWriteProcess
{
    private static string IsoUtcNow() => DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss+00:00");

    private async Task ExecuteInProjectAsync(string[] args, CancellationToken ct, bool worktree = true)
    {
        var output = await RestrictedProcess.RunAsync("git", _repository.Project, worktree ? _worktreeLimits : _limits,
            info => GitProcess.Configure(info, args, write: true), ct);
        Require(!output.Truncated, "git_output_limit");
        Require(output.Exit == 0, "git_write_failed");
    }

    private async Task<T> LockedProjectAsync<T>(Func<GitRepository, Task<T>> action, CancellationToken ct)
    {
        try
        {
            using var held = await GitLifecycleLock.AcquireAsync(_repository, ct);
            var repo = await GitRepository.OpenAsync(_repository.Project, _repository.Project, _limits, ct)
                ?? throw new GitWriteException("invalid_worktree");
            return await action(repo);
        }
        catch (GitWriteException) { throw; }
        catch (GitReadException ex) { throw new GitWriteException(ex.Code); }
        catch (TimeoutException) { throw new GitWriteException("git_timeout"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GitWriteException("git_write_failed");
        }
    }

    private static string NormalizeDirectory(string directory)
    {
        Require(!string.IsNullOrWhiteSpace(directory) && directory.Length <= 2048 &&
            !directory.Any(char.IsControl) && Path.IsPathFullyQualified(directory));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    }

    private static void ValidateRegistration(GitLifecycleRegistration registration)
    {
        static bool ValidField(string? value) =>
            !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl);
        Require(registration != null && ValidField(registration.Task) &&
            ValidField(registration.Agent) && ValidField(registration.Purpose));
    }

    private static bool HasLinkedAncestor(string path)
    {
        for (string? current = Path.GetDirectoryName(path); current != null; current = Path.GetDirectoryName(current))
        {
            if (Path.Exists(current)) return GitRepository.Linked(current);
        }
        return false;
    }

    public Task<GitWorktree> AddWorktreeAsync(string directory, string branch, bool createBranch = false,
        string? startPoint = null, GitLifecycleRegistration? lifecycle = null, CancellationToken ct = default) =>
        LockedProjectAsync(async repo =>
        {
            var target = NormalizeDirectory(directory);
            Require(GitArguments.Branch(branch));
            if (lifecycle != null) ValidateRegistration(lifecycle);
            Require(!Path.Exists(target), "worktree_path_exists");
            Require(!HasLinkedAncestor(target), "invalid_worktree");

            var common = Path.Combine(repo.Project, ".git");
            var inventory = await InventoryAsync(repo, ct);
            Require(!GitRepository.IsSameOrChildPath(common, target) &&
                !inventory.Any(t => GitRepository.IsSameOrChildPath(t.Directory, target) ||
                    GitRepository.IsSameOrChildPath(target, t.Directory)), "invalid_worktree");

            bool exists = await BranchExistsAsync(repo, branch, ct);
            if (createBranch)
            {
                Require(!exists, "branch_already_exists");
                var start = startPoint == null ? await repo.HeadAsync(ct) : await StartAsync(repo, startPoint, ct);
                Require(start != null, "git_commit_unavailable");
                await ExecuteInProjectAsync(["worktree", "add", "-b", branch, "--", target, start!], ct);
            }
            else
            {
                Require(exists, "branch_not_found");
                Require(!inventory.Any(t => t.Branch == branch), "branch_checked_out_in_other_worktree");
                await ExecuteInProjectAsync(["worktree", "add", "--", target, branch], ct);
            }

            if (lifecycle != null)
            {
                var linked = await GitRepository.OpenAsync(repo.Project, target, _limits, ct)
                    ?? throw new GitWriteException("invalid_worktree");
                string now = IsoUtcNow();
                var record = new GitLifecycle(target, branch, lifecycle.Task, lifecycle.Agent, lifecycle.Purpose,
                    "active", now, now);
                await linked.StoreLifecycleAsync(record, ct);
            }

            var updated = await InventoryAsync(repo, ct);
            return updated.SingleOrDefault(t => GitRepository.SamePath(t.Directory, target))
                ?? throw new GitWriteException("invalid_worktree");
        }, ct);

    public Task<GitLifecycle> WriteLifecycleAsync(string directory, GitLifecycleRegistration registration,
        CancellationToken ct = default) => LockedProjectAsync(async repo =>
    {
        var target = NormalizeDirectory(directory);
        ValidateRegistration(registration);
        var inventory = await InventoryAsync(repo, ct);
        var tree = inventory.SingleOrDefault(t => GitRepository.SamePath(t.Directory, target))
            ?? throw new GitWriteException("invalid_worktree");
        Require(!tree.Main && !tree.Locked && !tree.Detached && !string.IsNullOrEmpty(tree.Branch), "worktree_protected");
        Require(!tree.Prunable && !tree.Bare, "invalid_worktree");

        var linked = await GitRepository.OpenAsync(repo.Project, target, _limits, ct)
            ?? throw new GitWriteException("invalid_worktree");
        var existing = await linked.ReadLifecycleAsync(ct);
        if (existing != null)
            Require(existing.Task == registration.Task && existing.Agent == registration.Agent, "worktree_occupied");

        string now = IsoUtcNow();
        var record = new GitLifecycle(target, tree.Branch!, registration.Task, registration.Agent,
            registration.Purpose, "active", existing?.Created ?? now, now);
        await linked.StoreLifecycleAsync(record, ct);
        return record;
    }, ct);

    public Task<GitLifecycle> FinishLifecycleAsync(string directory, bool accepted = false,
        CancellationToken ct = default) => LockedProjectAsync(async repo =>
    {
        var target = NormalizeDirectory(directory);
        var inventory = await InventoryAsync(repo, ct);
        var tree = inventory.SingleOrDefault(t => GitRepository.SamePath(t.Directory, target))
            ?? throw new GitWriteException("invalid_worktree");
        Require(!tree.Main && !tree.Locked && !tree.Detached && !string.IsNullOrEmpty(tree.Branch), "worktree_protected");
        Require(!tree.Prunable && !tree.Bare, "invalid_worktree");

        var linked = await GitRepository.OpenAsync(repo.Project, target, _limits, ct)
            ?? throw new GitWriteException("invalid_worktree");
        var existing = await linked.ReadLifecycleAsync(ct) ?? throw new GitWriteException("invalid_lifecycle");

        string now = IsoUtcNow();
        var record = existing with
        {
            State = accepted ? "accepted" : "released",
            Used = now,
            Finished = now,
            Head = tree.Head,
            Activity = linked.Activity()
        };
        await linked.StoreLifecycleAsync(record, ct);
        return record;
    }, ct);

    public Task RemoveWorktreeAsync(string directory, bool includeBuildOutputs = false,
        IReadOnlyList<string>? protectedDirectories = null, CancellationToken ct = default) =>
        LockedProjectAsync(async repo =>
        {
            var target = NormalizeDirectory(directory);
            var inventory = await InventoryAsync(repo, ct);
            var tree = inventory.SingleOrDefault(t => GitRepository.SamePath(t.Directory, target))
                ?? throw new GitWriteException("invalid_worktree");
            Require(!tree.Main && !GitRepository.SamePath(target, repo.Project), "worktree_protected");
            Require(!tree.Locked, "worktree_protected");
            Require(!tree.Prunable && !tree.Bare, "invalid_worktree");

            Require(!GitRepository.IsSameOrChildPath(target, Environment.CurrentDirectory) &&
                !GitRepository.IsSameOrChildPath(target, AppContext.BaseDirectory), "worktree_protected");
            if (protectedDirectories != null)
            {
                foreach (var dir in protectedDirectories)
                {
                    if (!string.IsNullOrWhiteSpace(dir) && Path.IsPathFullyQualified(dir) &&
                        GitRepository.IsSameOrChildPath(target, Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir))))
                        throw new GitWriteException("worktree_protected");
                }
            }
            Require(!inventory.Any(other => !GitRepository.SamePath(other.Directory, target) &&
                GitRepository.IsSameOrChildPath(target, other.Directory)), "worktree_protected");

            var linked = await GitRepository.OpenAsync(repo.Project, target, _limits, ct)
                ?? throw new GitWriteException("invalid_worktree");
            Require(!Path.Exists(Path.Combine(linked.Admin, "index.lock")), "repo_busy_locked");
            var inspection = await linked.InspectWorktreeAsync(includeBuildOutputs, estimateSize: false, ct);
            Require(!inspection.HasBusyOperation, "conflict");
            Require(!inspection.Dirty, "worktree_dirty");
            Require(!inspection.HasDisallowedIgnored && !inspection.HasHiddenIndexEntries &&
                !inspection.HasNestedRepository, "worktree_protected");

            // Never use --force and never delete the branch.
            await ExecuteInProjectAsync(["worktree", "remove", "--", target], ct);
            return true;
        }, ct);
}
