using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>
/// TB-02: SqliteWorkspaceTaskStore 单元测试（SQLite 文件临时库，EnsureCreated 建表）。
/// 覆盖契约§八 9 项场景。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class SqliteWorkspaceTaskStoreTests
{
    private string _testRoot = null!;
    private PlatformDbContextFactory _dbFactory = null!;
    private SqliteWorkspaceTaskStore _store = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _testRoot = Path.Combine(
            Path.GetTempPath(),
            "PuddingAgent",
            "task-store-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
        var databasePath = Path.Combine(_testRoot, "platform.db");
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={databasePath};Default Timeout=10")
            .Options;
        _dbFactory = new PlatformDbContextFactory(options);
        await using var db = await _dbFactory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await PuddingPlatform.Services.Pipelines.TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);

        _store = new SqliteWorkspaceTaskStore(_dbFactory);
    }

    [TestMethod]
    public async Task TaskOverrideIsProjectedOnlyWhenDistributedNodesAreEnabled()
    {
        var task = await _store.CreateTaskAsync(NewRequest());
        var nodes = new Mock<PuddingCode.Runtime.INodeBindings>();
        var node = Guid.NewGuid().ToString("D");
        nodes.Setup(n => n.TaskNode(task.WorkspaceId, task.TaskId)).Returns(node);
        var enabled = new SqliteWorkspaceTaskStore(_dbFactory, nodes: nodes.Object);
        Assert.AreEqual(node, (await enabled.GetTaskAsync(task.WorkspaceId, task.TaskId))!.NodeOverride);
        var page = await enabled.QueryTasksAsync(new TaskQuery { WorkspaceId = task.WorkspaceId });
        Assert.AreEqual(node, page.Single().NodeOverride);
        Assert.IsNull((await _store.GetTaskAsync(task.WorkspaceId, task.TaskId))!.NodeOverride);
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
    public async Task UpdateTaskAsync_OnlyStoresChangedValuesAndBoundsLongText()
    {
        var task = await _store.CreateTaskAsync(NewRequest() with
        {
            Description = new string('a', 5000), AcceptanceCriteria = "原文", UpdatedBy = "owner"
        });
        var update = new UpdateTaskRequest
        {
            TaskId = task.TaskId, ExpectedVersion = 1, Title = task.Title, Description = new string('b', 5000),
            AcceptanceCriteria = new string('c', 6000), AutoDispatchEnabled = true, UpdatedBy = "editor"
        };
        await _store.UpdateTaskAsync(update);
        await _store.UpdateTaskAsync(update with { ExpectedVersion = 2, UpdatedBy = null });
        await using var db = await _dbFactory.CreateDbContextAsync();
        var rows = await db.TaskEvents.AsNoTracking().OrderBy(e => e.Sequence).ToListAsync();
        Assert.HasCount(3, rows);
        Assert.AreEqual("editor", rows[1].ActorId);
        Assert.IsNotNull(rows[1].DetailJson);
        Assert.IsTrue(rows[1].DetailJson!.Length < 500);
        using var details = System.Text.Json.JsonDocument.Parse(rows[1].DetailJson!);
        var changes = details.RootElement.EnumerateArray().ToDictionary(c => c.GetProperty("field").GetString()!);
        Assert.HasCount(3, changes);
        Assert.AreEqual(5000, changes["description"].GetProperty("before").GetInt32());
        Assert.AreEqual(5000, changes["description"].GetProperty("after").GetInt32());
        Assert.AreEqual(6000, changes["acceptanceCriteria"].GetProperty("after").GetInt32());
        Assert.IsTrue(changes["autoDispatchEnabled"].GetProperty("after").GetBoolean());
        Assert.IsNull(rows[2].ActorId);
        Assert.IsNull(rows[2].DetailJson);
    }

    // ── 1. CreateTaskAsync ──────────────────────────────────────────

    [TestMethod]
    public async Task CreateTaskAsync_CreatesBacklogTaskWithSingleCreatedEvent()
    {
        var created = await _store.CreateTaskAsync(
            NewRequest(title: "My Task", priority: TaskPriority.P1, sortOrder: 5));

        Assert.IsFalse(string.IsNullOrWhiteSpace(created.TaskId));
        Assert.AreEqual("ws-1", created.WorkspaceId);
        Assert.AreEqual("My Task", created.Title);
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, created.Status);
        Assert.AreEqual(TaskPriority.P1, created.Priority);
        Assert.AreEqual(5, created.SortOrder);
        Assert.AreEqual(1, created.Version);

        var fetched = await _store.GetTaskAsync("ws-1", created.TaskId);
        Assert.IsNotNull(fetched);
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, fetched!.Status);

        Assert.AreEqual(1, await CountEventsAsync(created.TaskId));
        Assert.AreEqual(TaskEventType.TaskCreated, await GetLastEventTypeAsync(created.TaskId));
        CollectionAssert.AreEqual(new long[] { 1 }, await GetSequencesAsync(created.TaskId));
    }

    [TestMethod]
    public async Task Numbering_ReparentHighestRoot_PreservesBothSequences()
    {
        var root = await _store.CreateTaskAsync(NewRequest());
        var other = await _store.CreateTaskAsync(NewRequest());
        await _store.CreateWithParentAsync(NewRequest(), root.TaskId, default);
        await _store.CreateWithParentAsync(NewRequest(), root.TaskId, default);
        Assert.AreEqual("#2", other.DisplayKey);
        var moved = await _store.SetParentTaskIdAsync(other.TaskId, root.TaskId, other.Version);
        Assert.AreEqual("#1_03", moved.DisplayKey);
        Assert.AreEqual("#3", (await _store.CreateTaskAsync(NewRequest())).DisplayKey);

        var detached = await _store.SetParentTaskIdAsync(moved.TaskId, null, moved.Version);
        Assert.AreEqual("#4", detached.DisplayKey);
        Assert.AreEqual("#1_04", (await _store.CreateWithParentAsync(NewRequest(), root.TaskId, default)).DisplayKey);
    }

    [TestMethod]
    public async Task Numbering_HardDeleteHighestNumbers_DoesNotReuseAfterReopening()
    {
        var root = await _store.CreateTaskAsync(NewRequest());
        var other = await _store.CreateTaskAsync(NewRequest());
        var child = await _store.CreateWithParentAsync(NewRequest(), root.TaskId, default);
        Assert.IsTrue(await _store.HardDeleteTaskAsync(root.WorkspaceId, child.TaskId));
        Assert.IsTrue(await _store.HardDeleteTaskAsync(root.WorkspaceId, other.TaskId));

        await using var db = await _dbFactory.CreateDbContextAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var reopened = new SqliteWorkspaceTaskStore(_dbFactory);
        Assert.AreEqual("#3", (await reopened.CreateTaskAsync(NewRequest())).DisplayKey);
        Assert.AreEqual("#1_02", (await reopened.CreateWithParentAsync(NewRequest(), root.TaskId, default)).DisplayKey);
        Assert.AreEqual("#1", (await reopened.CreateTaskAsync(NewRequest("ws-2"))).DisplayKey);
    }

    [TestMethod]
    public async Task Numbering_ConcurrentWriters_ContinuePastVacatedRootAndChildNumbers()
    {
        var first = await _store.CreateTaskAsync(NewRequest());
        var second = await _store.CreateTaskAsync(NewRequest());
        var third = await _store.CreateTaskAsync(NewRequest());
        var moved = await _store.SetParentTaskIdAsync(third.TaskId, first.TaskId, third.Version);
        Assert.AreEqual("#1_01", moved.DisplayKey);
        var transferred = await _store.SetParentTaskIdAsync(moved.TaskId, second.TaskId, moved.Version);
        Assert.AreEqual("#2_01", transferred.DisplayKey);

        string?[] parents = [null, first.TaskId, second.TaskId];
        var tasks = await Task.WhenAll(Enumerable.Range(0, 9).Select(i => Task.Run(() =>
            new SqliteWorkspaceTaskStore(_dbFactory).CreateWithParentAsync(NewRequest(), parents[i % 3], default))));
        CollectionAssert.AreEquivalent(
            new[] { "#4", "#5", "#6", "#1_02", "#1_03", "#1_04", "#2_02", "#2_03", "#2_04" },
            tasks.Select(t => t.DisplayKey).ToArray());
    }

    [TestMethod]
    public async Task CreateTaskAsync_PersistsOrigin()
    {
        var created = await _store.CreateTaskAsync(
            new CreateTaskRequest
            {
                WorkspaceId = "ws-1",
                Title = "auto-created",
                Origin = TaskOrigin.Auto,
            });

        Assert.AreEqual(TaskOrigin.Auto, created.Origin);

        var fetched = await _store.GetTaskAsync("ws-1", created.TaskId);
        Assert.IsNotNull(fetched);
        Assert.AreEqual(TaskOrigin.Auto, fetched!.Origin);

        // 未指定 origin → NULL（向后兼容，老数据 NULL）
        var manual = await _store.CreateTaskAsync(NewRequest(title: "no-origin"));
        Assert.IsNull(manual.Origin);
        var fetchedManual = await _store.GetTaskAsync("ws-1", manual.TaskId);
        Assert.IsNull(fetchedManual!.Origin);
    }

    [TestMethod]
    public async Task RoutingMetadata_RoundTripsAndUpdatesWithCas()
    {
        var created = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = "ws-1",
            Title = "route-aware",
            TaskType = "Implementation",
            RequiredCapabilityIds = ["runtime:shell_execution", "CODE", "code"],
            RequiredProviderId = "bigmodel",
            RequiredModelId = "glm-5.3-flash",
            PreferredAgentId = "agent-1",
            AllowAgentFallback = true,
            AutoDispatchEnabled = true,
        });

        Assert.AreEqual("implementation", created.TaskType);
        CollectionAssert.AreEqual(
            new[] { "code", "runtime:shell_execution" },
            created.RequiredCapabilityIds.ToArray());
        Assert.IsTrue(created.AllowAgentFallback);
        Assert.IsTrue(created.AutoDispatchEnabled);

        var updated = await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.TaskId,
            ExpectedVersion = created.Version,
            TaskType = "review",
            RequiredCapabilityIds = [],
            RequiredModelId = "deepseek-v4",
            AllowAgentFallback = false,
            AutoDispatchEnabled = false,
        });

        Assert.AreEqual("review", updated.TaskType);
        Assert.IsEmpty(updated.RequiredCapabilityIds);
        Assert.AreEqual("deepseek-v4", updated.RequiredModelId);
        Assert.IsFalse(updated.AllowAgentFallback);
        Assert.IsFalse(updated.AutoDispatchEnabled);
    }

    [TestMethod]
    public async Task WorkItemKind_RoundTripsAndUpdatesWithCas()
    {
        var created = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = "ws-1",
            Title = "defect-item",
            WorkItemKind = WorkItemKind.Defect,
        });

        Assert.AreEqual(WorkItemKind.Defect, created.WorkItemKind);
        var fetched = await _store.GetTaskAsync("ws-1", created.TaskId);
        Assert.AreEqual(WorkItemKind.Defect, fetched!.WorkItemKind);

        var updated = await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.TaskId,
            ExpectedVersion = created.Version,
            WorkItemKind = WorkItemKind.Issue,
        });
        Assert.AreEqual(WorkItemKind.Issue, updated.WorkItemKind);
        var refetched = await _store.GetTaskAsync("ws-1", created.TaskId);
        Assert.AreEqual(WorkItemKind.Issue, refetched!.WorkItemKind);

        // 未指定 → 默认 task
        var plain = await _store.CreateTaskAsync(NewRequest(title: "plain"));
        Assert.AreEqual(WorkItemKind.Task, plain.WorkItemKind);
        var plainFetched = await _store.GetTaskAsync("ws-1", plain.TaskId);
        Assert.AreEqual(WorkItemKind.Task, plainFetched!.WorkItemKind);
    }

    [TestMethod]
    public async Task ModuleId_RoundTripsValidatesAndClears()
    {
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.TaskModules.Add(new WorkspaceTaskModuleEntity
            {
                ModuleId = "mod-1",
                WorkspaceId = "ws-1",
                Name = "任务管理",
                SortOrder = 1,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var created = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = "ws-1",
            Title = "in-module",
            ModuleId = "  mod-1  ",
        });
        Assert.AreEqual("mod-1", created.ModuleId, "ModuleId 应裁剪后落盘。");
        var fetched = await _store.GetTaskAsync("ws-1", created.TaskId);
        Assert.AreEqual("mod-1", fetched!.ModuleId);

        var cleared = await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.TaskId,
            ExpectedVersion = created.Version,
            ClearModule = true,
        });
        Assert.IsNull(cleared.ModuleId);
        var refetched = await _store.GetTaskAsync("ws-1", created.TaskId);
        Assert.IsNull(refetched!.ModuleId);

        var reassigned = await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.TaskId,
            ExpectedVersion = cleared.Version,
            ModuleId = "mod-1",
        });
        Assert.AreEqual("mod-1", reassigned.ModuleId);

        // 不存在的模块 → task.module_not_found（创建/更新均拒）
        var createEx = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _store.CreateTaskAsync(new CreateTaskRequest { WorkspaceId = "ws-1", Title = "bad", ModuleId = "nope" }));
        Assert.AreEqual(TaskErrorCode.TaskModuleNotFound, createEx.ErrorCode);
        var updateEx = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _store.UpdateTaskAsync(new UpdateTaskRequest
            {
                TaskId = created.TaskId,
                ExpectedVersion = reassigned.Version,
                ModuleId = "nope",
            }));
        Assert.AreEqual(TaskErrorCode.TaskModuleNotFound, updateEx.ErrorCode);
    }

    [TestMethod]
    public async Task MilestoneId_RoundTripsValidatesAndClears()
    {
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.TaskMilestones.Add(new WorkspaceTaskMilestoneEntity
            {
                MilestoneId = "ms-1",
                WorkspaceId = "ws-1",
                Title = "2027 Q1",
                SortOrder = 1,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var created = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = "ws-1",
            Title = "in-milestone",
            MilestoneId = "  ms-1  ",
        });
        Assert.AreEqual("ms-1", created.MilestoneId, "MilestoneId 应裁剪后落盘。");
        var fetched = await _store.GetTaskAsync("ws-1", created.TaskId);
        Assert.AreEqual("ms-1", fetched!.MilestoneId);

        var cleared = await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.TaskId,
            ExpectedVersion = created.Version,
            ClearMilestone = true,
        });
        Assert.IsNull(cleared.MilestoneId);
        var refetched = await _store.GetTaskAsync("ws-1", created.TaskId);
        Assert.IsNull(refetched!.MilestoneId);

        var reassigned = await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.TaskId,
            ExpectedVersion = cleared.Version,
            MilestoneId = "ms-1",
        });
        Assert.AreEqual("ms-1", reassigned.MilestoneId);

        // 不存在的里程碑 → task.milestone_not_found（创建/更新均拒）
        var createEx = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _store.CreateTaskAsync(new CreateTaskRequest { WorkspaceId = "ws-1", Title = "bad", MilestoneId = "nope" }));
        Assert.AreEqual(TaskErrorCode.TaskMilestoneNotFound, createEx.ErrorCode);
        var updateEx = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _store.UpdateTaskAsync(new UpdateTaskRequest
            {
                TaskId = created.TaskId,
                ExpectedVersion = reassigned.Version,
                MilestoneId = "nope",
            }));
        Assert.AreEqual(TaskErrorCode.TaskMilestoneNotFound, updateEx.ErrorCode);
    }

    [TestMethod]
    public async Task DefectSeverity_RoundTripsUpdatesAndClears()
    {
        var created = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = "ws-1",
            Title = "defect with severity",
            WorkItemKind = WorkItemKind.Defect,
            DefectSeverity = DefectSeverity.Critical,
        });
        Assert.AreEqual(DefectSeverity.Critical, created.DefectSeverity);
        var fetched = await _store.GetTaskAsync("ws-1", created.TaskId);
        Assert.AreEqual(DefectSeverity.Critical, fetched!.DefectSeverity);

        var updated = await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.TaskId,
            ExpectedVersion = created.Version,
            DefectSeverity = DefectSeverity.Minor,
        });
        Assert.AreEqual(DefectSeverity.Minor, updated.DefectSeverity);

        var cleared = await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.TaskId,
            ExpectedVersion = updated.Version,
            ClearDefectSeverity = true,
        });
        Assert.IsNull(cleared.DefectSeverity);
        var refetched = await _store.GetTaskAsync("ws-1", created.TaskId);
        Assert.IsNull(refetched!.DefectSeverity);

        var plain = await _store.CreateTaskAsync(new CreateTaskRequest { WorkspaceId = "ws-1", Title = "no severity" });
        Assert.IsNull(plain.DefectSeverity);
    }

    [TestMethod]
    public async Task RoutingMetadata_InvalidCapabilityCardinality_IsRejectedWithoutPartialTask()
    {
        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _store.CreateTaskAsync(new CreateTaskRequest
            {
                WorkspaceId = "ws-1",
                Title = "invalid-route",
                RequiredCapabilityIds = Enumerable.Range(0, 65).Select(index => $"cap-{index}").ToArray(),
            }));

        Assert.AreEqual(TaskErrorCode.PolicyInvalid, ex.ErrorCode);
        Assert.AreEqual(0, await CountTasksAsync());
    }

    // ── 2. GetTaskAsync ─────────────────────────────────────────────

    [TestMethod]
    public async Task GetTaskAsync_ReturnsTaskOrNull()
    {
        var created = await _store.CreateTaskAsync(NewRequest());

        var hit = await _store.GetTaskAsync("ws-1", created.TaskId);
        Assert.IsNotNull(hit);
        Assert.AreEqual(created.TaskId, hit!.TaskId);

        Assert.IsNull(await _store.GetTaskAsync("ws-1", "nonexistent"));
        Assert.IsNull(await _store.GetTaskAsync("ws-other", created.TaskId));
    }

    // ── 3. UpdateTaskAsync 成功 ─────────────────────────────────────

    [TestMethod]
    public async Task UpdateTaskAsync_Succeeds_IncrementsVersionAndAppendsEvent()
    {
        var created = await _store.CreateTaskAsync(
            NewRequest(title: "Old Title", priority: TaskPriority.P3));

        var updated = await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.TaskId,
            ExpectedVersion = 1,
            Title = "New Title",
            Priority = TaskPriority.P0,
            SortOrder = 42,
        });

        Assert.AreEqual(2, updated.Version);
        Assert.AreEqual("New Title", updated.Title);
        Assert.AreEqual(TaskPriority.P0, updated.Priority);
        Assert.AreEqual(42, updated.SortOrder);
        // 未提供的字段保持不变
        Assert.AreEqual(created.WorkspaceId, updated.WorkspaceId);
        Assert.AreEqual(created.Description, updated.Description);

        Assert.AreEqual(2, await CountEventsAsync(created.TaskId));
        Assert.AreEqual(TaskEventType.TaskUpdated, await GetLastEventTypeAsync(created.TaskId));
        CollectionAssert.AreEqual(new long[] { 1, 2 }, await GetSequencesAsync(created.TaskId));
    }

    // ── 4. UpdateTaskAsync CAS 冲突 ─────────────────────────────────

    [TestMethod]
    public async Task UpdateTaskAsync_VersionConflict_ThrowsWithActualVersion()
    {
        var created = await _store.CreateTaskAsync(NewRequest());

        await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.TaskId,
            ExpectedVersion = 1,
            Title = "v2",
        });

        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _store.UpdateTaskAsync(new UpdateTaskRequest
            {
                TaskId = created.TaskId,
                ExpectedVersion = 1,
                Title = "stale",
            }));

        Assert.AreEqual(TaskErrorCode.TaskVersionConflict, ex.ErrorCode);
        Assert.AreEqual(created.TaskId, ex.TaskId);
        Assert.AreEqual(1, ex.ExpectedVersion);
        Assert.AreEqual(2, ex.ActualVersion);
    }

    // ── 5. UpdateTaskAsync 任务不存在 ───────────────────────────────

    [TestMethod]
    public async Task UpdateTaskAsync_NotFound_Throws()
    {
        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _store.UpdateTaskAsync(new UpdateTaskRequest
            {
                TaskId = "missing",
                ExpectedVersion = 1,
            }));

        Assert.AreEqual(TaskErrorCode.TaskNotFound, ex.ErrorCode);
        Assert.AreEqual("missing", ex.TaskId);
    }

    // ── 6. QueryTasksAsync 过滤 + keyset 分页 ───────────────────────

    [TestMethod]
    public async Task QueryTasksAsync_FiltersAndPaginatesByKeyset()
    {
        var p0 = await _store.CreateTaskAsync(NewRequest(title: "t-p0", priority: TaskPriority.P0, sortOrder: 10));
        var p1 = await _store.CreateTaskAsync(NewRequest(title: "t-p1", priority: TaskPriority.P1, sortOrder: 20));
        var p1b = await _store.CreateTaskAsync(NewRequest(title: "t-p1b", priority: TaskPriority.P1, sortOrder: 30));

        // priority 过滤
        var p1Results = await _store.QueryTasksAsync(new TaskQuery
        {
            WorkspaceId = "ws-1",
            Priority = TaskPriority.P1,
        });
        CollectionAssert.AreEqual(new[] { p1.TaskId, p1b.TaskId }, p1Results.Select(t => t.TaskId).ToArray());

        // status 过滤：先改 p0 为 Ready，验证 Backlog/Ready 各返回正确集合
        await SetStatusAsync(p0.TaskId, WorkspaceTaskStatus.Ready);
        var backlog = await _store.QueryTasksAsync(new TaskQuery
        {
            WorkspaceId = "ws-1",
            Status = WorkspaceTaskStatus.Backlog,
        });
        CollectionAssert.AreEqual(new[] { p1.TaskId, p1b.TaskId }, backlog.Select(t => t.TaskId).ToArray());

        var ready = await _store.QueryTasksAsync(new TaskQuery
        {
            WorkspaceId = "ws-1",
            Status = WorkspaceTaskStatus.Ready,
        });
        CollectionAssert.AreEqual(new[] { p0.TaskId }, ready.Select(t => t.TaskId).ToArray());

        // keyset 分页：稳定排序 (sort_order, task_id)，limit=2 翻页遍历全量无重复
        var all = new List<WorkspaceTask>();
        string? cursor = null;
        while (true)
        {
            var page = await _store.QueryTasksAsync(new TaskQuery
            {
                WorkspaceId = "ws-1",
                Cursor = cursor,
                Limit = 2,
            });
            if (page.Count == 0)
            {
                break;
            }

            all.AddRange(page);
            cursor = $"{page[^1].SortOrder}|{page[^1].TaskId}";
        }

        Assert.AreEqual(3, all.Count);
        Assert.AreEqual(3, all.Select(t => t.TaskId).Distinct().Count());
        CollectionAssert.AreEqual(new[] { p0.TaskId, p1.TaskId, p1b.TaskId }, all.Select(t => t.TaskId).ToArray());
    }

    // ── 7. HardDeleteTaskAsync ──────────────────────────────────────

    [TestMethod]
    public async Task HardDeleteTaskAsync_DeletesOnlyHistoryFreeBacklog()
    {
        // 无历史 Backlog（仅 1 条 task.created）→ 可删
        var fresh = await _store.CreateTaskAsync(NewRequest(title: "fresh"));
        Assert.IsTrue(await _store.HardDeleteTaskAsync("ws-1", fresh.TaskId));
        Assert.IsNull(await _store.GetTaskAsync("ws-1", fresh.TaskId));
        Assert.AreEqual(0, await CountEventsAsync(fresh.TaskId));

        // 有历史（多条事件）→ 不可删
        var withHistory = await _store.CreateTaskAsync(NewRequest(title: "with-history"));
        await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = withHistory.TaskId,
            ExpectedVersion = 1,
            Title = "updated",
        });
        Assert.IsFalse(await _store.HardDeleteTaskAsync("ws-1", withHistory.TaskId));
        Assert.IsNotNull(await _store.GetTaskAsync("ws-1", withHistory.TaskId));

        // 非 Backlog → 不可删
        var nonBacklog = await _store.CreateTaskAsync(NewRequest(title: "non-backlog"));
        await SetStatusAsync(nonBacklog.TaskId, WorkspaceTaskStatus.Ready);
        Assert.IsFalse(await _store.HardDeleteTaskAsync("ws-1", nonBacklog.TaskId));

        // 不存在 → false
        Assert.IsFalse(await _store.HardDeleteTaskAsync("ws-1", "missing"));
    }

    // ── 8. AppendEventAsync 自动单调 sequence ───────────────────────

    [TestMethod]
    public async Task AppendEventAsync_AutoGeneratesMonotonicSequence()
    {
        var task = await _store.CreateTaskAsync(NewRequest());

        for (var i = 0; i < 3; i++)
        {
            await _store.AppendEventAsync(new TaskEvent
            {
                EventId = $"e-{i}",
                TaskId = task.TaskId,
                WorkspaceId = "ws-1",
                Sequence = 0,
                EventType = TaskEventType.TaskReady,
            });
        }

        // task.created = 1，随后 3 条追加 = 2,3,4（单调递增）。
        CollectionAssert.AreEqual(new long[] { 1, 2, 3, 4 }, await GetSequencesAsync(task.TaskId));
    }

    // ── 9. 原子性：事件插入失败 → task 与 event 均不残留 ─────────────

    [TestMethod]
    public async Task CreateTaskAsync_IsAtomic_NoPartialStateOnEventFailure()
    {
        // 用 BEFORE INSERT 触发器强制 task_events 插入失败，验证 workspace_tasks 插入被回滚。
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            var conn = (SqliteConnection)db.Database.GetDbConnection();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "CREATE TRIGGER fail_task_events BEFORE INSERT ON task_events " +
                "BEGIN SELECT RAISE(ABORT, 'forced failure'); END";
            await cmd.ExecuteNonQueryAsync();
        }

        Exception? caught = null;
        try
        {
            await _store.CreateTaskAsync(NewRequest());
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        Assert.IsNotNull(caught);
        Assert.AreEqual(0, await CountTasksAsync());
        Assert.AreEqual(0, await CountAllEventsAsync());
        await using var retryDb = await _dbFactory.CreateDbContextAsync();
        await retryDb.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_task_events");
        Assert.AreEqual("#1", (await _store.CreateTaskAsync(NewRequest())).DisplayKey);
    }

    // ── 10. Comments 增查（TB-11）──────────────────────────────────

    private async Task<TaskAssignmentAttemptEntity> AssignAsync(PlatformDbContext db)
    {
        var task = await _store.CreateTaskAsync(NewRequest(title: "peer card"));
        var entity = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == task.TaskId);
        var assignment = new TaskAssignmentAttemptEntity
        {
            WorkspaceId = task.WorkspaceId, TaskId = task.TaskId, AgentId = "peer",
            AttemptId = "active", Status = AssignmentAttemptStatus.Assigned,
        };
        db.TaskAssignmentAttempts.Add(assignment);
        entity.ActiveAssignmentId = assignment.AttemptId;
        entity.Status = WorkspaceTaskStatus.Assigned;
        await db.SaveChangesAsync();
        return assignment;
    }

    [TestMethod]
    public async Task PeerAccess_RevocationHidesCardAndDeniesEvenCommentReplay()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        // Exercise the existing-database bootstrap as well as the EF model used in the other tests.
        await db.Database.ExecuteSqlRawAsync("DROP TABLE task_peer_access_events");
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var a = await AssignAsync(db);
        var board = PeerBoard();
        Task<TaskPeerAccess> Set(bool grant) => board.SetPeerAccessAsync(
            a.WorkspaceId, a.TaskId, "helper", "manager", grant, default);
        Task<TaskPost> Post(string key) => board.PostPeerAsync(a.WorkspaceId, a.TaskId, "helper", "checked", key, default);
        Assert.IsTrue((await Set(true)).Changed);
        Assert.IsFalse((await Set(true)).Changed);
        var fresh = new TaskDiscussionService(_dbFactory);
        var card = (await fresh.GetPeerCardAsync(a.WorkspaceId, a.TaskId[..8], "helper", null, default)).Card;
        Assert.IsNotNull(card);
        Assert.IsTrue(card.ReadOnly);
        Assert.AreEqual("peer_collaborator", card.AccessMode);
        Assert.IsTrue(card.PeerAccessGranted);
        CollectionAssert.AreEqual(new[] { "get", "comments", "comment" }, card.AllowedActions.ToArray());
        Assert.AreEqual("Assigned", card.Status);
        Assert.AreEqual(await Post("first"), await Post("first"));
        Assert.IsTrue((await Set(false)).Changed);
        Assert.IsFalse((await Set(false)).Changed);
        foreach (var id in new[] { a.TaskId, a.TaskId[..8] })
            Assert.AreEqual(PeerTaskError.NotFoundOrNotYours,
                (await fresh.GetPeerCardAsync(a.WorkspaceId, id, "helper", null, default)).Error);
        foreach (var key in new[] { "first", "new" })
            Assert.AreEqual(TaskErrorCode.TaskNotFound, (await Assert.ThrowsAsync<TaskStoreException>(() => Post(key))).ErrorCode);
        Assert.AreEqual(1, await db.TaskComments.CountAsync());
        CollectionAssert.AreEqual(new[] { true, false }, await db.TaskPeerAccessEvents.OrderBy(e => e.Id)
            .Select(e => e.Granted).ToArrayAsync());
        Assert.IsTrue((await Set(true)).Changed);
        Assert.IsNotNull((await fresh.GetPeerCardAsync(a.WorkspaceId, a.TaskId, "helper", null, default)).Card);
    }

    private TaskDiscussionService PeerBoard()
    {
        var agents = new Mock<IWorkspaceAgentCatalog>();
        agents.As<IChatAgentLookup>().Setup(x => x.FindChatAgentAsync("ws-1", It.IsAny<string>(), default))
            .Returns((string _, string agent, CancellationToken _) => Task.FromResult<ChatAgentEntry?>(
                new(new(agent, "Resident", null, null, true, false), null, null)));
        return new(_dbFactory, agents.Object);
    }

    [TestMethod]
    public async Task PeerAccess_ScopedToPeerCardAndWorkspaceAndNeverReplacesBoundAssignment()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var a = await AssignAsync(db);
        var board = PeerBoard();
        await board.SetPeerAccessAsync(a.WorkspaceId, a.TaskId, "helper", "manager", true, default);
        var other = await _store.CreateTaskAsync(NewRequest(title: "private"));
        foreach (var (ws, id, peer) in new[] { ("other", a.TaskId, "helper"), (a.WorkspaceId, other.TaskId, "helper"),
                     (a.WorkspaceId, a.TaskId, "stranger") })
        {
            Assert.AreEqual(PeerTaskError.NotFoundOrNotYours, (await board.GetPeerCardAsync(ws, id, peer, null, default)).Error);
            await Assert.ThrowsAsync<TaskStoreException>(() => board.PostPeerAsync(ws, id, peer, "denied", "op", default));
        }
        Assert.AreEqual(PeerTaskError.OutsideTurn,
            (await board.GetPeerCardAsync(a.WorkspaceId, a.TaskId, "helper", other.TaskId, default)).Error);
        Assert.AreEqual(PeerTaskError.NotYours,
            (await board.GetPeerCardAsync(a.WorkspaceId, a.TaskId, "helper", a.TaskId, default, a.AttemptId)).Error);
        await Assert.ThrowsAsync<TaskStoreException>(() => board.PostPeerAsync(
            a.WorkspaceId, a.TaskId, "helper", "denied", "op", default, a.AttemptId));
        Assert.IsFalse(await db.TaskComments.AnyAsync());
    }

    [TestMethod]
    public async Task PeerAccess_OverlappingGrantsResolveOnceAndTerminalCardsAreHidden()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var a = await AssignAsync(db);
        var board = PeerBoard();
        await board.SetPeerAccessAsync(a.WorkspaceId, a.TaskId, a.AgentId, "manager", true, default);
        var id = a.TaskId[..8] + Guid.NewGuid().ToString("N")[8..];
        var preferred = new WorkspaceTaskEntity { TaskId = id, WorkspaceId = a.WorkspaceId,
            Status = WorkspaceTaskStatus.Ready, PreferredAgentId = a.AgentId };
        db.WorkspaceTasks.Add(preferred);
        await db.SaveChangesAsync();
        await board.SetPeerAccessAsync(a.WorkspaceId, id, a.AgentId, "manager", true, default);
        Task<(PeerTaskCard? Card, PeerTaskError? Error)> Get(string key) =>
            board.GetPeerCardAsync(a.WorkspaceId, key, a.AgentId, null, default);
        var assignee = (await Get(a.TaskId)).Card!;
        Assert.IsFalse(assignee.ReadOnly);
        Assert.AreEqual("assignee", assignee.AccessMode);
        Assert.IsTrue(assignee.PeerAccessGranted);
        CollectionAssert.AreEqual(new[] { "get", "comments", "comment", "claim" }, assignee.AllowedActions.ToArray());
        var collaborator = (await Get(id)).Card!;
        Assert.IsTrue(collaborator.ReadOnly);
        Assert.AreEqual("peer_collaborator", collaborator.AccessMode);
        Assert.AreEqual(PeerTaskError.Ambiguous, (await Get(id[..8])).Error);
        await board.SetPeerAccessAsync(a.WorkspaceId, id, a.AgentId, "manager", false, default);
        var revoked = (await Get(id)).Card!;
        Assert.AreEqual("read_only", revoked.AccessMode);
        Assert.IsFalse(revoked.PeerAccessGranted);
        CollectionAssert.AreEqual(new[] { "get" }, revoked.AllowedActions.ToArray());
        await board.SetPeerAccessAsync(a.WorkspaceId, id, a.AgentId, "manager", true, default);
        preferred.Status = WorkspaceTaskStatus.Closed;
        await db.SaveChangesAsync();
        Assert.AreEqual(PeerTaskError.Ended, (await Get(id)).Error);
        var closed = (await board.GetPeerCardAsync(a.WorkspaceId, id, a.AgentId, null, default, canReadBoard: true)).Card!;
        Assert.AreEqual("manager", closed.AccessMode);
        Assert.IsFalse(closed.PeerAccessGranted);
        CollectionAssert.AreEqual(new[] { "get", "comments" }, closed.AllowedActions.ToArray());
        Assert.AreEqual(a.TaskId, (await Get(id[..8])).Card?.TaskId);
        await Assert.ThrowsAsync<TaskStoreException>(() =>
            board.PostPeerAsync(a.WorkspaceId, id, a.AgentId, "denied", "op", default));
        Assert.IsTrue((await board.SetPeerAccessAsync(a.WorkspaceId, id, a.AgentId, "manager", false, default)).Changed);
        await Assert.ThrowsAsync<TaskStoreException>(() =>
            board.SetPeerAccessAsync(a.WorkspaceId, id, a.AgentId, "manager", true, default));
    }

    [TestMethod]
    public async Task AssignedCard_RetriesOnceAndRejectsChangedText()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var a = await AssignAsync(db);
        var board = new TaskDiscussionService(_dbFactory);
        var (card, error) = await board.GetPeerCardAsync(a.WorkspaceId, a.TaskId, a.AgentId, null, default);
        Assert.IsNull(error);
        Assert.IsNotNull(card);
        Assert.IsFalse(card.ReadOnly);
        Assert.AreEqual("assignee", card.AccessMode);
        Assert.IsFalse(card.PeerAccessGranted);
        CollectionAssert.AreEqual(new[] { "get", "comments", "comment", "claim" }, card.AllowedActions.ToArray());
        Assert.AreEqual("peer card", card?.Title);
        Assert.AreEqual("Assigned", card?.Status);
        Task<TaskPost> Post(string text) => board.PostPeerAsync(a.WorkspaceId, a.TaskId, a.AgentId, text, "op", default);
        var post = await Post(" 已验证 @other ");
        Assert.AreEqual(post, await Post("已验证 @other"));
        Assert.IsNull(post.Mention);
        Assert.AreEqual("agent", post.AuthorKind);
        Assert.AreEqual("peer", post.AuthorId);
        var conflict = await Assert.ThrowsAsync<TaskStoreException>(() => Post("changed"));
        Assert.AreEqual(TaskErrorCode.TaskStateConflict, conflict.ErrorCode);
        Assert.AreEqual(1, await db.TaskComments.CountAsync());
        Assert.IsFalse(await db.TaskPostDetails.AnyAsync());

        a.ReleasedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        var stale = await Assert.ThrowsAsync<TaskStoreException>(() => Post("已验证 @other"));
        Assert.AreEqual(TaskErrorCode.TaskNotFound, stale.ErrorCode);
    }

    [TestMethod]
    [DataRow("other-agent")]
    [DataRow("other-workspace")]
    [DataRow("released")]
    [DataRow("reassigned")]
    [DataRow("reserved")]
    [DataRow("closed")]
    public async Task AssignedCard_DeniesReadAndWriteOutsideActiveAssignment(string scenario)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var a = await AssignAsync(db);
        var board = new TaskDiscussionService(_dbFactory);
        Assert.IsNotNull((await board.GetPeerCardAsync(a.WorkspaceId, a.TaskId, a.AgentId, null, default)).Card);
        var ws = a.WorkspaceId;
        var agent = a.AgentId;
        switch (scenario)
        {
            case "other-agent": agent = "another"; break;
            case "other-workspace": ws = "another"; break;
            case "released": a.ReleasedAtUtc = DateTimeOffset.UtcNow; break;
            case "reassigned": (await db.WorkspaceTasks.SingleAsync()).ActiveAssignmentId = "another"; break;
            case "reserved": a.Status = AssignmentAttemptStatus.Reserved; break;
            case "closed": (await db.WorkspaceTasks.SingleAsync()).Status = WorkspaceTaskStatus.Closed; break;
        }
        await db.SaveChangesAsync();
        Assert.IsNull((await board.GetPeerCardAsync(ws, a.TaskId, agent, null, default)).Card);
        Assert.IsNull((await board.GetPeerCardAsync(ws, a.TaskId[..8], agent, a.TaskId, default)).Card);
        var denied = await Assert.ThrowsAsync<TaskStoreException>(() =>
            board.PostPeerAsync(ws, a.TaskId, agent, "denied", "op", default));
        Assert.AreEqual(TaskErrorCode.TaskNotFound, denied.ErrorCode);
        Assert.IsFalse(await db.TaskComments.AnyAsync());
    }

    [TestMethod]
    public async Task PeerCard_ResolvesOnlyReadablePrefixesAndRespectsTurnBinding()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var a = await AssignAsync(db);
        var board = new TaskDiscussionService(_dbFactory);
        var prefix = a.TaskId[..8];
        var otherId = prefix + (a.TaskId[8] == '0' ? "1" : "0") + a.TaskId[9..];
        var other = new WorkspaceTaskEntity
        {
            TaskId = otherId, WorkspaceId = a.WorkspaceId, PreferredAgentId = "someone-else",
            Status = WorkspaceTaskStatus.Ready, Title = "private"
        };
        db.WorkspaceTasks.Add(other);
        await db.SaveChangesAsync();
        Task<(PeerTaskCard? Card, PeerTaskError? Error)> Get(string id, string? bound = null) =>
            board.GetPeerCardAsync(a.WorkspaceId, id, a.AgentId, bound, default);

        Assert.AreEqual(a.TaskId, (await Get(prefix.ToUpperInvariant())).Card?.TaskId);
        Assert.AreEqual(PeerTaskError.NotFoundOrNotYours, (await Get(otherId)).Error);
        Assert.AreEqual(await Get(otherId), await Get(Guid.NewGuid().ToString("N")));
        Assert.AreEqual(PeerTaskError.NotYours, (await Get(prefix, otherId)).Error);
        other.PreferredAgentId = a.AgentId;
        other.WorkspaceId = "other-workspace";
        await db.SaveChangesAsync();
        Assert.AreEqual(a.TaskId, (await Get(prefix)).Card?.TaskId);
        Assert.AreEqual(PeerTaskError.NotFound, (await Get(prefix, otherId)).Error);
        other.WorkspaceId = a.WorkspaceId;
        await db.SaveChangesAsync();
        var ambiguous = await Get(prefix);
        Assert.IsNull(ambiguous.Card);
        Assert.AreEqual(PeerTaskError.Ambiguous, ambiguous.Error);
        Assert.AreEqual(a.TaskId, (await Get(a.TaskId)).Card?.TaskId);
        Assert.AreEqual(otherId, (await Get(otherId[..9])).Card?.TaskId);
        Assert.AreEqual(a.TaskId, (await Get(prefix, a.TaskId)).Card?.TaskId);
        Assert.AreEqual(PeerTaskError.OutsideTurn, (await Get(otherId[..9], a.TaskId)).Error);
        Assert.AreEqual(PeerTaskError.OutsideTurn, (await Get(otherId, a.TaskId)).Error);
        // A seven-digit decimal string is a valid board number. Keep this short hex ID unambiguous.
        foreach (var invalid in new[] { "abc1234", "abcd%123", "abcd_123", "gggggggg", a.TaskId + "f" })
            Assert.AreEqual(PeerTaskError.InvalidId, (await Get(invalid)).Error);
    }

    [TestMethod]
    public async Task PeerCard_PreferredReadyIsReadOnlyAndNeverCreatesAnAssignment()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var task = new WorkspaceTaskEntity
        {
            TaskId = Guid.NewGuid().ToString("N"), WorkspaceId = "ws", PreferredAgentId = "peer",
            Title = "pending", Status = WorkspaceTaskStatus.Ready, AcceptanceCriteria = "criteria"
        };
        db.WorkspaceTasks.Add(task);
        await db.SaveChangesAsync();
        var board = new TaskDiscussionService(_dbFactory);
        var (card, error) = await board.GetPeerCardAsync("ws", task.TaskId[..8], "peer", null, default);
        Assert.IsNull(error);
        Assert.IsNotNull(card);
        Assert.IsTrue(card.ReadOnly);
        Assert.AreEqual("read_only", card.AccessMode);
        Assert.IsFalse(card.PeerAccessGranted);
        CollectionAssert.AreEqual(new[] { "get" }, card.AllowedActions.ToArray());
        Assert.AreEqual("criteria", card.AcceptanceCriteria);
        Assert.AreEqual(task.TaskId, card.TaskId);
        Assert.AreEqual(card, (await board.GetPeerCardAsync("ws", task.TaskId, "peer", null, default)).Card);
        await Assert.ThrowsAsync<TaskStoreException>(() =>
            board.PostPeerAsync("ws", task.TaskId, "peer", "denied", "op", default));
        Assert.IsFalse(await db.TaskComments.AnyAsync());
        Assert.IsFalse(await db.TaskAssignmentAttempts.AnyAsync());
        await db.Entry(task).ReloadAsync();
        Assert.IsNull(task.ActiveAssignmentId);
        Assert.AreEqual(WorkspaceTaskStatus.Ready, task.Status);
        task.ActiveAssignmentId = "inconsistent";
        await db.SaveChangesAsync();
        Assert.IsNull((await board.GetPeerCardAsync("ws", task.TaskId, "peer", null, default)).Card);
    }

    [TestMethod]
    [DataRow(WorkspaceTaskStatus.Deferred, PeerTaskError.Unassigned)]
    [DataRow(WorkspaceTaskStatus.Closed, PeerTaskError.Ended)]
    [DataRow(WorkspaceTaskStatus.Completed, PeerTaskError.Ended)]
    public async Task PeerCard_ExplainsUnavailableStatusOnlyForKnownPreferredCard(
        WorkspaceTaskStatus status, PeerTaskError expected)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var id = Guid.NewGuid().ToString("N");
        db.WorkspaceTasks.Add(new() { TaskId = id, WorkspaceId = "ws", PreferredAgentId = "peer", Status = status });
        await db.SaveChangesAsync();
        var board = new TaskDiscussionService(_dbFactory);
        var (card, error) = await board.GetPeerCardAsync("ws", id, "peer", null, default);
        Assert.IsNull(card);
        Assert.AreEqual(expected, error);
        Assert.AreEqual(PeerTaskError.NotFoundOrNotYours,
            (await board.GetPeerCardAsync("ws", id, "other", null, default)).Error);
        Assert.AreEqual(PeerTaskError.NotFoundOrNotYours,
            (await board.GetPeerCardAsync("ws", id[..8], "peer", null, default)).Error);
    }

    [TestMethod]
    public async Task Comments_AddAndList_RoundTripsInCreatedOrder()
    {
        var task = await _store.CreateTaskAsync(NewRequest(title: "comment-target"));

        var first = await _store.AddCommentAsync(
            "ws-1", task.TaskId, TaskCommentAuthorKind.User, "user-1", "第一条", CancellationToken.None);
        var second = await _store.AddCommentAsync(
            "ws-1", task.TaskId, TaskCommentAuthorKind.Agent, "agent-2", "第二条", CancellationToken.None);

        Assert.IsFalse(string.IsNullOrWhiteSpace(first.CommentId));
        Assert.AreEqual("ws-1", first.WorkspaceId);
        Assert.AreEqual(task.TaskId, first.TaskId);

        var comments = await _store.ListCommentsAsync("ws-1", task.TaskId, CancellationToken.None);
        Assert.AreEqual(2, comments.Count);
        Assert.AreEqual(first.CommentId, comments[0].CommentId);
        Assert.AreEqual(TaskCommentAuthorKind.User, comments[0].AuthorKind);
        Assert.AreEqual("user-1", comments[0].AuthorId);
        Assert.AreEqual("第一条", comments[0].Content);
        Assert.AreEqual(second.CommentId, comments[1].CommentId);
        Assert.AreEqual(TaskCommentAuthorKind.Agent, comments[1].AuthorKind);
        Assert.AreEqual("第二条", comments[1].Content);

        // 工作区/任务隔离
        Assert.AreEqual(0, (await _store.ListCommentsAsync("ws-other", task.TaskId, CancellationToken.None)).Count);
        Assert.AreEqual(0, (await _store.ListCommentsAsync("ws-1", "missing", CancellationToken.None)).Count);
    }

    // ── helpers ─────────────────────────────────────────────────────

    private static CreateTaskRequest NewRequest(
        string workspaceId = "ws-1",
        string title = "Task",
        TaskPriority priority = TaskPriority.P3,
        long sortOrder = 0)
        => new CreateTaskRequest
        {
            WorkspaceId = workspaceId,
            Title = title,
            Priority = priority,
            SortOrder = sortOrder,
        };

    private async Task<long> CountTasksAsync()
        => await ExecuteScalarInt64Async("SELECT COUNT(*) FROM workspace_tasks");

    private async Task<long> CountAllEventsAsync()
        => await ExecuteScalarInt64Async("SELECT COUNT(*) FROM task_events");

    private async Task<long> CountEventsAsync(string taskId)
        => await ExecuteScalarInt64Async(
            "SELECT COUNT(*) FROM task_events WHERE task_id = @taskId",
            ("@taskId", taskId));

    private async Task<TaskEventType> GetLastEventTypeAsync(string taskId)
        => (TaskEventType)await ExecuteScalarInt64Async(
            "SELECT event_type FROM task_events WHERE task_id = @taskId ORDER BY sequence DESC LIMIT 1",
            ("@taskId", taskId));

    private async Task<long[]> GetSequencesAsync(string taskId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sequence FROM task_events WHERE task_id = @taskId ORDER BY sequence ASC";
        cmd.Parameters.AddWithValue("@taskId", taskId);

        var list = new List<long>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(reader.GetInt64(0));
        }

        return list.ToArray();
    }

    private async Task SetStatusAsync(string taskId, WorkspaceTaskStatus status)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE workspace_tasks SET status = @status WHERE task_id = @taskId";
        cmd.Parameters.AddWithValue("@status", (int)status);
        cmd.Parameters.AddWithValue("@taskId", taskId);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> ExecuteScalarInt64Async(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var p in parameters)
        {
            cmd.Parameters.AddWithValue(p.Name, p.Value ?? DBNull.Value);
        }

        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
}
