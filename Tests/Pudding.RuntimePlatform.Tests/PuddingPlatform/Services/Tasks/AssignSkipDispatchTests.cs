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
        db.Workspaces.Add(new() { WorkspaceId = WorkspaceId, Team = new TeamEntity { TeamId = "team" } });
        db.AppUsers.Add(new() { UserId = "manager", Username = "manager", Email = "manager", UserType = UserType.Admin });
        await db.SaveChangesAsync();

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
    [DataRow(WorkItemKind.Defect, "pending_triage")]
    [DataRow(WorkItemKind.Requirement, "need_info")]
    [DataRow(WorkItemKind.Issue, "accepted")]
    [DataRow(WorkItemKind.Task, "rejected")]
    public async Task TriageBlocksDirectManagementAndClaim(WorkItemKind kind, string state)
    {
        var card = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId, Title = "feedback", WorkItemKind = kind, TriageState = state
        });
        var denied = await Assert.ThrowsExactlyAsync<TaskStoreException>(() => _admin.ApplyCommandAsync(new TaskAdminCommandRequest
        {
            WorkspaceId = WorkspaceId, TaskId = card.TaskId, Command = "assign", ExpectedVersion = card.Version,
            ActorId = "manager", AgentId = "worker", SkipDispatch = true
        }));
        Assert.AreEqual(TaskErrorCode.TaskTriageRequired, denied.ErrorCode);
        var stages = new TaskStageService(_dbFactory, null!, null!);
        var stage = await Assert.ThrowsExactlyAsync<StageException>(() => stages.BindAsync(WorkspaceId,
            card.TaskId, new("manager", true), new() { ExpectedTaskVersion = card.Version }, true, default));
        Assert.AreEqual(409, stage.Status);
        Assert.AreEqual("task.triage_required", stage.Code);
        var scheduler = new PuddingPlatform.Controllers.Api.TaskSchedulingController(null!, null!, null!, null!, _store);
        var scan = await scheduler.EvaluateAutoDispatch(WorkspaceId, taskId: card.TaskId);
        Assert.AreEqual(409, Assert.IsInstanceOfType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(scan.Result).StatusCode);
        var peer = new TaskAgentCommandService(_dbFactory, new ManualAlwaysAllowFence());
        var claim = await Assert.ThrowsExactlyAsync<TaskStoreException>(() => peer.ClaimAsync(new TaskAgentClaimRequest
        {
            WorkspaceId = WorkspaceId, TaskId = card.TaskId, ExpectedVersion = card.Version,
            AgentId = "worker", AssignmentId = "untrusted"
        }));
        Assert.AreEqual(TaskErrorCode.TaskTriageRequired, claim.ErrorCode);
        await using var db = await _dbFactory.CreateDbContextAsync();
        Assert.IsFalse(await db.TaskAssignmentAttempts.AnyAsync());
        Assert.IsFalse(await db.TaskDispatchOutbox.AnyAsync());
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
    public async Task DirectAssignment_WithoutWorktree_OwnerCanClaimAndSubmitOnlyInClaimingSession()
    {
        var task = await DirectAsync();
        var peer = new TaskAgentCommandService(_dbFactory, new ManualAlwaysAllowFence());
        await using var db = await _dbFactory.CreateDbContextAsync();
        Assert.IsFalse(await db.TaskDispatchOutbox.AnyAsync());
        Assert.IsNull(await peer.ClaimPeerAsync(WorkspaceId, "other", task.TaskId, task.Version,
            "session", "run", null, null, default));
        var claimed = await peer.ClaimPeerAsync(WorkspaceId, "worker", task.TaskId, task.Version,
            "session", "run", null, null, default);
        Assert.IsNotNull(claimed);
        var binding = await db.TaskExecutionBindings.SingleAsync();
        Assert.AreEqual("direct:" + task.ActiveAssignmentId, binding.DeliveryId);
        Assert.IsNull(binding.Worktree);
        Assert.IsNull(binding.Branch);
        Assert.AreEqual("run", binding.ExecutionId);
        Assert.IsNotNull(binding.StartedAtUtc);
        var post = await PostAsync(task.TaskId);
        Assert.IsNull(await peer.SubmitVerificationPeerAsync(WorkspaceId, "worker", task.TaskId,
            claimed.Version, "other", "run", task.ActiveAssignmentId, "完成", post.CommentId, null));
        var submitted = await peer.SubmitVerificationPeerAsync(WorkspaceId, "worker", task.TaskId,
            claimed.Version, "session", "run", task.ActiveAssignmentId, "完成", post.CommentId, null);
        Assert.IsNotNull(submitted?.GateRunId);
        Assert.AreEqual(WorkspaceTaskStatus.InProgress, (await _store.GetTaskAsync(WorkspaceId, task.TaskId))!.Status);
    }

    private async Task<WorkspaceTask> DirectAsync()
    {
        var task = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId, Title = "Direct handoff", AcceptanceCriteria = "测试通过"
        });
        return await _commands.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Assign, task.Version,
            agentId: "worker", skipDispatch: true);
    }

    private Task<TaskPost> PostAsync(string id) =>
        new TaskDiscussionService(_dbFactory).PostAsAgentAsync(WorkspaceId, id, "worker",
            new("交付说明", Deliverable: true), default);

    private Task<TaskDeliverySnapshot> ReadAsync(string id, bool admin = true) =>
        new TaskDeliveryReader(_dbFactory, new(_dbFactory, new())).ReadAsync(
            WorkspaceId, id, "manager", admin, true, default);

    [TestMethod]
    public async Task UnclaimedAssignment_CannotBeOrphanedByPatch_OrWithdrawnAfterClaim()
    {
        var task = await DirectAsync();
        foreach (var target in new[] { WorkspaceTaskStatus.Ready, WorkspaceTaskStatus.NeedsReview,
                     WorkspaceTaskStatus.InProgress, WorkspaceTaskStatus.Failed })
        {
            var error = await Assert.ThrowsExactlyAsync<TaskStoreException>(() => _commands.PatchAsync(
                WorkspaceId, task.TaskId, task.Version, null, null, null, null, null, null, null, null, null, target));
            Assert.AreEqual(TaskErrorCode.TaskStateConflict, error.ErrorCode);
        }
        var peer = new TaskAgentCommandService(_dbFactory, new ManualAlwaysAllowFence());
        var claimed = await peer.ClaimPeerAsync(WorkspaceId, "worker", task.TaskId, task.Version,
            "session", "run", null, null, default);
        Assert.IsNotNull(claimed);
        var active = await ReadAsync(task.TaskId);
        Assert.IsNull(active.WithdrawableAssignmentId);
        StringAssert.Contains(active.Gap!, "仍有执行在运行");
        foreach (var version in new[] { task.Version, claimed.Version })
            await Assert.ThrowsExactlyAsync<TaskStoreException>(() => _commands.WithdrawAssignmentAsync(
                WorkspaceId, task.TaskId, version, task.ActiveAssignmentId, "manager", default));
        Assert.AreEqual(task.ActiveAssignmentId, (await _store.GetTaskAsync(WorkspaceId, task.TaskId))!.ActiveAssignmentId);
    }

    [TestMethod]
    public async Task LegacyReview_WithdrawOnlyExactUnclaimedAttempt_ThenSubmitLatestPostWithoutAccepting()
    {
        var task = await DirectAsync();
        var post = await PostAsync(task.TaskId);
        await using var db = await _dbFactory.CreateDbContextAsync();
        // Reproduce #442: old direct handoff without a binding, manually set to review.
        await db.TaskExecutionBindings.ExecuteDeleteAsync();
        await db.WorkspaceTasks.ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, WorkspaceTaskStatus.NeedsReview));
        var pending = await ReadAsync(task.TaskId);
        Assert.AreEqual("worker", pending.UnclaimedAgentId);
        Assert.AreEqual(task.ActiveAssignmentId, pending.WithdrawableAssignmentId);
        Assert.IsNull(pending.SubmittableDeliverableId);
        Assert.IsNull((await ReadAsync(task.TaskId, false)).WithdrawableAssignmentId);
        StringAssert.Contains(pending.Gap!, "指派尚未认领");
        Assert.IsFalse(pending.Gap.Contains("仍有执行在运行"));
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => _commands.SubmitVerificationAsync(
            WorkspaceId, task.TaskId, task.Version, "manager", post.CommentId));
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => _commands.WithdrawAssignmentAsync(
            WorkspaceId, task.TaskId, task.Version, "wrong", "manager", default));
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => _commands.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Resume, task.Version));
        var released = await _commands.WithdrawAssignmentAsync(WorkspaceId, task.TaskId, task.Version,
            task.ActiveAssignmentId, "manager", default);
        Assert.AreEqual(WorkspaceTaskStatus.NeedsReview, released.Status);
        Assert.IsNull(released.ActiveAssignmentId);
        Assert.AreEqual(task.Version + 1, released.Version);
        Assert.IsNotNull((await db.TaskAssignmentAttempts.SingleAsync()).ReleasedAtUtc);
        Assert.AreEqual(post.CommentId, (await ReadAsync(task.TaskId)).SubmittableDeliverableId);
        var next = await PostAsync(task.TaskId);
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => _commands.SubmitVerificationAsync(
            WorkspaceId, task.TaskId, released.Version, "manager", post.CommentId));
        var queued = await _commands.SubmitVerificationAsync(WorkspaceId, task.TaskId, released.Version,
            "manager", next.CommentId);
        Assert.AreEqual("queued", queued.Status);
        var snapshot = await ReadAsync(task.TaskId);
        Assert.IsFalse(snapshot.CanAccept);
        Assert.IsNull(snapshot.SubmittableDeliverableId);
        Assert.IsFalse(snapshot.Checking);
        StringAssert.Contains(snapshot.Gap!, "尚未配置自动验收规则");
    }

    [TestMethod]
    public async Task DispatchedAssignment_WithoutLiveRun_IsNotWithdrawable()
    {
        var task = await DirectAsync();
        await using var db = await _dbFactory.CreateDbContextAsync();
        await db.TaskExecutionBindings.ExecuteUpdateAsync(u => u.SetProperty(b => b.DeliveryId, "delivery"));
        Assert.IsNull((await ReadAsync(task.TaskId)).WithdrawableAssignmentId);
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => _commands.WithdrawAssignmentAsync(
            WorkspaceId, task.TaskId, task.Version, task.ActiveAssignmentId, "manager", default));
        Assert.IsNull((await db.TaskAssignmentAttempts.SingleAsync()).ReleasedAtUtc);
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
