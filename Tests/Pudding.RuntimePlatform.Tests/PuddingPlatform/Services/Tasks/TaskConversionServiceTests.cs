using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>
/// WM-1 问题转缺陷 / 需求链测试：真实 SqliteWorkspaceTaskStore + SQLite 临时库。
/// 覆盖：转化建目标单并标记源单 converted、字段继承与覆盖、规则拒绝、CAS 冲突、反向跳转查询。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class TaskConversionServiceTests
{
    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private SqliteWorkspaceTaskStore _store = null!;
    private TaskConversionService _service = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-conversion-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await PuddingPlatform.Services.Pipelines.TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        _store = new SqliteWorkspaceTaskStore(_factory);
        _service = new TaskConversionService(_store, _factory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private Task<WorkspaceTask> CreateIssueAsync(string title = "日志检索很慢", TaskPriority priority = TaskPriority.P2)
        => _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = "ws",
            Title = title,
            Description = "现象：日志页打开 8 秒",
            Priority = priority,
            WorkItemKind = WorkItemKind.Issue,
        });

    [TestMethod]
    public async Task ConvertIssue_ToDefect_CreatesTargetAndMarksSourceConverted()
    {
        var issue = await CreateIssueAsync();

        var result = await _service.ConvertIssueAsync(new ConvertIssueRequest
        {
            WorkspaceId = "ws",
            TaskId = issue.TaskId,
            TargetKind = WorkItemKind.Defect,
            ActorId = "actor-1",
        });

        Assert.AreEqual(WorkItemKind.Defect, result.Target.WorkItemKind);
        Assert.AreEqual(issue.Title, result.Target.Title, "未给标题时应继承源问题单标题。");
        Assert.AreEqual(issue.Description, result.Target.Description);
        Assert.AreEqual(issue.Priority, result.Target.Priority);
        Assert.AreEqual("actor-1", result.Target.CreatedBy);
        Assert.AreNotEqual(issue.TaskId, result.Target.TaskId);

        Assert.AreEqual(TaskResolution.Converted, result.Source.Resolution);
        Assert.AreEqual(result.Target.TaskId, result.Source.ConvertedToTaskId);
        Assert.AreEqual("actor-1", result.Source.UpdatedBy);

        // 落盘复核（独立读回）
        var rereadSource = await _store.GetTaskAsync("ws", issue.TaskId);
        Assert.AreEqual(TaskResolution.Converted, rereadSource!.Resolution);
        Assert.AreEqual(result.Target.TaskId, rereadSource.ConvertedToTaskId);
        var rereadTarget = await _store.GetTaskAsync("ws", result.Target.TaskId);
        Assert.AreEqual(WorkItemKind.Defect, rereadTarget!.WorkItemKind);

        // 双向跳转：目标单能查到来源问题单
        Assert.AreEqual(issue.TaskId, await _service.FindConvertedFromAsync("ws", result.Target.TaskId));
        Assert.IsNull(await _service.FindConvertedFromAsync("ws", issue.TaskId));
    }

    [TestMethod]
    public async Task ConvertIssue_ToRequirement_AllowsTitleDescriptionPriorityOverride()
    {
        var issue = await CreateIssueAsync();

        var result = await _service.ConvertIssueAsync(new ConvertIssueRequest
        {
            WorkspaceId = "ws",
            TaskId = issue.TaskId,
            TargetKind = WorkItemKind.Requirement,
            Title = "新增日志检索索引",
            Description = "作为正式需求排期",
            Priority = TaskPriority.P1,
        });

        Assert.AreEqual(WorkItemKind.Requirement, result.Target.WorkItemKind);
        Assert.AreEqual("新增日志检索索引", result.Target.Title);
        Assert.AreEqual("作为正式需求排期", result.Target.Description);
        Assert.AreEqual(TaskPriority.P1, result.Target.Priority);
        Assert.AreEqual(TaskResolution.Converted, result.Source.Resolution);
    }

    [TestMethod]
    public async Task ConvertIssue_NonIssueSource_IsRejectedWithPolicyInvalid()
    {
        var task = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = "ws",
            Title = "普通任务",
            WorkItemKind = WorkItemKind.Defect,
        });

        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.ConvertIssueAsync(new ConvertIssueRequest
            {
                WorkspaceId = "ws",
                TaskId = task.TaskId,
                TargetKind = WorkItemKind.Requirement,
            }));

        Assert.AreEqual(TaskErrorCode.PolicyInvalid, ex.ErrorCode);
        var reread = await _store.GetTaskAsync("ws", task.TaskId);
        Assert.IsNull(reread!.ConvertedToTaskId, "被拒绝的转化不得写源单。");
    }

    [TestMethod]
    public async Task ConvertIssue_InvalidTargetKind_IsRejectedWithPolicyInvalid()
    {
        var issue = await CreateIssueAsync();

        foreach (var bad in new[] { WorkItemKind.Issue, WorkItemKind.Task })
        {
            var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
                _service.ConvertIssueAsync(new ConvertIssueRequest
                {
                    WorkspaceId = "ws",
                    TaskId = issue.TaskId,
                    TargetKind = bad,
                }));
            Assert.AreEqual(TaskErrorCode.PolicyInvalid, ex.ErrorCode);
        }

        var reread = await _store.GetTaskAsync("ws", issue.TaskId);
        Assert.IsNull(reread!.Resolution);
        Assert.IsNull(reread.ConvertedToTaskId);
    }

    [TestMethod]
    public async Task ConvertIssue_AlreadyConverted_IsRejectedWithStateConflict()
    {
        var issue = await CreateIssueAsync();
        await _service.ConvertIssueAsync(new ConvertIssueRequest
        {
            WorkspaceId = "ws",
            TaskId = issue.TaskId,
            TargetKind = WorkItemKind.Defect,
        });

        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.ConvertIssueAsync(new ConvertIssueRequest
            {
                WorkspaceId = "ws",
                TaskId = issue.TaskId,
                TargetKind = WorkItemKind.Requirement,
            }));

        Assert.AreEqual(TaskErrorCode.TaskStateConflict, ex.ErrorCode);
    }

    [TestMethod]
    public async Task ConvertIssue_UnknownTask_IsNotFound_AndStaleVersionIsConflict()
    {
        var missing = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.ConvertIssueAsync(new ConvertIssueRequest
            {
                WorkspaceId = "ws",
                TaskId = "no-such-task",
                TargetKind = WorkItemKind.Defect,
            }));
        Assert.AreEqual(TaskErrorCode.TaskNotFound, missing.ErrorCode);

        var issue = await CreateIssueAsync();
        var stale = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.ConvertIssueAsync(new ConvertIssueRequest
            {
                WorkspaceId = "ws",
                TaskId = issue.TaskId,
                TargetKind = WorkItemKind.Defect,
                ExpectedVersion = issue.Version + 1,
            }));
        Assert.AreEqual(TaskErrorCode.TaskVersionConflict, stale.ErrorCode);
        var reread = await _store.GetTaskAsync("ws", issue.TaskId);
        Assert.IsNull(reread!.ConvertedToTaskId, "版本冲突时不得写源单。");
    }

    [TestMethod]
    public async Task UpdateTask_Resolution_RoundTripsThroughStore()
    {
        var issue = await CreateIssueAsync();

        var updated = await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = issue.TaskId,
            ExpectedVersion = issue.Version,
            Resolution = TaskResolution.Answered,
        });

        Assert.AreEqual(TaskResolution.Answered, updated.Resolution);
        var reread = await _store.GetTaskAsync("ws", issue.TaskId);
        Assert.AreEqual(TaskResolution.Answered, reread!.Resolution);
    }

    [TestMethod]
    public async Task ConvertIssue_TerminalStatus_IsRejectedWithInvalidTransitionAndCreatesNoTarget()
    {
        foreach (var status in new[]
        {
            WorkspaceTaskStatus.Completed,
            WorkspaceTaskStatus.Cancelled,
            WorkspaceTaskStatus.Closed,
            WorkspaceTaskStatus.Archived,
            WorkspaceTaskStatus.Failed,
        })
        {
            var issue = await CreateIssueAsync($"终态-{status}");
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var entity = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == issue.TaskId);
                entity.Status = status;
                await db.SaveChangesAsync();
            }

            var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
                _service.ConvertIssueAsync(new ConvertIssueRequest
                {
                    WorkspaceId = "ws",
                    TaskId = issue.TaskId,
                    TargetKind = WorkItemKind.Defect,
                }));
            Assert.AreEqual(TaskErrorCode.TaskInvalidTransition, ex.ErrorCode);

            var reread = await _store.GetTaskAsync("ws", issue.TaskId);
            Assert.IsNull(reread!.ConvertedToTaskId);
            Assert.IsNull(reread.Resolution);
        }

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.AreEqual(0, await db.WorkspaceTasks.CountAsync(t => t.WorkItemKind == "defect"));
        }
    }

    [TestMethod]
    public async Task ConvertIssue_InheritsModuleIdAndMilestoneId()
    {
        var now = DateTimeOffset.UtcNow;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.TaskModules.Add(new PuddingPlatform.Data.Entities.WorkspaceTaskModuleEntity
            {
                ModuleId = "mod-conv", WorkspaceId = "ws", Name = "模块", CreatedAtUtc = now, UpdatedAtUtc = now,
            });
            db.TaskMilestones.Add(new PuddingPlatform.Data.Entities.WorkspaceTaskMilestoneEntity
            {
                MilestoneId = "ms-conv", WorkspaceId = "ws", Title = "里程碑", CreatedAtUtc = now, UpdatedAtUtc = now,
            });
            await db.SaveChangesAsync();
        }

        var issue = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = "ws",
            Title = "带模块里程碑的问题",
            WorkItemKind = WorkItemKind.Issue,
            ModuleId = "mod-conv",
            MilestoneId = "ms-conv",
        });

        var result = await _service.ConvertIssueAsync(new ConvertIssueRequest
        {
            WorkspaceId = "ws",
            TaskId = issue.TaskId,
            TargetKind = WorkItemKind.Defect,
        });

        Assert.AreEqual("mod-conv", result.Target.ModuleId);
        Assert.AreEqual("ms-conv", result.Target.MilestoneId);
    }

    [TestMethod]
    public async Task ConvertIssue_WhenSourceUpdateFails_CompensatesByDeletingOrphanTarget()
    {
        var issue = await CreateIssueAsync("并发失败补偿");
        var failingStore = new FailOnUpdateTaskStore(_store);
        var service = new TaskConversionService(failingStore, _factory);

        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            service.ConvertIssueAsync(new ConvertIssueRequest
            {
                WorkspaceId = "ws",
                TaskId = issue.TaskId,
                TargetKind = WorkItemKind.Defect,
            }));
        Assert.AreEqual(TaskErrorCode.TaskVersionConflict, ex.ErrorCode);
        Assert.IsNotNull(failingStore.LastCreatedTaskId);
        Assert.IsNull(
            await _store.GetTaskAsync("ws", failingStore.LastCreatedTaskId),
            "源单 CAS 失败时应补偿删除孤儿目标单。");
    }

    [TestMethod]
    public void ConversionRules_Validate_IsPureAndStable()
    {
        var issue = new WorkspaceTask { TaskId = "t-1", WorkspaceId = "ws", Title = "x", WorkItemKind = WorkItemKind.Issue };
        TaskConversionRules.ValidateConvert(issue, WorkItemKind.Defect);
        TaskConversionRules.ValidateConvert(issue, WorkItemKind.Requirement);

        var converted = issue with { Resolution = TaskResolution.Converted, ConvertedToTaskId = "t-2" };
        var ex = Assert.ThrowsExactly<TaskStoreException>(
            () => TaskConversionRules.ValidateConvert(converted, WorkItemKind.Defect));
        Assert.AreEqual(TaskErrorCode.TaskStateConflict, ex.ErrorCode);

        var closed = issue with { Status = WorkspaceTaskStatus.Closed };
        var terminalEx = Assert.ThrowsExactly<TaskStoreException>(
            () => TaskConversionRules.ValidateConvert(closed, WorkItemKind.Defect));
        Assert.AreEqual(TaskErrorCode.TaskInvalidTransition, terminalEx.ErrorCode);
    }

    private sealed class FailOnUpdateTaskStore(ITaskStore inner) : ITaskStore
    {
        public string? LastCreatedTaskId { get; private set; }

        public async Task<WorkspaceTask> CreateTaskAsync(CreateTaskRequest request, CancellationToken ct = default)
        {
            var created = await inner.CreateTaskAsync(request, ct);
            LastCreatedTaskId = created.TaskId;
            return created;
        }

        public Task<WorkspaceTask> UpdateTaskAsync(UpdateTaskRequest request, CancellationToken ct = default)
            => throw new TaskStoreException(TaskErrorCode.TaskVersionConflict, "simulated conflict", request.TaskId);

        public Task<bool> HardDeleteTaskAsync(string workspaceId, string taskId, CancellationToken ct = default)
            => inner.HardDeleteTaskAsync(workspaceId, taskId, ct);

        public Task<WorkspaceTask?> GetTaskAsync(string workspaceId, string taskId, CancellationToken ct = default)
            => inner.GetTaskAsync(workspaceId, taskId, ct);

        public Task<IReadOnlyList<WorkspaceTask>> QueryTasksAsync(TaskQuery query, CancellationToken ct = default)
            => inner.QueryTasksAsync(query, ct);

        public Task AppendEventAsync(TaskEvent evt, CancellationToken ct = default)
            => inner.AppendEventAsync(evt, ct);
    }
}
