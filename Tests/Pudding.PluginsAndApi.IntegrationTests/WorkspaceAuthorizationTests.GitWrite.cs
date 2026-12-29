using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PuddingGit;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Agents;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.IntegrationTests;

public sealed partial class WorkspaceAuthorizationTests
{
    private static readonly (HttpMethod Method, string Path)[] GitWrites =
    [
        (HttpMethod.Post, "stage"), (HttpMethod.Post, "unstage"), (HttpMethod.Post, "commit"),
        (HttpMethod.Post, "branches"), (HttpMethod.Post, "branches/switch"), (HttpMethod.Delete, "branches/demo"),
        (HttpMethod.Post, "remotes"), (HttpMethod.Patch, "remotes"), (HttpMethod.Delete, "remotes"),
        (HttpMethod.Put, "remotes/demo"), (HttpMethod.Delete, "remotes/demo")
    ];

    private async Task<JsonElement> GitResponse(HttpMethod method, string path, object? body = null,
        int status = 200, string? code = null)
    {
        using var request = new HttpRequestMessage(method, GitRoot + path);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(status, (int)response.StatusCode, $"{method} {path} {text}");
        if (status == 401) return default;
        Assert.IsTrue(response.Headers.CacheControl?.NoStore, path);
        var result = JsonSerializer.Deserialize<JsonElement>(text);
        if (status == 200) return result.GetProperty("data");
        Assert.IsFalse(result.TryGetProperty("stackTrace", out _));
        Assert.DoesNotContain(Project, result.GetProperty("message").GetString()!);
        if (result.TryGetProperty("workspaceId", out var id))
        {
            Assert.AreEqual("default", id.GetString());
            Assert.IsTrue(result.GetProperty("code").GetString() is "workspace_write_denied" or "workspace_access_denied");
        }
        else Assert.AreEqual(result.GetProperty("code").GetString(), result.GetProperty("error").GetProperty("code").GetString());
        if (code != null) Assert.AreEqual(code, result.GetProperty("code").GetString(), text);
        return result;
    }

    private async Task<string> GitSetup(bool initialCommit = true)
    {
        Git(Project, "init", "-b", "main");
        Git(Project, "config", "core.autocrlf", "false");
        if (initialCommit) Commit("one\n");
        As("Admin");
        return (await ReadGit("status")).GetProperty("rootId").GetString()!;
    }

