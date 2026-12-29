namespace PuddingGit;

public sealed class GitWriteException(string code) : IOException(code)
{
    public string Code { get; } = code;
}

public sealed record GitCommitResult(string Commit, string ShortCommit, string? Branch, string Subject);

/// <summary>Closed set of local operations. Project, visibility policy and author identity come from the host.</summary>
public sealed partial class GitWriteProcess
{
    private readonly GitRepository _repository;
    private readonly Func<string, bool> _visible;
    private readonly GitReadLimits _limits;
    private readonly GitReadLimits _worktreeLimits;

    public GitWriteProcess(GitRepository repository, Func<string, bool>? visible = null,
        GitReadLimits? limits = null, GitReadLimits? worktreeLimits = null)
    {
        _repository = repository;
        _visible = visible ?? GitArguments.RelativeFile;
        _limits = limits ?? new(TimeSpan.FromSeconds(15), 256 * 1024);
        _worktreeLimits = worktreeLimits ?? new(TimeSpan.FromSeconds(60), 512 * 1024);
    }

    private static void Require(bool condition, string code = "invalid_git_argument")
    {
        if (!condition) throw new GitWriteException(code);
    }

    private async Task ExecuteAsync(string[] args, CancellationToken ct, string? input = null, bool worktree = false)
    {
        var output = await RestrictedProcess.RunAsync("git", _repository.Root, worktree ? _worktreeLimits : _limits,
            info => GitProcess.Configure(info, args, write: true), ct, input);
        Require(!output.Truncated, "git_output_limit");
        Require(output.Exit == 0, "git_write_failed");
    }

    private static async Task<GitStatus> CheckStateAsync(GitRepository repo, CancellationToken ct)
    {
        Require(!Path.Exists(Path.Combine(repo.Admin, "index.lock")), "repo_busy_locked");
        foreach (var marker in new[] { "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "BISECT_START",
            "rebase-merge", "rebase-apply", "sequencer" })
            Require(!Path.Exists(Path.Combine(repo.Admin, marker)), "conflict");
        var status = await repo.StatusAsync(ct);
        Require(!status.Changes.Any(change => change.Index + change.WorkingTree is
            "DD" or "AU" or "UD" or "UA" or "DU" or "AA" or "UU"), "conflict");
        Require(!status.Truncated, "worktree_dirty");
        return status;
    }

