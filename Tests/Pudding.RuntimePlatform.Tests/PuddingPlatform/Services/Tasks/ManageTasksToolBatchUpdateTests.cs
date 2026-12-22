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
/// manage_tasks 的批量字段变更（action=batch_update）测试：真实 ManageTasksTool → WorkspaceTaskAdminService → SQLite。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class ManageTasksToolBatchUpdateTests
{
    private const string WorkspaceId = "ws-manage-batch";
    private const string AgentId = "agent-1";
    private const string SessionId = "session-1";

    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private ManageTasksTool _manage = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-manage-batch", Guid.NewGuid().ToString("N"));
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

    private async Task<string> RunFailAsync(Dictionary<string, object?> args)
    {
        var result = await _manage.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-" + Guid.NewGuid().ToString("N")[..8],
            ArgumentsJson = JsonSerializer.Serialize(args),
            Context = new ToolExecutionContext { WorkspaceId = WorkspaceId, SessionId = SessionId, AgentInstanceId = AgentId },
        });

        Assert.IsFalse(result.Success, "期望失败但执行成功。");
        Assert.IsNotNull(result.Error);
        return result.Error!;
    }

    [TestMethod]
    public async Task BatchUpdate_UpdatesPrioritiesAndReportsSkipped()
    {
        var first = (await RunOkAsync(new Dictionary<string, object?> { ["action"] = "create", ["title"] = "批量一" }))
            .GetProperty("task").GetProperty("task_id").GetString()!;
        var second = (await RunOkAsync(new Dictionary<string, object?> { ["action"] = "create", ["title"] = "批量二" }))
            .GetProperty("task").GetProperty("task_id").GetString()!;

        var result = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "batch_update",
            ["task_ids"] = new[] { first, second, "missing-task", first },
            ["priority"] = "p1",
        });

        Assert.AreEqual(2, result.GetProperty("succeeded_count").GetInt32());
        Assert.AreEqual(1, result.GetProperty("skipped_count").GetInt32());
        var items = result.GetProperty("items");
        Assert.AreEqual(3, items.GetArrayLength(), "重复的 task_id 应去重保序。");
        Assert.IsTrue(items[0].GetProperty("succeeded").GetBoolean());
        Assert.IsFalse(items[2].GetProperty("succeeded").GetBoolean());
        Assert.AreEqual("task.not_found", items[2].GetProperty("code").GetString());

        var reread = await RunOkAsync(new Dictionary<string, object?> { ["action"] = "get", ["task_id"] = first });
        Assert.AreEqual("p1", reread.GetProperty("task").GetProperty("priority").GetString());
        var rereadSecond = await RunOkAsync(new Dictionary<string, object?> { ["action"] = "get", ["task_id"] = second });
        Assert.AreEqual("p1", rereadSecond.GetProperty("task").GetProperty("priority").GetString());
    }

    [TestMethod]
    public async Task BatchUpdate_NoChangeOrEmptyIds_IsRejectedWithPolicyInvalid()
    {
        var taskId = (await RunOkAsync(new Dictionary<string, object?> { ["action"] = "create", ["title"] = "校验" }))
            .GetProperty("task").GetProperty("task_id").GetString()!;

        var noChange = await RunFailAsync(new Dictionary<string, object?>
        {
            ["action"] = "batch_update",
            ["task_ids"] = new[] { taskId },
        });
        StringAssert.Contains(noChange, "policy.invalid");

        var emptyIds = await RunFailAsync(new Dictionary<string, object?>
        {
            ["action"] = "batch_update",
            ["task_ids"] = Array.Empty<string>(),
            ["priority"] = "p1",
        });
        StringAssert.Contains(emptyIds, "policy.invalid");
    }
}
