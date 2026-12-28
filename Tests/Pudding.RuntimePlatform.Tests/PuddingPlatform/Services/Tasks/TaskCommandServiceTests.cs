using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>
/// TB-03: TaskCommandService 单元测试（SQLite 文件临时库，EnsureCreated 建表，真实 Store + 真实 Service）。
/// 覆盖契约§八的 Command 语义（Assign/RunNow/Reopen/Archive/Cancel）、CAS/非法转换/未找到、wire 映射。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class TaskCommandServiceTests
{
    private const string WorkspaceId = "ws-1";

    private string _testRoot = null!;
    private PlatformDbContextFactory _dbFactory = null!;
    private SqliteWorkspaceTaskStore _store = null!;
    private TaskCommandService _service = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _testRoot = Path.Combine(
            Path.GetTempPath(),
            "PuddingAgent",
            "task-command-tests",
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
        _service = new TaskCommandService(_store, _dbFactory);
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

    // ── 5. Assign：Ready→Reserved + 建 Assignment + active_assignment_id ──

    [TestMethod]
    public async Task Assign_ReadyToReserved_CreatesReservedAssignmentAndSetsActiveId()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Ready);

        var result = await _service.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Assign, expectedVersion: 1, agentId: "agent-1");

        Assert.AreEqual(WorkspaceTaskStatus.Reserved, result.Status);
        Assert.AreEqual(2, result.Version);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.ActiveAssignmentId));

        var attempts = await GetAttemptsAsync(task.TaskId);
        Assert.AreEqual(1, attempts.Count);
        Assert.AreEqual(AssignmentAttemptStatus.Reserved, attempts[0].Status);
        Assert.AreEqual("agent-1", attempts[0].AgentId);
        Assert.AreEqual(1, attempts[0].AttemptNumber);
        Assert.IsNull(attempts[0].ReleasedAtUtc);
        Assert.AreEqual(result.ActiveAssignmentId, attempts[0].AttemptId);

        var events = await GetEventsAsync(task.TaskId);
        Assert.AreEqual(TaskEventType.TaskReserved, events[^1].EventType);
        Assert.AreEqual(result.ActiveAssignmentId, events[^1].AssignmentId);
        Assert.AreEqual("agent-1", events[^1].AgentId);
    }

    // ── 6. RunNow：Deferred→Reserved + 建 Assignment + windowDecision ──

    [TestMethod]
    public async Task RunNow_DeferredToReserved_RecordsWindowDecision()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Deferred);

        var result = await _service.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.RunNow, expectedVersion: 1,
            agentId: "agent-2", windowDecision: "allowed_user_direct");

        Assert.AreEqual(WorkspaceTaskStatus.Reserved, result.Status);

        var attempt = (await GetAttemptsAsync(task.TaskId)).Single();
        Assert.AreEqual(AssignmentAttemptStatus.Reserved, attempt.Status);
        Assert.AreEqual("allowed_user_direct", attempt.WindowDecision);
        Assert.AreEqual("agent-2", attempt.AgentId);
    }

    // ── 7. Reopen：Failed→Ready + version 递增 + task.reopened 事件 ──

    [TestMethod]
    public async Task Reopen_FailedToReady_IncrementsVersionAndAppendsReopenedEvent()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Failed);

        var result = await _service.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Reopen, expectedVersion: 1);

        Assert.AreEqual(WorkspaceTaskStatus.Ready, result.Status);
        Assert.AreEqual(2, result.Version);

        var events = await GetEventsAsync(task.TaskId);
        Assert.AreEqual(TaskEventType.TaskReopened, events[^1].EventType);
        Assert.AreEqual(2, events[^1].Sequence);
    }

    // ── 8. Archive：Completed→Archived ──

    [TestMethod]
    public async Task Archive_CompletedToArchived_SetsArchivedAt()
    {
        var task = await CreateTaskAsync();
        task = await VerifiedTaskFixture.CompleteAsync(_dbFactory, task.TaskId);

        var result = await _service.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Archive, expectedVersion: task.Version);

        Assert.AreEqual(WorkspaceTaskStatus.Archived, result.Status);
        Assert.AreEqual(task.Version + 1, result.Version);
        Assert.IsNotNull(result.ArchivedAtUtc);
    }

    // ── 9. Cancel：InProgress→Cancelled + 释放 active Assignment ──

    [TestMethod]
    public async Task Close_BlockedUntilStop_RecordsNeitherCancellationNorCompletion()
    {
        var task = await CreateTaskAsync();
        await SeedActiveAssignmentAsync(task.TaskId, "agent-3");
        var error = await Assert.ThrowsAsync<TaskStoreException>(() => _service.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Close, expectedVersion: 1, reason: "放弃", updatedBy: "admin"));
        StringAssert.Contains(error.Message, "请先停止执行");
        Assert.IsNull((await GetAttemptsAsync(task.TaskId)).Single().ReleasedAtUtc);
        var stopped = await _service.StopAsync(WorkspaceId, task.TaskId, 1, "admin", default);
        Assert.AreEqual(WorkspaceTaskStatus.Blocked, stopped.Status);
        Assert.IsNull(stopped.ActiveAssignmentId);
        var closed = await _service.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Close,
            expectedVersion: 2, reason: "放弃", updatedBy: "admin");
        Assert.AreEqual(WorkspaceTaskStatus.Closed, closed.Status);
        Assert.AreEqual(3, closed.Version);
        Assert.IsNull(closed.CompletedAtUtc);
        Assert.IsNull(closed.ActiveAssignmentId);
        Assert.IsNotNull((await GetAttemptsAsync(task.TaskId)).Single().ReleasedAtUtc);
        Assert.AreEqual("task.closed", TaskWireMaps.EventTypeToString((await GetEventsAsync(task.TaskId))[^1].EventType));
    }

    [TestMethod]
    public async Task Cancel_RequiresIndependentStopFirst()
    {
        var task = await CreateTaskAsync();
        var attemptId = await SeedActiveAssignmentAsync(task.TaskId, "agent-3");

        await Assert.ThrowsAsync<TaskStoreException>(() => _service.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Cancel, expectedVersion: 1));
        await _service.StopAsync(WorkspaceId, task.TaskId, 1, "admin", default);
        var result = await _service.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Cancel, expectedVersion: 2);

        Assert.AreEqual(WorkspaceTaskStatus.Cancelled, result.Status);
        Assert.IsNull(result.ActiveAssignmentId);

        var attempt = (await GetAttemptsAsync(task.TaskId)).Single();
        Assert.AreEqual(attemptId, attempt.AttemptId);
        Assert.IsNotNull(attempt.ReleasedAtUtc);

        var events = await GetEventsAsync(task.TaskId);
        Assert.AreEqual(TaskEventType.TaskCancelled, events[^1].EventType);
    }

    // ── 非法转换 / CAS 冲突 / 未找到 ──

    [TestMethod]
    public async Task ApplyCommand_InvalidTransition_Throws()
    {
        var task = await CreateTaskAsync(); // Backlog

        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Assign, expectedVersion: 1, agentId: "agent-1"));

        Assert.AreEqual(TaskErrorCode.TaskInvalidTransition, ex.ErrorCode);
    }

    [TestMethod]
    public async Task ApplyCommand_VersionConflict_ThrowsWithActualVersion()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Ready);

        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Assign, expectedVersion: 99, agentId: "agent-1"));

        Assert.AreEqual(TaskErrorCode.TaskVersionConflict, ex.ErrorCode);
        Assert.AreEqual(99, ex.ExpectedVersion);
        Assert.AreEqual(1, ex.ActualVersion);
    }

    [TestMethod]
    public async Task ApplyCommand_NotFound_Throws()
    {
        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.ApplyCommandAsync(WorkspaceId, "missing", TaskCommand.Cancel, expectedVersion: 1));

        Assert.AreEqual(TaskErrorCode.TaskNotFound, ex.ErrorCode);
    }

    // ── B1：PATCH 可选 status 字段（显式状态迁移，严格 CanTransition 校验）──

    [TestMethod]
    public async Task Patch_BacklogToReady_MigratesStatusAndAppendsReadyEvent()
    {
        var task = await CreateTaskAsync();

        var result = await _service.PatchAsync(
            WorkspaceId, task.TaskId, expectedVersion: 1,
            title: null, description: null, acceptanceCriteria: null,
            priority: null, executionWindow: null,
            preferredAgentId: null, notBeforeUtc: null, dueAtUtc: null, sortOrder: null,
            status: WorkspaceTaskStatus.Ready);

        Assert.AreEqual(WorkspaceTaskStatus.Ready, result.Status);
        Assert.AreEqual(2, result.Version);

        var events = await GetEventsAsync(task.TaskId);
        Assert.AreEqual(TaskEventType.TaskReady, events[^1].EventType);
        Assert.AreEqual(2, events[^1].Sequence);
    }

    // ── Card 4ed930e7-②：PATCH 完成旁路防护 ──
    // 执行中任务（Assigned/InProgress，无论是否仍持有 active assignment——含 orphaned
    // claim 形态）不得经通用 PATCH 写成 Completed；完成事实只能经 TaskAgentCommandService
    // disposition / TaskCompletionSettlementService 唯一路径产生。

    [TestMethod]
    public async Task Patch_AssignedTaskWithoutAssignment_ToCompleted_IsRejected()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Assigned);

        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.PatchAsync(
                WorkspaceId, task.TaskId, expectedVersion: 1,
                title: null, description: null, acceptanceCriteria: null,
                priority: null, executionWindow: null,
                preferredAgentId: null, notBeforeUtc: null, dueAtUtc: null, sortOrder: null,
                status: WorkspaceTaskStatus.Completed));

        Assert.AreEqual(TaskErrorCode.CompletionRequiresGate, ex.ErrorCode);
        await AssertNoCompletionFactsAsync(task.TaskId, WorkspaceTaskStatus.Assigned, expectedVersion: 1);
    }

    [TestMethod]
    public async Task Patch_InProgressTaskWithoutAssignment_ToCompleted_IsRejected()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.InProgress);

        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.PatchAsync(
                WorkspaceId, task.TaskId, expectedVersion: 1,
                title: null, description: null, acceptanceCriteria: null,
                priority: null, executionWindow: null,
                preferredAgentId: null, notBeforeUtc: null, dueAtUtc: null, sortOrder: null,
                status: WorkspaceTaskStatus.Completed));

        Assert.AreEqual(TaskErrorCode.CompletionRequiresGate, ex.ErrorCode);
        await AssertNoCompletionFactsAsync(task.TaskId, WorkspaceTaskStatus.InProgress, expectedVersion: 1);
    }

    [TestMethod]
    public async Task Patch_InProgressTaskWithActiveAssignment_ToCompleted_IsRejected()
    {
        var task = await CreateTaskAsync();
        await SeedActiveAssignmentAsync(task.TaskId, "agent-3");

        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.PatchAsync(
                WorkspaceId, task.TaskId, expectedVersion: 1,
                title: null, description: null, acceptanceCriteria: null,
                priority: null, executionWindow: null,
                preferredAgentId: null, notBeforeUtc: null, dueAtUtc: null, sortOrder: null,
                status: WorkspaceTaskStatus.Completed));

        Assert.AreEqual(TaskErrorCode.CompletionRequiresGate, ex.ErrorCode);
        await AssertNoCompletionFactsAsync(task.TaskId, WorkspaceTaskStatus.InProgress, expectedVersion: 1);
    }

    private async Task AssertNoCompletionFactsAsync(
        string taskId,
        WorkspaceTaskStatus expectedStatus,
        int expectedVersion)
    {
        var after = await _store.GetTaskAsync(WorkspaceId, taskId);
        Assert.IsNotNull(after);
        Assert.AreEqual(expectedStatus, after.Status);
        Assert.AreEqual(expectedVersion, after.Version);
        Assert.IsNull(after.CompletedAtUtc);

        var events = await GetEventsAsync(taskId);
        CollectionAssert.DoesNotContain(
            events.Select(e => e.EventType).ToArray(),
            TaskEventType.TaskCompleted);
    }

    [TestMethod]
    public async Task Patch_AssignedTaskWithActiveAssignment_ToCompleted_IsRejected()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Ready);
        var assigned = await _service.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Assign, expectedVersion: 1, agentId: "agent-1");

        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.PatchAsync(
                WorkspaceId, task.TaskId, expectedVersion: assigned.Version,
                title: null, description: null, acceptanceCriteria: null,
                priority: null, executionWindow: null,
                preferredAgentId: null, notBeforeUtc: null, dueAtUtc: null, sortOrder: null,
                status: WorkspaceTaskStatus.Completed));

        Assert.AreEqual(TaskErrorCode.CompletionRequiresGate, ex.ErrorCode);
    }

    [TestMethod]
    public async Task Patch_BacklogToInProgress_ThrowsInvalidTransition()
    {
        var task = await CreateTaskAsync(); // Backlog

        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.PatchAsync(
                WorkspaceId, task.TaskId, expectedVersion: 1,
                title: null, description: null, acceptanceCriteria: null,
                priority: null, executionWindow: null,
                preferredAgentId: null, notBeforeUtc: null, dueAtUtc: null, sortOrder: null,
                status: WorkspaceTaskStatus.InProgress));

        Assert.AreEqual(TaskErrorCode.TaskInvalidTransition, ex.ErrorCode);
    }

    [TestMethod]
    public async Task Patch_FailedToReady_ThrowsInvalidTransition()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Failed);

        var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() =>
            _service.PatchAsync(
                WorkspaceId, task.TaskId, expectedVersion: 1,
                title: null, description: null, acceptanceCriteria: null,
                priority: null, executionWindow: null,
                preferredAgentId: null, notBeforeUtc: null, dueAtUtc: null, sortOrder: null,
                status: WorkspaceTaskStatus.Ready));

        Assert.AreEqual(TaskErrorCode.TaskInvalidTransition, ex.ErrorCode);
    }

    [TestMethod]
    public async Task Patch_CompletedToArchived_MigratesStatusAndSetsArchivedAt()
    {
        var task = await CreateTaskAsync();
        task = await VerifiedTaskFixture.CompleteAsync(_dbFactory, task.TaskId);

        var result = await _service.PatchAsync(
            WorkspaceId, task.TaskId, expectedVersion: task.Version,
            title: null, description: null, acceptanceCriteria: null,
            priority: null, executionWindow: null,
            preferredAgentId: null, notBeforeUtc: null, dueAtUtc: null, sortOrder: null,
            status: WorkspaceTaskStatus.Archived);

        Assert.AreEqual(WorkspaceTaskStatus.Archived, result.Status);
        Assert.IsNotNull(result.ArchivedAtUtc);
    }

    [TestMethod]
    public async Task Patch_WithoutStatus_KeepsStatusAndUpdatesFields()
    {
        var task = await CreateTaskAsync();

        var result = await _service.PatchAsync(
            WorkspaceId, task.TaskId, expectedVersion: 1,
            title: "renamed", description: null, acceptanceCriteria: null,
            priority: null, executionWindow: null,
            preferredAgentId: null, notBeforeUtc: null, dueAtUtc: null, sortOrder: null,
            status: null);

        Assert.AreEqual(WorkspaceTaskStatus.Backlog, result.Status);
        Assert.AreEqual("renamed", result.Title);
        Assert.AreEqual(2, result.Version);
    }

    // ── 10. wire 映射：枚举 ↔ wire 双向一致（含未知 fail-closed）──

    [TestMethod]
    public void WireMaps_StatusRoundTrip_AllValues()
    {
        foreach (WorkspaceTaskStatus status in Enum.GetValues<WorkspaceTaskStatus>())
        {
            var wire = TaskWireMaps.StatusToString(status);
            Assert.AreEqual(status, TaskWireMaps.StatusFromString(wire));
        }
    }

    [TestMethod]
    public void WireMaps_PriorityAndWindowRoundTrip()
    {
        foreach (TaskPriority p in Enum.GetValues<TaskPriority>())
        {
            Assert.AreEqual(p, TaskWireMaps.PriorityFromString(TaskWireMaps.PriorityToString(p)));
        }

        foreach (TaskExecutionWindow w in Enum.GetValues<TaskExecutionWindow>())
        {
            Assert.AreEqual(w, TaskWireMaps.ExecutionWindowFromString(TaskWireMaps.ExecutionWindowToString(w)));
        }

        foreach (WorkItemKind k in Enum.GetValues<WorkItemKind>())
        {
            Assert.AreEqual(k, TaskWireMaps.WorkItemKindFromString(TaskWireMaps.WorkItemKindToString(k)));
        }
    }

    [TestMethod]
    public void WireMaps_UnknownValue_FailsClosed()
    {
        var statusEx = Assert.ThrowsExactly<TaskStoreException>(() => TaskWireMaps.StatusFromString("Bogus"));
        Assert.AreEqual(TaskErrorCode.TaskInvalidTransition, statusEx.ErrorCode);

        Assert.ThrowsExactly<TaskStoreException>(() => TaskWireMaps.PriorityFromString("p9"));
        Assert.ThrowsExactly<TaskStoreException>(() => TaskWireMaps.ExecutionWindowFromString("weekends"));
        Assert.ThrowsExactly<TaskStoreException>(() => TaskWireMaps.WorkItemKindFromString("feature"));
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("live")]
    public async Task Stop_DoesNotReleaseOwnerWithoutTerminalReceipt(string scenario)
    {
        var task = await CreateTaskAsync();
        var assignment = await SeedActiveAssignmentAsync(task.TaskId, "agent-3");
        await using var db = await _dbFactory.CreateDbContextAsync();
        db.TaskExecutionBindings.Add(new TaskExecutionBindingEntity
        {
            TaskId = task.TaskId, AssignmentId = assignment, DeliveryId = "delivery",
            ExecutionId = "run", StartedAtUtc = DateTimeOffset.UtcNow, BoundAtUtc = DateTimeOffset.UtcNow
        });
        if (scenario == "live")
            db.ExecutionRuns.Add(new ExecutionRunEntity
            {
                RunId = "run", ConversationId = "conversation", CommandId = "orphan", Status = "running"
            });
        await db.SaveChangesAsync();
        var ex = await Assert.ThrowsAsync<TaskStoreException>(() =>
            _service.StopAsync(WorkspaceId, task.TaskId, 1, "admin", default));
        StringAssert.Contains(ex.Message, "无法确认退出");
        Assert.AreEqual(assignment, (await _store.GetTaskAsync(WorkspaceId, task.TaskId))!.ActiveAssignmentId);
        Assert.IsNull((await db.TaskAssignmentAttempts.SingleAsync()).ReleasedAtUtc);
        await AssertNoCompletionFactsAsync(task.TaskId, WorkspaceTaskStatus.InProgress, 1);
    }

    [TestMethod]
    public async Task Close_UnknownPipelineStateCannotBeTreatedAsIdle()
    {
        var task = await CreateTaskAsync();
        await using var db = await _dbFactory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE pipeline_runs RENAME TO unreadable_runs");
        var denied = await Assert.ThrowsAsync<TaskStoreException>(() => _service.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Close, 1, reason: "放弃", updatedBy: "admin"));
        StringAssert.Contains(denied.Message, "暂时无法核实");
        await AssertNoCompletionFactsAsync(task.TaskId, WorkspaceTaskStatus.Backlog, 1);
    }

    [TestMethod]
    [DataRow("auto")]
    [DataRow("child")]
    [DataRow("criteria")]
    [DataRow("released")]
    [DataRow("pending")]
    public async Task Discussion_RequiresNoExecutionObligationsOrHistory(string scenario)
    {
        var task = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId, Title = "讨论", AutoDispatchEnabled = scenario == "auto",
            AcceptanceCriteria = scenario == "criteria" ? "提交报告" : null
        });
        await using var db = await _dbFactory.CreateDbContextAsync();
        if (scenario == "child")
        {
            var child = await CreateTaskAsync();
            await db.Database.ExecuteSqlAsync($"UPDATE workspace_tasks SET parent_task_id={task.TaskId} WHERE task_id={child.TaskId}");
        }
        if (scenario == "pending")
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO gate_runs(gate_run_id,workspace_id,action,target_kind,target_id,delivery_revision,
                    contract_version,policy_version,initiator,source,snapshot_json,required_checks_json,created_at_utc)
                VALUES('pending',{WorkspaceId},'complete','task',{task.TaskId},1,'contract',1,'owner','post','[]','["A"]',datetime('now'))
                """);
        }
        if (scenario == "released")
        {
            await SeedActiveAssignmentAsync(task.TaskId, "agent");
            var attempt = await db.TaskAssignmentAttempts.SingleAsync();
            attempt.ReleasedAtUtc = DateTimeOffset.UtcNow;
            var item = await db.WorkspaceTasks.SingleAsync();
            item.Status = WorkspaceTaskStatus.Backlog;
            item.ActiveAssignmentId = null;
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<TaskStoreException>(() =>
            _service.ConcludeAsync(WorkspaceId, task.TaskId, 1, "admin", true, default));
        await AssertNoCompletionFactsAsync(task.TaskId, WorkspaceTaskStatus.Backlog, 1);
    }

    [TestMethod]
    [DataRow("valid")]
    [DataRow("multi")]
    [DataRow("missing")]
    [DataRow("stale")]
    [DataRow("revoked")]
    [DataRow("pending")]
    [DataRow("approval")]
    [DataRow("child")]
    [DataRow("device")]
    [DataRow("measured")]
    [DataRow("fingerprint")]
    [DataRow("duplicate")]
    [DataRow("unavailable")]
    [DataRow("failedReport")]
    public async Task Acceptance_RequiresCurrentCompleteTrustedEvidence(string scenario)
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Ready);
        await using var db = await _dbFactory.CreateDbContextAsync();
        var id = task.TaskId;
        var version = scenario == "stale" ? 2 : 1;
        var revoked = scenario == "revoked" ? 1 : 0;
        var requirement = scenario switch
        {
            "device" => "真机实测",
            "measured" => "实测并记录服务端响应时间",
            _ => "产物存在"
        };
        var criteria = System.Text.Json.JsonSerializer.Serialize(new[] {
            new { id = "A", requirement, kind = "file-evidence" },
            new { id = "B", requirement = "报告存在", kind = "file-evidence" }
        });
        string[] required = scenario == "multi" ? ["A", "B", "B2"] : ["A", "B"];
        var checks = System.Text.Json.JsonSerializer.Serialize(required.Select(key =>
            new { checkId = key, criterionId = key[..1], definitionHash = "hash", inputFingerprint = "v1", kind = "file-evidence" }));
        string[] keys = scenario switch { "missing" => ["A"], "duplicate" => ["A", "A", "B"], _ => required };
        var reports = System.Text.Json.JsonSerializer.Serialize(keys.Select(key => new {
            checkId = key, criterionId = key[..1], definitionHash = "hash", runnerId = "goal-check-runner",
            status = scenario == "pending" ? "pending" : "passed", evidenceRefs = new[] { "file:simulation" },
            evidenceUnavailable = scenario == "unavailable", failureCode = scenario == "failedReport" ? "failed" : null,
            inputFingerprint = scenario == "fingerprint" ? "v0" : "v1"
        }));
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_acceptance_evidence(workspace_id,task_id,task_version,verification_id,
                criteria_json,checks_json,reports_json,revoked)
            VALUES({WorkspaceId},{id},{version},'receipt',{criteria},{checks},{reports},{revoked})
            """);
        if (scenario == "approval")
            await db.Database.ExecuteSqlAsync($"UPDATE workspace_tasks SET blocker_kind='approval_required' WHERE task_id={id}");
        if (scenario == "child")
        {
            var child = await CreateTaskAsync();
            await db.Database.ExecuteSqlAsync($"UPDATE workspace_tasks SET parent_task_id={id} WHERE task_id={child.TaskId}");
        }
        var direct = await Assert.ThrowsAsync<TaskStoreException>(() => _service.PatchAsync(
            WorkspaceId, id, 1, null, null, null, null, null, null, null, null, null, WorkspaceTaskStatus.Completed));
        Assert.AreEqual(TaskErrorCode.CompletionRequiresGate, direct.ErrorCode);
        Task<WorkspaceTask> Accept() => _service.ConcludeAsync(WorkspaceId, id, 1, "admin", false, default);
        if (scenario is "valid" or "multi" or "measured")
        {
            var result = await Accept();
            Assert.AreEqual(WorkspaceTaskStatus.Completed, result.Status);
            Assert.IsNotNull(result.CompletedAtUtc);
            await Assert.ThrowsAsync<TaskStoreException>(Accept);
            var e = (await GetEventsAsync(id)).Single(x => x.EventType == TaskEventType.TaskCompleted);
            Assert.AreEqual("receipt", e.CorrelationId);
            var written = await db.Database.SqlQueryRaw<string>(
                "SELECT check_id AS Value FROM gate_check_results").ToArrayAsync();
            CollectionAssert.AreEquivalent(required, written);
        }
        else
        {
            var denied = await Assert.ThrowsAsync<TaskStoreException>(Accept);
            StringAssert.Contains(denied.Message, scenario switch
            {
                "device" => "真机实测", "child" => "子任务", "approval" => "审批", "missing" => "B 缺少", _ => "还差"
            });
            await AssertNoCompletionFactsAsync(id, WorkspaceTaskStatus.Ready, 1);
        }
    }

    // ── WM-1R: PatchAsync 显式状态迁移分支校验 module_id / milestone_id ──

    [TestMethod]
    public async Task Patch_WithStatusTransition_RejectsMissingOrCrossWorkspaceModuleAndMilestone()
    {
        var task = await CreateTaskAsync("带引用迁移");
        var otherModuleId = "mod-other-ws";
        var otherMilestoneId = "ms-other-ws";
        var validModuleId = "mod-ws-1";
        var validMilestoneId = "ms-ws-1";
        var now = DateTimeOffset.UtcNow;

        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.TaskModules.AddRange(
                new WorkspaceTaskModuleEntity { ModuleId = otherModuleId, WorkspaceId = "ws-other", Name = "Other", CreatedAtUtc = now, UpdatedAtUtc = now },
                new WorkspaceTaskModuleEntity { ModuleId = validModuleId, WorkspaceId = WorkspaceId, Name = "Valid", CreatedAtUtc = now, UpdatedAtUtc = now });
            db.TaskMilestones.AddRange(
                new WorkspaceTaskMilestoneEntity { MilestoneId = otherMilestoneId, WorkspaceId = "ws-other", Title = "Other", CreatedAtUtc = now, UpdatedAtUtc = now },
                new WorkspaceTaskMilestoneEntity { MilestoneId = validMilestoneId, WorkspaceId = WorkspaceId, Title = "Valid", CreatedAtUtc = now, UpdatedAtUtc = now });
            await db.SaveChangesAsync();
        }

        foreach (var badModule in new[] { "missing-mod", otherModuleId })
        {
            var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() => _service.PatchAsync(
                WorkspaceId, task.TaskId, task.Version,
                null, null, null, null, null, null, null, null, null,
                status: WorkspaceTaskStatus.Ready,
                moduleId: badModule));
            Assert.AreEqual(TaskErrorCode.TaskModuleNotFound, ex.ErrorCode);
        }

        foreach (var badMilestone in new[] { "missing-ms", otherMilestoneId })
        {
            var ex = await Assert.ThrowsExactlyAsync<TaskStoreException>(() => _service.PatchAsync(
                WorkspaceId, task.TaskId, task.Version,
                null, null, null, null, null, null, null, null, null,
                status: WorkspaceTaskStatus.Ready,
                milestoneId: badMilestone));
            Assert.AreEqual(TaskErrorCode.TaskMilestoneNotFound, ex.ErrorCode);
        }

        // 被拒绝后原状态与版本均未变动
        var unchanged = await _store.GetTaskAsync(WorkspaceId, task.TaskId);
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, unchanged!.Status);
        Assert.AreEqual(task.Version, unchanged.Version);
        Assert.IsNull(unchanged.ModuleId);
        Assert.IsNull(unchanged.MilestoneId);

        // 同工作区合法引用 + 状态迁移可原子成功
        var ok = await _service.PatchAsync(
            WorkspaceId, task.TaskId, task.Version,
            null, null, null, null, null, null, null, null, null,
            status: WorkspaceTaskStatus.Ready,
            moduleId: validModuleId,
            milestoneId: validMilestoneId);
        Assert.AreEqual(WorkspaceTaskStatus.Ready, ok.Status);
        Assert.AreEqual(validModuleId, ok.ModuleId);
        Assert.AreEqual(validMilestoneId, ok.MilestoneId);
    }

    // ── helpers ─────────────────────────────────────────────

    private async Task<WorkspaceTask> CreateTaskAsync(string title = "Task")
        => await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId,
            Title = title,
        });

    private async Task SetStatusAsync(string taskId, WorkspaceTaskStatus status)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var entity = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == taskId);
        entity.Status = status;
        await db.SaveChangesAsync();
    }

    private async Task<string> SeedActiveAssignmentAsync(string taskId, string agentId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var attempt = new TaskAssignmentAttemptEntity
        {
            AttemptId = "attempt-seed",
            TaskId = taskId,
            WorkspaceId = WorkspaceId,
            AgentId = agentId,
            AttemptNumber = 1,
            Status = AssignmentAttemptStatus.InProgress,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            ActiveAtUtc = DateTimeOffset.UtcNow,
            ReleasedAtUtc = null,
        };
        db.TaskAssignmentAttempts.Add(attempt);
        var entity = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == taskId);
        entity.Status = WorkspaceTaskStatus.InProgress;
        entity.ActiveAssignmentId = attempt.AttemptId;
        await db.SaveChangesAsync();
        return attempt.AttemptId;
    }

    private async Task<List<TaskEventEntity>> GetEventsAsync(string taskId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.TaskEvents
            .Where(e => e.TaskId == taskId)
            .OrderBy(e => e.Sequence)
            .ToListAsync();
    }

    private async Task<List<TaskAssignmentAttemptEntity>> GetAttemptsAsync(string taskId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.TaskAssignmentAttempts
            .Where(a => a.TaskId == taskId)
            .OrderBy(a => a.AttemptNumber)
            .ToListAsync();
    }
}
