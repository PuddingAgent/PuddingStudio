using Microsoft.AspNetCore.Mvc;
using PuddingPlatform.Controllers.Api;

namespace PuddingPlatformTests.Controllers;

/// <summary>管理端 TaskDto（详情 / catalog / 列表共用投影）透出 parentTaskId。</summary>
public sealed partial class TaskControllerTests
{
    [TestMethod]
    public async Task DetailAndCatalog_ExposeParentTaskId()
    {
        var parent = await CreateTaskAsync("母卡");
        var child = await CreateTaskAsync("子卡");
        await _store.SetParentTaskIdAsync(child.TaskId, parent.TaskId, child.Version, "owner");

        var api = CreateController(userId: "owner");
        var detail = Assert.IsInstanceOfType<OkObjectResult>((await api.Get(WorkspaceId, child.TaskId, default)).Result);
        var dto = Assert.IsInstanceOfType<TaskDto>(detail.Value);
        Assert.AreEqual(parent.TaskId, dto.ParentTaskId);

        var catalog = await api.Catalog(WorkspaceId);
        var page = Assert.IsInstanceOfType<OkObjectResult>(catalog.Result);
        var pageDto = Assert.IsInstanceOfType<TaskCatalogPageDto>(page.Value);
        var item = pageDto.Items.Single(i => i.TaskId == child.TaskId);
        Assert.AreEqual(parent.TaskId, item.ParentTaskId);
        var top = pageDto.Items.Single(i => i.TaskId == parent.TaskId);
        Assert.IsNull(top.ParentTaskId);
    }
}
