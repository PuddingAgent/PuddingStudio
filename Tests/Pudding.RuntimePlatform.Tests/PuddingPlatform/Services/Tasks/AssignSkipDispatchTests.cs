using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class AssignSkipDispatchTests
{
    private const string WorkspaceId = "ws-skip-dispatch";

    private string _testRoot = null!;
    private PlatformDbContextFactory _dbFactory = null!;
    private SqliteWorkspaceTaskStore _store = null!;
    private TaskCommandService _commands = null!;
    private WorkspaceTaskAdminService _admin = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _testRoot = Path.Combine(
            Path.GetTempPath(),
            "PuddingAgent",
            "assign-skip-dispatch-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_testRoot, "platform.db")};Default Timeout=10")
            .Options;
        _dbFactory = new PlatformDbContextFactory(options);
        await using var db = await _dbFactory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await PuddingPlatform.Services.Pipelines.TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);

        _store = new SqliteWorkspaceTaskStore(_dbFactory);
        _commands = new TaskCommandService(_store, _dbFactory);
        _admin = new WorkspaceTaskAdminService(_dbFactory);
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
    public async Task Assign_SkipDispatch_FromBacklog_SetsAssignedWithWorktreeAndNoOutbox()
    {
        var task = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId,
            Title = "Direct handoff card",
        });
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, task.Status);

        var worktree = Path.Combine(_testRoot, "wt-backend");
        Directory.CreateDirectory(worktree);

        var result = await _admin.ApplyCommandAsync(new TaskAdminCommandRequest
        {
            WorkspaceId = WorkspaceId,
            TaskId = task.TaskId,
            Command = "assign",
            ExpectedVersion = task.Version,
            AgentId = "agent-codex",
            SkipDispatch = true,
            Worktree = worktree,
            Branch = "feat/direct-assign",
            ActorId = "agent-lead",
        });

        Assert.AreEqual("Assigned", result.Task.Status);
        Assert.AreEqual("agent-codex", result.Task.PreferredAgentId);
        Assert.IsNotNull(result.Task.ActiveAssignmentId);

        await using var db = await _dbFactory.CreateDbContextAsync();
        Assert.AreEqual(0, await db.TaskDispatchOutbox.CountAsync(o => o.TaskId == task.TaskId));

        var attempt = await db.TaskAssignmentAttempts.SingleAsync(a => a.AttemptId == result.Task.ActiveAssignmentId);
        Assert.AreEqual(AssignmentAttemptStatus.Assigned, attempt.Status);
        Assert.AreEqual("agent-codex", attempt.AgentId);

        var binding = await db.TaskExecutionBindings.SingleAsync(b => b.AssignmentId == result.Task.ActiveAssignmentId);
        Assert.AreEqual("feat/direct-assign", binding.Branch);
        Assert.AreEqual(Path.GetFullPath(worktree), binding.Worktree);

        var lastEvent = await db.TaskEvents.Where(e => e.TaskId == task.TaskId).OrderBy(e => e.Sequence).LastAsync();
        Assert.AreEqual(TaskEventType.TaskAssigned, lastEvent.EventType);
    }

    [TestMethod]
    public async Task Assign_SkipDispatch_InvalidOnNonAssignOrPartialWorktree_ThrowsPolicyInvalid()
    {
        var task = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId,
            Title = "Validation card",
        });

        var nonAssign = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _commands.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Cancel, task.Version,
                reason: "nope", skipDispatch: true));
        Assert.AreEqual(TaskErrorCode.PolicyInvalid, nonAssign.ErrorCode);

        var partial = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _commands.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Assign, task.Version,
                agentId: "agent-codex", skipDispatch: true, worktree: _testRoot, branch: null));
        Assert.AreEqual(TaskErrorCode.PolicyInvalid, partial.ErrorCode);
    }
}
