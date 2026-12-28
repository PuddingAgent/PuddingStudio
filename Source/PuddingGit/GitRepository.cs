namespace PuddingGit;

public sealed record GitChange(string Path, string Index, string WorkingTree, string? OriginalPath = null);
public sealed record GitStatus(string? Branch, string? Head, IReadOnlyList<GitChange> Changes, bool Truncated);
public sealed record GitWorktree(string Directory, string? Branch, string Head, bool Locked);
public sealed record GitBranch(string Name, string Commit, bool Current);
public sealed record GitCommit(string Commit, string[] Parents, string Author, string Date, string Subject);
public sealed record GitList<T>(IReadOnlyList<T> Items, bool Truncated, bool HasMore = false);
public sealed record GitDiff(string Kind, string? BaseCommit, string? HeadCommit, string[] Files, string Patch, bool Truncated);

/// <summary>Only exact repository roots. The caller controls the authorized root and any linked checkout.</summary>
public sealed class GitRepository
{
    private readonly GitProcess _git;
    private GitRepository(GitProcess git) => _git = git;

    public static async Task<GitRepository?> OpenAsync(string project, string? checkout = null,
        GitReadLimits? limits = null, CancellationToken ct = default)
    {
        string root = Path.GetFullPath(checkout ?? project);
        string common = Path.Combine(Path.GetFullPath(project), ".git");
        if (!Directory.Exists(common) || !Path.Exists(Path.Combine(root, ".git")) ||
            Linked(common) || Linked(Path.Combine(root, ".git"))) return null;
        var git = new GitProcess(root, limits ?? GitReadLimits.Default);
        var probe = await git.RunAsync(ct, "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-common-dir");
        var lines = probe.Text.TrimEnd('\r', '\n').Split('\n');
        if (probe.Exit != 0 || probe.Truncated || lines.Length != 2 ||
            Path.GetRelativePath(root, lines[0].TrimEnd('\r')) != "." ||
            Path.GetRelativePath(common, lines[1]) != ".") return null;
        // Even read-only working-copy commands can invoke repository-local clean filters.
        var filters = await git.RunAsync(ct, "config", "--name-only", "--get-regexp", @"^filter\..*\.(process|clean)$");
        if (filters.Exit != 1 || filters.Truncated) throw new GitReadException("git_filter_unsupported");
        return new(git);
    }

