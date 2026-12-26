using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.TaskTools;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>
/// manage_tasks 的 WM-1 字段面测试：work_item_kind / module_id / milestone_id（含 clear_module / clear_milestone）。
/// 真实 ManageTasksTool → WorkspaceTaskAdminService → SQLite（与 HTTP 面同源）。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class ManageTasksToolWorkItemFieldsTests
{
    private const string WorkspaceId = "ws-manage-wm1";
    private const string AgentId = "agent-1";
    private const string SessionId = "session-1";

    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private ManageTasksTool _manage = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-manage-wm1", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
            await PuddingPlatform.Services.Pipelines.TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        }

        _manage = new ManageTasksTool(
            new WorkspaceTaskAdminService(_factory),
            Options.Create(new WorkspaceTaskFeatureOptions { Enabled = true }),
            NullLogger<ManageTasksTool>.Instance, new PuddingRuntimeTests.Tools.TestTaskGrant(), new TaskDiscussionService(_factory));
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

    private async Task SeedModuleAndMilestoneAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.TaskModules.Add(new WorkspaceTaskModuleEntity
        {
            ModuleId = "mod-1",
            WorkspaceId = WorkspaceId,
            Name = "任务管理",
            SortOrder = 1,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });
        db.TaskModules.Add(new WorkspaceTaskModuleEntity
        {
            ModuleId = "mod-2",
            WorkspaceId = WorkspaceId,
            Name = "前端",
            SortOrder = 2,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });
        db.TaskMilestones.Add(new WorkspaceTaskMilestoneEntity
        {
            MilestoneId = "ms-1",
            WorkspaceId = WorkspaceId,
            Title = "2027 Q1",
            SortOrder = 1,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });
        db.TaskMilestones.Add(new WorkspaceTaskMilestoneEntity
        {
            MilestoneId = "ms-2",
            WorkspaceId = WorkspaceId,
            Title = "2027 Q2",
            SortOrder = 2,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    [TestMethod]
    public async Task Create_WithKindModuleAndMilestone_PersistsAll()
    {
        await SeedModuleAndMilestoneAsync();

        var created = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "缺陷单",
            ["work_item_kind"] = "defect",
            ["module_id"] = "mod-1",
            ["milestone_id"] = "ms-1",
        });
        var task = created.GetProperty("task");
        Assert.AreEqual("defect", task.GetProperty("work_item_kind").GetString());
        Assert.AreEqual("mod-1", task.GetProperty("module_id").GetString());
        Assert.AreEqual("ms-1", task.GetProperty("milestone_id").GetString());

        var readBack = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "get",
            ["task_id"] = task.GetProperty("task_id").GetString(),
        });
        var reread = readBack.GetProperty("task");
        Assert.AreEqual("defect", reread.GetProperty("work_item_kind").GetString());
        Assert.AreEqual("mod-1", reread.GetProperty("module_id").GetString());
        Assert.AreEqual("ms-1", reread.GetProperty("milestone_id").GetString());
    }

    [TestMethod]
    public async Task Update_SetsKindModuleAndMilestone_ThenClearsModuleAndMilestone()
    {
        await SeedModuleAndMilestoneAsync();
        var taskId = (await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "待归类任务",
        })).GetProperty("task").GetProperty("task_id").GetString()!;

        var updated = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "update",
            ["task_id"] = taskId,
            ["work_item_kind"] = "requirement",
            ["module_id"] = "mod-2",
            ["milestone_id"] = "ms-2",
        });
        var ut = updated.GetProperty("task");
        Assert.AreEqual("requirement", ut.GetProperty("work_item_kind").GetString());
        Assert.AreEqual("mod-2", ut.GetProperty("module_id").GetString());
        Assert.AreEqual("ms-2", ut.GetProperty("milestone_id").GetString());

        var cleared = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "update",
            ["task_id"] = taskId,
            ["clear_module"] = true,
            ["clear_milestone"] = true,
        });
        var ct = cleared.GetProperty("task");
        Assert.IsFalse(ct.TryGetProperty("module_id", out _), "清除后 module_id 应为 null（wire 省略）。");
        Assert.IsFalse(ct.TryGetProperty("milestone_id", out _), "清除后 milestone_id 应为 null（wire 省略）。");
        Assert.AreEqual("requirement", ct.GetProperty("work_item_kind").GetString());
    }

    [TestMethod]
    public async Task Update_WithConflictingClearAndValue_IsRejected()
    {
        await SeedModuleAndMilestoneAsync();
        var taskId = (await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "互斥校验",
        })).GetProperty("task").GetProperty("task_id").GetString()!;

        var moduleConflict = await RunFailAsync(new Dictionary<string, object?>
        {
            ["action"] = "update",
            ["task_id"] = taskId,
            ["module_id"] = "mod-1",
            ["clear_module"] = true,
        });
        StringAssert.Contains(moduleConflict, "policy.invalid");

        var milestoneConflict = await RunFailAsync(new Dictionary<string, object?>
        {
            ["action"] = "update",
            ["task_id"] = taskId,
            ["milestone_id"] = "ms-1",
            ["clear_milestone"] = true,
        });
        StringAssert.Contains(milestoneConflict, "policy.invalid");
    }

    [TestMethod]
    public async Task Create_WithUnknownModuleOrMilestone_IsRejected()
    {
        await SeedModuleAndMilestoneAsync();

        var badModule = await RunFailAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "坏模块",
            ["module_id"] = "nope",
        });
        StringAssert.Contains(badModule, "task.module_not_found");

        var badMilestone = await RunFailAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "坏里程碑",
            ["milestone_id"] = "nope",
        });
        StringAssert.Contains(badMilestone, "task.milestone_not_found");
    }

    [TestMethod]
    public async Task NumberedChildren_CompactVerboseAndDetail_ReturnBoardKeys()
    {
        var parent = (await RunOkAsync(new() { ["action"] = "create", ["title"] = "parent" })).GetProperty("task");
        var id = parent.GetProperty("task_id").GetString();
        var result = await RunOkAsync(new()
        {
            ["action"] = "create", ["title"] = "child", ["parent_task_id"] = id,
            ["work_item_kind"] = "defect", ["defect_severity"] = "major"
        });
        Assert.AreEqual(1, result.GetProperty("task").GetProperty("version").GetInt32());
        foreach (var verbose in new[] { false, true })
        {
            var page = await RunOkAsync(new()
            {
                ["action"] = "list", ["q"] = "1_01", ["defect_severity"] = "major", ["verbose"] = verbose
            });
            var child = page.GetProperty("items").EnumerateArray().Single();
            Assert.AreEqual("#1_01", child.GetProperty("displayKey").GetString());
            Assert.AreEqual("major", child.GetProperty("defectSeverity").GetString());
            Assert.AreEqual(1L, child.GetProperty("subtaskNumber").GetInt64());
        }
        var detail = await RunOkAsync(new() { ["action"] = "get", ["task_id"] = id, ["include_children"] = true });
        Assert.AreEqual("#1_01", detail.GetProperty("children")[0].GetProperty("displayKey").GetString());
    }

    [TestMethod]
    public async Task CreateAndUpdate_DefectSeverity_RoundTripsAndClears()
    {
        var created = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "缺陷严重度",
            ["work_item_kind"] = "defect",
            ["defect_severity"] = "critical",
        });
        var task = created.GetProperty("task");
        Assert.AreEqual("critical", task.GetProperty("defect_severity").GetString());
        Assert.AreEqual("critical", task.GetProperty("defectSeverity").GetString());
        Assert.AreEqual("#1", task.GetProperty("displayKey").GetString());
        Assert.AreEqual(1L, task.GetProperty("taskNumber").GetInt64());
        Assert.AreEqual(JsonValueKind.Null, task.GetProperty("subtaskNumber").ValueKind);

        var taskId = task.GetProperty("task_id").GetString()!;
        var updated = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "update",
            ["task_id"] = taskId,
            ["defect_severity"] = "blocker",
        });
        Assert.AreEqual("blocker", updated.GetProperty("task").GetProperty("defect_severity").GetString());

        var cleared = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "update",
            ["task_id"] = taskId,
            ["clear_defect_severity"] = true,
        });
        Assert.IsFalse(cleared.GetProperty("task").TryGetProperty("defect_severity", out _));

        var conflict = await RunFailAsync(new Dictionary<string, object?>
        {
            ["action"] = "update",
            ["task_id"] = taskId,
            ["defect_severity"] = "minor",
            ["clear_defect_severity"] = true,
        });
        StringAssert.Contains(conflict, "policy.invalid");
    }

    [TestMethod]
    public async Task Split_MatchesDeepestModuleInWorkspace_AndKeepsNormalizedScopes()
    {
        var modules = new TaskModuleStore(_factory, TimeProvider.System);
        var src = await modules.CreateAsync(WorkspaceId, "源码", defaultWriteScopes: ["src"]);
        var ui = await modules.CreateAsync(WorkspaceId, "界面", src.ModuleId, defaultWriteScopes: ["src/ui/**"]);
        await modules.CreateAsync("other", "其他空间", defaultWriteScopes: ["src/ui/forms"]);
        var parent = (await RunOkAsync(new() { ["action"] = "create", ["title"] = "需求" }))
            .GetProperty("task").GetProperty("task_id").GetString();
        var child = (await RunOkAsync(new()
        {
            ["action"] = "create", ["title"] = "表单", ["parent_task_id"] = parent,
            ["write_scopes"] = new[] { @"SRC\ui\forms\**", "src/ui/test" }
        })).GetProperty("task");
        Assert.AreEqual(ui.ModuleId, child.GetProperty("module_id").GetString());
        var stored = await new SqliteWorkspaceTaskStore(_factory)
            .GetTaskAsync(WorkspaceId, child.GetProperty("task_id").GetString()!);
        Assert.AreEqual(parent, stored!.ParentTaskId);
        CollectionAssert.AreEqual(new[] { "SRC/ui/forms", "src/ui/test" }, stored.WritePlan!.WriteScopes);
    }

    [TestMethod]
    public async Task Match_RespectsBoundariesAmbiguityAllPathsAndManualChoice()
    {
        var modules = new TaskModuleStore(_factory, TimeProvider.System);
        var ui = await modules.CreateAsync(WorkspaceId, "UI", defaultWriteScopes: ["src/ui"]);
        var docs = await modules.CreateAsync(WorkspaceId, "文档", defaultWriteScopes: ["docs", "../invalid"]);
        var store = new SqliteWorkspaceTaskStore(_factory);
        Task<WorkspaceTask> Create(string[] scopes, string? module = null) => store.CreateTaskAsync(new()
        {
            WorkspaceId = WorkspaceId, Title = "child", ModuleId = module, WritePlan = new(null, scopes, null, null)
        });
        Assert.IsNull((await Create(["src/ui-kit"])).ModuleId);
        Assert.IsNull((await Create(["src/ui", "docs"])).ModuleId);
        Assert.AreEqual(docs.ModuleId, (await Create(["src/ui"], docs.ModuleId)).ModuleId);
        Assert.AreEqual(ui.ModuleId, (await Create(["src/ui"])).ModuleId);
        await modules.CreateAsync(WorkspaceId, "UI2", defaultWriteScopes: ["src/ui"]);
        Assert.IsNull((await Create(["src/ui"])).ModuleId);
    }

    private async Task<JsonElement> RunOkAsync(Dictionary<string, object?> args)
    {
        var result = await _manage.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-" + Guid.NewGuid().ToString("N")[..8],
            ArgumentsJson = JsonSerializer.Serialize(args),
            Context = Context(),
        });

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(result.Output);
        return JsonDocument.Parse(result.Output!).RootElement;
    }

    private async Task<string> RunFailAsync(Dictionary<string, object?> args)
    {
        var result = await _manage.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-" + Guid.NewGuid().ToString("N")[..8],
            ArgumentsJson = JsonSerializer.Serialize(args),
            Context = Context(),
        });

        Assert.IsFalse(result.Success, "期望失败但执行成功。");
        Assert.IsNotNull(result.Error);
        return result.Error!;
    }

    private static ToolExecutionContext Context() => new()
    {
        WorkspaceId = WorkspaceId,
        SessionId = SessionId,
        AgentInstanceId = AgentId,
    };
}
