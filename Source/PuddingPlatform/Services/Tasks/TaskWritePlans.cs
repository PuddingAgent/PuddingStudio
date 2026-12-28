using System.Text.Json;
using PuddingCode.Tasks;

namespace PuddingPlatform.Services.Tasks;

public sealed record TaskResourceConflict(string TaskId, string Title, string[] Paths, string? Worktree, string? Branch);

internal static class TaskWritePlans
{
    private const int MaxScopes = 128;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    // PATCH null means omitted. Empty strings and [] explicitly clear individual fields.
    internal static TaskWritePlan? Merge(TaskWritePlan? current, TaskWritePlan? patch)
    {
        if (patch == null) return null;
        var paths = patch.WriteScopes ?? current?.WriteScopes ?? [];
        if (paths.Length > MaxScopes)
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, $"每张卡最多填写 {MaxScopes} 个写入路径。");
        return new(Clean(patch.RepositoryId ?? current?.RepositoryId),
            paths.Select(Scope).Distinct(Paths).ToArray(),
            Clean(patch.Worktree ?? current?.Worktree), Clean(patch.Branch ?? current?.Branch));
    }

    internal static string? Serialize(TaskWritePlan? plan) => plan == null ||
        (plan.RepositoryId == null && plan.Worktree == null && plan.Branch == null && plan.WriteScopes is not { Length: > 0 })
        ? null : JsonSerializer.Serialize(plan, JsonSerializerOptions.Web);

    internal static TaskWritePlan? Read(string? json) => json == null ? null :
        JsonSerializer.Deserialize<TaskWritePlan>(json, JsonSerializerOptions.Web);

    // Execution consumes the stored paths verbatim. Only admit scopes normalized by Merge.
    internal static bool HasValidScopes(TaskWritePlan? plan)
    {
        if (plan?.WriteScopes is not { Length: > 0 and <= MaxScopes } paths) return false;
        try { return paths.All(path => Scope(path) == path); }
        catch (TaskStoreException) { return false; }
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Length > 1024 || value.Any(char.IsControl))
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请缩短写入计划中的路径或名称，并移除控制字符。");
        return value.Trim();
    }

    // Lexical only. No filesystem or Git probes for user-supplied paths.
    internal static string Scope(string? raw)
    {
        var path = Clean(raw)?.Replace('\\', '/');
        if (path?.EndsWith("/**", StringComparison.Ordinal) == true) path = path[..^3];
        if (string.IsNullOrEmpty(path) || path.StartsWith('/') || path.IndexOfAny([':', '*', '?']) >= 0 ||
            Collapse(path) is not { } relative)
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请填写仓库内的相对文件或目录路径。");
        return relative.Length == 0 ? "." : relative;
    }

    private static string? Collapse(string path)
    {
        var parts = new List<string>();
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
            }
            else parts.Add(segment);
        }
        return string.Join('/', parts);
    }

    private static string? TreeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var path = raw.Trim().Replace('\\', '/');
        var root = path.StartsWith("//", StringComparison.Ordinal) ? "//" : path.StartsWith('/') ? "/" :
            path.Length >= 3 && path[1..3] == ":/" ? path[..3] : "";
        return Collapse(path[root.Length..]) is { } tail ? root + tail : null;
    }

    private static string? BranchKey(string? raw)
    {
        var name = raw?.Trim();
        const string prefix = "refs/heads/";
        return name?.StartsWith(prefix, StringComparison.Ordinal) == true ? name[prefix.Length..] : name;
    }

    internal static bool Contains(string parent, string child) => parent == "." || Paths.Equals(parent, child) ||
        child.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase);

    internal static TaskResourceConflict? Compare(TaskWritePlan mine, TaskWritePlan other, string id, string title)
    {
        // A physical checkout can collide even if the repository labels disagree.
        var tree = TreeKey(mine.Worktree) is { } key && Paths.Equals(key, TreeKey(other.Worktree)) ? mine.Worktree : null;
        string? branch = null;
        var overlaps = new HashSet<string>(Paths);
        if (Paths.Equals(mine.RepositoryId, other.RepositoryId))
        {
            if (BranchKey(mine.Branch) is { Length: > 0 } name && name == BranchKey(other.Branch))
                branch = mine.Branch;
            foreach (var left in mine.WriteScopes ?? [])
            foreach (var right in other.WriteScopes ?? [])
            {
                if (Contains(left, right)) overlaps.Add(right);
                else if (Contains(right, left)) overlaps.Add(left);
            }
        }
        return tree == null && branch == null && overlaps.Count == 0
            ? null : new(id, title, overlaps.Order(Paths).ToArray(), tree, branch);
    }
}
