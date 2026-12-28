using System.Diagnostics;
using System.Text;
using Pudding.Components.Tests;
using PuddingGit;

namespace PuddingGitTests;

[TestClass, TestCategory("Component.PuddingGit")]
public sealed class GitRepositoryTests
{
    private readonly string _root = Directory.CreateTempSubdirectory("git-read-").FullName;
    private string FilePath(string name) => Path.Combine(_root, name);

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }

    private string Git(params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = _root, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_")).ToArray()) info.Environment.Remove(key);
        info.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        foreach (var arg in new[] { "-c", "user.name=test", "-c", "user.email=test@example.org",
            "-c", "core.hooksPath=/dev/null" }.Concat(args)) info.ArgumentList.Add(arg);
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

    private string Commit(string subject)
    {
        Git("add", "-A");
        Git("commit", "-m", subject);
        return Git("rev-parse", "HEAD");
    }

    [TestMethod]
    public void Boundary() => ComponentAssemblySettings.VerifyComponent("PuddingGit");

    [TestMethod]
    public async Task NonRepositoryAndSubdirectoryNeverDiscoverParent()
    {
        Assert.IsNull(await GitRepository.OpenAsync(_root));
        var repo = await InitAsync();
        Assert.IsNull(await GitRepository.OpenAsync(Directory.CreateDirectory(FilePath("nested")).FullName));
        Assert.IsNull((await repo.StatusAsync()).Head);
        Assert.IsEmpty((await repo.HistoryAsync(0, 10)).Items);
        Assert.IsEmpty((await repo.DiffAsync("working-tree")).Files);
    }

    [TestMethod]
    public async Task StatusHistoryBranchesAndComparisonUseFullIds()
    {
        var repo = await InitAsync();
        File.WriteAllText(FilePath("中文 file"), "first\n");
        var first = Commit("initial");
        Git("branch", "other");
        Git("mv", "中文 file", "renamed");
        File.AppendAllText(FilePath("renamed"), "second\n");
        File.WriteAllText(FilePath("untracked"), "third");
        var index = File.GetLastWriteTimeUtc(FilePath(".git/index"));
        var status = await repo.StatusAsync();
        Assert.AreEqual("main", status.Branch);
        Assert.AreEqual(first, status.Head);
        Assert.Contains(new GitChange("renamed", "R", "M", "中文 file"), status.Changes);
        Assert.Contains(new GitChange("untracked", "?", "?"), status.Changes);
        Assert.Contains("+second", (await repo.DiffAsync("unstaged")).Patch);
        Assert.DoesNotContain("+second", (await repo.DiffAsync("staged")).Patch);
        Assert.AreEqual(index, File.GetLastWriteTimeUtc(FilePath(".git/index")));
        var second = Commit("改名");
        var branches = await repo.BranchesAsync();
        Assert.Contains(new GitBranch("main", second, true), branches.Items);
        Assert.Contains(new GitBranch("other", first, false), branches.Items);
        var page = await repo.HistoryAsync(0, 1);
        Assert.IsTrue(page.HasMore);
        Assert.AreEqual("改名", page.Items.Single().Subject);
        Assert.AreEqual(first, (await repo.HistoryAsync(1, 1, second)).Items.Single().Commit);
        Assert.Contains("+first", (await repo.DiffAsync("commit", to: first)).Patch);
        var changes = await repo.DiffAsync("range", first, second);
        Assert.Contains("中文 file", changes.Files);
        Assert.Contains("+second", changes.Patch);
        Assert.AreEqual("renamed", (await repo.DiffAsync("commit", to: second, path: "renamed")).Files.Single());
    }

    [TestMethod]
    public async Task OriginIsSingleLocalGitHubRemoteWithoutCredentials()
    {
        var repo = await InitAsync();
        Assert.IsNull(await repo.GitHubOriginAsync());
        foreach (var prefix in new[] { "git@github.com:", "https://github.com/", "ssh://git@github.com/" })
        {
            Git("config", "remote.origin.url", prefix + "Org/Project.git");
            Assert.AreEqual("org/project", await repo.GitHubOriginAsync());
        }
        Git("config", "--add", "remote.origin.url", "git@github.com:other/repo.git");
        Assert.IsNull(await repo.GitHubOriginAsync());
        foreach (var url in new[] { "git@github.com:foo/../evil", "https://github.com.evil/org/repo",
            "https://user:secret@github.com/org/repo", "git@github.com:org/repo?token=secret",
            "https://github.com/org/ghp_fakeValue", "https://github.com/org/--bad\n--option" })
        {
            Git("config", "--replace-all", "remote.origin.url", url);
            Assert.IsNull(await repo.GitHubOriginAsync());
        }
    }

    [TestMethod]
    public async Task CommitSearchUsesLiteralMessagesOrExactHashPrefix()
    {
        var repo = await InitAsync();
        Assert.IsEmpty((await repo.SearchAsync("missing")).Items);
        File.WriteAllText(FilePath("one"), "v1");
        var id = Commit("Search.* 测试");
        File.WriteAllText(FilePath("one"), "v2");
        Commit("search again");
        Assert.AreEqual(id, (await repo.SearchAsync("search.*")).Items.Single().Commit);
        Assert.AreEqual(id, (await repo.SearchAsync(id[..9])).Items.Single().Commit);
        Assert.IsTrue((await repo.SearchAsync("search", 1)).HasMore);
        Assert.IsEmpty((await repo.SearchAsync("--output=unsafe")).Items);
        Assert.IsFalse(File.Exists(FilePath("unsafe")));
        await Assert.ThrowsAsync<ArgumentException>(() => repo.SearchAsync("first\nsecond"));
    }

    [TestMethod]
    public async Task LinkedWorktreeMustBelongToExpectedProject()
    {
        var repo = await InitAsync();
        File.WriteAllText(FilePath("file"), "one");
        string head = Commit("init");
        var linked = FilePath("linked");
        Git("worktree", "add", "--lock", "-b", "feature/one", linked);
        var rows = await repo.WorktreesAsync();
        var item = rows.Items.Single(t => t.Branch == "feature/one");
        Assert.AreEqual(head, item.Head);
        Assert.IsTrue(item.Locked);
        Assert.IsNotNull(await GitRepository.OpenAsync(_root, linked));
        Git("init", "foreign");
        Assert.IsNull(await GitRepository.OpenAsync(FilePath("foreign"), linked));
    }

    [TestMethod]
    public async Task BinarySummaryAndOutputLimit()
    {
        var repo = await InitAsync();
        File.WriteAllBytes(FilePath("blob"), [0, 1, 0, 2]);
        var commit = Commit("binary");
        StringAssert.Contains((await repo.DiffAsync("commit", to: commit)).Patch, "Binary files");
        File.WriteAllText(FilePath("large"), new string('x', 500000));
        Git("add", "large");
        repo = (await GitRepository.OpenAsync(_root, limits: new(TimeSpan.FromSeconds(10), 512)))!;
        var diff = await repo.DiffAsync("working-tree");
        Assert.IsTrue(diff.Truncated);
        Assert.IsLessThanOrEqualTo(512, Encoding.UTF8.GetByteCount(diff.Patch));
    }

    [TestMethod]
    public async Task TimeoutAndCallerCancellationAreDistinct()
    {
        await InitAsync();
        var error = await Assert.ThrowsAsync<GitReadException>(() =>
            GitRepository.OpenAsync(_root, limits: new(TimeSpan.FromMilliseconds(1))));
        Assert.AreEqual("git_timeout", error.Code);
        await Assert.ThrowsAsync<OperationCanceledException>(() => GitRepository.OpenAsync(_root, ct: new(true)));
    }

    [TestMethod]
    public async Task OptionsAndOutsidePathsAreRejected()
    {
        var repo = await InitAsync();
        foreach (var path in new[] { "../file", "/tmp", @"D:\test", ".git/config", ":(glob)**", "foo//bar" })
            await Assert.ThrowsAsync<ArgumentException>(() => repo.DiffAsync("working-tree", path: path));
        foreach (var id in new[] { "--output=file", "HEAD", "abc123", new string('z', 40) })
            await Assert.ThrowsAsync<ArgumentException>(() => repo.DiffAsync("commit", to: id));
        await Assert.ThrowsAsync<ArgumentException>(() => repo.HistoryAsync(0, 101));
    }

    [TestMethod]
    public async Task ExternalDiffAndTextConversionAreNeverUsed()
    {
        var repo = await InitAsync();
        File.WriteAllText(FilePath(".gitattributes"), "*.txt diff=custom\n");
        File.WriteAllText(FilePath("example.txt"), "one");
        Commit("initial");
        Git("config", "diff.external", "missing-command");
        Git("config", "diff.custom.textconv", "missing-command");
        File.WriteAllText(FilePath("example.txt"), "two");
        Assert.Contains("+two", (await repo.DiffAsync("working-tree")).Patch);
        Git("config", "filter.custom.clean", "missing-command");
        var error = await Assert.ThrowsAsync<GitReadException>(() => GitRepository.OpenAsync(_root));
        Assert.AreEqual("git_filter_unsupported", error.Code);
    }
}
