using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers;

/// <summary>WM-1 批量字段变更 HTTP 测试（TaskController.BatchUpdate：逐单 CAS + 成功/跳过明细）。</summary>
public sealed partial class TaskControllerTests
{
    private Task<TaskMilestone> CreateMilestoneAsync(string title = "v1")
        => new TaskMilestoneStore(_dbFactory, TimeProvider.System).CreateAsync(WorkspaceId, title);

    [TestMethod]
    public async Task Batch_ClientVersionsDoNotOverwriteNewerTasksOrSkipValidOnes()
    {
        var stale = await CreateTaskAsync();
        var valid = await CreateTaskAsync();
        await PatchToVersion2Async(stale.TaskId);
        var result = await CreateController().BatchUpdate(WorkspaceId, new()
        {
            TaskIds = [stale.TaskId, valid.TaskId, "missing", valid.TaskId],
            ExpectedVersions = new() { [stale.TaskId] = 1, [valid.TaskId] = 1, ["missing"] = 1 },
            Status = "Ready",
        });
        var payload = Assert.IsInstanceOfType<BatchTaskUpdateResultDto>(Assert.IsInstanceOfType<OkObjectResult>(result.Result).Value);
        Assert.AreEqual(1, payload.SucceededCount);
        Assert.AreEqual(2, payload.SkippedCount);
        Assert.AreEqual("task.version_conflict", payload.Items[0].Code);
        Assert.AreEqual(2, payload.Items[1].Version);
        Assert.AreEqual("task.not_found", payload.Items[2].Code);
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, (await _store.GetTaskAsync(WorkspaceId, stale.TaskId))!.Status);
        Assert.AreEqual(WorkspaceTaskStatus.Ready, (await _store.GetTaskAsync(WorkspaceId, valid.TaskId))!.Status);
    }

    [TestMethod]
    public async Task Batch_IncompleteVersionsAreRejectedBeforeWritingAnything()
    {
        var task = await CreateTaskAsync();
        var api = CreateController();
        foreach (var versions in new Dictionary<string, int>[]
        {
            new() { [task.TaskId] = 1 },
            new() { [task.TaskId] = 1, ["other"] = 0 },
            new() { [task.TaskId] = 1, ["wrong"] = 2 }
        })
        {
            var result = await api.BatchUpdate(WorkspaceId, new()
            {
                TaskIds = [task.TaskId, "other"], ExpectedVersions = versions, Priority = "p0"
            });
            Assert.IsInstanceOfType<BadRequestObjectResult>(result.Result);
        }
        Assert.AreEqual(1, (await _store.GetTaskAsync(WorkspaceId, task.TaskId))!.Version);
    }

    [TestMethod]
    public async Task Batch_StatusOnly_UsesIndividualTransitionGuards()
    {
        var task = await CreateTaskAsync();
        var api = CreateController();
        async Task<BatchTaskUpdateResultDto> Change(string status)
        {
            var response = await api.BatchUpdate(WorkspaceId, new() { TaskIds = [task.TaskId], Status = status });
            return Assert.IsInstanceOfType<BatchTaskUpdateResultDto>(Assert.IsInstanceOfType<OkObjectResult>(response.Result).Value);
        }
        Assert.AreEqual(1, (await Change("InProgress")).SkippedCount);
        Assert.AreEqual(1, (await Change("Ready")).SucceededCount);
        Assert.AreEqual(WorkspaceTaskStatus.Ready, (await _store.GetTaskAsync(WorkspaceId, task.TaskId))!.Status);
    }

    [TestMethod]
    public async Task Batch_UpdatesPriorityAndMilestone_ReturnsPerItemResults()
    {
        var first = await CreateTaskAsync("批量一");
        var second = await CreateTaskAsync("批量二");
        var milestone = await CreateMilestoneAsync();
        var api = CreateController(userId: "owner");

        var result = await api.BatchUpdate(WorkspaceId, new BatchTaskUpdateDto
        {
            TaskIds = [first.TaskId, second.TaskId, "missing-task", first.TaskId],
            Priority = "p1",
            MilestoneId = milestone.MilestoneId,
        }, default);

        var ok = Assert.IsInstanceOfType<OkObjectResult>(result.Result);
        var payload = Assert.IsInstanceOfType<BatchTaskUpdateResultDto>(ok.Value);
        Assert.HasCount(3, payload.Items, "重复的 task_id 应去重保序。");
        Assert.AreEqual(2, payload.SucceededCount);
        Assert.AreEqual(1, payload.SkippedCount);
        Assert.IsTrue(payload.Items[0].Succeeded);
        Assert.IsTrue(payload.Items[1].Succeeded);
        Assert.IsFalse(payload.Items[2].Succeeded);
        Assert.AreEqual("task.not_found", payload.Items[2].Code);

        var rereadFirst = await _store.GetTaskAsync(WorkspaceId, first.TaskId);
        Assert.AreEqual(TaskPriority.P1, rereadFirst!.Priority);
        Assert.AreEqual(milestone.MilestoneId, rereadFirst.MilestoneId);
        var rereadSecond = await _store.GetTaskAsync(WorkspaceId, second.TaskId);
        Assert.AreEqual(TaskPriority.P1, rereadSecond!.Priority);
        Assert.AreEqual(milestone.MilestoneId, rereadSecond.MilestoneId);
    }

    [TestMethod]
    public async Task Batch_ClearMilestone_AndPerItemFailure_AreReported()
    {
        var milestone = await CreateMilestoneAsync("v2");
        var attached = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId,
            Title = "已排期",
            MilestoneId = milestone.MilestoneId,
        });
        var api = CreateController(userId: "owner");

        var result = await api.BatchUpdate(WorkspaceId, new BatchTaskUpdateDto
        {
            TaskIds = [attached.TaskId],
            ClearMilestone = true,
        }, default);

        var ok = Assert.IsInstanceOfType<OkObjectResult>(result.Result);
        var payload = Assert.IsInstanceOfType<BatchTaskUpdateResultDto>(ok.Value);
        Assert.AreEqual(1, payload.SucceededCount);
        Assert.IsNull((await _store.GetTaskAsync(WorkspaceId, attached.TaskId))!.MilestoneId);

        // 引用不存在的里程碑：单张失败记入跳过明细，不抛 500。
        var bad = await api.BatchUpdate(WorkspaceId, new BatchTaskUpdateDto
        {
            TaskIds = [attached.TaskId],
            MilestoneId = "no-such-milestone",
        }, default);
        var badOk = Assert.IsInstanceOfType<OkObjectResult>(bad.Result);
        var badPayload = Assert.IsInstanceOfType<BatchTaskUpdateResultDto>(badOk.Value);
        Assert.AreEqual(0, badPayload.SucceededCount);
        Assert.AreEqual("task.milestone_not_found", badPayload.Items[0].Code);
    }

    [TestMethod]
    public async Task Batch_InvalidRequests_ReturnBadRequestOr422()
    {
        var task = await CreateTaskAsync("校验");
        var api = CreateController(userId: "owner");

        // 无变更字段
        var noChange = await api.BatchUpdate(WorkspaceId, new BatchTaskUpdateDto
        {
            TaskIds = [task.TaskId],
        }, default);
        Assert.IsInstanceOfType<BadRequestObjectResult>(noChange.Result);

        // 空 taskIds
        var emptyIds = await api.BatchUpdate(WorkspaceId, new BatchTaskUpdateDto
        {
            TaskIds = [],
            Priority = "p1",
        }, default);
        Assert.IsInstanceOfType<BadRequestObjectResult>(emptyIds.Result);

        // clear 与 value 互斥
        var conflict = await api.BatchUpdate(WorkspaceId, new BatchTaskUpdateDto
        {
            TaskIds = [task.TaskId],
            MilestoneId = "ms-1",
            ClearMilestone = true,
        }, default);
        Assert.IsInstanceOfType<BadRequestObjectResult>(conflict.Result);

        // 非法 priority wire → 422 policy.invalid（不进入逐单循环）
        var invalidPriority = await api.BatchUpdate(WorkspaceId, new BatchTaskUpdateDto
        {
            TaskIds = [task.TaskId],
            Priority = "p9",
        }, default);
        var error = Assert.IsInstanceOfType<ObjectResult>(invalidPriority.Result);
        Assert.AreEqual(422, error.StatusCode);
    }
}
