using System.Text.Json;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>
/// manage_tasks 的批量字段变更（action=batch_update）测试：真实 ManageTasksTool → WorkspaceTaskAdminService → SQLite。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class ManageTasksToolBatchUpdateTests : ManageTasksToolTestBase
{
    protected override string WorkspaceId => "ws-manage-batch";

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
