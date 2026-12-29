using System.ComponentModel;
using System.Text;
using System.Text.Json;
using PuddingGit;

namespace PuddingGitTests;

[TestClass, TestCategory("Component.PuddingGit")]
public sealed class GitHubAdapterEnhancementTests
{
    private const string Repo = "org/project";
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    private sealed class MockExecutor : IGitHubCommandExecutor
    {
        public GitHubOutput Result = new(0, "[]");
        public Exception? Error;
        public List<GitHubCommand> Calls { get; } = [];
        public GitReadLimits? LastLimits;
        public GitHubCommand? Last => Calls.Count > 0 ? Calls[^1] : null;

        public Task<GitHubOutput> ExecuteAsync(GitHubCommand command, GitReadLimits limits, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls.Add(command);
            LastLimits = limits;
            return Error == null ? Task.FromResult(Result) : Task.FromException<GitHubOutput>(Error);
        }
    }

    // ===== 1. Auth status probe =====

    [TestMethod]
    [DataRow(0, "path")]
    [DataRow(1, "probe")]
    public async Task StatusReportsOnlyTheExecutableUsedForThisInvocation(int exit, string source)
    {
        var file = Path.Combine(Path.GetTempPath(), "CLI tools", "gh.exe");
        var mock = new MockExecutor
        {
            Result = new(exit, "Logged in to github.com account octocat (private/hosts.yml)")
            {
                Executable = new(file, source)
            }
        };
        var status = await new GitHubReader(mock).AuthStatusAsync();

        Assert.IsTrue(status.Installed);
        Assert.AreEqual(exit == 0, status.Authenticated);
        var json = JsonSerializer.SerializeToElement(status, JsonSerializerOptions.Web);
        Assert.AreEqual(file, json.GetProperty("ghPath").GetString());
        Assert.AreEqual(source, json.GetProperty("ghSource").GetString());
        Assert.DoesNotContain("hosts.yml", json.GetRawText());
    }

    [TestMethod]
    public async Task AuthStatusParsesModernOutputAndNeverLeaksTokensOrPaths()
    {
        var mock = new MockExecutor
        {
            Result = new(0, """
                github.com
                  ✓ Logged in to github.com account octocat (keyring)
                  - Active account: true
                  - Git operations protocol: https
                  - Token: gho_secretTokenValue123456789
                  - Token scopes: 'gist', 'read:org', 'repo', 'workflow'
                """)
        };
        var reader = new GitHubReader(mock);

        var status = await reader.AuthStatusAsync();

        CollectionAssert.AreEqual(new[] { "auth", "status", "--hostname", "github.com" }, mock.Last!.Arguments.ToArray());
        Assert.IsNull(mock.Last.StandardInput);
        Assert.IsTrue(status.Installed);
        Assert.IsTrue(status.Authenticated);
        Assert.AreEqual("github.com", status.Host);
        Assert.AreEqual("octocat", status.Account);
        CollectionAssert.AreEqual(new[] { "gist", "read:org", "repo", "workflow" }, status.Scopes.ToArray());
        Assert.IsNull(status.ErrorCode);

        var serialized = JsonSerializer.Serialize(status);
        Assert.DoesNotContain("gho_", serialized);
        Assert.DoesNotContain("keyring", serialized);
    }

    [TestMethod]
    public async Task AuthStatusParsesLegacyStderrFormatAndPrefersActiveAccount()
    {
        var mock = new MockExecutor
        {
            Result = new(0, "", false, """
                github.com
                  ✓ Logged in to github.com account secondary-user (C:\Users\dev\.config\gh\hosts.yml)
                  - Active account: false
                  - Token scopes: 'gist'
                  ✓ Logged in to github.com as primary-user (C:\Users\dev\.config\gh\hosts.yml)
                  - Active account: true
                  - Token scopes: repo, read:org
                """)
        };
        var reader = new GitHubReader(mock);

        var status = await reader.AuthStatusAsync();

        Assert.IsTrue(status.Installed);
        Assert.IsTrue(status.Authenticated);
        Assert.AreEqual("primary-user", status.Account);
        CollectionAssert.AreEqual(new[] { "repo", "read:org" }, status.Scopes.ToArray());
        Assert.DoesNotContain("hosts.yml", JsonSerializer.Serialize(status));
    }

