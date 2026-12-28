using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingPlatform.Services.Agents;
using PuddingWorkspaceIsolation;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.TaskTools;

namespace PuddingPlatformTests.Services.Tasks;

[TestClass, DoNotParallelize]
public sealed partial class TaskStageTests
{
    private const string Ws = "default";
    private static readonly StageActor User = new("writer", true);
    private PlatformDbContextFactory factory = null!;
    private SqliteConnection keep = null!;
    private SqliteWorkspaceTaskStore store = null!;
    private TaskStageService service = null!;
    private StageSettings settings = null!;
    private string id = null!;

    private readonly Pool models = new();
    private sealed class Pool : IStagePool, IModelPoolResolver, IStageModelHealth
    {
        public Task<FleetAgentStatus[]> ListAsync(string workspace, string taskId, string user, CancellationToken ct) =>
            Task.FromResult(Residents.Select(a => new FleetAgentStatus(a, a, "Resident",
                "idle", null, null, null, null, [], null, "codex", a == "flash" ? "DeepSeek-FLASH" : "pro", null, null)
                { Online = true, ProviderId = "local" }).Concat(OtherCrew).ToArray());

        internal string[] Residents = ["a", "b", "c", "flash"];
        internal HashSet<string> Unavailable = [];
        internal Dictionary<string, PuddingLlmPriceWindowConfig[]> Windows = [];
        internal HashSet<string> NullWindows = [];
        internal int ProviderLimit = 4;
        internal FleetAgentStatus[] OtherCrew = [];
        internal ModelPool[] Pools = [new() { PoolId = "pool_coding", Name = "coding", AllowCodeWrite = true,
            AgentAcquisitionMode = "reuse_resident_only", Members = [new() { MemberId = "first", SourceKind = "cli",
                ModelId = "pro", ProviderId = "local", MaxConcurrent = 4 }] }];
        public Task<IReadOnlyList<ModelPool>> ListAsync(string ws, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ModelPool>>(Pools);
        public Task<ResolvedModelPool?> ResolveAsync(string ws, string poolId, CancellationToken ct)
        {
            var pool = Pools.SingleOrDefault(x => x.PoolId == poolId);
            return Task.FromResult(pool == null ? null : ModelPoolRules.Expand(pool, pool.Members.Select(x =>
                new UnifiedModel(x.SourceKind, x.ProviderId, x.ModelId, "", "", true, [], ProviderLimit, 4,
                    NullWindows.Contains(x.ModelId) ? null! : Windows.GetValueOrDefault(x.ModelId, []))).ToArray()));
        }
        public Task<bool> AvailableAsync(UnifiedModel model, CancellationToken ct) => Task.FromResult(!Unavailable.Contains(model.ModelId));
    }

    [TestInitialize]
    public async Task Init()
    {
        var cs = $"Data Source=stages-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        keep = new SqliteConnection(cs);
        await keep.OpenAsync();
        factory = new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(cs).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var ws = await db.Workspaces.SingleAsync(w => w.WorkspaceId == Ws);
        foreach (var (name, level) in new[] { ("reader", WorkspaceAccessPolicy.ReadOnly), ("writer", WorkspaceAccessPolicy.Write) })
            db.WorkspaceMembers.Add(new() { Workspace = ws, AccessLevel = level,
                User = new() { UserId = name, Username = name, Email = name + "@example.test" } });
        await db.SaveChangesAsync();
        store = new(factory);
        service = new(factory, models, new(models, models));
        settings = new(factory);
        id = await Create();
    }

    [TestCleanup] public async Task Cleanup() => await keep.DisposeAsync();

    private async Task<string> Create() => (await store.CreateTaskAsync(new()
        { WorkspaceId = Ws, Title = "test", CreatedBy = User.Id })).TaskId;
    private Task<StageRoom> Room() => service.RoomAsync(Ws, id, User.Id, default);
    private async Task<int> Version() => (await store.GetTaskAsync(Ws, id))!.Version;
    private async Task Apply(string template = "standard_dev_6", string[]? packs = null) =>
        await service.BindAsync(Ws, id, User, new() { TemplateId = template, ExpectedTaskVersion = await Version(),
            VerificationRulePackIds = packs, AutoStart = true }, true, default);
    private async Task<TaskStage> Act(int index, string action, StageRequest r, StageActor? actor = null) =>
        await service.ActAsync(Ws, id, (await Room()).Stages[index].StageId, actor ?? User, action, r, default);
    private Task<TaskStage> Start(int n, string agent = "a") => Act(n, "stage_dispatch", new() { AgentId = agent });
    private async Task<TaskStage> Deliver(int n, string agent = "a")
    {
        var room = await Room();
        var checks = room.ChecklistsByStageId[room.Stages[n].StageId];
        return await Act(n, "stage_deliver", new() { Items = checks.Select(c => new StageCheckInput(c.ItemId, true, "test.log")).ToArray(),
            HeadCommit = "aaabbbb", Branch = "fix/task", ExecutedChecks = ["test 1/1"], ChangedFilesSummary = "file.cs" }, new(agent));
    }

    private async Task<TaskStage> Decide(int n, string decision = "passed", string? reason = null, StageActor? actor = null) =>
        await Act(n, "stage_decide", new() { Decision = decision, Reason = reason, ExpectedVersion = (await Room()).Stages[n].Version }, actor);
    private static async Task Fails(string code, Func<Task> call, int status = 400)
    {
        var ex = await Assert.ThrowsExactlyAsync<StageException>(call);
        Assert.AreEqual(code, ex.Code);
        Assert.AreEqual(status, ex.Status);
    }

