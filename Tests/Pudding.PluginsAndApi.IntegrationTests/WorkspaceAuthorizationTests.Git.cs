using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Configuration;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Agents;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.IntegrationTests;

public sealed partial class WorkspaceAuthorizationTests
{
    private const string GitRoot = Root + "/git/";
    private static readonly string[] GitRoutes =
        ["status", "branches", "history", "diff", "worktrees", "tasks/t/deliveries", "tasks/t/deliveries/one/diff"];
    private string Project => _server.Services.GetRequiredService<PuddingDataPaths>().WorkspaceRoot("default");

    private async Task<AppRoleEntity> GrantAsync(string user, params string[] permissions)
    {
        var role = new AppRoleEntity { RoleId = "role-" + user, Name = user, PermissionsJson = JsonSerializer.Serialize(permissions) };
        _db.AppUserRoles.Add(new() { Role = role, User = await _db.AppUsers.SingleAsync(u => u.UserId == user) });
        await _db.SaveChangesAsync();
        return role;
    }

    private static string Git(string root, params string[] args)
    {
        Directory.CreateDirectory(root);
        var start = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_")).ToArray()) start.Environment.Remove(key);
        start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        foreach (var arg in new[] { "-c", "user.name=example", "-c", "user.email=dev@example.test",
            "-c", "core.hooksPath=/dev/null" }.Concat(args)) start.ArgumentList.Add(arg);
        using var git = Process.Start(start)!;
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        Assert.AreEqual(0, git.ExitCode, git.StandardError.ReadToEnd());
        return output.Trim();
    }

    private string Commit(string text, string subject = "initial")
    {
        File.WriteAllText(Path.Combine(Project, "same.txt"), text);
        Git(Project, "add", "same.txt");
        Git(Project, "commit", "-m", subject);
        return Git(Project, "rev-parse", "HEAD");
    }

