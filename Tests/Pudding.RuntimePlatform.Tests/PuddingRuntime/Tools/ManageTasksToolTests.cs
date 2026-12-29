using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingRuntime.Services.TaskTools;

namespace PuddingRuntimeTests.Tools;

internal sealed class TestTaskGrant : IAgentManagementGrantChecker
{
    public PuddingCode.Configuration.AgentInstanceManifest? Caller { get; set; } = new()
    {
        Capabilities = new() { AllowedToolIds = ["CAP-MANAGE-TASKS"] }
    };

    public Task<PuddingCode.Configuration.AgentInstanceManifest?> ReadCallerAsync(string workspace, string id, CancellationToken ct)
        => Task.FromResult(Caller is null ? null : Caller with { WorkspaceId = workspace, AgentInstanceId = id });

    public Task<bool> CanWriteWorkspaceAsync(string workspace, string actor, CancellationToken ct)
        => Task.FromResult(workspace == "ws-1" && actor == "writer");
}

/// <summary>
/// TB-09 manage_tasks 工具 Runtime 单元测试。
/// <para>覆盖：action 路由、action/command 二选一归一化、feature flag、
/// 未知 action、get null → not_found、delete false → cannot_hard_delete、TaskStoreException 统一错误体、
/// ActorId 透传。</para>
/// <para>说明：本层只测 Runtime 工具行为（薄适配器）；CRUD/命令语义由 IWorkspaceTaskAdminService
/// （Platform 层）负责，此处用手写 fake 隔离。</para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ManageTasksToolTests
{
    private const string WorkspaceId = "ws-1";
    private const string AgentId = "agent-1";
    private const string SessionId = "session-1";

    // ─────────────────────────────────────────────────────────────
    // 构造与运行帮助
    // ─────────────────────────────────────────────────────────────

    private static ToolExecutionContext Context() => new()
    {
        WorkspaceId = WorkspaceId,
        SessionId = SessionId,
        AgentInstanceId = AgentId,
    };

    private static ManageTasksTool Tool(FakeWorkspaceTaskAdminService service, bool enabled = true) =>
        new(service, Options.Create(new WorkspaceTaskFeatureOptions { Enabled = enabled }), NullLogger<ManageTasksTool>.Instance, new TestTaskGrant());

    private static async Task<ToolExecutionResult> RunAsync(ManageTasksTool tool, string argsJson, ToolExecutionContext? context = null)
        => await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-" + Guid.NewGuid().ToString("N")[..8],
            ArgumentsJson = argsJson,
            Context = context ?? Context(),
        });

    private static JsonElement ParseOutput(ToolExecutionResult result)
    {
        Assert.IsTrue(result.Success, result.Error);
        return JsonDocument.Parse(result.Output!).RootElement;
    }

    private static JsonElement ParseError(ToolExecutionResult result)
    {
        Assert.IsFalse(result.Success, "expected failure but succeeded");
        Assert.IsNotNull(result.Error);
        return JsonDocument.Parse(result.Error!).RootElement.GetProperty("error");
    }

    private static void AssertErrorCode(ToolExecutionResult result, string expectedCode)
    {
        var error = ParseError(result);
        Assert.AreEqual(expectedCode, error.GetProperty("code").GetString());
    }

    private static TaskAdminGetResult GetResult(string title = "Write report", string taskId = "task-1") => new()
    {
        Task = new TaskAgentTaskDetail
        {
            TaskId = taskId,
            WorkspaceId = WorkspaceId,
            Title = title,
            Status = "Backlog",
            BoardColumn = "Backlog",
            Archived = false,
            Priority = "p3",
            ExecutionWindow = "inherit",
            SortOrder = 0,
            Version = 1,
            CreatedAtUtc = new DateTimeOffset(2026, 8, 17, 0, 0, 0, TimeSpan.Zero),
            UpdatedAtUtc = new DateTimeOffset(2026, 8, 17, 0, 0, 0, TimeSpan.Zero),
        },
        AllowedTransitions = ["Ready"],
        AllowedDispositions = [],
        ActiveAssignment = null,
        RecentEvents = [],
    };

    [TestMethod]
    public async Task Get_CompactPreview_LeavesFullDetailAvailable()
    {
        var original = GetResult();
        var description = new string('a', 239) + "🚀" + new string('b', 400);
        var detail = original with
        {
            Task = original.Task with { Description = description, ParentTaskId = "parent", ChildTaskCount = 3 },
            RecentEvents = Enumerable.Range(1, 6).Select(i => new TaskAgentEventSummary
            {
                EventId = $"e{i}", EventType = "updated", Sequence = i, CreatedAtUtc = original.Task.CreatedAtUtc
            }).ToArray()
        };
        var tool = Tool(new FakeWorkspaceTaskAdminService
        {
            OnGet = (_, _, _) => Task.FromResult<TaskAdminGetResult?>(detail)
        });
        var compact = ParseOutput(await RunAsync(tool, """{"action":"get","task_id":"task-1"}"""));
        var task = compact.GetProperty("task");
        Assert.AreEqual("parent", task.GetProperty("parent_task_id").GetString());
        Assert.AreEqual(3, task.GetProperty("child_task_count").GetInt32());
        Assert.AreEqual(new string('a', 239) + "… (verbose=true)", task.GetProperty("description").GetString());
        Assert.AreEqual(2, compact.GetProperty("recent_events").GetArrayLength());
        Assert.AreEqual("e6", compact.GetProperty("recent_events")[1].GetProperty("event_id").GetString());
        var full = ParseOutput(await RunAsync(tool, """{"action":"get","task_id":"task-1","verbose":true}"""));
        Assert.AreEqual(description, full.GetProperty("task").GetProperty("description").GetString());
        Assert.AreEqual(6, full.GetProperty("recent_events").GetArrayLength());

        detail = detail with { Task = detail.Task with { Archived = true, Status = "Archived", BoardColumn = null } };
        var archived = ParseOutput(await RunAsync(tool, """{"action":"get","task_id":"task-1"}"""));
        Assert.IsFalse(archived.GetProperty("task").TryGetProperty("description", out _));
        Assert.AreEqual(0, archived.GetProperty("recent_events").GetArrayLength());
    }

    private static TaskAdminListResult ListResult() => new()
    {
        Total = 0,
        NextCursor = null,
        Items = [],
    };

    // ─────────────────────────────────────────────────────────────
    // 手写 fake（隔离 IWorkspaceTaskAdminService）
    // ─────────────────────────────────────────────────────────────

    private sealed class FakeWorkspaceTaskAdminService : IWorkspaceTaskAdminService
    {
        public Task<string> ResolveDisplayKeyAsync(string workspaceId, TaskDisplayKey key, CancellationToken ct) =>
            throw new AssertFailedException("Opaque IDs must bypass display number lookup.");

        public string? LastAction { get; private set; }
        public TaskAdminCreateRequest? LastCreate { get; private set; }
        public TaskAdminListQuery? LastList { get; private set; }
        public (string WorkspaceId, string TaskId)? LastGet { get; private set; }
        public TaskAdminUpdateRequest? LastUpdate { get; private set; }
        public (string WorkspaceId, string TaskId)? LastDelete { get; private set; }
        public TaskAdminCommandRequest? LastCommand { get; private set; }

        public Func<TaskAdminCreateRequest, CancellationToken, Task<TaskAdminGetResult>>? OnCreate { get; set; }
        public Func<TaskAdminListQuery, CancellationToken, Task<TaskAdminListResult>>? OnList { get; set; }
        public Func<string, string, CancellationToken, Task<TaskAdminGetResult?>>? OnGet { get; set; }
        public Func<TaskAdminUpdateRequest, CancellationToken, Task<TaskAdminGetResult>>? OnUpdate { get; set; }
        public Func<string, string, CancellationToken, Task<bool>>? OnDelete { get; set; }
        public Func<TaskAdminCommandRequest, CancellationToken, Task<TaskAdminGetResult>>? OnCommand { get; set; }

        public Task<TaskAdminGetResult> CreateTaskAsync(TaskAdminCreateRequest request, CancellationToken ct = default)
        {
            LastAction = "create";
            LastCreate = request;
            return OnCreate is not null ? OnCreate(request, ct) : Task.FromResult(GetResult(request.Title));
        }

        public Task<TaskAdminListResult> ListTasksAsync(TaskAdminListQuery query, CancellationToken ct = default)
        {
            LastAction = "list";
            LastList = query;
            return OnList is not null ? OnList(query, ct) : Task.FromResult(ListResult());
        }

        public Task<TaskAdminGetResult?> GetTaskAsync(string workspaceId, string taskId, bool includeChildren = false,
            bool includeVerification = false, CancellationToken ct = default)
        {
            LastAction = "get";
            LastGet = (workspaceId, taskId);
            return OnGet is not null ? OnGet(workspaceId, taskId, ct) : Task.FromResult<TaskAdminGetResult?>(GetResult(taskId: taskId));
        }

        public Task<TaskAdminGetResult> UpdateTaskAsync(TaskAdminUpdateRequest request, CancellationToken ct = default)
        {
            LastAction = "update";
            LastUpdate = request;
            return OnUpdate is not null ? OnUpdate(request, ct) : Task.FromResult(GetResult(taskId: request.TaskId));
        }

        public Task<bool> DeleteTaskAsync(string workspaceId, string taskId, CancellationToken ct = default)
        {
            LastAction = "delete";
            LastDelete = (workspaceId, taskId);
            return OnDelete is not null ? OnDelete(workspaceId, taskId, ct) : Task.FromResult(true);
        }

        public Task<TaskAdminGetResult> ApplyCommandAsync(TaskAdminCommandRequest request, CancellationToken ct = default)
        {
            LastAction = request.Command;
            LastCommand = request;
            return OnCommand is not null ? OnCommand(request, ct) : Task.FromResult(GetResult(taskId: request.TaskId));
        }

        public TaskAdminConvertRequest? LastConvert { get; private set; }
        public Func<TaskAdminConvertRequest, CancellationToken, Task<TaskAdminConvertResult>>? OnConvert { get; set; }

        public Task<TaskAdminConvertResult> ConvertIssueAsync(TaskAdminConvertRequest request, CancellationToken ct = default)
        {
            LastAction = "convert";
            LastConvert = request;
            if (OnConvert is not null)
            {
                return OnConvert(request, ct);
            }

            return Task.FromResult(new TaskAdminConvertResult
            {
                Source = GetResult(taskId: request.TaskId),
                Target = GetResult(taskId: "converted-target"),
            });
        }

        public TaskAdminBatchUpdateRequest? LastBatchUpdate { get; private set; }
        public Func<TaskAdminBatchUpdateRequest, CancellationToken, Task<TaskAdminBatchUpdateResult>>? OnBatchUpdate { get; set; }

        public Task<TaskAdminBatchUpdateResult> BatchUpdateAsync(TaskAdminBatchUpdateRequest request, CancellationToken ct = default)
        {
            LastAction = "batch_update";
            LastBatchUpdate = request;
            if (OnBatchUpdate is not null)
            {
                return OnBatchUpdate(request, ct);
            }

            return Task.FromResult(new TaskAdminBatchUpdateResult
            {
                SucceededCount = request.TaskIds.Count,
                SkippedCount = 0,
                Items = request.TaskIds.Select(id => new TaskAdminBatchUpdateItem
                {
                    TaskId = id,
                    Succeeded = true,
                    Version = 2,
                }).ToList(),
            });
        }
    }

    // ─────────────────────────────────────────────────────────────
    // CRUD action 路由
    // ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task ManagementGrant_RechecksEveryTaskCallEvenWithAllowedEvidence()
    {
        var service = new FakeWorkspaceTaskAdminService();
        var checker = new TestTaskGrant();
        var tool = new ManageTasksTool(service, Options.Create(new WorkspaceTaskFeatureOptions { Enabled = true }),
            NullLogger<ManageTasksTool>.Instance, checker);
        var identity = new RuntimeExecutionIdentity { Kind = RuntimeExecutionKind.ConversationTurn,
            ConversationId = SessionId, RunId = "run", TraceId = null, TaskBoardUserId = "writer" };
        var context = Context() with { PermissionEvidence = new("call", "allowed"), ExecutionIdentity = identity };
        var granted = checker.Caller = new() { Capabilities = new() };
        ParseOutput(await RunAsync(tool, """{"action":"list"}""", context));
        ParseOutput(await RunAsync(tool, """{"action":"delete","task_id":"discard"}""", context));
        ParseOutput(await RunAsync(tool, """{"action":"submit_verification","task_id":"card","expected_version":2}""", context));
        AssertErrorCode(await RunAsync(tool, """{"action":"accept","task_id":"card","expected_version":2}""", context), "policy.invalid");
        ParseOutput(await RunAsync(tool, """{"action":"accept","task_id":"card","expected_version":2,"expected_verification_id":"verified"}""", context));
        Assert.AreEqual("verified", service.LastCommand!.ExpectedVerificationId);
        Assert.AreEqual(AgentId, service.LastCommand!.ActorId);
        foreach (var deniedIdentity in new[] { identity with { TaskBoardUserId = "reader" },
                     identity with { TaskBoardRestricted = true }, identity with { Kind = RuntimeExecutionKind.SubAgent } })
        {
            AssertErrorCode(await RunAsync(tool, """{"action":"list"}""", context with { ExecutionIdentity = deniedIdentity }), "Forbidden");
            AssertErrorCode(await RunAsync(tool, """{"action":"get","task_id":"#444_02"}""",
                context with { ExecutionIdentity = deniedIdentity }), "Forbidden");
        }
        foreach (var denied in new[] { granted with { IsFrozen = true }, granted with { IsEnabled = false },
                     granted with { Lifecycle = "TaskBound", BoundTaskId = "t" }, granted with { BoundTaskId = "t" },
                     granted with { Capabilities = granted.Capabilities with { AllowTools = false } }, null })
        {
            checker.Caller = denied;
            AssertErrorCode(await RunAsync(tool, """{"action":"create","title":"blocked"}""", context), "Forbidden");
            Assert.IsNull(service.LastCreate);
        }
    }

    [TestMethod]
    public async Task List_RoutesToListTasksAsync_AndPassesFilters()
    {
        var svc = new FakeWorkspaceTaskAdminService();

        var result = await RunAsync(
            Tool(svc),
            """{"action":"list","status":"Backlog","board_column":"Todo","agent_id":"agent-9","priority":"p0","limit":10,"cursor":"1|task-2"}""");

        var root = ParseOutput(result);
        Assert.AreEqual(0, root.GetProperty("total").GetInt32());
        Assert.AreEqual("list", svc.LastAction);
        var query = svc.LastList!;
        Assert.AreEqual(WorkspaceId, query.WorkspaceId);
        Assert.AreEqual("Backlog", query.Status);
        Assert.AreEqual("Todo", query.BoardColumn);
        Assert.AreEqual("agent-9", query.AgentId);
        Assert.AreEqual("p0", query.Priority);
        Assert.AreEqual(10, query.Limit);
        Assert.AreEqual("1|task-2", query.Cursor);
    }

    [TestMethod]
    public async Task List_DefaultsLimitTo50()
    {
        var svc = new FakeWorkspaceTaskAdminService();

        await RunAsync(Tool(svc), """{"action":"list"}""");

        Assert.AreEqual(50, svc.LastList!.Limit);
    }

    [TestMethod]
    public async Task Create_RoutesToCreateTaskAsync_AndPassesFields()
    {
        var svc = new FakeWorkspaceTaskAdminService();

        var result = await RunAsync(
            Tool(svc),
            """{"action":"create","title":"T","description":"D","acceptance_criteria":"A","priority":"p1","execution_window":"anytime","preferred_agent_id":"agent-9","not_before_utc":"2026-08-18T00:00:00Z","due_at_utc":"2026-08-19T00:00:00Z","sort_order":7}""");

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("task-1", ParseOutput(result).GetProperty("task").GetProperty("task_id").GetString());
        Assert.AreEqual("create", svc.LastAction);
        var req = svc.LastCreate!;
        Assert.AreEqual(WorkspaceId, req.WorkspaceId);
        Assert.AreEqual("T", req.Title);
        Assert.AreEqual("D", req.Description);
        Assert.AreEqual("A", req.AcceptanceCriteria);
        Assert.AreEqual("p1", req.Priority);
        Assert.AreEqual("anytime", req.ExecutionWindow);
        Assert.AreEqual("agent-9", req.PreferredAgentId);
        Assert.AreEqual(new DateTimeOffset(2026, 8, 18, 0, 0, 0, TimeSpan.Zero), req.NotBeforeUtc!.Value);
        Assert.AreEqual(new DateTimeOffset(2026, 8, 19, 0, 0, 0, TimeSpan.Zero), req.DueAtUtc!.Value);
        Assert.AreEqual(7L, req.SortOrder!.Value);
    }

    [TestMethod]
    public async Task Get_RoutesToGetTaskAsync_AndSerializesDetail()
    {
        var svc = new FakeWorkspaceTaskAdminService();

        var root = ParseOutput(await RunAsync(Tool(svc), """{"action":"get","task_id":"task-1"}"""));

        Assert.AreEqual("get", svc.LastAction);
        var get = svc.LastGet!.Value;
        Assert.AreEqual(WorkspaceId, get.WorkspaceId);
        Assert.AreEqual("task-1", get.TaskId);
        Assert.AreEqual("task-1", root.GetProperty("task").GetProperty("task_id").GetString());
    }

    [TestMethod]
    public async Task Update_RoutesToUpdateTaskAsync_AndPassesFields()
    {
        var svc = new FakeWorkspaceTaskAdminService();

        var result = await RunAsync(
            Tool(svc),
            """{"action":"update","task_id":"task-1","expected_version":3,"title":"T2","priority":"p2","status":"Ready"}""");

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("update", svc.LastAction);
        var req = svc.LastUpdate!;
        Assert.AreEqual(WorkspaceId, req.WorkspaceId);
        Assert.AreEqual("task-1", req.TaskId);
        Assert.AreEqual(3, req.ExpectedVersion!.Value);
        Assert.AreEqual("T2", req.Title);
        Assert.AreEqual("p2", req.Priority);
        Assert.AreEqual("Ready", req.Status);
    }

    [TestMethod]
    public async Task Delete_RoutesToDeleteTaskAsync_AndSerializesTrue()
    {
        var svc = new FakeWorkspaceTaskAdminService();

        var root = ParseOutput(await RunAsync(Tool(svc), """{"action":"delete","task_id":"task-1"}"""));

        Assert.AreEqual("delete", svc.LastAction);
        var del = svc.LastDelete!.Value;
        Assert.AreEqual(WorkspaceId, del.WorkspaceId);
        Assert.AreEqual("task-1", del.TaskId);
        Assert.IsTrue(root.GetBoolean());
    }

    // ─────────────────────────────────────────────────────────────
    // 命令 action 路由
    // ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task CommandActions_RouteToApplyCommandAsync()
    {
        var commands = new[] { "assign", "run_now", "stop_execution", "close", "cancel", "reopen", "archive", "mark_failed", "resume", "requeue" };

        foreach (var cmd in commands)
        {
            var svc = new FakeWorkspaceTaskAdminService();
            var extra = cmd switch
            {
                "assign" => ",\"agent_id\":\"agent-2\"",
                "run_now" => ",\"agent_id\":\"agent-2\",\"window_decision\":\"anytime\"",
                "stop_execution" => "",
                _ => ",\"reason\":\"because\"",
            };
            var argsJson = $$"""{"action":"{{cmd}}","task_id":"task-1"{{extra}}}""";

            var result = await RunAsync(Tool(svc), argsJson);

            Assert.IsTrue(result.Success, result.Error);
            Assert.AreEqual(cmd, svc.LastAction, $"action '{cmd}' 应路由到 ApplyCommandAsync");
            var req = svc.LastCommand!;
            Assert.AreEqual(WorkspaceId, req.WorkspaceId);
            Assert.AreEqual("task-1", req.TaskId);
            Assert.AreEqual(cmd, req.Command);
        }
    }

    [TestMethod]
    public async Task StopExecution_AdvertisesBothForms_AndForwardsActorAndVersion()
    {
        var svc = new FakeWorkspaceTaskAdminService();
        var tool = Tool(svc);
        StringAssert.Contains(tool.Descriptor.Description, "stop_execution");
        foreach (var name in new[] { "action", "command" })
            StringAssert.Contains(tool.Descriptor.Parameters.Properties.Single(p => p.Name == name).Description, "stop_execution");

        var result = await RunAsync(tool, """{"command":" STOP_EXECUTION ","task_id":"task-1","expected_version":7}""");
        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("stop_execution", svc.LastCommand!.Command);
        Assert.AreEqual(AgentId, svc.LastCommand.ActorId);
        Assert.AreEqual(7, svc.LastCommand.ExpectedVersion);
    }

    [TestMethod]
    [DataRow("""{"action":"stop_execution"}""", "task_id")]
    [DataRow("""{"command":"stop_execution","task_id":" "}""", "task_id")]
    [DataRow("""{"action":"stop_execution","task_id":"task-1","expected_version":0}""", "expected_version")]
    public async Task StopExecution_InvalidArguments_RejectBeforeDispatch(string json, string field)
    {
        var svc = new FakeWorkspaceTaskAdminService();
        var error = ParseError(await RunAsync(Tool(svc), json));
        Assert.AreEqual("task.invalid_transition", error.GetProperty("code").GetString());
        StringAssert.Contains(error.GetProperty("message").GetString(), field);
        Assert.IsNull(svc.LastAction);
    }

    [TestMethod]
    public async Task DeniedPermissionRejectsBoardWritesBeforeDispatch()
    {
        var svc = new FakeWorkspaceTaskAdminService();
        var context = Context() with { PermissionEvidence = new ToolPermissionEvidence("call", "denied") };
        var result = await RunAsync(Tool(svc), """{"action":"create","title":"denied"}""", context);
        AssertErrorCode(result, "capability.missing");
        Assert.IsNull(svc.LastAction);
    }

    [TestMethod]
    public async Task StopExecution_MissingIdentityOrDenied_RejectBeforeDispatch()
    {
        var svc = new FakeWorkspaceTaskAdminService();
        foreach (var context in new[]
        {
            Context() with { AgentInstanceId = " " },
            Context() with { WorkspaceId = "" },
            Context() with { PermissionEvidence = new ToolPermissionEvidence("call", "denied") },
        })
        {
            var result = await RunAsync(Tool(svc), """{"action":"stop_execution","task_id":"task-1"}""", context);
            AssertErrorCode(result, "capability.missing");
            Assert.IsNull(svc.LastAction);
        }
    }

    [TestMethod]
    public async Task Command_PassesAgentWindowDecisionAndReason()
    {
        var svc = new FakeWorkspaceTaskAdminService();

        await RunAsync(Tool(svc), """{"action":"run_now","task_id":"task-1","agent_id":"agent-2","window_decision":"anytime","reason":"why"}""");

        var req = svc.LastCommand!;
        Assert.AreEqual("run_now", req.Command);
        Assert.AreEqual("agent-2", req.AgentId);
        Assert.AreEqual("anytime", req.WindowDecision);
        Assert.AreEqual("why", req.Reason);
    }

    [TestMethod]
    public async Task CommandFallback_UsesCommandWhenActionMissing()
    {
        var svc = new FakeWorkspaceTaskAdminService();

        var result = await RunAsync(Tool(svc), """{"command":"assign","task_id":"task-1","agent_id":"agent-2"}""");

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("assign", svc.LastAction);
        Assert.IsNotNull(svc.LastCommand);
    }

    // ─────────────────────────────────────────────────────────────
    // ActorId 透传
    // ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task CreateUpdateCommand_PassActorIdFromContextAgentInstanceId()
    {
        var create = new FakeWorkspaceTaskAdminService();
        await RunAsync(Tool(create), """{"action":"create","title":"T"}""");
        Assert.AreEqual(AgentId, create.LastCreate!.ActorId);

        var update = new FakeWorkspaceTaskAdminService();
        await RunAsync(Tool(update), """{"action":"update","task_id":"task-1"}""");
        Assert.AreEqual(AgentId, update.LastUpdate!.ActorId);

        var command = new FakeWorkspaceTaskAdminService();
        await RunAsync(Tool(command), """{"action":"cancel","task_id":"task-1"}""");
        Assert.AreEqual(AgentId, command.LastCommand!.ActorId);
    }

    // ─────────────────────────────────────────────────────────────
    // 错误分支
    // ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Disabled_ReturnsCapabilityMissing()
    {
        var result = await RunAsync(Tool(new FakeWorkspaceTaskAdminService(), enabled: false), """{"action":"list"}""");

        var error = ParseError(result);
        Assert.AreEqual("capability.missing", error.GetProperty("code").GetString());
        Assert.AreEqual("Workspace task tools are disabled (WorkspaceTasks.Enabled=false).", error.GetProperty("message").GetString());
    }

    [TestMethod]
    public async Task UnknownAction_ReturnsInvalidTransition()
    {
        var svc = new FakeWorkspaceTaskAdminService();

        var result = await RunAsync(Tool(svc), """{"action":"bogus"}""");

        var error = ParseError(result);
        Assert.AreEqual("task.invalid_transition", error.GetProperty("code").GetString());
        Assert.IsNull(svc.LastAction);
    }

    [TestMethod]
    public async Task MissingActionAndCommand_ReturnsInvalidTransition()
    {
        var svc = new FakeWorkspaceTaskAdminService();

        var result = await RunAsync(Tool(svc), "{}");

        AssertErrorCode(result, "task.invalid_transition");
    }

    [TestMethod]
    public async Task Get_ServiceReturnsNull_ReturnsNotFound()
    {
        var svc = new FakeWorkspaceTaskAdminService
        {
            OnGet = (_, _, _) => Task.FromResult<TaskAdminGetResult?>(null),
        };

        var result = await RunAsync(Tool(svc), """{"action":"get","task_id":"task-1"}""");

        var error = ParseError(result);
        Assert.AreEqual("task.not_found", error.GetProperty("code").GetString());
        Assert.AreEqual("task-1", error.GetProperty("task_id").GetString());
    }

    [TestMethod]
    public async Task Delete_ServiceReturnsFalse_ReturnsCannotHardDelete()
    {
        var svc = new FakeWorkspaceTaskAdminService
        {
            OnDelete = (_, _, _) => Task.FromResult(false),
        };

        var result = await RunAsync(Tool(svc), """{"action":"delete","task_id":"task-1"}""");

        var error = ParseError(result);
        Assert.AreEqual("task.cannot_hard_delete", error.GetProperty("code").GetString());
        Assert.AreEqual("task-1", error.GetProperty("task_id").GetString());
    }

    [TestMethod]
    public async Task ServiceThrows_ReturnsUnifiedErrorJson()
    {
        var svc = new FakeWorkspaceTaskAdminService
        {
            OnList = (_, _) => Task.FromException<TaskAdminListResult>(
                new TaskStoreException(TaskErrorCode.TaskVersionConflict, "version conflict", "task-1", actualVersion: 5)),
        };

        var result = await RunAsync(Tool(svc), """{"action":"list"}""");

        var error = ParseError(result);
        Assert.AreEqual("task.version_conflict", error.GetProperty("code").GetString());
        Assert.AreEqual(5, error.GetProperty("current_version").GetInt32());
    }

    [TestMethod]
    public void ManageTasks_Is_AutoAllowed_After_Low_Reclassification()
    {
        // 2026-08-28 裁定：task 看板元数据，非用户数据直接损坏/泄露，由 Medium 降为 Low ⇒ AutoAllowed 免审直通。
        var policy = new PuddingRuntime.Services.Tools.ToolPermissionPolicyService();
        var descriptor = Tool(new FakeWorkspaceTaskAdminService()).Descriptor;
        var decision = policy.Classify(descriptor);

        Assert.AreEqual(ToolPermissionLevel.Low, descriptor.PermissionLevel);
        Assert.AreEqual(ToolPermissionTier.AutoAllowed, decision.Tier);
        Assert.IsFalse(decision.RequiresRuntimeAuthorization);
    }

    [TestMethod]
    public void Descriptor_Description_MentionsConvertAndBatchUpdate()
    {
        var descriptor = Tool(new FakeWorkspaceTaskAdminService()).Descriptor;
        StringAssert.Contains(descriptor.Description, "convert");
        StringAssert.Contains(descriptor.Description, "batch_update");
    }
}
