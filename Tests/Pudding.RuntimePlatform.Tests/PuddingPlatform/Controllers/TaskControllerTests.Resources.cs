using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers;

public sealed partial class TaskControllerTests
{
    private sealed class ResourceDirectory : IWorkspaceAgentCatalog, IChatAgentLookup, IOptionsSnapshot<TaskGateOptions>
    {
        public TaskGateOptions Value { get; } = new();
        public TaskGateOptions Get(string? name) => Value;
        public string Lifecycle = "Resident";
        public DateTimeOffset? Reclaimed;
        public Task<IReadOnlyList<WorkspaceAgentDto>> ListAgentsAsync(string workspaceId, CancellationToken ct)
            => throw new InvalidOperationException();

        public Task<ChatAgentEntry?> FindChatAgentAsync(string workspaceId, string agentId, CancellationToken ct)
        {
            Assert.AreEqual(WorkspaceId, workspaceId);
            Assert.AreEqual("actual", agentId);
            return Task.FromResult<ChatAgentEntry?>(new(new(agentId, Lifecycle, Lifecycle == "Resident" ? null : "live",
                Reclaimed, true, false), null, null));
        }
    }

    private static T ResourceResult<T>(ActionResult<T> result) =>
        Assert.IsInstanceOfType<T>(Assert.IsInstanceOfType<OkObjectResult>(result.Result).Value);

