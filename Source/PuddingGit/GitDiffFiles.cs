namespace PuddingGit;

public sealed record GitDiffFile(string Path, string? OriginalPath, string Status,
    long? Additions, long? Deletions, bool Binary, bool TooLarge);
public sealed record GitDiffFiles(string? BaseCommit, string? HeadCommit, int TotalFiles,
    IReadOnlyList<GitDiffFile> Items, bool Truncated, bool HasMore);

public sealed partial class GitRepository
{
    private const int ManifestLimit = 2000;
    private const int FileLimit = 2 * 1024 * 1024;
    private sealed record Comparison(string Kind, string? Base, string? Head, string[] Command, string[] Revisions);
    private sealed record Change(string Path, string? Old, string Status, string Before, string After, bool Submodule = false)
    {
        public long? Added { get; set; }
        public long? Removed { get; set; }
        public bool Binary { get; set; }
    }

    private async Task<Comparison> CompareAsync(string kind, string? from, string? to, CancellationToken ct)
    {
        switch (kind, from, to)
        {
            case ("commit", null, not null):
                var commit = await CommitAsync(to, ct);
                var parents = await ReadAsync(ct, "rev-list", "--parents", "-1", commit, "--");
                return new(kind, parents.Text.Trim().Split(' ').ElementAtOrDefault(1), commit,
                    ["show", "--format=", "--no-notes", "--root", "--diff-merges=first-parent"], [commit]);
            case ("range", not null, not null):
                var left = await ResolveStartAsync(from, ct);
                var right = await ResolveStartAsync(to, ct);
                return new(kind, left, right, ["diff"], [left, right]);
            case ("working-tree" or "staged", null, null):
                var head = await HeadAsync(ct);
                return new(kind, head, null, kind == "staged" || head == null ? ["diff", "--cached"] : ["diff"],
                    head == null ? [] : [head]);
            case ("unstaged" or "untracked", null, null):
                return new(kind, null, null, ["diff"], []);
            default: throw new ArgumentException("Invalid comparison");
        }
    }

    private static readonly string[] DiffOptions = ["--no-ext-diff", "--no-textconv", "--no-color",
        "--ignore-submodules=none", "--submodule=short", "--src-prefix=a/", "--dst-prefix=b/"];

    // --name-status suppresses --numstat on Git. --raw emits the same status + NUL paths
    // plus blob IDs, then --numstat emits counts, in one consistent snapshot.
    private async Task<(List<Change> Rows, bool Truncated)> ManifestAsync(Comparison comparison, CancellationToken ct)
    {
        List<Change> rows = [];
        bool truncated = false;
        if (comparison.Kind != "untracked")
        {
            var raw = await ReadAsync(ct, [.. comparison.Command, .. DiffOptions, "--find-renames",
                "--raw", "--no-abbrev", "--numstat", "-z", .. comparison.Revisions, "--"]);
            truncated = raw.Truncated;
            var fields = raw.Text.Split('\0');
            var byPath = new Dictionary<string, Change>(StringComparer.Ordinal);
            int i = 0, end = fields.Length - 1;
            while (i < end && fields[i].StartsWith(':'))
            {
                var header = fields[i++].Split(' ');
                if (header.Length != 5 || i == end) break;
                string first = fields[i++];
                bool renamed = header[4][0] is 'R' or 'C';
                if (renamed && i == end) break;
                var row = new Change(renamed ? fields[i++] : first, renamed ? first : null,
                    header[4][..1], header[2], header[3], header[0] == ":160000" || header[1] == "160000");
                // Unmerged entries can appear twice (U, then M).
                if (byPath.TryAdd(row.Path, row)) rows.Add(row);
            }
            while (i < end)
            {
                var counts = fields[i++].Split('\t', 3);
                if (counts.Length != 3) break;
                var path = counts[2];
                if (path.Length == 0)
                {
                    if (i + 1 >= end) break;
                    i++; // rename source
                    path = fields[i++];
                }
                if (!byPath.TryGetValue(path, out var row)) continue;
                row.Binary = counts[0] == "-";
                row.Added = long.TryParse(counts[0], out long added) ? added : null;
                row.Removed = long.TryParse(counts[1], out long removed) ? removed : null;
            }
        }
        if (comparison.Kind is "working-tree" or "untracked")
        {
            var other = await ReadAsync(ct, "ls-files", "--others", "--exclude-standard", "-z", "--");
            truncated |= other.Truncated;
            foreach (var path in other.Text.Split('\0').SkipLast(1))
                rows.Add(new(path, null, "?", "", ""));
        }
        return (rows, truncated);
    }

