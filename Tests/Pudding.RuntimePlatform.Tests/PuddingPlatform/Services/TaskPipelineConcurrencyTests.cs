using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Services.Pipelines;
using PuddingWorkspaceIsolation;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskPipelineServiceTests
{
    private sealed class PendingTurns
    {
        private readonly Channel<(PipelineNodeAgentTurnRequest Request, TaskCompletionSource Release)> _started =
            Channel.CreateUnbounded<(PipelineNodeAgentTurnRequest, TaskCompletionSource)>();

        public ITaskPipelineNodeAgentRunner CreateRunner()
        {
            var runner = new Mock<ITaskPipelineNodeAgentRunner>(MockBehavior.Strict);
            runner.Setup(r => r.RunNodeTurnAsync(It.IsAny<PipelineNodeAgentTurnRequest>(), It.IsAny<CancellationToken>()))
                .Returns(async (PipelineNodeAgentTurnRequest request, CancellationToken ct) =>
                {
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    await _started.Writer.WriteAsync((request, release), ct);
                    await release.Task.WaitAsync(ct);
                    return new PipelineNodeAgentTurnResult { Succeeded = true, Reply = request.Node.NodeId };
                });
            runner.Setup(r => r.EvaluateNodeTurnAsync(It.IsAny<PipelineCheckerRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PipelineL2CheckerVerdict { Decision = PipelineVerificationDecision.Handoff, ParseSucceeded = true });
            return runner.Object;
        }

        public async Task<(PipelineNodeAgentTurnRequest Request, TaskCompletionSource Release)> NextAsync() =>
            await _started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(12));
    }

    private SqliteTaskPipelineService BlockingService(PendingTurns turns) =>
        new(_dbFactory!, new WorkspaceIsolationManager(), turns.CreateRunner(),
            NullLogger<SqliteTaskPipelineService>.Instance, workspaceRootResolver: _ => _tempDir);

    [TestMethod]
    public async Task Scenario4_StopDrainsNodeReleasesWorktreeAndLeavesTaskOpen()
    {
        var turns = new PendingTurns();
        var service = BlockingService(turns);
        var graph = Graph([Node("a", "subAgent")], []);
        await service.SaveDefinitionFromDslAsync(new() { WorkspaceId = "default", Language = "json", Source = PipelineDslJson.Serialize(graph) });
        var store = new PuddingPlatform.Services.Tasks.SqliteWorkspaceTaskStore(_dbFactory!);
        var commands = new PuddingPlatform.Services.Tasks.TaskCommandService(store, _dbFactory!, service);
        var task = await store.CreateTaskAsync(new() { WorkspaceId = "default", Title = "场景4" });
        var request = new StartPipelineRunRequest { WorkspaceId = "default", GraphId = graph.GraphId, TaskId = task.TaskId };
        var run = await service.StartRunAsync(request);
        var execution = service.ExecuteNextReadyNodeAsync(run.RunId);
        var flight = await turns.NextAsync();
        try
        {
            var path = flight.Request.WorkingDirectoryPath;
            Assert.IsTrue(Directory.Exists(path));
            var ex = await Assert.ThrowsAsync<PuddingCode.Tasks.TaskStoreException>(() =>
                commands.ApplyCommandAsync("default", task.TaskId, PuddingCode.Tasks.TaskCommand.Close, 1, reason: "放弃", updatedBy: "admin"));
            StringAssert.Contains(ex.Message, "请先停止执行");
            var stopped = await commands.StopAsync("default", task.TaskId, 1, "admin", default);
            Assert.IsFalse(await execution);
            Assert.AreEqual(PuddingCode.Tasks.WorkspaceTaskStatus.Blocked, stopped.Status);
            Assert.IsFalse(Directory.Exists(path));
            var ended = (await service.GetRunAsync(run.RunId))!;
            Assert.AreEqual(TaskPipelineRunStatus.Cancelled, ended.Status);
            Assert.IsNull(ended.Nodes.Single().LeaseId);
            var closed = await commands.ApplyCommandAsync("default", task.TaskId, PuddingCode.Tasks.TaskCommand.Close,
                stopped.Version, reason: "放弃", updatedBy: "admin");
            Assert.AreEqual(PuddingCode.Tasks.WorkspaceTaskStatus.Closed, closed.Status);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartRunAsync(request));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RollbackRunToNodeAsync(run.RunId, "a"));
            Console.WriteLine("关闭被拒 → 节点退出，目录已释放，任务 Blocked → 填原因关闭 Closed，禁止重启");
        }
        finally { flight.Release.TrySetResult(); }
    }

    [TestMethod]
    public async Task Worker_IndependentBranchesOverlap_RefillsSlotBeforeSlowSiblingAndJoinsOnce()
    {
        var turns = new PendingTurns();
        var service = BlockingService(turns);
        var runId = await Start(service, Graph(
            [Node("a", "subAgent"), Node("b", "subAgent"), Node("c", "subAgent"), Node("join", "transform")],
            [Edge("a", "completed", "join"), Edge("b", "completed", "join"), Edge("c", "completed", "join")])
            with { MaxConcurrency = 2 });
        using var worker = new TaskPipelineWorkerService(_dbFactory!, service, NullLogger<TaskPipelineWorkerService>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await worker.StartAsync(timeout.Token);
        try
        {
            var first = await turns.NextAsync();
            var second = await turns.NextAsync();
            Assert.AreNotEqual(first.Request.WorkingDirectoryPath, second.Request.WorkingDirectoryPath);
            Assert.AreNotEqual(first.Request.SubSessionId, second.Request.SubSessionId);
            Assert.IsFalse(await Service().ExecuteNextReadyNodeAsync(runId), "手动推进也须遵守运行并发上限");
            first.Release.SetResult();
            var third = await turns.NextAsync();
            CollectionAssert.AreEquivalent(new[] { "a", "b", "c" },
                new[] { first.Request.Node.NodeId, second.Request.Node.NodeId, third.Request.Node.NodeId });
            var mid = (await service.GetRunAsync(runId))!;
            Assert.AreEqual(PipelineNodeLifecycleStatus.Pending, mid.Nodes.Single(n => n.NodeId == "join").Status);
            second.Release.SetResult();
            third.Release.SetResult();
            while ((await service.GetRunAsync(runId, timeout.Token))!.Status == TaskPipelineRunStatus.Active)
                await Task.Delay(50, timeout.Token);
            var done = (await service.GetRunAsync(runId))!;
            Assert.AreEqual(TaskPipelineRunStatus.Completed, done.Status);
            Assert.HasCount(3, done.EdgeDecisions);
            Assert.HasCount(1, done.Handoffs.Where(h => h.FromNodeId == "join").ToList());
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [TestMethod]
    public async Task ConcurrentClaims_SerialGraphAndPauseResumeDoNotDuplicateInFlightWork()
    {
        var turns = new PendingTurns();
        var service = BlockingService(turns);
        var runId = await Start(service, Graph([Node("a", "subAgent"), Node("b", "transform")], [])
            with { MaxConcurrency = 1 });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var active = service.ExecuteNextReadyNodeAsync(runId, timeout.Token);
        var first = await turns.NextAsync();
        try
        {
            var competing = await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(_ => Task.Run(() => Service().ExecuteNextReadyNodeAsync(runId))));
            Assert.IsFalse(competing.Any(x => x));
            await service.PauseRunAsync(runId);
            Assert.IsFalse(await Service().ExecuteNextReadyNodeAsync(runId));
            await service.ResumeRunAsync(runId);
            Assert.IsFalse(await Service().ExecuteNextReadyNodeAsync(runId));
            await service.PauseRunAsync(runId);
        }
        finally { first.Release.TrySetResult(); }
        Assert.IsTrue(await active);
        var paused = (await service.GetRunAsync(runId))!;
        Assert.AreEqual(TaskPipelineRunStatus.Paused, paused.Status);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, paused.Nodes.Single(n => n.NodeId == "a").Status);
        await service.ResumeRunAsync(runId);
        Assert.AreEqual(TaskPipelineRunStatus.Completed, (await Drain(Service(), runId)).Status);
    }

    [TestMethod]
    public async Task DeferredBranch_WakesWhileIndependentBranchAwaitsApproval()
    {
        var service = Service();
        var runId = await Start(service, Graph([Node("gate", "humanGate"), Node("timer", "delay", ("delaySeconds", "3600"))], []));
        var waiting = await Drain(service, runId);
        Assert.AreEqual(TaskPipelineRunStatus.Active, waiting.Status);
        Assert.AreEqual(PipelineNodeLifecycleStatus.AwaitingHandoffApproval, waiting.Nodes.Single(n => n.NodeId == "gate").Status);
        await using var db = _dbFactory!.CreateDbContext();
        Assert.IsEmpty(await SqliteTaskPipelineService.ListDispatchSlotsAsync(db, 1, default));
        await using var cmd = _keepAlive!.CreateCommand();
        cmd.CommandText = "UPDATE pipeline_node_runs SET next_eligible_at=0 WHERE run_id=$id AND node_id='timer'";
        cmd.Parameters.AddWithValue("$id", runId);
        await cmd.ExecuteNonQueryAsync();
        Assert.AreEqual(runId, (await SqliteTaskPipelineService.ListDispatchSlotsAsync(db, 1, default)).Single());
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(runId));
        var after = (await service.GetRunAsync(runId))!;
        Assert.AreEqual(TaskPipelineRunStatus.AwaitingApproval, after.Status);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, after.Nodes.Single(n => n.NodeId == "timer").Status);
    }

    [TestMethod]
    public async Task DispatchSlots_RespectWorkspaceAndGlobalLimits_AndSkipNotDueNodes()
    {
        var service = Service();
        var graph = Graph(Enumerable.Range(0, 6).Select(i => Node($"n{i}", "transform")).ToArray(), [])
            with { MaxConcurrency = 12 };
        var runs = new List<string>();
        foreach (var workspace in new[] { "first", "second", "third" })
        {
            await service.SaveDefinitionFromDslAsync(new() { WorkspaceId = workspace, Source = PipelineDslJson.Serialize(graph), Language = "json" });
            runs.Add((await service.StartRunAsync(new() { WorkspaceId = workspace, GraphId = graph.GraphId })).RunId);
        }
        await using var db = _dbFactory!.CreateDbContext();
        var slots = await SqliteTaskPipelineService.ListDispatchSlotsAsync(db, 100, default);
        Assert.HasCount(SqliteTaskPipelineService.WorkerLimit, slots);
        Assert.HasCount(3, slots.Distinct().ToArray());
        Assert.IsTrue(slots.GroupBy(id => id).All(g => g.Count() <= SqliteTaskPipelineService.WorkspaceLimit));
        await using var cmd = _keepAlive!.CreateCommand();
        cmd.CommandText = """
            UPDATE pipeline_node_runs SET status=$busy WHERE run_id=$first AND node_id IN ('n0','n1','n2','n3');
            UPDATE pipeline_node_runs SET status=$deferred, next_eligible_at=$later WHERE run_id=$second;
            """;
        cmd.Parameters.AddWithValue("$first", runs[0]);
        cmd.Parameters.AddWithValue("$second", runs[1]);
        cmd.Parameters.AddWithValue("$busy", (int)PipelineNodeLifecycleStatus.Claimed);
        cmd.Parameters.AddWithValue("$deferred", (int)PipelineNodeLifecycleStatus.Deferred);
        cmd.Parameters.AddWithValue("$later", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds());
        await cmd.ExecuteNonQueryAsync();
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(runs[0]));
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(runs[1]));
        slots = await SqliteTaskPipelineService.ListDispatchSlotsAsync(db, 100, default);
        Assert.HasCount(SqliteTaskPipelineService.WorkspaceLimit, slots);
        Assert.IsTrue(slots.All(id => id == runs[2]));

        var another = await service.StartRunAsync(new() { WorkspaceId = "first", GraphId = graph.GraphId });
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(another.RunId), "工作区名额应跨运行共享");
        cmd.CommandText = """
            UPDATE pipeline_node_runs SET status=$busy WHERE run_id=$second AND node_id IN ('n0','n1','n2','n3');
            """;
        await cmd.ExecuteNonQueryAsync();
        Assert.IsEmpty(await SqliteTaskPipelineService.ListDispatchSlotsAsync(db, 100, default));
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(runs[2]), "全局名额已用完");
    }
}
