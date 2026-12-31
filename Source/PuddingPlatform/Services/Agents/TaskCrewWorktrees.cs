using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingGit;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PuddingCode.Configuration;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Agents;

/// <summary>Only the host can issue these receipts. A path in a task claim is never a deletion capability.</summary>
public sealed class TaskCrewWorktrees(PuddingDataPaths paths, IWorkspaceIsolationManager isolation,
    IDbContextFactory<PlatformDbContext>? factory = null, ILogger<TaskCrewWorktrees>? logger = null)
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(15);
    private static readonly Regex SafeTaskBranchPattern = new(
        @"^pudding/task/[a-z0-9][a-z0-9-]{0,96}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private string Root(string ws, string id) => Path.Combine(paths.RuntimeRoot, "crew-work",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ws + "\0" + id))));

    /// <summary>Deterministic branch name for TaskAssignment T2 worktrees: pudding/task/&lt;taskId8&gt;-&lt;assign6&gt;.</summary>
    public static string BuildTaskBranchName(string taskId, string assignmentId) =>
        $"pudding/task/{SanitizeBranchToken(taskId, 8, "task")}-{SanitizeBranchToken(assignmentId, 6, "assign")}";

    /// <summary>Crew receipts stay keyed by agentId (for FleetStatusReader and ReclaimAsync); resident receipts isolate per (taskId, assignmentId).</summary>
    public static string OwnerKey(bool isTaskBoundCrew, string agentId, string taskId, string assignmentId) =>
        isTaskBoundCrew ? agentId : taskId + "\0" + assignmentId;

    public async Task<WorkspaceIsolationLease> AcquireAsync(string ws, string id, WorkspaceIsolationAcquireRequest request,
        CancellationToken ct, string? branchName = null)
    {
        if (branchName != null && !SafeTaskBranchPattern.IsMatch(branchName))
            throw new ArgumentException("Invalid task branch name.", nameof(branchName));

        var root = Root(ws, id);
        if (branchName != null)
        {
            var projectRoot = Path.GetFullPath(request.WorkspaceRoot);
            foreach (var existing in await ReadLeasesAsync(ws, id, ct))
            {
                if (string.Equals(existing.GitBranchName, branchName, StringComparison.Ordinal) &&
                    existing.GitRepositoryRoot != null &&
                    Path.GetRelativePath(projectRoot, Path.GetFullPath(existing.GitRepositoryRoot)) == "." &&
                    File.Exists(Path.Combine(existing.WorkingDirectoryPath, ".git")) &&
                    NoLinks(existing.WorkingDirectoryPath))
                    return existing;
            }
        }

        var lease = await isolation.AcquireAsync(request with { PipelineStorageRoot = root, PoolWorkspaceId = ws }, ct);
        try
        {
            if (lease.EffectiveMode != WorkspaceIsolationMode.IsolatePerNode || lease.SharedFromLeaseId != null)
                throw new InvalidOperationException("施工队需要独立 Git 工作树。");
            if (branchName != null)
                lease = await RenameBranchAsync(lease, branchName, ct);
            await AtomicFileWriter.WriteJsonAsync(Path.Combine(root, lease.LeaseId + ".json"), lease, JsonSerializerOptions.Web, ct);
            return lease;
        }
        catch
        {
            var removeBranch = lease is { EffectiveMode: WorkspaceIsolationMode.IsolatePerNode, SharedFromLeaseId: null };
            await isolation.ReleaseAsync(lease, removeBranch, CancellationToken.None);
            PruneEmptyDirectories(root);
            throw;
        }
    }

    private bool ValidReceipt(string root, string receipt, WorkspaceIsolationLease lease) =>
        lease is { EffectiveMode: WorkspaceIsolationMode.IsolatePerNode, SharedFromLeaseId: null }
        && lease.LeaseId == Path.GetFileNameWithoutExtension(receipt)
        && (Pooled(lease) ? isolation.IsCurrent(lease) : Path.GetFullPath(lease.WorkingDirectoryPath).StartsWith(
            Path.Combine(root, "worktrees") + Path.DirectorySeparatorChar, StringComparison.Ordinal));

    private static bool Pooled(WorkspaceIsolationLease lease) =>
        lease.LeaseId.StartsWith("iso_warm_", StringComparison.Ordinal);

    internal async Task<List<WorkspaceIsolationLease>> ReadLeasesAsync(string ws, string id, CancellationToken ct)
    {
        var root = Root(ws, id);
        List<WorkspaceIsolationLease> result = [];
        if (!Directory.Exists(root)) return result;
        foreach (var receipt in Directory.EnumerateFiles(root, "iso_*.json"))
        {
            try
            {
                if (File.GetAttributes(receipt).HasFlag(FileAttributes.ReparsePoint)) continue;
                var lease = await AtomicFileWriter.ReadJsonAsync<WorkspaceIsolationLease>(receipt, JsonSerializerOptions.Web, ct);
                if (lease is { ReleasedAtUtc: null } && ValidReceipt(root, receipt, lease) &&
                    Directory.Exists(lease.WorkingDirectoryPath)) result.Add(lease);
            }
            catch (Exception ex) when (ex is IOException or JsonException or ArgumentException)
            {
                // A stale or invalid receipt is not evidence of a live checkout. Release remains strict.
            }
        }
        return result;
    }

    /// <summary>
    /// Turn-exit cleanup: retain any worktree with uncommitted edits, untracked files, or new commits;
    /// remove cleanly only when working tree is empty and HEAD still matches BaseCommitSha (including branch).
    /// </summary>
    public async Task<bool> ReleaseIfCleanAndUnchangedAsync(string ws, string id, string leaseId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(leaseId) || !leaseId.StartsWith("iso_", StringComparison.Ordinal) ||
            Path.GetFileName(leaseId) != leaseId)
            return false;

        var root = Root(ws, id);
        var receipt = Path.Combine(root, leaseId + ".json");
        if (!File.Exists(receipt)) return false;

        WorkspaceIsolationLease? lease;
        try
        {
            lease = await AtomicFileWriter.ReadJsonAsync<WorkspaceIsolationLease>(receipt, JsonSerializerOptions.Web, ct);
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException)
        {
            return false;
        }
        if (lease == null || !ValidReceipt(root, receipt, lease))
            return false;

        if (!await IsCleanAndUnchangedAsync(lease, ct))
            return false;

        if (Directory.Exists(lease.WorkingDirectoryPath))
        {
            try
            {
                await isolation.ReleaseAsync(lease with { RequireCleanWorktree = true }, false, ct);
            }
            catch (IOException)
            {
                // Concurrently dirtied or still in use: keep worktree, receipt and branch intact.
                return false;
            }
            if (!Pooled(lease) && Directory.Exists(lease.WorkingDirectoryPath))
                return false;
        }

        await DeleteUnchangedBranchAsync(lease, ct);
        try { File.Delete(receipt); } catch (IOException) { }
        PruneEmptyDirectories(root);
        return true;
    }

    /// <summary>
    /// Coordinated receipt cleanup after a safe worktree removal (without --force and without deleting branches).
    /// Only removes the receipt when the checkout directory is already gone.
    /// </summary>
    internal async Task<bool> TryDeleteReceiptAfterRemovalAsync(string ws, string id, string leaseId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(leaseId) || !leaseId.StartsWith("iso_", StringComparison.Ordinal) ||
            Path.GetFileName(leaseId) != leaseId)
            return false;

        var root = Root(ws, id);
        var receipt = Path.Combine(root, leaseId + ".json");
        if (!File.Exists(receipt)) return false;

        WorkspaceIsolationLease? lease;
        try
        {
            lease = await AtomicFileWriter.ReadJsonAsync<WorkspaceIsolationLease>(receipt, JsonSerializerOptions.Web, ct);
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException)
        {
            return false;
        }
        if (lease == null || !ValidReceipt(root, receipt, lease))
            return false;
        if (Directory.Exists(lease.WorkingDirectoryPath))
            return false;

        try { File.Delete(receipt); }
        catch (IOException) { return false; }
        PruneEmptyDirectories(root);
        return true;
    }

    /// <summary>Only a matching, host-issued receipt can authorize return.
    /// A historical path alone could already belong to another assignment.</summary>
    public async Task ReclaimClosedAsync(CancellationToken ct, bool includeDedicated = true)
    {
        if (factory == null) return;
        await using var db = await factory.CreateDbContextAsync(ct);
        var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
        var rows = await (from b in db.TaskExecutionBindings
                          join a in db.TaskAssignmentAttempts on b.AssignmentId equals a.AttemptId
                          join t in db.WorkspaceTasks on b.TaskId equals t.TaskId
                          where a.WorkspaceId == t.WorkspaceId && a.TaskId == t.TaskId && a.ReleasedAtUtc != null &&
                              t.ActiveAssignmentId == null && b.Worktree != null && b.Branch != null &&
                              (t.Status == WorkspaceTaskStatus.Closed || t.Status == WorkspaceTaskStatus.Archived ||
                               t.Status == WorkspaceTaskStatus.Completed || t.Status == WorkspaceTaskStatus.Cancelled ||
                               t.Status == WorkspaceTaskStatus.Failed)
                          select new { t.WorkspaceId, t.TaskId, a.AgentId, a.ReleasedAtUtc, b.AssignmentId, b.Worktree, b.Branch })
            .AsNoTracking().ToListAsync(ct);
        foreach (var row in rows)
        {
            foreach (var crew in new[] { false, true })
            {
                var owner = OwnerKey(crew, row.AgentId, row.TaskId, row.AssignmentId);
                await InspectAsync(row.WorkspaceId, row.TaskId, owner, row.Branch!, row.Worktree,
                    includeDedicated && row.ReleasedAtUtc <= cutoff);
            }
        }

        // Stage checkouts have a host receipt but no direct task_execution_bindings row.
        if (includeDedicated)
        {
            var stages = await db.Database.SqlQuery<StageOwner>($"""
                SELECT s.ws WorkspaceId, s.task TaskId, s.id StageId, s.kind Kind
                FROM task_stages s JOIN workspace_tasks t ON s.task=t.task_id AND s.ws=t.workspace_id
                WHERE s.kind IN ('implement','plan','research') AND s.state!='running'
                  AND t.active_assignment_id IS NULL
                  AND t.status IN ({(int)WorkspaceTaskStatus.Closed}, {(int)WorkspaceTaskStatus.Archived},
                      {(int)WorkspaceTaskStatus.Completed}, {(int)WorkspaceTaskStatus.Cancelled}, {(int)WorkspaceTaskStatus.Failed})
                """).ToListAsync(ct);
            foreach (var stage in stages)
            {
                var owner = "stage:" + stage.TaskId + (stage.Kind == "implement" ? "" : ":" + stage.StageId);
                await InspectAsync(stage.WorkspaceId, stage.TaskId, owner,
                    BuildTaskBranchName(stage.TaskId, stage.StageId), null, true);
            }
        }

        async Task InspectAsync(string ws, string taskId, string owner, string branch, string? path, bool allowDedicated)
        {
            ct.ThrowIfCancellationRequested();
            var root = Root(ws, owner);
            if (!Directory.Exists(root) || !NoLinks(root)) return;
            foreach (var lease in await ReadLeasesAsync(ws, owner, ct))
            {
                var pooled = Pooled(lease);
                if ((!pooled && !allowDedicated) || lease.GitBranchName != branch || lease.GitRepositoryRoot == null ||
                    (path != null && !TaskStageCheckBinding.SamePath(path, lease.WorkingDirectoryPath)) ||
                    !NoLinks(lease.WorkingDirectoryPath) || !NoLinks(Path.Combine(root, lease.LeaseId + ".json"))) continue;
                try
                {
                    var task = await db.WorkspaceTasks.AsNoTracking().SingleOrDefaultAsync(t =>
                        t.TaskId == taskId && t.WorkspaceId == ws, ct);
                    if (task == null || !TaskStateMachine.IsTerminal(task.Status) ||
                        ((!pooled || path == null) && (task.UpdatedAtUtc > cutoff || task.CompletedAtUtc > cutoff ||
                            task.ArchivedAtUtc > cutoff || task.FailedAtUtc > cutoff)) ||
                        (await TaskConclusionGate.ReadAsync(db, task, ct)).Busy) continue;
                    if (await db.Database.SqlQuery<int>($"""
                        SELECT 1 AS Value FROM task_stages WHERE ws={ws} AND task={taskId} AND state='running'
                        """).AnyAsync(ct)) continue;
                    if (await db.TaskExecutionBindings.AnyAsync(b => b.TaskId != taskId &&
                        EF.Functions.Collate(b.Worktree!, "NOCASE") == lease.WorkingDirectoryPath, ct)) continue;
                    var merged = await RunGitAsync(lease.GitRepositoryRoot,
                        ["merge-base", "--is-ancestor", "refs/heads/" + branch, "HEAD"], ct);
                    if (merged.ExitCode != 0) continue;
                    if (pooled)
                    {
                        await isolation.ReleaseAsync(lease with { RequireCleanWorktree = true }, false, ct);
                        File.Delete(Path.Combine(root, lease.LeaseId + ".json"));
                        continue;
                    }

                    var repo = await GitRepository.OpenAsync(lease.GitRepositoryRoot, ct: ct);
                    if (repo == null) continue;
                    var linked = await GitRepository.OpenAsync(lease.GitRepositoryRoot, lease.WorkingDirectoryPath, ct: ct);
                    if (linked == null || (await linked.ReadLifecycleAsync(ct))?.State == "active" ||
                        !await TaskStageCheckBinding.OnBranchAsync(lease.WorkingDirectoryPath, branch, ct)) continue;
                    // The writer rechecks dirty/ignored/hidden files, nested repositories, Git operations
                    // and locks under the repository lifecycle lock. Never force removal or delete the branch.
                    if (WorkspaceGitWorktreeService.HasOpenFileHandles(lease.WorkingDirectoryPath, ct)) continue;
                    await new GitWriteProcess(repo).RemoveWorktreeAsync(lease.WorkingDirectoryPath,
                        protectedDirectories: WorkspaceGitWorktreeService.CollectProtectedDirectories(paths.DataRoot), ct: ct);
                    await TryDeleteReceiptAfterRemovalAsync(ws, owner, lease.LeaseId, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TaskStoreException or TimeoutException)
                {
                    logger?.LogWarning("Worktree retained for task {TaskId}, lease {LeaseId}: {Reason}",
                        taskId, lease.LeaseId, ex is GitWriteException git ? git.Code : ex.GetType().Name);
                }
            }
        }
    }

    private sealed record StageOwner(string WorkspaceId, string TaskId, string StageId, string Kind);

    internal async Task<int> ReleaseAsync(string ws, string id, CancellationToken ct)
    {
        var root = Root(ws, id);
        if (!Directory.Exists(root)) return 0;
        var count = 0;
        foreach (var receipt in Directory.EnumerateFiles(root, "iso_*.json"))
        {
            var lease = await AtomicFileWriter.ReadJsonAsync<WorkspaceIsolationLease>(receipt, JsonSerializerOptions.Web, ct);
            if (lease == null || !ValidReceipt(root, receipt, lease))
                throw new InvalidDataException("Invalid crew lease.");
            await isolation.ReleaseAsync(lease with { RequireCleanWorktree = true }, false, ct);
            if (!Pooled(lease) && Directory.Exists(lease.WorkingDirectoryPath)) throw new IOException("Worktree still in use.");
            await DeleteUnchangedBranchAsync(lease, ct);
            File.Delete(receipt);
            count++;
        }
        PruneEmptyDirectories(root);
        return count;
    }

    private static async Task<WorkspaceIsolationLease> RenameBranchAsync(
        WorkspaceIsolationLease lease, string desiredBranch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(lease.GitBranchName))
            throw new InvalidOperationException("隔离工作树缺少分支信息。");
        if (string.Equals(lease.GitBranchName, desiredBranch, StringComparison.Ordinal))
            return lease;

        var rename = await RunGitAsync(lease.WorkingDirectoryPath, ["branch", "-m", lease.GitBranchName, desiredBranch], ct);
        if (rename.ExitCode == 0)
            return lease with { GitBranchName = desiredBranch };

        var exists = await RunGitAsync(lease.WorkingDirectoryPath,
            ["show-ref", "--verify", "--quiet", "refs/heads/" + desiredBranch], ct);
        if (exists.ExitCode == 0)
        {
            var unique = $"{desiredBranch}-{Guid.NewGuid():N}"[..Math.Min(104, desiredBranch.Length + 7)];
            var retry = await RunGitAsync(lease.WorkingDirectoryPath, ["branch", "-m", lease.GitBranchName, unique], ct);
            if (retry.ExitCode == 0)
                return lease with { GitBranchName = unique };
            throw new InvalidOperationException($"无法重命名隔离工作树分支：{retry.StdErr.Trim()}");
        }

        throw new InvalidOperationException($"无法重命名隔离工作树分支：{rename.StdErr.Trim()}");
    }

    private static async Task<bool> IsCleanAndUnchangedAsync(WorkspaceIsolationLease lease, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(lease.BaseCommitSha))
            return false;

        if (!Directory.Exists(lease.WorkingDirectoryPath))
        {
            // Missing checkout directory: clean up receipt/branch only if the branch has no new commits.
            if (string.IsNullOrWhiteSpace(lease.GitRepositoryRoot) || string.IsNullOrWhiteSpace(lease.GitBranchName))
                return false;
            var tip = await RunGitAsync(lease.GitRepositoryRoot,
                ["rev-parse", "--verify", "refs/heads/" + lease.GitBranchName], ct);
            return tip.ExitCode != 0 ||
                string.Equals(tip.StdOut.Trim(), lease.BaseCommitSha.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        var status = await RunGitAsync(lease.WorkingDirectoryPath, ["status", "--porcelain", "--untracked-files=all"], ct);
        if (status.ExitCode != 0 || !string.IsNullOrWhiteSpace(status.StdOut))
            return false;

        var head = await RunGitAsync(lease.WorkingDirectoryPath, ["rev-parse", "HEAD"], ct);
        return head.ExitCode == 0 &&
            string.Equals(head.StdOut.Trim(), lease.BaseCommitSha.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task DeleteUnchangedBranchAsync(WorkspaceIsolationLease lease, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(lease.GitRepositoryRoot) ||
            string.IsNullOrWhiteSpace(lease.GitBranchName) ||
            string.IsNullOrWhiteSpace(lease.BaseCommitSha) ||
            !Directory.Exists(lease.GitRepositoryRoot))
            return;

        var branchRef = "refs/heads/" + lease.GitBranchName;
        var tip = await RunGitAsync(lease.GitRepositoryRoot, ["rev-parse", "--verify", branchRef], ct);
        if (tip.ExitCode != 0) return;
        if (!string.Equals(tip.StdOut.Trim(), lease.BaseCommitSha.Trim(), StringComparison.OrdinalIgnoreCase))
            return; // Commits exist on this branch: retain for review/merge.

        var deleted = await RunGitAsync(lease.GitRepositoryRoot, ["branch", "-d", lease.GitBranchName], ct);
        if (deleted.ExitCode == 0) return;

        // Re-verify tip == BaseCommitSha before fallback -D (e.g. if repo HEAD moved to another branch).
        var recheck = await RunGitAsync(lease.GitRepositoryRoot, ["rev-parse", "--verify", branchRef], ct);
        if (recheck.ExitCode == 0 &&
            string.Equals(recheck.StdOut.Trim(), lease.BaseCommitSha.Trim(), StringComparison.OrdinalIgnoreCase))
            await RunGitAsync(lease.GitRepositoryRoot, ["branch", "-D", lease.GitBranchName], ct);
    }

    private static void PruneEmptyDirectories(string root)
    {
        if (!Directory.Exists(root)) return;
        try
        {
            var directories = Directory.EnumerateDirectories(root, "*", new EnumerationOptions
                { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .OrderByDescending(path => path.Length)
                .Append(root);
            foreach (var dir in directories)
            {
                if (!Directory.Exists(dir)) continue;
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-empty or concurrently busy directory: leave untouched.
        }
    }

    private static bool NoLinks(string full)
    {
        for (string? part = full; part != null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return false;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return true;
    }

    private static string SanitizeBranchToken(string value, int maxLength, string fallback)
    {
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var ch in value)
        {
            if (char.IsAsciiLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
            if (sb.Length >= maxLength)
                break;
        }
        return sb.Length > 0 ? sb.ToString() : fallback;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitAsync(
        string workingDirectory, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        process.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(GitTimeout);
        var stdOut = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stdErr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        return (process.ExitCode, await stdOut, await stdErr);
    }
}
