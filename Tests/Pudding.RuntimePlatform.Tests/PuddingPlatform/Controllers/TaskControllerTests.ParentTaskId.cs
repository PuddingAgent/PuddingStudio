using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;

namespace PuddingPlatformTests.Controllers;

/// <summary>管理端 TaskDto（详情 / catalog / 列表共用投影）透出 parentTaskId。</summary>
public sealed partial class TaskControllerTests
{
    [TestMethod]
    public async Task Hierarchy_CreateAttachDetach_UsesWorkspaceAndVersion()
    {
        var api = CreateController(userId: "owner");
        var parent = await CreateTaskAsync("任务");
        var other = await CreateTaskAsync("其他任务");
        var response = await api.Create(WorkspaceId, new CreateTaskDto { Title = "子任务", ParentTaskId = parent.TaskId });
        var child = Assert.IsInstanceOfType<TaskDto>(Assert.IsInstanceOfType<CreatedAtActionResult>(response.Result).Value);
        Assert.AreEqual(parent.TaskId, child.ParentTaskId);
        Assert.AreEqual(1, child.Version);
        Assert.AreEqual("#1_01", child.DisplayKey);
        Assert.AreEqual(1L, child.SubtaskNumber);
        Assert.AreEqual(parent.TaskNumber, child.TaskNumber);

        var result = await api.Hierarchy(WorkspaceId, parent.TaskId, default);
        var rows = Assert.IsInstanceOfType<List<TaskDto>>(Assert.IsInstanceOfType<OkObjectResult>(result.Result).Value);
        Assert.AreEqual(2, rows.Count);
        CollectionAssert.AreEqual(new[] { "#1", "#1_01" }, rows.Select(t => t.DisplayKey).ToArray());
        Assert.AreEqual(1, rows.Single(t => t.TaskId == parent.TaskId).ChildCount);
        var nested = await api.Create(WorkspaceId, new CreateTaskDto { Title = "拒绝第三级", ParentTaskId = child.TaskId });
        Assert.AreEqual(422, Assert.IsInstanceOfType<ObjectResult>(nested.Result).StatusCode);
        var attachParent = await api.SetParent(WorkspaceId, parent.TaskId, new(parent.Version, other.TaskId), default);
        Assert.AreEqual(422, Assert.IsInstanceOfType<ObjectResult>(attachParent.Result).StatusCode);
        var wrong = await api.SetParent("other", child.TaskId, new(child.Version, null), default);
        Assert.AreEqual(404, Assert.IsInstanceOfType<ObjectResult>(wrong.Result).StatusCode);
        var detach = await api.SetParent(WorkspaceId, child.TaskId, new(child.Version, null), default);
        var top = Assert.IsInstanceOfType<TaskDto>(Assert.IsInstanceOfType<OkObjectResult>(detach.Result).Value);
        Assert.IsNull(top.ParentTaskId);
        Assert.IsNull(top.SubtaskNumber);
        Assert.AreEqual("#3", top.DisplayKey);
        var stale = await api.SetParent(WorkspaceId, child.TaskId, new(child.Version, other.TaskId), default);
        Assert.AreEqual(409, Assert.IsInstanceOfType<ObjectResult>(stale.Result).StatusCode);
        var attach = await api.SetParent(WorkspaceId, child.TaskId, new(top.Version, other.TaskId), default);
        var attached = AssertOkDto(attach);
        Assert.AreEqual(other.TaskId, attached.ParentTaskId);
        Assert.AreEqual("#2_01", attached.DisplayKey);
        var unchanged = AssertOkDto(await api.SetParent(WorkspaceId, child.TaskId, new(attached.Version, other.TaskId), default));
        Assert.AreEqual(attached.DisplayKey, unchanged.DisplayKey);
        var page = Assert.IsInstanceOfType<OkObjectResult>((await api.Catalog(WorkspaceId)).Result);
        var items = Assert.IsInstanceOfType<TaskCatalogPageDto>(page.Value).Items;
        Assert.AreEqual(3, items.Count);
        Assert.AreEqual(0, items.Single(t => t.TaskId == parent.TaskId).ChildCount);
        Assert.AreEqual(1, items.Single(t => t.TaskId == other.TaskId).ChildCount);
    }

    [TestMethod]
    public async Task Catalog_CountsOffPageCompletedChildrenButNotCancellations()
    {
        await using var db = await InboxDatabase();
        var parent = Card("parent");
        var passed = Card("passed", WorkspaceTaskStatus.Archived);
        var archived = Card("archived", WorkspaceTaskStatus.Archived);
        var cancelled = Card("cancelled", WorkspaceTaskStatus.Cancelled);
        passed.ParentTaskId = archived.ParentTaskId = cancelled.ParentTaskId = parent.TaskId;
        db.WorkspaceTasks.AddRange(parent, passed, archived, cancelled);
        db.TaskEvents.Add(CatalogEvent(passed.TaskId, 1, TaskEventType.TaskCompleted, "stage_archive_passed"));
        await db.SaveChangesAsync();

        var row = (await CatalogAsync(scope: "active")).Items.Single();
        Assert.AreEqual(3, row.ChildCount);
        Assert.AreEqual(1, row.CompletedChildCount);
    }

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