    // Read only the actual local origin. No includes, insteadOf rewriting or user-supplied targets.
    public async Task<string?> GitHubOriginAsync(CancellationToken ct = default)
    {
        var raw = await _git.RunAsync(ct, "config", "--local", "--no-includes", "--null", "--get-all", "remote.origin.url");
        if (raw.Exit != 0 || raw.Truncated || !raw.Text.EndsWith('\0')) return null;
        string url = raw.Text[..^1];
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

    private static bool Linked(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
            if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    private async Task<GitOutput> ReadAsync(CancellationToken ct, params string[] args)
    {
        var result = await _git.RunAsync(ct, args);
        return result.Exit == 0 || result.Truncated ? result : throw new GitReadException("git_read_failed");
    }

    public async Task<GitStatus> StatusAsync(CancellationToken ct = default)
    {
        var raw = await ReadAsync(ct, "status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all",
            "--ignore-submodules=dirty", "--find-renames");
        string? branch = null, head = null;
        List<GitChange> changes = [];
        var records = raw.Text.Split('\0');
        // A capped last record may be incomplete. Only consume NUL-terminated fields.
        for (int i = 0; i < records.Length - 1; i++)
        {
            string line = records[i];
            if (line.StartsWith("# branch.oid ")) head = line[13..] is "(initial)" ? null : line[13..];
            else if (line.StartsWith("# branch.head ")) branch = line[14..] is "(detached)" ? null : line[14..];
            else if (line.StartsWith("? ")) changes.Add(new(line[2..], "?", "?"));
            else if (line.Length > 0 && line[0] is '1' or '2' or 'u')
            {
                int count = line[0] switch { '1' => 9, '2' => 10, _ => 11 };
                var fields = line.Split(' ', count);
                if (fields.Length != count || (count == 10 && i + 1 >= records.Length - 1)) break;
                changes.Add(new(fields[^1], fields[1][..1], fields[1][1..], count == 10 ? records[++i] : null));
            }
        }
        return new(branch, head, changes, raw.Truncated);
    }

    // Host must intersect this internal repository registry with its own workspace leases.
    public async Task<GitList<GitWorktree>> WorktreesAsync(CancellationToken ct = default)
    {
        var result = await ReadAsync(ct, "worktree", "list", "--porcelain", "-z");
        List<GitWorktree> rows = [];
        foreach (var record in result.Text.Split("\0\0").SkipLast(1))
        {
            var fields = record.Split('\0');
            var head = fields.FirstOrDefault(s => s.StartsWith("HEAD "))?[5..];
            if (!fields[0].StartsWith("worktree ") || !IsCommitId(head) ||
                fields.Any(s => s.StartsWith("prunable"))) continue;
            var branch = fields.FirstOrDefault(s => s.StartsWith("branch refs/heads/"))?[18..];
            rows.Add(new(Path.GetFullPath(fields[0][9..]), branch, head!, fields.Any(s => s.StartsWith("locked"))));
        }
        return new(rows, result.Truncated);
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

    private async Task<string?> HeadAsync(CancellationToken ct)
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

    private async Task<string> CommitAsync(string id, CancellationToken ct)
    {
        if (!IsCommitId(id)) throw new ArgumentException("Invalid commit");
        var result = await _git.RunAsync(ct, "cat-file", "-t", id);
        if (result.Exit != 0 || result.Text.Trim() != "commit") throw new GitReadException("git_commit_unavailable");
        return id;
    }

    // Use the same process and byte cap for the file manifest and patch. No untrusted path becomes an option.
    public async Task<GitDiff> DiffAsync(string kind, string? from = null, string? to = null,
        string? path = null, CancellationToken ct = default)
    {
        if (path != null && (path.Length > 1024 || path.Contains('\\') || path.Contains(':') ||
            path.Any(char.IsControl) || path.Split('/').Any(s => s is "" or "." or ".." ||
                s.Equals(".git", StringComparison.OrdinalIgnoreCase)))) throw new ArgumentException("Invalid path");

        string[] command = (kind, from, to) switch
        {
            ("commit", null, not null) => ["show", "--format=", "--no-notes", "--root", "--diff-merges=first-parent"],
            ("range", not null, not null) or ("working-tree" or "unstaged", null, null) => ["diff"],
            ("staged", null, null) => ["diff", "--cached"],
            _ => throw new ArgumentException("Invalid comparison")
        };
        List<string> args = [.. command, "--no-ext-diff", "--no-textconv", "--no-color", "--no-renames",
            "--ignore-submodules=dirty", "--submodule=short", "--raw", "-z", "--patch", "--full-index",
            "--src-prefix=a/", "--dst-prefix=b/"];
        if (kind == "working-tree")
        {
            from = await HeadAsync(ct);
            if (from == null) args.Add("--cached");
        }
        if (from != null) args.Add(await CommitAsync(from, ct));
        if (to != null) args.Add(await CommitAsync(to, ct));
        args.Add("--");
        if (path != null) args.Add(path);
        var raw = await ReadAsync(ct, [.. args]);
        var split = raw.Text.IndexOf("\0\0", StringComparison.Ordinal);
        if (split < 0)
        {
            if (raw.Text.Length > 0 && !raw.Truncated) throw new GitReadException("git_read_failed");
            return new(kind, from, to, [], "", raw.Truncated);
        }
        var fields = raw.Text[..split].Split('\0');
        if (fields.Length % 2 != 0) throw new GitReadException("git_read_failed");
        var files = fields.Where((_, i) => i % 2 != 0).Distinct(StringComparer.Ordinal).ToArray();
        return new(kind, from, to, files, raw.Text[(split + 2)..], raw.Truncated);
    }
}
