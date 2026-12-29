using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using PuddingGit;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.IntegrationTests;

public sealed partial class WorkspaceAuthorizationTests
{
    private const string HubRoot = Root + "/github/";
    private const string LinkRoute = HubRoot + "tasks/task/issues/7";
    private const string SearchRoute = GitRoot + "search?q=hello";
    private const string CheckRoute = HubRoot + "tasks/task/deliveries/frozen/checks?pr=8";
    private static readonly string[] GitHubReads = [HubRoot + "issues", HubRoot + "pulls", HubRoot + "issues/7",
        HubRoot + "pulls/8/checks", HubRoot + "tasks/task/issues", CheckRoute, SearchRoute];

    private readonly GitHubStub _github = new();

    private sealed class GitHubStub : IGitHubCommandExecutor
    {
        internal readonly ConcurrentQueue<string> Calls = new();
        internal bool Missing;
        internal Func<GitHubCommand, Task<GitHubOutput>>? Respond;
        internal string Head = new('b', 40);
        internal string Title = @"Hello D:\private\workspace ghp_privateValue";

        public Task<GitHubOutput> ExecuteAsync(GitHubCommand command, GitReadLimits limits, CancellationToken ct)
        {
            var args = command.Arguments;
            Calls.Enqueue(string.Join(' ', args));
            if (Missing) throw new GitReadException("gh_unavailable");
            if (Respond != null) return Respond(command);
            if (args[0] == "auth")
                return Task.FromResult(new GitHubOutput(0, "Logged in to github.com account alice\nToken scopes: 'repo', 'private-scope'"));
            if (args[1] is "create" or "comment")
            {
                var path = args[0] == "issue" ? "issues/7" : "pull/8";
                return Task.FromResult(new GitHubOutput(0, "https://github.com/org/project/" + path));
            }
            var issue = new { title = Title, number = 7, url = "https://github.com/org/project/issues/7", state = "OPEN" };
            var pr = new { title = "hello PR github_pat_never_show", number = 8, state = "OPEN", headRefOid = Head,
                url = "https://github.com/org/project/pull/8",
                statusCheckRollup = new[] { new { name = @"ci D:\private\data", status = "COMPLETED", conclusion = "SUCCESS" } } };
            object data = (args[0], args[1]) switch
            {
                ("issue", "list") => new[] { issue },
                ("issue", "view") => issue,
                ("pr", "list") => new[] { pr },
                ("pr", "view") => pr,
                ("run", "list") => new[] { new { databaseId = 12, workflowName = "test", status = "completed",
                    conclusion = "failure", headSha = args[5] } },
                _ => throw new AssertFailedException("Unexpected command")
            };
            return Task.FromResult(new GitHubOutput(0, JsonSerializer.Serialize(data)));
        }
    }

    private async Task<string> InitHubAsync()
    {
        Git(Project, "init", "-b", "main");
        Git(Project, "remote", "add", "origin", "git@github.com:Org/Project.git");
        _db.WorkspaceTasks.Add(new WorkspaceTaskEntity { TaskId = "task", WorkspaceId = "default", Title = "goal" });
        await _db.SaveChangesAsync();
        return Commit("first", @"Hello ghp_notReturned D:\private\checkout");
    }

