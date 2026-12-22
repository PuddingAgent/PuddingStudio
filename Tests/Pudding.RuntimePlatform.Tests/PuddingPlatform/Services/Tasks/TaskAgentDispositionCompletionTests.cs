using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>执行者自行交工不得制造验收事实或提前释放执行所有权。</summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class TaskAgentDispositionCompletionTests
{
    private const string WorkspaceId = "ws-1";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-01T08:00:00Z");

    private string _testRoot = null!;
    private PlatformDbContextFactory _dbFactory = null!;
    private TaskAgentCommandService _service = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _testRoot = Path.Combine(
            Path.GetTempPath(),
            "PuddingAgent",
            "disposition-completion-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_testRoot, "platform.db")};Default Timeout=10")
            .Options;
        _dbFactory = new PlatformDbContextFactory(options);
        await using var db = await _dbFactory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);

        _service = new TaskAgentCommandService(_dbFactory, new ManualAlwaysAllowFence());
    }

    [TestCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false, "agent_requested")]
    [DataRow(true, "needs_input")]
    public async Task Inbox_OnlyExplicitQuestionsRequestHumanInput(bool question, string kind)
    {
        await SeedAsync(false);
        await _service.ApplyDispositionAsync(new TaskAgentUpdateRequest
        {
            WorkspaceId = WorkspaceId, TaskId = "task-1", AssignmentId = "assignment-1",
            ExpectedVersion = 1, AgentId = "agent-1", Disposition = "blocked",
            Reason = "等待收件人名单", NeedsUserInput = question
        });
        await using var db = await _dbFactory.CreateDbContextAsync();
        var task = await db.WorkspaceTasks.SingleAsync();
        Assert.AreEqual(kind, task.BlockerKind);
        Assert.AreEqual("等待收件人名单", task.BlockerReason);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CompletedDisposition_CannotBypassGateOrReleaseOwnership(bool reserved)
    {
        await SeedAsync(reserved);
        var error = await Assert.ThrowsAsync<TaskStoreException>(() => _service.ApplyDispositionAsync(new TaskAgentUpdateRequest
        {
            WorkspaceId = WorkspaceId, TaskId = "task-1", AssignmentId = "assignment-1",
            ExpectedVersion = 1, AgentId = "agent-1", Disposition = "completed"
        }));
        Assert.AreEqual(TaskErrorCode.CompletionRequiresGate, error.ErrorCode);
        await using var db = await _dbFactory.CreateDbContextAsync();
        var task = await db.WorkspaceTasks.SingleAsync();
        Assert.AreEqual(WorkspaceTaskStatus.InProgress, task.Status);
        Assert.AreEqual("assignment-1", task.ActiveAssignmentId);
        Assert.IsNull(task.CompletedAtUtc);
        Assert.IsNull((await db.TaskAssignmentAttempts.SingleAsync()).ReleasedAtUtc);
        Assert.IsFalse(await db.TaskEvents.AnyAsync(e => e.EventType == TaskEventType.TaskCompleted));
        if (reserved) Assert.AreEqual("active", (await db.AgentExecutionReservations.SingleAsync()).Status);
    }

    [TestMethod]
    public async Task GetAsync_MapsWorkItemFieldsFromEntity()
    {
        await SeedAsync(false);
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            var entity = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == "task-1");
            entity.WorkItemKind = "defect";
            entity.ModuleId = "mod-1";
            entity.MilestoneId = "ms-1";
            entity.Resolution = "converted";
            entity.ConvertedToTaskId = "task-target";
            entity.DefectSeverity = "critical";
            await db.SaveChangesAsync();
        }

        var result = await _service.GetAsync(WorkspaceId, "task-1", "agent-1", eventsLimit: 10);
        Assert.IsNotNull(result);
        Assert.AreEqual("defect", result.Task.WorkItemKind);
        Assert.AreEqual("mod-1", result.Task.ModuleId);
        Assert.AreEqual("ms-1", result.Task.MilestoneId);
        Assert.AreEqual("converted", result.Task.Resolution);
        Assert.AreEqual("task-target", result.Task.ConvertedToTaskId);
        Assert.AreEqual("critical", result.Task.DefectSeverity);
    }

    [TestMethod]
    public async Task CompletedDisposition_QueuesOnceForOwnedDeliveryAndPreservesAssignment()
    {
        await SeedAsync();
        await using var db = await _dbFactory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE workspace_tasks SET acceptance_criteria='报告存在'");
        var request = new TaskAgentUpdateRequest
        {
            WorkspaceId = WorkspaceId, TaskId = "task-1", AssignmentId = "assignment-1", ExpectedVersion = 1,
            AgentId = "agent-1", ExecutionId = "run-1", Disposition = "completed", ResultSummary = "交付 v1"
        };
        var denied = await Assert.ThrowsAsync<TaskStoreException>(() =>
            _service.ApplyDispositionAsync(request with { AgentId = "stranger" }));
        Assert.AreEqual(TaskErrorCode.AssignmentStale, denied.ErrorCode);
        var first = await _service.ApplyDispositionAsync(request);
        Assert.AreEqual("verification_queued", first.Event);
        Assert.AreEqual("InProgress", first.Status);
        Assert.IsNotNull(first.GateRunId);
        Assert.AreEqual(first.GateRunId, (await _service.ApplyDispositionAsync(request)).GateRunId);
        var progress = await _service.ApplyDispositionAsync(request with { Disposition = "progress", ProgressPercent = 90 });
        Assert.AreEqual(2, progress.Version);
        request = request with { ExpectedVersion = progress.Version };
        Assert.AreEqual(first.GateRunId, (await _service.ApplyDispositionAsync(request)).GateRunId);
        var next = await _service.ApplyDispositionAsync(request with { ResultSummary = "交付 v2" });
        Assert.AreNotEqual(first.GateRunId, next.GateRunId);
        Assert.AreEqual(first.DeliveryRevision + 1, next.DeliveryRevision);
        Assert.AreEqual("assignment-1", (await db.WorkspaceTasks.SingleAsync()).ActiveAssignmentId);
        Assert.IsNull((await db.TaskAssignmentAttempts.SingleAsync()).ReleasedAtUtc);
        Assert.AreEqual("active", (await db.AgentExecutionReservations.SingleAsync()).Status);
        Assert.IsFalse(await db.TaskEvents.AnyAsync(e => e.EventType == TaskEventType.TaskCompleted));
    }

    [TestMethod]
    public async Task GateResults_AreImmutableAndRejectOldLeasesOrChangedWriteScope()
    {
        await SeedAsync();
        await using var db = await _dbFactory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE workspace_tasks SET acceptance_criteria='报告存在'");
        var request = new TaskAgentUpdateRequest
        {
            WorkspaceId = WorkspaceId, TaskId = "task-1", AssignmentId = "assignment-1", ExpectedVersion = 1,
            AgentId = "agent-1", ExecutionId = "run-1", Disposition = "completed", ResultSummary = "交付"
        };
        var run = await _service.ApplyDispositionAsync(request);
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE gate_runs SET status='running',lease_owner='worker',lease_generation=2,lease_until_utc=datetime('now','+1 hour');
            """);
        Assert.AreEqual(run.GateRunId, (await _service.ApplyDispositionAsync(request)).GateRunId);
        Task<int> Write(int generation) => db.Database.ExecuteSqlAsync($"""
            INSERT INTO gate_check_results(gate_run_id,check_id,attempt,lease_generation,status,evidence_json,created_at_utc)
            VALUES({run.GateRunId},'criterion-1',1,{generation},'passed','["report"]',datetime('now'))
            """);
        await Assert.ThrowsAsync<SqliteException>(() => Write(1));
        Assert.AreEqual(1, await Write(2));
        await Assert.ThrowsAsync<SqliteException>(() => Write(2));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
            "UPDATE gate_check_results SET status='failed'"));
        await db.Database.ExecuteSqlRawAsync("UPDATE task_execution_bindings SET branch='fix/change'");
        var replacement = await _service.ApplyDispositionAsync(request);
        Assert.AreNotEqual(run.GateRunId, replacement.GateRunId);
        Assert.AreEqual(run.DeliveryRevision + 1, replacement.DeliveryRevision);
        Assert.AreEqual("superseded", await db.Database.SqlQuery<string>(
            $"SELECT status AS Value FROM gate_runs WHERE gate_run_id={run.GateRunId}").SingleAsync());
    }

    // ── infrastructure ──────────────────────────────────────

    private async Task SeedAsync(bool withReservation = true)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        db.WorkspaceTasks.Add(new WorkspaceTaskEntity
        {
            TaskId = "task-1",
            WorkspaceId = WorkspaceId,
            Title = "completion wiring task",
            Description = "completion wiring task",
            Status = WorkspaceTaskStatus.InProgress,
            Priority = TaskPriority.P1,
            ExecutionWindow = TaskExecutionWindow.Anytime,
            ActiveAssignmentId = "assignment-1",
            Version = 1,
            CreatedAtUtc = Now.AddMinutes(-60),
            UpdatedAtUtc = Now.AddMinutes(-60),
        });
        db.TaskAssignmentAttempts.Add(new TaskAssignmentAttemptEntity
        {
            AttemptId = "assignment-1",
            TaskId = "task-1",
            WorkspaceId = WorkspaceId,
            AgentId = "agent-1",
            AttemptNumber = 1,
            Status = AssignmentAttemptStatus.InProgress,
            CreatedAtUtc = Now.AddMinutes(-60),
            UpdatedAtUtc = Now.AddMinutes(-60),
            ActiveAtUtc = Now.AddMinutes(-60),
        });
        db.TaskExecutionBindings.Add(new TaskExecutionBindingEntity
        {
            TaskId = "task-1",
            AssignmentId = "assignment-1",
            DeliveryId = "delivery-1",
            ExecutionId = "run-1",
            SessionId = null,
            BoundAtUtc = Now.AddMinutes(-60),
        });
        if (withReservation)
        {
            db.AgentExecutionReservations.Add(new AgentExecutionReservationEntity
            {
                ReservationId = "reservation-1",
                WorkspaceId = WorkspaceId,
                AgentId = "agent-1",
                TaskId = "task-1",
                GoalRunId = "goal-1",
                OwnerId = "scheduler",
                Status = "active",
                LeaseUntilUtc = Now.AddHours(1),
                CreatedAtUtc = Now.AddMinutes(-60),
                UpdatedAtUtc = Now.AddMinutes(-60),
            });
        }

        await db.SaveChangesAsync();
    }
}
