using System.Text.Json;
using PuddingGit;

namespace PuddingGitTests;

[TestClass, TestCategory("Component.PuddingGit")]
public sealed class GitHubReaderTests
{
    private const string Repo = "org/project";
    private const string Sha = "0123456789012345678901234567890123456789";
    private sealed class Fake : IGitHubCommandExecutor
    {
        public GitHubOutput Result = new(0, "[]");
        public Exception? Error;
        public GitHubCommand? Last;
        public GitReadLimits? Limits;
        public Task<GitHubOutput> ExecuteAsync(GitHubCommand command, GitReadLimits limits, CancellationToken ct)
        {
            Last = command;
            Limits = limits;
            return Error == null ? Task.FromResult(Result) : Task.FromException<GitHubOutput>(Error);
        }
    }

    [TestMethod]
    [DataRow("issue", "create")]
    [DataRow("issue", "comment")]
    [DataRow("issue", "close")]
    [DataRow("pr", "merge")]
    [DataRow("pr", "checkout")]
    [DataRow("run", "rerun")]
    [DataRow("run", "cancel")]
    [DataRow("run", "delete")]
    [DataRow("api", "GET")]
    [DataRow("auth", "token")]
    [DataRow("pr", "list --web")]
    public void NoWriteOrArbitrarySubcommand(string group, string action) =>
        Assert.Throws<ArgumentException>(() => GitHubCommand.Create(Repo, group, action));

    [TestMethod]
    public async Task OnlyFixedFlagsAndValidatedTargetsReachTheExecutor()
    {
        var fake = new Fake();
        var reader = new GitHubReader(fake);
        foreach (string invalid in new[] { "--repo=org/other", "org/repo --web", "org/..", "a/b/c", "org/b\n" })
            await Assert.ThrowsAsync<ArgumentException>(() => reader.IssuesAsync(invalid));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.PullsAsync(Repo, -2));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.RunsAsync(Repo, "--log"));
        Assert.IsNull(fake.Last);
        Assert.IsTrue((await reader.IssuesAsync(Repo)).Available);
        CollectionAssert.AreEqual(new[] { "issue", "list", "--repo", "github.com/org/project",
            "--state", "all", "--limit", "100", "--json", "number,title,state,url" }, fake.Last!.Arguments.ToArray());
    }

    [TestMethod]
    public async Task TimeoutMissingCliAndBoundedMalformedOutputsFailClosed()
    {
        var fake = new Fake();
        var limits = new GitReadLimits(TimeSpan.FromSeconds(1), 256);
        var reader = new GitHubReader(fake, limits);
        foreach (var error in new Exception[] { new GitReadException("gh_timeout"), new GitReadException("gh_unavailable"),
            new System.ComponentModel.Win32Exception(), new TimeoutException(), new OperationCanceledException() })
        {
            fake.Error = error;
            Assert.IsFalse((await reader.IssuesAsync(Repo)).Available);
            Assert.AreEqual(limits, fake.Limits);
        }
        fake.Error = null;
        foreach (var output in new GitHubOutput[] { new(4, "ghp_faketoken"), new(0, "[]", true),
            new(0, "[]" + new string(' ', 255)), new(0, "[{}]"), new(0, "null"), new(0, "{") })
        {
            fake.Result = output;
            var page = await reader.PullsAsync(Repo);
            Assert.IsFalse(page.Available);
            Assert.IsEmpty(page.Items);
            Assert.DoesNotContain("ghp_", JsonSerializer.Serialize(page) + output);
        }
        await Assert.ThrowsAsync<OperationCanceledException>(() => reader.PullsAsync(Repo, ct: new(true)));
    }

    [TestMethod]
    public async Task IssuesBindToExactNumberAndRepositoryAndOnlyReturnSafeFields()
    {
        var fake = new Fake();
        var reader = new GitHubReader(fake);
        string Issue(string url) => JsonSerializer.Serialize(new { number = 7, title = "ghp_fakeToken github_pat_abc_123 Bearer mySecret token=hidden",
            state = "OPEN", url, body = "private" });
        foreach (var target in new[] { "org/project/pull/7", "org/other/issues/7", "org/project/issues/7?token=abc" })
        {
            fake.Result = new(0, Issue("https://github.com/" + target));
            Assert.IsFalse((await reader.IssuesAsync(Repo, 7)).Available);
        }
        fake.Result = new(0, Issue("https://github.com/Org/Project/issues/7"));
        Assert.IsFalse((await reader.IssuesAsync(Repo, 8)).Available);
        var item = (await reader.IssuesAsync(Repo, 7)).Items.Single();
        Assert.AreEqual("[redacted] [redacted] [redacted] [redacted]", item.Title);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(item));
    }

    [TestMethod]
    public async Task PullChecksAndRunsAreBoundToTheirHead()
    {
        var fake = new Fake();
        var reader = new GitHubReader(fake);
        fake.Result = new(0, JsonSerializer.Serialize(new { number = 2, state = "OPEN", title = "PR", headRefOid = Sha,
            url = "https://github.com/org/project/pull/2", statusCheckRollup = new object[] {
                new { name = "build", status = "COMPLETED", conclusion = "FAILURE" },
                new { context = "lint", state = "PENDING" } } }));
        var pr = (await reader.PullsAsync(Repo, 2)).Items.Single();
        Assert.AreEqual(Sha, pr.HeadCommit);
        Assert.AreEqual("FAILURE", pr.Checks![0].Conclusion);
        Assert.AreEqual("PENDING", pr.Checks[1].Status);
        fake.Result = new(0, JsonSerializer.Serialize(new[] { new { databaseId = 3, workflowName = "ci",
            status = "completed", conclusion = "failure", headSha = Sha } }));
        Assert.IsFalse((await reader.RunsAsync(Repo, new string('f', 40))).Available);
        var run = (await reader.RunsAsync(Repo, Sha)).Items.Single();
        Assert.AreEqual(3L, run.Id);
        Assert.AreEqual("failure", run.Conclusion);
    }
}