    private async Task<JsonElement> ReadHub(string path, bool link = false)
    {
        using var response = link ? await _client.PutAsync(path, null) : await _client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path + " " + await response.Content.ReadAsStringAsync());
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [TestMethod]
    public async Task GitHubAllRoutesRequireWorkspaceAndGitGrantAndOnlyWritersMayLink()
    {
        var type = typeof(WorkspaceGitHubApiController);
        Assert.IsTrue(type.IsDefined(typeof(AuthorizeAttribute), true));
        Assert.IsFalse(type.IsDefined(typeof(AllowAnonymousAttribute), true));
        Assert.IsFalse(type.GetMethods().Any(m => m.IsDefined(typeof(AllowAnonymousAttribute), true)));
        await InitHubAsync();
        await GrantAsync("UserNone", WorkspaceGitReader.ReadPermission);
        await GrantAsync("ReadOnly", WorkspaceGitReader.ReadPermission);
        foreach (string? user in new string?[] { null, "UserNone", "Manage", "Write", "disabled" })
        {
            if (user != null) As(user);
            var expected = user == null ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
            foreach (string path in GitHubReads)
                Assert.AreEqual(expected, (await _client.GetAsync(path)).StatusCode, path + user);
            Assert.AreEqual(expected, (await _client.PutAsync(LinkRoute, null)).StatusCode);
        }
        As("ReadOnly");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.PutAsync(LinkRoute, null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.GetAsync(HubRoot + "issues?repo=evil")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.GetAsync(SearchRoute + "&q=extra")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync(HubRoot + "pulls?rootId=old")).StatusCode);
        Assert.IsTrue(_github.Calls.IsEmpty);
    }

    [TestMethod]
    public async Task GitHubMissingRepositoryCliAndRemoteDegradeWithoutLosingCommitSearch()
    {
        As("Admin");
        foreach (var route in GitHubReads.Append(LinkRoute))
            Assert.IsFalse((await ReadHub(route, route == LinkRoute)).GetProperty("available").GetBoolean());
        Assert.IsTrue(_github.Calls.IsEmpty);
        await InitHubAsync();
        _github.Missing = true;
        foreach (var route in new[] { HubRoot + "issues", HubRoot + "pulls", HubRoot + "pulls/8/checks", LinkRoute })
            Assert.IsFalse((await ReadHub(route, route == LinkRoute)).GetProperty("available").GetBoolean());
        var result = await ReadHub(SearchRoute);
        Assert.IsFalse(result.GetProperty("issuesAvailable").GetBoolean());
        Assert.AreEqual("commit", result.GetProperty("items")[0].GetProperty("kind").GetString());
        Assert.AreEqual(0, (await ReadHub(HubRoot + "tasks/task/issues")).GetProperty("items").GetArrayLength());
        Git(Project, "remote", "remove", "origin");
        Assert.IsFalse((await ReadHub(HubRoot + "issues")).GetProperty("available").GetBoolean());
        Assert.AreEqual(1, (await ReadHub(SearchRoute)).GetProperty("items").GetArrayLength());
    }

    [TestMethod]
    public async Task GitHubSearchRedactsPathsAndSecretsWithoutSendingQueryToGitHub()
    {
        string commit = await InitHubAsync();
        await GrantAsync("ReadOnly", WorkspaceGitReader.ReadPermission);
        await GrantAsync("Write", WorkspaceGitReader.ReadPermission, WorkspaceGitReader.PhysicalPermission);
        foreach (var user in new[] { "ReadOnly", "Write" })
        {
            As(user);
            var result = await ReadHub(SearchRoute);
            var items = result.GetProperty("items");
            CollectionAssert.AreEqual(new[] { "commit", "issue", "pr" },
                items.EnumerateArray().Select(i => i.GetProperty("kind").GetString()).ToArray());
            Assert.AreEqual(commit, items[0].GetProperty("commit").GetString());
            var checks = (await ReadHub(HubRoot + "pulls/8/checks")).GetProperty("items")[0].GetProperty("checks");
            var text = result.GetRawText() + checks.GetRawText() + (await ReadHub(HubRoot + "issues")).GetRawText();
            Assert.AreEqual(user == "Write", text.Contains("D:"));
            Assert.DoesNotContain("ghp_", text);
            Assert.DoesNotContain("github_pat_", text);
            Assert.AreEqual("SUCCESS", checks[0].GetProperty("conclusion").GetString());
        }
        Assert.IsTrue(_github.Calls.All(c => c.Contains("--repo github.com/org/project") && !c.Contains("hello")));
        var exact = (await ReadHub(GitRoot + "search?q=%237")).GetProperty("items");
        Assert.AreEqual("issue", exact[0].GetProperty("kind").GetString());
    }

    [TestMethod]
    public async Task GitHubIssueLinkIsScopedIdempotentAndBidirectional()
    {
        await InitHubAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(_db);
        await GrantAsync("Write", "ws:github.read", "ws:github.write");
        As("Write");
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.PutAsync(HubRoot + "tasks/foreign-task/issues/7", null)).StatusCode);
        Assert.IsTrue(_github.Calls.IsEmpty);
        Assert.IsFalse((await ReadHub(HubRoot + "tasks/task/issues/8", true)).GetProperty("available").GetBoolean());
        for (int i = 0; i < 3; i++)
        {
            var link = (await ReadHub(LinkRoute, true)).GetProperty("source");
            Assert.AreEqual("github-issue", link.GetProperty("kind").GetString());
            Assert.AreEqual("https://github.com/org/project/issues/7", link.GetProperty("url").GetString());
        }
        var ids = (await ReadHub(HubRoot + "issues/7")).GetProperty("taskIds");
        Assert.AreEqual("task", ids.EnumerateArray().Single().GetString());
        Assert.AreEqual(1, (await ReadHub(HubRoot + "tasks/task/issues")).GetProperty("items").GetArrayLength());
        Git(Project, "remote", "set-url", "origin", "https://github.com/org/another.git");
        Assert.AreEqual(0, (await ReadHub(HubRoot + "tasks/task/issues")).GetProperty("items").GetArrayLength());
        Assert.AreEqual(1, await _db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM task_github_issues").SingleAsync());
    }

    [TestMethod]
    public async Task GitHubChecksComparePrHeadWithFrozenDeliveryAndOnlyQueryRunsForItsCommit()
    {
        var head = await InitHubAsync();
        As("Admin");
        var frozen = JsonSerializer.Serialize(new { commit = head,
            policy = new { workspaceId = "default", taskId = "task", baseCommit = head } });
        await _db.Database.ExecuteSqlRawAsync("""
            INSERT INTO gate_runs(gate_run_id, workspace_id, action, target_kind, target_id, delivery_revision,
                contract_version, policy_version, initiator, source, snapshot_json, required_checks_json, created_at_utc)
            VALUES('frozen','default','complete','task','task',1,'c',1,'author','assignment',json_object(),'["a"]',datetime('now'))
            """);
        await _db.Database.ExecuteSqlAsync($"""
            INSERT INTO gate_task_snapshots(run_id,frozen,frozen_at) VALUES('frozen',{frozen},datetime('now'))
            """);
        Commit("later");
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync(CheckRoute.Replace("frozen", "other"))).StatusCode);
        Assert.IsTrue(_github.Calls.IsEmpty);
        var result = await ReadHub(CheckRoute);
        Assert.IsFalse(result.GetProperty("matchesDelivery").GetBoolean());
        Assert.AreEqual(head, result.GetProperty("items")[0].GetProperty("headCommit").GetString());
        Assert.AreEqual("failure", result.GetProperty("items")[0].GetProperty("conclusion").GetString());
        _github.Head = head;
        Assert.IsTrue((await ReadHub(CheckRoute)).GetProperty("matchesDelivery").GetBoolean());
        Assert.IsTrue(_github.Calls.Where(c => c.StartsWith("run ")).All(c => c.Contains("--commit " + head)));
    }
}