    [TestMethod]
    public async Task AuthStatusReturnsStructuredStatusForMissingCliUnauthenticatedTimeoutAndRateLimit()
    {
        var mock = new MockExecutor();
        var reader = new GitHubReader(mock);

        mock.Error = new GitReadException(GitHubErrorCodes.GhUnavailable);
        var missing = await reader.AuthStatusAsync();
        Assert.IsFalse(missing.Installed);
        Assert.IsFalse(missing.Authenticated);
        Assert.AreEqual(GitHubErrorCodes.GhUnavailable, missing.ErrorCode);

        mock.Error = new Win32Exception();
        var win32Missing = await reader.AuthStatusAsync();
        Assert.IsFalse(win32Missing.Installed);
        Assert.AreEqual(GitHubErrorCodes.GhUnavailable, win32Missing.ErrorCode);

        mock.Error = new GitReadException(GitHubErrorCodes.GhTimeout);
        var timeout = await reader.AuthStatusAsync();
        Assert.IsTrue(timeout.Installed);
        Assert.IsFalse(timeout.Authenticated);
        Assert.AreEqual(GitHubErrorCodes.GhTimeout, timeout.ErrorCode);

        mock.Error = null;
        mock.Result = new(1, "", false, "You are not logged into any GitHub hosts. To log in, run: gh auth login");
        var unauth = await reader.AuthStatusAsync();
        Assert.IsTrue(unauth.Installed);
        Assert.IsFalse(unauth.Authenticated);
        Assert.IsNull(unauth.Account);
        Assert.AreEqual(GitHubErrorCodes.GhNotAuthenticated, unauth.ErrorCode);

        mock.Result = new(1, "", false, "HTTP 429: API rate limit exceeded");
        var rateLimited = await reader.AuthStatusAsync();
        Assert.IsTrue(rateLimited.Installed);
        Assert.IsFalse(rateLimited.Authenticated);
        Assert.AreEqual(GitHubErrorCodes.GhRateLimited, rateLimited.ErrorCode);

        await Assert.ThrowsAsync<ArgumentException>(() => reader.AuthStatusAsync("github.com --show-token"));
        await Assert.ThrowsAsync<OperationCanceledException>(() => reader.AuthStatusAsync(ct: new CancellationToken(true)));
    }

    // ===== 2. Paginated & filtered lists =====