    public async Task<GitDiffFiles> DiffFilesAsync(string kind, string? from = null, string? to = null,
        int offset = 0, int limit = 200, CancellationToken ct = default)
    {
        if (offset is < 0 or > ManifestLimit || limit is < 1 or > 200) throw new ArgumentException("Invalid page");
        var comparison = await CompareAsync(kind, from, to, ct);
        var (rows, truncated) = await ManifestAsync(comparison, ct);
        var page = rows.Take(ManifestLimit).Skip(offset).Take(limit).ToArray();
        var ids = page.Where(c => !c.Submodule).SelectMany(c => new[] { c.Before, c.After })
            .Where(id => IsCommitId(id) && id.Any(c => c != '0')).Distinct().ToArray();
        var large = new HashSet<string>();
        if (ids.Length > 0)
        {
            var sizes = await _git.WithInputAsync(string.Join('\n', ids) + "\n", ct,
                "cat-file", "--batch-check=%(objectname) %(objectsize)");
            if (sizes.Exit != 0 && !sizes.Truncated) throw new GitReadException("git_read_failed");
            truncated |= sizes.Truncated;
            foreach (var line in sizes.Text.Split('\n').SkipLast(1))
            {
                var pair = line.Split(' ');
                if (pair.Length == 2 && long.TryParse(pair[1], out long bytes) && bytes > FileLimit)
                    large.Add(pair[0]);
            }
        }

        List<GitDiffFile> items = [];
        int budget = FileLimit;
        foreach (var row in page)
        {
            ct.ThrowIfCancellationRequested();
            bool tooLarge = large.Contains(row.Before) || large.Contains(row.After);
            if (row.After.All(c => c == '0') && row.Status != "D" && GitArguments.LocalFile(Root, row.Path))
            {
                var file = new FileInfo(Path.Combine(Root, row.Path));
                if (file.Exists)
                {
                    tooLarge |= file.Length > FileLimit;
                    if (row.Status == "?" && budget > 0)
                        budget -= await InspectUntrackedAsync(row, file, budget, tooLarge, ct);
                }
            }
            items.Add(new(row.Path, row.Old, row.Status, row.Added, row.Removed, row.Binary, tooLarge));
        }
        return new(comparison.Base, comparison.Head, rows.Count, items, truncated || rows.Count > ManifestLimit,
            offset + items.Count < Math.Min(rows.Count, ManifestLimit));
    }

    // Bound I/O per page even for thousands of untracked files. Oversized files only sniff 8KB for binary detection.
    private static async Task<int> InspectUntrackedAsync(Change row, FileInfo file, int budget, bool tooLarge, CancellationToken ct)
    {
        using var stream = file.OpenRead();
        int length = tooLarge ? (int)Math.Min(file.Length, Math.Min(8000, budget)) : (int)Math.Min(file.Length, budget);
        if (length <= 0) return 0;
        var data = new byte[length];
        int n = await stream.ReadAtLeastAsync(data, length, throwOnEndOfStream: false, cancellationToken: ct);
        row.Binary = data.AsSpan(0, Math.Min(n, 8000)).Contains((byte)0);
        if (!tooLarge && !row.Binary && file.Length == n)
        {
            row.Added = data.AsSpan(0, n).Count((byte)'\n') + (n > 0 && data[n - 1] != '\n' ? 1 : 0);
            row.Removed = 0;
        }
        return n;
    }

    public async Task<GitDiff> DiffAsync(string kind, string? from = null, string? to = null,
        string? path = null, CancellationToken ct = default)
    {
        if (path != null && !GitArguments.RelativeFile(path)) throw new ArgumentException("Invalid path");
        var comparison = await CompareAsync(kind, from, to, ct);
        if (kind == "untracked" && path == null) throw new ArgumentException("Missing path");
        if (path != null)
        {
            var (rows, truncated) = await ManifestAsync(comparison, ct);
            var row = rows.FirstOrDefault(c => c.Path == path);
            if (row == null) return new(kind, comparison.Base, comparison.Head, [], "", truncated);
            if (row.Status == "?")
            {
                if (!GitArguments.LocalFile(Root, path)) throw new ArgumentException("Invalid path");
                var untracked = await _git.RunAsync(ct, ["diff", "--no-index", .. DiffOptions, "--", "/dev/null", path]);
                if (!untracked.Truncated && untracked.Exit is not (0 or 1)) throw new GitReadException("git_read_failed");
                return new(kind, comparison.Base, comparison.Head, [path], untracked.Text, untracked.Truncated)
                    { Binary = untracked.Text.Contains("\nBinary files "), FileStatus = "?" };
            }
            string[] paths = row.Old == null ? [path] : [row.Old, path];
            if (!paths.All(GitArguments.RelativeFile)) throw new ArgumentException("Invalid path");
            var patch = await ReadAsync(ct, [.. comparison.Command, .. DiffOptions, "--find-renames",
                "--patch", "--full-index", .. comparison.Revisions, "--", .. paths]);
            return new(kind, comparison.Base, comparison.Head, [path], patch.Text, patch.Truncated)
                { FileStatus = row.Status, Binary = row.Binary, OriginalPath = row.Old };
        }

        // Preserve the original all-files delivery snapshot format (including delete/add pairs).
        var raw = await ReadAsync(ct, [.. comparison.Command, .. DiffOptions, "--no-renames", "--raw",
            "-z", "--patch", "--full-index", .. comparison.Revisions, "--"]);
        var split = raw.Text.IndexOf("\0\0", StringComparison.Ordinal);
        if (split < 0)
        {
            if (raw.Text.Length > 0 && !raw.Truncated) throw new GitReadException("git_read_failed");
            return new(kind, comparison.Base, comparison.Head, [], "", raw.Truncated);
        }
        var fields = raw.Text[..split].Split('\0');
        if (fields.Length % 2 != 0) throw new GitReadException("git_read_failed");
        var files = fields.Where((_, i) => i % 2 != 0).Distinct(StringComparer.Ordinal).ToArray();
        return new(kind, comparison.Base, comparison.Head, files, raw.Text[(split + 2)..], raw.Truncated);
    }
}
