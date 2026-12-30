using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingWorkspaceIsolation;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingWorkspaceIsolationTests;

[TestClass]
[TestCategory("Component.PuddingWorkspaceIsolation")]
[TestCategory("Domain.Governance")]
public sealed class WorkspaceIsolationManagerTests
{
    private string tempRoot = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "pudding-iso-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(tempRoot))
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(tempRoot, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }
    }

    [TestMethod]
    public async Task DirectoryWeakIsolation_IsolatesAndPropagatesUpstreamFiles()
    {
        var manager = new WorkspaceIsolationManager();
        var storage = Path.Combine(tempRoot, "storage");
        var workspace = Path.Combine(tempRoot, "plain-ws");
        Directory.CreateDirectory(workspace);

        var lease1 = await manager.AcquireAsync(new WorkspaceIsolationAcquireRequest
        {
            WorkspaceRoot = workspace,
            PipelineStorageRoot = storage,
            RunId = "run-001",
            NodeId = "collect",
            Policy = new WorkspaceIsolationPolicy { Mode = WorkspaceIsolationMode.DirectoryWeakIsolation }
        });

        await File.WriteAllTextAsync(Path.Combine(lease1.WorkingDirectoryPath, "issue.json"), "{\"id\":42}");
        var snap1 = await manager.CaptureSnapshotAsync(lease1);
        Assert.IsTrue(snap1.HasChanges);
        CollectionAssert.Contains(snap1.ChangedFiles.ToArray(), "issue.json");

        var lease2 = await manager.AcquireAsync(new WorkspaceIsolationAcquireRequest
        {
            WorkspaceRoot = workspace,
            PipelineStorageRoot = storage,
            RunId = "run-001",
            NodeId = "fix",
            UpstreamLease = lease1,
            Policy = new WorkspaceIsolationPolicy { Mode = WorkspaceIsolationMode.DirectoryWeakIsolation }
        });

        Assert.AreNotEqual(lease1.WorkingDirectoryPath, lease2.WorkingDirectoryPath);
        Assert.IsTrue(File.Exists(Path.Combine(lease2.WorkingDirectoryPath, "issue.json")));

        // 修改下游不污染上游
        await File.WriteAllTextAsync(Path.Combine(lease2.WorkingDirectoryPath, "issue.json"), "{\"id\":99}");
        Assert.AreEqual("{\"id\":42}", await File.ReadAllTextAsync(Path.Combine(lease1.WorkingDirectoryPath, "issue.json")));
    }

    [TestMethod]
    public async Task NonGitWorkspace_DegradesToDirectoryWeakIsolationWhenFallbackEnabled()
    {
        var manager = new WorkspaceIsolationManager();
        var storage = Path.Combine(tempRoot, "storage");
        var plainWorkspace = Path.Combine(tempRoot, "not-git");
        Directory.CreateDirectory(plainWorkspace);

        var lease = await manager.AcquireAsync(new WorkspaceIsolationAcquireRequest
        {
            WorkspaceRoot = plainWorkspace,
            PipelineStorageRoot = storage,
            RunId = "run-fallback",
            NodeId = "fix",
            Policy = new WorkspaceIsolationPolicy
            {
                Mode = WorkspaceIsolationMode.IsolatePerNode,
                FallbackMode = WorkspaceIsolationMode.DirectoryWeakIsolation
            }
        });

        Assert.AreEqual(WorkspaceIsolationMode.DirectoryWeakIsolation, lease.EffectiveMode);
        Assert.IsTrue(lease.DegradedToFallback);
        Assert.IsTrue(Directory.Exists(lease.WorkingDirectoryPath));
    }

    [TestMethod]
    public async Task GitWorktree_IsolatesBranchesChainsDownstreamAndCleansUp()
    {
        var repo = Path.Combine(tempRoot, "repo");
        var storage = Path.Combine(tempRoot, "storage");
        await InitTempGitRepoAsync(repo);

        var manager = new WorkspaceIsolationManager();
        var fixLease = await manager.AcquireAsync(new WorkspaceIsolationAcquireRequest
        {
            WorkspaceRoot = repo,
            PipelineStorageRoot = storage,
            RunId = "run-git-1",
            NodeId = "fix-code",
            Policy = new WorkspaceIsolationPolicy { Mode = WorkspaceIsolationMode.IsolatePerNode }
        });

        Assert.AreEqual(WorkspaceIsolationMode.IsolatePerNode, fixLease.EffectiveMode);
        Assert.IsFalse(fixLease.DegradedToFallback);
        Assert.IsTrue(Directory.Exists(fixLease.WorkingDirectoryPath));
        Assert.AreNotEqual(Path.GetFullPath(repo), Path.GetFullPath(fixLease.WorkingDirectoryPath));

        // 在 fix worktree 修改文件，主仓库保持干净
        await File.WriteAllTextAsync(Path.Combine(fixLease.WorkingDirectoryPath, "fix.txt"), "patched");
        Assert.IsFalse(File.Exists(Path.Combine(repo, "fix.txt")));

        var fixSnap = await manager.CaptureSnapshotAsync(fixLease, commitChanges: true, commitMessage: "fix bug");
        Assert.IsTrue(fixSnap.HasChanges);
        Assert.AreNotEqual(fixSnap.BaseCommitSha, fixSnap.HeadCommitSha);
        CollectionAssert.Contains(fixSnap.ChangedFiles.ToArray(), "fix.txt");

        // 下游节点基于上游提交创建新 worktree，能看到上游改动且独立隔离
        var updatedFixLease = fixLease with { HeadCommitSha = fixSnap.HeadCommitSha };
        var reviewLease = await manager.AcquireAsync(new WorkspaceIsolationAcquireRequest
        {
            WorkspaceRoot = repo,
            PipelineStorageRoot = storage,
            RunId = "run-git-1",
            NodeId = "review",
            UpstreamLease = updatedFixLease,
            Policy = new WorkspaceIsolationPolicy { Mode = WorkspaceIsolationMode.IsolatePerNode }
        });

        Assert.AreNotEqual(fixLease.WorkingDirectoryPath, reviewLease.WorkingDirectoryPath);
        Assert.IsTrue(File.Exists(Path.Combine(reviewLease.WorkingDirectoryPath, "fix.txt")));

        // 串行共享模式在单消费者时复用，在并发扇出（UpstreamConsumerCount > 1）时自动升格为独立 worktree
        var sharedLease = await manager.AcquireAsync(new WorkspaceIsolationAcquireRequest
        {
            WorkspaceRoot = repo,
            PipelineStorageRoot = storage,
            RunId = "run-git-1",
            NodeId = "test-serial",
            UpstreamLease = updatedFixLease,
            UpstreamConsumerCount = 1,
            Policy = new WorkspaceIsolationPolicy { Mode = WorkspaceIsolationMode.ShareSerialWorktree }
        });
        Assert.AreEqual(WorkspaceIsolationMode.ShareSerialWorktree, sharedLease.EffectiveMode);
        Assert.AreEqual(fixLease.WorkingDirectoryPath, sharedLease.WorkingDirectoryPath);

        var parallelLease = await manager.AcquireAsync(new WorkspaceIsolationAcquireRequest
        {
            WorkspaceRoot = repo,
            PipelineStorageRoot = storage,
            RunId = "run-git-1",
            NodeId = "test-parallel",
            UpstreamLease = updatedFixLease,
            UpstreamConsumerCount = 2,
            Policy = new WorkspaceIsolationPolicy { Mode = WorkspaceIsolationMode.ShareSerialWorktree }
        });
        Assert.AreEqual(WorkspaceIsolationMode.IsolatePerNode, parallelLease.EffectiveMode);
        Assert.AreNotEqual(fixLease.WorkingDirectoryPath, parallelLease.WorkingDirectoryPath);

        // 释放全部 worktree
        await manager.ReleaseAsync(sharedLease);
        Assert.IsTrue(Directory.Exists(fixLease.WorkingDirectoryPath), "Releasing shared lease must not delete owner directory.");
        await manager.ReleaseAsync(parallelLease, removeBranch: true);
        await manager.ReleaseAsync(reviewLease, removeBranch: true);
        await manager.ReleaseAsync(fixLease, removeBranch: true);
        Assert.IsFalse(Directory.Exists(fixLease.WorkingDirectoryPath));
    }

    [TestMethod]
    public async Task IsPathWithinLease_RejectsTraversalOutsideWorkingDirectory()
    {
        var manager = new WorkspaceIsolationManager();
        var lease = await manager.AcquireAsync(new WorkspaceIsolationAcquireRequest
        {
            WorkspaceRoot = tempRoot,
            PipelineStorageRoot = Path.Combine(tempRoot, "storage"),
            RunId = "run-path",
            NodeId = "node-a",
            Policy = new WorkspaceIsolationPolicy { Mode = WorkspaceIsolationMode.DirectoryWeakIsolation }
        });

        Assert.IsTrue(manager.IsPathWithinLease(lease, "sub/file.cs"));
        Assert.IsTrue(manager.IsPathWithinLease(lease, Path.Combine(lease.WorkingDirectoryPath, "a.txt")));
        Assert.IsFalse(manager.IsPathWithinLease(lease, "../escape.txt"));
        Assert.IsFalse(manager.IsPathWithinLease(lease, tempRoot));
    }

    [TestMethod]
    public async Task WarmPool_BoundsSlotsProtectsEditsAndReusesCache()
    {
        var repo = Path.Combine(tempRoot, "repo");
        await InitTempGitRepoAsync(repo);
        var pool = new WarmWorktreePool(Path.Combine(tempRoot, "pool"), 1);
        var manager = new WorkspaceIsolationManager(pool);
        var request = new WorkspaceIsolationAcquireRequest
        {
            WorkspaceRoot = repo, PipelineStorageRoot = tempRoot, PoolWorkspaceId = "ws",
            RunId = "first", NodeId = "implement"
        };
        var first = await manager.AcquireAsync(request);
        Assert.IsTrue(pool.Owns(first));
        await Assert.ThrowsAsync<IOException>(() => manager.AcquireAsync(request));
        var dirty = Path.Combine(first.WorkingDirectoryPath, "edit.txt");
        File.WriteAllText(dirty, "keep");
        await Assert.ThrowsAsync<IOException>(() => manager.ReleaseAsync(first));
        Assert.AreEqual("keep", File.ReadAllText(dirty));
        File.Delete(dirty);
        var cache = Path.Combine(first.WorkingDirectoryPath, "obj");
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "asset"), "hot");
        File.AppendAllText(Path.Combine(repo, ".git", "info", "exclude"), "\nobj/\n");
        await manager.ReleaseAsync(first);
        var next = await manager.AcquireAsync(request with { RunId = "second" });
        Assert.AreEqual(first.WorkingDirectoryPath, next.WorkingDirectoryPath);
        Assert.AreNotEqual(first.GitBranchName, next.GitBranchName);
        Assert.AreEqual("hot", File.ReadAllText(Path.Combine(cache, "asset")));
        await manager.ReleaseAsync(first);
        Assert.IsTrue(pool.Owns(next));
        Assert.AreEqual((1, 1, 0), await pool.InspectAsync(false, default));
        await manager.ReleaseAsync(next);
        Assert.AreEqual((1, 0, 0), await pool.InspectAsync(false, default));
    }

    [TestMethod]
    public async Task WarmPool_RepairsOnlyExpiredInitializationAndPreviewIsReadOnly()
    {
        var repo = Path.Combine(tempRoot, "repo");
        await InitTempGitRepoAsync(repo);
        var pool = new WarmWorktreePool(Path.Combine(tempRoot, "pool"), 1);
        var lease = await new WorkspaceIsolationManager(pool).AcquireAsync(new WorkspaceIsolationAcquireRequest
        {
            WorkspaceRoot = repo, PipelineStorageRoot = tempRoot, PoolWorkspaceId = "ws",
            RunId = "run", NodeId = "test"
        });
        var path = lease.WorkingDirectoryPath;
        var receipt = path + ".json";
        File.WriteAllText(receipt, File.ReadAllText(receipt).Replace("false", "true"));
        await RunGitAsync(repo, ["worktree", "lock", "--reason", "initializing", path]);
        var locked = Directory.GetFiles(Path.Combine(repo, ".git", "worktrees"), "locked", SearchOption.AllDirectories).Single();
        Assert.AreEqual((1, 1, 0), await pool.InspectAsync(true, default));
        foreach (var file in new[] { receipt, locked }) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
        Assert.AreEqual((1, 1, 1), await pool.InspectAsync(false, default));
        Assert.IsTrue(File.Exists(locked));
        await pool.InspectAsync(true, default);
        Assert.IsFalse(File.Exists(locked));
        Assert.IsFalse(Directory.Exists(path));
    }

    private static async Task InitTempGitRepoAsync(string repoPath)
    {
        Directory.CreateDirectory(repoPath);
        await RunGitAsync(repoPath, ["init"]);
        await File.WriteAllTextAsync(Path.Combine(repoPath, "README.md"), "hello");
        await RunGitAsync(repoPath, ["add", "."]);
        await RunGitAsync(repoPath, ["-c", "user.name=Test", "-c", "user.email=test@local", "commit", "-m", "init", "--no-gpg-sign"]);
    }

    private static async Task RunGitAsync(string dir, string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi)!;
        await proc.WaitForExitAsync();
        Assert.AreEqual(0, proc.ExitCode, await proc.StandardError.ReadToEndAsync());
    }
}
