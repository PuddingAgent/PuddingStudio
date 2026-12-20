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