    private async Task<T> LockedAsync<T>(Func<GitRepository, GitStatus, Task<T>> action, CancellationToken ct)
    {
        try
        {
            using var held = await GitLifecycleLock.AcquireAsync(_repository, ct);
            var repo = await GitRepository.OpenAsync(_repository.Project, _repository.Root, _limits, ct)
                ?? throw new GitWriteException("invalid_worktree");
            Require(GitRepository.SamePath(repo.Admin, _repository.Admin), "invalid_worktree");
            var status = await CheckStateAsync(repo, ct);
            return await action(repo, status);
        }
        catch (GitWriteException) { throw; }
        catch (GitReadException ex) { throw new GitWriteException(ex.Code); }
        catch (TimeoutException) { throw new GitWriteException("git_timeout"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GitWriteException("git_write_failed");
        }
    }

    private Task LockedAsync(Func<GitRepository, GitStatus, Task> action, CancellationToken ct) =>
        LockedAsync(async (repo, status) => { await action(repo, status); return true; }, ct);

    public Task StageAsync(IReadOnlyList<string> paths, CancellationToken ct = default) => StageAsync(paths, true, ct);
    public Task UnstageAsync(IReadOnlyList<string> paths, CancellationToken ct = default) => StageAsync(paths, false, ct);

    private async Task StageAsync(IReadOnlyList<string> paths, bool stage, CancellationToken ct)
    {
        Require(paths is { Count: > 0 and <= 200 });
        var files = paths.ToArray();
        Require(files.All(p => GitArguments.RelativeFile(p) && _visible(p)));
        await LockedAsync(async (repo, status) =>
        {
            Require(files.All(path => GitArguments.LocalFile(repo.Root, path)));
            var entries = await repo.ReadAsync(ct, ["ls-files", "--stage", "-z", "--", .. files]);
            Require(!entries.Truncated);
            foreach (var entry in entries.Text.Split('\0').SkipLast(1))
            {
                // Also reject deleted directories, symlinks and gitlinks from the index.
                Require(!entry.StartsWith("160000 ") && !entry.StartsWith("120000 ") &&
                    files.Contains(entry[(entry.IndexOf('\t') + 1)..], StringComparer.Ordinal));
            }
            string[] command = stage ? ["add"] : status.Head == null ? ["rm", "--cached", "--quiet"] :
                ["restore", "--staged"];
            await ExecuteAsync([.. command, "--", .. files], ct);
        }, ct);
    }

    public Task<GitCommitResult> CommitAsync(string message, string authorName, string authorEmail,
        CancellationToken ct = default) => LockedAsync(async (repo, status) =>
    {
        static bool Identity(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 254 &&
            !value.Any(char.IsControl) && value.IndexOfAny(['<', '>']) < 0;
        Require(!string.IsNullOrWhiteSpace(message) && message.Length <= 4000 && !message.Contains('\0') &&
            Identity(authorName) && Identity(authorEmail) && authorEmail.Contains('@') && !authorEmail.Any(char.IsWhiteSpace));
        Require(status.Changes.Any(c => c.Index is not ("." or "?")), "nothing_staged");
        await ExecuteAsync(["-c", "user.name=" + authorName, "-c", "user.email=" + authorEmail,
            "commit", "--quiet", "--no-gpg-sign", "--cleanup=whitespace", "--file=-"], ct, message);
        var current = (await repo.HistoryAsync(0, 1, ct: ct)).Items.Single();
        return new GitCommitResult(current.Commit, current.Commit[..8], status.Branch, current.Subject);
    }, ct);

    private static async Task<IReadOnlyList<GitWorktree>> InventoryAsync(GitRepository repo, CancellationToken ct)
    {
        var list = await repo.AllWorktreesAsync(ct);
        Require(!list.Truncated && list.Items.Any(t => t.Main), "invalid_worktree");
        return list.Items;
    }

    private static async Task<bool> BranchExistsAsync(GitRepository repo, string name, CancellationToken ct)
    {
        Require(GitArguments.Branch(name));
        var branches = await repo.BranchesAsync(ct);
        Require(!branches.Truncated, "git_output_limit");
        return branches.Items.Any(t => t.Name == name);
    }

    public Task AddBranchAsync(string name, string? startPoint = null, bool checkout = false,
        CancellationToken ct = default) => LockedAsync(async (repo, status) =>
    {
        Require(!await BranchExistsAsync(repo, name, ct), "branch_already_exists");
        if (checkout) Require(status.Changes.Count == 0, "worktree_dirty");
        var start = startPoint == null ? status.Head : await StartAsync(repo, startPoint, ct);
        Require(start != null, "git_commit_unavailable");
        await ExecuteAsync(checkout ? ["switch", "--no-guess", "-c", name, start!] :
            ["branch", "--", name, start!], ct);
    }, ct);

    private static async Task<string> StartAsync(GitRepository repo, string value, CancellationToken ct)
    {
        Require(GitRepository.IsCommitId(value) || GitArguments.Branch(value));
        return await repo.ResolveStartAsync(value, ct);
    }

    public Task SwitchBranchAsync(string name, CancellationToken ct = default) => LockedAsync(async (repo, status) =>
    {
        Require(await BranchExistsAsync(repo, name, ct), "branch_not_found");
        Require(status.Changes.Count == 0, "worktree_dirty");
        if (name == status.Branch) return;
        Require(!(await InventoryAsync(repo, ct)).Any(t => t.Branch == name), "branch_checked_out_in_other_worktree");
        await ExecuteAsync(["switch", "--no-guess", "--no-overwrite-ignore", "--", name], ct);
    }, ct);

    public Task DeleteBranchAsync(string name, CancellationToken ct = default) => LockedAsync(async (repo, status) =>
    {
        Require(await BranchExistsAsync(repo, name, ct), "branch_not_found");
        Require(name is not ("master" or "main") && name != status.Branch, "branch_protected");
        Require(!(await InventoryAsync(repo, ct)).Any(t => t.Branch == name), "branch_checked_out_in_other_worktree");
        await ExecuteAsync(["branch", "-d", "--", name], ct);
    }, ct);

    public Task AddRemoteAsync(string name, string url, string? pushUrl = null, CancellationToken ct = default) =>
        RemoteAsync("add", name, url, pushUrl, ct);

    public Task SetRemoteUrlAsync(string name, string url, string? pushUrl = null, CancellationToken ct = default) =>
        RemoteAsync("set-url", name, url, pushUrl, ct);

    public Task RemoveRemoteAsync(string name, CancellationToken ct = default) => RemoteAsync("remove", name, null, null, ct);

    private Task RemoteAsync(string operation, string name, string? url, string? pushUrl, CancellationToken ct) =>
        LockedAsync(async (repo, _) =>
        {
            Require(GitArguments.Remote(name));
            if (operation != "remove")
                Require(GitArguments.Url(url) && (pushUrl == null || GitArguments.Url(pushUrl)), "invalid_remote_url");
            var remotes = await repo.RemotesAsync(ct);
            Require(!remotes.Truncated, "git_output_limit");
            bool exists = remotes.Items.Any(r => r.Name == name);
            Require(operation == "add" ? !exists : exists, exists ? "remote_already_exists" : "remote_not_found");
            await ExecuteAsync(operation == "remove" ? ["remote", "remove", name] :
                ["remote", operation, name, url!], ct);
            if (pushUrl != null) await ExecuteAsync(["remote", "set-url", "--push", name, pushUrl], ct);
        }, ct);
}
