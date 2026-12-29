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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PuddingCode.Configuration;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.Tasks;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatformTests.Services.Scheduling;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class WorkspaceSchedulesTests
{
    private const string Root = "/api/workspaces/default/schedules";
    private static readonly DateTimeOffset Due = new(2026, 12, 25, 1, 0, 0, TimeSpan.Zero);
    private readonly WorkspaceScheduleClock _clock = new();
    private readonly Mock<IOutboxCommitSignal> _signal = new();
    private readonly Mock<IWorkspaceAgentCatalog> _agents = new();
    private SqliteConnection _keepAlive = null!;
    private PlatformDbContextFactory _factory = null!;
    private WorkspaceAutomationScheduleWorker _worker = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    private sealed class WorkspaceScheduleClock : TimeProvider
    {
        public DateTimeOffset Now = Due.AddMinutes(-1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestInitialize]
    public async Task Init()
    {
        var cs = $"Data Source=schedules-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        _keepAlive = new SqliteConnection(cs);
        await _keepAlive.OpenAsync();
        _factory = new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(cs).Options);
        await using var db = _factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        var ws = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        var other = new WorkspaceEntity { WorkspaceId = "other", Slug = "other", Name = "Other", TeamEntityId = ws.TeamEntityId };
        db.Workspaces.Add(other);
        foreach (var (id, level) in new[] { ("reader", WorkspaceAccessPolicy.ReadOnly), ("writer", WorkspaceAccessPolicy.Write) })
        {
            var user = new AppUserEntity { UserId = id, Username = id, Email = id + "@example.test" };
            db.WorkspaceMembers.Add(new() { User = user, Workspace = ws, AccessLevel = level });
            if (id == "writer") db.WorkspaceMembers.Add(new() { User = user, Workspace = other, AccessLevel = level });
        }
        await db.SaveChangesAsync();

        _agents.Setup(a => a.ListAgentsAsync("default", It.IsAny<CancellationToken>())).ReturnsAsync(
            [new("agent-a", "agent", null, null, null, null, null, null, null, null, null, true, false, Due, Due)]);
        var schedules = new WorkspaceScheduleService(Options.Create(new HouseInspectionScheduleOptions()),
            PuddingDataPaths.FromRoot(Path.GetTempPath()), _clock, _agents.Object, _signal.Object);
        _worker = new(_factory, schedules, _clock, NullLogger<WorkspaceAutomationScheduleWorker>.Instance);
        await _worker.InitializeAsync(default);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddSingleton(schedules);
        builder.Services.AddScoped(_ => _factory.CreateDbContext());
        builder.Services.AddAuthorization();
        builder.Services.AddControllers(o => o.Filters.Add<WorkspaceRouteAuthorizationFilter>(order: -3000))
            .AddApplicationPart(typeof(WorkspaceSchedulesController).Assembly);
        _app = builder.Build();
        _app.UseRouting();
        _app.Use(async (ctx, next) =>
        {
            var actor = ctx.Request.Headers["fixture-user"].FirstOrDefault() ?? "writer";
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, actor)], "fixture"));
            await next();
        });
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _client?.Dispose();
        if (_app != null) await _app.DisposeAsync();
        _worker?.Dispose();
        await _keepAlive.DisposeAsync();
    }

    private static object TaskBody(string cron = "*/5 * * * *", string zone = "Asia/Shanghai", string? agent = null,
        string catchUp = "skip", string concurrency = "forbid", long? revision = null, bool enabled = true) => new
    {
        name = "周报", description = "计划说明", cronExpression = cron, timeZoneId = zone, handler = "workspace_task",
        payload = new { title = "检查", description = "任务说明", acceptanceCriteria = "列出结果", priority = "p1",
            preferredAgentId = agent, executionWindow = "anytime", taskType = "review", allowAgentFallback = true },
        catchUpPolicy = catchUp, concurrencyPolicy = concurrency, expectedRevision = revision, isEnabled = enabled
    };

    private async Task<JsonElement> Send(HttpMethod method, string url, object? body = null,
        HttpStatusCode expected = HttpStatusCode.OK, string actor = "writer")
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("fixture-user", actor);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await _client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, $"{method} {url} {raw}");
        return string.IsNullOrEmpty(raw) ? default : JsonSerializer.Deserialize<JsonElement>(raw);
    }

    private static string PathFor(JsonElement dto) => $"{Root}/{dto.GetProperty("scheduleId").GetString()}";

    [TestMethod]
    public async Task DueTick_UsesOneTransaction_SkipsUntilTerminal_AndSignalsOnlyAfterCommit()
    {
        var dto = await Send(HttpMethod.Post, Root, TaskBody(agent: "agent-a"));
        var path = PathFor(dto);
        Assert.AreEqual(Due, dto.GetProperty("nextRunAtUtc").GetDateTimeOffset());
        Assert.AreEqual("writer", dto.GetProperty("createdBy").GetString());
        _clock.Now = Due.AddSeconds(3);
        var tick = (await _worker.ScanAsync(default)).Single();
        Assert.IsNull(tick.Error);
        Assert.AreEqual(1, tick.Write!.Created);
        Assert.IsEmpty(await _worker.ScanAsync(default));
        await using var db = _factory.CreateDbContext();
        var task = (await new SqliteWorkspaceTaskStore(_factory).QueryTasksAsync(new() { WorkspaceId = "default" })).Single();
        Assert.AreEqual(TaskOrigin.AutomationSchedule, task.Origin);
        Assert.AreEqual("agent-a", task.PreferredAgentId);
        Assert.IsTrue(task.AutoDispatchEnabled && task.AllowAgentFallback);
        Assert.AreEqual(TaskExecutionWindow.Anytime, task.ExecutionWindow);
        Assert.AreEqual(TaskPriority.P1, task.Priority);
        Assert.AreEqual("review", task.TaskType);
        Assert.AreEqual("task:" + (await db.TaskEvents.SingleAsync()).EventId, (await db.EventOutbox.SingleAsync()).EventId);
        var evaluator = new TaskBacklogRefinementEvaluator(_factory, _agents.Object, Options.Create(new TaskAutoDispatchOptions()));
        var decision = (await evaluator.EvaluateAsync("default", 10)).Single();
        Assert.AreEqual("ready_for_auto_dispatch", decision.Code);
        Assert.AreEqual(task.TaskId, decision.TaskId);
        await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkspaceTaskStatus.InProgress));
        for (var i = 1; i <= 2; i++)
        {
            _clock.Now = Due.AddMinutes(5 * i);
            Assert.AreEqual(0, (await _worker.ScanAsync(default)).Single().Write!.Created);
        }
        _signal.Verify(s => s.Notify(), Times.Once);
        var page = await Send(HttpMethod.Get, path + "/runs?limit=1");
        Assert.AreEqual(3, page.GetProperty("total").GetInt32());
        Assert.AreEqual(1, page.GetProperty("items").GetArrayLength());
        Assert.AreEqual("skipped_concurrent", page.GetProperty("items")[0].GetProperty("status").GetString());
        var updated = await Send(HttpMethod.Get, path);
        Assert.AreEqual(Due.AddMinutes(15), updated.GetProperty("nextRunAtUtc").GetDateTimeOffset());
        await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkspaceTaskStatus.Completed));
        _clock.Now = Due.AddMinutes(15);
        Assert.AreEqual(1, (await _worker.ScanAsync(default)).Single().Write!.Created);
        _signal.Verify(s => s.Notify(), Times.Exactly(2));
    }

    [TestMethod]
    public async Task ManualAndScheduled_IndependentCursor_RevisionConflict_ReenableAndDelete()
    {
        var dto = await Send(HttpMethod.Post, Root, TaskBody(catchUp: "run_once"));
        var path = PathFor(dto);
        var manual = await Send(HttpMethod.Post, path + "/trigger-now");
        Assert.AreEqual("manual", manual.GetProperty("triggerMode").GetString());
        Assert.AreEqual("dispatched", manual.GetProperty("status").GetString());
        var again = await Send(HttpMethod.Post, path + "/trigger-now", new { });
        Assert.AreEqual("skipped_concurrent", again.GetProperty("status").GetString());
        var bypass = await Send(HttpMethod.Post, path + "/trigger-now", new { ignoreConcurrency = true });
        Assert.AreNotEqual(manual.GetProperty("taskId").GetString(), bypass.GetProperty("taskId").GetString());
        var current = await Send(HttpMethod.Get, path);
        Assert.AreEqual(Due, current.GetProperty("nextRunAtUtc").GetDateTimeOffset());
        Assert.AreEqual(1, current.GetProperty("revision").GetInt64());
        Assert.AreEqual(bypass.GetProperty("taskId").GetString(), current.GetProperty("lastTaskId").GetString());
        await Send(HttpMethod.Put, path, TaskBody(revision: 1, catchUp: "run_once"));
        var stale = await Send(HttpMethod.Put, path, TaskBody(revision: 1), HttpStatusCode.Conflict);
        Assert.AreEqual("schedule.version_conflict", stale.GetProperty("code").GetString());
        await Send(HttpMethod.Post, path + "/toggle", new { isEnabled = false, expectedRevision = 1 }, HttpStatusCode.Conflict);
        await Send(HttpMethod.Post, path + "/toggle", new { isEnabled = false, expectedRevision = 2 });
        _clock.Now = Due.AddDays(3);
        Assert.IsEmpty(await _worker.ScanAsync(default));
        var enabled = await Send(HttpMethod.Post, path + "/toggle", new { isEnabled = true });
        Assert.AreEqual(_clock.Now.AddMinutes(5), enabled.GetProperty("nextRunAtUtc").GetDateTimeOffset());
        Assert.IsEmpty(await _worker.ScanAsync(default));
        await Send(HttpMethod.Delete, path, expected: HttpStatusCode.NoContent);
        await Send(HttpMethod.Get, path, expected: HttpStatusCode.NotFound);
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual(2, await db.WorkspaceTasks.CountAsync());
    }

    [TestMethod]
    public async Task Runs_PageThroughSameClockManualTriggers_KeepTotalOnEmptyPage()
    {
        var path = PathFor(await Send(HttpMethod.Post, Root, TaskBody(concurrency: "allow")));
        var expected = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var run = await Send(HttpMethod.Post, path + "/trigger-now");
            expected.Insert(0, run.GetProperty("runId").GetGuid());
        }

        for (var offset = 0; offset <= expected.Count; offset++)
        {
            var page = await Send(HttpMethod.Get, $"{path}/runs?limit=1&offset={offset}", actor: "reader");
            Assert.AreEqual(expected.Count, page.GetProperty("total").GetInt32());
            var ids = page.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("runId").GetGuid());
            CollectionAssert.AreEqual(expected.Skip(offset).Take(1).ToArray(), ids.ToArray());
        }
    }

    [TestMethod]
    public async Task InspectionRebinding_RecoversLegacyRunOwnerAndKeepsSystemScheduleReadOnly()
    {
        async Task ConfigureInspection(string workspace)
        {
            var options = Options.Create(new HouseInspectionScheduleOptions
            {
                Enabled = true, WorkspaceId = workspace, Cron = "0 9 * * *", TimeZoneId = "Asia/Shanghai"
            });
            var schedules = new WorkspaceScheduleService(options, PuddingDataPaths.FromRoot(Path.GetTempPath()),
                _clock, _agents.Object, _signal.Object);
            using var worker = new WorkspaceAutomationScheduleWorker(_factory, schedules, _clock,
                NullLogger<WorkspaceAutomationScheduleWorker>.Instance);
            await worker.InitializeAsync(default);
            await worker.ScanAsync(default);
        }

        await ConfigureInspection("default");
        _clock.Now = Due;
        await ConfigureInspection("default");
        var path = $"{Root}/{HouseInspectionSchedule.Id}";
        var original = await Send(HttpMethod.Get, path);
        Assert.AreEqual("inspect_house", original.GetProperty("handler").GetString());
        var task = original.GetProperty("lastTaskId").GetString();
        Assert.IsNotNull(task);
        await Send(HttpMethod.Post, path + "/trigger-now", expected: HttpStatusCode.BadRequest);
        await Send(HttpMethod.Delete, path, expected: HttpStatusCode.BadRequest);

        // Emulate an older database after the host has already moved the configured inspection.
        await ConfigureInspection("other");
        await using var command = _keepAlive.CreateCommand();
        command.CommandText = "ALTER TABLE automation_runs DROP COLUMN workspace_id";
        await command.ExecuteNonQueryAsync();
        await ConfigureInspection("other");
        await Send(HttpMethod.Get, path + "/runs", expected: HttpStatusCode.Forbidden);
        var other = path.Replace("default", "other");
        var moved = await Send(HttpMethod.Get, other);
        Assert.IsNull(moved.GetProperty("lastTaskId").GetString());
        Assert.IsNull(moved.GetProperty("lastRunAtUtc").GetString());
        Assert.AreEqual(0, (await Send(HttpMethod.Get, other + "/runs")).GetProperty("total").GetInt32());

        await ConfigureInspection("default");
        var prior = await Send(HttpMethod.Get, path + "/runs");
        Assert.AreEqual(1, prior.GetProperty("total").GetInt32());
        Assert.AreEqual(task, prior.GetProperty("items")[0].GetProperty("taskId").GetString());
    }

    [TestMethod]
    public async Task WorkspacePermissions_ReaderCanPreviewButCannotMutateOrReadOtherWorkspace()
    {
        var path = PathFor(await Send(HttpMethod.Post, Root, TaskBody()));
        await Send(HttpMethod.Get, Root, actor: "reader");
        await Send(HttpMethod.Get, path, actor: "reader");
        await Send(HttpMethod.Get, path + "/runs", actor: "reader");
        var preview = await Send(HttpMethod.Post, Root + "/preview", new { cronExpression = "0  9 * * *" }, actor: "reader");
        Assert.AreEqual("Asia/Shanghai", preview.GetProperty("timeZoneId").GetString());
        Assert.AreEqual("0 9 * * *", preview.GetProperty("normalizedCron").GetString());
        Assert.AreEqual(3, preview.GetProperty("nextOccurrencesUtc").GetArrayLength());
        Assert.AreEqual(Due, preview.GetProperty("nextOccurrencesUtc")[0].GetDateTimeOffset());
        await Send(HttpMethod.Post, Root, TaskBody(), HttpStatusCode.Forbidden, "reader");
        await Send(HttpMethod.Put, path, TaskBody(revision: 1), HttpStatusCode.Forbidden, "reader");
        await Send(HttpMethod.Post, path + "/toggle", new { isEnabled = false }, HttpStatusCode.Forbidden, "reader");
        await Send(HttpMethod.Post, path + "/trigger-now", new { ignoreConcurrency = true }, HttpStatusCode.Forbidden, "reader");
        await Send(HttpMethod.Delete, path, null, HttpStatusCode.Forbidden, "reader");
        await Send(HttpMethod.Get, Root.Replace("default", "other"), null, HttpStatusCode.Forbidden, "reader");
        var wrong = path.Replace("default", "other");
        await Send(HttpMethod.Get, wrong, null, HttpStatusCode.Forbidden);
        await Send(HttpMethod.Get, wrong + "/runs", null, HttpStatusCode.Forbidden);
        await Send(HttpMethod.Post, wrong + "/trigger-now", null, HttpStatusCode.Forbidden);
        await Send(HttpMethod.Delete, wrong, null, HttpStatusCode.Forbidden);
        Assert.AreEqual(0, (await Send(HttpMethod.Get, path + "/runs")).GetProperty("total").GetInt32());
    }

    [TestMethod]
    [DataRow("* * * * *", "UTC", "schedule.interval_too_short")]
    [DataRow("0,59 0,23 * * *", "UTC", "schedule.interval_too_short")]
    [DataRow("0,59 1,3 * * *", "America/Los_Angeles", "schedule.interval_too_short")]
    [DataRow("0 0 30 2 *", "UTC", "schedule.invalid_cron")]
    [DataRow("bad", "UTC", "schedule.invalid_cron")]
    [DataRow("0 * * * *", "Nowhere/X", "schedule.invalid_timezone")]
    public async Task PreviewAndSave_ReportSameError(string cron, string zone, string code)
    {
        var preview = await Send(HttpMethod.Post, Root + "/preview", new { cronExpression = cron, timeZoneId = zone });
        Assert.IsFalse(preview.GetProperty("valid").GetBoolean());
        Assert.AreEqual(code, preview.GetProperty("errorCode").GetString());
        var error = await Send(HttpMethod.Post, Root, TaskBody(cron, zone), HttpStatusCode.BadRequest);
        Assert.AreEqual(code, error.GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task QuotaAndPolicyGuards_CoverCreateUpdateAndEnable()
    {
        var preview = await Send(HttpMethod.Post, Root + "/preview", new { cronExpression = "*/5 * * * *", count = 90 });
        Assert.AreEqual(10, preview.GetProperty("nextOccurrencesUtc").GetArrayLength());
        Assert.AreEqual(5, preview.GetProperty("minIntervalMinutes").GetInt32());
        foreach (var invalid in new[] { TaskBody(catchUp: "run_all"), TaskBody(agent: "other-agent"),
            TaskBody(concurrency: "wrong") })
        {
            var error = await Send(HttpMethod.Post, Root, invalid, HttpStatusCode.BadRequest);
            Assert.AreEqual("schedule.invalid_target", error.GetProperty("code").GetString());
        }
        var first = PathFor(await Send(HttpMethod.Post, Root, TaskBody()));
        for (var i = 1; i < 50; i++) await Send(HttpMethod.Post, Root, TaskBody());
        var exceeded = await Send(HttpMethod.Post, Root, TaskBody(), HttpStatusCode.BadRequest);
        Assert.AreEqual("schedule.quota_exceeded", exceeded.GetProperty("code").GetString());
        var disabled = PathFor(await Send(HttpMethod.Post, Root, TaskBody(enabled: false)));
        await Send(HttpMethod.Post, disabled + "/toggle", new { isEnabled = true }, HttpStatusCode.BadRequest);
        await Send(HttpMethod.Put, disabled, TaskBody(revision: 1), HttpStatusCode.BadRequest);
        await Send(HttpMethod.Put, first, TaskBody(revision: 1, agent: "other-agent"), HttpStatusCode.BadRequest);
        await Send(HttpMethod.Put, first, TaskBody(revision: 1));
        await Send(HttpMethod.Post, Root.Replace("default", "other"), TaskBody());
        await Send(HttpMethod.Delete, first, expected: HttpStatusCode.NoContent);
        await Send(HttpMethod.Post, disabled + "/toggle", new { isEnabled = true });
    }

    [TestMethod]
    public async Task AllowAndRunOnce_DispatchOneMissedFireDespiteActiveTask()
    {
        var path = PathFor(await Send(HttpMethod.Post, Root, TaskBody(concurrency: "allow", catchUp: "run_once")));
        await Send(HttpMethod.Post, path + "/trigger-now");
        _clock.Now = Due.AddDays(2).AddMinutes(3);
        var result = (await _worker.ScanAsync(default)).Single();
        Assert.AreEqual(1, result.Write!.Created);
        Assert.IsEmpty(await _worker.ScanAsync(default));
        var page = await Send(HttpMethod.Get, path + "/runs");
        Assert.AreEqual(2, page.GetProperty("total").GetInt32());
        Assert.AreEqual(Due, page.GetProperty("items")[0].GetProperty("scheduledFireTimeUtc").GetDateTimeOffset());
    }

    [TestMethod]
    public async Task FrozenWorkspaceAndRemovedAgent_AreAuditedWithoutDispatch()
    {
        var path = PathFor(await Send(HttpMethod.Post, Root, TaskBody(agent: "agent-a")));
        await using var db = _factory.CreateDbContext();
        await db.Workspaces.ExecuteUpdateAsync(w => w.SetProperty(x => x.IsFrozen, true));
        _clock.Now = Due;
        Assert.IsNull((await _worker.ScanAsync(default)).Single().Error);
        Assert.AreEqual("skipped_workspace_unavailable", (await Send(HttpMethod.Get, path)).GetProperty("lastRunStatus").GetString());
        await db.Workspaces.ExecuteUpdateAsync(w => w.SetProperty(x => x.IsFrozen, false));
        _agents.Setup(a => a.ListAgentsAsync("default", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var failed = await Send(HttpMethod.Post, path + "/trigger-now");
        Assert.AreEqual("failed", failed.GetProperty("status").GetString());
        Assert.IsFalse(await db.WorkspaceTasks.AnyAsync());
        _signal.Verify(s => s.Notify(), Times.Never);
    }

    [TestMethod]
    public async Task Workflow_UsesWorkspaceGraphAndInput_RecordsNodes_BlocksActiveRun()
    {
        var pipeline = new SqliteTaskPipelineService(_factory, Mock.Of<IWorkspaceIsolationManager>(),
            Mock.Of<ITaskPipelineNodeAgentRunner>(), NullLogger<SqliteTaskPipelineService>.Instance);
        await pipeline.SaveDefinitionFromDslAsync(new()
        {
            WorkspaceId = "default", Language = "json",
            Source = """
                {"graphId":"weekly","title":"Reports","defaultIsolation":{"mode":"directoryWeakIsolation"},
                 "nodes":[{"nodeId":"collect","title":"Collect","kind":"tool","componentType":"builtin.task.intake",
                 "completionGate":{"l1Checks":[{"checkId":"intake","kind":"requiredArtifactsExist","requiredPaths":["intake.json"]}]}}]}
                """
        });
        var body = new { name = "周报", cronExpression = "*/5 * * * *", handler = "workspace_workflow",
            payload = new { graphId = "weekly", inputJson = """{"scope":"week"}""", titleTemplate = "{{scheduleName}} {{fireTimeLocal}}" } };
        await Send(HttpMethod.Post, Root.Replace("default", "other"), body, HttpStatusCode.BadRequest);
        var path = PathFor(await Send(HttpMethod.Post, Root, body));
        var manual = await Send(HttpMethod.Post, path + "/trigger-now");
        var id = manual.GetProperty("workflowRunId").GetString()!;
        var run = await pipeline.GetRunAsync(id);
        Assert.IsNotNull(run);
        Assert.AreEqual("default", run.WorkspaceId);
        Assert.AreEqual("周报 2026-12-25 08:59", run.Title);
        StringAssert.Contains(run.InputPayloadJson!, "week");
        Assert.HasCount(1, run.Nodes);
        _clock.Now = Due;
        Assert.AreEqual(0, (await _worker.ScanAsync(default)).Single().Write!.Created);
        Assert.AreEqual("skipped_concurrent", (await Send(HttpMethod.Get, path)).GetProperty("lastRunStatus").GetString());
        await pipeline.CancelRunAsync(id);
        _clock.Now = Due.AddMinutes(5);
        Assert.AreEqual(1, (await _worker.ScanAsync(default)).Single().Write!.Created);
        var history = (await Send(HttpMethod.Get, path + "/runs")).GetProperty("items");
        Assert.AreEqual(3, history.GetArrayLength());
        Assert.AreEqual("scheduled", history[0].GetProperty("triggerMode").GetString());
        Assert.AreNotEqual(id, history[0].GetProperty("workflowRunId").GetString());
        await using var command = _keepAlive.CreateCommand();
        command.CommandText = "DELETE FROM pipeline_definitions WHERE workspace_id = 'default'";
        await command.ExecuteNonQueryAsync();
        var failed = await Send(HttpMethod.Post, path + "/trigger-now", new { ignoreConcurrency = true });
        Assert.AreEqual("failed", failed.GetProperty("status").GetString());
    }
}
