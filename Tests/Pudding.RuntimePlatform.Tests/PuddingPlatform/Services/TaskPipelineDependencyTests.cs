using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskPipelineServiceTests
{
    [TestMethod]
    [DataRow(WorkspaceTaskStatus.InProgress, "等待")]
    [DataRow(WorkspaceTaskStatus.Cancelled, "取消")]
    [DataRow(WorkspaceTaskStatus.Failed, "失败")]
    [DataRow(WorkspaceTaskStatus.Archived, "归档")]
    public async Task LinkedRun_ChecksBoardDependenciesBeforeCreatingAnything(WorkspaceTaskStatus status, string reason)
    {
        var service = Service();
        var graph = await service.SeedIssueToCommitTemplateAsync("studio");
        await new TaskDependencyStore(_dbFactory!, TimeProvider.System).AddAsync("studio", "task-a", "task-b");
        await using var db = _dbFactory!.CreateDbContext();
        await db.WorkspaceTasks.Where(t => t.TaskId == "task-a").ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, status));

        var controller = new TaskPipelineApiController(service);
        var response = await controller.StartRun("studio", new(graph.GraphId, "task-b", null, null, null, null), default);
        Assert.IsInstanceOfType<ConflictObjectResult>(response.Result);
        StringAssert.Contains(((ConflictObjectResult)response.Result).Value!.ToString(), reason);
        Assert.IsEmpty(await service.ListRunsAsync("studio"));

        await db.WorkspaceTasks.Where(t => t.TaskId == "task-a")
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkspaceTaskStatus.Completed));
        var run = await service.StartRunAsync(new() { WorkspaceId = "studio", GraphId = graph.GraphId, TaskId = "task-b" });
        Assert.AreEqual("task-b", run.TaskId);
    }

    [TestMethod]
    public async Task LinkedRun_RejectsUnknownAndOtherWorkspaceTasks_StandaloneRunStillWorks()
    {
        var service = Service();
        var graph = await service.SeedIssueToCommitTemplateAsync("studio");
        var controller = new TaskPipelineApiController(service);
        foreach (var id in new[] { "unknown", "task-1001" })
        {
            var response = await controller.StartRun("studio", new(graph.GraphId, id, null, null, null, null), default);
            Assert.IsInstanceOfType<NotFoundObjectResult>(response.Result);
        }
        var run = await service.StartRunAsync(new() { WorkspaceId = "studio", GraphId = graph.GraphId });
        Assert.IsNull(run.TaskId);
        Assert.HasCount(1, await service.ListRunsAsync("studio"));
    }

    [TestMethod]
    public async Task BlockedTrigger_RetrySameEventStartsEachGraphOnce_ThenReplaysEvenAfterDependenciesChange()
    {
        var service = Service();
        var first = await service.SeedIssueToCommitTemplateAsync("studio");
        var second = await service.SeedMainAgentDirectTemplateAsync("studio");
        foreach (var graph in new[] { first, second })
            await service.UpsertTriggerAsync(new()
            {
                WorkspaceId = "studio", TriggerId = "on-" + graph.GraphId, GraphId = graph.GraphId,
                EventType = "board.ready"
            });
        var store = new TaskDependencyStore(_dbFactory!, TimeProvider.System);
        var dependency = await store.AddAsync("studio", "task-a", "task-b");
        var controller = new TaskPipelineApiController(service);
        var response = await controller.DispatchEvent("studio", new(null, null, "board.ready", "retry", "task-b", null, null), default);
        Assert.IsInstanceOfType<ConflictObjectResult>(response.Result);
        Assert.IsEmpty(await service.ListRunsAsync("studio"));
        Assert.IsEmpty(await service.ListTriggerDeliveriesAsync("studio"));

        await store.RemoveAsync("studio", dependency.DependencyId);
        var evt = new PipelineTriggerEventEnvelope
        {
            WorkspaceId = "studio", TaskId = "task-b", EventType = "board.ready", IdempotencyKey = "retry"
        };
        var deliveries = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => service.DispatchTriggerEventAsync(evt))));
        var started = deliveries.Single(d => !d.Deduplicated);
        Assert.HasCount(2, started.TriggeredRunIds);
        Assert.HasCount(2, await service.ListRunsAsync("studio"));
        await store.AddAsync("studio", "task-a", "task-b");
        var replay = await service.DispatchTriggerEventAsync(evt);
        Assert.IsTrue(replay.Deduplicated);
        CollectionAssert.AreEquivalent(started.TriggeredRunIds.ToArray(), replay.TriggeredRunIds.ToArray());
    }
}