    [TestMethod]
    public async Task StandardFlowEnforcesEvidenceHumanAndIndependentReview()
    {
        await SetScopes("Source/Tasks");
        // Exercise the exclusion even when the exact CLI and model are available in the chosen pool.
        var pool = models.Pools[0];
        models.Pools[0] = pool with { Members = [.. pool.Members,
            pool.Members[0] with { MemberId = "fast", ModelId = "DeepSeek-FLASH" }] };
        await Apply();
        var room = await Room();
        Assert.HasCount(6, room.Stages);
        Assert.IsFalse(room.Stages[5].AutoPush);
        Assert.HasCount(5, room.ChecklistsByStageId[room.Stages[0].StageId]);
        Assert.HasCount(9, room.ChecklistsByStageId[room.Stages[3].StageId]);
        await Fails("stage.predecessor_not_passed", () => Start(2), 409);
        await Start(0);
        await Fails("stage.checklist_incomplete", () => Act(0, "stage_deliver", new()));
        await Act(0, "stage_update_checklist", new() { Items = room.ChecklistsByStageId[room.Stages[0].StageId]
            .Select(c => new StageCheckInput(c.ItemId, true, "  ")).ToArray() });
        await Fails("stage.checklist_incomplete", () => Act(0, "stage_deliver", new()));
        Assert.AreEqual("waiting_human", (await Deliver(0)).Status);
        await Fails("stage.self_review_forbidden", () => Decide(0, actor: new("b")), 403);
        await Decide(0);
        await Fails("stage.model_tier_forbidden", () => Start(1, "flash"));
        await Start(1);
        await Deliver(1);
        await Fails("stage.rollback_invalid_target", () => Decide(1, "rejected"));
        Assert.AreEqual(2, (await Decide(1, "rejected", "重新规划")).Round);
        await Start(1);
        await Deliver(1);
        await Decide(1);
        await Fails("stage.model_tier_forbidden", () => Start(2, "flash"));
        await Start(2);
        await Deliver(2);
        await Fails("stage.self_review_forbidden", () => Start(3), 403);
        await Fails("stage.model_tier_forbidden", () => Start(3, "flash"));
        await Start(3, "b");
        await Fails("stage.self_review_forbidden", () => Deliver(3), 403);
        await Deliver(3, "b");
        Assert.AreEqual("approve", (await Room()).PendingHumanStage!.StageKey);
        await Fails("stage.self_review_forbidden", () => Decide(4, actor: new("c")), 403);
        await Decide(4);
        Assert.AreEqual("ready", (await Room()).Stages[5].Status);

        var approval = await Act(5, "stage_rollback", new() { TargetStageKey = "approve",
            ExpectedTaskVersion = await Version(), ExpectedVersion = (await Room()).Stages[5].Version, Reason = "复核交付范围" });
        Assert.AreEqual("ready", approval.Status);
        Assert.AreEqual(2, approval.Round);
        Assert.AreEqual(approval.StageId, (await Room()).PendingHumanStage!.StageId);
        await Fails("stage.self_review_forbidden", () => Decide(4, actor: new("c")), 403);
        await Decide(4);
        Assert.AreEqual("ready", (await Room()).Stages[5].Status);
    }

    [TestMethod]
    public Task RollbackCanRepeatCurrentStageWithoutReusingEvidence() => WithHttp(async client =>
    {
        await Apply();
        await Start(0);
        var first = await Deliver(0);
        var url = $"tasks/{id}/stages/{first.StageId}/rollback";
        var redo = new { targetStageKey = "research", reason = "补充代码位置", expectedTaskVersion = await Version() };
        var invalid = await client.PostAsJsonAsync(url, redo with { reason = "  " });
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        (await client.PostAsJsonAsync(url, redo)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(url, redo)).StatusCode);
        var room = await Room();
        Assert.AreEqual(2, room.Stages[0].Round);
        Assert.AreEqual("ready", room.Stages[0].Status);
        Assert.AreEqual(redo.reason, room.Stages[0].LastRollbackReason);
        Assert.IsNull(room.Stages[0].DeliveryId);
        Assert.IsNull(room.PendingHumanStage);
        Assert.IsTrue(room.ChecklistsByStageId[first.StageId].All(c => !c.Checked && c.Evidence == null));
        Assert.IsTrue(room.RecentTimeline.Any(e => e.GetRawText().Contains(first.DeliveryId!)));
        await Start(0);
        await Fails("stage.checklist_incomplete", () => Act(0, "stage_deliver", new()));
    });

