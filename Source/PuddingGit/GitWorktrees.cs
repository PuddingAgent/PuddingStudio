using System.Text.Json;
using System.Text.Json.Serialization;

namespace PuddingGit;

public sealed record GitWorktree(string Directory, string? Branch, string Head, bool Locked)
{
    public bool Main { get; init; }
    public bool Detached { get; init; }
    public bool Bare { get; init; }
    public bool Prunable { get; init; }
    public string? LockReason { get; init; }
    public string? PruneReason { get; init; }
}

public sealed record GitLifecycle(string Path, string Branch, string Task, string Agent, string Purpose,
    string State, string Created, string Used, string? Finished = null, string? Head = null, long? Activity = null);

public sealed record GitWorktreeInspection(
    bool Dirty,
    int DirtyCount,
    int IgnoredCount,
    bool HasDisallowedIgnored,
    bool HasHiddenIndexEntries,
    bool HasBusyOperation,
    bool HasNestedRepository,
    long? EstimatedBytes,
    IReadOnlyList<string> BlockReasons);

public sealed partial class GitRepository
{
    private static readonly HashSet<string> BuildCacheDirectories =
        new(["node_modules", "bin", "obj"], OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static bool SamePath(string a, string b) => Path.GetRelativePath(a, b) == ".";

    internal static bool IsSameOrChildPath(string parent, string candidate)
    {
        var rel = Path.GetRelativePath(parent, candidate);
        return rel == "." || (!Path.IsPathRooted(rel) && rel != ".." &&
            !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !rel.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal));
    }

