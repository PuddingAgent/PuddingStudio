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

public sealed partial class GitRepository
{
    internal static bool SamePath(string a, string b) => Path.GetRelativePath(a, b) == ".";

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

    internal long Activity()
    {
        var head = File.GetLastWriteTimeUtc(Path.Combine(Admin, "HEAD"));
        var log = File.GetLastWriteTimeUtc(Path.Combine(Admin, "logs", "HEAD"));
        // Python's stat().st_mtime_ns is nanoseconds since the Unix epoch.
        return (Math.Max(head.Ticks, log.Ticks) - DateTime.UnixEpoch.Ticks) * 100;
    }
}