    [TestMethod]
    public async Task PackAndRollbackPreserveAuditAndResetDownstream()
    {
        await SetScopes("Source/Tasks");
        var pack = (VerificationRulePackDto)await settings.PackAsync(Ws, User.Id, null,
            new("", "", "private", null, "user", "bad", "inspect", [new("ui", "check", true)], true, false, 0, default), null, default);
        await Fails("stage.policy_not_found", () => settings.ReadAsync(Ws, "reader", "packs", pack.PackId, default), 404);
        await Apply("quick_fix_fast", [pack.PackId]);
        await Start(0);
        await Deliver(0);
        await Start(2);
        await Deliver(2);
        await Start(3, "b");
        var room = await Room();
        var items = room.ChecklistsByStageId[room.Stages[3].StageId];
        Assert.HasCount(10, items);
        await Fails("stage.checklist_incomplete", () => Act(3, "stage_deliver", new() { Items =
            items.Take(9).Select(x => new StageCheckInput(x.ItemId, true, "OK")).ToArray() }, new("b")));
        await Deliver(3, "b");
        var rollback = new StageRequest { TargetStageKey = "research", ExpectedTaskVersion = await Version(),
            ExpectedVersion = (await Room()).Stages[4].Version, Reason = "需求改变" };
        await Fails("stage.rollback_invalid_target", () => Act(4, "stage_rollback", rollback with { TargetStageKey = "archive" }));
        await Fails("stage.version_conflict", () => Act(4, "stage_rollback", rollback with { ExpectedTaskVersion = 1 }), 409);
        var target = await Act(4, "stage_rollback", rollback);
        Assert.AreEqual(2, target.Round);
        Assert.AreEqual("ready", target.Status);
        room = await Room();
        Assert.AreEqual("pending", room.Stages[2].Status);
        Assert.IsTrue(room.ChecklistsByStageId[target.StageId].All(i => !i.Checked));
        Assert.IsTrue(room.RecentTimeline.Any(x => x.GetRawText().Contains("aaabbbb")));
    }

    [TestMethod]
    public async Task CapacityAndSingleAgentAreDurable()
    {
        await Apply();
        await Start(0);
        id = await Create();
        await Apply();
        await Fails("stage.agent_busy", () => Start(0), 409);
        await Start(0, "b");
        id = await Create();
        await Apply();
        await Fails("stage.agent_busy", () => Start(0, "c"), 409);
        var saved = await settings.UpdateAsync(Ws, "writer", new(Ws, MaxConcurrentResearch: 3, MaxConcurrentPerCliAgent: 5), 1, default);
        Assert.AreEqual(1, saved.MaxConcurrentPerCliAgent);
        Assert.AreEqual(2, saved.ActiveCounts!.Research);
        await Start(0, "c");
        await Fails("stage.version_conflict", () => settings.UpdateAsync(Ws, "writer", new(Ws), 1, default), 409);
    }

