namespace PuddingGit;

public sealed record GitChange(string Path, string Index, string WorkingTree, string? OriginalPath = null);
public sealed record GitStatus(string? Branch, string? Head, IReadOnlyList<GitChange> Changes, bool Truncated)
{
    public bool Detached { get; init; }
    public string? Upstream { get; init; }
    public int? Ahead { get; init; }
    public int? Behind { get; init; }
    public bool HasConflicts { get; init; }
    public string? OperationInProgress { get; init; }
}
public sealed record GitBranch(string Name, string Commit, bool Current);
public sealed record GitCommit(string Commit, string[] Parents, string Author, string Date, string Subject);
public sealed record GitList<T>(IReadOnlyList<T> Items, bool Truncated, bool HasMore = false);
public sealed record GitDiff(string Kind, string? BaseCommit, string? HeadCommit, string[] Files, string Patch, bool Truncated)
{
    public bool Binary { get; init; }
    public string? FileStatus { get; init; }
    public string? OriginalPath { get; init; }
}

/// <summary>Only exact repository roots. The caller controls the authorized root and any linked checkout.</summary>
public sealed partial class GitRepository
{
    private readonly GitProcess _git;
    internal string Root { get; }
    internal string Project { get; }
    internal string Admin { get; }
    private readonly GitReadLimits _limits;
    private GitRepository(GitProcess git, string project, string root, string admin, GitReadLimits limits) =>
        (_git, Project, Root, Admin, _limits) = (git, project, root, admin, limits);

