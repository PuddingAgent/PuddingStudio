using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;

namespace PuddingPlatformTests.Controllers;

/// <summary>WM-1 问题转缺陷 / 需求链 HTTP 面测试（TaskController.ConvertIssue / GetConvertedFrom）。</summary>
public sealed partial class TaskControllerTests
{
    [TestMethod]
    public async Task ConvertIssue_ReturnsSourceConvertedAndTargetCreated()
    {
        var issue = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId,
            Title = "日志检索很慢",
            Description = "现象：日志页打开 8 秒",
            WorkItemKind = WorkItemKind.Issue,
        });
        var api = CreateController(userId: "owner");

        var result = await api.ConvertIssue(WorkspaceId, issue.TaskId, new ConvertIssueDto
        {
            TargetKind = "defect",
        }, default);

        var ok = Assert.IsInstanceOfType<OkObjectResult>(result.Result);
        var payload = Assert.IsInstanceOfType<ConvertIssueResultDto>(ok.Value);
        Assert.AreEqual("converted", payload.Source.Resolution);
        Assert.AreEqual(payload.Target.TaskId, payload.Source.ConvertedToTaskId);
        Assert.AreEqual("defect", payload.Target.WorkItemKind);
        Assert.AreEqual("日志检索很慢", payload.Target.Title);
        Assert.AreEqual("owner", payload.Target.CreatedBy);

        // 详情读回：源单 forward 链路 / 目标单 reverse 链路
        var sourceDetail = Assert.IsInstanceOfType<OkObjectResult>((await api.Get(WorkspaceId, issue.TaskId, default)).Result);
        var sourceDto = Assert.IsInstanceOfType<TaskDto>(sourceDetail.Value);
        Assert.AreEqual("converted", sourceDto.Resolution);
        Assert.AreEqual(payload.Target.TaskId, sourceDto.ConvertedToTaskId);

        var reverse = Assert.IsInstanceOfType<OkObjectResult>(
            (await api.GetConvertedFrom(WorkspaceId, payload.Target.TaskId, default)).Result);
        var reverseDto = Assert.IsInstanceOfType<ConvertedFromDto>(reverse.Value);
        Assert.AreEqual(issue.TaskId, reverseDto.SourceTaskId);
    }

    [TestMethod]
    public async Task ConvertIssue_NonIssue_Returns422PolicyInvalid()
    {
        var task = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId,
            Title = "普通任务",
            WorkItemKind = WorkItemKind.Task,
        });
        var api = CreateController(userId: "owner");

        var result = await api.ConvertIssue(WorkspaceId, task.TaskId, new ConvertIssueDto
        {
            TargetKind = "defect",
        }, default);

        var error = Assert.IsInstanceOfType<ObjectResult>(result.Result);
        Assert.AreEqual(422, error.StatusCode);
        var body = Assert.IsInstanceOfType<TaskErrorResponse>(error.Value);
        Assert.AreEqual("policy.invalid", body.Code);
        Assert.IsNull((await _store.GetTaskAsync(WorkspaceId, task.TaskId))!.ConvertedToTaskId);
    }

    [TestMethod]
    public async Task Patch_EmptyOrWhitespaceWorkItemKind_PreservesExistingKind()
    {
        var defect = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId,
            Title = "缺陷单",
            WorkItemKind = WorkItemKind.Defect,
        });
        var api = CreateController(userId: "owner");

        var patchedEmpty = AssertOkDto(await api.Patch(WorkspaceId, defect.TaskId, new PatchTaskDto
        {
            ExpectedVersion = defect.Version,
            WorkItemKind = "",
        }, default));
        Assert.AreEqual("defect", patchedEmpty.WorkItemKind);

        var patchedSpace = AssertOkDto(await api.Patch(WorkspaceId, defect.TaskId, new PatchTaskDto
        {
            ExpectedVersion = patchedEmpty.Version,
            WorkItemKind = "   ",
        }, default));
        Assert.AreEqual("defect", patchedSpace.WorkItemKind);
    }
}
