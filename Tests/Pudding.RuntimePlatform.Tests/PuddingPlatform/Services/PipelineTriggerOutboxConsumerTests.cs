using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingWorkspaceIsolation;

namespace PuddingPlatformTests.Services;

// Use the real run, task ownership, plugin synchronization and trigger delivery stores.
public sealed partial class TaskPipelineServiceTests
{
    private async Task<SqliteTaskPipelineService> OutboxGraphAsync(string graphId = "on-create",
        string kind = "task.created", string adapter = "event_hub", ScriptedPipelineNodeRunner? runner = null)
    {
        await using var db = _dbFactory!.CreateDbContext();
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        var service = Service(runner);
        var graph = Graph([runner == null ? Node("n", "transform", ("template", "ok")) : Node("n", "subAgent")], []) with
        {
            GraphId = graphId,
            Triggers = [new() { TriggerId = "trigger-" + graphId, EventType = kind, SourceAdapter = adapter }]
        };
        await service.SaveDefinitionFromDslAsync(new()
        {
            WorkspaceId = "default", Language = "json", Source = PipelineDslJson.Serialize(graph)
        });
        return service;
    }

    private PipelineTriggerOutboxConsumer Consumer(bool replay = false) =>
        new(_dbFactory!, Service(), new() { StartFromBeginning = replay });

    private async Task AppendFactAsync(string id, string kind = "task.created", string? task = null)
    {
        await using var db = _dbFactory!.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        await DomainEventOutboxWriter.AppendAsync(db, new(id, "default", kind, "test/" + id, "agent", "writer",
            task, new() { ["taskType"] = "bugfix" }, DateTimeOffset.UtcNow), default);
        await tx.CommitAsync();
    }

