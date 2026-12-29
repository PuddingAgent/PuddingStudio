using System.Diagnostics;
using System.Text;
using PuddingGit;

namespace PuddingGitTests;

[TestClass, TestCategory("Component.PuddingGit")]
public sealed class GitDiffFilesAndRemotesTests
{
    private readonly string _root = Directory.CreateTempSubdirectory("git-diff-").FullName;
    private string FilePath(string name) => Path.Combine(_root, name);

    [TestCleanup]
    public void Cleanup()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }

    private string GitIn(string directory, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        foreach (var arg in new[]
        {
            "-c", "user.name=test", "-c", "user.email=test@example.org",
            "-c", "core.hooksPath=/dev/null", "-c", "protocol.file.allow=always"
        }.Concat(args))
            info.ArgumentList.Add(arg);
        using var p = Process.Start(info)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.AreEqual(0, p.ExitCode, p.StandardError.ReadToEnd());
        return output.Trim();
    }

    private string Git(params string[] args) => GitIn(_root, args);

    private async Task<GitRepository> InitAsync()
    {
        Git("init", "-b", "main");
        return (await GitRepository.OpenAsync(_root))!;
    }

    private string Commit(string subject)
    {
        Git("add", "-A");
        Git("commit", "-m", subject);
        return Git("rev-parse", "HEAD");
    }

    [TestMethod]
    public async Task DiffFilesHandlesEmptyRepoStatusesCountsRenamesAndUnicodeSpacePaths()
    {
        var repo = await InitAsync();
        var empty = await repo.DiffFilesAsync("working-tree");
        Assert.IsNull(empty.BaseCommit);
        Assert.AreEqual(0, empty.TotalFiles);
        Assert.IsEmpty(empty.Items);
        Assert.IsFalse(empty.HasMore);

        Directory.CreateDirectory(FilePath("中文 目录"));
        File.WriteAllText(FilePath("中文 目录/原始 文件.txt"), "line1\nline2\n");
        File.WriteAllText(FilePath("delete me.txt"), "bye\n");
        File.WriteAllText(FilePath("modify.txt"), "a\nb\n");
        Git("add", "中文 目录/原始 文件.txt", "delete me.txt", "modify.txt");
        File.WriteAllText(FilePath("新 未跟踪.txt"), "u1\nu2\nu3");

        var unborn = await repo.DiffFilesAsync("working-tree");
        Assert.AreEqual(4, unborn.TotalFiles);
        var untrackedRow = unborn.Items.Single(f => f.Path == "新 未跟踪.txt");
        Assert.AreEqual("?", untrackedRow.Status);
        Assert.AreEqual(3, untrackedRow.Additions);
        Assert.AreEqual(0, untrackedRow.Deletions);
        Assert.IsFalse(untrackedRow.Binary);

        var first = Commit("initial");

        // Now create A, M, D, R, ? in working tree
        File.WriteAllText(FilePath("added file.txt"), "hello\nworld\n");
        File.WriteAllText(FilePath("modify.txt"), "a\nb2\nc\n");
        File.Delete(FilePath("delete me.txt"));
        Directory.CreateDirectory(FilePath("目标 目录"));
        Git("mv", "中文 目录/原始 文件.txt", "目标 目录/改名 后.txt");
        Git("add", "added file.txt");
        File.WriteAllText(FilePath("untracked space.txt"), "x\ny\n");

        var wt = await repo.DiffFilesAsync("working-tree");
        Assert.AreEqual(first, wt.BaseCommit);
        Assert.IsNull(wt.HeadCommit);
        Assert.AreEqual(5, wt.TotalFiles);

        var added = wt.Items.Single(f => f.Path == "added file.txt");
        Assert.AreEqual("A", added.Status);
        Assert.AreEqual(2, added.Additions);
        Assert.AreEqual(0, added.Deletions);

        var modified = wt.Items.Single(f => f.Path == "modify.txt");
        Assert.AreEqual("M", modified.Status);
        Assert.AreEqual(2, modified.Additions);
        Assert.AreEqual(1, modified.Deletions);

        var deleted = wt.Items.Single(f => f.Path == "delete me.txt");
        Assert.AreEqual("D", deleted.Status);
        Assert.AreEqual(0, deleted.Additions);
        Assert.AreEqual(1, deleted.Deletions);

        var renamed = wt.Items.Single(f => f.Path == "目标 目录/改名 后.txt");
        Assert.AreEqual("R", renamed.Status);
        Assert.AreEqual("中文 目录/原始 文件.txt", renamed.OriginalPath);

        var untracked = wt.Items.Single(f => f.Path == "untracked space.txt");
        Assert.AreEqual("?", untracked.Status);
        Assert.AreEqual(2, untracked.Additions);
        Assert.AreEqual(0, untracked.Deletions);

        // Single-file DiffAsync works for untracked and renamed files
        var untrackedDiff = await repo.DiffAsync("working-tree", path: "untracked space.txt");
        Assert.AreEqual("?", untrackedDiff.FileStatus);
        Assert.IsFalse(untrackedDiff.Binary);
        StringAssert.Contains(untrackedDiff.Patch, "+x");

        var renamedDiff = await repo.DiffAsync("working-tree", path: "目标 目录/改名 后.txt");
        Assert.AreEqual("R", renamedDiff.FileStatus);
        Assert.AreEqual("中文 目录/原始 文件.txt", renamedDiff.OriginalPath);

        // Commit and verify commit & range DiffFilesAsync (including branch names)
        Git("branch", "base-branch", first);
        var second = Commit("second");
        var commitFiles = await repo.DiffFilesAsync("commit", to: second);
        Assert.AreEqual(first, commitFiles.BaseCommit);
        Assert.AreEqual(second, commitFiles.HeadCommit);
        Assert.IsTrue(commitFiles.Items.Any(f => f.Path == "目标 目录/改名 后.txt" && f.Status == "R"));

        var rangeFiles = await repo.DiffFilesAsync("range", from: "base-branch", to: "main");
        Assert.AreEqual(first, rangeFiles.BaseCommit);
        Assert.AreEqual(second, rangeFiles.HeadCommit);
        Assert.AreEqual(5, rangeFiles.TotalFiles);

        var singleRangeDiff = await repo.DiffAsync("range", from: "base-branch", to: "main", path: "modify.txt");
        Assert.AreEqual("M", singleRangeDiff.FileStatus);
        StringAssert.Contains(singleRangeDiff.Patch, "+b2");
    }

    [TestMethod]
    public async Task DiffFilesMarksBinaryAndTooLargeAndSupportsPaginationAndTruncation()
    {
        var repo = await InitAsync();
        File.WriteAllBytes(FilePath("bin.dat"), [0, 1, 2, 0, 255]);
        File.WriteAllText(FilePath("big.txt"), new string('a', 2 * 1024 * 1024 + 64));
        for (int i = 0; i < 5; i++) File.WriteAllText(FilePath($"file_{i}.txt"), $"content {i}\n");
        var commit = Commit("mixed");

        var page1 = await repo.DiffFilesAsync("commit", to: commit, offset: 0, limit: 3);
        Assert.AreEqual(7, page1.TotalFiles);
        Assert.HasCount(3, page1.Items);
        Assert.IsTrue(page1.HasMore);

        var all = await repo.DiffFilesAsync("commit", to: commit, offset: 0, limit: 20);
        Assert.IsFalse(all.HasMore);

        var bin = all.Items.Single(f => f.Path == "bin.dat");
        Assert.IsTrue(bin.Binary);
        Assert.IsNull(bin.Additions);
        Assert.IsNull(bin.Deletions);

        var big = all.Items.Single(f => f.Path == "big.txt");
        Assert.IsTrue(big.TooLarge);
        Assert.IsFalse(big.Binary);

        // Untracked binary and >2MB untracked text
        File.WriteAllBytes(FilePath("newbin.bin"), [1, 2, 0, 3]);
        File.WriteAllText(FilePath("newbig.txt"), new string('z', 2 * 1024 * 1024 + 128));
        var wt = await repo.DiffFilesAsync("untracked");
        var uBin = wt.Items.Single(f => f.Path == "newbin.bin");
        Assert.IsTrue(uBin.Binary);
        Assert.IsNull(uBin.Additions);
        var uBig = wt.Items.Single(f => f.Path == "newbig.txt");
        Assert.IsTrue(uBig.TooLarge);

        // Large diff truncation with tight output limit
        var tightRepo = (await GitRepository.OpenAsync(_root, limits: new(TimeSpan.FromSeconds(10), 512)))!;
        var bigDiff = await tightRepo.DiffAsync("commit", to: commit, path: "big.txt");
        Assert.IsTrue(bigDiff.Truncated);
        Assert.IsLessThanOrEqualTo(512, Encoding.UTF8.GetByteCount(bigDiff.Patch));
    }

    [TestMethod]
    public async Task DiffFilesHandlesDirtySubmoduleWithoutCrashing()
    {
        var subSource = Directory.CreateTempSubdirectory("git-sub-src-").FullName;
        try
        {
            GitIn(subSource, "init", "-b", "main");
            File.WriteAllText(Path.Combine(subSource, "sub.txt"), "v1\n");
            GitIn(subSource, "add", "-A");
            GitIn(subSource, "commit", "-m", "sub init");

            var repo = await InitAsync();
            File.WriteAllText(FilePath("root.txt"), "root\n");
            Commit("root init");
            Git("submodule", "add", subSource, "deps/sub");
            Commit("add submodule");

            // Make submodule dirty
            File.WriteAllText(FilePath(Path.Combine("deps", "sub", "sub.txt")), "v2 dirty\n");
            var wt = await repo.DiffFilesAsync("working-tree");
            var subRow = wt.Items.Single(f => f.Path == "deps/sub");
            Assert.AreEqual("M", subRow.Status);
            Assert.IsFalse(wt.Truncated);

            var subDiff = await repo.DiffAsync("working-tree", path: "deps/sub");
            Assert.AreEqual("M", subDiff.FileStatus);
            StringAssert.Contains(subDiff.Patch, "-dirty");
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(subSource, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(subSource, true);
        }
    }

    [TestMethod]
    public async Task RemotesAsyncListsRedactsDangerousUrlsAndIdentifiesDefaultGitHub()
    {
        var repo = await InitAsync();
        Assert.IsEmpty((await repo.RemotesAsync()).Items);

        Git("config", "remote.origin.url", "https://github.com/PuddingOrg/PuddingRepo.git");
        Git("config", "remote.origin.pushurl", "git@github.com:PuddingOrg/PuddingRepo.git");
        Git("config", "remote.upstream.url", "ssh://git@github.com/UpstreamOrg/Repo.git");
        Git("config", "remote.leaky.url", "https://alice:supersecret@github.com/Org/Private.git");
        Git("config", "remote.localfile.url", "file:///C:/secret/repo");
        Git("config", "remote.evil.url", "ext::sh -c calc");

        var list = await repo.RemotesAsync();
        Assert.IsFalse(list.Truncated);

        var origin = list.Items.Single(r => r.Name == "origin");
        Assert.AreEqual("https://github.com/PuddingOrg/PuddingRepo.git", origin.FetchUrl);
        Assert.AreEqual("git@github.com:PuddingOrg/PuddingRepo.git", origin.PushUrl);
        Assert.AreEqual("puddingorg/puddingrepo", origin.GitHubRepository);
        Assert.IsTrue(origin.IsDefaultGitHub);

        var upstream = list.Items.Single(r => r.Name == "upstream");
        Assert.AreEqual("upstreamorg/repo", upstream.GitHubRepository);
        Assert.IsFalse(upstream.IsDefaultGitHub);

        var leaky = list.Items.Single(r => r.Name == "leaky");
        Assert.AreEqual("[redacted]", leaky.FetchUrl);
        Assert.IsNull(leaky.GitHubRepository);
        Assert.DoesNotContain("supersecret", leaky.FetchUrl ?? "");

        Assert.AreEqual("[redacted]", list.Items.Single(r => r.Name == "localfile").FetchUrl);
        Assert.AreEqual("[redacted]", list.Items.Single(r => r.Name == "evil").FetchUrl);
    }

    [TestMethod]
    public async Task StatusDetachedOperationResolveBranchAndIsAncestor()
    {
        var repo = await InitAsync();
        File.WriteAllText(FilePath("a.txt"), "1\n");
        var c1 = Commit("c1");
        Git("branch", "feature/a");
        File.WriteAllText(FilePath("a.txt"), "2\n");
        var c2 = Commit("c2");

        Assert.AreEqual(c1, await repo.ResolveBranchAsync("feature/a"));
        Assert.AreEqual(c2, await repo.ResolveBranchAsync("main"));
        Assert.IsTrue(await repo.IsAncestorAsync(c1, "main"));
        Assert.IsFalse(await repo.IsAncestorAsync(c2, "feature/a"));
        Assert.IsNull(await repo.IsAncestorAsync(c1, "does-not-exist"));
        await Assert.ThrowsAsync<ArgumentException>(() => repo.ResolveBranchAsync("-bad"));
        await Assert.ThrowsAsync<ArgumentException>(() => repo.IsAncestorAsync("not-a-sha", "main"));

        Git("checkout", "--detach", c1);
        var detachedStatus = await repo.StatusAsync();
        Assert.IsTrue(detachedStatus.Detached);
        Assert.IsNull(detachedStatus.Branch);
        Assert.AreEqual(c1, detachedStatus.Head);
        Assert.IsFalse(detachedStatus.HasConflicts);
        Assert.IsNull(detachedStatus.OperationInProgress);
    }
}
