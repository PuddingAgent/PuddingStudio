using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.TaskTools;

namespace PuddingPlatformTests.Services.Tasks;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class ManageTasksToolStopExecutionTests
{
    private const string Workspace = "ws-stop";
    private const int RunningVersion = 7;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly RecordingControls _controls = new();
    private PlatformDbContextFactory _factory = null!;
    private ServiceProvider _services = null!;
    private ManageTasksTool _tool = null!;
    private string _id = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _factory = new PlatformDbContextFactory(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(_connection).Options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);

        _services = new ServiceCollection()
            .AddOptions()
            .AddSingleton<IDbContextFactory<PlatformDbContext>>(_factory)
            .AddScoped<ITaskStore, SqliteWorkspaceTaskStore>()
            .AddScoped<TaskCommandService>()
            .AddSingleton<IExecutionControlService>(_controls)
            .AddSingleton<IWorkspaceTaskAdminService, WorkspaceTaskAdminService>()
            .BuildServiceProvider(validateScopes: true);
        var admin = _services.GetRequiredService<IWorkspaceTaskAdminService>();
        _tool = new ManageTasksTool(admin, Options.Create(new WorkspaceTaskFeatureOptions { Enabled = true }),
            NullLogger<ManageTasksTool>.Instance, new PuddingRuntimeTests.Tools.TestTaskGrant());
        _id = (await admin.CreateTaskAsync(new TaskAdminCreateRequest { WorkspaceId = Workspace, Title = "停止执行" })).Task.TaskId;
    }

    [TestCleanup]
    public async Task CleanupAsync()
    {
        if (_services != null) await _services.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [TestMethod]
    public async Task DirectSubmission_NoPolicy_ShowsHintAndClosesOnlyAfterTheTurnEnds()
    {
        var admin = _services.GetRequiredService<IWorkspaceTaskAdminService>();
        var card = await admin.CreateTaskAsync(new()
            { WorkspaceId = Workspace, Title = "直派交付", AcceptanceCriteria = "测试通过" });
        _id = card.Task.TaskId;
        var assigned = await admin.ApplyCommandAsync(new()
        {
            WorkspaceId = Workspace, TaskId = _id, ActorId = "manager", AgentId = "worker",
            Command = "assign", SkipDispatch = true, ExpectedVersion = card.Task.Version
        });
        var peer = new TaskAgentCommandService(_factory, new ManualAlwaysAllowFence());
        var claimed = await peer.ClaimPeerAsync(Workspace, "worker", _id, assigned.Task.Version,
            "session", "run", null, null, default);
        Assert.IsNotNull(claimed);
        var post = await new TaskDiscussionService(_factory).PostAsAgentAsync(Workspace, _id, "worker",
            new("交付说明", Deliverable: true), default);
        var submitted = await peer.SubmitVerificationPeerAsync(Workspace, "worker", _id, claimed.Version,
            "session", "run", assigned.Task.ActiveAssignmentId, "交付完成", post.CommentId, null);
        Assert.IsNotNull(submitted?.GateRunId);
        var detail = await RunAsync("get");
        StringAssert.Contains(detail.GetProperty("verification_hint").GetString(), "尚未配置自动验收规则");
        await RunAsync("close", claimed.Version, "task.state_conflict");

        await using var db = await _factory.CreateDbContextAsync();
        var end = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.ChatExecutionCommands.Add(new() { WorkspaceId = Workspace, AgentInstanceId = "worker",
            CommandId = "command", SessionId = "session", TurnId = "turn", Status = "succeeded", CompletedAt = end });
        db.ExecutionRuns.Add(new() { RunId = "run", CommandId = "command", ConversationId = "session",
            TurnId = "turn", Attempt = 1, Status = "succeeded", CompletedAt = end });
        await db.SaveChangesAsync();
        var closed = await RunAsync("close", claimed.Version);
        Assert.AreEqual("Closed", closed.GetProperty("status").GetString());
        Assert.AreEqual(claimed.Version + 1, closed.GetProperty("version").GetInt32());
        Assert.IsNull(_controls.Last);
        Assert.IsFalse(await db.TaskEvents.AnyAsync(e => e.TaskId == _id &&
            (e.EventType == TaskEventType.TaskBlocked || e.EventType == TaskEventType.TaskCompleted)));
    }

    [TestMethod]
    public async Task StopExecution_ReleasesAssignment_ThenAllowsExplicitClose()
    {
        await StartAsync();
        var blocked = await RunAsync("close", RunningVersion, "task.state_conflict");
        StringAssert.Contains(blocked.GetProperty("message").GetString(), "请先停止执行");

        var stopped = await RunAsync("stop_execution");
        Assert.AreEqual("Blocked", stopped.GetProperty("status").GetString());
        Assert.AreEqual("execution_stopped", stopped.GetProperty("blocker_kind").GetString());
        Assert.AreEqual("manager", stopped.GetProperty("updated_by").GetString());
        Assert.AreEqual(RunningVersion + 1, stopped.GetProperty("version").GetInt32());

        await using var db = await _factory.CreateDbContextAsync();
        var task = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
        Assert.IsNull(task.ActiveAssignmentId);
        Assert.AreEqual(WorkspaceTaskStatus.Blocked, task.Status);
        var attempt = await db.TaskAssignmentAttempts.SingleAsync();
        Assert.AreEqual(AssignmentAttemptStatus.Cancelled, attempt.Status);
        Assert.IsNotNull(attempt.ReleasedAtUtc);

        var closed = await RunAsync("close", stopped.GetProperty("version").GetInt32());
        Assert.AreEqual("Closed", closed.GetProperty("status").GetString());
        Assert.AreEqual(RunningVersion + 2, closed.GetProperty("version").GetInt32());
        Assert.IsNull((await db.WorkspaceTasks.AsNoTracking().SingleAsync()).CompletedAtUtc);
    }

    [TestMethod]
    public async Task StopExecution_IdleTask_ReturnsStateConflict()
    {
        var error = await RunAsync("stop_execution", 1, "task.state_conflict");
        StringAssert.Contains(error.GetProperty("message").GetString(), "没有需要停止的执行");
        await using var db = await _factory.CreateDbContextAsync();
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, (await db.WorkspaceTasks.SingleAsync()).Status);
    }

    [TestMethod]
    public async Task StopExecution_ChecksVersionBeforeCancel_AndWaitsForExitBeforeRelease()
    {
        await StartAsync(live: true);
        var stale = await RunAsync("stop_execution", RunningVersion - 1, "task.version_conflict");
        Assert.AreEqual(RunningVersion, stale.GetProperty("current_version").GetInt32());
        Assert.IsNull(_controls.Last);

        var pending = await RunAsync("stop_execution", RunningVersion, "task.state_conflict");
        StringAssert.Contains(pending.GetProperty("message").GetString(), "无法确认退出");
        Assert.AreEqual(ControlMessageKind.CancelRequested, _controls.Last?.Kind);
        Assert.AreEqual("session", _controls.Last?.ConversationId);
        Assert.AreEqual("turn", _controls.Last?.TurnId);
        Assert.AreEqual("manager", _controls.Last?.SourceUserId);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.AreEqual("attempt", (await db.WorkspaceTasks.SingleAsync()).ActiveAssignmentId);
        Assert.IsNull((await db.TaskAssignmentAttempts.SingleAsync()).ReleasedAtUtc);
    }

    private async Task StartAsync(bool live = false)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var task = await db.WorkspaceTasks.SingleAsync();
        task.Status = WorkspaceTaskStatus.InProgress;
        task.Version = RunningVersion;
        task.ActiveAssignmentId = "attempt";
        db.TaskAssignmentAttempts.Add(new TaskAssignmentAttemptEntity
        {
            TaskId = _id, WorkspaceId = Workspace, AttemptId = "attempt", AgentId = "worker",
            AttemptNumber = 1, Status = AssignmentAttemptStatus.InProgress,
            CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow,
        });
        if (live)
        {
            db.TaskExecutionBindings.Add(new TaskExecutionBindingEntity
            {
                TaskId = _id, AssignmentId = "attempt", DeliveryId = "delivery", ExecutionId = "command",
                SessionId = "session", BoundAtUtc = DateTimeOffset.UtcNow, StartedAtUtc = DateTimeOffset.UtcNow,
            });
            db.ChatExecutionCommands.Add(new ChatExecutionCommandEntity
            {
                WorkspaceId = Workspace, AgentInstanceId = "worker", CommandId = "command",
                SessionId = "session", TurnId = "turn", Status = "running",
            });
        }
        await db.SaveChangesAsync();
    }

    private async Task<JsonElement> RunAsync(string action, int? version = null, string? errorCode = null)
    {
        var result = await _tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = Guid.NewGuid().ToString("N"),
            Context = new ToolExecutionContext { WorkspaceId = Workspace, AgentInstanceId = "manager", SessionId = "admin-session" },
            ArgumentsJson = JsonSerializer.Serialize(new
            {
                action, task_id = _id, expected_version = version, reason = action == "close" ? "已交付" : null,
            }),
        });
        Assert.AreEqual(errorCode == null, result.Success, result.Error);
        using var json = JsonDocument.Parse(result.Success ? result.Output! : result.Error!);
        if (result.Success && action == "get") return json.RootElement.Clone();
        if (errorCode == null) return json.RootElement.GetProperty("task").Clone();
        var error = json.RootElement.GetProperty("error");
        Assert.AreEqual(errorCode, error.GetProperty("code").GetString(), result.Error);
        return error.Clone();
    }

    private sealed class RecordingControls : IExecutionControlService
    {
        public ExecutionControlCommand? Last { get; private set; }

        public Task<ControlReceipt> SubmitAsync(ExecutionControlCommand command, CancellationToken ct)
        {
            Last = command;
            return Task.FromResult(new ControlReceipt("cancel", 1, 1));
        }
    }
}