    [TestMethod]
    public async Task GitWriteEveryEndpointEnforcesBearerWorkspaceAndOperation()
    {
        await GrantAsync("ReadOnly", WorkspaceGitReader.ReadPermission, WorkspaceGitReader.WritePermission,
            WorkspaceGitReader.ManagePermission);
        await GrantAsync("Manage", WorkspaceGitReader.ReadPermission);
        Git(Project, "init", "-b", "main");
        var reads = new[] { "diff/files", "capabilities", "remotes", "diff", "status" };
        foreach (var path in reads) await GitResponse(HttpMethod.Get, path, status: 401);
        foreach (var (method, path) in GitWrites) await GitResponse(method, path, new { }, 401);
        As("Admin");
        _client.DefaultRequestHeaders.Add("Test-External", "true");
        foreach (var path in reads) await GitResponse(HttpMethod.Get, path, status: 403);
        foreach (var (method, path) in GitWrites) await GitResponse(method, path, new { }, 403);
        _client.DefaultRequestHeaders.Remove("Test-External");

        var log = new GitAuditCapture();
        _server.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);
        foreach (var actor in new[] { "ReadOnly", "Manage" })
        {
            As(actor);
            var caps = await GitResponse(HttpMethod.Get, "capabilities");
            Assert.IsTrue(caps.GetProperty("canRead").GetBoolean());
            Assert.IsFalse(caps.GetProperty("canWrite").GetBoolean());
            Assert.IsFalse(caps.GetProperty("canManage").GetBoolean());
            Assert.IsFalse(caps.GetProperty("canViewPhysicalPath").GetBoolean());
            foreach (var (method, path) in GitWrites)
            {
                var admin = path.StartsWith("remotes") || method == HttpMethod.Delete;
                await GitResponse(method, path, new { }, 403,
                    actor == "ReadOnly" ? null : admin ? "git_manage_denied" : "git_write_denied");
            }
        }
        Assert.HasCount(GitWrites.Length * 2, log.Events);
        Assert.IsTrue(log.Events.Any(e => Equals(e["ResultCode"], "git_manage_denied")));
        Assert.IsTrue(log.Events.Any(e => Equals(e["ResultCode"], "workspace_write_denied")));
    }

    [TestMethod]
    public async Task GitWriteDeveloperStagesUnstagesAndCommitsWithServerIdentity()
    {
        var rootId = await GitSetup(false);
        var role = await GrantAsync("Write", WorkspaceGitReader.ReadPermission, WorkspaceGitReader.WritePermission,
            WorkspaceGitReader.ManagePermission, WorkspaceGitReader.PhysicalPermission);
        As("Write");
        var caps = await GitResponse(HttpMethod.Get, "capabilities");
        Assert.IsTrue(caps.GetProperty("canWrite").GetBoolean());
        Assert.IsTrue(caps.GetProperty("canViewPhysicalPath").GetBoolean());
        Assert.IsFalse(caps.GetProperty("canManage").GetBoolean());
        const string file = "中文 test.txt";
        File.WriteAllText(Path.Combine(Project, file), "content");
        var input = new { rootId, paths = new[] { file } };
        await GitResponse(HttpMethod.Post, "stage", input);
        await GitResponse(HttpMethod.Post, "unstage", input);
        Assert.StartsWith("??", Git(Project, "status", "--porcelain"));
        await GitResponse(HttpMethod.Post, "commit", new { rootId, message = "empty" }, 409, "nothing_staged");
        await GitResponse(HttpMethod.Post, "stage", input);
        var result = await GitResponse(HttpMethod.Post, "commit", new { rootId, message = "首个提交\n\nbody" });
        Assert.AreEqual(Git(Project, "rev-parse", "HEAD"), result.GetProperty("commit").GetString());
        Assert.AreEqual("首个提交", result.GetProperty("subject").GetString());
        Assert.AreEqual("Write", Git(Project, "log", "-1", "--format=%an"));
        Assert.EndsWith("@users.pudding.invalid", Git(Project, "log", "-1", "--format=%ae"));
        await GitResponse(HttpMethod.Post, "branches", new { rootId, name = "feat/dev", checkout = true });
        Assert.AreEqual("feat/dev", Git(Project, "branch", "--show-current"));
        await GitResponse(HttpMethod.Post, "branches/switch", new { rootId, name = "main" });
        await GitResponse(HttpMethod.Delete, "branches/feat/dev?rootId=" + rootId, status: 403);
        foreach (var (method, path) in GitWrites.Where(w => w.Path.StartsWith("remotes")))
            await GitResponse(method, path, new { rootId, name = "demo", url = "https://example.test/repo" }, 403);
        role.PermissionsJson = """["ws:git.read"]""";
        await _db.SaveChangesAsync();
        await GitResponse(HttpMethod.Post, "stage", input, 403, "git_write_denied");
    }

    private sealed class GitAuditCapture : ILoggerProvider, ILogger
    {
        internal readonly ConcurrentQueue<Dictionary<string, object?>> Events = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> fields && fields.Any(f => f.Key == "BeforeRef"))
                Events.Enqueue(fields.ToDictionary());
        }
    }

    [TestMethod]
    public async Task GitWriteAdminRemoteCrudRedactionAndStructuredAudit()
    {
        var rootId = await GitSetup();
        var log = new GitAuditCapture();
        _server.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);
        var caps = await GitResponse(HttpMethod.Get, "capabilities");
        Assert.IsTrue(caps.GetProperty("canManage").GetBoolean());
        Assert.IsTrue(caps.GetProperty("canWrite").GetBoolean());
        var head = Git(Project, "rev-parse", "HEAD");
        foreach (var url in new[] { "https://user:secret@example.test/a/b", "file:///C:/repo", "ext::calc",
            "https://example.test/a/b\n", "http://example.test/a" })
            await GitResponse(HttpMethod.Post, "remotes", new { rootId, name = "origin", url }, 400, "invalid_remote_url");
        var add = new { rootId, name = "origin", url = "https://github.com/example/repo.git" };
        await GitResponse(HttpMethod.Post, "remotes", add);
        await GitResponse(HttpMethod.Post, "remotes", add, 409, "remote_already_exists");
        await GitResponse(HttpMethod.Patch, "remotes", new { rootId, name = "origin", url = "git@example.test:a/b" });
        var remotes = await GitResponse(HttpMethod.Get, "remotes");
        Assert.AreEqual("git@example.test:a/b", remotes.GetProperty("items")[0].GetProperty("fetchUrl").GetString());
        await GitResponse(HttpMethod.Put, "remotes/origin", new { rootId, url = add.url });
        await GitResponse(HttpMethod.Delete, "remotes", new { rootId, name = "origin" });
        Git(Project, "remote", "add", "local", "https://user:secret@example.test/a");
        Assert.DoesNotContain("secret", (await ReadGit("remotes")).GetRawText());
        await GitResponse(HttpMethod.Delete, "remotes/local?rootId=" + rootId);
        Assert.AreEqual("", Git(Project, "remote"));
        Assert.HasCount(11, log.Events);
        var entry = log.Events.Single(e => Equals(e["Action"], "CreateRemote") && Equals(e["ResultCode"], "ok"));
        Assert.AreEqual("Admin", entry["ActorUserId"]);
        Assert.AreEqual("default", entry["WorkspaceId"]);
        Assert.AreEqual(rootId, entry["RootId"]);
        Assert.AreEqual(head, entry["BeforeRef"]);
        Assert.AreEqual(head, entry["AfterRef"]);
        Assert.IsNotNull(entry["TraceId"]);
        Assert.IsInstanceOfType<DateTimeOffset>(entry["OccurredAtUtc"]);
        Assert.IsTrue(log.Events.Any(e => Equals(e["ResultCode"], "invalid_remote_url")));
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(log.Events));
    }

    [TestMethod]
    public async Task GitWriteBranchNamesDirtyCheckoutAndSafeDeletion()
    {
        var rootId = await GitSetup();
        foreach (var name in new[] { "-f", "../foo", "foo.lock", "a b", "x@{y" })
            await GitResponse(HttpMethod.Post, "branches", new { rootId, name }, 400, "invalid_branch_name");
        var branch = new { rootId, name = "feat/test", startPoint = "main" };
        await GitResponse(HttpMethod.Post, "branches", branch);
        await GitResponse(HttpMethod.Post, "branches", branch, 409, "branch_exists");
        File.WriteAllText(Path.Combine(Project, "same.txt"), "new");
        await GitResponse(HttpMethod.Post, "branches/switch", new { rootId, branch.name }, 409, "worktree_dirty");
        Git(Project, "restore", "--", "same.txt");
        await GitResponse(HttpMethod.Delete, "branches/main?rootId=" + rootId, status: 409, code: "branch_protected");
        await GitResponse(HttpMethod.Delete, "branches/feat%2Ftest?rootId=" + rootId);
        Git(Project, "worktree", "add", "-b", "other", Path.Combine(_data, "other"));
        await GitResponse(HttpMethod.Post, "branches/switch", new { rootId, name = "other" }, 409,
            "branch_checked_out_in_other_worktree");
        await GitResponse(HttpMethod.Post, "branches", new { rootId, name = "pending", checkout = true });
        Commit("pending");
        await GitResponse(HttpMethod.Post, "branches/switch", new { rootId, name = "main" });
        await GitResponse(HttpMethod.Delete, "branches/pending?rootId=" + rootId, status: 409);
        Assert.AreEqual("pending", Git(Project, "branch", "--list", "pending"));
    }

    [TestMethod]
    public async Task GitWriteRejectsUnknownRootsPathsAndHiddenIndex()
    {
        var rootId = await GitSetup();
        await GitResponse(HttpMethod.Post, "stage", new { paths = new[] { "same.txt" } }, 400);
        await GitResponse(HttpMethod.Post, "stage", new { rootId = "stale", paths = new[] { "same.txt" } },
            404, "git_resource_not_found");
        await GitResponse(HttpMethod.Post, "commit", new { rootId, message = "fake", worktreeId = "fake" },
            404, "git_resource_not_found");
        foreach (var path in new[] { "../test", "-f", "D:/fake", ".git/config", "agents/file" })
            await GitResponse(HttpMethod.Post, "stage", new { rootId, paths = new[] { path } }, 400, "invalid_git_argument");
        await GitResponse(HttpMethod.Post, "stage", new { rootId, all = true, paths = new[] { "same.txt" } }, 400);
        await GitResponse(HttpMethod.Post, "stage", new { rootId, paths = Enumerable.Repeat("same.txt", 201) }, 400);
        await GitResponse(HttpMethod.Post, "commit", new { rootId, message = "a", author = "other" }, 400);
        Directory.CreateDirectory(Path.Combine(Project, "agents"));
        File.WriteAllText(Path.Combine(Project, "agents", "hidden.txt"), "internal");
        Git(Project, "add", "--", "agents/hidden.txt");
        await GitResponse(HttpMethod.Post, "commit", new { rootId, message = "hidden" }, 400, "invalid_git_argument");
        Assert.AreEqual("agents/hidden.txt", Git(Project, "diff", "--name-only", "--cached"));
    }

    [TestMethod]
    public async Task GitWriteCheckoutCannotReplaceManagedFiles()
    {
        var rootId = await GitSetup();
        Git(Project, "switch", "-c", "internal");
        Directory.CreateDirectory(Path.Combine(Project, "agents"));
        File.WriteAllText(Path.Combine(Project, "agents", "managed.txt"), "private");
        Git(Project, "add", "--", "agents/managed.txt");
        Git(Project, "commit", "-m", "internal");
        Git(Project, "switch", "main");
        await GitResponse(HttpMethod.Post, "branches/switch", new { rootId, name = "internal" }, 409, "worktree_protected");
        await GitResponse(HttpMethod.Post, "branches", new { rootId, name = "copy", startPoint = "internal", checkout = true },
            409, "worktree_protected");
        Assert.IsFalse(File.Exists(Path.Combine(Project, "agents", "managed.txt")));
        Assert.AreEqual("main", Git(Project, "branch", "--show-current"));
    }

    [TestMethod]
    public async Task GitWriteNonRepositoryCapabilitiesAndExplicitManageGrant()
    {
        Directory.CreateDirectory(Project);
        var role = await GrantAsync("Manage", WorkspaceGitReader.ReadPermission, WorkspaceGitReader.ManagePermission);
        As("Manage");
        var caps = await GitResponse(HttpMethod.Get, "capabilities");
        var rootId = caps.GetProperty("rootId").GetString();
        Assert.IsFalse(caps.GetProperty("isRepository").GetBoolean());
        Assert.IsTrue(caps.GetProperty("canManage").GetBoolean());
        Assert.IsFalse(caps.GetProperty("canWrite").GetBoolean());
        var remote = new { rootId, name = "origin", url = "https://example.test/repo" };
        await GitResponse(HttpMethod.Post, "remotes", remote, 404, "git_resource_not_found");
        Git(Project, "init", "-b", "main");
        await GitResponse(HttpMethod.Post, "remotes", remote);
        await GitResponse(HttpMethod.Post, "stage", new { rootId, paths = new[] { "demo" } }, 403, "git_write_denied");
        role.PermissionsJson = "[]";
        await _db.SaveChangesAsync();
        await GitResponse(HttpMethod.Get, "capabilities", status: 403);
        await GitResponse(HttpMethod.Delete, "remotes?name=origin&rootId=" + rootId, status: 403);
        Assert.AreEqual("origin", Git(Project, "remote"));
    }

    [TestMethod]
    public async Task GitWriteOccupiedLeasePreventsMutationEvenForAdmin()
    {
        var rootId = await GitSetup();
        const string task = "task1", assignment = "id1", agent = "agent1";
        _db.WorkspaceTasks.Add(new WorkspaceTaskEntity { WorkspaceId = "default", TaskId = task, Title = "editing",
            ActiveAssignmentId = assignment });
        _db.TaskAssignmentAttempts.Add(new TaskAssignmentAttemptEntity { WorkspaceId = "default", TaskId = task,
            AttemptId = assignment, AgentId = agent, Status = AssignmentAttemptStatus.InProgress });
        await _db.SaveChangesAsync();
        var trees = _server.Services.GetRequiredService<TaskCrewWorktrees>();
        var lease = await trees.AcquireAsync("default", TaskCrewWorktrees.OwnerKey(false, agent, task, assignment),
            new() { WorkspaceRoot = Project, PipelineStorageRoot = _data, RunId = "run-occupied", NodeId = assignment,
                Policy = new() { Mode = WorkspaceIsolationMode.IsolatePerNode } },
            default, TaskCrewWorktrees.BuildTaskBranchName(task, assignment));
        var worktreeId = (await GitResponse(HttpMethod.Get, "worktrees")).GetProperty("items")[0]
            .GetProperty("worktreeId").GetString();
        File.WriteAllText(Path.Combine(lease.WorkingDirectoryPath, "same.txt"), "busy");
        await GitResponse(HttpMethod.Post, "stage", new { rootId, worktreeId, paths = new[] { "same.txt" } },
            409, "worktree_occupied");
        await GitResponse(HttpMethod.Post, "remotes",
            new { rootId, worktreeId, name = "demo", url = "https://example.test/a" }, 409, "worktree_occupied");
        Assert.AreEqual("", Git(lease.WorkingDirectoryPath, "diff", "--cached", "--name-only"));
        Assert.AreEqual("", Git(Project, "remote"));
    }

    [TestMethod]
    public async Task GitWriteConcurrentMutationsSerializeAndRespectLifecycleLock()
    {
        var rootId = await GitSetup();
        var files = new[] { "one.txt", "two.txt", "three.txt" };
        foreach (var file in files) File.WriteAllText(Path.Combine(Project, file), "staged");
        var path = Path.Combine(Project, ".git", "pudding-lifecycle.lock");
        using (File.Create(path))
        {
            await GitResponse(HttpMethod.Post, "stage", new { rootId, paths = files }, 409, "repo_busy_locked");
        }
        File.Delete(path);
        var repo = await GitRepository.OpenAsync(Project);
        Assert.IsNotNull(repo);
        Task<JsonElement>[] pending;
        using (await GitLifecycleLock.AcquireAsync(repo))
        {
            pending = files.Select(f => GitResponse(HttpMethod.Post, "stage", new { rootId, paths = new[] { f } })).ToArray();
            Assert.IsTrue(pending.All(t => !t.IsCompleted));
        }
        await Task.WhenAll(pending);
        CollectionAssert.AreEquivalent(files, Git(Project, "diff", "--cached", "--name-only").Split('\n'));
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public async Task GitWriteDiffPagesWorkingHistoryCompareAndSingleFile()
    {
        var rootId = await GitSetup();
        var from = Git(Project, "rev-parse", "HEAD");
        var to = Commit("two\n");
        Git(Project, "branch", "start", from);
        File.WriteAllText(Path.Combine(Project, "same.txt"), "three\n");
        File.WriteAllBytes(Path.Combine(Project, "b.bin"), [0, 42, 0]);
        File.WriteAllText(Path.Combine(Project, "z.txt"), new string('x', 2 * 1024 * 1024 + 99));
        await GrantAsync("ReadOnly", WorkspaceGitReader.ReadPermission);
        As("ReadOnly");
        var page = await GitResponse(HttpMethod.Get, "diff/files?kind=working&limit=1");
        Assert.AreEqual(3, page.GetProperty("totalFiles").GetInt32());
        Assert.IsTrue(page.GetProperty("hasMore").GetBoolean());
        var row = page.GetProperty("items")[0];
        Assert.IsFalse(row.TryGetProperty("physicalPath", out _));
        Assert.AreEqual("M", row.GetProperty("status").GetString());
        var rest = await GitResponse(HttpMethod.Get, "diff/files?offset=1");
        Assert.IsTrue(rest.GetProperty("items")[0].GetProperty("binary").GetBoolean());
        Assert.IsTrue(rest.GetProperty("items")[1].GetProperty("tooLarge").GetBoolean());
        Assert.IsTrue((await GitResponse(HttpMethod.Get, "diff?path=z.txt")).GetProperty("truncated").GetBoolean());
        Assert.IsTrue((await GitResponse(HttpMethod.Get, "diff?path=b.bin")).GetProperty("binary").GetBoolean());
        await GitResponse(HttpMethod.Get, "diff/files?limit=201", status: 400);
        await GitResponse(HttpMethod.Get, "diff/files?offset=2001", status: 400);
        foreach (var query in new[] { "kind=history&to=" + to, "kind=compare&from=start&to=main",
            "kind=commit&to=" + to, $"kind=range&from={from}&to={to}" })
        {
            var manifest = await GitResponse(HttpMethod.Get, "diff/files?" + query);
            Assert.AreEqual(1, manifest.GetProperty("totalFiles").GetInt32());
            Assert.AreEqual(from, manifest.GetProperty("baseCommit").GetString());
            var patch = await GitResponse(HttpMethod.Get, "diff?" + query + "&path=same.txt");
            Assert.AreEqual("M", patch.GetProperty("fileStatus").GetString());
            Assert.Contains("+two", patch.GetProperty("patch").GetString()!);
        }
        As("Admin");
        var visible = await GitResponse(HttpMethod.Get, "diff/files?rootId=" + rootId);
        Assert.AreEqual(Path.Combine(Project, "same.txt"), visible.GetProperty("items")[0].GetProperty("physicalPath").GetString());
        var history = await GitResponse(HttpMethod.Get, "history?branch=start");
        Assert.AreEqual(from, history.GetProperty("items")[0].GetProperty("commit").GetString());
    }
}
