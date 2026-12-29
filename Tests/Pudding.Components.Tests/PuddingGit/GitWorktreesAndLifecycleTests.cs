using System.Diagnostics;
using System.Text.Json;
using PuddingGit;

namespace PuddingGitTests;

[TestClass, TestCategory("Component.PuddingGit")]
public sealed class GitWorktreesAndLifecycleTests
{
    private readonly string _sandbox = Directory.CreateTempSubdirectory("git-wt-").FullName;
    private string RepoRoot => Path.Combine(_sandbox, "repo");
    private string FilePath(string name) => Path.Combine(RepoRoot, name);

    [TestCleanup]
    public void Cleanup()
    {
        if (!Directory.Exists(_sandbox)) return;
        foreach (var file in Directory.EnumerateFiles(_sandbox, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_sandbox, true);
    }

    private string GitIn(string dir, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        foreach (var arg in new[] { "-c", "user.name=test", "-c", "user.email=test@example.org", "-c", "core.hooksPath=/dev/null" }.Concat(args))
            info.ArgumentList.Add(arg);
        using var p = Process.Start(info)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.AreEqual(0, p.ExitCode, p.StandardError.ReadToEnd());
        return output.Trim();
    }

    private async Task<GitRepository> InitAsync()
    {
        Directory.CreateDirectory(RepoRoot);
        GitIn(RepoRoot, "init", "-b", "main");
        File.WriteAllText(FilePath(".gitignore"), "bin/\nobj/\nnode_modules/\n.env\n");
        File.WriteAllText(FilePath("readme.md"), "hello\n");
        GitIn(RepoRoot, "add", "-A");
        GitIn(RepoRoot, "commit", "-m", "initial");
        return (await GitRepository.OpenAsync(RepoRoot))!;
    }

    [TestMethod]
    public async Task AllWorktreesParsesMainLinkedLockedDetachedAndPrunable()
    {
        var repo = await InitAsync();
        var lockedDir = Path.Combine(_sandbox, "wt-locked");
        var detachedDir = Path.Combine(_sandbox, "wt-detached");
        var prunableDir = Path.Combine(_sandbox, "wt-prunable");

        GitIn(RepoRoot, "worktree", "add", "--lock", "--reason", "in use", "-b", "feat/locked", lockedDir);
        GitIn(RepoRoot, "worktree", "add", "--detach", detachedDir);
        GitIn(RepoRoot, "worktree", "add", "-b", "feat/prunable", prunableDir);
        Directory.Delete(prunableDir, true);

        var all = await repo.AllWorktreesAsync();
        Assert.HasCount(4, all.Items);

        var main = all.Items.Single(t => t.Main);
        Assert.AreEqual("main", main.Branch);
        Assert.IsFalse(main.Locked);

        var locked = all.Items.Single(t => t.Branch == "feat/locked");
        Assert.IsTrue(locked.Locked);
        Assert.AreEqual("in use", locked.LockReason);

        var detached = all.Items.Single(t => t.Detached);
        Assert.IsNull(detached.Branch);

        var prunable = all.Items.Single(t => t.Prunable);
        Assert.AreEqual("feat/prunable", prunable.Branch);

        // WorktreesAsync preserves existing projection (excludes prunable)
        var activeOnly = await repo.WorktreesAsync();
        Assert.HasCount(3, activeOnly.Items);
        Assert.IsFalse(activeOnly.Items.Any(t => t.Prunable));
    }

    [TestMethod]
    public async Task LifecycleLockCreatesRemovesRespectsExternalLockAndSerializesInProcess()
    {
        var repo = await InitAsync();
        var lockFile = FilePath(".git/pudding-lifecycle.lock");

        // Acquire & release
        using (var held = await GitLifecycleLock.AcquireAsync(repo))
        {
            Assert.IsTrue(File.Exists(lockFile));
        }
        Assert.IsFalse(File.Exists(lockFile));

        // Existing external lock (e.g. Tools/Dev/worktree.py) is never broken
        File.WriteAllText(lockFile, "external");
        try
        {
            var ex = await Assert.ThrowsAsync<GitWriteException>(() => GitLifecycleLock.AcquireAsync(repo));
            Assert.AreEqual("repo_busy_locked", ex.Code);
            Assert.IsTrue(File.Exists(lockFile), "Must never delete a pre-existing lock file");
        }
        finally
        {
            File.Delete(lockFile);
        }

        // In-process concurrency serializes cleanly
        var first = await GitLifecycleLock.AcquireAsync(repo);
        var secondTask = Task.Run(async () =>
        {
            using var second = await GitLifecycleLock.AcquireAsync(repo);
            return File.Exists(lockFile);
        });
        await Task.Delay(50);
        Assert.IsFalse(secondTask.IsCompleted);
        first.Dispose();
        Assert.IsTrue(await secondTask);
        Assert.IsFalse(File.Exists(lockFile));
    }

    [TestMethod]
    public async Task AddWorktreeLifecycleReadWriteFinishAndSchemaMatchWorktreePy()
    {
        var repo = await InitAsync();
        var writer = new GitWriteProcess(repo);
        var wtDir = Path.Combine(_sandbox, "wt-feature");

        var created = await writer.AddWorktreeAsync(wtDir, "feat/s1", createBranch: true,
            lifecycle: new GitLifecycleRegistration("#486_01", "agent-a", "implement s1"));
        Assert.AreEqual("feat/s1", created.Branch);
        Assert.IsFalse(created.Main);
        Assert.IsTrue(Directory.Exists(wtDir));

        // Main repo returns null lifecycle
        Assert.IsNull(await repo.ReadLifecycleAsync());

        // Linked worktree reads exact #449 schema
        var linked = (await GitRepository.OpenAsync(RepoRoot, wtDir))!;
        var lc = await linked.ReadLifecycleAsync();
        Assert.IsNotNull(lc);
        Assert.AreEqual(Path.GetFullPath(wtDir), lc.Path);
        Assert.AreEqual("feat/s1", lc.Branch);
        Assert.AreEqual("#486_01", lc.Task);
        Assert.AreEqual("agent-a", lc.Agent);
        Assert.AreEqual("implement s1", lc.Purpose);
        Assert.AreEqual("active", lc.State);
        Assert.IsNull(lc.Finished);
        Assert.IsNull(lc.Head);
        Assert.IsNull(lc.Activity);

        // Verify raw JSON property names match Tools/Dev/worktree.py
        var adminJsonPath = Path.Combine(RepoRoot, ".git", "worktrees", Path.GetFileName(wtDir), "pudding-lifecycle.json");
        using (var doc = JsonDocument.Parse(File.ReadAllText(adminJsonPath)))
        {
            Assert.AreEqual("active", doc.RootElement.GetProperty("state").GetString());
            Assert.AreEqual("#486_01", doc.RootElement.GetProperty("task").GetString());
            Assert.AreEqual("agent-a", doc.RootElement.GetProperty("agent").GetString());
            Assert.IsFalse(doc.RootElement.TryGetProperty("head", out _));
        }

        // Different owner rejected with worktree_occupied; same owner updates cleanly
        Assert.AreEqual("worktree_occupied",
            (await Assert.ThrowsAsync<GitWriteException>(() =>
                writer.WriteLifecycleAsync(wtDir, new("#999", "agent-b", "steal")))).Code);

        var refreshed = await writer.WriteLifecycleAsync(wtDir, new("#486_01", "agent-a", "updated purpose"));
        Assert.AreEqual("updated purpose", refreshed.Purpose);
        Assert.AreEqual(lc.Created, refreshed.Created);

        // FinishLifecycleAsync sets accepted + head + activity nanoseconds
        var finished = await writer.FinishLifecycleAsync(wtDir, accepted: true);
        Assert.AreEqual("accepted", finished.State);
        Assert.AreEqual(created.Head, finished.Head);
        Assert.IsNotNull(finished.Finished);
        Assert.AreEqual(linked.LastActivityNanoseconds(), finished.Activity);

        // Branch checked out in linked worktree cannot be switched to or deleted from main
        Assert.AreEqual("branch_checked_out_in_other_worktree",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.SwitchBranchAsync("feat/s1"))).Code);
        Assert.AreEqual("branch_checked_out_in_other_worktree",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.DeleteBranchAsync("feat/s1"))).Code);

        // Tampered lifecycle file raises invalid_lifecycle
        File.WriteAllText(adminJsonPath, """{"path":"C:\\wrong","branch":"feat/s1","task":"1","agent":"a","purpose":"p","state":"active","created":"2026-01-01T00:00:00Z","used":"2026-01-01T00:00:00Z"}""");
        var badLc = await Assert.ThrowsAsync<GitReadException>(() => linked.ReadLifecycleAsync());
        Assert.AreEqual("invalid_lifecycle", badLc.Code);
    }

    [TestMethod]
    public async Task RemoveWorktreeEnforcesAllSafetyGuardsAndPreservesBranch()
    {
        var repo = await InitAsync();
        var writer = new GitWriteProcess(repo);
        var wtDir = Path.Combine(_sandbox, "wt-safe");

        await writer.AddWorktreeAsync(wtDir, "feat/removable", createBranch: true);
        var linked = (await GitRepository.OpenAsync(RepoRoot, wtDir))!;

        // 1. Main worktree cannot be removed
        Assert.AreEqual("worktree_protected",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.RemoveWorktreeAsync(RepoRoot))).Code);

        // 2. Protected directory list blocks removal
        Assert.AreEqual("worktree_protected",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.RemoveWorktreeAsync(wtDir, protectedDirectories: [wtDir]))).Code);

        // 3. Dirty worktree (untracked file) blocked -> worktree_dirty, file preserved
        var dirtyFile = Path.Combine(wtDir, "unsaved.txt");
        File.WriteAllText(dirtyFile, "keep me");
        Assert.AreEqual("worktree_dirty",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.RemoveWorktreeAsync(wtDir))).Code);
        Assert.IsTrue(File.Exists(dirtyFile));
        File.Delete(dirtyFile);

        // 4. Disallowed ignored file (.env) blocked even when includeBuildOutputs=true
        var envFile = Path.Combine(wtDir, ".env");
        File.WriteAllText(envFile, "SECRET=1");
        Assert.AreEqual("worktree_protected",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.RemoveWorktreeAsync(wtDir, includeBuildOutputs: true))).Code);
        File.Delete(envFile);

        // 5. Hidden index entry (skip-worktree) blocked
        GitIn(wtDir, "update-index", "--skip-worktree", "readme.md");
        var hiddenInspect = await linked.InspectWorktreeAsync();
        Assert.IsTrue(hiddenInspect.HasHiddenIndexEntries);
        Assert.AreEqual("worktree_protected",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.RemoveWorktreeAsync(wtDir))).Code);
        GitIn(wtDir, "update-index", "--no-skip-worktree", "readme.md");

        // 6. Nested git repository blocked even inside ignored bin/
        var nestedDir = Path.Combine(wtDir, "bin", "nested");
        Directory.CreateDirectory(nestedDir);
        GitIn(nestedDir, "init", "-b", "main");
        var nestedInspect = await linked.InspectWorktreeAsync(includeBuildOutputs: true, estimateSize: true);
        Assert.IsTrue(nestedInspect.HasNestedRepository);
        Assert.IsNull(nestedInspect.EstimatedBytes);
        Assert.AreEqual("worktree_protected",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.RemoveWorktreeAsync(wtDir, includeBuildOutputs: true))).Code);
        foreach (var f in Directory.EnumerateFiles(nestedDir, "*", SearchOption.AllDirectories))
            File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(nestedDir, true);

        // 7. Ignored build cache (bin/) blocked by default, allowed when includeBuildOutputs=true
        File.WriteAllText(Path.Combine(wtDir, "bin", "temp.dll"), "12345");
        var cacheBlocked = await linked.InspectWorktreeAsync(includeBuildOutputs: false, estimateSize: true);
        Assert.IsTrue(cacheBlocked.HasDisallowedIgnored);
        Assert.IsGreaterThan(0L, cacheBlocked.EstimatedBytes!.Value);
        Assert.AreEqual("worktree_protected",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.RemoveWorktreeAsync(wtDir, includeBuildOutputs: false))).Code);

        // 8. Locked worktree blocked
        GitIn(RepoRoot, "worktree", "lock", wtDir);
        Assert.AreEqual("worktree_protected",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.RemoveWorktreeAsync(wtDir, includeBuildOutputs: true))).Code);
        GitIn(RepoRoot, "worktree", "unlock", wtDir);

        // 9. Clean removal with includeBuildOutputs=true succeeds, deletes directory, preserves local branch
        await writer.RemoveWorktreeAsync(wtDir, includeBuildOutputs: true);
        Assert.IsFalse(Directory.Exists(wtDir));
        Assert.IsTrue((await repo.BranchesAsync()).Items.Any(b => b.Name == "feat/removable"));
    }

    [TestMethod]
    public async Task AddWorktreeRejectsInvalidAndOverlappingPaths()
    {
        var repo = await InitAsync();
        var writer = new GitWriteProcess(repo);

        // Relative path rejected
        Assert.AreEqual("invalid_git_argument",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.AddWorktreeAsync("relative-dir", "feat/r", createBranch: true))).Code);

        // Path inside existing worktree rejected
        Assert.AreEqual("invalid_worktree",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.AddWorktreeAsync(Path.Combine(RepoRoot, "sub-wt"), "feat/r", createBranch: true))).Code);

        // Existing path rejected
        var existing = Path.Combine(_sandbox, "already-there");
        Directory.CreateDirectory(existing);
        Assert.AreEqual("worktree_path_exists",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.AddWorktreeAsync(existing, "feat/r", createBranch: true))).Code);
    }
}