    public static async Task<GitRepository?> OpenAsync(string project, string? checkout = null,
        GitReadLimits? limits = null, CancellationToken ct = default)
    {
        project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(checkout ?? project));
        string common = Path.Combine(project, ".git");
        if (!Directory.Exists(common) || !Path.Exists(Path.Combine(root, ".git")) ||
            Linked(common) || Linked(Path.Combine(root, ".git"))) return null;
        var admin = ResolveAdmin(common, root);
        if (admin == null) return null;
        limits ??= GitReadLimits.Default;
        var git = new GitProcess(root, limits);
        var probe = await git.RunAsync(ct, "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-common-dir");
        var lines = probe.Text.TrimEnd('\r', '\n').Split('\n');
        if (probe.Exit != 0 || probe.Truncated || lines.Length != 2 ||
            Path.GetRelativePath(root, lines[0].TrimEnd('\r')) != "." ||
            Path.GetRelativePath(common, lines[1]) != ".") return null;
        // Even read-only working-copy commands can invoke repository-local clean filters.
        var filters = await git.RunAsync(ct, "config", "--name-only", "--get-regexp", @"^filter\..*\.(process|clean|smudge)$");
        if (filters.Exit != 1 || filters.Truncated) throw new GitReadException("git_filter_unsupported");
        return new(git, project, root, admin, limits);
    }

    // Read only the actual local origin. No includes, insteadOf rewriting or user-supplied targets.
    public async Task<string?> GitHubOriginAsync(CancellationToken ct = default)
    {
        var raw = await _git.RunAsync(ct, "config", "--local", "--no-includes", "--null", "--get-all", "remote.origin.url");
        if (raw.Exit != 0 || raw.Truncated || !raw.Text.EndsWith('\0')) return null;
        return GitHubName(raw.Text[..^1]);
    }

    private static string? GitHubName(string url)
    {
        foreach (string prefix in new[] { "git@github.com:", "https://github.com/", "ssh://git@github.com/" })
        {
            if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            string name = url[prefix.Length..].ToLowerInvariant();
            if (name.EndsWith('/')) name = name[..^1];
            if (name.EndsWith(".git", StringComparison.Ordinal)) name = name[..^4];
            return GitHubCommand.ValidRepository(name) ? name : null;
        }
        return null;
    }

    internal static bool Linked(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
            if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    internal async Task<GitOutput> ReadAsync(CancellationToken ct, params string[] args)
    {
        var result = await _git.RunAsync(ct, args);
        return result.Exit == 0 || result.Truncated ? result : throw new GitReadException("git_read_failed");
    }

    public async Task<GitStatus> StatusAsync(CancellationToken ct = default)
    {
        var raw = await ReadAsync(ct, "status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all",
            "--ignore-submodules=none", "--find-renames");
        string? branch = null, head = null, upstream = null;
        bool detached = false;
        int? ahead = null, behind = null;
        List<GitChange> changes = [];
        var records = raw.Text.Split('\0');
        // A capped last record may be incomplete. Only consume NUL-terminated fields.
        for (int i = 0; i < records.Length - 1; i++)
        {
            string line = records[i];
            if (line.StartsWith("# branch.oid ")) head = line[13..] is "(initial)" ? null : line[13..];
            else if (line.StartsWith("# branch.head "))
            {
                if (line[14..] is "(detached)") { branch = null; detached = true; }
                else branch = line[14..];
            }
            else if (line.StartsWith("# branch.upstream ")) upstream = line[18..];
            else if (line.StartsWith("# branch.ab "))
            {
                var ab = line[12..].Split(' ');
                if (ab.Length == 2 && int.TryParse(ab[0], out int a) && int.TryParse(ab[1], out int b))
                {
                    ahead = a;
                    behind = Math.Abs(b);
                }
            }
            else if (line.StartsWith("? ")) changes.Add(new(line[2..], "?", "?"));
            else if (line.Length > 0 && line[0] is '1' or '2' or 'u')
            {
                int count = line[0] switch { '1' => 9, '2' => 10, _ => 11 };
                var fields = line.Split(' ', count);
                if (fields.Length != count || (count == 10 && i + 1 >= records.Length - 1)) break;
                changes.Add(new(fields[^1], fields[1][..1], fields[1][1..], count == 10 ? records[++i] : null));
            }
        }
        bool hasConflicts = changes.Any(c => c.Index + c.WorkingTree is "DD" or "AU" or "UD" or "UA" or "DU" or "AA" or "UU");
        return new(branch, head, changes, raw.Truncated)
        {
            Detached = detached,
            Upstream = upstream,
            Ahead = ahead,
            Behind = behind,
            HasConflicts = hasConflicts,
            OperationInProgress = DetectOperationInProgress(Admin)
        };
    }

    internal static string? DetectOperationInProgress(string admin)
    {
        if (Path.Exists(Path.Combine(admin, "MERGE_HEAD"))) return "merge";
        if (Path.Exists(Path.Combine(admin, "rebase-merge")) || Path.Exists(Path.Combine(admin, "rebase-apply"))) return "rebase";
        if (Path.Exists(Path.Combine(admin, "CHERRY_PICK_HEAD"))) return "cherry-pick";
        if (Path.Exists(Path.Combine(admin, "REVERT_HEAD"))) return "revert";
        if (Path.Exists(Path.Combine(admin, "BISECT_START"))) return "bisect";
        if (Path.Exists(Path.Combine(admin, "sequencer"))) return "sequencer";
        return null;
    }

    public async Task<GitList<GitBranch>> BranchesAsync(CancellationToken ct = default)
    {
        var raw = await ReadAsync(ct, "for-each-ref", "--sort=refname",
            "--format=%(refname:strip=2)%00%(objectname)%00%(HEAD)", "refs/heads/");
        var rows = raw.Text.Split('\n').SkipLast(1).Select(s => s.TrimEnd('\r').Split('\0'))
            .Select(f => new GitBranch(f[0], f[1], f[2] == "*")).ToArray();
        return new(rows, raw.Truncated);
    }

    public async Task<GitList<GitCommit>> HistoryAsync(int offset, int limit, string? from = null,
        CancellationToken ct = default)
    {
        if (offset is < 0 or > 100000 || limit is < 1 or > 100) throw new ArgumentException("Invalid page");
        string? start = from is null ? await HeadAsync(ct) : await CommitAsync(from, ct);
        if (start == null) return new([], false);
        return await LogAsync(limit, [$"--skip={offset}", start], ct);
    }

    public async Task<GitList<GitCommit>> SearchAsync(string query, int limit = 50, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 128 || query.Any(char.IsControl) || limit is < 1 or > 100)
            throw new ArgumentException("Invalid search");
        var messages = await LogAsync(limit, ["--fixed-strings", "--regexp-ignore-case", "--grep=" + query, "--all"], ct);
        if (query.Length is < 7 or > 64 || !query.All(char.IsAsciiHexDigit)) return messages;

        // Only a unique commit prefix may be used as a revision, never a caller-provided ref expression.
        var resolved = await _git.RunAsync(ct, "rev-parse", "--disambiguate=" + query);
        var id = resolved.Text.Trim();
        if (resolved.Exit != 0 || resolved.Truncated || !IsCommitId(id) ||
            (await _git.RunAsync(ct, "cat-file", "-t", id)).Text.Trim() != "commit") return messages;
        var exact = await LogAsync(1, ["--no-walk", id], ct);
        var combined = exact.Items.Concat(messages.Items).DistinctBy(c => c.Commit).ToArray();
        return new(combined.Take(limit).ToArray(), messages.Truncated || exact.Truncated,
            messages.HasMore || combined.Length > limit);
    }

    private async Task<GitList<GitCommit>> LogAsync(int limit, string[] revisions, CancellationToken ct)
    {
        var raw = await ReadAsync(ct, ["log", "--no-ext-diff", "--no-textconv", "--no-notes",
            "--format=%H%x00%P%x00%an%x00%aI%x00%s", "-z", $"-n{limit + 1}", .. revisions, "--"]);
        var fields = raw.Text.Split('\0');
        List<GitCommit> rows = [];
        for (int i = 0; i + 5 < fields.Length && rows.Count < limit; i += 5)
            rows.Add(new(fields[i], fields[i + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries),
                fields[i + 2], fields[i + 3], fields[i + 4]));
        return new(rows, raw.Truncated, fields.Length > limit * 5 + 1 || raw.Truncated);
    }

    internal async Task<string?> HeadAsync(CancellationToken ct)
    {
        var head = await _git.RunAsync(ct, "rev-parse", "--verify", "--quiet", "HEAD^{commit}");
        return head.Exit switch
        {
            0 => head.Text.Trim(),
            1 => null,
            _ => throw new GitReadException("git_read_failed")
        };
    }

    public static bool IsCommitId(string? id) => id is { Length: 40 or 64 } && id.All(char.IsAsciiHexDigit);

    public Task<string> ResolveBranchAsync(string branch, CancellationToken ct = default)
    {
        if (!GitArguments.Branch(branch)) throw new ArgumentException("Invalid branch");
        return ResolveStartAsync(branch, ct);
    }

    public async Task<bool?> IsAncestorAsync(string commit, string targetBranch, CancellationToken ct = default)
    {
        if (!IsCommitId(commit)) throw new ArgumentException("Invalid commit");
        if (!GitArguments.Branch(targetBranch)) throw new ArgumentException("Invalid branch");
        var exists = await _git.RunAsync(ct, "show-ref", "--verify", "--quiet", "refs/heads/" + targetBranch);
        if (exists.Exit == 1 && !exists.Truncated) return null;
        if (exists.Exit != 0 || exists.Truncated) throw new GitReadException("git_read_failed");
        var check = await _git.RunAsync(ct, "merge-base", "--is-ancestor", commit, "refs/heads/" + targetBranch);
        if (check.Truncated) throw new GitReadException("git_read_failed");
        return check.Exit switch
        {
            0 => true,
            1 => false,
            _ => throw new GitReadException("git_read_failed")
        };
    }

    private async Task<string> CommitAsync(string id, CancellationToken ct)
    {
        if (!IsCommitId(id)) throw new ArgumentException("Invalid commit");
        var result = await _git.RunAsync(ct, "cat-file", "-t", id);
        if (result.Exit != 0 || result.Text.Trim() != "commit") throw new GitReadException("git_commit_unavailable");
        return id;
    }

    internal async Task<string> ResolveStartAsync(string value, CancellationToken ct)
    {
        if (IsCommitId(value)) return await CommitAsync(value, ct);
        if (!GitArguments.Branch(value)) throw new ArgumentException("Invalid branch");
        var id = await _git.RunAsync(ct, "rev-parse", "--verify", "--quiet", "refs/heads/" + value + "^{commit}");
        if (id.Exit != 0 || id.Truncated || !IsCommitId(id.Text.Trim()))
            throw new GitReadException("git_commit_unavailable");
        return id.Text.Trim();
    }
}