    [TestMethod]
    public async Task ListIssuesBuildsExpectedFilterArgumentsAndRejectsUnsafeInputs()
    {
        var mock = new MockExecutor { Result = new(0, "[]") };
        var reader = new GitHubReader(mock);

        var query = new GitHubListQuery(
            State: GitHubItemStateFilter.All,
            Labels: ["bug", "p1"],
            Assignee: "@me",
            Search: "crash",
            Page: 2,
            PerPage: 10,
            Sort: GitHubSortField.Updated,
            Direction: GitHubSortDirection.Desc);

        var result = await reader.ListIssuesAsync(Repo, query);
        Assert.IsTrue(result.Available);
        Assert.AreEqual(0, result.Total);
        Assert.IsNull(result.NextPage);
        Assert.IsFalse(result.Truncated);

        var args = mock.Last!.Arguments.ToArray();
        Assert.AreEqual("issue", args[0]);
        Assert.AreEqual("list", args[1]);
        CollectionAssert.IsSubsetOf(new[]
        {
            "--repo", "github.com/org/project",
            "--state", "all",
            "--limit", "21",
            "--label", "bug",
            "--label", "p1",
            "--assignee", "@me",
            "--search", "crash sort:updated-desc"
        }, args);

        // Leading-dash search uses --search=... so Go pflag cannot interpret it as a flag.
        await reader.ListIssuesAsync(Repo, new GitHubListQuery(Search: "-label:wontfix"));
        Assert.Contains("--search=-label:wontfix", mock.Last!.Arguments);

        int countBefore = mock.Calls.Count;
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.ListIssuesAsync(Repo, new GitHubListQuery(State: GitHubItemStateFilter.Merged)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.ListIssuesAsync(Repo, new GitHubListQuery(Assignee: "--web")));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.ListIssuesAsync(Repo, new GitHubListQuery(Search: "ghp_secretToken123")));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.ListIssuesAsync(Repo, new GitHubListQuery(Labels: ["bug,extra"])));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.ListIssuesAsync(Repo, new GitHubListQuery(Page: 0)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.ListIssuesAsync(Repo, new GitHubListQuery(PerPage: 101)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.ListIssuesAsync(Repo, new GitHubListQuery(Page: 3, PerPage: 100)));
        Assert.HasCount(countBefore, mock.Calls);
    }

    [TestMethod]
    public async Task ListIssuesComputesPaginationSortingAndRedactionMetadata()
    {
        var items = new[]
        {
            MakeIssueJson(1, "First ghp_secret1", comments: 2, updatedAt: "2026-12-28T08:00:00Z"),
            MakeIssueJson(2, "Second", comments: 10, updatedAt: "2026-12-28T10:00:00Z"),
            MakeIssueJson(3, "Third", comments: 5, updatedAt: "2026-12-28T09:00:00Z")
        };

        var mock = new MockExecutor { Result = new(0, JsonSerializer.Serialize(items)) };
        var reader = new GitHubReader(mock);

        // Page 1 of size 2: fetchLimit = 3; 3 items returned -> NextPage = 2, Total = null (unknown beyond window), Truncated = false
        var page1 = await reader.ListIssuesAsync(Repo, new GitHubListQuery(
            Page: 1, PerPage: 2, Sort: GitHubSortField.Comments, Direction: GitHubSortDirection.Desc));
        Assert.IsTrue(page1.Available);
        Assert.HasCount(2, page1.Items);
        Assert.AreEqual(2, page1.Items[0].Number);
        Assert.AreEqual(3, page1.Items[1].Number);
        Assert.AreEqual(2, page1.NextPage);
        Assert.IsTrue(page1.HasMore);
        Assert.IsNull(page1.Total);
        Assert.IsFalse(page1.Truncated);

        // Page 2 of size 2: fetchLimit = 5; 3 items returned (< 5) -> exact Total = 3, NextPage = null, Truncated = false
        var page2 = await reader.ListIssuesAsync(Repo, new GitHubListQuery(
            Page: 2, PerPage: 2, Sort: GitHubSortField.Comments, Direction: GitHubSortDirection.Desc));
        Assert.IsTrue(page2.Available);
        Assert.HasCount(1, page2.Items);
        Assert.AreEqual(1, page2.Items[0].Number);
        Assert.AreEqual("First [redacted]", page2.Items[0].Title);
        Assert.AreEqual(3, page2.Total);
        Assert.IsNull(page2.NextPage);
        Assert.IsFalse(page2.HasMore);
        Assert.IsFalse(page2.Truncated);
    }

    [TestMethod]
    public async Task ListPullsMarksTruncatedWhenHardCeilingReachedAndSupportsMergedFilter()
    {
        var manyPulls = Enumerable.Range(1, GitHubCommand.MaxListFetchLimit)
            .Select(i => MakePullJson(i, $"PR #{i}", isDraft: i % 2 == 0))
            .ToArray();
        var mock = new MockExecutor { Result = new(0, JsonSerializer.Serialize(manyPulls)) };
        var reader = new GitHubReader(mock);

        var result = await reader.ListPullsAsync(Repo, new GitHubListQuery(
            State: GitHubItemStateFilter.Merged, Page: 2, PerPage: 100));

        Assert.IsTrue(result.Available);
        CollectionAssert.IsSubsetOf(new[] { "pr", "list", "--state", "merged", "--limit", "200" }, mock.Last!.Arguments.ToArray());
        Assert.HasCount(100, result.Items);
        Assert.IsTrue(result.Truncated);
        Assert.IsTrue(result.HasMore);
        Assert.IsNull(result.NextPage);
        Assert.IsNull(result.Total);
        Assert.AreEqual("feat/pr-101", result.Items[0].HeadRefName);
        Assert.AreEqual("main", result.Items[0].BaseRefName);
        Assert.AreEqual(Sha, result.Items[0].HeadCommit);
    }

    // ===== 3. Detailed views =====

    [TestMethod]
    public async Task GetIssueParsesBodyMetadataRecentCommentsAndTruncatesOversizedBody()
    {
        var oversizedBody = new string('中', 25_000) + " tail ghp_neverLeak";
        var comments = Enumerable.Range(1, 35).Select(i => new
        {
            id = $"c{i}",
            author = new { login = $"user{i}" },
            body = i == 35 ? "Last comment with AKIAIOSFODNN7EXAMPLE" : $"Comment {i}",
            createdAt = "2026-12-28T12:00:00Z",
            url = $"https://github.com/{Repo}/issues/12#issuecomment-{i}"
        }).ToArray();

        var payload = new
        {
            number = 12,
            title = "Issue detail",
            state = "OPEN",
            url = $"https://github.com/{Repo}/issues/12",
            body = oversizedBody,
            author = new { login = "alice" },
            labels = new[] { new { name = "enhancement", color = "a2eeef", description = "New feature" } },
            assignees = new[] { new { login = "bob" } },
            milestone = new { title = "v2.0" },
            comments,
            createdAt = "2026-12-27T08:00:00Z",
            updatedAt = "2026-12-28T13:00:00Z"
        };

        var mock = new MockExecutor { Result = new(0, JsonSerializer.Serialize(payload)) };
        var reader = new GitHubReader(mock);

        var result = await reader.GetIssueAsync(Repo, 12);

        Assert.IsTrue(result.Available);
        Assert.IsNotNull(result.Item);
        var issue = result.Item!;
        Assert.AreEqual(12, issue.Number);
        Assert.AreEqual("alice", issue.Author);
        Assert.AreEqual("v2.0", issue.Milestone);
        Assert.HasCount(1, issue.Labels);
        Assert.AreEqual("enhancement", issue.Labels[0].Name);
        CollectionAssert.AreEqual(new[] { "bob" }, issue.Assignees.ToArray());
        Assert.IsTrue(issue.BodyTruncated);
        Assert.IsLessThanOrEqualTo(64 * 1024, Encoding.UTF8.GetByteCount(issue.Body));
        Assert.AreEqual(35, issue.CommentsCount);
        Assert.HasCount(30, issue.Comments);
        Assert.AreEqual("c6", issue.Comments[0].Id);
        Assert.AreEqual("Last comment with [redacted]", issue.Comments[^1].Body);
    }

    [TestMethod]
    public async Task GetPullParsesHeadBaseMergeableReviewsAndChecksSummary()
    {
        var payload = new
        {
            number = 45,
            title = "Add feature",
            state = "OPEN",
            url = $"https://github.com/{Repo}/pull/45",
            body = "Summary with Bearer superSecretToken",
            isDraft = true,
            mergeable = "MERGEABLE",
            headRefName = "feat/gh-adapter",
            headRefOid = Sha,
            baseRefName = "master",
            author = new { login = "dev1" },
            labels = new[] { new { name = "git-console", color = "cccccc" } },
            assignees = new[] { new { login = "reviewer1" } },
            milestone = new { title = "M1" },
            comments = new[]
            {
                new { id = "pc1", author = new { login = "reviewer1" }, body = "Looks good", createdAt = "2026-12-28T10:00:00Z" }
            },
            statusCheckRollup = new object[]
            {
                new { name = "build", status = "COMPLETED", conclusion = "SUCCESS" },
                new { name = "unit-tests", status = "COMPLETED", conclusion = "FAILURE" },
                new { context = "lint", state = "PENDING" }
            },
            reviews = new[]
            {
                new { author = new { login = "reviewer1" }, state = "APPROVED", submittedAt = "2026-12-28T11:00:00Z", body = "LGTM" }
            },
            changedFiles = 4,
            additions = 120,
            deletions = 15,
            createdAt = "2026-12-28T09:00:00Z",
            updatedAt = "2026-12-28T11:30:00Z"
        };

        var mock = new MockExecutor { Result = new(0, JsonSerializer.Serialize(payload)) };
        var reader = new GitHubReader(mock);

        var result = await reader.GetPullAsync(Repo, 45);

        Assert.IsTrue(result.Available);
        var pr = result.Item!;
        Assert.AreEqual(45, pr.Number);
        Assert.IsTrue(pr.IsDraft);
        Assert.AreEqual("MERGEABLE", pr.Mergeable);
        Assert.AreEqual("feat/gh-adapter", pr.HeadRefName);
        Assert.AreEqual(Sha, pr.HeadCommit);
        Assert.AreEqual("master", pr.BaseRefName);
        Assert.AreEqual("Summary with [redacted]", pr.Body);
        Assert.AreEqual(4, pr.ChangedFilesCount);
        Assert.AreEqual(120, pr.Additions);
        Assert.AreEqual(15, pr.Deletions);
        Assert.HasCount(3, pr.Checks);
        Assert.AreEqual(3, pr.ChecksSummary.Total);
        Assert.AreEqual(1, pr.ChecksSummary.Passed);
        Assert.AreEqual(1, pr.ChecksSummary.Failed);
        Assert.AreEqual(1, pr.ChecksSummary.Pending);
        Assert.AreEqual("failure", pr.ChecksSummary.OverallStatus);
        Assert.HasCount(1, pr.Reviews);
        Assert.AreEqual("APPROVED", pr.Reviews[0].State);
    }

    // ===== 4. Controlled light writes (body via stdin, --repo explicit, zero shell) =====

    [TestMethod]
    public async Task CreateIssueStreamsBodyViaStdinAndParsesCreatedUrl()
    {
        var mock = new MockExecutor { Result = new(0, $"https://github.com/{Repo}/issues/99\n") };
        var reader = new GitHubReader(mock);
        const string body = "Line 1\nLine 2 with $(whoami) && `echo hi`";

        var result = await reader.CreateIssueAsync(Repo, new GitHubCreateIssueRequest(
            Title: "Bug report",
            Body: body,
            Labels: ["bug", "p1"]));

        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual(99, result.Number);
        Assert.AreEqual($"https://github.com/{Repo}/issues/99", result.Url);
        Assert.IsNull(result.ErrorCode);

        var cmd = mock.Last!;
        CollectionAssert.AreEqual(new[]
        {
            "issue", "create",
            "--repo", "github.com/org/project",
            "--title", "Bug report",
            "--body-file", "-",
            "--label", "bug",
            "--label", "p1"
        }, cmd.Arguments.ToArray());
        Assert.AreEqual(body, cmd.StandardInput);
        Assert.IsFalse(cmd.Arguments.Any(a => a.Contains("Line 1", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task CreateIssueAndPullCommentsStreamBodyViaStdin()
    {
        var mock = new MockExecutor { Result = new(0, $"https://github.com/{Repo}/issues/12#issuecomment-555\n") };
        var reader = new GitHubReader(mock);

        var issueComment = await reader.CreateIssueCommentAsync(Repo, 12, new GitHubCreateCommentRequest("Looks great!"));
        Assert.IsTrue(issueComment.Succeeded);
        Assert.AreEqual(12, issueComment.Number);
        Assert.AreEqual($"https://github.com/{Repo}/issues/12#issuecomment-555", issueComment.Url);
        CollectionAssert.AreEqual(
            new[] { "issue", "comment", "12", "--repo", "github.com/org/project", "--body-file", "-" },
            mock.Last!.Arguments.ToArray());
        Assert.AreEqual("Looks great!", mock.Last.StandardInput);

        mock.Result = new(0, $"https://github.com/{Repo}/pull/45#issuecomment-777\n");
        var prComment = await reader.CreatePullCommentAsync(Repo, 45, new GitHubCreateCommentRequest("Nit: rename var"));
        Assert.IsTrue(prComment.Succeeded);
        Assert.AreEqual(45, prComment.Number);
        CollectionAssert.AreEqual(
            new[] { "pr", "comment", "45", "--repo", "github.com/org/project", "--body-file", "-" },
            mock.Last!.Arguments.ToArray());
        Assert.AreEqual("Nit: rename var", mock.Last.StandardInput);
    }

    [TestMethod]
    public async Task CreatePullRequestDefaultsToDraftStreamsBodyViaStdinAndMapsUnpushedBranch()
    {
        var mock = new MockExecutor { Result = new(0, $"https://github.com/{Repo}/pull/101\n") };
        var reader = new GitHubReader(mock);

        var created = await reader.CreatePullRequestAsync(Repo, new GitHubCreatePullRequest(
            Title: "Draft PR for S2",
            HeadBranch: "feat/486-s2-gh-adapter",
            BaseBranch: "master",
            Body: "PR description via stdin"));

        Assert.IsTrue(created.Succeeded);
        Assert.AreEqual(101, created.Number);
        Assert.AreEqual($"https://github.com/{Repo}/pull/101", created.Url);

        CollectionAssert.AreEqual(new[]
        {
            "pr", "create",
            "--repo", "github.com/org/project",
            "--base", "master",
            "--head", "feat/486-s2-gh-adapter",
            "--title", "Draft PR for S2",
            "--body-file", "-",
            "--draft"
        }, mock.Last!.Arguments.ToArray());
        Assert.AreEqual("PR description via stdin", mock.Last.StandardInput);
        Assert.IsFalse(mock.Last.Arguments.Any(a => a.Contains("PR description", StringComparison.Ordinal)));

        // Unpushed branch error mapping
        mock.Result = new(1, "", false, "pull request create failed: GraphQL: Head sha can't be blank");
        var unpushed = await reader.CreatePullRequestAsync(Repo, new GitHubCreatePullRequest(
            Title: "Draft PR", HeadBranch: "feat/local-only", BaseBranch: "master"));
        Assert.IsFalse(unpushed.Succeeded);
        Assert.AreEqual(GitHubErrorCodes.BranchNotPushedToRemote, unpushed.ErrorCode);

        // Invalid branch names rejected before executor call
        int calls = mock.Calls.Count;
        await Assert.ThrowsAsync<ArgumentException>(() => reader.CreatePullRequestAsync(Repo,
            new GitHubCreatePullRequest("T", "-bad", "master")));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.CreatePullRequestAsync(Repo,
            new GitHubCreatePullRequest("T", "master", "master")));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.CreatePullRequestAsync(Repo,
            new GitHubCreatePullRequest("T", "feat/a..b", "master")));
        Assert.HasCount(calls, mock.Calls);
    }

    // ===== 5. Outbound secret detection & blocking =====

    [TestMethod]
    [DataRow("Here is my token ghp_1234567890abcdef123456")]
    [DataRow("PAT: github_pat_11ABCDEF0123456789_secret")]
    [DataRow("AWS key AKIAIOSFODNN7EXAMPLE leaked")]
    [DataRow("-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEA\n-----END RSA PRIVATE KEY-----")]
    [DataRow("-----BEGIN OPENSSH PRIVATE KEY-----\nabc")]
    [DataRow("OpenAI sk-proj-1234567890abcdefghijklmno")]
    [DataRow("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9")]
    [DataRow("Remote https://user:secretpass@github.com/org/project.git")]
    public async Task WriteCommandsBlockSecretsInBodyAndTitleWithoutInvokingExecutor(string secretText)
    {
        var mock = new MockExecutor();
        var reader = new GitHubReader(mock);

        var r1 = await reader.CreateIssueAsync(Repo, new GitHubCreateIssueRequest("Normal title", Body: secretText));
        var r2 = await reader.CreateIssueAsync(Repo, new GitHubCreateIssueRequest(secretText.Replace('\n', ' '), Body: "Clean body"));
        var r3 = await reader.CreateIssueCommentAsync(Repo, 1, new GitHubCreateCommentRequest(secretText));
        var r4 = await reader.CreatePullCommentAsync(Repo, 1, new GitHubCreateCommentRequest(secretText));
        var r5 = await reader.CreatePullRequestAsync(Repo, new GitHubCreatePullRequest("Draft", "feat/a", "master", Body: secretText));

        foreach (var r in new[] { r1, r2, r3, r4, r5 })
        {
            Assert.IsFalse(r.Succeeded);
            Assert.AreEqual(GitHubErrorCodes.SecretDetectedInBody, r.ErrorCode);
        }

        Assert.IsEmpty(mock.Calls);
        Assert.IsTrue(GitHubSecurity.ContainsSecret(secretText));
        Assert.Contains("[redacted]", GitHubReader.Redact(secretText));
    }

    [TestMethod]
    public void CommandFactoryAlsoRefusesSecretsDirectlyForDefenseInDepth()
    {
        Assert.Throws<ArgumentException>(() =>
            GitHubCommand.CreateIssue(Repo, new GitHubCreateIssueRequest("Title", "ghp_directCallSecret")));
        Assert.Throws<ArgumentException>(() =>
            GitHubCommand.CreateIssueComment(Repo, 1, new GitHubCreateCommentRequest("AKIAIOSFODNN7EXAMPLE")));
        Assert.Throws<ArgumentException>(() =>
            GitHubCommand.CreatePullRequest(Repo, new GitHubCreatePullRequest("T", "feat/a", "master", "-----BEGIN PRIVATE KEY-----")));
    }

    // ===== 6. Failure classification matrix (missing gh, unauth, timeout, rate limit, truncated, 404) =====

    [TestMethod]
    public async Task ReadAndWriteOperationsClassifyUnavailableUnauthTimeoutRateLimitAndTruncation()
    {
        var mock = new MockExecutor();
        var reader = new GitHubReader(mock, new GitReadLimits(TimeSpan.FromSeconds(5), 512));

        // 1. Missing gh CLI
        mock.Error = new GitReadException(GitHubErrorCodes.GhUnavailable);
        Assert.AreEqual(GitHubErrorCodes.GhUnavailable, (await reader.ListIssuesAsync(Repo)).ErrorCode);
        Assert.AreEqual(GitHubErrorCodes.GhUnavailable, (await reader.GetPullAsync(Repo, 1)).ErrorCode);
        Assert.AreEqual(GitHubErrorCodes.GhUnavailable, (await reader.CreateIssueAsync(Repo, new("T"))).ErrorCode);

        // 2. Timeout
        mock.Error = new GitReadException(GitHubErrorCodes.GhTimeout);
        Assert.AreEqual(GitHubErrorCodes.GhTimeout, (await reader.ListPullsAsync(Repo)).ErrorCode);
        Assert.AreEqual(GitHubErrorCodes.GhTimeout, (await reader.GetIssueAsync(Repo, 1)).ErrorCode);
        Assert.AreEqual(GitHubErrorCodes.GhTimeout, (await reader.CreateIssueCommentAsync(Repo, 1, new("hi"))).ErrorCode);

        // 3. Rate limit with Retry-After
        mock.Error = null;
        mock.Result = new(1, "", false, "HTTP 429: API rate limit exceeded. Retry-After: 45");
        var rateLimitedList = await reader.ListIssuesAsync(Repo);
        Assert.IsFalse(rateLimitedList.Available);
        Assert.AreEqual(GitHubErrorCodes.GhRateLimited, rateLimitedList.ErrorCode);
        Assert.AreEqual(45, rateLimitedList.RetryAfterSeconds);

        var rateLimitedWrite = await reader.CreateIssueAsync(Repo, new("T"));
        Assert.IsFalse(rateLimitedWrite.Succeeded);
        Assert.AreEqual(GitHubErrorCodes.GhRateLimited, rateLimitedWrite.ErrorCode);
        Assert.AreEqual(45, rateLimitedWrite.RetryAfterSeconds);

        // 4. Not authenticated
        mock.Result = new(1, "", false, "HTTP 401: Bad credentials (gh auth login)");
        Assert.AreEqual(GitHubErrorCodes.GhNotAuthenticated, (await reader.GetIssueAsync(Repo, 1)).ErrorCode);
        Assert.AreEqual(GitHubErrorCodes.GhNotAuthenticated, (await reader.CreatePullRequestAsync(Repo, new("T", "feat/a", "master"))).ErrorCode);

        // 5. Not found
        mock.Result = new(1, "", false, "GraphQL: Could not resolve to an Issue with the number of 999.");
        Assert.AreEqual(GitHubErrorCodes.NotFound, (await reader.GetIssueAsync(Repo, 999)).ErrorCode);

        // 6. Truncated output
        mock.Result = new(0, "[]", Truncated: true);
        Assert.AreEqual(GitHubErrorCodes.OutputTruncated, (await reader.ListIssuesAsync(Repo)).ErrorCode);

        // 7. Untrusted redirect URL on create
        mock.Result = new(0, "https://github.com/evil/repo/issues/1\n");
        var badUrl = await reader.CreateIssueAsync(Repo, new("T"));
        Assert.IsFalse(badUrl.Succeeded);
        Assert.AreEqual(GitHubErrorCodes.CommandFailed, badUrl.ErrorCode);
    }

    private static object MakeIssueJson(int number, string title, int comments, string updatedAt) => new
    {
        number,
        title,
        state = "OPEN",
        url = $"https://github.com/{Repo}/issues/{number}",
        author = new { login = "alice" },
        labels = new[] { new { name = "bug", color = "d73a4a" } },
        assignees = new[] { new { login = "bob" } },
        milestone = new { title = "v1" },
        comments = Enumerable.Range(0, comments).Select(i => new { id = $"m{i}" }).ToArray(),
        createdAt = "2026-12-27T00:00:00Z",
        updatedAt
    };

    private static object MakePullJson(int number, string title, bool isDraft) => new
    {
        number,
        title,
        state = "MERGED",
        url = $"https://github.com/{Repo}/pull/{number}",
        isDraft,
        headRefName = $"feat/pr-{number}",
        headRefOid = Sha,
        baseRefName = "main",
        author = new { login = "dev" },
        labels = Array.Empty<object>(),
        assignees = Array.Empty<object>(),
        milestone = (object?)null,
        comments = 0,
        createdAt = "2026-12-27T00:00:00Z",
        updatedAt = "2026-12-28T00:00:00Z"
    };
}
