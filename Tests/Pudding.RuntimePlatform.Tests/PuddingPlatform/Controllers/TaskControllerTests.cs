using System.Security.Claims;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingPlatform.Services;
using PuddingPlatform.Services.MessageFabric;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Tasks;
using PuddingPlatformTests.Services.Tasks;

namespace PuddingPlatformTests.Controllers;

/// <summary>
/// TB-03: TaskController 单元测试（SQLite 文件临时库 + EnsureCreated，真实 Store + Service + Controller）。
/// 覆盖契约§八 11 项（Create/Get/PATCH CAS/PATCH 非法转换/Assign/RunNow/Reopen/Archive/Cancel/错误协议）。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed partial class TaskControllerTests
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
            "task-controller-tests",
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

    // ── 1. Create → 201 + Backlog + Backlog + version=1 ──

    [TestMethod]
    public async Task Create_Returns201BacklogVersion1()
    {
        var controller = CreateController();

        var result = await controller.Create(WorkspaceId, new CreateTaskDto
        {
            Title = "My Task",
            Priority = "p1",
        }, CancellationToken.None);

        var created = Assert.IsInstanceOfType<CreatedAtActionResult>(result.Result);
        Assert.AreEqual(201, created.StatusCode);
        var dto = Assert.IsInstanceOfType<TaskDto>(created.Value);
        Assert.AreEqual(WorkspaceId, dto.WorkspaceId);
        Assert.AreEqual("Backlog", dto.Status);
        Assert.AreEqual("Backlog", dto.BoardColumn);
        Assert.AreEqual("p1", dto.Priority);
        Assert.AreEqual("inherit", dto.ExecutionWindow);
        Assert.AreEqual(1, dto.Version);
    }

    [TestMethod]
    public async Task Create_ConcurrentRetriesAreScopedToWorkspaceAndAuthor()
    {
        var signal = new Mock<IOutboxCommitSignal>();
        _store = new SqliteWorkspaceTaskStore(_dbFactory, signal.Object);
        var draft = new CreateTaskDto { Title = "重试", ClientRequestId = "one" };
        async Task<string> Create(string ws, string user)
        {
            var result = await CreateController(userId: user).Create(ws, draft);
            var created = Assert.IsInstanceOfType<CreatedAtActionResult>(result.Result);
            return Assert.IsInstanceOfType<TaskDto>(created.Value).TaskId;
        }

        var ids = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Create(WorkspaceId, "a"))));
        Assert.AreEqual(1, ids.Distinct().Count());
        signal.Verify(s => s.Notify(), Times.Once);
        Assert.AreNotEqual(ids[0], await Create(WorkspaceId, "b"));
        Assert.AreNotEqual(ids[0], await Create("ws-2", "a"));
        await using var db = await _dbFactory.CreateDbContextAsync();
        Assert.AreEqual(3, await db.WorkspaceTasks.CountAsync());
    }

    [TestMethod]
    public async Task Create_LateRetryAfterHardDeleteDoesNotRecreateCard()
    {
        var controller = CreateController(userId: "a");
        var draft = new CreateTaskDto { Title = "撤销", ClientRequestId = "cancelled" };
        var created = Assert.IsInstanceOfType<CreatedAtActionResult>((await controller.Create(WorkspaceId, draft)).Result);
        var taskId = Assert.IsInstanceOfType<TaskDto>(created.Value).TaskId;
        await controller.Delete(WorkspaceId, taskId);

        var retry = await controller.Create(WorkspaceId, draft);
        Assert.AreEqual(404, Assert.IsInstanceOfType<ObjectResult>(retry.Result).StatusCode);
        await using var db = await _dbFactory.CreateDbContextAsync();
        Assert.AreEqual(0, await db.WorkspaceTasks.CountAsync());
    }

    // ── 1b. TB-10：origin 默认 Manual + created_by/updated_by 身份贯通 ──

    [TestMethod]
    public async Task Create_WithAuthenticatedUser_SetsOriginAndAuditFields()
    {
        var controller = CreateController(userId: "user-42");

        var result = await controller.Create(WorkspaceId, new CreateTaskDto
        {
            Title = "audited task",
        }, CancellationToken.None);

        var created = Assert.IsInstanceOfType<CreatedAtActionResult>(result.Result);
        var dto = Assert.IsInstanceOfType<TaskDto>(created.Value);
        Assert.AreEqual("task.manual", dto.Origin);
        Assert.AreEqual("user-42", dto.CreatedBy);
        Assert.AreEqual("user-42", dto.UpdatedBy);
    }

    [TestMethod]
    public async Task Create_WithoutUser_SetsOriginManualAndNullAudit()
    {
        var controller = CreateController();

        var result = await controller.Create(WorkspaceId, new CreateTaskDto
        {
            Title = "anonymous task",
        }, CancellationToken.None);

        var created = Assert.IsInstanceOfType<CreatedAtActionResult>(result.Result);
        var dto = Assert.IsInstanceOfType<TaskDto>(created.Value);
        Assert.AreEqual("task.manual", dto.Origin);
        Assert.IsNull(dto.CreatedBy);
        Assert.IsNull(dto.UpdatedBy);
    }

    [TestMethod]
    public async Task Patch_WithAuthenticatedUser_SetsUpdatedByOnly()
    {
        var task = await CreateTaskAsync();
        var controller = CreateController(userId: "user-42");

        var result = await controller.Patch(WorkspaceId, task.TaskId, new PatchTaskDto
        {
            ExpectedVersion = 1,
            Title = "renamed",
        }, CancellationToken.None);

        var dto = AssertOkDto(result);
        Assert.AreEqual("user-42", dto.UpdatedBy);
        Assert.IsNull(dto.CreatedBy);
    }

    // ── 2. Get 命中/未命中（404 + task.not_found）──

    [TestMethod]
    public async Task Get_ReturnsTaskOr404NotFound()
    {
        var task = await CreateTaskAsync();
        var controller = CreateController();

        var hit = await controller.Get(WorkspaceId, task.TaskId, CancellationToken.None);
        var ok = Assert.IsInstanceOfType<OkObjectResult>(hit.Result);
        Assert.AreEqual(task.TaskId, Assert.IsInstanceOfType<TaskDto>(ok.Value).TaskId);

        var miss = await controller.Get(WorkspaceId, "missing", CancellationToken.None);
        var err = AssertError(miss, 404);
        Assert.AreEqual("task.not_found", err.Code);
    }

    // ── 3. PATCH CAS 成功（version+1）/ 冲突（409 + actualVersion）──

    [TestMethod]
    public async Task Patch_Succeeds_IncrementsVersion()
    {
        var task = await CreateTaskAsync();
        var controller = CreateController();

        var result = await controller.Patch(WorkspaceId, task.TaskId, new PatchTaskDto
        {
            ExpectedVersion = 1,
            Title = "Renamed",
            Priority = "p0",
        }, CancellationToken.None);

        var dto = AssertOkDto(result);
        Assert.AreEqual(2, dto.Version);
        Assert.AreEqual("Renamed", dto.Title);
        Assert.AreEqual("p0", dto.Priority);
    }

    [TestMethod]
    public async Task Patch_VersionConflict_Returns409WithActualVersion()
    {
        var task = await CreateTaskAsync();
        await PatchToVersion2Async(task.TaskId);
        var controller = CreateController();

        var result = await controller.Patch(WorkspaceId, task.TaskId, new PatchTaskDto
        {
            ExpectedVersion = 1,
            Title = "stale",
        }, CancellationToken.None);

        var err = AssertError(result, 409);
        Assert.AreEqual("task.version_conflict", err.Code);
        Assert.AreEqual(1, err.ExpectedVersion);
        Assert.AreEqual(2, err.ActualVersion);
    }

    // ── 4. PATCH 非法转换（终态更新）→ 422 + task.invalid_transition ──

    [TestMethod]
    public async Task Patch_TerminalUpdate_Returns422InvalidTransition()
    {
        var task = await CreateTaskAsync();
        task = await VerifiedTaskFixture.CompleteAsync(_dbFactory, task.TaskId);
        var controller = CreateController();

        var result = await controller.Patch(WorkspaceId, task.TaskId, new PatchTaskDto
        {
            ExpectedVersion = task.Version,
            Title = "cannot update terminal",
        }, CancellationToken.None);

        var err = AssertError(result, 422);
        Assert.AreEqual("task.invalid_transition", err.Code);
    }

    // ── 5. Assign：Ready→Reserved + 建 Assignment + active_assignment_id ──

    [TestMethod]
    public async Task Assign_ReadyToReserved_ViaController()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Ready);
        var controller = CreateController();

        var result = await controller.Assign(WorkspaceId, task.TaskId, new AssignDto
        {
            AgentId = "agent-1",
            ExpectedVersion = 1,
        }, CancellationToken.None);

        var dto = AssertOkDto(result);
        Assert.AreEqual("Reserved", dto.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(dto.ActiveAssignmentId));

        var attempt = (await GetAttemptsAsync(task.TaskId)).Single();
        Assert.AreEqual(AssignmentAttemptStatus.Reserved, attempt.Status);
        Assert.AreEqual(dto.ActiveAssignmentId, attempt.AttemptId);
    }

    // ── 6. RunNow：Deferred→Reserved + windowDecision 记录 ──

    [TestMethod]
    public async Task RunNow_DeferredToReserved_ViaController()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Deferred);
        var controller = CreateController();

        var result = await controller.RunNow(WorkspaceId, task.TaskId, new RunNowDto
        {
            AgentId = "agent-2",
            ExpectedVersion = 1,
            WindowDecision = "allowed_user_direct",
        }, CancellationToken.None);

        var dto = AssertOkDto(result);
        Assert.AreEqual("Reserved", dto.Status);

        var attempt = (await GetAttemptsAsync(task.TaskId)).Single();
        Assert.AreEqual("allowed_user_direct", attempt.WindowDecision);
    }

    // ── 7. Reopen：Failed→Ready + version 递增 + task.reopened 事件 ──

    [TestMethod]
    public async Task Reopen_FailedToReady_ViaController()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Failed);
        var controller = CreateController();

        var result = await controller.Reopen(WorkspaceId, task.TaskId, new CommandDto
        {
            ExpectedVersion = 1,
        }, CancellationToken.None);

        var dto = AssertOkDto(result);
        Assert.AreEqual("Ready", dto.Status);
        Assert.AreEqual(2, dto.Version);

        var events = await GetEventsAsync(task.TaskId);
        Assert.AreEqual(TaskEventType.TaskReopened, events[^1].EventType);
    }

    // ── 8. Archive：Completed→Archived ──

    [TestMethod]
    public async Task Archive_CompletedToArchived_ViaController()
    {
        var task = await CreateTaskAsync();
        task = await VerifiedTaskFixture.CompleteAsync(_dbFactory, task.TaskId);
        var controller = CreateController();

        var result = await controller.Archive(WorkspaceId, task.TaskId, new CommandDto
        {
            ExpectedVersion = task.Version,
        }, CancellationToken.None);

        var dto = AssertOkDto(result);
        Assert.AreEqual("Archived", dto.Status);
        Assert.IsNotNull(dto.ArchivedAtUtc);
    }

    // ── 9. Cancel：InProgress→Cancelled + 释放 active Assignment ──

    [TestMethod]
    public async Task Cancel_InProgressToCancelled_ViaController()
    {
        var task = await CreateTaskAsync();
        await SeedActiveAssignmentAsync(task.TaskId, "agent-3");
        var controller = CreateController();

        await _service.StopAsync(WorkspaceId, task.TaskId, 1, "admin", default);
        var result = await controller.Cancel(WorkspaceId, task.TaskId, new CommandDto
        {
            ExpectedVersion = 2,
        }, CancellationToken.None);

        var dto = AssertOkDto(result);
        Assert.AreEqual("Cancelled", dto.Status);
        Assert.IsNull(dto.ActiveAssignmentId);

        var attempt = (await GetAttemptsAsync(task.TaskId)).Single();
        Assert.IsNotNull(attempt.ReleasedAtUtc);
    }

    // ── 10. Delete：智能删除（404/200 deleted/200 archived）──

    [TestMethod]
    public async Task Delete_Returns404ForMissingTask()
    {
        var controller = CreateController();

        var miss = await controller.Delete(WorkspaceId, "missing", CancellationToken.None);
        var missObj = Assert.IsInstanceOfType<ObjectResult>(miss.Result);
        Assert.AreEqual(404, missObj.StatusCode);
        Assert.AreEqual("task.not_found", Assert.IsInstanceOfType<TaskErrorResponse>(missObj.Value).Code);
    }

    [TestMethod]
    public async Task Delete_HistoryFreeBacklog_Returns200DeletedAndRemovesTask()
    {
        var fresh = await CreateTaskAsync();
        var controller = CreateController();

        var result = await controller.Delete(WorkspaceId, fresh.TaskId, CancellationToken.None);

        var ok = Assert.IsInstanceOfType<OkObjectResult>(result.Result);
        var dto = Assert.IsInstanceOfType<TaskDeleteResultDto>(ok.Value);
        Assert.AreEqual("deleted", dto.Action);
        Assert.IsNull(dto.Task);
        Assert.IsNull(await _store.GetTaskAsync(WorkspaceId, fresh.TaskId));
    }

    [TestMethod]
    public async Task Delete_BacklogWithHistory_Returns200Archived()
    {
        var withHistory = await CreateTaskAsync();
        await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = withHistory.TaskId,
            ExpectedVersion = 1,
            Title = "updated",
        });
        var controller = CreateController();

        var result = await controller.Delete(WorkspaceId, withHistory.TaskId, CancellationToken.None);

        var ok = Assert.IsInstanceOfType<OkObjectResult>(result.Result);
        var dto = Assert.IsInstanceOfType<TaskDeleteResultDto>(ok.Value);
        Assert.AreEqual("archived", dto.Action);
        Assert.IsNotNull(dto.Task);
        Assert.AreEqual("Archived", dto.Task!.Status);

        var stored = await _store.GetTaskAsync(WorkspaceId, withHistory.TaskId);
        Assert.IsNotNull(stored);
        Assert.AreEqual(WorkspaceTaskStatus.Archived, stored!.Status);
        Assert.IsNotNull(stored.ArchivedAtUtc);
        Assert.AreEqual(3, stored.Version);
    }

    [TestMethod]
    public async Task Delete_NonBacklogWithActiveAssignment_RequiresStopBeforeArchive()
    {
        var task = await CreateTaskAsync();
        await SeedActiveAssignmentAsync(task.TaskId, "agent-3");
        var controller = CreateController();

        var denied = await controller.Delete(WorkspaceId, task.TaskId, CancellationToken.None);
        Assert.AreEqual(409, Assert.IsInstanceOfType<ObjectResult>(denied.Result).StatusCode);
        await _service.StopAsync(WorkspaceId, task.TaskId, 1, "admin", default);
        var result = await controller.Delete(WorkspaceId, task.TaskId, CancellationToken.None);

        var ok = Assert.IsInstanceOfType<OkObjectResult>(result.Result);
        var dto = Assert.IsInstanceOfType<TaskDeleteResultDto>(ok.Value);
        Assert.AreEqual("archived", dto.Action);
        Assert.IsNotNull(dto.Task);
        Assert.AreEqual("Archived", dto.Task!.Status);
        Assert.IsNull(dto.Task.ActiveAssignmentId);

        var attempt = (await GetAttemptsAsync(task.TaskId)).Single();
        Assert.IsNotNull(attempt.ReleasedAtUtc);
        Assert.AreEqual(TaskEventType.TaskArchived, (await GetEventsAsync(task.TaskId))[^1].EventType);
    }

    [TestMethod]
    public async Task Delete_AlreadyArchived_Returns200ArchivedIdempotent()
    {
        var task = await CreateTaskAsync();
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Archived);
        var controller = CreateController();

        var result = await controller.Delete(WorkspaceId, task.TaskId, CancellationToken.None);

        var ok = Assert.IsInstanceOfType<OkObjectResult>(result.Result);
        var dto = Assert.IsInstanceOfType<TaskDeleteResultDto>(ok.Value);
        Assert.AreEqual("archived", dto.Action);
        Assert.IsNotNull(dto.Task);
        Assert.AreEqual("Archived", dto.Task!.Status);
    }

    // ── 11. 错误协议：每种 TaskErrorCode → HTTP 状态 + 稳定 code + traceId ──

    [TestMethod]
    public void ErrorProtocol_MapsEveryCodeToHttpStatusAndStableCode()
    {
        var statusMap = new Dictionary<TaskErrorCode, int>
        {
            [TaskErrorCode.TaskNotFound] = 404,
            [TaskErrorCode.AssignmentNotFound] = 404,
            [TaskErrorCode.AgentNotFound] = 404,
            [TaskErrorCode.TaskVersionConflict] = 409,
            [TaskErrorCode.TaskStateConflict] = 409,
            [TaskErrorCode.AssignmentAlreadyActive] = 409,
            [TaskErrorCode.AssignmentStale] = 409,
            [TaskErrorCode.AgentUnavailable] = 409,
            [TaskErrorCode.PolicyVersionConflict] = 409,
            [TaskErrorCode.TaskInvalidTransition] = 422,
            [TaskErrorCode.TaskInvalidDisposition] = 422,
            [TaskErrorCode.TaskReasonRequired] = 422,
            [TaskErrorCode.TaskResultRequired] = 422,
            [TaskErrorCode.TaskArtifactRequired] = 422,
            [TaskErrorCode.TaskNotReopenable] = 422,
            [TaskErrorCode.TaskCannotHardDelete] = 422,
            [TaskErrorCode.PolicyInvalid] = 422,
            [TaskErrorCode.TaskActiveContextMissing] = 422,
            [TaskErrorCode.TaskInvalidCursor] = 422,
            [TaskErrorCode.CapabilityMissing] = 403,
            // Stage 1（D1/D4）父层级错误码：HTTP 状态须与 TaskWireMaps.ErrorCodeToHttpStatus 契约一致。
            [TaskErrorCode.TaskParentNotFound] = 404,
            [TaskErrorCode.TaskHasNonTerminalChildren] = 409,
            [TaskErrorCode.TaskHierarchyInvalid] = 422,
            // Stage 2 依赖错误码：HTTP 状态须与 TaskWireMaps.ErrorCodeToHttpStatus 契约一致。
            [TaskErrorCode.TaskDependencyTaskNotFound] = 404,
            [TaskErrorCode.CompletionRequiresGate] = 409,
            [TaskErrorCode.TaskTriageRequired] = 409,
            [TaskErrorCode.TaskDependencyInvalid] = 422,
            [TaskErrorCode.TaskDependencyCycle] = 400,
            [TaskErrorCode.TaskDependencySelfReference] = 400,
            [TaskErrorCode.TaskModuleNotFound] = 404,
            [TaskErrorCode.TaskMilestoneNotFound] = 404,
        };

        var codeMap = new Dictionary<TaskErrorCode, string>
        {
            [TaskErrorCode.TaskNotFound] = "task.not_found",
            [TaskErrorCode.TaskVersionConflict] = "task.version_conflict",
            [TaskErrorCode.TaskStateConflict] = "task.state_conflict",
            [TaskErrorCode.TaskInvalidTransition] = "task.invalid_transition",
            [TaskErrorCode.TaskInvalidDisposition] = "task.invalid_disposition",
            [TaskErrorCode.TaskReasonRequired] = "task.reason_required",
            [TaskErrorCode.TaskResultRequired] = "task.result_required",
            [TaskErrorCode.TaskArtifactRequired] = "task.artifact_required",
            [TaskErrorCode.TaskNotReopenable] = "task.not_reopenable",
            [TaskErrorCode.TaskCannotHardDelete] = "task.cannot_hard_delete",
            [TaskErrorCode.AssignmentNotFound] = "assignment.not_found",
            [TaskErrorCode.AssignmentAlreadyActive] = "assignment.already_active",
            [TaskErrorCode.AssignmentStale] = "assignment.stale",
            [TaskErrorCode.AgentNotFound] = "agent.not_found",
            [TaskErrorCode.AgentUnavailable] = "agent.unavailable",
            [TaskErrorCode.CapabilityMissing] = "capability.missing",
            [TaskErrorCode.PolicyInvalid] = "policy.invalid",
            [TaskErrorCode.PolicyVersionConflict] = "policy.version_conflict",
            [TaskErrorCode.TaskActiveContextMissing] = "task.active_context_missing",
            [TaskErrorCode.TaskInvalidCursor] = "task.invalid_cursor",
            // Stage 1（D1/D4）父层级错误码的稳定 wire 串。
            [TaskErrorCode.TaskParentNotFound] = "task.parent_not_found",
            [TaskErrorCode.TaskHierarchyInvalid] = "task.hierarchy_invalid",
            [TaskErrorCode.TaskHasNonTerminalChildren] = "task.has_non_terminal_children",
            // Stage 2 依赖错误码的稳定 wire 串。
            [TaskErrorCode.TaskDependencyTaskNotFound] = "task.dependency_task_not_found",
            [TaskErrorCode.CompletionRequiresGate] = "completion_requires_gate",
            [TaskErrorCode.TaskTriageRequired] = "task.triage_required",
            [TaskErrorCode.TaskDependencyInvalid] = "task.dependency_invalid",
            [TaskErrorCode.TaskDependencyCycle] = "task.dependency_cycle",
            [TaskErrorCode.TaskDependencySelfReference] = "task.dependency_self_reference",
            [TaskErrorCode.TaskModuleNotFound] = "task.module_not_found",
            [TaskErrorCode.TaskMilestoneNotFound] = "task.milestone_not_found",
        };

        foreach (TaskErrorCode code in Enum.GetValues<TaskErrorCode>())
        {
            Assert.AreEqual(statusMap[code], TaskWireMaps.ErrorCodeToHttpStatus(code), code.ToString());
            Assert.AreEqual(codeMap[code], TaskWireMaps.ErrorCodeToString(code), code.ToString());
        }
    }

    [TestMethod]
    public async Task ErrorProtocol_RealError_ReturnsCodeMessageAndTraceId()
    {
        var controller = CreateController(traceId: "trace-abc");

        var miss = await controller.Get(WorkspaceId, "missing", CancellationToken.None);
        var err = AssertError(miss, 404);
        Assert.AreEqual("task.not_found", err.Code);
        Assert.AreEqual("trace-abc", err.TraceId);
        Assert.IsFalse(string.IsNullOrEmpty(err.Message));
    }

    // ── 12. B1：PATCH 可选 status 字段（显式状态迁移）──

    [TestMethod]
    public async Task Patch_BacklogToReady_ReturnsReadyTodoAndReadyEvent()
    {
        var task = await CreateTaskAsync();
        var controller = CreateController();

        var result = await controller.Patch(WorkspaceId, task.TaskId, new PatchTaskDto
        {
            ExpectedVersion = 1,
            Status = "Ready",
        }, CancellationToken.None);

        var dto = AssertOkDto(result);
        Assert.AreEqual("Ready", dto.Status);
        Assert.AreEqual("Todo", dto.BoardColumn);
        Assert.AreEqual(2, dto.Version);

        var events = await GetEventsAsync(task.TaskId);
        Assert.AreEqual(TaskEventType.TaskReady, events[^1].EventType);
        using var details = System.Text.Json.JsonDocument.Parse(events[^1].DetailJson!);
        var status = details.RootElement.EnumerateArray().Single();
        Assert.AreEqual("status", status.GetProperty("field").GetString());
        Assert.AreEqual("Backlog", status.GetProperty("before").GetString());
        Assert.AreEqual("Ready", status.GetProperty("after").GetString());
        Assert.AreEqual(2, events[^1].Sequence);
    }

    [TestMethod]
    [DataRow(WorkspaceTaskStatus.Backlog, "InProgress", DisplayName = "Patch_BacklogToInProgress_Returns422InvalidTransition")]
    [DataRow(WorkspaceTaskStatus.Failed, "Ready", DisplayName = "Patch_FailedToReady_Returns422InvalidTransition")]
    public async Task Patch_InvalidTransition_Returns422(WorkspaceTaskStatus from, string to)
    {
        var task = await CreateTaskAsync();
        if (from != WorkspaceTaskStatus.Backlog)
        {
            await SetStatusAsync(task.TaskId, from);
        }

        var result = await CreateController().Patch(WorkspaceId, task.TaskId, new PatchTaskDto
        {
            ExpectedVersion = 1,
            Status = to,
        }, CancellationToken.None);

        var err = AssertError(result, 422);
        Assert.AreEqual("task.invalid_transition", err.Code);
    }

    [TestMethod]
    public async Task Patch_CompletedToArchived_ReturnsArchived()
    {
        var task = await CreateTaskAsync();
        task = await VerifiedTaskFixture.CompleteAsync(_dbFactory, task.TaskId);
        var controller = CreateController();

        var result = await controller.Patch(WorkspaceId, task.TaskId, new PatchTaskDto
        {
            ExpectedVersion = task.Version,
            Status = "Archived",
        }, CancellationToken.None);

        var dto = AssertOkDto(result);
        Assert.AreEqual("Archived", dto.Status);
        Assert.IsNotNull(dto.ArchivedAtUtc);
    }

    [TestMethod]
    public async Task Patch_WithoutStatus_KeepsStatus()
    {
        var task = await CreateTaskAsync();
        var controller = CreateController();

        var result = await controller.Patch(WorkspaceId, task.TaskId, new PatchTaskDto
        {
            ExpectedVersion = 1,
            Title = "renamed",
        }, CancellationToken.None);

        var dto = AssertOkDto(result);
        Assert.AreEqual("Backlog", dto.Status);
        Assert.AreEqual("renamed", dto.Title);
        Assert.AreEqual(2, dto.Version);
    }

    // ── 13. B2：boardColumn 过滤 ──

    [TestMethod]
    public async Task List_BoardColumnTodo_ReturnsTodoStatusTasks()
    {
        var ready = await CreateTaskAsync("ready");
        await SetStatusAsync(ready.TaskId, WorkspaceTaskStatus.Ready);
        var inProgress = await CreateTaskAsync("in-progress");
        await SetStatusAsync(inProgress.TaskId, WorkspaceTaskStatus.InProgress);
        var controller = CreateController();

        var result = await controller.List(WorkspaceId, null, "Todo", null, null, 100, null, CancellationToken.None);

        var page = AssertPage(result);
        CollectionAssert.AreEqual(new[] { ready.TaskId }, page.Items.Select(i => i.TaskId).ToArray());
    }

    [TestMethod]
    public async Task List_BoardColumnDoneAndStatusCompleted_Intersects()
    {
        var completed = await CreateTaskAsync("completed");
        completed = await VerifiedTaskFixture.CompleteAsync(_dbFactory, completed.TaskId);
        var inProgress = await CreateTaskAsync("in-progress");
        await SetStatusAsync(inProgress.TaskId, WorkspaceTaskStatus.InProgress);
        var controller = CreateController();

        var result = await controller.List(WorkspaceId, "Completed", "Done", null, null, 100, null, CancellationToken.None);

        var page = AssertPage(result);
        CollectionAssert.AreEqual(new[] { completed.TaskId }, page.Items.Select(i => i.TaskId).ToArray());
    }

    [TestMethod]
    public async Task List_UnknownBoardColumn_Returns422()
    {
        var controller = CreateController();

        var result = await controller.List(WorkspaceId, null, "Bogus", null, null, 100, null, CancellationToken.None);

        var obj = Assert.IsInstanceOfType<ObjectResult>(result.Result);
        Assert.AreEqual(422, obj.StatusCode);
        Assert.AreEqual("task.invalid_transition", Assert.IsInstanceOfType<TaskErrorResponse>(obj.Value).Code);
    }

    // ── 13b. 看板列头总数：TaskPageDto.TotalCount（= 忽略 cursor 的完整过滤集大小）──

    [TestMethod]
    [DataRow(7, 3, DisplayName = "List_ReturnsTotalCount_ForFullFilteredSet_IgnoringCursor")]
    [DataRow(5, 2, DisplayName = "List_TotalCount_IsStableAcrossPages")]
    public async Task List_TotalCount_IsStableAcrossPages(int taskCount, int pageSize)
    {
        var remaining = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < taskCount; i++)
        {
            remaining.Add((await CreateTaskAsync($"card-{i}")).TaskId);
        }

        var controller = CreateController();
        string? cursor = null;
        for (var offset = 0; offset < taskCount; offset += pageSize)
        {
            var page = AssertPage(await controller.List(
                WorkspaceId, null, "Backlog", null, null, pageSize, cursor, CancellationToken.None));
            Assert.AreEqual(taskCount, page.TotalCount, $"从第 {offset + 1} 条开始的分页改变了过滤集总数。");
            Assert.AreEqual(Math.Min(pageSize, taskCount - offset), page.Items.Count);
            foreach (var item in page.Items)
            {
                Assert.IsTrue(remaining.Remove(item.TaskId), $"任务 {item.TaskId} 重复出现或不在过滤集中。");
            }

            cursor = page.NextCursor;
            if (offset + pageSize < taskCount)
            {
                Assert.IsNotNull(cursor, "还有任务未返回，必须提供下一页游标。");
            }
        }

        Assert.IsNull(cursor, "最后一页不应再有游标。");
        Assert.IsEmpty(remaining);
    }

    [TestMethod]
    public async Task List_TotalCount_RespectsBoardColumnAndPriorityFilters()
    {
        var backlogP1A = await CreateTaskAsync("backlog-p1-a");
        await SetPriorityAsync(backlogP1A.TaskId, TaskPriority.P1);
        var backlogP1B = await CreateTaskAsync("backlog-p1-b");
        await SetPriorityAsync(backlogP1B.TaskId, TaskPriority.P1);

        await CreateTaskAsync("backlog-p3-a");
        await CreateTaskAsync("backlog-p3-b");
        await CreateTaskAsync("backlog-p3-c");

        var todoP1 = await CreateTaskAsync("todo-p1");
        await SetPriorityAsync(todoP1.TaskId, TaskPriority.P1);
        await SetStatusAsync(todoP1.TaskId, WorkspaceTaskStatus.Ready);

        var controller = CreateController();

        var result = await controller.List(WorkspaceId, null, "Backlog", null, "p1", 1, null, CancellationToken.None);

        var page = AssertPage(result);
        Assert.AreEqual(1, page.Items.Count);
        Assert.IsNotNull(page.NextCursor);
        Assert.AreEqual(2, page.TotalCount, "totalCount 只应数 Backlog 列 + p1 的行（不含 Todo 列与 p3）。");
    }

    // ── 14. B2：Watch SSE（游标 + Last-Event-ID 续传）──

    [TestMethod]
    public async Task History_EditSurvivesDifferentCloser_WithOnlyChangedFields()
    {
        var task = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId, Title = "核对周会清单", CreatedBy = "owner",
        });
        var due = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
        var updated = AssertOkDto(await CreateController(userId: "editor").Patch(WorkspaceId, task.TaskId,
            new PatchTaskDto
            {
                ExpectedVersion = 1, Title = "核对周会议程", Priority = "p1", DueAtUtc = due,
                AutoDispatchEnabled = false
            }, default));
        var closer = CreateController(userId: "owner");
        AssertOkDto(await closer.Close(WorkspaceId, task.TaskId,
            new CommandDto { ExpectedVersion = updated.Version, Reason = "已核对" }));
        var result = Assert.IsInstanceOfType<OkObjectResult>(await closer.History(WorkspaceId, task.TaskId, default));
        var events = System.Text.Json.JsonSerializer.SerializeToElement(result.Value,
            System.Text.Json.JsonSerializerOptions.Web).GetProperty("events");
        Assert.AreEqual(3, events.GetArrayLength());
        Assert.AreEqual("owner", events[0].GetProperty("actorId").GetString());
        Assert.AreEqual("editor", events[1].GetProperty("actorId").GetString());
        Assert.AreEqual("owner", events[2].GetProperty("actorId").GetString());
        var changes = events[1].GetProperty("changes").EnumerateArray().ToDictionary(c => c.GetProperty("field").GetString()!);
        Assert.HasCount(3, changes);
        Assert.AreEqual("核对周会清单", changes["title"].GetProperty("before").GetString());
        Assert.AreEqual("核对周会议程", changes["title"].GetProperty("after").GetString());
        Assert.AreEqual("p3", changes["priority"].GetProperty("before").GetString());
        Assert.AreEqual("p1", changes["priority"].GetProperty("after").GetString());
        Assert.AreEqual(System.Text.Json.JsonValueKind.Null, changes["dueAtUtc"].GetProperty("before").ValueKind);
        Assert.AreEqual(due, changes["dueAtUtc"].GetProperty("after").GetDateTimeOffset());
    }

    [TestMethod]
    public async Task History_ResolvesWorkspaceNamesAndKeepsEventsWithUnreadableDetails()
    {
        await using var db = await InboxDatabase();
        (await db.AppUsers.SingleAsync(u => u.UserId == "owner")).Username = "admin";
        db.WorkspaceAgents.Add(new WorkspaceAgentEntity
        {
            WorkspaceEntityId = (await db.Workspaces.SingleAsync(w => w.WorkspaceId == WorkspaceId)).Id,
            AgentId = "agent-a", DisplayName = "小布", Name = "Pudding"
        });
        await db.SaveChangesAsync();

        var task = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId, Title = "旧标题", CreatedBy = "owner"
        });
        await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.TaskId, ExpectedVersion = 1, Title = "新标题", UpdatedBy = "agent-a"
        });
        await db.TaskEvents.Where(e => e.TaskId == task.TaskId && e.Sequence == 2)
            .ExecuteUpdateAsync(setters => setters.SetProperty(e => e.DetailJson, "bad-json"));

        var result = await CreateController(userId: "owner").History(WorkspaceId, task.TaskId, default);
        var events = System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsInstanceOfType<OkObjectResult>(result).Value,
            System.Text.Json.JsonSerializerOptions.Web).GetProperty("events");
        Assert.AreEqual("admin", events[1].GetProperty("actorName").GetString());
        Assert.AreEqual("小布", events[0].GetProperty("actorName").GetString());
        Assert.AreEqual("agent-a", events[0].GetProperty("actorId").GetString());
        Assert.AreEqual(System.Text.Json.JsonValueKind.Null, events[0].GetProperty("changes").ValueKind);
    }

    [TestMethod]
    public async Task Watch_CreatedFrameUsesSingleWirePrefix()
    {
        var task = await CreateTaskAsync();
        var id = await GetFirstEventIdAsync(task.TaskId);
        var controller = CreateController();
        using var body = new MemoryStream();
        controller.Response.Body = body;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await controller.Watch(WorkspaceId, afterId: 0, cts.Token);
        var text = System.Text.Encoding.UTF8.GetString(body.ToArray());
        Assert.DoesNotContain("event: task.task.", text);
        StringAssert.Contains(text, $"id: {id}\nevent: task.created\ndata: ");
        StringAssert.Contains(text, "\"EventType\":\"task.created\"");
    }

    [TestMethod]
    public async Task Watch_ResumesFromCursor_EmitsSnapshotAndEventsAfterCursor()
    {
        var task = await CreateTaskAsync();
        await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.TaskId,
            ExpectedVersion = 1,
            Title = "v2",
            UpdatedBy = "editor",
        });

        var createdEventId = await GetFirstEventIdAsync(task.TaskId);

        var controller = CreateController();
        using var body = new MemoryStream();
        controller.ControllerContext.HttpContext.Response.Body = body;

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await controller.Watch(WorkspaceId, afterId: createdEventId, cts.Token);

        body.Position = 0;
        var text = await new StreamReader(body).ReadToEndAsync();

        StringAssert.Contains(text, "task.snapshot");
        StringAssert.Contains(text, "event: task.updated\n");
        var data = text.Split("event: task.updated\n")[1].Split('\n')[0]["data: ".Length..];
        using var frame = System.Text.Json.JsonDocument.Parse(data);
        Assert.AreEqual("editor", frame.RootElement.GetProperty("ActorId").GetString());
        var change = frame.RootElement.GetProperty("Changes").EnumerateArray().Single();
        Assert.AreEqual("title", change.GetProperty("field").GetString());
        Assert.AreEqual("Task", change.GetProperty("before").GetString());
        Assert.AreEqual("v2", change.GetProperty("after").GetString());
        Assert.IsFalse(text.Contains("task.created"), "游标之后不应重发 task.created。");
    }

    // ── 15. B1：ToDto allowedTransitions（TB-11）────────────────

    [TestMethod]
    public async Task Close_HasDistinctPersistedStatus_AndExplicitReopen()
    {
        var controller = CreateController(userId: "owner");
        var task = await CreateTaskAsync();
        var result = AssertOkDto(await controller.Close(WorkspaceId, task.TaskId, new CommandDto { ExpectedVersion = task.Version, Reason = "放弃" }));
        Assert.AreEqual("Closed", result.Status);
        Assert.AreEqual("Closed", result.BoardColumn);
        Assert.IsNull(result.CompletedAtUtc);
        Assert.AreEqual("Closed", AssertOkDto(await controller.Get(WorkspaceId, task.TaskId, default)).Status);
        var reopened = AssertOkDto(await controller.Reopen(WorkspaceId, task.TaskId, new CommandDto { ExpectedVersion = result.Version }));
        Assert.AreEqual("Backlog", reopened.Status);
        Assert.AreEqual(task.Version + 2, reopened.Version);
    }

    [TestMethod]
    public async Task ToDto_AllowedTransitions_DerivedFromStateMachine()
    {
        var controller = CreateController();

        var backlog = await CreateTaskAsync("backlog");
        var backlogDto = AssertOkDto(await controller.Get(WorkspaceId, backlog.TaskId, CancellationToken.None));
        // 集合序不确定（GetAllowedTransitions 返回 HashSet），故用 AreEquivalent 而非 AreEqual。
        CollectionAssert.AreEquivalent(new[] { "Ready", "Cancelled" }, backlogDto.AllowedTransitions.ToArray());

        var failed = await CreateTaskAsync("failed");
        await SetStatusAsync(failed.TaskId, WorkspaceTaskStatus.Failed);
        var failedDto = AssertOkDto(await controller.Get(WorkspaceId, failed.TaskId, CancellationToken.None));
        CollectionAssert.AreEqual(new[] { "Archived" }, failedDto.AllowedTransitions.ToArray());

        var archived = await CreateTaskAsync("archived");
        await SetStatusAsync(archived.TaskId, WorkspaceTaskStatus.Archived);
        var archivedDto = AssertOkDto(await controller.Get(WorkspaceId, archived.TaskId, CancellationToken.None));
        Assert.AreEqual(0, archivedDto.AllowedTransitions.Count);
    }

    // ── 16. TB-11：评论端点（GET/POST {taskId}/comments）────────

    [TestMethod]
    public async Task Comments_AddAndList_ViaController()
    {
        var task = await CreateTaskAsync();
        var controller = CreateController();

        var addResult = await controller.AddComment(WorkspaceId, task.TaskId, new CreateTaskCommentDto
        {
            Content = "hello",
            AuthorKind = "agent",
        }, CancellationToken.None);
        var added = Assert.IsInstanceOfType<OkObjectResult>(addResult.Result);
        var addedDto = Assert.IsInstanceOfType<TaskCommentDto>(added.Value);
        Assert.AreEqual("user", addedDto.AuthorKind, "浏览器不能冒充智能体发言");
        Assert.AreEqual("hello", addedDto.Content);
        Assert.AreEqual(task.TaskId, addedDto.TaskId);
        Assert.AreEqual(WorkspaceId, addedDto.WorkspaceId);

        var listResult = await controller.ListComments(WorkspaceId, task.TaskId, CancellationToken.None);
        var ok = Assert.IsInstanceOfType<OkObjectResult>(listResult.Result);
        var items = Assert.IsInstanceOfType<IReadOnlyList<TaskCommentDto>>(ok.Value);
        Assert.AreEqual(1, items.Count);
        Assert.AreEqual("hello", items[0].Content);

        // 不存在的任务 → 404 task.not_found
        var miss = await controller.AddComment(WorkspaceId, "missing", new CreateTaskCommentDto { Content = "x" }, CancellationToken.None);
        Assert.AreEqual(404, Assert.IsInstanceOfType<ObjectResult>(miss.Result).StatusCode);
    }

    // ── helpers ─────────────────────────────────────────────

    [TestMethod]
    public async Task TaskDiscussion_AndLegacyComments_ShareTheSamePostsInBothDirections()
    {
        var task = await CreateTaskAsync();
        var api = CreateController(userId: "owner");
        var legacy = await api.AddComment(WorkspaceId, task.TaskId,
            new CreateTaskCommentDto { Content = "旧入口留言" }, default);
        var comment = Assert.IsInstanceOfType<TaskCommentDto>(Assert.IsInstanceOfType<OkObjectResult>(legacy.Result).Value);
        var discussion = await api.Discussion(WorkspaceId, task.TaskId, null, default);
        var page = Assert.IsInstanceOfType<TaskPostPage>(Assert.IsInstanceOfType<OkObjectResult>(discussion.Result).Value);
        Assert.AreEqual(comment.CommentId, page.Items.Single().CommentId);

        var participants = new WorkspaceRoomParticipantProvider(Mock.Of<IWorkspaceAgentCatalog>());
        var published = await api.PublishPost(WorkspaceId, task.TaskId,
            new("新入口回复", comment.CommentId, false, null, null), participants, default);
        var post = Assert.IsInstanceOfType<TaskPost>(Assert.IsInstanceOfType<OkObjectResult>(published.Result).Value);
        Assert.AreEqual(comment.CommentId, post.ReplyTo);
        var result = await api.ListComments(WorkspaceId, task.TaskId, default);
        var items = Assert.IsInstanceOfType<IReadOnlyList<TaskCommentDto>>(Assert.IsInstanceOfType<OkObjectResult>(result.Result).Value);
        Assert.HasCount(2, items);
        Assert.AreEqual("新入口回复", items.Single(item => item.CommentId == post.CommentId).Content);
    }

    [TestMethod]
    public async Task TaskDiscussion_UserMention_UsesAuthorAndPreservesMarkdownButRejectsBlankText()
    {
        var task = await CreateTaskAsync();
        var discussion = new TaskDiscussionService(_dbFactory);
        Task<TaskPost> Publish(string content) => discussion.WriteAsync(WorkspaceId, task.TaskId,
            TaskCommentAuthorKind.User, "lin", new TaskPostDraft(content, Mention: "codex"), default);

        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => Publish(" \r\n\t "));
        const string original = "    用户admin在《另一个任务》给你发送了一条消息。\n\n请核对这段引用。  ";
        var post = await Publish(original);
        await using var db = await _dbFactory.CreateDbContextAsync();
        var message = await TaskDiscussionService.ReadInvitationAsync(db, WorkspaceId, task.TaskId, post.CommentId, "lin", default);
        Assert.IsNotNull(message);
        Assert.AreEqual("lin", message.From.Id);
        StringAssert.StartsWith(message.Content, $"用户lin在《{task.Title}》给你发送了一条消息。");
        StringAssert.EndsWith(message.Content, "用户消息原文是：\n\n" + original);
    }

    [TestMethod]
    public async Task TaskDiscussion_OnlyAuthorCanInviteSelectedParticipant()
    {
        var task = await CreateTaskAsync();
        var api = CreateController(userId: "owner");
        var catalog = new Mock<IWorkspaceAgentCatalog>();
        catalog.Setup(c => c.ListAgentsAsync(WorkspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PuddingPlatform.Data.Dtos.WorkspaceAgentDto("codex", "Codex", null, null, null, null,
                null, "private-main", null, null, null, true, false, default, default)]);
        var participants = new WorkspaceRoomParticipantProvider(catalog.Object);
        var messages = new Mock<IMessageSystem>();
        var sent = new List<MessageEnvelope>();
        messages.Setup(s => s.SendAsync(It.IsAny<MessageEnvelope>(), It.IsAny<CancellationToken>()))
            .Callback<MessageEnvelope, CancellationToken>((m, _) => sent.Add(m))
            .ReturnsAsync(new MessageSendResult { MessageId = "id", RoomId = "task", DeliveryIds = ["one"] });
        var result = await api.PublishPost(WorkspaceId, task.TaskId, new("请复核", null, false, "codex", null), participants, default);
        var post = Assert.IsInstanceOfType<TaskPost>(Assert.IsInstanceOfType<OkObjectResult>(result.Result).Value);
        var other = CreateController(userId: "others");
        Assert.IsInstanceOfType<NotFoundResult>(await other.InviteToPost(WorkspaceId, task.TaskId, post.CommentId, participants, messages.Object, default));
        var plain = await api.PublishPost(WorkspaceId, task.TaskId, new("@codex", null, false, null, null), participants, default);
        var note = Assert.IsInstanceOfType<TaskPost>(Assert.IsInstanceOfType<OkObjectResult>(plain.Result).Value);
        Assert.IsInstanceOfType<NotFoundResult>(await api.InviteToPost(WorkspaceId, task.TaskId, note.CommentId, participants, messages.Object, default));
        Assert.IsEmpty(sent);
        await api.InviteToPost(WorkspaceId, task.TaskId, post.CommentId, participants, messages.Object, default);
        var message = sent.Single();
        Assert.AreEqual("codex", message.To.Single().Id);
        Assert.AreEqual(post.CommentId, message.MessageId);
        Assert.AreEqual(MessageAudiences.Direct, message.Audience);
        Assert.IsNull(message.ConversationId);
        Assert.IsInstanceOfType<OkObjectResult>(await api.History(WorkspaceId, task.TaskId, default));
        var closed = await api.ResolveDiscussion(WorkspaceId, task.TaskId, new CommandDto { ExpectedVersion = task.Version }, default);
        Assert.AreEqual("Closed", AssertOkDto(closed).Status);
        Assert.AreEqual("discussion_resolved", AssertOkDto(closed).CloseDecision);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Scenario4_DetailAndPatchCannotCompleteMissingEvidenceOrRunningTask(bool running)
    {
        var task = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId, Title = "场景4", AcceptanceCriteria = "真机实测"
        });
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Ready);
        var api = CreateController(userId: "owner");
        var cmd = new CommandDto { ExpectedVersion = task.Version, Reason = "放弃" };
        if (running) await AddRunAsync(task.TaskId, 0);
        var detail = AssertOkDto(await api.Get(WorkspaceId, task.TaskId, default));
        Assert.IsFalse(detail.AllowedTransitions.Contains("Completed"));
        var patch = new PatchTaskDto { ExpectedVersion = 1, Status = "Completed", AcceptanceCriteria = "" };
        foreach (var result in new[] { await api.Accept(WorkspaceId, task.TaskId, cmd, default),
                     await api.Patch(WorkspaceId, task.TaskId, patch, default) })
        {
            var problem = Assert.IsInstanceOfType<ObjectResult>(result.Result);
            Assert.AreEqual(409, problem.StatusCode);
            var body = Assert.IsInstanceOfType<TaskErrorResponse>(problem.Value);
            Assert.AreEqual("completion_requires_gate", body.Code);
            StringAssert.Contains(body.Message, "还差");
            StringAssert.Contains(body.Message, "真机实测");
            if (running) StringAssert.Contains(body.Message, "请先停止执行");
            Console.WriteLine($"{problem.StatusCode} {body.Code} {body.Message}");
        }
        if (running)
        {
            var denied = await api.Close(WorkspaceId, task.TaskId, cmd, default);
            var conflict = Assert.IsInstanceOfType<ObjectResult>(denied.Result);
            Assert.AreEqual(409, conflict.StatusCode);
            var message = Assert.IsInstanceOfType<TaskErrorResponse>(conflict.Value).Message;
            StringAssert.Contains(message, "仍有执行在运行，请先停止执行后再关闭");
            Console.WriteLine($"409 {message}");
        }
        Assert.AreEqual(1, (await _store.GetTaskAsync(WorkspaceId, task.TaskId))!.Version);
        Assert.AreEqual(1, (await GetEventsAsync(task.TaskId)).Count);
    }

    [TestMethod]
    public async Task Close_RequiresPermissionAndNonBlankReason_StoresTrimmedReason()
    {
        var task = await CreateTaskAsync();
        var cmd = new CommandDto { ExpectedVersion = 1, Reason = "  " };
        var user = CreateController(userId: "others");
        Assert.IsInstanceOfType<ForbidResult>((await user.Accept(WorkspaceId, task.TaskId, cmd, default)).Result);
        Assert.IsInstanceOfType<ForbidResult>((await user.Close(WorkspaceId, task.TaskId, cmd)).Result);
        Assert.IsInstanceOfType<ForbidResult>((await user.ResolveDiscussion(WorkspaceId, task.TaskId, cmd, default)).Result);
        var api = CreateController(userId: "owner");
        var denied = await api.Close(WorkspaceId, task.TaskId, cmd);
        Assert.AreEqual(422, Assert.IsInstanceOfType<ObjectResult>(denied.Result).StatusCode);
        var closed = AssertOkDto(await api.Close(WorkspaceId, task.TaskId, cmd with { Reason = "  需求取消 " }));
        Assert.AreEqual("closed: 需求取消", closed.CloseDecision);
        Assert.IsNull(closed.CompletedAtUtc);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(4)]
    [DataRow(6)]
    public async Task Discussion_RejectsAllRunHistory(int phase)
    {
        var task = await CreateTaskAsync();
        await AddRunAsync(task.TaskId, phase);
        var api = CreateController(userId: "owner");
        var result = await api.ResolveDiscussion(WorkspaceId, task.TaskId, new() { ExpectedVersion = 1 }, default);
        Assert.AreEqual(409, Assert.IsInstanceOfType<ObjectResult>(result.Result).StatusCode);
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, (await _store.GetTaskAsync(WorkspaceId, task.TaskId))!.Status);
    }

    private async Task AddRunAsync(string id, int phase)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO pipeline_runs(run_id,graph_id,revision_id,workspace_id,task_id,root_session_id,
                title,status,definition_json,created_by,created_at,updated_at)
            VALUES('r','g','rev',{WorkspaceId},{id},'root','demo',{phase},'null','test',1,1)
            """);
    }

    private TaskController CreateController(string traceId = "trace-test", string? userId = null)
    {
        var httpContext = new DefaultHttpContext { TraceIdentifier = traceId };
        if (userId is not null)
        {
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, userId), new Claim(ClaimTypes.Role, userId == "owner" ? "admin" : "user") }, "test"));
        }

        return new(_store, _service, _dbFactory, conversions: new TaskConversionService(_store, _dbFactory))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private async Task<WorkspaceTask> CreateTaskAsync(string title = "Task")
        => await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId,
            Title = title,
        });

    private async Task PatchToVersion2Async(string taskId)
    {
        await _store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = taskId,
            ExpectedVersion = 1,
            Title = "v2",
        });
    }

    private async Task SetStatusAsync(string taskId, WorkspaceTaskStatus status)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var entity = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == taskId);
        entity.Status = status;
        await db.SaveChangesAsync();
    }

    private async Task SetPriorityAsync(string taskId, TaskPriority priority)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var entity = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == taskId);
        entity.Priority = priority;
        await db.SaveChangesAsync();
    }

    private async Task SeedActiveAssignmentAsync(string taskId, string agentId)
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

    private static TaskDto AssertOkDto(ActionResult<TaskDto> result)
    {
        var ok = Assert.IsInstanceOfType<OkObjectResult>(result.Result);
        return Assert.IsInstanceOfType<TaskDto>(ok.Value);
    }

    private static TaskPageDto AssertPage(ActionResult<TaskPageDto> result)
    {
        var ok = Assert.IsInstanceOfType<OkObjectResult>(result.Result);
        return Assert.IsInstanceOfType<TaskPageDto>(ok.Value);
    }

    private async Task<long> GetFirstEventIdAsync(string taskId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.TaskEvents
            .Where(e => e.TaskId == taskId)
            .OrderBy(e => e.Id)
            .Select(e => e.Id)
            .FirstAsync();
    }

    private static TaskErrorResponse AssertError(ActionResult<TaskDto> result, int expectedStatus)
    {
        var obj = Assert.IsInstanceOfType<ObjectResult>(result.Result);
        Assert.AreEqual(expectedStatus, obj.StatusCode);
        return Assert.IsInstanceOfType<TaskErrorResponse>(obj.Value);
    }
}