    [TestMethod]
    public async Task Outbox_ColdStart_NewStreamAndRestartAfterDeliveryBeforeCheckpoint()
    {
        var service = await OutboxGraphAsync();
        await AppendFactAsync("historical");
        await Consumer().PollOnceAsync();
        Assert.IsEmpty(await service.ListRunsAsync("default"));
        await AppendFactAsync("first");
        await AppendFactAsync("first");
        await using var db = _dbFactory!.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER interrupt_checkpoint BEFORE UPDATE ON event_consumer_cursors
            BEGIN SELECT RAISE(ABORT,'lost power'); END;
            """);
        await Assert.ThrowsAsync<SqliteException>(() => Consumer().PollOnceAsync());
        Assert.HasCount(1, await service.ListRunsAsync("default"));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER interrupt_checkpoint");
        await AppendFactAsync("second");
        await Consumer().PollOnceAsync();
        await Consumer().PollOnceAsync();
        Assert.HasCount(2, await service.ListRunsAsync("default"));
        CollectionAssert.AreEqual(new[] { "outbox:first", "outbox:second" }, await db.Database.SqlQueryRaw<string>(
            "SELECT idempotency_key AS Value FROM pipeline_trigger_deliveries ORDER BY idempotency_key").ToArrayAsync());
        Assert.AreEqual(3L, await CursorAsync(db));
    }

    private static Task<long> CursorAsync(PlatformDbContext db) => db.Database.SqlQueryRaw<long>(
        "SELECT cursor_sequence AS Value FROM event_consumer_cursors WHERE workspace_id='default' AND consumer_id='pipeline_triggers'").SingleAsync();

    private async Task<TaskPipelineRunRecord> TriggerIssueAsync(SqliteTaskPipelineService service,
        string? description, bool existingDefinition = false)
    {
        await using var db = _dbFactory!.CreateDbContext();
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        if (existingDefinition)
        {
            // A workspace may already have the template saved without input mappings.
            var graph = PipelineBuiltinTemplates.CreateIssueToCommitTemplate();
            await service.SaveDefinitionFromDslAsync(new()
            {
                WorkspaceId = "default", Language = "json", Source = PipelineDslJson.Serialize(graph)
            });
        }
        else
        {
            var seeded = await service.SeedIssueToCommitTemplateAsync("default");
            var mappings = seeded.Document.Triggers.Single().InputMappings;
            Assert.AreEqual("$.task.description", mappings["description"]);
            Assert.AreEqual("$.task.acceptanceCriteria", mappings["acceptanceCriteria"]);
        }

        var card = await new SqliteWorkspaceTaskStore(_dbFactory).CreateTaskAsync(new()
        {
            WorkspaceId = "default", CreatedBy = "tester", TaskType = "bugfix",
            Title = "修复空列表导出", Description = description, AcceptanceCriteria = "空列表导出只含表头"
        });
        var created = await db.EventOutbox.SingleAsync(e => e.Kind == "task.created");
        using var original = JsonDocument.Parse(created.PayloadJson!);
        Assert.IsFalse(original.RootElement.TryGetProperty("description", out _));
        Assert.IsFalse(original.RootElement.TryGetProperty("acceptanceCriteria", out _));
        await Consumer(replay: true).PollOnceAsync();
        var run = (await service.ListRunsAsync("default", card.TaskId)).Single();
        Assert.AreEqual(created.EventId, run.TriggerEventId);
        return (await service.GetRunAsync(run.RunId))!;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IssueIntake_TaskCreated_FreezesCardThroughFixCode(bool existingDefinition)
    {
        var runner = new ScriptedPipelineNodeRunner();
        var service = Service(runner);
        const string description = "点击导出后返回 500。\n复现步骤：清空列表后导出。";
        var run = await TriggerIssueAsync(service, description, existingDefinition);
        void CheckSnapshot(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.AreEqual(run.TaskId, root.GetProperty("taskId").GetString());
            Assert.AreEqual("bugfix", root.GetProperty("attributes").GetProperty("taskType").GetString());
            Assert.AreEqual("修复空列表导出", root.GetProperty("title").GetString());
            Assert.AreEqual(description, root.GetProperty("description").GetString());
            Assert.AreEqual("空列表导出只含表头", root.GetProperty("acceptanceCriteria").GetString());
        }
        CheckSnapshot(run.InputPayloadJson!);
        var trigger = run.Definition!.Triggers.Single();
        Assert.IsTrue(trigger.Enabled);
        Assert.AreEqual("bugfix", trigger.Filter["taskType"]);
        Assert.AreEqual("$.task.description", trigger.InputMappings["description"]);
        Assert.AreEqual("$.task.acceptanceCriteria", trigger.InputMappings["acceptanceCriteria"]);
        await using var db = _dbFactory!.CreateDbContext();
        await db.WorkspaceTasks.Where(t => t.TaskId == run.TaskId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Description, "编辑后的内容"));
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
        var collected = (await service.GetRunAsync(run.RunId))!;
        var node = collected.Nodes.Single(n => n.NodeId == "collect-issue");
        Assert.AreEqual(PipelineNodeLifecycleStatus.Completed, node.Status);
        CheckSnapshot(await File.ReadAllTextAsync(Path.Combine(node.WorkingDirectoryPath!, "intake.json")));
        var summary = collected.Handoffs.Single().SummaryMarkdown;
        StringAssert.Contains(summary, description);
        StringAssert.Contains(summary, "空列表导出只含表头");
        string? prompt = null;
        runner.EnqueueTurn("fix-code", request =>
        {
            prompt = request.Prompt;
            return new() { Succeeded = false, Error = "测试到此为止" };
        });
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
        StringAssert.Contains(prompt, "点击导出后返回 500");
        StringAssert.Contains(prompt, "空列表导出只含表头");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(" \r\n\t")]
    public async Task IssueIntake_TaskCreated_NoDescriptionStopsBeforeFixCode(string? description)
    {
        var service = Service();
        var run = await TriggerIssueAsync(service, description);
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
        var stopped = (await service.GetRunAsync(run.RunId))!;
        Assert.AreEqual(TaskPipelineRunStatus.Failed, stopped.Status);
        var node = stopped.Nodes.Single(n => n.NodeId == "collect-issue");
        Assert.AreEqual(PipelineNodeLifecycleStatus.Failed, node.Status);
        StringAssert.Contains(node.LastVerificationSummary, "任务正文");
        Assert.IsFalse(File.Exists(Path.Combine(node.WorkingDirectoryPath!, "intake.json")));
        Assert.IsEmpty(stopped.Handoffs);
        Assert.IsNull(stopped.Nodes.Single(n => n.NodeId == "fix-code").WorkingDirectoryPath);
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(run.RunId));
    }

    [TestMethod]
    public async Task IssueIntake_MetadataOnlyTriggerPromptCannotStandInForDescription()
    {
        var service = Service();
        await service.SeedIssueToCommitTemplateAsync("default");
        var run = await service.StartRunAsync(new()
        {
            WorkspaceId = "default", GraphId = "template-issue-to-commit", TaskId = "task-1001",
            TriggerEventId = "task:legacy", InitialPrompt = "[触发事件 task.created / task_ledger]\n{\"taskId\":\"task-1001\"}",
            InputPayloadJson = """{"taskId":"task-1001","attributes":{"taskType":"bugfix","priority":"p2"}}"""
        });
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run.RunId));
        var stopped = (await service.GetRunAsync(run.RunId))!;
        Assert.AreEqual(TaskPipelineRunStatus.Failed, stopped.Status);
        StringAssert.Contains(stopped.Nodes.Single(n => n.NodeId == "collect-issue").LastVerificationSummary, "任务正文");
        Assert.IsEmpty(stopped.Handoffs);
    }

    [TestMethod]
    public async Task IssueIntake_TaskCreated_OtherSubscribersKeepEventOnly()
    {
        var service = await OutboxGraphAsync(adapter: "task_ledger");
        var task = await new SqliteWorkspaceTaskStore(_dbFactory!).CreateTaskAsync(new()
        {
            WorkspaceId = "default", CreatedBy = "tester", TaskType = "bugfix",
            Title = "修复导出", Description = "仅供修复节点使用", AcceptanceCriteria = "不扩散到其他订阅"
        });
        await Consumer(replay: true).PollOnceAsync();
        var run = (await service.ListRunsAsync("default", task.TaskId)).Single();
        using var input = JsonDocument.Parse((await service.GetRunAsync(run.RunId))!.InputPayloadJson!);
        Assert.IsFalse(input.RootElement.TryGetProperty("description", out _));
        Assert.IsFalse(input.RootElement.TryGetProperty("acceptanceCriteria", out _));
    }

    [TestMethod]
    public async Task Outbox_PoisonOwnerCannotBlockNextTaskOrLoseCursorOnPluginSync()
    {
        var service = await OutboxGraphAsync(adapter: "task_ledger");
        await OutboxGraphAsync("receipt", "task.updated");
        await using var db = _dbFactory!.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("UPDATE workspace_tasks SET active_assignment_id='occupied' WHERE task_id='task-1001'");
        await AppendFactAsync("occupied", task: "task-1001");
        await AppendFactAsync("receipt", "task.updated");
        await AppendFactAsync("ok");
        await Consumer(true).PollOnceAsync();
        await new PluginSubscriptionSynchronizer(new SubscriptionStore(_dbFactory!)).SyncAsync([], ["default"]);
        Assert.AreEqual(3L, await CursorAsync(db));
        Assert.AreEqual("ok", (await service.ListRunsAsync("default")).Single().TriggerEventId);
        Assert.AreEqual("[]", await db.Database.SqlQueryRaw<string>(
            "SELECT triggered_runs_json AS Value FROM pipeline_trigger_deliveries WHERE idempotency_key='outbox:occupied'").SingleAsync());
        Assert.AreEqual(2, await db.Database.SqlQueryRaw<int>("SELECT count(*) AS Value FROM pipeline_trigger_deliveries").SingleAsync());
    }

    [TestMethod]
    public async Task Outbox_SingleCardPolicyMissingTaskAndUnmetDependencyAdvanceWithoutStartingRuns()
    {
        await OutboxGraphAsync();
        await using var db = _dbFactory!.CreateDbContext();
        db.WorkspaceTasks.AddRange(
            new() { WorkspaceId = "default", TaskId = "waiting", Title = "waiting" },
            new() { WorkspaceId = "default", TaskId = "available", Title = "available" });
        db.TaskDependencies.Add(new()
        {
            DependencyId = "dep", WorkspaceId = "default", PredecessorTaskId = "task-1001",
            SuccessorTaskId = "waiting", Kind = "finish_to_start", CreatedAtUtc = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var gates = new Mock<IOptionsMonitor<TaskGateOptions>>();
        gates.SetupGet(g => g.CurrentValue).Returns(new TaskGateOptions
        {
            Cards = [new() { WorkspaceId = "default", TaskId = "task-1001", Workflow = new() }]
        });
        var service = new SqliteTaskPipelineService(_dbFactory!, new WorkspaceIsolationManager(),
            new ScriptedPipelineNodeRunner(), NullLogger<SqliteTaskPipelineService>.Instance, gates: gates.Object);
        foreach (var id in new[] { "task-1001", "missing", "waiting", "available" })
            await AppendFactAsync(id, task: id);
        var consumer = new PipelineTriggerOutboxConsumer(_dbFactory!, service, new() { StartFromBeginning = true });
        await consumer.PollOnceAsync();
        Assert.AreEqual(4L, await CursorAsync(db));
        Assert.AreEqual("available", (await service.ListRunsAsync("default")).Single().TaskId);
        CollectionAssert.AreEqual(new[] { "missing", "task-1001", "waiting" }, await db.Database.SqlQueryRaw<string>(
            "SELECT event_id AS Value FROM pipeline_trigger_deliveries WHERE triggered_runs_json='[]' ORDER BY event_id").ToArrayAsync());
    }

    [TestMethod]
    public async Task Outbox_SkipsDisabledAndMalformedRowsAndDrainsBoundedBatches()
    {
        var service = await OutboxGraphAsync();
        await OutboxGraphAsync("off", "task.ready");
        await using var db = _dbFactory!.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("UPDATE pipeline_triggers SET enabled=0 WHERE event_type='task.ready'");
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            for (var i = 0; i < 64; i++)
                await DomainEventOutboxWriter.AppendAsync(db, new($"disabled-{i}", "default", "task.ready",
                    "test", "user", "author", null, new(), DateTimeOffset.UtcNow), default);
            await tx.CommitAsync();
        }
        await AppendFactAsync("broken");
        await db.Database.ExecuteSqlRawAsync("UPDATE event_outbox SET payload_json='invalid' WHERE event_id='broken'");
        await AppendFactAsync("valid");
        var consumer = Consumer(true);
        Assert.IsTrue(await consumer.PollOnceAsync());
        Assert.AreEqual(64L, await CursorAsync(db));
        Assert.IsFalse(await consumer.PollOnceAsync());
        Assert.AreEqual(66L, await CursorAsync(db));
        Assert.AreEqual("valid", (await service.ListRunsAsync("default")).Single().TriggerEventId);
        Assert.AreEqual(2, await db.Database.SqlQueryRaw<int>("SELECT count(*) AS Value FROM pipeline_trigger_deliveries").SingleAsync());
    }

    [TestMethod]
    public async Task Outbox_TransientFailureKeepsCursor_NewWorkspaceFirstEventDelivered()
    {
        var service = await OutboxGraphAsync();
        await Consumer().PollOnceAsync();
        await AppendFactAsync("new");
        await using var db = _dbFactory!.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER interrupt_start BEFORE INSERT ON pipeline_runs
            BEGIN SELECT RAISE(ABORT,'storage failure'); END;
            """);
        await Assert.ThrowsAsync<SqliteException>(() => Consumer().PollOnceAsync());
        Assert.AreEqual(0L, await CursorAsync(db));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER interrupt_start");
        await Consumer().PollOnceAsync();
        Assert.AreEqual("new", (await service.ListRunsAsync("default")).Single().TriggerEventId);
    }

    [TestMethod]
    public async Task Outbox_NodePropagatesDepthAndStopsAtFour_ChainCannotReenterGraph()
    {
        var runner = new ScriptedPipelineNodeRunner();
        var service = await OutboxGraphAsync("A", "agent.spawned", "agent_crew", runner);
        await OutboxGraphAsync("B", "gate.passed", "task_gate");
        await OutboxGraphAsync("C");
        using (EventCausationContext.Push("chain", "source", 2, "before"))
            await AppendFactAsync("enter", "agent.spawned");
        await Consumer(true).PollOnceAsync();
        var run = (await service.ListRunsAsync("default")).Single();
        Assert.AreEqual(3, run.TriggerDepth);
        Assert.AreEqual("chain", run.CorrelationId);
        runner.EnqueueTurn("n", _ =>
        {
            new SqliteWorkspaceTaskStore(_dbFactory!).CreateTaskAsync(new() { WorkspaceId = "default",
                Title = "from node", CreatedBy = "agent" }).GetAwaiter().GetResult();
            return new() { Succeeded = true, Reply = "ok" };
        });
        await service.ExecuteNextReadyNodeAsync(run.RunId);
        await using var db = _dbFactory!.CreateDbContext();
        var emitted = await db.EventOutbox.SingleAsync(e => e.Kind == "task.created");
        Assert.AreEqual(4, emitted.TriggerDepth);
        Assert.AreEqual("chain", emitted.CorrelationId);
        Assert.AreEqual("enter", emitted.CausationId);
        await Consumer().PollOnceAsync();
        Assert.HasCount(1, await service.ListRunsAsync("default"));
        Assert.AreEqual(2L, await CursorAsync(db));
        Assert.IsNull(EventCausationContext.Current);

        PipelineTriggerEventEnvelope Event(string kind, string adapter, int depth) => new()
        {
            WorkspaceId = "default", SourceKind = PipelineTriggerSourceKind.InternalDomain,
            SourceAdapter = adapter, EventType = kind, IdempotencyKey = kind, CorrelationId = "chain", TriggerDepth = depth
        };
        Assert.IsEmpty((await service.DispatchTriggerEventAsync(Event("task.created", "task_ledger", 4))).TriggeredRunIds);
        using (EventCausationContext.Push("ambient", "parent", 3, "B"))
            Assert.IsEmpty((await service.DispatchTriggerEventAsync(Event("task.created", "task_ledger", 0) with
            {
                IdempotencyKey = "nested", CorrelationId = null
            })).TriggeredRunIds);
        var first = Event("agent.spawned", "agent_crew", 0) with { CorrelationId = "A-B-A", IdempotencyKey = "A" };
        var second = Event("gate.passed", "task_gate", 1) with { CorrelationId = "A-B-A", IdempotencyKey = "B" };
        Assert.HasCount(1, (await service.DispatchTriggerEventAsync(first)).TriggeredRunIds);
        Assert.HasCount(1, (await service.DispatchTriggerEventAsync(second)).TriggeredRunIds);
        Assert.IsEmpty((await service.DispatchTriggerEventAsync(first with
        {
            TriggerDepth = 2, IdempotencyKey = "again", EventId = "reentry"
        })).TriggeredRunIds);
        Assert.HasCount(3, await service.ListRunsAsync("default"));
    }
}