    [TestMethod]
    public async Task Resources_DenyNonMembersBeforeReadingAnyBindings()
    {
        await using var db = await InboxDatabase();
        var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == WorkspaceId);
        workspace.CompanyAccessPolicy = WorkspaceAccessPolicy.None;
        await db.SaveChangesAsync();
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var api = CreateController(userId: "other");
        api.HttpContext.RequestServices = services;
        api.HttpContext.Request.Method = HttpMethods.Get;
        var action = new ActionContext(api.HttpContext, new RouteData(), new ActionDescriptor());
        var filter = typeof(TaskController).GetCustomAttribute<WorkspaceEvidenceAccessAttribute>();
        Assert.IsNotNull(filter);
        async Task<IActionResult?> Invoke()
        {
            var context = new ActionExecutingContext(action, [], new Dictionary<string, object?> { ["workspaceId"] = WorkspaceId }, api);
            await filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(action, [], api)));
            return context.Result;
        }
        Assert.IsInstanceOfType<NotFoundResult>(await Invoke());
        workspace.CompanyAccessPolicy = WorkspaceAccessPolicy.ReadOnly;
        await db.SaveChangesAsync();
        Assert.IsNull(await Invoke());
    }

    [TestMethod]
    public async Task Resources_PlanPersistsAcrossPatchAndTransitionAndCanBeCleared()
    {
        var api = CreateController();
        var result = await api.Create(WorkspaceId, new CreateTaskDto
        {
            Title = "Build", RepositoryId = "repo", Worktree = @"D:\wt", Branch = "feature",
            WriteScopes = [@"src\.\lib\..\ui\", "SRC/ui", "App.slnx"]
        }, default);
        var task = Assert.IsInstanceOfType<TaskDto>(Assert.IsInstanceOfType<CreatedAtActionResult>(result.Result).Value);
        CollectionAssert.AreEqual(new[] { "src/ui", "App.slnx" }, task.WriteScopes);
        var patch = ResourceResult(await api.Patch(WorkspaceId, task.TaskId,
            new() { ExpectedVersion = task.Version, Branch = "other" }, default));
        Assert.AreEqual("repo", patch.RepositoryId);
        Assert.AreEqual(@"D:\wt", patch.Worktree);
        CollectionAssert.AreEqual(task.WriteScopes, patch.WriteScopes);
        var ready = ResourceResult(await api.Patch(WorkspaceId, task.TaskId,
            new() { ExpectedVersion = patch.Version, Status = "Ready", WriteScopes = [] }, default));
        Assert.AreEqual("Ready", ready.Status);
        Assert.AreEqual("other", ready.Branch);
        Assert.IsEmpty(ready.WriteScopes!);
        AssertError(await api.Patch(WorkspaceId, task.TaskId,
            new() { ExpectedVersion = ready.Version, WriteScopes = ["src/../../escape"] }, default), 422);
        Assert.AreEqual(ready.Version, (await _store.GetTaskAsync(WorkspaceId, task.TaskId))!.Version);
    }

    [TestMethod]
    public async Task Resources_ConflictsRespectBoundariesRepositoryAndWorkspace()
    {
        await using var db = await InboxDatabase();
        var directory = new ResourceDirectory();
        void Add(string id, string[] paths, string repo = "project", string? tree = null, string? branch = null,
            WorkspaceTaskStatus status = WorkspaceTaskStatus.Ready, string workspace = WorkspaceId)
        {
            var card = Card(id, status);
            card.WorkspaceId = workspace;
            card.WritePlanJson = TaskWritePlans.Serialize(TaskWritePlans.Merge(null, new(repo, paths, tree, branch)));
            db.WorkspaceTasks.Add(card);
        }

        Add("mine", ["src/ui/**", "App.slnx", "proj/Shared.csproj"], tree: @"D:\Wt\mine", branch: "feat/ui");
        Add("nested", [@"SRC\ui\child\File.ts"], status: WorkspaceTaskStatus.Assigned);
        Add("parent", ["src/"], status: WorkspaceTaskStatus.Backlog);
        Add("files", ["app.slnx", "./proj/Shared.csproj"]);
        Add("same-tree", [], "another", "d:/wt/./scratch/../mine/");
        Add("branch", [], branch: "refs/heads/feat/ui");
        Add("other", ["src/ui", "App.slnx"], "separate", branch: "feat/ui");
        Add("near", ["src/ui2", "Else/App.slnx", "else/Shared.csproj"], tree: @"D:\wt\mine2", branch: "feat/UI");
        Add("gone", ["src"], status: WorkspaceTaskStatus.Closed);
        Add("foreign", ["src/ui"], workspace: "private");
        await db.SaveChangesAsync();

        var api = CreateController();
        var hits = ResourceResult(await api.Conflicts(WorkspaceId, "mine", directory)).ToDictionary(h => h.TaskId);
        CollectionAssert.AreEquivalent(new[] { "nested", "parent", "files", "same-tree", "branch" }, hits.Keys.ToArray());
        Assert.AreEqual("SRC/ui/child/File.ts", hits["nested"].Paths.Single());
        Assert.AreEqual("src/ui", hits["parent"].Paths.Single());
        Assert.HasCount(2, hits["files"].Paths);
        Assert.AreEqual(@"D:\Wt\mine", hits["same-tree"].Worktree);
        Assert.AreEqual("feat/ui", hits["branch"].Branch);
        Assert.IsInstanceOfType<NotFoundResult>((await api.Conflicts(WorkspaceId, "foreign", directory)).Result);
    }

    [TestMethod]
    public async Task Resources_Wf1PathsAreFallbackOnlyAndStayInWorkspace()
    {
        await using var db = await InboxDatabase();
        db.WorkspaceTasks.AddRange(Card("a"), Card("b"), Card("c"));
        await db.SaveChangesAsync();
        var directory = new ResourceDirectory();
        directory.Value.Cards = [new() { WorkspaceId = WorkspaceId, TaskId = "a", Worktree = @"D:\a",
            Checks = [new() { Paths = ["src/"] }] },
            new() { WorkspaceId = WorkspaceId, TaskId = "b", Worktree = @"D:\b",
                Checks = [new() { Paths = ["src/lib.csproj"] }] },
            new() { WorkspaceId = "private", TaskId = "c", Worktree = @"D:\a" }];
        var api = CreateController();
        var hit = ResourceResult(await api.Conflicts(WorkspaceId, "a", directory)).Single();
        Assert.AreEqual("b", hit.TaskId);
        Assert.AreEqual("src/lib.csproj", hit.Paths.Single());
        ResourceResult(await api.Patch(WorkspaceId, "a", new() { ExpectedVersion = 1, WriteScopes = ["docs"] }, default));
        Assert.IsEmpty(ResourceResult(await api.Conflicts(WorkspaceId, "a", directory)));
    }

    [TestMethod]
    public async Task Resources_LiveBindingOnly_ExpiresReleasesAndHidesReclaimedAgents()
    {
        await using var db = await InboxDatabase();
        var now = DateTimeOffset.UtcNow;
        var pending = Card("pending");
        pending.WritePlanJson = TaskWritePlans.Serialize(new(null, [], "d:/wt/live/", "dev"));
        var live = Card("live");
        live.Title = "在忙卡";
        db.WorkspaceTasks.AddRange(live, pending);
        await db.SaveChangesAsync();
        await SeedActiveAssignmentAsync("live", "actual");
        db.TaskExecutionBindings.Add(new TaskExecutionBindingEntity {
            TaskId = "live", AssignmentId = "attempt-seed", DeliveryId = "d1", Worktree = @"D:\wt\live",
            Branch = "dev", ExecutionId = "run", SessionId = "session", StartedAtUtc = now
        });
        db.ChatExecutionCommands.Add(new() { WorkspaceId = WorkspaceId, CommandId = "cmd", SessionId = "session",
            TurnId = "turn", AgentInstanceId = "actual", Status = "running", AttemptCount = 1 });
        db.ExecutionRuns.Add(new() { CommandId = "cmd", RunId = "run", ConversationId = "session", Attempt = 1,
            Status = "running", StartedAt = now.ToUnixTimeMilliseconds(), LeaseUntil = now.AddMinutes(1).ToUnixTimeMilliseconds() });
        await db.SaveChangesAsync();

        var directory = new ResourceDirectory();
        var api = new TaskController(_store, _service, _dbFactory, agents: directory);
        async Task<AgentTaskActivity[]> Active() => ResourceResult(await api.AgentActivity(WorkspaceId));
        async Task<TaskResourceConflict[]> Hits() => ResourceResult(await api.Conflicts(WorkspaceId, "pending", directory));
        var activity = (await Active()).Single();
        Assert.AreEqual(new AgentTaskActivity("actual", "live", "在忙卡", @"D:\wt\live", "dev", now), activity);
        Assert.AreEqual("dev", (await Hits()).Single().Branch);
        Assert.IsEmpty(ResourceResult(await api.AgentActivity("private")));
        directory.Lifecycle = "TaskBound";
        directory.Reclaimed = now;
        Assert.IsEmpty(await Active());
        Assert.IsEmpty(await Hits());
        var hidden = ResourceResult(await api.Get(WorkspaceId, "live", default)).ExecutionView!;
        Assert.IsNull(hidden.LastExecution!.Worktree);
        Assert.IsNull(hidden.ActiveExecutions.Single().Branch);
        directory.Reclaimed = null;
        Assert.IsEmpty(await Active());
        directory.Lifecycle = "Resident";
        var run = await db.ExecutionRuns.SingleAsync();
        run.LeaseUntil = now.AddSeconds(-1).ToUnixTimeMilliseconds();
        await db.SaveChangesAsync();
        Assert.IsEmpty(await Active());
        run.LeaseUntil = now.AddMinutes(1).ToUnixTimeMilliseconds();
        (await db.TaskAssignmentAttempts.SingleAsync()).ReleasedAtUtc = now;
        await db.SaveChangesAsync();
        Assert.IsEmpty(await Active());
        Assert.IsEmpty(await Hits());
    }
}
