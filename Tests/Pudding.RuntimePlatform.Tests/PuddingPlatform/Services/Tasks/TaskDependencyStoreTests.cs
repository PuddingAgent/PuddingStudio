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
public sealed class TaskDependencyStoreTests
{
    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private TaskDependencyStore _store = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-dependency-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        db.WorkspaceTasks.AddRange(
            Task("a", WorkspaceTaskStatus.Ready),
            Task("b", WorkspaceTaskStatus.Ready),
            Task("c", WorkspaceTaskStatus.Ready));
        await db.SaveChangesAsync();
        _store = new TaskDependencyStore(_factory, TimeProvider.System);
    }

    [TestCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public async Task UnfinishedPredecessorMakesSuccessorWait()
    {
        await _store.AddAsync("ws", "a", "b");

        var evaluation = await _store.EvaluateAsync("ws", "b");

        Assert.AreEqual(TaskDependencyEvaluationState.Waiting, evaluation.State);
        CollectionAssert.AreEqual(new[] { "a" }, evaluation.WaitingOnTaskIds.ToArray());
    }

    [TestMethod]
    public async Task CompletedPredecessorMakesSuccessorEligible()
    {
        await _store.AddAsync("ws", "a", "b");
        var verified = await VerifiedTaskFixture.CompleteAsync(_factory, "a");
        Assert.AreEqual(TaskDependencyEvaluationState.Satisfied, (await _store.EvaluateAsync("ws", "b")).State);
        var service = new TaskCommandService(new SqliteWorkspaceTaskStore(_factory), _factory);
        await service.ApplyCommandAsync("ws", "a", TaskCommand.Archive, verified.Version);

        var evaluation = await _store.EvaluateAsync("ws", "b");

        Assert.AreEqual(TaskDependencyEvaluationState.Satisfied, evaluation.State);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE task_acceptance_evidence SET revoked=1");
        Assert.AreEqual(TaskDependencyEvaluationState.Broken, (await _store.EvaluateAsync("ws", "b")).State);
    }

    [TestMethod]
    public async Task CompletedWithoutLegacyReceipt_UnlocksAfterBootstrap()
    {
        await _store.AddAsync("ws", "a", "b");
        await using var db = await _factory.CreateDbContextAsync();
        await db.WorkspaceTasks.Where(t => t.TaskId == "a").ExecuteUpdateAsync(
            update => update.SetProperty(t => t.Status, WorkspaceTaskStatus.Completed));
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var task = await new SqliteWorkspaceTaskStore(_factory).GetTaskAsync("ws", "a");
        Assert.AreEqual(WorkspaceTaskStatus.Completed, task!.Status);
        Assert.IsTrue(task.HistoricalUnverified);
        Assert.AreEqual(TaskDependencyEvaluationState.Satisfied, (await _store.EvaluateAsync("ws", "b")).State);
    }

    [TestMethod]
    public async Task FailedPredecessorIsBroken_NotAnInfiniteWait()
    {
        await _store.AddAsync("ws", "a", "b");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.WorkspaceTasks.Where(item => item.TaskId == "a")
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, WorkspaceTaskStatus.Failed));
        }

        var evaluation = await _store.EvaluateAsync("ws", "b");

        Assert.AreEqual(TaskDependencyEvaluationState.Broken, evaluation.State);
        CollectionAssert.AreEqual(new[] { "a" }, evaluation.BrokenByTaskIds.ToArray());
    }

    [TestMethod]
    public async Task AddRejectsDependencyCycle()
    {
        await _store.AddAsync("ws", "a", "b");
        await _store.AddAsync("ws", "b", "c");

        var error = await Assert.ThrowsExactlyAsync<TaskStoreException>(
            () => _store.AddAsync("ws", "c", "a"));

        Assert.AreEqual(TaskErrorCode.TaskDependencyCycle, error.ErrorCode);
        CollectionAssert.AreEqual(new[] { "c", "a", "b", "c" }, error.CyclePath);
    }

    [TestMethod]
    public async Task EvaluateMissingTaskFailsClosed()
    {
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.EvaluateAsync("ws", "missing"));

        Assert.AreEqual("task_dependency_task_not_found", error.Message);
    }

    [TestMethod]
    public async Task Replace_IsAtomicVersionedAndClearable()
    {
        var result = await _store.ReplacePredecessorsAsync("ws", "b", ["a", "a"], true, expectedVersion: 1);
        Assert.AreEqual(2, result.Version);
        Assert.IsTrue(result.Dependencies.Single().AllowEarlyResearch);
        Assert.AreEqual("on_completed", result.Dependencies.Single().Condition);
        await _store.AddAsync("ws", "b", "c");
        var cycle = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _store.ReplacePredecessorsAsync("ws", "b", ["c"], expectedVersion: 2));
        CollectionAssert.AreEqual(new[] { "c", "b", "c" }, cycle.CyclePath);
        var stale = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _store.ReplacePredecessorsAsync("ws", "b", [], expectedVersion: 1));
        Assert.AreEqual(TaskErrorCode.TaskVersionConflict, stale.ErrorCode);
        Assert.AreEqual("a", (await _store.EvaluateAsync("ws", "b")).WaitingOnTaskIds.Single());
        result = await _store.ReplacePredecessorsAsync("ws", "b", [], expectedVersion: 2);
        Assert.AreEqual("b", result.UnlockedTaskIds.Single());
        Assert.AreEqual("c", (await _store.ListWorkspaceDependenciesAsync("ws")).Single().SuccessorTaskId);
        Assert.IsEmpty(await _store.ListWorkspaceDependenciesAsync("foreign"));
    }

    [TestMethod]
    public async Task BootstrapUpgradesExistingDependenciesTwice()
    {
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE task_dependencies DROP COLUMN condition_expr;
            ALTER TABLE task_dependencies DROP COLUMN allow_early_research;
            ALTER TABLE workspace_tasks DROP COLUMN parallel_group;
            INSERT INTO task_dependencies VALUES ('d','ws','a','b','finish_to_start','2026-01-01 00:00:00+00:00');
            """);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var edge = (await _store.ListWorkspaceDependenciesAsync("ws")).Single();
        Assert.IsFalse(edge.AllowEarlyResearch);
        Assert.AreEqual("on_completed", edge.Condition);
        Assert.IsNull((await db.WorkspaceTasks.FirstAsync()).ParallelGroup);
    }

    private static WorkspaceTaskEntity Task(string id, WorkspaceTaskStatus status) => new()
    {
        TaskId = id,
        WorkspaceId = "ws",
        Title = id,
        Status = status,
        Priority = TaskPriority.P3,
        ExecutionWindow = TaskExecutionWindow.Anytime,
        SortOrder = 0,
        Version = 1,
        CreatedAtUtc = DateTimeOffset.UtcNow,
        UpdatedAtUtc = DateTimeOffset.UtcNow,
    };
}
