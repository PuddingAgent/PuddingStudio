using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Services.Pipelines;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskPipelineServiceTests
{
    [TestMethod]
    public async Task ChildWorkflow_RunbookExamples_KeepOriginalRequirementsAtFinalApproval()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PuddingAgentNetwork.slnx")))
            root = root.Parent;
        Assert.IsNotNull(root);
        var guide = await File.ReadAllTextAsync(Path.Combine(root.FullName, "Docs", "13_runbooks", "工作流拆分并行执行与审计.md"));
        var runner = new ScriptedPipelineNodeRunner();
        runner.EnqueueTurn("split", request => new()
        {
            Succeeded = request.Prompt.Contains("邮件通知"),
            Reply = """{"items":[{"title":"发送","acceptance":"送达"},{"title":"记录","acceptance":"可查"}]}"""
        });
        runner.EnqueueTurn("design", _ => new() { Succeeded = true, Reply = """{"design":"design-one"}""" });
        runner.EnqueueTurn("design", _ => new() { Succeeded = true, Reply = """{"design":"design-two"}""" });
        string? reviewPrompt = null;
        runner.EnqueueTurn("review", request =>
        {
            reviewPrompt = request.Prompt;
            return new() { Succeeded = true, Reply = """{"review":"已核对"}""" };
        });
        var service = Service(runner);
        foreach (var section in guide.Split("```json").Skip(1))
            await service.SaveDefinitionFromDslAsync(new() { WorkspaceId = "default", Language = "json",
                Source = section.Split("```")[0].Trim() });
        var run = await service.StartRunAsync(new() { WorkspaceId = "default", GraphId = "demo-delivery", InitialPrompt = "邮件通知" });
        var plan = ChildIds(await Drain(service, run.RunId), "plan").Single();
        await Drain(service, plan);
        var work = ChildIds(await Drain(service, run.RunId), "work");
        Assert.HasCount(2, work);
        foreach (var id in work) await Drain(service, id);
        var audit = ChildIds(await Drain(service, run.RunId), "audit").Single();
        Assert.AreEqual(TaskPipelineRunStatus.AwaitingApproval, (await Drain(service, audit)).Status);
        StringAssert.Contains(reviewPrompt, "邮件通知");
        StringAssert.Contains(reviewPrompt, "acceptance");
        StringAssert.Contains(reviewPrompt, "design-one");
        StringAssert.Contains(reviewPrompt, "design-two");
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(run.RunId));
        await service.ApproveNodeAsync(audit, "review");
        Assert.AreEqual(TaskPipelineRunStatus.Completed, (await Drain(service, run.RunId)).Status);
    }

    private static Task<TaskPipelineDefinitionRecord> SaveChildAsync(SqliteTaskPipelineService service, string graphId, PipelineNodeSpec node) =>
        service.SaveDefinitionFromDslAsync(new()
        {
            WorkspaceId = "default", Language = "json",
            Source = PipelineDslJson.Serialize(Graph([node], []) with { GraphId = graphId, Title = graphId })
        });

    private static string[] ChildIds(TaskPipelineRunRecord run, string nodeId) =>
        JsonSerializer.Deserialize<JsonElement>(run.Nodes.Single(n => n.NodeId == nodeId).OutputJson!)
            .GetProperty("results").EnumerateArray().Select(c => c.GetProperty("runId").GetString()!).ToArray();

    [TestMethod]
    public async Task ChildWorkflow_AgentSplit_ReverseCompletion_ReopenAndAuditExactlyOnce()
    {
        var runner = new ScriptedPipelineNodeRunner();
        runner.EnqueueTurn("split", _ => new() { Succeeded = true, Reply = """{"items":[{"name":"backend"},{"name":"frontend"}]}""" });
        var service = Service(runner);
        var revision = await SaveChildAsync(service, "implement", Node("work", "transform", ("template","{{input.item.name}}")));
        await SaveChildAsync(service, "audit", Node("review", "transform",
            ("template", "{{input.outputs.build.results[0].outputs.work.value}}+{{input.outputs.build.results[1].outputs.work.value}}")));
        var id = await Start(service, Graph([
            Node("split","subAgent"), Node("build","workflow",("graphId","implement"),("itemsFrom","outputs.split.structuredOutput.items")),
            Node("audit","workflow",("graphId","audit"))
        ], [Edge("split","completed","build"),Edge("build","completed","audit")]));
        var waiting = await Drain(service, id);
        var children = ChildIds(waiting, "build");
        Assert.HasCount(2, children);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Deferred, waiting.Nodes.Single(n => n.NodeId == "build").Status);
        await SaveChildAsync(service, "implement", Node("work", "transform", ("template", "edited")));
        Assert.AreEqual(revision.RevisionId, (await Service().GetRunAsync(children[0]))!.RevisionId);
        Assert.AreEqual(TaskPipelineRunStatus.Completed, (await Drain(Service(), children[1])).Status);
        Assert.IsFalse(await Service().ExecuteNextReadyNodeAsync(id));
        Assert.HasCount(3, await service.ListRunsAsync("default"));
        await Drain(Service(), children[0]);

        // 模拟所有分支已完成、父节点刚领取汇合工作时进程退出。
        await using var cmd = _keepAlive!.CreateCommand();
        cmd.CommandText = "UPDATE pipeline_node_runs SET status=$running,updated_at=0 WHERE run_id=$run AND node_id='build'";
        cmd.Parameters.AddWithValue("$running", (int)PipelineNodeLifecycleStatus.Running);
        cmd.Parameters.AddWithValue("$run", id);
        await cmd.ExecuteNonQueryAsync();
        await using var db = _dbFactory!.CreateDbContext();
        await SqliteTaskPipelineService.RecoverInterruptedNodesAsync(db, 1, default);
        var auditWaiting = await Drain(Service(), id);
        CollectionAssert.AreEqual(children, ChildIds(auditWaiting, "build"));
        var audit = await Drain(Service(), ChildIds(auditWaiting, "audit").Single());
        Assert.AreEqual("backend+frontend", JsonSerializer.Deserialize<JsonElement>(audit.Nodes.Single().OutputJson!)
            .GetProperty("value").GetString());
        var done = await Drain(Service(), id);
        Assert.AreEqual(TaskPipelineRunStatus.Completed, done.Status);
        Assert.HasCount(4, await service.ListRunsAsync("default"));
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(id));
    }

    [TestMethod]
    public async Task ChildWorkflow_WorkerRunsPlanThenParallelWorkflowsThenOneAudit()
    {
        var turns = new PendingTurns();
        var service = BlockingService(turns);
        await SaveChildAsync(service, "plan", Node("split", "transform", ("template", """["first","second"]""")));
        await SaveChildAsync(service, "implement", Node("work", "subAgent") with { Objective = "处理 {{input.item}}" });
        await SaveChildAsync(service, "audit", Node("check", "transform", ("template", "{{input.outputs.build.count}}")));
        var id = await Start(service, Graph([
            Node("plan", "workflow", ("graphId","plan")),
            Node("build", "workflow", ("graphId","implement"), ("itemsFrom","outputs.plan.results[0].outputs.split.value")),
            Node("review", "workflow", ("graphId","audit"))
        ], [Edge("plan","completed","build"), Edge("build","completed","review")]));
        using var worker = new TaskPipelineWorkerService(_dbFactory!, service, NullLogger<TaskPipelineWorkerService>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await worker.StartAsync(timeout.Token);
        try
        {
            var a = await turns.NextAsync();
            var b = await turns.NextAsync();
            Assert.AreNotEqual(a.Request.RunId, b.Request.RunId);
            Assert.IsTrue(new[] { a, b }.Any(t => t.Request.Prompt.Contains("处理 first")));
            Assert.IsTrue(new[] { a, b }.Any(t => t.Request.Prompt.Contains("处理 second")));
            a.Release.SetResult();
            while ((await service.GetRunAsync(a.Request.RunId, timeout.Token))!.Status == TaskPipelineRunStatus.Active)
                await Task.Delay(25, timeout.Token);
            Assert.IsFalse((await service.ListRunsAsync("default")).Any(r => r.GraphId == "audit"));
            b.Release.SetResult();
            while ((await service.GetRunAsync(id, timeout.Token))!.Status == TaskPipelineRunStatus.Active)
                await Task.Delay(25, timeout.Token);
            var all = await service.ListRunsAsync("default");
            Assert.HasCount(5, all);
            Assert.IsTrue(all.All(r => r.Status == TaskPipelineRunStatus.Completed));
            var output = all.Single(r => r.GraphId == "audit").Nodes.Single().OutputJson!;
            Assert.AreEqual(2, JsonSerializer.Deserialize<JsonElement>(output).GetProperty("value").GetInt32());
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [TestMethod]
    public async Task ChildWorkflow_StaticFanout_FailedChildBlocksAudit_ParentPauseAndRollbackFenceDescendants()
    {
        var service = Service();
        await SaveChildAsync(service, "web", Node("web", "transform"));
        await SaveChildAsync(service, "server", Node("server", "transform"));
        await SaveChildAsync(service, "audit", Node("audit", "transform"));
        var id = await Start(service, Graph([
            Node("fanout","workflow",("graphIds","""["server","web"]""")), Node("audit","workflow",("graphId","audit"))
        ], [Edge("fanout","completed","audit")]));
        var children = ChildIds(await Drain(service, id), "fanout");
        Assert.AreEqual("server", (await service.GetRunAsync(children[0]))!.GraphId);
        await service.PauseRunAsync(id);
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(children[0]));
        await service.ResumeRunAsync(id);
        await service.RollbackRunToNodeAsync(id, "fanout");
        foreach (var child in children)
            Assert.AreEqual(TaskPipelineRunStatus.Cancelled, (await service.GetRunAsync(child))!.Status);
        var retry = ChildIds(await Drain(Service(), id), "fanout");
        Assert.IsFalse(children.Intersect(retry).Any());
        await service.CancelRunAsync(retry[0]);
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(id));
        await Drain(service, retry[1]);
        var failed = await Drain(service, id);
        Assert.AreEqual(TaskPipelineRunStatus.Failed, failed.Status);
        Assert.IsFalse((await service.ListRunsAsync("default")).Any(r => r.GraphId == "audit"));
    }

    [TestMethod]
    public async Task ChildWorkflow_SeparatePredecessorsCannotStartAuditAfterOneFails()
    {
        var service = Service();
        await SaveChildAsync(service, "valid", Node("work","transform"));
        await SaveChildAsync(service, "audit", Node("review","transform"));
        var id = await Start(service, Graph([
            Node("a","workflow",("graphId","valid")), Node("b","workflow",("graphId","missing")),
            Node("audit","workflow",("graphId","audit"))
        ], [Edge("a","completed","audit"), Edge("b","completed","audit")]));
        var parent = await Drain(service, id);
        await Drain(service, ChildIds(parent, "a").Single());
        var done = await Drain(service, id);
        Assert.AreEqual(TaskPipelineRunStatus.Failed, done.Status);
        Assert.IsFalse((await service.ListRunsAsync("default")).Any(r => r.GraphId == "audit"));
    }

    [TestMethod]
    [DataRow("graphIds", "[\"first\",\"missing\"]")]
    [DataRow("itemsFrom", "input.noItems")]
    public async Task ChildWorkflow_IncompletePlanCreatesNoPartialChildren(string key, string value)
    {
        var service = Service();
        await SaveChildAsync(service, "first", Node("work","transform"));
        var node = key == "graphIds" ? Node("fanout","workflow",(key,value))
            : Node("fanout","workflow",("graphId","first"),(key,value));
        var run = await Drain(service, await Start(service, Graph([node], [])));
        Assert.AreEqual(TaskPipelineRunStatus.Failed, run.Status);
        Assert.HasCount(1, await service.ListRunsAsync("default"));
    }

    [TestMethod]
    public async Task ChildWorkflow_IndirectCycleStopsAndCancellationReachesGrandchildren()
    {
        var service = Service();
        await SaveChildAsync(service, "branch", Node("call","workflow",("graphId","leaf")));
        await SaveChildAsync(service, "leaf", Node("back","workflow",("graphId","integration")));
        var plan = Graph([Node("root","workflow",("graphId","branch"))], []);
        foreach (var cancel in new[] { true, false })
        {
            var id = await Start(service, plan);
            var child = ChildIds(await Drain(service, id), "root").Single();
            var grandchild = ChildIds(await Drain(service, child), "call").Single();
            if (cancel)
            {
                await service.CancelRunAsync(id);
                Assert.AreEqual(TaskPipelineRunStatus.Cancelled, (await service.GetRunAsync(grandchild))!.Status);
                Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(grandchild));
                continue;
            }
            Assert.AreEqual(TaskPipelineRunStatus.Failed, (await Drain(service, grandchild)).Status);
            Assert.AreEqual(TaskPipelineRunStatus.Failed, (await Drain(service, child)).Status);
            Assert.AreEqual(TaskPipelineRunStatus.Failed, (await Drain(service, id)).Status);
        }
        Assert.HasCount(6, await service.ListRunsAsync("default"));
    }
}
