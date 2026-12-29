using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingGit;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.IntegrationTests;

public sealed partial class WorkspaceAuthorizationTests
{
    private readonly GitHubAuditLog _githubAudit = new();

    private sealed class GitHubAuditLog : ILogger<WorkspaceGitHubApiController>
    {
        internal readonly ConcurrentQueue<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, ex));
    }

    private const string PullLink = HubRoot + "tasks/task/pulls/8";
    private const string IssueComment = HubRoot + "issues/7/comments";
    private const string PullComment = HubRoot + "pulls/8/comments";

    private Task<HttpResponseMessage> PostHub(string route, object payload, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(payload) };
        if (key != null) request.Headers.Add("Idempotency-Key", key);
        return _client.SendAsync(request);
    }

    private static async Task<JsonElement> ResponseJson(HttpResponseMessage response, HttpStatusCode status)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(status, response.StatusCode, response.RequestMessage?.RequestUri + " " + text);
            return JsonSerializer.Deserialize<JsonElement>(text);
        }
    }

    [TestMethod]
    public async Task GitHubAuthorizationMatrixForAllReadAndWriteRoutes()
    {
        await InitHubAsync();
        await GrantAsync("ReadOnly", "ws:github.read", "ws:github.write");
        await GrantAsync("Manage", "ws:github.read");
        await GrantAsync("Write", "ws:github.write");
        var reads = GitHubReads.Except([SearchRoute]).Concat([HubRoot + "status", HubRoot + "pulls/8",
            HubRoot + "tasks/task/pulls"]).ToArray();
        var writes = new (HttpMethod Method, string Route)[]
        {
            (HttpMethod.Post, HubRoot + "issues"), (HttpMethod.Post, HubRoot + "pulls"),
            (HttpMethod.Post, IssueComment), (HttpMethod.Post, PullComment),
            (HttpMethod.Put, LinkRoute), (HttpMethod.Put, PullLink),
            (HttpMethod.Delete, LinkRoute), (HttpMethod.Delete, PullLink)
        };
        foreach (var actor in new string?[] { null, "Admin", "ReadOnly", "Manage", "Write" })
        {
            if (actor != null) As(actor);
            if (actor == "Admin") _client.DefaultRequestHeaders.Add("Test-External", "true");
            var denied = actor == null ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
            if (actor is null or "Admin" or "Write")
                foreach (var path in reads) Assert.AreEqual(denied, (await _client.GetAsync(path)).StatusCode, path);
            foreach (var (method, route) in writes)
            {
                using var request = new HttpRequestMessage(method, route);
                if (method == HttpMethod.Post)
                    request.Content = JsonContent.Create(new { title = "test", headBranch = "dev", baseBranch = "main", body = "ok" });
                using var response = await _client.SendAsync(request);
                Assert.AreEqual(actor == "Write" ? HttpStatusCode.OK : denied, response.StatusCode, $"{actor} {method} {route}");
            }
            if (actor != "Write") Assert.IsTrue(_github.Calls.IsEmpty);
            _client.DefaultRequestHeaders.Remove("Test-External");
        }
        As("Manage");
        foreach (var route in reads.Where(r => r != CheckRoute)) await ReadHub(route);
    }

    [TestMethod]
    public async Task GitHubStatusBeforeWorkspaceCheckoutStillReportsLogin()
    {
        As("Admin");
        var status = await ReadHub(HubRoot + "status");
        Assert.IsTrue(status.GetProperty("installed").GetBoolean());
        Assert.IsTrue(status.GetProperty("authenticated").GetBoolean());
        Assert.IsFalse(status.GetProperty("available").GetBoolean());
        Assert.AreEqual(0, status.GetProperty("remotes").GetArrayLength());
        Assert.HasCount(1, _github.Calls);
    }

    [TestMethod]
    public async Task GitHubReplayingCreationDoesNotUndoALaterUnlink()
    {
        await InitHubAsync();
        As("Admin");
        var payload = new { title = "first issue", linkTaskId = "task" };
        var route = HubRoot + "issues";
        var original = await ResponseJson(await PostHub(route, payload, "create-1"), HttpStatusCode.OK);
        Assert.IsTrue(original.GetProperty("linked").GetBoolean());
        Assert.AreEqual(HttpStatusCode.OK, (await _client.DeleteAsync(LinkRoute)).StatusCode);
        var replay = await ResponseJson(await PostHub(route, payload, "create-1"), HttpStatusCode.OK);
        Assert.AreEqual(original.GetRawText(), replay.GetRawText());
        Assert.AreEqual(0, (await ReadHub(HubRoot + "tasks/task/issues")).GetProperty("items").GetArrayLength());
        Assert.HasCount(1, _github.Calls);
    }

    [TestMethod]
    public async Task GitHubStatusHandlesMissingLoggedOutAndActiveAccountWithoutRawScopes()
    {
        As("Admin");
        await InitHubAsync();
        _github.Missing = true;
        var route = HubRoot + "status";
        var status = await ReadHub(route);
        Assert.IsFalse(status.GetProperty("installed").GetBoolean());
        Assert.AreEqual("gh_unavailable", status.GetProperty("errorCode").GetString());
        _clock.Now = _clock.Now.AddSeconds(15);
        _github.Missing = false;
        _github.Respond = _ => Task.FromResult(new GitHubOutput(1, @"gh auth login D:\sensitive ghp_private"));
        status = await ReadHub(route);
        Assert.IsTrue(status.GetProperty("installed").GetBoolean());
        Assert.IsFalse(status.GetProperty("authenticated").GetBoolean());
        Assert.AreEqual("gh_not_authenticated", status.GetProperty("errorCode").GetString());
        Assert.DoesNotContain("sensitive", status.GetRawText());
        Assert.DoesNotContain("ghp_", status.GetRawText());
        _clock.Now = _clock.Now.AddSeconds(15);
        _github.Respond = null;
        status = await ReadHub(route);
        Assert.AreEqual("alice", status.GetProperty("account").GetString());
        Assert.AreEqual("org/project", status.GetProperty("repository").GetString());
        Assert.IsTrue(status.GetProperty("permissions").GetProperty("privateRepositories").GetBoolean());
        Assert.DoesNotContain("private-scope", status.GetRawText());
    }

    [TestMethod]
    public async Task GitHubFiltersPagingDetailsAndPerCallerProjection()
    {
        await InitHubAsync();
        await GrantAsync("ReadOnly", "ws:github.read");
        As("ReadOnly");
        _github.Respond = command =>
        {
            bool pr = command.Arguments[0] == "pr";
            object Item(int n) => new
            {
                number = n, title = "safe", state = "OPEN",
                url = $"https://github.com/org/project/{(pr ? "pull" : "issues")}/{n}",
                author = new { login = "alice" }, body = @"text ghp_hidden D:\private", isDraft = true,
                labels = new[] { new { name = "bug", description = @"D:\private" } },
                comments = new[] { new { body = @"reply ghp_private D:\private" } },
                reviews = new[] { new { state = "APPROVED", body = @"ok D:\private" } },
                statusCheckRollup = new[] { new { name = "ci", status = "COMPLETED", conclusion = "SUCCESS" } }
            };
            return Task.FromResult(new GitHubOutput(0, JsonSerializer.Serialize<object>(
                command.Arguments[1] == "view" ? Item(2) : new[] { Item(1), Item(2), Item(3) })));
        };
        foreach (string list in new[] { "issues", "pulls" })
        {
            var page = await ReadHub(HubRoot + list +
                "?state=closed&page=2&perPage=1&labels=bug&labels=ui&assignee=alice&search=fix&sort=updated&direction=asc");
            var command = _github.Calls.Last();
            foreach (var arg in new[] { "--limit 3", "--state closed", "--label bug", "--label ui",
                "--assignee alice", "--search fix sort:updated-asc" }) Assert.Contains(arg, command);
            Assert.AreEqual(2, page.GetProperty("items")[0].GetProperty("number").GetInt32());
            Assert.IsTrue(page.GetProperty("hasMore").GetBoolean());
            Assert.AreEqual(3, page.GetProperty("nextPage").GetInt32());
            Assert.DoesNotContain("D:", page.GetRawText());
            var detail = (await ReadHub(HubRoot + list + "/2")).GetProperty(list == "pulls" ? "pull" : "issue");
            Assert.AreEqual("alice", detail.GetProperty("author").GetString());
            Assert.Contains("reply", detail.GetProperty("comments")[0].GetProperty("body").GetString()!);
            Assert.DoesNotContain("ghp_", detail.GetRawText());
            Assert.DoesNotContain("D:", detail.GetRawText());
            if (list == "pulls")
                Assert.AreEqual("SUCCESS", detail.GetProperty("checks")[0].GetProperty("conclusion").GetString());
        }
        As("Admin");
        Assert.Contains("D:", (await ReadHub(HubRoot + "pulls/2")).GetRawText());
        Assert.HasCount(4, _github.Calls);
        foreach (var query in new[] { "page=0", "limit=101", "perPage=1&limit=1", "remote=other",
            "state=merged", "page=1&page=2", "repo=other", "search=ghp_private" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.GetAsync(HubRoot + "issues?" + query)).StatusCode, query);
        Assert.HasCount(4, _github.Calls);
    }

    [TestMethod]
    public async Task GitHubLinksAreTypedScopedAndReadFreshEvenOnCachedPages()
    {
        await InitHubAsync();
        As("Admin");
        foreach (var (list, number, path) in new[] { ("issues", 7, "issues"), ("pulls", 8, "pull") })
        {
            var route = HubRoot + "tasks/task/" + list;
            var item = route + "/" + number;
            var page = HubRoot + list;
            Assert.AreEqual(0, (await ReadHub(page)).GetProperty("items")[0].GetProperty("linkedTaskIds").GetArrayLength());
            for (int i = 0; i < 2; i++) await ReadHub(item, true);
            var sources = (await ReadHub(route)).GetProperty("items");
            Assert.AreEqual(1, sources.GetArrayLength());
            Assert.AreEqual($"https://github.com/org/project/{path}/{number}", sources[0].GetProperty("url").GetString());
            Assert.AreEqual("task", (await ReadHub(page)).GetProperty("items")[0].GetProperty("linkedTaskIds")[0].GetString());
            Assert.AreEqual("task", (await ReadHub(page + "/" + number)).GetProperty("taskIds")[0].GetString());
            Assert.AreEqual(HttpStatusCode.NotFound, (await _client.PutAsync(item.Replace("/task/", "/foreign-task/"), null)).StatusCode);
        }
        Assert.HasCount(4, _github.Calls);
        _github.Missing = true;
        _clock.Now = _clock.Now.AddSeconds(30);
        foreach (var link in new[] { LinkRoute, PullLink })
        {
            for (int i = 0; i < 2; i++) Assert.AreEqual(HttpStatusCode.OK, (await _client.DeleteAsync(link)).StatusCode);
            Assert.AreEqual(0, (await ReadHub(link[..link.LastIndexOf('/')])).GetProperty("items").GetArrayLength());
        }
        Assert.HasCount(4, _github.Calls);
    }

    [TestMethod]
    public async Task GitHubExistingIssueLinkSurvivesSchemaUpgrade()
    {
        await InitHubAsync();
        As("Admin");
        await _db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE task_github_issues DROP COLUMN item_kind;
            """);
        var root = (await ReadHub(HubRoot + "status")).GetProperty("rootId").GetString();
        await _db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_github_issues VALUES ('default',{root},'org/project',7,'task','Admin',datetime('now'))
            """);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(_db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(_db);
        Assert.AreEqual(7, (await ReadHub(HubRoot + "tasks/task/issues")).GetProperty("items")[0].GetProperty("number").GetInt32());
        Assert.AreEqual(0, (await ReadHub(HubRoot + "tasks/task/pulls")).GetProperty("items").GetArrayLength());
    }

    [TestMethod]
    public async Task GitHubSecretRejectedBeforeAnyGhCallAndAuditOnlyContainsDigest()
    {
        await InitHubAsync();
        As("Admin");
        const string secret = "ghp_synthetic_test_value";
        foreach (string route in new[] { HubRoot + "issues", HubRoot + "pulls", IssueComment, PullComment })
        {
            var result = await ResponseJson(await PostHub(route, new
                { title = "title", body = secret, headBranch = "dev", baseBranch = "main" }), HttpStatusCode.BadRequest);
            Assert.AreEqual("secret_detected_in_body", result.GetProperty("code").GetString());
            Assert.DoesNotContain(secret, result.GetRawText());
        }
        Assert.IsTrue(_github.Calls.IsEmpty);
        Assert.HasCount(4, _githubAudit.Lines);
        Assert.IsTrue(_githubAudit.Lines.All(line => line.Contains("Admin") && !line.Contains(secret)));
        Assert.AreEqual(HttpStatusCode.OK, (await PostHub(IssueComment, new { body = "private content" })).StatusCode);
        Assert.DoesNotContain("private content", _githubAudit.Lines.Last());
        Assert.DoesNotContain("private content", _github.Calls.Single());
    }

    [TestMethod]
    public async Task GitHubCreationUsesStdinDraftOnlyAndPrevalidatesTask()
    {
        await InitHubAsync();
        As("Admin");
        var pull = new { draft = true, title = "Draft", headBranch = "dev", baseBranch = "main", body = "text", linkTaskId = "task" };
        Assert.AreEqual(HttpStatusCode.BadRequest, (await PostHub(HubRoot + "pulls", pull with { draft = false })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await PostHub(HubRoot + "pulls", pull with { linkTaskId = "foreign-task" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await PostHub(IssueComment, new { body = "ok", rootId = "stale" })).StatusCode);
        Assert.IsTrue(_github.Calls.IsEmpty);
        _github.Respond = cmd =>
        {
            Assert.AreEqual("text", cmd.StandardInput);
            Assert.Contains("--body-file -", string.Join(' ', cmd.Arguments));
            if (cmd.Arguments[0] == "pr") Assert.Contains("--draft", cmd.Arguments);
            var path = cmd.Arguments[0] == "pr" ? "pull/8" : "issues/7";
            return Task.FromResult(new GitHubOutput(0, "https://github.com/org/project/" + path));
        };
        foreach (var list in new[] { "issues", "pulls" })
        {
            var created = await ResponseJson(await PostHub(HubRoot + list, pull, list), HttpStatusCode.OK);
            Assert.IsTrue(created.GetProperty("linked").GetBoolean());
            Assert.AreEqual(1, (await ReadHub(HubRoot + "tasks/task/" + list)).GetProperty("items").GetArrayLength());
        }
        _github.Respond = _ => Task.FromResult(new GitHubOutput(1, "head not found on remote"));
        var failed = await ResponseJson(await PostHub(HubRoot + "pulls", pull), HttpStatusCode.Conflict);
        Assert.AreEqual("branch_not_pushed_to_remote", failed.GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task GitHubSingleFlightExpiryAndInvalidation()
    {
        await InitHubAsync();
        As("Admin");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<GitHubOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.Respond = _ => { started.TrySetResult(); return complete.Task; };
        var first = ReadHub(HubRoot + "status");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = ReadHub(HubRoot + "status");
        using var cancelled = new CancellationTokenSource();
        var third = _client.GetAsync(HubRoot + "status", cancelled.Token);
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => third);
        complete.SetResult(new GitHubOutput(0, "Logged in to github.com account alice"));
        await Task.WhenAll(first, second);
        _github.Respond = null;
        _clock.Now = _clock.Now.AddSeconds(14);
        await ReadHub(HubRoot + "status");
        Assert.HasCount(1, _github.Calls);
        _clock.Now = _clock.Now.AddSeconds(1);
        await ReadHub(HubRoot + "status");
        Assert.HasCount(2, _github.Calls);
        await ReadHub(HubRoot + "issues");
        await ReadHub(HubRoot + "issues?state=all");
        await ReadHub(HubRoot + "issues");
        Assert.HasCount(4, _github.Calls);
        Assert.AreEqual(HttpStatusCode.OK, (await PostHub(IssueComment, new { body = "hello" })).StatusCode);
        await ReadHub(HubRoot + "issues");
        Assert.HasCount(6, _github.Calls);
    }

    [TestMethod]
    public async Task GitHubWriteIdempotencyConflictAndPerActorSlidingRateLimit()
    {
        await InitHubAsync();
        As("Admin");
        var payload = new { body = "hello" };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<GitHubOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.Respond = _ => { started.TrySetResult(); return complete.Task; };
        var first = PostHub(IssueComment, payload, "once");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var repeat = PostHub(IssueComment, payload, "once");
        complete.SetResult(new GitHubOutput(0, "https://github.com/org/project/issues/7"));
        foreach (var response in await Task.WhenAll(first, repeat))
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        _github.Respond = null;
        Assert.HasCount(1, _github.Calls);
        var conflict = await ResponseJson(await PostHub(IssueComment, new { body = "different" }, "once"), HttpStatusCode.Conflict);
        Assert.AreEqual("idempotency_key_conflict", conflict.GetProperty("code").GetString());
        for (int i = 1; i < 10; i++)
            Assert.AreEqual(HttpStatusCode.OK, (await PostHub(PullComment, payload, $"id-{i}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await PostHub(IssueComment, payload, "once")).StatusCode);
        var limited = await PostHub(IssueComment, payload);
        Assert.AreEqual(TimeSpan.FromSeconds(60), limited.Headers.RetryAfter?.Delta);
        var result = await ResponseJson(limited, HttpStatusCode.TooManyRequests);
        Assert.AreEqual("github_rate_limited", result.GetProperty("code").GetString());
        Assert.HasCount(10, _github.Calls);
        await GrantAsync("Write", "ws:github.write");
        As("Write");
        Assert.AreEqual(HttpStatusCode.OK, (await PostHub(IssueComment, payload, "once")).StatusCode);
        Assert.HasCount(11, _github.Calls);
        As("Admin");
        _clock.Now = _clock.Now.AddMinutes(1);
        _github.Respond = _ => Task.FromResult(new GitHubOutput(1, "rate limit exceeded Retry-After: 19"));
        result = await ResponseJson(await PostHub(IssueComment, payload, "retry"), HttpStatusCode.TooManyRequests);
        Assert.AreEqual(19, result.GetProperty("retryAfterSeconds").GetInt32());
        _github.Respond = null;
        Assert.AreEqual(HttpStatusCode.OK, (await PostHub(IssueComment, payload, "retry")).StatusCode);
    }
}
