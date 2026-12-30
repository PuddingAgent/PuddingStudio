using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingWorkspaceIsolation;

/// <summary>
/// 流水线节点工作区隔离管理器：支持 Git Worktree 强隔离、串行共享/并行自动升格、以及目录弱隔离（ADR-100 D3）。
/// </summary>
public sealed class WorkspaceIsolationManager(WarmWorktreePool? pool = null) : IWorkspaceIsolationManager
{
    public bool IsCurrent(WorkspaceIsolationLease lease) =>
        !WarmWorktreePool.Managed(lease) || pool?.Owns(lease) == true;

    private static readonly TimeSpan GitCommandTimeout = TimeSpan.FromSeconds(30);

    public async Task<WorkspaceIsolationLease> AcquireAsync(
        WorkspaceIsolationAcquireRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.WorkspaceRoot))
            throw new ArgumentException("WorkspaceRoot is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.PipelineStorageRoot))
            throw new ArgumentException("PipelineStorageRoot is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.RunId))
            throw new ArgumentException("RunId is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.NodeId))
            throw new ArgumentException("NodeId is required.", nameof(request));

        var policy = request.Policy ?? new WorkspaceIsolationPolicy();
        var attempt = Math.Max(1, request.Attempt);
        var leaseId = $"iso_{Guid.NewGuid():N}";

        // 1. 显式要求目录弱隔离
        if (policy.Mode == WorkspaceIsolationMode.DirectoryWeakIsolation)
        {
            return AcquireDirectoryIsolation(request, leaseId, attempt, degraded: false);
        }

        // 2. 检查是否为有效 Git 仓库；若否，按 FallbackMode 降级或失败关闭
        var gitRoot = await TryResolveGitRootAsync(request.WorkspaceRoot, cancellationToken);
        if (string.IsNullOrWhiteSpace(gitRoot))
        {
            if (policy.FallbackMode == WorkspaceIsolationMode.DirectoryWeakIsolation)
                return AcquireDirectoryIsolation(request, leaseId, attempt, degraded: true);

            throw new InvalidOperationException(
                $"Workspace '{request.WorkspaceRoot}' is not a Git repository and fallback to directory isolation is disabled.");
        }

        // 3. 串行共享模式：仅当上游也是有效 Git Worktree 且无并行扇出消费者时复用
        if (policy.Mode == WorkspaceIsolationMode.ShareSerialWorktree
            && request.UpstreamLease is not null
            && IsCurrent(request.UpstreamLease)
            && request.UpstreamConsumerCount <= 1
            && request.UpstreamLease.EffectiveMode is WorkspaceIsolationMode.IsolatePerNode or WorkspaceIsolationMode.ShareSerialWorktree
            && Directory.Exists(request.UpstreamLease.WorkingDirectoryPath))
        {
            var currentHead = await TryGetHeadCommitAsync(request.UpstreamLease.WorkingDirectoryPath, cancellationToken);
            return new WorkspaceIsolationLease
            {
                LeaseId = leaseId,
                RunId = request.RunId,
                NodeId = request.NodeId,
                Attempt = attempt,
                EffectiveMode = WorkspaceIsolationMode.ShareSerialWorktree,
                DegradedToFallback = false,
                WorkingDirectoryPath = Path.GetFullPath(request.UpstreamLease.WorkingDirectoryPath),
                GitRepositoryRoot = gitRoot,
                GitBranchName = request.UpstreamLease.GitBranchName,
                BaseCommitSha = currentHead ?? request.UpstreamLease.HeadCommitSha ?? request.UpstreamLease.BaseCommitSha,
                HeadCommitSha = currentHead ?? request.UpstreamLease.HeadCommitSha,
                SharedFromLeaseId = request.UpstreamLease.LeaseId,
                AcquiredAtUtc = DateTimeOffset.UtcNow
            };
        }

        // 4. Git Worktree 独立隔离（IsolatePerNode 或并行自动升格）
        var baseRef = await ResolveBaseCommitAsync(gitRoot, request.UpstreamLease, policy.BaseBranch, cancellationToken);
        if (string.IsNullOrWhiteSpace(baseRef))
        {
            // 空 Git 仓库（无任何 commit）无法建 worktree，降级目录隔离
            if (policy.FallbackMode == WorkspaceIsolationMode.DirectoryWeakIsolation)
                return AcquireDirectoryIsolation(request, leaseId, attempt, degraded: true);

            throw new InvalidOperationException(
                $"Git repository '{gitRoot}' has no commits yet to create a worktree.");
        }

        var shortRun = SanitizeToken(request.RunId, 10);
        var safeNode = SanitizeToken(request.NodeId, 24);
        var uniqueSuffix = Guid.NewGuid().ToString("N")[..6];
        var branchPrefix = string.IsNullOrWhiteSpace(policy.BranchPrefix) ? "pudding/pipe" : policy.BranchPrefix.Trim().TrimEnd('/');
        var branchName = $"{branchPrefix}-{shortRun}/{safeNode}-a{attempt}-{uniqueSuffix}";
        var worktreeDir = Path.GetFullPath(Path.Combine(
            request.PipelineStorageRoot,
            "worktrees",
            shortRun,
            $"{safeNode}-a{attempt}-{uniqueSuffix}"));

        if (pool != null && !string.IsNullOrWhiteSpace(request.PoolWorkspaceId))
        {
            leaseId = $"iso_warm_{Guid.NewGuid():N}";
            worktreeDir = await pool.RentAsync(request.PoolWorkspaceId, gitRoot, leaseId, branchName, baseRef, cancellationToken);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(worktreeDir)!);
            await WarmWorktreePool.CreateAsync(gitRoot, worktreeDir, branchName, baseRef, cancellationToken);
        }

        return new WorkspaceIsolationLease
        {
            LeaseId = leaseId,
            RunId = request.RunId,
            NodeId = request.NodeId,
            Attempt = attempt,
            EffectiveMode = WorkspaceIsolationMode.IsolatePerNode,
            DegradedToFallback = false,
            WorkingDirectoryPath = worktreeDir,
            GitRepositoryRoot = gitRoot,
            GitBranchName = branchName,
            BaseCommitSha = baseRef,
            HeadCommitSha = baseRef,
            AcquiredAtUtc = DateTimeOffset.UtcNow
        };
    }

    public async Task<WorkspaceIsolationSnapshot> CaptureSnapshotAsync(
        WorkspaceIsolationLease lease,
        bool commitChanges = true,
        string? commitMessage = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);

        if (lease.EffectiveMode == WorkspaceIsolationMode.DirectoryWeakIsolation)
        {
            return CaptureDirectorySnapshot(lease);
        }

        if (!IsCurrent(lease)) throw new IOException("工作树已归还，请重新申请。");
        var workDir = lease.WorkingDirectoryPath;
        if (!Directory.Exists(workDir))
        {
            return new WorkspaceIsolationSnapshot
            {
                LeaseId = lease.LeaseId,
                EffectiveMode = lease.EffectiveMode,
                GitBranchName = lease.GitBranchName,
                BaseCommitSha = lease.BaseCommitSha,
                HeadCommitSha = lease.HeadCommitSha,
                ChangedFiles = Array.Empty<string>(),
                DiffSummary = "工作目录已释放或不存在。",
                HasChanges = false,
                EvidenceFingerprint = ComputeSha256($"missing:{lease.LeaseId}")
            };
        }

        var statusResult = await RunGitAsync(workDir, ["status", "--porcelain"], cancellationToken);
        var dirtyLines = statusResult.StdOut
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();

        if (commitChanges && dirtyLines.Length > 0)
        {
            await RunGitAsync(workDir, ["add", "-A"], cancellationToken);
            var msg = string.IsNullOrWhiteSpace(commitMessage)
                ? $"chore(pipeline): snapshot node {lease.NodeId} (attempt {lease.Attempt})"
                : commitMessage.Trim();
            await RunGitAsync(
                workDir,
                ["-c", "user.name=PuddingPipeline", "-c", "user.email=pipeline@pudding.local", "commit", "-m", msg, "--no-gpg-sign"],
                cancellationToken);
        }

        var headCommit = await TryGetHeadCommitAsync(workDir, cancellationToken) ?? lease.HeadCommitSha;
        var changedFiles = new List<string>();
        var diffSummary = string.Empty;

        if (!string.IsNullOrWhiteSpace(lease.BaseCommitSha)
            && !string.IsNullOrWhiteSpace(headCommit)
            && !string.Equals(lease.BaseCommitSha, headCommit, StringComparison.Ordinal))
        {
            var names = await RunGitAsync(workDir, ["diff", "--name-only", $"{lease.BaseCommitSha}..{headCommit}"], cancellationToken);
            changedFiles.AddRange(names.StdOut
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0));

            var stat = await RunGitAsync(workDir, ["diff", "--stat", $"{lease.BaseCommitSha}..{headCommit}"], cancellationToken);
            diffSummary = stat.StdOut.Trim();
        }
        else if (dirtyLines.Length > 0)
        {
            changedFiles.AddRange(dirtyLines.Select(line => line.Length > 3 ? line[3..].Trim() : line));
            diffSummary = string.Join('\n', dirtyLines.Take(40));
        }

        var distinctFiles = changedFiles.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var hasChanges = distinctFiles.Length > 0
            || (!string.IsNullOrWhiteSpace(lease.BaseCommitSha)
                && !string.IsNullOrWhiteSpace(headCommit)
                && !string.Equals(lease.BaseCommitSha, headCommit, StringComparison.Ordinal));

        var fingerprintSource = $"{headCommit}|{string.Join(',', distinctFiles)}|{diffSummary}";

        return new WorkspaceIsolationSnapshot
        {
            LeaseId = lease.LeaseId,
            EffectiveMode = lease.EffectiveMode,
            GitBranchName = lease.GitBranchName,
            BaseCommitSha = lease.BaseCommitSha,
            HeadCommitSha = headCommit,
            ChangedFiles = distinctFiles,
            DiffSummary = diffSummary,
            HasChanges = hasChanges,
            EvidenceFingerprint = ComputeSha256(fingerprintSource),
            CapturedAtUtc = DateTimeOffset.UtcNow
        };
    }

    public async Task ReleaseAsync(
        WorkspaceIsolationLease lease,
        bool removeBranch = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);

        // 共享租约不直接删除上游正在使用的目录
        if (!string.IsNullOrWhiteSpace(lease.SharedFromLeaseId))
            return;

        if (lease.EffectiveMode == WorkspaceIsolationMode.DirectoryWeakIsolation)
        {
            TryDeleteDirectory(lease.WorkingDirectoryPath);
            return;
        }

        if (WarmWorktreePool.Managed(lease))
        {
            if (pool == null) throw new IOException("工作树池不可用。");
            await pool.ReturnAsync(lease, cancellationToken);
            return;
        }
        if (lease.RequireCleanWorktree)
        {
            if (!Directory.Exists(lease.WorkingDirectoryPath)) return;
            if (string.IsNullOrWhiteSpace(lease.GitRepositoryRoot)) throw new IOException("Missing Git repository.");
            var result = await RunGitAsync(lease.GitRepositoryRoot,
                ["worktree", "remove", lease.WorkingDirectoryPath], cancellationToken);
            if (result.ExitCode != 0 || Directory.Exists(lease.WorkingDirectoryPath))
                throw new IOException("Uncommitted changes or busy worktree. Keep the lease for retry.");
            return;
        }

        if (!string.IsNullOrWhiteSpace(lease.GitRepositoryRoot) && Directory.Exists(lease.WorkingDirectoryPath))
        {
            await RunGitAsync(
                lease.GitRepositoryRoot,
                ["worktree", "remove", "--force", lease.WorkingDirectoryPath],
                cancellationToken);
        }

        TryDeleteDirectory(lease.WorkingDirectoryPath);

        if (removeBranch
            && !string.IsNullOrWhiteSpace(lease.GitRepositoryRoot)
            && !string.IsNullOrWhiteSpace(lease.GitBranchName))
        {
            await RunGitAsync(
                lease.GitRepositoryRoot,
                ["branch", "-D", lease.GitBranchName],
                cancellationToken);
        }
    }

    public bool IsPathWithinLease(WorkspaceIsolationLease lease, string candidatePath)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (string.IsNullOrWhiteSpace(candidatePath))
            return false;

        var rootFull = Path.GetFullPath(lease.WorkingDirectoryPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidateFull = Path.IsPathRooted(candidatePath)
            ? Path.GetFullPath(candidatePath)
            : Path.GetFullPath(Path.Combine(rootFull, candidatePath));

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (string.Equals(candidateFull, rootFull, comparison))
            return true;

        return candidateFull.StartsWith(rootFull + Path.DirectorySeparatorChar, comparison);
    }

    private static WorkspaceIsolationLease AcquireDirectoryIsolation(
        WorkspaceIsolationAcquireRequest request,
        string leaseId,
        int attempt,
        bool degraded)
    {
        var shortRun = SanitizeToken(request.RunId, 16);
        var safeNode = SanitizeToken(request.NodeId, 24);
        var uniqueSuffix = Guid.NewGuid().ToString("N")[..6];
        var isolatedDir = Path.GetFullPath(Path.Combine(
            request.PipelineStorageRoot,
            "dirs",
            shortRun,
            $"{safeNode}-a{attempt}-{uniqueSuffix}"));
        Directory.CreateDirectory(isolatedDir);

        // 若上游同样是目录弱隔离，则复制上游产物文件到本节点隔离目录，确保下游可读取且不污染上游
        if (request.UpstreamLease is not null
            && request.UpstreamLease.EffectiveMode == WorkspaceIsolationMode.DirectoryWeakIsolation
            && Directory.Exists(request.UpstreamLease.WorkingDirectoryPath))
        {
            CopyDirectoryRecursive(request.UpstreamLease.WorkingDirectoryPath, isolatedDir);
        }

        return new WorkspaceIsolationLease
        {
            LeaseId = leaseId,
            RunId = request.RunId,
            NodeId = request.NodeId,
            Attempt = attempt,
            EffectiveMode = WorkspaceIsolationMode.DirectoryWeakIsolation,
            DegradedToFallback = degraded,
            WorkingDirectoryPath = isolatedDir,
            AcquiredAtUtc = DateTimeOffset.UtcNow
        };
    }

    private static WorkspaceIsolationSnapshot CaptureDirectorySnapshot(WorkspaceIsolationLease lease)
    {
        if (!Directory.Exists(lease.WorkingDirectoryPath))
        {
            return new WorkspaceIsolationSnapshot
            {
                LeaseId = lease.LeaseId,
                EffectiveMode = lease.EffectiveMode,
                ChangedFiles = Array.Empty<string>(),
                DiffSummary = string.Empty,
                HasChanges = false,
                EvidenceFingerprint = ComputeSha256($"empty-dir:{lease.LeaseId}")
            };
        }

        var root = Path.GetFullPath(lease.WorkingDirectoryPath);
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(full => Path.GetRelativePath(root, full).Replace('\\', '/'))
            .OrderBy(rel => rel, StringComparer.Ordinal)
            .ToArray();

        var sb = new StringBuilder();
        foreach (var rel in files)
        {
            var info = new FileInfo(Path.Combine(root, rel));
            sb.Append(rel).Append(':').Append(info.Length).Append(':').Append(info.LastWriteTimeUtc.Ticks).Append(';');
        }

        return new WorkspaceIsolationSnapshot
        {
            LeaseId = lease.LeaseId,
            EffectiveMode = lease.EffectiveMode,
            ChangedFiles = files,
            DiffSummary = files.Length == 0 ? "目录无文件输出。" : $"共 {files.Length} 个文件：{string.Join(", ", files.Take(20))}",
            HasChanges = files.Length > 0,
            EvidenceFingerprint = ComputeSha256(sb.ToString()),
            CapturedAtUtc = DateTimeOffset.UtcNow
        };
    }

    private static async Task<string?> TryResolveGitRootAsync(string workspaceRoot, CancellationToken ct)
    {
        if (!Directory.Exists(workspaceRoot))
            return null;
        var res = await RunGitAsync(workspaceRoot, ["rev-parse", "--show-toplevel"], ct);
        if (res.ExitCode != 0)
            return null;
        var path = res.StdOut.Trim();
        return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
    }

    private static async Task<string?> TryGetHeadCommitAsync(string workingDirectory, CancellationToken ct)
    {
        var res = await RunGitAsync(workingDirectory, ["rev-parse", "HEAD"], ct);
        if (res.ExitCode != 0)
            return null;
        var sha = res.StdOut.Trim();
        return string.IsNullOrWhiteSpace(sha) ? null : sha;
    }

    private static async Task<string?> ResolveBaseCommitAsync(
        string gitRoot,
        WorkspaceIsolationLease? upstream,
        string? baseBranch,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(upstream?.HeadCommitSha))
            return upstream.HeadCommitSha;

        if (!string.IsNullOrWhiteSpace(baseBranch))
        {
            var res = await RunGitAsync(gitRoot, ["rev-parse", "--verify", baseBranch.Trim()], ct);
            if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StdOut))
                return res.StdOut.Trim();
        }

        return await TryGetHeadCommitAsync(gitRoot, ct);
    }

    internal static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        CancellationToken ct)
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

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(args is ["worktree", "add", ..] ? TimeSpan.FromMinutes(3) : GitCommandTimeout);

        var stdOutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stdErrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch
        {
            try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(5000); } } catch { }
            throw;
        }

        return (process.ExitCode, await stdOutTask, await stdErrTask);
    }

    private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
    {
        foreach (var dir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, dir);
            Directory.CreateDirectory(Path.Combine(targetDir, rel));
        }

        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            var dest = Path.Combine(targetDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // 清理失败不抛出，避免阻断主流程
        }
    }

    private static string SanitizeToken(string value, int maxLength)
    {
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
                sb.Append(char.ToLowerInvariant(ch));
            if (sb.Length >= maxLength)
                break;
        }
        return sb.Length > 0 ? sb.ToString() : "node";
    }

    private static string ComputeSha256(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(bytes);
    }
}