    private async Task WithHttp(Func<HttpClient, Task> run)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(service);
        builder.Services.AddSingleton<IDbContextFactory<PlatformDbContext>>(factory);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new TaskCommandService(store, factory));
        builder.Services.AddSingleton(settings);
        builder.Services.AddScoped(_ => factory.CreateDbContext());
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(TaskStageController).Assembly);
        await using var app = builder.Build();
        app.UseRouting();
        app.Use(async (ctx, next) =>
        {
            var user = ctx.Request.Headers["fixture-user"].FirstOrDefault() ?? "writer";
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user)], "fixture"));
            await next();
        });
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single() + "/api/workspaces/default/") };
        await run(client);
    }

    [TestMethod]
    public Task CreateTaskHttp_RetryReturnsOriginalCardAndStages_DifferentKeyCreatesNextCard() => WithHttp(async client =>
    {
        var draft = new
        {
            title = "修复分页闪退", workItemKind = "defect", writeScopes = new[] { "src/page.ts" },
            autoDispatchEnabled = true, dispatchPolicyTemplateId = "quick_fix_fast", clientRequestId = "first"
        };
        async Task<TaskDto> Post(string key)
        {
            using var response = await client.PostAsJsonAsync("tasks", draft with { clientRequestId = key });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<TaskDto>())!;
        }

        var first = await Post("first");
        await using var db = factory.CreateDbContext();
        async Task<string[]> Stages() => await db.Database.SqlQuery<string>(
            $"SELECT id AS Value FROM task_stages WHERE task={first.TaskId} ORDER BY ordinal").ToArrayAsync();
        var stages = await Stages();
        Assert.IsNotEmpty(stages);
        var events = await db.TaskEvents.CountAsync(e => e.TaskId == first.TaskId);
        var retry = await Post("first");
        Assert.AreEqual(first.TaskId, retry.TaskId);
        Assert.AreEqual(first.TaskNumber, retry.TaskNumber);
        Assert.IsTrue(retry.AutoDispatchEnabled);
        Assert.AreEqual(1, await db.WorkspaceTasks.CountAsync(t => t.Title == draft.title));
        CollectionAssert.AreEqual(stages, await Stages());
        Assert.AreEqual(events, await db.TaskEvents.CountAsync(e => e.TaskId == first.TaskId));

        var second = await Post("second");
        Assert.AreNotEqual(first.TaskId, second.TaskId);
        Assert.AreEqual(first.TaskNumber + 1, second.TaskNumber);
        Assert.AreEqual(2, await db.WorkspaceTasks.CountAsync(t => t.Title == draft.title));
    });

    [TestMethod]
    public Task CreateTaskHttp_FailedStageSetupDoesNotConsumeKey() => WithHttp(async client =>
    {
        var draft = new { title = "可重试", clientRequestId = "retry", dispatchPolicyTemplateId = "no-such-template" };
        using var failed = await client.PostAsJsonAsync("tasks", draft);
        Assert.AreEqual(HttpStatusCode.BadRequest, failed.StatusCode);
        using var success = await client.PostAsJsonAsync("tasks", draft with { dispatchPolicyTemplateId = "standard_dev_6" });
        Assert.AreEqual(HttpStatusCode.Created, success.StatusCode);
        await using var db = factory.CreateDbContext();
        Assert.AreEqual(1, await db.WorkspaceTasks.CountAsync(t => t.Title == draft.title));
    });

    [TestMethod]
    public Task DagApi_EnforcesRbacAndRollsBackARejectedPatch() => WithHttp(async client =>
    {
        var route = $"tasks/{id}/dependencies";
        var other = await Create();
        var edge = new { predecessorTaskId = other, successorTaskId = id, allowEarlyResearch = true };
        client.DefaultRequestHeaders.Add("fixture-user", "reader");
        var graph = await client.GetFromJsonAsync<TaskDagResponseDto>("tasks/dag");
        Assert.HasCount(2, graph!.ReadyFrontier);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("dependencies", edge)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("dependencies/anything")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(route, new { dependsOnTaskIds = new[] { other } })).StatusCode);
        client.DefaultRequestHeaders.Remove("fixture-user");
        var added = await client.PostAsJsonAsync("dependencies", edge);
        var dep = await added.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<TaskDependency>();
        Assert.IsTrue(dep!.AllowEarlyResearch);
        var check = await client.PostAsJsonAsync($"tasks/{other}/dependencies/validate",
            new { candidatePredecessorIds = new[] { id, other, "missing" } });
        var candidates = await check.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsFalse(candidates.GetProperty("valid").GetBoolean());
        Assert.AreEqual(3, candidates.GetProperty("invalidItems").GetArrayLength());
        var patch = await client.PatchAsJsonAsync("tasks/" + other, new { expectedVersion = 1, title = "changed",
            parallelGroup = "group", replaceDependencies = true, dependsOnTaskIds = new[] { id } });
        Assert.AreEqual(HttpStatusCode.BadRequest, patch.StatusCode);
        var error = await patch.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("task.dependency_cycle", error.GetProperty("code").GetString());
        CollectionAssert.AreEqual(new[] { id, other, id }, error.GetProperty("cyclePath").Deserialize<string[]>());
        Assert.AreEqual("test", (await store.GetTaskAsync(Ws, other))!.Title);
        (await client.DeleteAsync("dependencies/" + dep.DependencyId)).EnsureSuccessStatusCode();
        var request = new { dependsOnTaskIds = new[] { other }, expectedVersion = await Version() };
        (await client.PutAsJsonAsync(route, request)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(route, request)).StatusCode);
        var clear = await client.PutAsJsonAsync(route, new { dependsOnTaskIds = Array.Empty<string>() });
        var result = await clear.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(id, result.GetProperty("unlockedTaskIds")[0].GetString());
        var created = await client.PostAsJsonAsync("tasks", new { title = "third", parallelGroup = "team",
            replaceDependencies = true, dependsOnTaskIds = new[] { id } });
        var task = await created.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("team", task.GetProperty("parallelGroup").GetString());
        var key = task.GetProperty("taskId").GetString();
        var cleared = await client.PatchAsJsonAsync("tasks/" + key, new { expectedVersion = 1,
            parallelGroup = (string?)null, replaceDependencies = true, dependsOnTaskIds = Array.Empty<string>() });
        cleared.EnsureSuccessStatusCode();
        Assert.IsNull((await store.GetTaskAsync(Ws, key!))!.ParallelGroup);
        Assert.IsEmpty((await client.GetFromJsonAsync<TaskDagResponseDto>("tasks/dag"))!.Edges);
    });

    [TestMethod]
    public Task HttpBatchAndWorkspaceRbac() => WithHttp(async client =>
    {
        const string url = "tasks/batch-dispatch-policy";
        var batch = new { taskIds = new[] { id, "not-found" }, dispatchPolicyTemplateId = "standard_dev_6",
            autoDispatchEnabled = true, priority = "p0", initializeStages = true };
        client.DefaultRequestHeaders.Add("fixture-user", "reader");
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(url, batch)).StatusCode);
        var templates = await client.GetFromJsonAsync<JsonElement>("dispatch-policy-templates");
        Assert.AreEqual(4, templates.GetProperty("items").GetArrayLength());
        client.DefaultRequestHeaders.Remove("fixture-user");
        var response = await client.PostAsJsonAsync(url, batch);
        var result = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(1, result.GetProperty("updatedCount").GetInt32());
        Assert.AreEqual(1, result.GetProperty("skippedCount").GetInt32());
        Assert.AreEqual(TaskPriority.P0, (await store.GetTaskAsync(Ws, id))!.Priority);
        Assert.HasCount(6, (await Room()).Stages);
        var patch = new { expectedVersion = await Version(), priority = "p2", autoDispatchEnabled = false,
            dispatchPolicyTemplateId = "research_only", verificationRulePackIds = new string[0], preferredAgentId = "b", executionWindow = "anytime" };
        var response2 = await client.PatchAsJsonAsync("tasks/" + id, patch);
        response2.EnsureSuccessStatusCode();
        var room = await client.GetFromJsonAsync<JsonElement>("tasks/" + id + "/room");
        Assert.AreEqual("skipped", room.GetProperty("stages")[2].GetProperty("status").GetString());
        var task = room.GetProperty("task");
        Assert.AreEqual("research_only", task.GetProperty("dispatchPolicyTemplateId").GetString());
        Assert.AreEqual("b", task.GetProperty("preferredAgentId").GetString());
        Assert.IsFalse(task.GetProperty("autoDispatchEnabled").GetBoolean());
        var version = await Version();
        var failed = await client.PatchAsJsonAsync("tasks/" + id,
            new { expectedVersion = version, priority = "p1", dispatchPolicyTemplateId = "missing" });
        Assert.AreEqual(HttpStatusCode.BadRequest, failed.StatusCode);
        Assert.AreEqual(version, await Version());
        Assert.AreEqual(TaskPriority.P2, (await store.GetTaskAsync(Ws, id))!.Priority);
    });

    [TestMethod]
    public async Task WatchStreamsAllStageEventsInCamelCase()
    {
        await Apply();
        await Start(0);
        await Act(0, "stage_update_checklist", new() { Items = [new("research.codebase_located", true, "TaskController.cs")] });
        await Deliver(0);
        await Decide(0);
        await Act(1, "stage_rollback", new() { TargetStageKey = "research", ExpectedTaskVersion = await Version(),
            ExpectedVersion = (await Room()).Stages[1].Version, Reason = "补材料" });
        await service.SlotAsync(Ws, id, User, new() { AgentId = "b" }, null, default);
        await settings.UpdateAsync(Ws, User.Id, new(Ws), 1, default);

        await new TaskDependencyStore(factory, TimeProvider.System).AddAsync(Ws, await Create(), id);
        var pipe = new System.IO.Pipelines.Pipe();
        var controller = new TaskController(store, new TaskCommandService(store, factory), factory)
        {
            ControllerContext = new() { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        await using var body = pipe.Writer.AsStream();
        controller.Response.Body = body;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var watch = controller.Watch(Ws, 0, timeout.Token);
        try
        {
            using var reader = new StreamReader(pipe.Reader.AsStream());
            HashSet<string> expected = ["task.dependencies.updated", "task.dag.frontier_changed", "task.stage.updated", "task.stage.checklist_updated", "task.stage.delivered",
                "task.stage.verdict", "task.stage.rolled_back", "task.crew.slot_changed", "workspace.throttling.updated"];
            while (expected.Count > 0)
            {
                var line = await reader.ReadLineAsync(timeout.Token);
                Assert.IsNotNull(line);
                if (!line.StartsWith("event: ") || !expected.Remove(line[7..])) continue;
                var data = await reader.ReadLineAsync(timeout.Token);
                Assert.IsNotNull(data);
                using var json = JsonDocument.Parse(data[6..]);
                Assert.AreEqual(line[7..], json.RootElement.GetProperty("eventType").GetString());
                Assert.AreEqual(Ws, json.RootElement.GetProperty("workspaceId").GetString());
            }
        }
        finally
        {
            await timeout.CancelAsync();
            await watch;
        }
    }

    [TestMethod]
    public async Task TemplatesPacksAndAgentReviewAreVersioned()
    {
        var template = (DispatchPolicyTemplateDto)await settings.ReadAsync(Ws, User.Id, "templates", "standard_dev_6", default);
        await Fails("stage.policy_protected", () => settings.TemplateAsync(Ws, template.TemplateId, null, null, default), 409);
        template.Steps[0] = template.Steps[0] with { GateMode = "agent_review", RequireHumanApproval = false };
        var clone = (DispatchPolicyTemplateDto)await settings.TemplateAsync(Ws, null, template, null, default);
        Assert.IsFalse(clone.IsSystem);
        await Fails("stage.version_conflict", () => settings.TemplateAsync(Ws, clone.TemplateId, clone, 99, default), 409);
        var pack = (VerificationRulePackDto)await settings.PackAsync(Ws, User.Id, null, new("", "", "checks", null,
            "workspace", null, "review", [new("one", "test", true)], true, false, 0, default), null, default);
        var v2 = (VerificationRulePackDto)await settings.PackAsync(Ws, User.Id, pack.PackId, pack with { Name = "checks2" }, 1, default);
        Assert.AreEqual(2, v2.Version);
        await settings.PackAsync(Ws, User.Id, pack.PackId, null, null, default);
        await Apply(clone.TemplateId);
        await Start(0);
        Assert.AreEqual("verifying", (await Deliver(0)).Status);
        await Fails("stage.self_review_forbidden", () => Decide(0, actor: new("a")), 403);
        Assert.AreEqual("passed", (await Decide(0, actor: new("b"))).Status);
        await Apply();
        await settings.TemplateAsync(Ws, clone.TemplateId, null, null, default);
        await Fails("stage.policy_not_found", () => settings.ReadAsync(Ws, User.Id, "templates", clone.TemplateId, default), 404);
    }

    [TestMethod]
    public async Task ManageTasksDecideOnlyAllowsExplicitAgentReview()
    {
        var manager = new ManageTasksActionExecutor(Mock.Of<IWorkspaceTaskAdminService>(), null, service);
        var template = (DispatchPolicyTemplateDto)await settings.ReadAsync(Ws, User.Id, "templates", "standard_dev_6", default);
        template.Steps[0] = template.Steps[0] with { GateMode = "auto_then_agent", RequireHumanApproval = false };
        var clone = (DispatchPolicyTemplateDto)await settings.TemplateAsync(Ws, null, template, null, default);
        await manager.ExecuteAsync(new() { Action = "stage_apply_template", TaskId = id, TemplateId = clone.TemplateId,
            ExpectedTaskVersion = await Version() }, Ws, "b", default);
        await Start(0);
        var delivery = await Deliver(0);
        Assert.AreEqual("verifying", delivery.Status);
        await Fails("stage.self_review_forbidden", () => manager.ExecuteAsync(new()
        {
            Action = "stage_decide", TaskId = id, StageId = delivery.StageId, ExpectedVersion = delivery.Version,
            Decision = "passed", DeliveryId = delivery.DeliveryId
        }, Ws, "b", default), 403);
        Assert.AreEqual(delivery.Version, (await Room()).Stages[0].Version);
        Assert.AreEqual("passed", (await Decide(0)).Status);
    }

    [TestMethod]
    [DataRow(3, "ready")]
    [DataRow(1, "blocked")]
    public async Task SchedulerReturnsIncompleteIndependentReviewToImplementation(int maxRounds, string expected)
    {
        await SetScopes("Source/Tasks");
        await Apply("quick_fix_fast");
        await Start(0);
        await Deliver(0);
        await Act(2, "edit", new() { ExpectedVersion = (await Room()).Stages[2].Version, MaxRounds = maxRounds });
        await Start(2);
        var implementation = await Deliver(2);
        var review = await Start(3, "b");
        var incomplete = new StageRequest
        {
            Items = [new("verify.code_quality", true, "review.log"), new("verify.regression_tests_passed", false, null)]
        };
        await Fails("stage.checklist_incomplete", () => Act(3, "stage_deliver", incomplete, new("b")));
        Assert.AreEqual("running", (await Room()).Stages[3].Status);

        var execution = new Mock<IStageExecution>();
        execution.Setup(x => x.RunAsync(Ws, User.Id, It.IsAny<WorkspaceTaskEntity>(), It.IsAny<TaskStage[]>(),
            It.Is<TaskStage>(s => s.RunId == review.RunId), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(incomplete);
        using var worker = new StageAutonomousSchedulerWorker(factory, service, execution.Object,
            NullLogger<StageAutonomousSchedulerWorker>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.ScanAsync(timeout.Token);
        var room = await Room();
        while (room.Stages[3].Status == "running")
        {
            await Task.Delay(20, timeout.Token);
            room = await Room();
        }
        Assert.AreEqual(expected, room.Stages[2].Status);
        Assert.AreEqual(2, room.Stages[2].Round);
        Assert.IsNull(room.Stages[2].Delivery);
        Assert.AreEqual("pending", room.Stages[3].Status);
        Assert.IsNull(room.PendingHumanStage);
        StringAssert.Contains(room.Stages[2].LastRollbackReason!, "verify.regression_tests_passed");
        Assert.IsTrue(room.RecentTimeline.Any(e => e.GetRawText().Contains(implementation.DeliveryId!)));
        var rejection = room.RecentTimeline.Single(e => e.GetProperty("eventType").GetString() == "task.stage.rolled_back");
        Assert.AreEqual("b", rejection.GetProperty("actorId").GetString());
        StringAssert.Contains(rejection.GetRawText(), "review.log");
        await using var db = factory.CreateDbContext();
        Assert.IsFalse(await db.AgentExecutionReservations.AnyAsync(r => r.Status == "active"));
    }

    [TestMethod]
    public async Task FlashOnlyPoolWaitsForEligibleModelWithoutReservingAnAgent()
    {
        await Apply();
        var pool = models.Pools[0];
        models.Pools[0] = pool with { Members = [pool.Members[0] with { ModelId = "DeepSeek-FLASH" }] };
        var execution = new Mock<IStageExecution>(MockBehavior.Strict);
        using var worker = new StageAutonomousSchedulerWorker(factory, service, execution.Object,
            NullLogger<StageAutonomousSchedulerWorker>.Instance);
        await worker.ScanAsync(default);
        var stage = (await Room()).Stages[0];
        Assert.AreEqual("ready", stage.Status);
        Assert.AreEqual("waiting_for_matching_tier_agent", stage.WaitingReason);
        Assert.IsNull(stage.AgentId);
        execution.VerifyNoOtherCalls();
        await using var db = factory.CreateDbContext();
        Assert.IsFalse(await db.AgentExecutionReservations.AnyAsync(r => r.Status == "active"));
        var graph = await TaskDagReader.ReadAsync(db, Ws, null, true, false, default);
        Assert.AreEqual("waiting_resource", graph.Nodes.Single().DagState);
        CollectionAssert.Contains(graph.ReadyFrontier, id);
        models.Pools[0] = pool;
        var retry = await Start(0);
        Assert.IsNull(retry.WaitingReason);
        Assert.AreEqual("pro", retry.ModelId);
    }

    [TestMethod]
    public async Task SchedulerUsesPriorityAndDoesNotOverbook()
    {
        var low = id;
        var high = await Create();
        var second = await Create();
        string[] backlog = [low, high, second, await Create(), await Create()];
        await service.BatchAsync(Ws, User, new() { TaskIds = backlog, DispatchPolicyTemplateId = "standard_dev_6" }, default);
        await service.BatchAsync(Ws, User, new() { TaskIds = [high], Priority = "p0" }, default);
        var work = new Mock<IStageExecution>();
        var wait = new TaskCompletionSource<StageRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        work.Setup(x => x.RunAsync(Ws, User.Id, It.IsAny<WorkspaceTaskEntity>(), It.IsAny<TaskStage[]>(),
            It.IsAny<TaskStage>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(wait.Task);
        using var worker = new StageAutonomousSchedulerWorker(factory, service, work.Object,
            NullLogger<StageAutonomousSchedulerWorker>.Instance);
        using var stop = new CancellationTokenSource();
        await worker.ScanAsync(stop.Token);
        Assert.AreEqual("a", (await service.RoomAsync(Ws, high, User.Id, default)).Stages[0].AgentId);
        Assert.AreEqual("b", (await service.RoomAsync(Ws, low, User.Id, default)).Stages[0].AgentId);
        foreach (var waiting in backlog.Skip(2))
        {
            var stage = (await service.RoomAsync(Ws, waiting, User.Id, default)).Stages[0];
            Assert.AreEqual("ready", stage.Status);
            Assert.AreEqual("stage_limit", stage.WaitingReason);
        }
        var limits = (WorkspaceDispatchThrottlingDto)await settings.ReadAsync(Ws, User.Id, "throttling", null, default);
        Assert.AreEqual(new StageCounts(2, 0, 0, 0), limits.ActiveCounts);
        stop.Cancel();
        wait.SetCanceled();
    }

    [TestMethod]
    public async Task EarlyResearchStopsBeforeImplementationAndBrokenRecoversAfterRemoval()
    {
        var dependency = new TaskDependencyStore(factory, TimeProvider.System);
        await using var db = await factory.CreateDbContextAsync();
        await PuddingPlatform.Services.Pipelines.TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        var predecessor = await Create();
        var edge = await dependency.AddAsync(Ws, predecessor, id, true);
        await SetScopes("Source/Tasks");
        await Apply("quick_fix_fast");
        await Start(0);
        await Deliver(0);
        await Fails("stage.waiting_dependency", () => Start(2), 409);
        var work = new Mock<IStageExecution>();
        using var worker = new StageAutonomousSchedulerWorker(factory, service, work.Object,
            NullLogger<StageAutonomousSchedulerWorker>.Instance);
        await worker.ScanAsync(default);
        Assert.AreEqual("waiting_dependency", (await Room()).Stages[2].WaitingReason);
        await new TaskCommandService(store, factory).ApplyCommandAsync(Ws, predecessor, TaskCommand.Cancel, 1, reason: "test");
        await worker.ScanAsync(default);
        Assert.AreEqual("dependency_broken", (await Room()).Stages[2].WaitingReason);
        await Fails("stage.dependency_broken", () => Start(2), 409);
        await dependency.RemoveAsync(Ws, edge.DependencyId);
        Assert.AreEqual("running", (await Start(2)).Status);
    }

    [TestMethod]
    public async Task SchedulerDefersOverlappingScopesAndResumesAfterRelease()
    {
        var first = id;
        var second = await Create();
        foreach (var task in new[] { first, second })
            await store.UpdateTaskAsync(new() { TaskId = task, ExpectedVersion = 1, UpdatedBy = User.Id,
                WritePlan = new(null, [task == first ? "Source/Tasks" : "source/tasks/A.cs"], null, null) });
        await service.BatchAsync(Ws, User, new() { TaskIds = [first, second], DispatchPolicyTemplateId = "standard_dev_6",
            InitializeStages = true, AutoDispatchEnabled = true }, default);
        await service.BatchAsync(Ws, User, new() { TaskIds = [first], Priority = "p0" }, default);
        var work = new Mock<IStageExecution>();
        work.Setup(x => x.RunAsync(Ws, User.Id, It.IsAny<WorkspaceTaskEntity>(), It.IsAny<TaskStage[]>(),
            It.IsAny<TaskStage>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string _, WorkspaceTaskEntity _, TaskStage[] _, TaskStage _, string _, CancellationToken ct) =>
            { await Task.Delay(Timeout.Infinite, ct); return new StageRequest(); });
        using var worker = new StageAutonomousSchedulerWorker(factory, service, work.Object,
            NullLogger<StageAutonomousSchedulerWorker>.Instance);
        using var stop = new CancellationTokenSource();
        try
        {
            await worker.ScanAsync(stop.Token);
            Assert.AreEqual("running", (await Room()).Stages[0].Status);
            Assert.AreEqual("write_scope_conflict", (await service.RoomAsync(Ws, second, User.Id, default)).Stages[0].WaitingReason);
            await Deliver(0);
            await worker.ScanAsync(stop.Token);
            Assert.AreEqual("running", (await service.RoomAsync(Ws, second, User.Id, default)).Stages[0].Status);
        }
        finally { stop.Cancel(); }
    }

    [TestMethod]
    public async Task FocusedGraphShowsExternalAnchorsAndEmitsJoinAfterLastChild()
    {
        var parent = await Create();
        var other = await Create();
        var external = await Create();
        foreach (var child in new[] { id, other }) await store.SetParentTaskIdAsync(child, parent, 1, User.Id);
        var dependencies = new TaskDependencyStore(factory, TimeProvider.System);
        var edge = await dependencies.AddAsync(Ws, external, id);
        await using var db = await factory.CreateDbContextAsync();
        var graph = await TaskDagReader.ReadAsync(db, Ws, parent, true, true, default);
        Assert.AreEqual(external, graph.Nodes.Single(n => n.IsExternalAnchor).TaskId);
        graph = await TaskDagReader.ReadAsync(db, Ws, parent, true, false, default);
        Assert.HasCount(2, graph.Nodes);
        Assert.AreEqual(other, graph.ReadyFrontier.Single());
        await dependencies.RemoveAsync(Ws, edge.DependencyId);
        await VerifiedTaskFixture.CompleteAsync(factory, id);
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, (await store.GetTaskAsync(Ws, parent))!.Status);
        await new TaskCommandService(store, factory).ApplyCommandAsync(Ws, other, TaskCommand.Cancel, 2, reason: "test");
        graph = await TaskDagReader.ReadAsync(db, Ws, parent, true, true, default);
        Assert.IsTrue(graph.ForkJoin.AllJoined);
        Assert.AreEqual(WorkspaceTaskStatus.Ready, (await store.GetTaskAsync(Ws, parent))!.Status);
        Assert.AreEqual(1, await db.TaskEvents.CountAsync(e => e.TaskId == parent && e.DecisionCode == "task.dag.frontier_changed"));
    }

    private sealed class FixtureCli : IStageExecutor
    {
        public string SourceKind => "cli";
        public async Task<string> RunAsync(StageTurn turn, CancellationToken ct)
        {
            var (stage, cwd, prompt) = (turn.Stage, turn.Directory, turn.Prompt);
            if (stage.StageKey == "implement")
            {
                await File.WriteAllTextAsync(Path.Combine(cwd, "sample.txt"), "done", ct);
                await WorkflowMergeQueue.MergeRepository.ReadAsync(cwd, ct, "add", "--", "sample.txt");
                await WorkflowMergeQueue.MergeRepository.ReadAsync(cwd, ct, "commit", "-m", "test change");
            }
            using var doc = JsonDocument.Parse(prompt[(prompt.LastIndexOf('\n') + 1)..]);
            var items = doc.RootElement.GetProperty("checks").EnumerateArray().Select(x =>
                new StageCheckInput(x.GetProperty("itemId").GetString()!, true, "verified"));
            return JsonSerializer.Serialize(new { items, executedChecks = new[] { "ok" }, changedFilesSummary = "sample" });
        }
    }

    [TestMethod]
    public async Task SchedulerVerifiesLocallyMergesAndReleasesItsOwnWorktree()
    {
        var tmp = Directory.CreateTempSubdirectory("stage-integration-");
        try
        {
            var project = tmp.CreateSubdirectory("repo").FullName;
            var roots = new Mock<IWorkspaceProjectRootResolver>();
            roots.Setup(x => x.TryGetConfiguredProjectBasePath(Ws)).Returns(project);
            var trees = new TaskCrewWorktrees(PuddingDataPaths.FromRoot(tmp.FullName), new WorkspaceIsolationManager());
            await WorkflowMergeQueue.MergeRepository.ReadAsync(project, default, "init", "-b", "local");
            await WorkflowMergeQueue.MergeRepository.ReadAsync(project, default, "commit", "--allow-empty", "-m", "initial");
            var downstream = await Create();
            var dependency = new TaskDependencyStore(factory, TimeProvider.System);
            await dependency.AddAsync(Ws, id, downstream);
            await using (var scopeDb = factory.CreateDbContext())
            {
                (await TaskStageService.Card(scopeDb, Ws, id, default)).WritePlanJson =
                    TaskWritePlans.Serialize(new(null, ["sample.txt"], null, null));
                await scopeDb.SaveChangesAsync();
            }
            await Apply("quick_fix_fast");
            using var worker = new StageAutonomousSchedulerWorker(factory, service,
                new StageExecution([new FixtureCli()], roots.Object, trees, models, Mock.Of<IStageAgents>()), NullLogger<StageAutonomousSchedulerWorker>.Instance);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            async Task Until(int index, string status)
            {
                while (true)
                {
                    await worker.ScanAsync(timeout.Token);
                    var room = await Room();
                    var blocked = room.Stages.FirstOrDefault(x => x.Status == "blocked");
                    Assert.IsNull(blocked, blocked?.StageKey + " " + blocked?.WaitingReason);
                    if (room.Stages[index].Status == status) return;
                    await Task.Delay(100, timeout.Token);
                }
            }
            await Until(4, "waiting_human");
            Assert.IsFalse(File.Exists(Path.Combine(project, "sample.txt")));
            await Decide(4);
            await Until(5, "passed");
            Assert.AreEqual("done", await File.ReadAllTextAsync(Path.Combine(project, "sample.txt")));
            Assert.IsEmpty(await trees.ReadLeasesAsync(Ws, "stage:" + id, default));
            var completed = (await store.GetTaskAsync(Ws, id))!;
            Assert.AreEqual(WorkspaceTaskStatus.Completed, completed.Status);
            Assert.IsNull(completed.CompletionReceiptId);
            var api = new TaskController(store, new TaskCommandService(store, factory), factory);
            var detail = (await api.Get(Ws, id)).Result as Microsoft.AspNetCore.Mvc.OkObjectResult;
            Assert.IsFalse(((TaskDto)detail!.Value!).HistoricalUnverified);
            Assert.AreEqual(TaskDependencyEvaluationState.Satisfied, (await dependency.EvaluateAsync(Ws, downstream)).State);
            await using var db = await factory.CreateDbContextAsync();
            Assert.IsTrue(await db.TaskEvents.AnyAsync(e => e.TaskId == id && e.DecisionCode == "task.dag.frontier_changed"));
        }
        finally
        {
            foreach (var file in tmp.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                if (file.IsReadOnly) file.IsReadOnly = false;
            tmp.Delete(true);
        }
    }

    [TestMethod]
    public void CompilerNormalizesTaskTypes()
    {
        foreach (var kind in new[] { "bugfix", "defect", "feature", "improvement", "security", "refactor", "design", "docs", "research" })
            Assert.IsTrue(TaskExecutionPlanCompiler.TryCompile(new WorkspaceTaskEntity { TaskType = kind },
                null, out _, out _), kind);
    }
}
