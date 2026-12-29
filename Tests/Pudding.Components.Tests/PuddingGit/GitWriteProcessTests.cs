using System.Diagnostics;
using PuddingGit;

namespace PuddingGitTests;

[TestClass, TestCategory("Component.PuddingGit")]
public sealed class GitWriteProcessTests
{
    private readonly string _root = Directory.CreateTempSubdirectory("git-write-").FullName;
    private string FilePath(string name) => Path.Combine(_root, name);

    [TestCleanup]
    public void Cleanup()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }

    private string Git(params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = _root,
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
        Git("init", "-b", "main");
        return (await GitRepository.OpenAsync(_root))!;
    }

    [TestMethod]
    public async Task StageUnstageCommitWorkOnEmptyAndNonEmptyRepoWithoutShellOrHooks()
    {
        var repo = await InitAsync();
        var writer = new GitWriteProcess(repo, p => !p.StartsWith("agents/", StringComparison.OrdinalIgnoreCase));

        // Install a pre-commit hook that would fail and create a marker file if ever invoked.
        var hookPath = FilePath(".git/hooks/pre-commit");
        var markerPath = FilePath("hook-ran.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(hookPath)!);
        File.WriteAllText(hookPath, $"#!/bin/sh\necho ran > \"{markerPath.Replace('\\', '/')}\"\nexit 1\n");

        // Empty repo: stage, unstage (git rm --cached), re-stage, commit with shell metacharacters.
        Directory.CreateDirectory(FilePath("中文 路径"));
        File.WriteAllText(FilePath("中文 路径/hello world.txt"), "v1\n");
        await writer.StageAsync(["中文 路径/hello world.txt"]);
        Assert.IsTrue((await repo.StatusAsync()).Changes.Any(c => c.Path == "中文 路径/hello world.txt" && c.Index == "A"));

        await writer.UnstageAsync(["中文 路径/hello world.txt"]);
        Assert.IsTrue((await repo.StatusAsync()).Changes.Any(c => c.Path == "中文 路径/hello world.txt" && c.Index == "?"));

        var nothingStaged = await Assert.ThrowsAsync<GitWriteException>(() =>
            writer.CommitAsync("empty", "Alice", "alice@example.org"));
        Assert.AreEqual("nothing_staged", nothingStaged.Code);

        await writer.StageAsync(["中文 路径/hello world.txt"]);
        string shellPayload = "feat: literal $(echo pwned) & | ; \"quote\" #keep-hash";
        var first = await writer.CommitAsync(shellPayload, "Alice Dev", "alice@example.org");
        Assert.AreEqual("main", first.Branch);
        Assert.AreEqual(shellPayload, first.Subject);
        Assert.AreEqual(8, first.ShortCommit.Length);
        Assert.IsFalse(File.Exists(markerPath), "Git hook must never execute");

        // Tracked repo: modify, stage, unstage (git restore --staged), delete & stage deletion
        File.WriteAllText(FilePath("中文 路径/hello world.txt"), "v2\n");
        await writer.StageAsync(["中文 路径/hello world.txt"]);
        await writer.UnstageAsync(["中文 路径/hello world.txt"]);
        Assert.IsTrue((await repo.StatusAsync()).Changes.Any(c => c.Path == "中文 路径/hello world.txt" && c.Index == "." && c.WorkingTree == "M"));

        File.Delete(FilePath("中文 路径/hello world.txt"));
        await writer.StageAsync(["中文 路径/hello world.txt"]);
        var second = await writer.CommitAsync("remove file", "Alice Dev", "alice@example.org");
        Assert.AreNotEqual(first.Commit, second.Commit);

        // Visibility policy rejects hidden platform paths
        Directory.CreateDirectory(FilePath("agents"));
        File.WriteAllText(FilePath("agents/secret.txt"), "hidden\n");
        var denied = await Assert.ThrowsAsync<GitWriteException>(() => writer.StageAsync(["agents/secret.txt"]));
        Assert.AreEqual("invalid_git_argument", denied.Code);
    }

    [TestMethod]
    public async Task PathAndCommitArgumentInjectionAreRejected()
    {
        var repo = await InitAsync();
        var writer = new GitWriteProcess(repo);
        File.WriteAllText(FilePath("ok.txt"), "1\n");
        await writer.StageAsync(["ok.txt"]);
        await writer.CommitAsync("init", "Alice", "alice@example.org");

        foreach (var badPath in new[]
        {
            "", "../outside.txt", "a/../b.txt", "-flag.txt", "dir/-flag.txt",
            ".git/config", "sub/.git/HEAD", "a\\b.txt", " leading.txt", "trailing.txt ",
            "bad\nname.txt", "con.txt", "a//b.txt", "/abs.txt", "D:/abs.txt"
        })
        {
            var ex = await Assert.ThrowsAsync<GitWriteException>(() => writer.StageAsync([badPath]), $"Path should fail: {badPath}");
            Assert.AreEqual("invalid_git_argument", ex.Code);
        }

        // Empty list and >200 paths rejected
        Assert.AreEqual("invalid_git_argument", (await Assert.ThrowsAsync<GitWriteException>(() => writer.StageAsync([]))).Code);
        var tooMany = Enumerable.Range(0, 201).Select(i => $"f{i}.txt").ToArray();
        Assert.AreEqual("invalid_git_argument", (await Assert.ThrowsAsync<GitWriteException>(() => writer.StageAsync(tooMany))).Code);

        // Directory path rejected
        Directory.CreateDirectory(FilePath("folder"));
        File.WriteAllText(FilePath("folder/a.txt"), "1");
        Assert.AreEqual("invalid_git_argument", (await Assert.ThrowsAsync<GitWriteException>(() => writer.StageAsync(["folder"]))).Code);

        // Invalid commit message / author identity rejected
        await writer.StageAsync(["folder/a.txt"]);
        Assert.AreEqual("invalid_git_argument", (await Assert.ThrowsAsync<GitWriteException>(() => writer.CommitAsync("   ", "Alice", "alice@example.org"))).Code);
        Assert.AreEqual("invalid_git_argument", (await Assert.ThrowsAsync<GitWriteException>(() => writer.CommitAsync(new string('a', 4001), "Alice", "alice@example.org"))).Code);
        Assert.AreEqual("invalid_git_argument", (await Assert.ThrowsAsync<GitWriteException>(() => writer.CommitAsync("msg\0bad", "Alice", "alice@example.org"))).Code);
        Assert.AreEqual("invalid_git_argument", (await Assert.ThrowsAsync<GitWriteException>(() => writer.CommitAsync("ok", "Bad<Name>", "alice@example.org"))).Code);
        Assert.AreEqual("invalid_git_argument", (await Assert.ThrowsAsync<GitWriteException>(() => writer.CommitAsync("ok", "Alice", "not-an-email"))).Code);
        Assert.AreEqual("invalid_git_argument", (await Assert.ThrowsAsync<GitWriteException>(() => writer.CommitAsync("ok", "Alice", "a b@example.org"))).Code);
    }

    [TestMethod]
    public async Task BranchOperationsEnforceValidationDirtyTreeAndSafeDelete()
    {
        var repo = await InitAsync();
        var writer = new GitWriteProcess(repo);
        File.WriteAllText(FilePath("a.txt"), "1\n");
        await writer.StageAsync(["a.txt"]);
        var c1 = (await writer.CommitAsync("init", "Alice", "alice@example.org")).Commit;

        // Invalid branch names rejected
        foreach (var bad in new[] { "", "-f", "--orphan", "a..b", "HEAD", "@", "feat.lock", "feat.", "a b", "a@{0}", "a~1", "a\nb", "a//b", ".hidden", new string('a', 129) })
        {
            var ex = await Assert.ThrowsAsync<GitWriteException>(() => writer.AddBranchAsync(bad), $"Branch should fail: {bad}");
            Assert.AreEqual("invalid_git_argument", ex.Code);
        }

        // Create and switch
        await writer.AddBranchAsync("feat/merged", c1, checkout: false);
        Assert.AreEqual("branch_already_exists", (await Assert.ThrowsAsync<GitWriteException>(() => writer.AddBranchAsync("feat/merged"))).Code);

        await writer.AddBranchAsync("feat/unmerged", checkout: true);
        Assert.AreEqual("feat/unmerged", (await repo.StatusAsync()).Branch);
        File.WriteAllText(FilePath("b.txt"), "unmerged\n");
        await writer.StageAsync(["b.txt"]);
        await writer.CommitAsync("unmerged work", "Alice", "alice@example.org");

        // Dirty tree blocks SwitchBranchAsync and AddBranchAsync(checkout: true)
        File.WriteAllText(FilePath("dirty.txt"), "dirty");
        Assert.AreEqual("worktree_dirty", (await Assert.ThrowsAsync<GitWriteException>(() => writer.SwitchBranchAsync("main"))).Code);
        Assert.AreEqual("worktree_dirty", (await Assert.ThrowsAsync<GitWriteException>(() => writer.AddBranchAsync("feat/x", checkout: true))).Code);
        File.Delete(FilePath("dirty.txt"));

        // Switch back to main
        await writer.SwitchBranchAsync("main");
        Assert.AreEqual("main", (await repo.StatusAsync()).Branch);
        Assert.AreEqual("branch_not_found", (await Assert.ThrowsAsync<GitWriteException>(() => writer.SwitchBranchAsync("missing"))).Code);

        // Protected branches cannot be deleted
        Assert.AreEqual("branch_protected", (await Assert.ThrowsAsync<GitWriteException>(() => writer.DeleteBranchAsync("main"))).Code);

        // Unmerged branch cannot be deleted (uses -d, never -D)
        var unmergedErr = await Assert.ThrowsAsync<GitWriteException>(() => writer.DeleteBranchAsync("feat/unmerged"));
        Assert.AreEqual("git_write_failed", unmergedErr.Code);
        Assert.IsTrue((await repo.BranchesAsync()).Items.Any(b => b.Name == "feat/unmerged"));

        // Merged branch can be deleted safely
        await writer.DeleteBranchAsync("feat/merged");
        Assert.IsFalse((await repo.BranchesAsync()).Items.Any(b => b.Name == "feat/merged"));
    }

    [TestMethod]
    public async Task RemoteOperationsEnforceUrlWhitelistAndRejectCredentialsAndDangerousSchemes()
    {
        var repo = await InitAsync();
        var writer = new GitWriteProcess(repo);

        // Dangerous schemes & credentials must all return invalid_remote_url
        foreach (var badUrl in new[]
        {
            "", "file:///C:/repo", "file://localhost/tmp/repo",
            "ext::sh -c calc", "ext::git-upload-pack",
            "http://github.com/org/repo.git",
            "https://user:pass@github.com/org/repo.git",
            "https://token@github.com/org/repo.git",
            "https://ghp_1234567890abcdef@github.com/org/repo.git",
            "ssh://user:pass@github.com/org/repo.git",
            "git@github.com:org/../evil.git",
            "https://github.com/org/repo.git?token=abc",
            "https://github.com/org/repo.git#frag",
            "https://github.com/org/repo.git\n--option",
            @"C:\local\repo",
            "ftp://github.com/org/repo.git"
        })
        {
            var ex = await Assert.ThrowsAsync<GitWriteException>(() => writer.AddRemoteAsync("origin", badUrl), $"URL should fail: {badUrl}");
            Assert.AreEqual("invalid_remote_url", ex.Code);
        }

        // Invalid remote names rejected
        foreach (var badName in new[] { "", "-origin", "a..b", "origin.lock", "bad name", "a/b" })
        {
            var ex = await Assert.ThrowsAsync<GitWriteException>(() => writer.AddRemoteAsync(badName, "https://github.com/org/repo.git"));
            Assert.AreEqual("invalid_git_argument", ex.Code);
        }

        // Valid add / duplicate / set-url / remove
        await writer.AddRemoteAsync("origin", "https://github.com/Org/Repo.git", "git@github.com:Org/Repo.git");
        Assert.AreEqual("remote_already_exists",
            (await Assert.ThrowsAsync<GitWriteException>(() => writer.AddRemoteAsync("origin", "https://github.com/Org/Repo.git"))).Code);

        var remotes = await repo.RemotesAsync();
        var origin = remotes.Items.Single(r => r.Name == "origin");
        Assert.AreEqual("https://github.com/Org/Repo.git", origin.FetchUrl);
        Assert.AreEqual("git@github.com:Org/Repo.git", origin.PushUrl);

        await writer.SetRemoteUrlAsync("origin", "ssh://git@github.com/Org/NewRepo.git");
        Assert.AreEqual("ssh://git@github.com/Org/NewRepo.git", (await repo.RemotesAsync()).Items.Single(r => r.Name == "origin").FetchUrl);

        await writer.RemoveRemoteAsync("origin");
        Assert.IsEmpty((await repo.RemotesAsync()).Items);
        Assert.AreEqual("remote_not_found", (await Assert.ThrowsAsync<GitWriteException>(() => writer.RemoveRemoteAsync("origin"))).Code);
    }

    [TestMethod]
    public async Task ConflictIndexLockAndTimeoutReturnStructuredErrors()
    {
        var repo = await InitAsync();
        var writer = new GitWriteProcess(repo);
        File.WriteAllText(FilePath("c.txt"), "base\n");
        await writer.StageAsync(["c.txt"]);
        await writer.CommitAsync("base", "Alice", "alice@example.org");

        // Busy index.lock
        var indexLock = FilePath(".git/index.lock");
        File.WriteAllText(indexLock, "");
        try
        {
            var busy = await Assert.ThrowsAsync<GitWriteException>(() => writer.AddBranchAsync("b1"));
            Assert.AreEqual("repo_busy_locked", busy.Code);
        }
        finally
        {
            File.Delete(indexLock);
        }

        // Real merge conflict -> StatusAsync reports HasConflicts + OperationInProgress, writer rejects with "conflict"
        Git("checkout", "-b", "side");
        File.WriteAllText(FilePath("c.txt"), "side\n");
        Git("commit", "-am", "side");
        Git("checkout", "main");
        File.WriteAllText(FilePath("c.txt"), "main\n");
        Git("commit", "-am", "main");
        var mergeInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var a in new[] { "merge", "side" }) mergeInfo.ArgumentList.Add(a);
        using (var mp = Process.Start(mergeInfo)!) { mp.WaitForExit(); Assert.AreNotEqual(0, mp.ExitCode); }

        var conflictStatus = await repo.StatusAsync();
        Assert.IsTrue(conflictStatus.HasConflicts);
        Assert.AreEqual("merge", conflictStatus.OperationInProgress);

        var conflictEx = await Assert.ThrowsAsync<GitWriteException>(() => writer.CommitAsync("blocked", "Alice", "alice@example.org"));
        Assert.AreEqual("conflict", conflictEx.Code);

        Git("merge", "--abort");

        // Timeout returns structured git_timeout
        var timeoutWriter = new GitWriteProcess(repo, limits: new(TimeSpan.FromMilliseconds(1)));
        var timeoutEx = await Assert.ThrowsAsync<GitWriteException>(() => timeoutWriter.AddBranchAsync("b-timeout"));
        Assert.AreEqual("git_timeout", timeoutEx.Code);
    }
}
