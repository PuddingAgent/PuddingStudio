using System.Text.Json;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>
/// manage_tasks 的问题转化（action=convert）测试：真实 ManageTasksTool → WorkspaceTaskAdminService →
/// TaskConversionService → SQLite（与 HTTP convert 面同源）。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class ManageTasksToolConvertTests : ManageTasksToolTestBase
{
    protected override string WorkspaceId => "ws-manage-convert";

    [TestMethod]
    public async Task Convert_IssueToDefect_ReturnsSourceConvertedAndTargetDefect()
    {
        var issue = (await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "日志检索很慢",
            ["work_item_kind"] = "issue",
        })).GetProperty("task").GetProperty("task_id").GetString()!;

        var converted = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "convert",
            ["task_id"] = issue,
            ["convert_to_kind"] = "defect",
        });

        var source = converted.GetProperty("source").GetProperty("task");
        var target = converted.GetProperty("target").GetProperty("task");
        Assert.AreEqual("converted", source.GetProperty("resolution").GetString());
        Assert.AreEqual(target.GetProperty("task_id").GetString(), source.GetProperty("converted_to_task_id").GetString());
        Assert.AreEqual("defect", target.GetProperty("work_item_kind").GetString());
        Assert.AreEqual("日志检索很慢", target.GetProperty("title").GetString());

        // 读回确认（get 详情 + list 列表项都带 resolution / converted_to_task_id）
        var reread = (await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "get",
            ["task_id"] = issue,
        })).GetProperty("task");
        Assert.AreEqual("converted", reread.GetProperty("resolution").GetString());
        Assert.AreEqual(target.GetProperty("task_id").GetString(), reread.GetProperty("converted_to_task_id").GetString());

        var list = await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "list",
        });
        var item = list.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("task_id").GetString() == issue);
        Assert.AreEqual("converted", item.GetProperty("resolution").GetString());
        Assert.AreEqual(target.GetProperty("task_id").GetString(), item.GetProperty("converted_to_task_id").GetString());
    }

    [TestMethod]
    public async Task Convert_NonIssue_IsRejectedWithPolicyInvalid()
    {
        var task = (await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "普通任务",
        })).GetProperty("task").GetProperty("task_id").GetString()!;

        var error = await RunFailAsync(new Dictionary<string, object?>
        {
            ["action"] = "convert",
            ["task_id"] = task,
            ["convert_to_kind"] = "defect",
        });
        StringAssert.Contains(error, "policy.invalid");
    }

    [TestMethod]
    public async Task Convert_MissingConvertToKind_IsRejectedWithPolicyInvalid()
    {
        var issue = (await RunOkAsync(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["title"] = "缺少目标类型",
            ["work_item_kind"] = "issue",
        })).GetProperty("task").GetProperty("task_id").GetString()!;

        var error = await RunFailAsync(new Dictionary<string, object?>
        {
            ["action"] = "convert",
            ["task_id"] = issue,
        });
        StringAssert.Contains(error, "policy.invalid");
    }
}
