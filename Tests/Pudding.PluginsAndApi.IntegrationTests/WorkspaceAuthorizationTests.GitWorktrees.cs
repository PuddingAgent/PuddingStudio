using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingGit;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Agents;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.IntegrationTests;

public sealed partial class WorkspaceAuthorizationTests
{
    private static Dictionary<string, string> CaptureFileSnapshot(string directory)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(directory, file).Replace('\\', '/');
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            result[rel] = hash;
        }
        return result;
    }

    private static void AssertFilesIntact(string directory, Dictionary<string, string> expected)
    {
        Assert.IsTrue(Directory.Exists(directory), $"Worktree directory should still exist: {directory}");
        var actual = CaptureFileSnapshot(directory);
        Assert.HasCount(expected.Count, actual, "File count changed unexpectedly.");
        foreach (var (rel, hash) in expected)
        {
            Assert.IsTrue(actual.TryGetValue(rel, out var actualHash), $"Missing file: {rel}");
            Assert.AreEqual(hash, actualHash, $"File content altered: {rel}");
        }
    }

    private async Task<string> GetRootIdAsync()
    {
        var list = await ReadGit("worktrees?scope=all");
        return list.GetProperty("rootId").GetString()!;
    }

    private async Task<JsonElement> CreateControlledWorktreeAsync(string rootId, string name, string branch,
        bool createBranch = true, string? baseRef = null, string? purpose = "s4-test", string? taskId = null)
    {
        using var response = await _client.PostAsJsonAsync(GitRoot + "worktrees", new
        {
            rootId,
            name,
            branch,
            createBranch,
            baseRef,
            purpose,
            taskId
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<JsonElement> ReleaseWorktreeAsync(string rootId, string worktreeId, bool accepted = false)
    {
        using var response = await _client.PostAsJsonAsync(
            GitRoot + $"worktrees/{worktreeId}/release",
            new { rootId, accepted });
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<JsonElement> PreviewReclaimAsync(string rootId, string[]? worktreeIds = null,
        bool includeBuildOutputs = false, int idleDays = 0)
    {
        using var response = await _client.PostAsJsonAsync(GitRoot + "worktrees/reclaim/preview", new
        {
            rootId,
            worktreeIds,
            includeBuildOutputs,
            idleDays
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [TestMethod]
    public async Task GitWorktreesApiRequiresAuthAndManagePermission()
    {
        var type = typeof(WorkspaceGitWorktreesApiController);
        Assert.IsTrue(type.IsDefined(typeof(AuthorizeAttribute), true));
        Assert.IsFalse(type.IsDefined(typeof(AllowAnonymousAttribute), true));
        Assert.IsFalse(type.GetMethods().Any(m => m.IsDefined(typeof(AllowAnonymousAttribute), true)));

        Git(Project, "init", "-b", "master");
        Commit("init\n");

        // Unauthenticated requests are rejected with 401.
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(GitRoot + "worktrees?scope=all")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync(GitRoot + "worktrees", new { rootId = "x", name = "a", branch = "feat/a", createBranch = true })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync(GitRoot + "worktrees/reclaim/preview", new { rootId = "x" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await _client.DeleteAsync(GitRoot + "worktrees/wt1?rootId=x&confirmToken=tok")).StatusCode);

        await GrantAsync("ReadOnly", WorkspaceGitWorktreeService.ReadPermission);
        await GrantAsync("Write", WorkspaceGitWorktreeService.ReadPermission, WorkspaceGitWorktreeService.PhysicalPermission);
        await GrantAsync("Manage", WorkspaceGitWorktreeService.ReadPermission, WorkspaceGitWorktreeService.PhysicalPermission);

        // ReadOnly can read scope=all without physical paths, cannot manage.
        As("ReadOnly");
        var roList = await ReadGit("worktrees?scope=all");
        var rootId = roList.GetProperty("rootId").GetString()!;
        Assert.IsFalse(roList.TryGetProperty("projectPath", out _));
        Assert.IsFalse(roList.GetProperty("data").GetProperty("items")[0].TryGetProperty("worktreePath", out _));
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await _client.PostAsJsonAsync(GitRoot + "worktrees", new { rootId, name = "a", branch = "feat/a", createBranch = true })).StatusCode);

        // Write cannot manage.
        As("Write");
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await _client.PostAsJsonAsync(GitRoot + "worktrees/reclaim/preview", new { rootId })).StatusCode);

        // Workspace Manage without ws:git.manage permission gets 403 git_manage_denied.
        As("Manage");
        using (var denied = await _client.PostAsJsonAsync(GitRoot + "worktrees",
            new { rootId, name = "a", branch = "feat/a", createBranch = true }))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            var payload = await denied.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("git_manage_denied", payload.GetProperty("code").GetString());
        }

        // Grant ws:git.manage to Manage user -> now allowed.
        var manageRole = _db.AppRoles.Single(r => r.RoleId == "role-Manage");
        manageRole.PermissionsJson = JsonSerializer.Serialize(new[]
        {
            WorkspaceGitWorktreeService.ReadPermission,
            WorkspaceGitWorktreeService.PhysicalPermission,
            WorkspaceGitWorktreeService.ManagePermission
        });
        await _db.SaveChangesAsync();

        var created = await CreateControlledWorktreeAsync(rootId, "managed-ok", "feat/managed-ok");
        Assert.AreEqual("registered", created.GetProperty("data").GetProperty("kind").GetString());
        Assert.AreEqual("feat/managed-ok", created.GetProperty("data").GetProperty("branch").GetString());
    }

    [TestMethod]
    public async Task GitWorktreesScopeAllAggregatesFourSourcesAndFourStates()
    {
        Git(Project, "init", "-b", "master");
        Git(Project, "config", "core.autocrlf", "false");
        var head = Commit("base\n");
        var trees = _server.Services.GetRequiredService<TaskCrewWorktrees>();

        // 1. In-flight task-managed worktree (dirty + occupied -> in_use / dirty)
        _db.WorkspaceTasks.Add(new WorkspaceTaskEntity
        {
            WorkspaceId = "default", TaskId = "task-active", DisplayKey = "#101",
            Title = "Active Task " + Project, Status = WorkspaceTaskStatus.InProgress, ActiveAssignmentId = "asg1"
        });
        _db.TaskAssignmentAttempts.Add(new TaskAssignmentAttemptEntity
        {
            WorkspaceId = "default", TaskId = "task-active", AttemptId = "asg1",
            AgentId = "agent-1", Status = AssignmentAttemptStatus.InProgress
        });
        var activeLease = await trees.AcquireAsync("default",
            TaskCrewWorktrees.OwnerKey(false, "agent-1", "task-active", "asg1"),
            new()
            {
                WorkspaceRoot = Project, PipelineStorageRoot = _data, RunId = "run-0001", NodeId = "asg1",
                Policy = new() { Mode = WorkspaceIsolationMode.IsolatePerNode }
            },
            default, TaskCrewWorktrees.BuildTaskBranchName("task-active", "asg1"));
        File.WriteAllText(Path.Combine(activeLease.WorkingDirectoryPath, "dirty.txt"), "wip\n");

        // 2. Closed + merged task-managed worktree (clean + not occupied -> reclaimable)
        _db.WorkspaceTasks.Add(new WorkspaceTaskEntity
        {
            WorkspaceId = "default", TaskId = "task-done", DisplayKey = "#102",
            Title = "Closed Task", Status = WorkspaceTaskStatus.Closed, ActiveAssignmentId = null
        });
        _db.TaskAssignmentAttempts.Add(new TaskAssignmentAttemptEntity
        {
            WorkspaceId = "default", TaskId = "task-done", AttemptId = "asg2",
            AgentId = "agent-2", Status = AssignmentAttemptStatus.Completed, ReleasedAtUtc = DateTimeOffset.UtcNow
        });
        await trees.AcquireAsync("default",
            TaskCrewWorktrees.OwnerKey(false, "agent-2", "task-done", "asg2"),
            new()
            {
                WorkspaceRoot = Project, PipelineStorageRoot = _data, RunId = "run-0002", NodeId = "asg2",
                Policy = new() { Mode = WorkspaceIsolationMode.IsolatePerNode }
            },
            default, TaskCrewWorktrees.BuildTaskBranchName("task-done", "asg2"));
        await _db.SaveChangesAsync();

        // 3. Unregistered manual worktree -> protected / active
        var manualPath = Path.Combine(_data, "external-manual-wt");
        Git(Project, "worktree", "add", "-b", "feat/manual", manualPath);

        As("Admin");
        var rootId = await GetRootIdAsync();

        // 4. #449 registered worktree via POST /worktrees -> active, then release -> reclaimable
        var created = await CreateControlledWorktreeAsync(rootId, "reg-wt", "feat/reg", createBranch: true);
        var regId = created.GetProperty("worktreeId").GetString()!;
        Assert.AreEqual("in_use", created.GetProperty("data").GetProperty("statusCategory").GetString());
        await ReleaseWorktreeAsync(rootId, regId, accepted: false);

        // Query scope=all -> 5 worktrees spanning all 4 sources and all 4 states.
        var allPayload = await ReadGit("worktrees?scope=all");
        var items = allPayload.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.HasCount(5, items);

        var mainItem = items.Single(i => i.GetProperty("kind").GetString() == "main");
        Assert.IsTrue(mainItem.GetProperty("isMain").GetBoolean());
        Assert.AreEqual("permanent", mainItem.GetProperty("statusCategory").GetString());
        Assert.IsFalse(mainItem.GetProperty("reclaimable").GetBoolean());
        Assert.AreEqual("master", mainItem.GetProperty("branch").GetString());
        Assert.AreEqual(head, mainItem.GetProperty("head").GetString());

        var activeTaskItem = items.Single(i => i.GetProperty("taskId").GetString() == "task-active");
        Assert.AreEqual("task_managed", activeTaskItem.GetProperty("kind").GetString());
        Assert.AreEqual("in_use", activeTaskItem.GetProperty("statusCategory").GetString());
        Assert.AreEqual("dirty", activeTaskItem.GetProperty("lifecycleState").GetString());
        Assert.IsTrue(activeTaskItem.GetProperty("occupied").GetBoolean());
        Assert.IsTrue(activeTaskItem.GetProperty("dirty").GetBoolean());
        Assert.AreEqual(1, activeTaskItem.GetProperty("dirtyCount").GetInt32());
        Assert.AreEqual("#101", activeTaskItem.GetProperty("taskDisplayKey").GetString());

        var doneTaskItem = items.Single(i => i.GetProperty("taskId").GetString() == "task-done");
        Assert.AreEqual("task_managed", doneTaskItem.GetProperty("kind").GetString());
        Assert.AreEqual("reclaimable", doneTaskItem.GetProperty("statusCategory").GetString());
        Assert.AreEqual("reclaimable", doneTaskItem.GetProperty("lifecycleState").GetString());
        Assert.IsFalse(doneTaskItem.GetProperty("occupied").GetBoolean());
        Assert.IsTrue(doneTaskItem.GetProperty("reclaimable").GetBoolean());
        Assert.IsTrue(doneTaskItem.GetProperty("mergedIntoDefault").GetBoolean());

        var regItem = items.Single(i => i.GetProperty("worktreeId").GetString() == regId);
        Assert.AreEqual("registered", regItem.GetProperty("kind").GetString());
        Assert.AreEqual("reclaimable", regItem.GetProperty("statusCategory").GetString());
        Assert.AreEqual("reclaimable", regItem.GetProperty("lifecycleState").GetString());
        Assert.AreEqual("released", regItem.GetProperty("registrationState").GetString());
        Assert.IsTrue(regItem.GetProperty("reclaimable").GetBoolean());

        var unregItem = items.Single(i => i.GetProperty("kind").GetString() == "unregistered");
        Assert.AreEqual("protected", unregItem.GetProperty("statusCategory").GetString());
        Assert.AreEqual("active", unregItem.GetProperty("lifecycleState").GetString());
        Assert.IsFalse(unregItem.GetProperty("reclaimable").GetBoolean());
        Assert.IsTrue(unregItem.GetProperty("protectReasons").EnumerateArray().Any(r => r.GetString() == "unregistered_worktree"));

        // Query scope=managed -> only 2 task_managed items.
        var managedPayload = await ReadGit("worktrees?scope=managed");
        var managedItems = managedPayload.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.HasCount(2, managedItems);
        Assert.IsTrue(managedItems.All(i => i.GetProperty("kind").GetString() == "task_managed"));

        // Legacy GET /worktrees (no scope param) still works without route ambiguity.
        var legacyPayload = await ReadGit("worktrees");
        Assert.AreEqual(2, legacyPayload.GetProperty("data").GetProperty("items").GetArrayLength());
    }

    [TestMethod]
    public async Task GitWorktreesCreateControlledPathLifecycleConsistencyAndSafeReclaim()
    {
        Git(Project, "init", "-b", "master");
        var head = Commit("seed\n");
        As("Admin");
        var rootId = await GetRootIdAsync();

        // Reject unsafe worktree names and branch names (no client path control).
        foreach (var badName in new[] { "../escape", "sub/dir", "sub\\dir", "CON", "..", ".hidden", "trail." })
        {
            using var bad = await _client.PostAsJsonAsync(GitRoot + "worktrees", new
            {
                rootId, name = badName, branch = "feat/ok", createBranch = true
            });
            Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode, badName);
        }
        using (var badBranch = await _client.PostAsJsonAsync(GitRoot + "worktrees", new
        {
            rootId, name = "valid-name", branch = "-evil", createBranch = true
        }))
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, badBranch.StatusCode);
        }

        // Create controlled worktree.
        var created = await CreateControlledWorktreeAsync(rootId, "feature-alpha", "feat/alpha",
            createBranch: true, purpose: "verify-lifecycle");
        var wtId = created.GetProperty("worktreeId").GetString()!;
        var wtPath = created.GetProperty("worktreePath").GetString()!;
        var runtimeRoot = _server.Services.GetRequiredService<PuddingDataPaths>().RuntimeRoot;
        var controlledRoot = Path.Combine(runtimeRoot, "git-worktrees");
        Assert.IsTrue(wtPath.StartsWith(controlledRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            $"Path must be under controlled root: {wtPath}");

        // Verify pudding-lifecycle.json matches #449 schema and GitRepository.ReadLifecycleAsync.
        var linked = await GitRepository.OpenAsync(Project, wtPath);
        Assert.IsNotNull(linked);
        var activeRecord = await linked.ReadLifecycleAsync();
        Assert.IsNotNull(activeRecord);
        Assert.AreEqual(wtPath, activeRecord.Path);
        Assert.AreEqual("feat/alpha", activeRecord.Branch);
        Assert.AreEqual("manual", activeRecord.Task);
        Assert.AreEqual("Admin", activeRecord.Agent);
        Assert.AreEqual("verify-lifecycle", activeRecord.Purpose);
        Assert.AreEqual("active", activeRecord.State);

        // Release and verify finish fields (state, head, activity, finished, used).
        await ReleaseWorktreeAsync(rootId, wtId, accepted: false);
        var releasedRecord = await linked.ReadLifecycleAsync();
        Assert.IsNotNull(releasedRecord);
        Assert.AreEqual("released", releasedRecord.State);
        Assert.AreEqual(head, releasedRecord.Head);
        Assert.AreEqual(linked.LastActivityNanoseconds(), releasedRecord.Activity);
        Assert.IsFalse(string.IsNullOrWhiteSpace(releasedRecord.Finished));

        // Inspect raw JSON keys to confirm exact Tools/Dev/worktree.py schema compatibility.
        var gitFile = File.ReadAllText(Path.Combine(wtPath, ".git")).Trim();
        var adminDir = gitFile["gitdir: ".Length..];
        var rawJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(adminDir, "pudding-lifecycle.json"))).RootElement;
        foreach (var key in new[] { "path", "branch", "task", "agent", "purpose", "state", "created", "used", "head", "activity" })
            Assert.IsTrue(rawJson.TryGetProperty(key, out _), $"Missing lifecycle key: {key}");

        // Preview returns confirmToken and positive estimatedBytes.
        var preview = await PreviewReclaimAsync(rootId, [wtId]);
        Assert.AreEqual(1, preview.GetProperty("data").GetProperty("reclaimableCount").GetInt32());
        var previewItem = preview.GetProperty("data").GetProperty("items")[0];
        var token = previewItem.GetProperty("confirmToken").GetString()!;
        Assert.IsFalse(string.IsNullOrWhiteSpace(token));
        Assert.IsGreaterThan(0L, previewItem.GetProperty("estimatedBytes").GetInt64());

        // DELETE succeeds, removes directory, preserves local branch.
        using (var del = await _client.DeleteAsync(GitRoot + $"worktrees/{wtId}?rootId={rootId}&confirmToken={token}"))
        {
            var delBody = await del.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, del.StatusCode, delBody);
            var delJson = JsonDocument.Parse(delBody).RootElement.GetProperty("data");
            Assert.IsTrue(delJson.GetProperty("removed").GetBoolean());
            Assert.IsTrue(delJson.GetProperty("branchPreserved").GetBoolean());
        }
        Assert.IsFalse(Directory.Exists(wtPath));
        // Local branch is preserved (never deleted).
        Assert.AreEqual(head, Git(Project, "rev-parse", "--verify", "refs/heads/feat/alpha"));

        // Reusing the same confirmToken is rejected.
        using (var replay = await _client.DeleteAsync(GitRoot + $"worktrees/{wtId}?rootId={rootId}&confirmToken={token}"))
        {
            Assert.AreEqual(HttpStatusCode.NotFound, replay.StatusCode);
        }
    }

    [TestMethod]
    public async Task GitWorktreesEightRedLinesBlockUnsafeDeletionAndKeepAllFilesIntact()
    {
        Git(Project, "init", "-b", "master");
        Git(Project, "config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(Project, ".gitignore"), ".env\nbin/\n");
        Git(Project, "add", ".gitignore");
        Commit("base with gitignore\n");
        As("Admin");
        var rootId = await GetRootIdAsync();

        // --- Red line #1: Main worktree ---
        var all = await ReadGit("worktrees?scope=all");
        var mainId = all.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("isMain").GetBoolean()).GetProperty("worktreeId").GetString()!;
        var mainSnap = CaptureFileSnapshot(Project);
        var mainPreview = await PreviewReclaimAsync(rootId, [mainId]);
        Assert.IsFalse(mainPreview.GetProperty("data").GetProperty("items")[0].GetProperty("reclaimable").GetBoolean());
        using (var delMain = await _client.DeleteAsync(GitRoot + $"worktrees/{mainId}?rootId={rootId}&confirmToken=any"))
        {
            Assert.AreEqual(HttpStatusCode.Conflict, delMain.StatusCode);
            var err = await delMain.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("main_worktree", err.GetProperty("code").GetString());
        }
        AssertFilesIntact(Project, mainSnap);

        // --- Red line #2: Host / Pudding root worktree ---
        var hostWt = await CreateControlledWorktreeAsync(rootId, "rl2-host", "feat/rl2-host");
        var hostId = hostWt.GetProperty("worktreeId").GetString()!;
        var hostPath = hostWt.GetProperty("worktreePath").GetString()!;
        await ReleaseWorktreeAsync(rootId, hostId);
        var hostSnap = CaptureFileSnapshot(hostPath);
        using (WorkspaceGitWorktreeService.RegisterProtectedHostDirectory(hostPath))
        {
            var hostPrev = await PreviewReclaimAsync(rootId, [hostId]);
            Assert.IsFalse(hostPrev.GetProperty("data").GetProperty("items")[0].GetProperty("reclaimable").GetBoolean());
            Assert.IsTrue(hostPrev.GetProperty("data").GetProperty("items")[0].GetProperty("protectReasons")
                .EnumerateArray().Any(r => r.GetString() == "host_worktree"));
            using var delHost = await _client.DeleteAsync(GitRoot + $"worktrees/{hostId}?rootId={rootId}&confirmToken=any");
            Assert.AreEqual(HttpStatusCode.Conflict, delHost.StatusCode);
            var err = await delHost.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("host_worktree", err.GetProperty("code").GetString());
        }
        AssertFilesIntact(hostPath, hostSnap);

        // --- Red line #3: Dirty worktree (including untracked files) ---
        var dirtyWt = await CreateControlledWorktreeAsync(rootId, "rl3-dirty", "feat/rl3-dirty");
        var dirtyId = dirtyWt.GetProperty("worktreeId").GetString()!;
        var dirtyPath = dirtyWt.GetProperty("worktreePath").GetString()!;
        await ReleaseWorktreeAsync(rootId, dirtyId);
        var dirtyToken = (await PreviewReclaimAsync(rootId, [dirtyId]))
            .GetProperty("data").GetProperty("items")[0].GetProperty("confirmToken").GetString()!;
        // Now make it dirty with both an untracked file and a modified tracked file.
        File.WriteAllText(Path.Combine(dirtyPath, "untracked-precious.txt"), "do-not-delete\n");
        File.WriteAllText(Path.Combine(dirtyPath, "same.txt"), "modified-content\n");
        var dirtySnap = CaptureFileSnapshot(dirtyPath);
        using (var delDirty = await _client.DeleteAsync(GitRoot + $"worktrees/{dirtyId}?rootId={rootId}&confirmToken={dirtyToken}"))
        {
            Assert.AreEqual(HttpStatusCode.Conflict, delDirty.StatusCode);
            var err = await delDirty.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("worktree_dirty", err.GetProperty("code").GetString());
        }
        AssertFilesIntact(dirtyPath, dirtySnap);

        // --- Red line #4: In-flight task worktree (occupied) ---
        var trees = _server.Services.GetRequiredService<TaskCrewWorktrees>();
        var taskEntity = new WorkspaceTaskEntity
        {
            WorkspaceId = "default", TaskId = "rl4-task", DisplayKey = "#404",
            Title = "RL4 Task", Status = WorkspaceTaskStatus.Closed, ActiveAssignmentId = null
        };
        var attemptEntity = new TaskAssignmentAttemptEntity
        {
            WorkspaceId = "default", TaskId = "rl4-task", AttemptId = "rl4a",
            AgentId = "agent-rl4", Status = AssignmentAttemptStatus.Completed, ReleasedAtUtc = DateTimeOffset.UtcNow
        };
        _db.WorkspaceTasks.Add(taskEntity);
        _db.TaskAssignmentAttempts.Add(attemptEntity);
        await _db.SaveChangesAsync();
        var taskLease = await trees.AcquireAsync("default",
            TaskCrewWorktrees.OwnerKey(false, "agent-rl4", "rl4-task", "rl4a"),
            new()
            {
                WorkspaceRoot = Project, PipelineStorageRoot = _data, RunId = "run-0004", NodeId = "rl4a",
                Policy = new() { Mode = WorkspaceIsolationMode.IsolatePerNode }
            },
            default, TaskCrewWorktrees.BuildTaskBranchName("rl4-task", "rl4a"));
        var taskWtId = (await ReadGit("worktrees?scope=managed")).GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("taskId").GetString() == "rl4-task").GetProperty("worktreeId").GetString()!;
        var taskToken = (await PreviewReclaimAsync(rootId, [taskWtId]))
            .GetProperty("data").GetProperty("items")[0].GetProperty("confirmToken").GetString()!;
        // Transition task back to InProgress + occupied before DELETE.
        taskEntity.Status = WorkspaceTaskStatus.InProgress;
        taskEntity.ActiveAssignmentId = "rl4a";
        attemptEntity.ReleasedAtUtc = null;
        attemptEntity.Status = AssignmentAttemptStatus.InProgress;
        await _db.SaveChangesAsync();
        var taskSnap = CaptureFileSnapshot(taskLease.WorkingDirectoryPath);
        using (var delTask = await _client.DeleteAsync(GitRoot + $"worktrees/{taskWtId}?rootId={rootId}&confirmToken={taskToken}"))
        {
            Assert.AreEqual(HttpStatusCode.Conflict, delTask.StatusCode);
            var err = await delTask.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("worktree_occupied", err.GetProperty("code").GetString());
        }
        AssertFilesIntact(taskLease.WorkingDirectoryPath, taskSnap);

        // --- Red line #5: Nested repository ---
        var nestedWt = await CreateControlledWorktreeAsync(rootId, "rl5-nested", "feat/rl5-nested");
        var nestedId = nestedWt.GetProperty("worktreeId").GetString()!;
        var nestedPath = nestedWt.GetProperty("worktreePath").GetString()!;
        await ReleaseWorktreeAsync(rootId, nestedId);
        var nestedToken = (await PreviewReclaimAsync(rootId, [nestedId]))
            .GetProperty("data").GetProperty("items")[0].GetProperty("confirmToken").GetString()!;
        // Place a nested git repo inside an ignored directory so status wouldn't catch it without directory scan.
        var nestedRepoDir = Path.Combine(nestedPath, "bin", "subrepo");
        Directory.CreateDirectory(nestedRepoDir);
        Git(nestedRepoDir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(nestedRepoDir, "important.txt"), "nested-data\n");
        var nestedSnap = CaptureFileSnapshot(nestedPath);
        using (var delNested = await _client.DeleteAsync(GitRoot + $"worktrees/{nestedId}?rootId={rootId}&confirmToken={nestedToken}"))
        {
            Assert.AreEqual(HttpStatusCode.Conflict, delNested.StatusCode);
            var err = await delNested.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("nested_repository", err.GetProperty("code").GetString());
        }
        AssertFilesIntact(nestedPath, nestedSnap);

        // --- Red line #6: Ignored file protection ---
        var ignoredWt = await CreateControlledWorktreeAsync(rootId, "rl6-ignored", "feat/rl6-ignored");
        var ignoredId = ignoredWt.GetProperty("worktreeId").GetString()!;
        var ignoredPath = ignoredWt.GetProperty("worktreePath").GetString()!;
        await ReleaseWorktreeAsync(rootId, ignoredId);
        var ignoredToken = (await PreviewReclaimAsync(rootId, [ignoredId]))
            .GetProperty("data").GetProperty("items")[0].GetProperty("confirmToken").GetString()!;
        File.WriteAllText(Path.Combine(ignoredPath, ".env"), "SECRET_KEY=keep-me\n");
        var ignoredSnap = CaptureFileSnapshot(ignoredPath);
        using (var delIgnored = await _client.DeleteAsync(GitRoot + $"worktrees/{ignoredId}?rootId={rootId}&confirmToken={ignoredToken}"))
        {
            Assert.AreEqual(HttpStatusCode.Conflict, delIgnored.StatusCode);
            var err = await delIgnored.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("ignored_files", err.GetProperty("code").GetString());
        }
        AssertFilesIntact(ignoredPath, ignoredSnap);

        // Even with includeBuildOutputs=true, .env is still blocked; only bin/ cache alone is allowed.
        var cachePrevWithEnv = await PreviewReclaimAsync(rootId, [ignoredId], includeBuildOutputs: true);
        Assert.IsFalse(cachePrevWithEnv.GetProperty("data").GetProperty("items")[0].GetProperty("reclaimable").GetBoolean());
        File.Delete(Path.Combine(ignoredPath, ".env"));
        Directory.CreateDirectory(Path.Combine(ignoredPath, "bin"));
        File.WriteAllText(Path.Combine(ignoredPath, "bin", "out.dll"), "cache");
        var cachePrevBlocked = await PreviewReclaimAsync(rootId, [ignoredId], includeBuildOutputs: false);
        Assert.IsFalse(cachePrevBlocked.GetProperty("data").GetProperty("items")[0].GetProperty("reclaimable").GetBoolean());
        var cachePrevAllowed = await PreviewReclaimAsync(rootId, [ignoredId], includeBuildOutputs: true);
        Assert.IsTrue(cachePrevAllowed.GetProperty("data").GetProperty("items")[0].GetProperty("reclaimable").GetBoolean());

        // --- Red line #7: No --force (confirmToken required, locked worktree rejected, no force delete) ---
        var lockWt = await CreateControlledWorktreeAsync(rootId, "rl7-locked", "feat/rl7-locked");
        var lockId = lockWt.GetProperty("worktreeId").GetString()!;
        var lockPath = lockWt.GetProperty("worktreePath").GetString()!;
        await ReleaseWorktreeAsync(rootId, lockId);
        var lockToken = (await PreviewReclaimAsync(rootId, [lockId]))
            .GetProperty("data").GetProperty("items")[0].GetProperty("confirmToken").GetString()!;
        var lockSnap = CaptureFileSnapshot(lockPath);
        // Missing confirmToken -> 400 confirm_token_required
        using (var noTok = await _client.DeleteAsync(GitRoot + $"worktrees/{lockId}?rootId={rootId}"))
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, noTok.StatusCode);
            Assert.AreEqual("confirm_token_required", (await noTok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
        AssertFilesIntact(lockPath, lockSnap);
        // Lock the worktree via git -> must reject without --force
        Git(Project, "worktree", "lock", lockPath);
        using (var delLocked = await _client.DeleteAsync(GitRoot + $"worktrees/{lockId}?rootId={rootId}&confirmToken={lockToken}"))
        {
            Assert.AreEqual(HttpStatusCode.Conflict, delLocked.StatusCode);
            Assert.AreEqual("locked", (await delLocked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
        AssertFilesIntact(lockPath, lockSnap);

        // --- Red line #8: Removal failure preserves original state 100% ---
        var failWt = await CreateControlledWorktreeAsync(rootId, "rl8-fail", "feat/rl8-fail");
        var failId = failWt.GetProperty("worktreeId").GetString()!;
        var failPath = failWt.GetProperty("worktreePath").GetString()!;
        await ReleaseWorktreeAsync(rootId, failId);
        var failToken = (await PreviewReclaimAsync(rootId, [failId]))
            .GetProperty("data").GetProperty("items")[0].GetProperty("confirmToken").GetString()!;
        var failSnap = CaptureFileSnapshot(failPath);
        var failGitFile = File.ReadAllText(Path.Combine(failPath, ".git")).Trim();
        var failLifecycleFile = Path.Combine(failGitFile["gitdir: ".Length..], "pudding-lifecycle.json");

        // Hold read-only handles (FileShare.Read, without FileShare.Delete) on all files so
        // `git status` still sees a clean tree, while `git worktree remove` cannot unlink any file.
        var heldHandles = Directory.EnumerateFiles(failPath, "*", SearchOption.AllDirectories)
            .Select(p => new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read))
            .ToList();
        try
        {
            using var delFail = await _client.DeleteAsync(GitRoot + $"worktrees/{failId}?rootId={rootId}&confirmToken={failToken}");
            Assert.AreEqual(HttpStatusCode.Conflict, delFail.StatusCode);
            var err = await delFail.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("worktree_remove_failed", err.GetProperty("code").GetString());
        }
        finally
        {
            foreach (var h in heldHandles) h.Dispose();
        }
        AssertFilesIntact(failPath, failSnap);
        Assert.IsTrue(File.Exists(failLifecycleFile), "Lifecycle metadata must remain intact after failed removal.");
        Assert.IsFalse(File.Exists(Path.Combine(Project, ".git", "pudding-lifecycle.lock")),
            "Lifecycle lock must be released after failed removal.");
        Assert.IsFalse(string.IsNullOrWhiteSpace(Git(Project, "rev-parse", "--verify", "refs/heads/feat/rl8-fail")));

        // Red line #8b: TOCTOU HEAD movement after preview aborts removal and preserves all files and commits.
        File.WriteAllText(Path.Combine(failPath, "new-commit.txt"), "fresh-work\n");
        Git(failPath, "add", "new-commit.txt");
        Git(failPath, "commit", "-m", "work after preview");
        var movedSnap = CaptureFileSnapshot(failPath);
        using (var delMoved = await _client.DeleteAsync(GitRoot + $"worktrees/{failId}?rootId={rootId}&confirmToken={failToken}"))
        {
            Assert.AreEqual(HttpStatusCode.Conflict, delMoved.StatusCode);
            var err = await delMoved.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("worktree_changed_since_preview", err.GetProperty("code").GetString());
        }
        AssertFilesIntact(failPath, movedSnap);
    }

    [TestMethod]
    public async Task GitWorktreesConcurrencyLockAndIndexLockProtection()
    {
        Git(Project, "init", "-b", "master");
        Commit("seed\n");
        As("Admin");
        var rootId = await GetRootIdAsync();

        var wtA = await CreateControlledWorktreeAsync(rootId, "conc-a", "feat/conc-a");
        var wtB = await CreateControlledWorktreeAsync(rootId, "conc-b", "feat/conc-b");
        var idA = wtA.GetProperty("worktreeId").GetString()!;
        var idB = wtB.GetProperty("worktreeId").GetString()!;
        var pathA = wtA.GetProperty("worktreePath").GetString()!;
        var pathB = wtB.GetProperty("worktreePath").GetString()!;

        await ReleaseWorktreeAsync(rootId, idA);
        await ReleaseWorktreeAsync(rootId, idB);

        var preview = await PreviewReclaimAsync(rootId, [idA, idB]);
        var previewItems = preview.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        var tokenA = previewItems.Single(i => i.GetProperty("worktreeId").GetString() == idA).GetProperty("confirmToken").GetString()!;
        var tokenB = previewItems.Single(i => i.GetProperty("worktreeId").GetString() == idB).GetProperty("confirmToken").GetString()!;

        // 1. External .git/pudding-lifecycle.lock blocks both create and delete without removing the lock.
        var lockFile = Path.Combine(Project, ".git", "pudding-lifecycle.lock");
        var snapA = CaptureFileSnapshot(pathA);
        File.WriteAllText(lockFile, "held-by-worktree-py");
        try
        {
            using var createBlocked = await _client.PostAsJsonAsync(GitRoot + "worktrees", new
            {
                rootId, name = "blocked-by-lock", branch = "feat/blocked", createBranch = true
            });
            Assert.AreEqual(HttpStatusCode.Conflict, createBlocked.StatusCode);
            Assert.AreEqual("repo_busy_locked", (await createBlocked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

            using var delBlocked = await _client.DeleteAsync(GitRoot + $"worktrees/{idA}?rootId={rootId}&confirmToken={tokenA}");
            Assert.AreEqual(HttpStatusCode.Conflict, delBlocked.StatusCode);
            Assert.AreEqual("repo_busy_locked", (await delBlocked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

            Assert.IsTrue(File.Exists(lockFile), "Must never forcibly delete an external pudding-lifecycle.lock.");
            AssertFilesIntact(pathA, snapA);
        }
        finally
        {
            File.Delete(lockFile);
        }

        // 2. Git's own index.lock blocks removal and is NEVER forcibly deleted.
        var gitFileA = File.ReadAllText(Path.Combine(pathA, ".git")).Trim();
        var indexLockA = Path.Combine(gitFileA["gitdir: ".Length..], "index.lock");
        File.WriteAllText(indexLockA, "git-index-busy");
        try
        {
            using var delIndexLocked = await _client.DeleteAsync(GitRoot + $"worktrees/{idA}?rootId={rootId}&confirmToken={tokenA}");
            Assert.AreEqual(HttpStatusCode.Conflict, delIndexLocked.StatusCode);
            Assert.AreEqual("git_operation", (await delIndexLocked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
            Assert.IsTrue(File.Exists(indexLockA), "Must never forcibly delete Git's index.lock.");
            AssertFilesIntact(pathA, snapA);
        }
        finally
        {
            File.Delete(indexLockA);
        }

        // 3. Concurrent reclaim requests serialize cleanly: duplicate DELETE A succeeds exactly once, DELETE B succeeds.
        var t1 = _client.DeleteAsync(GitRoot + $"worktrees/{idA}?rootId={rootId}&confirmToken={tokenA}");
        var t2 = _client.DeleteAsync(GitRoot + $"worktrees/{idA}?rootId={rootId}&confirmToken={tokenA}");
        var t3 = _client.DeleteAsync(GitRoot + $"worktrees/{idB}?rootId={rootId}&confirmToken={tokenB}");
        var responses = await Task.WhenAll(t1, t2, t3);
        try
        {
            var aStatuses = new[] { responses[0].StatusCode, responses[1].StatusCode };
            Assert.AreEqual(1, aStatuses.Count(s => s == HttpStatusCode.OK), "Exactly one concurrent DELETE for A should succeed.");
            Assert.AreEqual(1, aStatuses.Count(s => s is HttpStatusCode.NotFound or HttpStatusCode.Conflict),
                "Second concurrent DELETE for A should be cleanly rejected.");
            Assert.AreEqual(HttpStatusCode.OK, responses[2].StatusCode, await responses[2].Content.ReadAsStringAsync());

            Assert.IsFalse(Directory.Exists(pathA));
            Assert.IsFalse(Directory.Exists(pathB));
            Assert.IsFalse(File.Exists(lockFile), "No stale pudding-lifecycle.lock should remain.");
            // Branches are preserved.
            Assert.IsFalse(string.IsNullOrWhiteSpace(Git(Project, "rev-parse", "--verify", "refs/heads/feat/conc-a")));
            Assert.IsFalse(string.IsNullOrWhiteSpace(Git(Project, "rev-parse", "--verify", "refs/heads/feat/conc-b")));
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }
    }

    [TestMethod]
    public async Task GitWorktreesCompletedTaskReclaimCleansReceiptAndPreservesBranch()
    {
        Git(Project, "init", "-b", "master");
        Git(Project, "config", "core.autocrlf", "false");
        var head = Commit("seed\n");
        var trees = _server.Services.GetRequiredService<TaskCrewWorktrees>();

        _db.WorkspaceTasks.Add(new WorkspaceTaskEntity
        {
            WorkspaceId = "default", TaskId = "done-task", DisplayKey = "#505",
            Title = "Finished Task", Status = WorkspaceTaskStatus.Closed, ActiveAssignmentId = null
        });
        _db.TaskAssignmentAttempts.Add(new TaskAssignmentAttemptEntity
        {
            WorkspaceId = "default", TaskId = "done-task", AttemptId = "asg505",
            AgentId = "agent-505", Status = AssignmentAttemptStatus.Completed, ReleasedAtUtc = DateTimeOffset.UtcNow
        });
        await _db.SaveChangesAsync();

        var ownerKey = TaskCrewWorktrees.OwnerKey(false, "agent-505", "done-task", "asg505");
        var branch = TaskCrewWorktrees.BuildTaskBranchName("done-task", "asg505");
        var lease = await trees.AcquireAsync("default", ownerKey,
            new()
            {
                WorkspaceRoot = Project, PipelineStorageRoot = _data, RunId = "run-0505", NodeId = "asg505",
                Policy = new() { Mode = WorkspaceIsolationMode.IsolatePerNode }
            },
            default, branch);

        As("Admin");
        var rootId = await GetRootIdAsync();
        var wtId = (await ReadGit("worktrees?scope=managed")).GetProperty("data").GetProperty("items")[0]
            .GetProperty("worktreeId").GetString()!;
        var token = (await PreviewReclaimAsync(rootId, [wtId]))
            .GetProperty("data").GetProperty("items")[0].GetProperty("confirmToken").GetString()!;

        using var del = await _client.DeleteAsync(GitRoot + $"worktrees/{wtId}?rootId={rootId}&confirmToken={token}");
        Assert.AreEqual(HttpStatusCode.OK, del.StatusCode, await del.Content.ReadAsStringAsync());

        Assert.IsFalse(Directory.Exists(lease.WorkingDirectoryPath));
        var crewWorkRoot = Path.Combine(_server.Services.GetRequiredService<PuddingDataPaths>().RuntimeRoot, "crew-work");
        var remainingReceipts = Directory.Exists(crewWorkRoot)
            ? Directory.EnumerateFiles(crewWorkRoot, lease.LeaseId + ".json", SearchOption.AllDirectories).ToArray()
            : [];
        Assert.IsEmpty(remainingReceipts, "TaskCrewWorktrees receipt should be cleaned after safe removal.");
        var remainingManaged = (await ReadGit("worktrees?scope=managed")).GetProperty("data").GetProperty("items");
        Assert.AreEqual(0, remainingManaged.GetArrayLength());
        Assert.AreEqual(head, Git(Project, "rev-parse", "--verify", "refs/heads/" + branch),
            "Task branch must be preserved after worktree removal.");
    }
}