    // Check the reverse pointer too. A copied .git file must not grant access to a different checkout.
    private static string? ResolveAdmin(string common, string root)
    {
        static string Pointer(string path, string prefix = "")
        {
            if (Linked(path) || new FileInfo(path).Length > 32768) throw new InvalidDataException();
            var value = File.ReadAllText(path).TrimEnd('\r', '\n');
            if (!value.StartsWith(prefix, StringComparison.Ordinal) || value.Length == prefix.Length ||
                value.Any(char.IsControl)) throw new InvalidDataException();
            return Path.GetFullPath(value[prefix.Length..], Path.GetDirectoryName(path)!);
        }

        var marker = Path.Combine(root, ".git");
        if (SamePath(marker, common)) return common;
        try
        {
            var admin = Pointer(marker, "gitdir: ");
            if (Path.GetDirectoryName(admin) is not { } parent || !SamePath(parent, Path.Combine(common, "worktrees")) ||
                Linked(admin) || !SamePath(Pointer(Path.Combine(admin, "commondir")), common) ||
                !SamePath(Pointer(Path.Combine(admin, "gitdir")), marker)) return null;
            return admin;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    // Preserve the lease reader's existing projection. Inventory also includes stale registrations.
    public async Task<GitList<GitWorktree>> WorktreesAsync(CancellationToken ct = default)
    {
        var list = await AllWorktreesAsync(ct);
        return new(list.Items.Where(t => !t.Prunable && !t.Bare && IsCommitId(t.Head)).ToArray(), list.Truncated);
    }

    public async Task<GitList<GitWorktree>> AllWorktreesAsync(CancellationToken ct = default)
    {
        var result = await ReadAsync(ct, "worktree", "list", "--porcelain", "-z");
        List<GitWorktree> rows = [];
        foreach (var record in result.Text.Split("\0\0").SkipLast(1))
        {
            var fields = record.Split('\0');
            string? Field(string key) => fields.FirstOrDefault(s => s.StartsWith(key + " ", StringComparison.Ordinal))?[(key.Length + 1)..];
            var directory = Field("worktree");
            if (!Path.IsPathFullyQualified(directory ?? "")) throw new GitReadException("invalid_worktree");
            var reason = Field("locked");
            var prune = Field("prunable");
            var branch = Field("branch");
            rows.Add(new(Path.GetFullPath(directory!), branch?.StartsWith("refs/heads/", StringComparison.Ordinal) == true ? branch[11..] : null,
                Field("HEAD") ?? "", fields.Contains("locked") || reason != null)
            {
                Main = rows.Count == 0 && SamePath(directory!, Project), Bare = fields.Contains("bare"),
                Detached = fields.Contains("detached"), LockReason = reason, PruneReason = prune,
                Prunable = fields.Contains("prunable") || prune != null
            });
        }
        return new(rows, result.Truncated);
    }

    private const string RecordFile = "pudding-lifecycle.json";
    private static readonly JsonSerializerOptions LifecycleJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    public async Task<GitLifecycle?> ReadLifecycleAsync(CancellationToken ct = default)
    {
        if (SamePath(Project, Root)) return null;
        var marker = Path.Combine(Admin, RecordFile);
        if (!File.Exists(marker)) return null;
        try
        {
            if (Linked(marker) || new FileInfo(marker).Length > 65536 ||
                ResolveAdmin(Path.Combine(Project, ".git"), Root) != Admin) throw new InvalidDataException();
            using var file = File.OpenRead(marker);
            var data = await JsonSerializer.DeserializeAsync<GitLifecycle>(file, LifecycleJson, ct);
            if (data == null || !Path.IsPathFullyQualified(data.Path) || !SamePath(data.Path, Root) ||
                data.State is not ("active" or "released" or "accepted") ||
                new[] { data.Task, data.Agent, data.Purpose, data.Created, data.Used, data.Branch }.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException();
            var branch = await _git.RunAsync(ct, "symbolic-ref", "--quiet", "HEAD");
            if (branch.Exit != 0 || branch.Truncated || branch.Text.TrimEnd('\r', '\n') != "refs/heads/" + data.Branch)
                throw new InvalidDataException();
            return data;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        {
            throw new GitReadException("invalid_lifecycle");
        }
    }

    internal async Task StoreLifecycleAsync(GitLifecycle data, CancellationToken ct)
    {
        var marker = Path.Combine(Admin, RecordFile);
        var pending = marker + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            try { await JsonSerializer.SerializeAsync(file, data, LifecycleJson, ct); }
            catch { file.Dispose(); File.Delete(pending); throw; }
        }
        try { File.Move(pending, marker, overwrite: true); }
        finally { File.Delete(pending); }
    }

    public long LastActivityNanoseconds() => Activity();

    public async Task<GitWorktreeInspection> InspectWorktreeAsync(bool includeBuildOutputs = false,
        bool estimateSize = false, CancellationToken ct = default)
    {
        var status = await ReadAsync(ct, "status", "--porcelain=v1", "-z", "--untracked-files=normal",
            "--ignored=matching", "--ignore-submodules=none", "--no-renames");
        if (status.Truncated) throw new GitReadException("git_output_limit");
        int dirtyCount = 0;
        int ignoredCount = 0;
        bool disallowedIgnored = false;
        foreach (var item in status.Text.Split('\0'))
        {
            if (item.Length == 0) continue;
            if (item.StartsWith("!! ", StringComparison.Ordinal))
            {
                ignoredCount++;
                var name = item[3..];
                bool allowedCache = includeBuildOutputs && name.EndsWith('/') &&
                    BuildCacheDirectories.Contains(Path.GetFileName(name.TrimEnd('/')));
                if (!allowedCache) disallowedIgnored = true;
            }
            else
            {
                dirtyCount++;
            }
        }

        bool dirty = dirtyCount > 0;
        bool hiddenIndex = false;
        if (!dirty)
        {
            var entries = await ReadAsync(ct, "ls-files", "-v", "-z");
            if (entries.Truncated) throw new GitReadException("git_output_limit");
            hiddenIndex = entries.Text.Split('\0').Any(item => item.Length > 0 && item[0] != 'H');
        }

        bool busy = Path.Exists(Path.Combine(Admin, "index.lock")) || DetectOperationInProgress(Admin) != null;
        var (nestedRepo, estimatedBytes) = ScanDirectory(Root, estimateSize, ct);

        List<string> reasons = [];
        if (disallowedIgnored) reasons.Add("ignored-files");
        if (hiddenIndex) reasons.Add("hidden-index-entries");
        if (busy) reasons.Add("git-operation");
        if (dirty) reasons.Add("dirty");
        if (nestedRepo) reasons.Add("nested-repository");

        return new(dirty, dirtyCount, ignoredCount, disallowedIgnored, hiddenIndex, busy, nestedRepo,
            nestedRepo ? null : estimatedBytes, reasons);
    }

    private static (bool NestedRepository, long? EstimatedBytes) ScanDirectory(string root, bool estimateSize, CancellationToken ct)
    {
        long total = 0;
        Stack<string> pending = new();
        pending.Push(root);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string parent = pending.Pop();
            // Directory enumeration already supplies attributes and size on Windows.
            bool belowRoot = !SamePath(parent, root);
            foreach (var entry in new DirectoryInfo(parent).EnumerateFileSystemInfos())
            {
                if (belowRoot && entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    return (true, null);
                var attributes = entry.Attributes;
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (entry is DirectoryInfo directory)
                    pending.Push(directory.FullName);
                else if (estimateSize && entry is FileInfo file)
                    total += file.Length;
            }
        }
        return (false, estimateSize ? total : null);
    }

    internal long Activity()
    {
        var head = File.GetLastWriteTimeUtc(Path.Combine(Admin, "HEAD"));
        var log = File.GetLastWriteTimeUtc(Path.Combine(Admin, "logs", "HEAD"));
        // Python's stat().st_mtime_ns is nanoseconds since the Unix epoch.
        return (Math.Max(head.Ticks, log.Ticks) - DateTime.UnixEpoch.Ticks) * 100;
    }
}