    private async Task<JsonElement> ReadGit(string path)
    {
        using var response = await _client.GetAsync(GitRoot + path);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path + " " + await response.Content.ReadAsStringAsync());
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [TestMethod]
    public async Task GitEveryRouteRequiresIdentityWorkspaceAndExplicitOperation()
    {
        var type = typeof(WorkspaceGitApiController);
        Assert.IsTrue(type.IsDefined(typeof(AuthorizeAttribute), true));
        Assert.IsFalse(type.IsDefined(typeof(AllowAnonymousAttribute), true));
        Assert.IsFalse(type.GetMethods().Any(m => m.IsDefined(typeof(AllowAnonymousAttribute), true)));
        foreach (var path in GitRoutes)
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(GitRoot + path)).StatusCode, path);
        await GrantAsync("Manage", WorkspaceGitReader.PhysicalPermission);
        await GrantAsync("UserNone", WorkspaceGitReader.ReadPermission);
        foreach (string user in new[] { "Manage", "Write", "UserNone", "disabled" })
        {
            As(user);
            foreach (var path in GitRoutes)
                Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.GetAsync(GitRoot + path)).StatusCode, user + path);
        }
    }

    [TestMethod]
    public async Task GitNonRepositoryAndRoleRevocation()
    {
        Directory.CreateDirectory(Project);
        var role = await GrantAsync("ReadOnly", WorkspaceGitReader.ReadPermission);
        As("ReadOnly");
        foreach (var route in GitRoutes)
        {
            var response = await ReadGit(route);
            Assert.IsFalse(response.GetProperty("isRepository").GetBoolean());
            Assert.IsFalse(response.TryGetProperty("projectPath", out _));
        }
        role.PermissionsJson = "[]";
        await _db.SaveChangesAsync();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.GetAsync(GitRoot + "status")).StatusCode);
    }

    [TestMethod]
    public async Task GitRolesControlPhysicalPathsAndHistoryAndDiffAreBounded()
    {
        await GrantAsync("Write", WorkspaceGitReader.ReadPermission, WorkspaceGitReader.PhysicalPermission);
        await GrantAsync("ReadOnly", WorkspaceGitReader.ReadPermission);
        Git(Project, "init", "-b", "main");
        var first = Commit("one\n");
        var second = Commit("two\n" + Project, "second " + Project);
        File.WriteAllText(Path.Combine(Project, "same.txt"), "three\n" + Project + "\n/tmp/absolute-example\n");
        foreach (var user in new[] { "Admin", "Write", "ReadOnly" })
        {
            As(user);
            var status = await ReadGit("status");
            var change = status.GetProperty("data").GetProperty("changes")[0];
            Assert.AreEqual("same.txt", change.GetProperty("path").GetString());
            Assert.AreEqual("main", (await ReadGit("branches")).GetProperty("data").GetProperty("items")[0].GetProperty("name").GetString());
            var history = (await ReadGit("history?limit=1")).GetProperty("data");
            Assert.IsTrue(history.GetProperty("hasMore").GetBoolean());
            var subject = history.GetProperty("items")[0].GetProperty("subject").GetString()!;
            var diff = (await ReadGit("diff")).GetProperty("data");
            var patch = diff.GetProperty("patch").GetString()!;
            Assert.Contains("+three", patch);
            if (user == "ReadOnly")
            {
                Assert.IsFalse(status.TryGetProperty("projectPath", out _));
                Assert.IsFalse(change.TryGetProperty("physicalPath", out _));
                Assert.IsFalse(diff.TryGetProperty("physicalPaths", out _));
                Assert.DoesNotContain(Project, subject);
                Assert.DoesNotContain(Project, patch);
                Assert.DoesNotContain("absolute-example", patch);
            }
            else
            {
                Assert.AreEqual(Project, status.GetProperty("projectPath").GetString());
                Assert.AreEqual(Path.Combine(Project, "same.txt"), change.GetProperty("physicalPath").GetString());
                Assert.Contains(Project, subject);
                Assert.Contains(Project, patch);
            }
        }
        foreach (var query in new[] { $"kind=commit&to={second}", $"kind=range&from={first}&to={second}" })
        {
            var patch = (await ReadGit("diff?" + query)).GetProperty("data").GetProperty("patch").GetString()!;
            Assert.Contains("+two", patch);
            Assert.DoesNotContain("+three", patch);
        }
        foreach (var route in new[] { "diff?kind=commit&to=HEAD", "diff?path=../other", "diff?path=D:/outside",
            "diff?path=.git/config", "history?limit=101", "status?rootId=a&rootId=b", "status?worktreePath=foo" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.GetAsync(GitRoot + route)).StatusCode, route);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync(GitRoot + "status?rootId=wrong")).StatusCode);
    }

    [TestMethod]
    public async Task GitWorktreesPairRealLeasesWithTasksAndNeverExposeAnotherCheckout()
    {
        Git(Project, "init", "-b", "main");
        var head = Commit("one\n");
        var trees = _server.Services.GetRequiredService<TaskCrewWorktrees>();
        var roots = new Dictionary<string, string>();
        foreach (string suffix in new[] { "a", "b" })
        {
            var task = "task" + suffix;
            var assignment = "id" + suffix;
            var agent = "agent" + suffix;
            _db.WorkspaceTasks.Add(new WorkspaceTaskEntity { WorkspaceId = "default", TaskId = task,
                Title = "修改 " + Project, ActiveAssignmentId = assignment });
            _db.TaskAssignmentAttempts.Add(new TaskAssignmentAttemptEntity { WorkspaceId = "default", TaskId = task,
                AttemptId = assignment, AgentId = agent, Status = AssignmentAttemptStatus.InProgress });
            var lease = await trees.AcquireAsync("default", TaskCrewWorktrees.OwnerKey(suffix == "a", agent, task, assignment),
                new() { WorkspaceRoot = Project, PipelineStorageRoot = _data, RunId = "run" + suffix, NodeId = assignment,
                    Policy = new() { Mode = WorkspaceIsolationMode.IsolatePerNode } },
                default, TaskCrewWorktrees.BuildTaskBranchName(task, assignment));
            roots[task] = lease.WorkingDirectoryPath;
            File.WriteAllText(Path.Combine(roots[task], "same.txt"), "editing-" + task + "\n");
        }
        await _db.SaveChangesAsync();
        Git(Project, "worktree", "add", "-b", "unrelated", Path.Combine(_data, "unrelated"));
        await GrantAsync("ReadOnly", WorkspaceGitReader.ReadPermission);
        await GrantAsync("Write", WorkspaceGitReader.ReadPermission, WorkspaceGitReader.PhysicalPermission);
        foreach (string actor in new[] { "ReadOnly", "Write" })
        {
            As(actor);
            var items = (await ReadGit("worktrees")).GetProperty("data").GetProperty("items");
            Assert.AreEqual(2, items.GetArrayLength());
            foreach (var item in items.EnumerateArray())
            {
                var task = item.GetProperty("taskId").GetString()!;
                var id = item.GetProperty("worktreeId").GetString();
                var diff = await ReadGit("diff?worktreeId=" + id);
                Assert.AreEqual("agent" + task[^1], item.GetProperty("agentId").GetString());
                Assert.AreEqual(head, item.GetProperty("baseCommit").GetString());
                Assert.IsTrue(item.GetProperty("occupied").GetBoolean());
                Assert.Contains("+editing-" + task, diff.GetProperty("data").GetProperty("patch").GetString()!);
                if (actor == "Write")
                {
                    Assert.AreEqual(roots[task], item.GetProperty("worktreePath").GetString());
                    Assert.AreEqual(roots[task], diff.GetProperty("worktreePath").GetString());
                }
                else
                {
                    Assert.IsFalse(item.TryGetProperty("worktreePath", out _));
                    Assert.IsFalse(item.TryGetProperty("directory", out _));
                    Assert.IsFalse(diff.TryGetProperty("worktreePath", out _));
                    Assert.DoesNotContain(Project, item.GetProperty("title").GetString()!);
                }
            }
        }
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync(GitRoot + "status?worktreeId=unrelated")).StatusCode);
        var oldId = (await ReadGit("worktrees")).GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("taskId").GetString() == "taska").GetProperty("worktreeId").GetString();
        File.Copy(Path.Combine(roots["taskb"], ".git"), Path.Combine(roots["taska"], ".git"), true);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync(GitRoot + "status?worktreeId=" + oldId)).StatusCode);
    }

    [TestMethod]
    public async Task GitUntrackedFilesMustBeListedAndPreviewable()
    {
        Git(Project, "init", "-b", "main");
        Commit("tracked");
        File.WriteAllText(Path.Combine(Project, "new.txt"), "first\nsecond\n");
        File.WriteAllText(Path.Combine(Project, ".gitignore"), "ignored.txt\n");
        File.WriteAllText(Path.Combine(Project, "ignored.txt"), "never-return");
        File.WriteAllText(Path.Combine(Project, ".env"), "never-return");
        await GrantAsync("ReadOnly", WorkspaceGitReader.ReadPermission);
        As("ReadOnly");
        var diff = (await ReadGit("diff?kind=untracked&path=new.txt")).GetProperty("data");
        Assert.AreEqual("untracked", diff.GetProperty("kind").GetString());
        Assert.Contains("+first\n+second", diff.GetProperty("patch").GetString()!);
        foreach (var name in new[] { "same.txt", "ignored.txt", "missing.txt" })
            Assert.AreEqual(HttpStatusCode.NotFound,
                (await _client.GetAsync(GitRoot + "diff?kind=untracked&path=" + name)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.GetAsync(GitRoot + "diff?kind=untracked&path=.env")).StatusCode);
        Assert.AreEqual("", Git(Project, "diff", "--cached", "--name-only"));
    }

    [TestMethod]
    public async Task GitFrozenDeliveryNeverFollowsHeadOrClientRevisions()
    {
        As("Admin");
        Git(Project, "init", "-b", "main");
        var first = Commit("one\n");
        var second = Commit("delivered\n");
        _db.WorkspaceTasks.Add(new WorkspaceTaskEntity { WorkspaceId = "default", TaskId = "t", Title = "item" });
        await _db.SaveChangesAsync();
        var frozen = JsonSerializer.Serialize(new { commit = second, files = new[] { "same.txt" },
            diff = Git(Project, "diff", first, second), policy = new { workspaceId = "default", taskId = "t",
                worktree = Project, baseCommit = first } });
        await _db.Database.ExecuteSqlRawAsync("""
            INSERT INTO gate_runs(gate_run_id, workspace_id, action, target_kind, target_id, delivery_revision,
                contract_version, policy_version, initiator, source, snapshot_json, required_checks_json, created_at_utc)
            VALUES('one','default','complete','task','t',1,'c',1,'author','assignment',json_object(),'["a"]',datetime('now'))
            """);
        await _db.Database.ExecuteSqlAsync($"""
            INSERT INTO gate_task_snapshots(run_id,frozen,frozen_at) VALUES('one',{frozen},datetime('now'))
            """);
        var third = Commit("next\n");
        File.WriteAllText(Path.Combine(Project, "same.txt"), "editing\n");
        var deliveries = (await ReadGit("tasks/t/deliveries")).GetProperty("data");
        Assert.AreEqual("one", deliveries[0].GetProperty("deliveryId").GetString());
        const string route = "tasks/t/deliveries/one/diff";
        var diff = (await ReadGit(route)).GetProperty("data");
        Assert.AreEqual("delivery", diff.GetProperty("kind").GetString());
        Assert.AreEqual(first, diff.GetProperty("baseCommit").GetString());
        Assert.AreEqual(second, diff.GetProperty("headCommit").GetString());
        var patch = diff.GetProperty("patch").GetString()!;
        Assert.Contains("+delivered", patch);
        Assert.DoesNotContain("next", patch);
        Assert.DoesNotContain("editing", patch);
        var live = (await ReadGit("diff")).GetProperty("data");
        Assert.AreEqual("working-tree", live.GetProperty("kind").GetString());
        Assert.Contains("+editing", live.GetProperty("patch").GetString()!);
        var nextSnapshot = JsonSerializer.Serialize(new { commit = third, files = new[] { "same.txt" },
            diff = Git(Project, "diff", first, third), policy = new { workspaceId = "default", taskId = "t",
                worktree = Project, baseCommit = first } });
        await _db.Database.ExecuteSqlRawAsync("""
            INSERT INTO gate_runs(gate_run_id, workspace_id, action, target_kind, target_id, delivery_revision,
                contract_version, policy_version, initiator, source, snapshot_json, required_checks_json, created_at_utc, status)
            VALUES('two','default','complete','task','t',2,'c',1,'author','assignment',json_object(),'["a"]',datetime('now'),'passed')
            """);
        await _db.Database.ExecuteSqlAsync($"""
            INSERT INTO gate_task_snapshots(run_id,frozen,frozen_at) VALUES('two',{nextSnapshot},datetime('now'))
            """);
        var comparison = (await ReadGit("tasks/t/deliveries/two/diff?previousDeliveryId=one")).GetProperty("data");
        Assert.AreEqual("delivery-comparison", comparison.GetProperty("kind").GetString());
        Assert.AreEqual(second, comparison.GetProperty("baseCommit").GetString());
        Assert.AreEqual(third, comparison.GetProperty("headCommit").GetString());
        Assert.Contains("-delivered", comparison.GetProperty("patch").GetString()!);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync(GitRoot + route + "?previousDeliveryId=two")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.GetAsync(GitRoot + route + "?to=" + first)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync(GitRoot + "tasks/foreign-task/deliveries/one/diff")).StatusCode);
    }
}
