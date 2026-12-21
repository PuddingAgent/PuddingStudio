using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelineDsl;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskPipelineServiceTests
{
    [TestMethod]
    public async Task WorkflowStart_ReplayAndConflictingPayloadAndConcurrentOwner()
    {
        var service = Service();
        var graph = await service.SeedIssueToCommitTemplateAsync("studio");
        var request = new StartPipelineRunRequest
        {
            WorkspaceId = "studio", TaskId = "task-b", GraphId = graph.GraphId, RequestId = "click"
        };
        var runs = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => service.StartRunAsync(request))));
        Assert.HasCount(1, runs.Select(r => r.RunId).Distinct().ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartRunAsync(request with { Title = "changed" }));
        var conflict = await Assert.ThrowsAsync<PuddingPlatform.Services.Pipelines.TaskStartConflict>(
            () => service.StartRunAsync(request with { Actor = "agent:other" }));
        Assert.AreEqual(runs[0].RunId, conflict.Id);
        Assert.HasCount(1, await service.ListRunsAsync("studio"));
    }

    [TestMethod]
    public async Task WorkflowShadow_EmptyChecklistHasNoEvidenceOrDispatch()
    {
        await using var db = _dbFactory!.CreateDbContext();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var task = await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == "task-b");
        var facts = await TaskConclusionGate.ReadAsync(db, task, default);
        Assert.IsNull(facts.WorkflowReady);
        Assert.IsEmpty(facts.Runs);
        Assert.Contains("请补充至少一项必验标准", Assert.Throws<TaskStoreException>(() => TaskGateStore.Requirements(task)).Message);
        Assert.IsFalse(await db.TaskEvents.AnyAsync());
        Assert.IsFalse(await db.TaskDispatchOutbox.AnyAsync());
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("stale")]
    [DataRow("handled")]
    [DataRow("optional")]
    public async Task WorkflowShadow_ReceiptCannotReplaceCurrentRequiredRuns(string scenario)
    {
        await using var db = _dbFactory!.CreateDbContext();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var service = Service();
        var simple = Graph([Node("test", "transform", ("template", "ok"))], []);
        var handled = Graph([Node("source", "transform", ("template", "17"), ("enableErrorPort", "true"))
            with { OutputSchemaJson = """{"type":"string"}""" }, Node("handler", "transform")],
            [Edge("source", "failed", "handler")]) with { GraphId = "handled" };
        foreach (var graph in new[] { simple, handled })
            await service.SaveDefinitionFromDslAsync(new()
            {
                WorkspaceId = "studio", Language = "json", Source = PipelineDslJson.Serialize(graph)
            });
        await service.StartRunAsync(new()
        {
            WorkspaceId = "studio", TaskId = "task-b", GraphId = simple.GraphId,
            AdditionalSlots = [new("compat", scenario == "handled" ? handled.GraphId : simple.GraphId),
                new("research", handled.GraphId, false)]
        });
        foreach (var run in await service.ListRunsAsync("studio"))
            Assert.AreEqual(TaskPipelineRunStatus.Completed, (await Drain(service, run.RunId)).Status);
        Assert.HasCount(3, await db.Database.SqlQueryRaw<string>(
            "SELECT run_id AS Value FROM task_workflow_links").ToListAsync());
        if (scenario == "missing")
            await db.Database.ExecuteSqlRawAsync("DELETE FROM task_workflow_links WHERE slot_id='compat'");
        if (scenario == "stale")
            await db.Database.ExecuteSqlRawAsync("UPDATE workspace_tasks SET description='new patch' WHERE task_id='task-b'");
        var task = await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == "task-b");
        var facts = await TaskConclusionGate.ReadAsync(db, task, default);
        // Shadow comparison is read-only. Old routing sees only Completed, even for the handled failure.
        Assert.IsTrue(facts.Runs.All(r => r.Phase == TaskPipelineRunStatus.Completed));
        Assert.AreEqual(scenario == "optional", facts.WorkflowReady);
        Assert.IsFalse(await db.TaskEvents.AnyAsync());
        Assert.IsFalse(await db.TaskDispatchOutbox.AnyAsync());
        if (scenario == "optional")
        {
            var result = await Tasks.VerifiedTaskFixture.CompleteAsync(_dbFactory, task.TaskId);
            Assert.AreEqual(WorkspaceTaskStatus.Completed, result.Status);
        }
        else
        {
            var error = await Assert.ThrowsAsync<TaskStoreException>(() => Tasks.VerifiedTaskFixture.CompleteAsync(_dbFactory, task.TaskId));
            Assert.AreEqual(TaskErrorCode.CompletionRequiresGate, error.ErrorCode);
            Assert.IsFalse(await db.WorkspaceTasks.AnyAsync(t => t.CompletionReceiptId != null));
        }
    }
}
