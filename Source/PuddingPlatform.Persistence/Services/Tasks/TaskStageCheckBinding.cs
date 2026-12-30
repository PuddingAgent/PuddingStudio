using System.Text;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

internal static class TaskStageCheckBinding
{
    internal static string GrantKey(long id) => FormattableString.Invariant($"peer:{id}");

    internal static Task<TaskExecutionBindingEntity?> ForGrantAsync(PlatformDbContext db, string taskId,
        long grant, CancellationToken ct)
    {
        var key = GrantKey(grant);
        return db.TaskExecutionBindings.AsNoTracking().SingleOrDefaultAsync(b =>
            b.TaskId == taskId && b.AssignmentId == key && b.DeliveryId == key, ct);
    }

    internal static bool ValidBranch(string? name) => name is { Length: > 0 and <= 256 } &&
        name != "HEAD" && !name.StartsWith('-') && !name.EndsWith('.') && !name.Contains("..") &&
        name != "@" && !name.Contains("@{") && !name.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || "~^:?*[\\".Contains(c)) &&
        name.Split('/').All(part => part.Length > 0 && !part.StartsWith('.') && !part.EndsWith(".lock", StringComparison.Ordinal));

    internal static bool ValidPath(string? path) => path is { Length: > 0 and <= 2048 } &&
        Path.IsPathFullyQualified(path) && !path.Any(char.IsControl) &&
        (!OperatingSystem.IsWindows() || char.IsAsciiLetter(path[0]) && path[1] == ':');

    internal static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static bool SamePath(string? a, string? b) => ValidPath(a) && ValidPath(b) &&
        Normalize(a!).Equals(Normalize(b!), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static async Task<bool> OnBranchAsync(string worktree, string branch, CancellationToken ct)
    {
        using var output = new MemoryStream();
        return ValidBranch(branch) && await GateProcess.ExecuteAsync("git", worktree, output, ct,
            "--no-optional-locks", "--no-replace-objects", "symbolic-ref", "--quiet", "HEAD") == 0 &&
            Encoding.UTF8.GetString(output.ToArray()).TrimEnd('\r', '\n') == "refs/heads/" + branch;
    }

    // Only host configuration can authorize SDK execution. A grant can select an exact entry
    // when the card has no fixed checkout. Never execute a path supplied by the agent.
    internal static async Task<TaskGatePolicy> ResolveAsync(PlatformDbContext db, StageDelivery item,
        TaskGatePolicy policy, TaskStageCheckOptions options, CancellationToken ct)
    {
        if (policy.Worktree != "" || !options.PeerWorktrees.TryGetValue(item.TaskId, out var allowed))
            return policy;
        if (!await db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == item.WorkspaceId && t.TaskId == item.TaskId &&
            t.ActiveAssignmentId == null, ct)) return policy;
        var grant = await TaskDiscussionService.AccessHistory(db, item.WorkspaceId, item.AuthorId)
            .FirstOrDefaultAsync(e => e.TaskId == item.TaskId, ct);
        if (grant is not { Granted: true }) return policy;
        var binding = await ForGrantAsync(db, item.TaskId, grant.Id, ct);
        var trusted = allowed.FirstOrDefault(path => SamePath(path, binding?.Worktree));
        if (trusted == null) return policy;
        var resolved = GateJson.Read<TaskGatePolicy>(GateJson.Serialize(policy));
        resolved.Worktree = Normalize(trusted);
        return resolved;
    }
}
