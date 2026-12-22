using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.TaskTools;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>
/// manage_tasks 的 label_names / checklist_items 测试：真实 ManageTasksTool → WorkspaceTaskAdminService →
/// TaskLabelStore / TaskChecklistStore → SQLite。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class ManageTasksToolLabelsChecklistTests
{
    private const string WorkspaceId = "ws-manage-labels";
    private const string AgentId = "agent-1";
    private const string SessionId = "session-1";

    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private ManageTasksTool _manage = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-manage-labels", Guid.NewGuid().ToString("N"));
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

    private async Task<JsonElement> RunOkAsync(Dictionary<string, object?> args)
    {
        var result = await _manage.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-" + Guid.NewGuid().ToString("N")[..8],
            ArgumentsJson = JsonSerializer.Serialize(args),
            Context = new ToolExecutionContext { WorkspaceId = WorkspaceId, SessionId = SessionId, AgentInstanceId = AgentId },
        });

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(result.Output);
        return JsonDocument.Parse(result.Output!).RootElement;
    }

    private static string[] Titles(JsonElement list)
        => list.EnumerateArray().Select(i => i.GetProperty("title").GetString()!).ToArray();

    [TestMethod]
    public async Task Create_WithLabelNamesAndChecklistItems_PersistsAndGetReadsBack()
    {
        var created = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "带标签与清单的任务",
            ["label_names"] = new[] { "前端 UI", "安全红线" },
            ["checklist_items"] = new[] { "编译通过", "独立核验" },
        });
        var taskId = created.GetProperty("task").GetProperty("task_id").GetString()!;

        Assert.AreEqual("前端 UI", created.GetProperty("labels")[0].GetProperty("name").GetString());
        Assert.AreEqual("安全红线", created.GetProperty("labels")[1].GetProperty("name").GetString());
        CollectionAssert.AreEqual(new[] { "编译通过", "独立核验" }, Titles(created.GetProperty("checklist")));

        var reread = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "get",
            ["task_id"] = taskId,
        });
        Assert.AreEqual(2, reread.GetProperty("labels").GetArrayLength());
        var checklist = reread.GetProperty("checklist");
        Assert.AreEqual(2, checklist.GetArrayLength());
        Assert.AreEqual("manual", checklist[0].GetProperty("check_kind").GetString());
        Assert.AreEqual("pending", checklist[0].GetProperty("status").GetString());
    }

    [TestMethod]
    public async Task Update_LabelNames_ReplacesWholeSet_AndChecklistItems_AppendsIdempotently()
    {
        var created = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "待更新",
            ["label_names"] = new[] { "前端 UI" },
            ["checklist_items"] = new[] { "A" },
        });
        var taskId = created.GetProperty("task").GetProperty("task_id").GetString()!;

        var relabeled = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "update",
            ["task_id"] = taskId,
            ["label_names"] = new[] { "安全红线" },
        });
        var labels = relabeled.GetProperty("labels").EnumerateArray()
            .Select(l => l.GetProperty("name").GetString()).ToArray();
        CollectionAssert.AreEqual(new[] { "安全红线" }, labels);

        var extended = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "update",
            ["task_id"] = taskId,
            ["checklist_items"] = new[] { "A", "B" },
        });
        CollectionAssert.AreEqual(new[] { "A", "B" }, Titles(extended.GetProperty("checklist")));
    }
}
