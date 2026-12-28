using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services.Pipelines;
using PuddingWorkspaceIsolation;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskPipelineServiceTests
{
    private SqliteTaskPipelineService Service(ScriptedPipelineNodeRunner? runner = null) =>
        new(_dbFactory!, new WorkspaceIsolationManager(), runner ?? new(), NullLogger<SqliteTaskPipelineService>.Instance,
            workspaceRootResolver: _ => _tempDir);

    private static PipelineNodeSpec Node(string id, string kind, params (string Key, string Value)[] config) =>
        new()
        {
            NodeId = id, Title = id, Kind = kind, Config = config.ToDictionary(p => p.Key, p => p.Value),
            // 端口、并发和子工作流测试的模拟节点没有交付物，显式选择仅验证路由。
            CompletionGate = new() { RequireL1Pass = false }
        };

    private static PipelineEdgeSpec Edge(string from, string port, string to) =>
        new() { EdgeId = $"{from}-{port}-{to}", FromNodeId = from, SourcePort = port, ToNodeId = to };

    private static PipelineGraphDocument Graph(PipelineNodeSpec[] nodes, PipelineEdgeSpec[] edges) =>
        new() { GraphId = "integration", Title = "端口集成", DefaultIsolation = new() { Mode = WorkspaceIsolationMode.DirectoryWeakIsolation }, Nodes = nodes, Edges = edges };

    private static async Task<string> Start(SqliteTaskPipelineService service, PipelineGraphDocument graph)
    {
        await service.SaveDefinitionFromDslAsync(new() { WorkspaceId = "default", Language = "json", Source = PipelineDslJson.Serialize(graph) });
        var run = await service.StartRunAsync(new() { WorkspaceId = "default", GraphId = graph.GraphId });
        return run.RunId;
    }

    private static async Task<TaskPipelineRunRecord> Drain(SqliteTaskPipelineService service, string runId)
    {
        for (var i = 0; i < 20; i++)
            if (!await service.ExecuteNextReadyNodeAsync(runId)) return (await service.GetRunAsync(runId))!;
        throw new AssertFailedException("流水线执行未在预期步数内停止");
    }

    [TestMethod]
    [DataRow(0.35, "false")]
    [DataRow(0.50, "uncertain")]
    [DataRow(0.65, "true")]
    public async Task JudgeDiamond_ReopensDatabase_PreservesJoinAndSelectedInputs(double probability, string selected)
    {
        var runner = new ScriptedPipelineNodeRunner();
        runner.EnqueueOperator("gate", _ => new() { Succeeded = true, Probability = probability });
        var service = Service(runner);
        string[] branches = ["true", "uncertain", "false"];
        var nodes = branches.Select(id => Node(id, "transform", ("template", "{{outputs.gate.verdict}}"))).ToList();
        nodes.Add(Node("gate", "judge"));
        nodes.Add(Node("join", "transform", ("template", "{{outputs.true.value}}{{outputs.false.value}}{{outputs.uncertain.value}}")));
        var edges = branches.SelectMany(id => new[] { Edge("gate", id, id), Edge(id, "completed", "join") }).ToArray();
        var runId = await Start(service, Graph(nodes.ToArray(), edges));
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(runId));
        var reopened = Service();
        var pendingJoin = (await reopened.GetRunAsync(runId))!;
        Assert.AreEqual(PipelineNodeLifecycleStatus.Pending, pendingJoin.Nodes.Single(n => n.NodeId == "join").Status);
        CollectionAssert.AreEquivalent(new[] { selected }, pendingJoin.Handoffs.Single().ToNodeIds.ToArray());
        var done = await Drain(reopened, runId);
        Assert.AreEqual(TaskPipelineRunStatus.Completed, done.Status);
        Assert.AreEqual(2, done.Nodes.Count(n => n.Status == PipelineNodeLifecycleStatus.Skipped));
        Assert.AreEqual(2, done.EdgeDecisions.Count(e => e.Decision == "Taken"));
        Assert.AreEqual(4, done.EdgeDecisions.Count(e => e.Decision == "Pruned"));
        var gate = done.Nodes.Single(n => n.NodeId == "gate");
        Assert.IsNotNull(gate.StartedAtUtc);
        Assert.IsNotNull(gate.FinishedAtUtc);
        Assert.AreEqual(selected, gate.FiredPort);
        Assert.AreEqual(selected, JsonDocument.Parse(done.Nodes.Single(n => n.NodeId == "join").OutputJson!).RootElement.GetProperty("value").ToString().ToLowerInvariant());
    }

    [TestMethod]
    [DataRow(null, "completed")]
    [DataRow("threshold", "pass")]
    [DataRow("passThreshold", "pass")]
    public async Task Score_ProducesTypedNumber_ForDownstreamCondition(string? key, string expected)
    {
        var runner = new ScriptedPipelineNodeRunner();
        runner.EnqueueOperator("score", _ => new() { Succeeded = true, Score = 6 });
        var service = Service(runner);
        var score = key is null ? Node("score", "scorer") : Node("score", "scorer", (key, "6"));
        var graph = Graph([score, Node("check","condition",("expression","outputs.score.score >= 6")), Node("join","transform")],
            [Edge("score",expected,"check"), Edge("check","true","join"), Edge("check","false","join")]);
        var done = await Drain(service, await Start(service, graph));
        Assert.AreEqual(TaskPipelineRunStatus.Completed,done.Status);
        Assert.AreEqual(expected,done.Nodes.Single(n=>n.NodeId=="score").FiredPort);
        Assert.AreEqual("true",done.Nodes.Single(n=>n.NodeId=="check").FiredPort);
        Assert.AreEqual("Pruned",done.EdgeDecisions.Single(e=>e.EdgeId=="check-false-join").Decision);
    }

    [TestMethod]
    [DataRow("URGENT", "choice:urgent")]
    [DataRow("other", "fallback")]
    public async Task Classifier_MapsLabels_AndSkipsUnselectedTerminal(string label, string expected)
    {
        var runner = new ScriptedPipelineNodeRunner();
        runner.EnqueueOperator("classify", _ => new() { Succeeded = true, SelectedLabel = label });
        var service = Service(runner);
        var graph = Graph([Node("classify","classifier",("choicesJson","[\"urgent\"]")), Node("hit","transform"),Node("miss","transform")],
            [Edge("classify","choice:urgent","hit"),Edge("classify","fallback","miss")]);
        var done = await Drain(service,await Start(service,graph));
        Assert.AreEqual(expected,done.Nodes.Single(n=>n.NodeId=="classify").FiredPort);
        Assert.AreEqual(1,done.Nodes.Count(n=>n.Status==PipelineNodeLifecycleStatus.Skipped));
        Assert.AreEqual(TaskPipelineRunStatus.Completed,done.Status);
    }

    [TestMethod]
    [DataRow(1, 3, false)]
    [DataRow(9, 1, true)]
    public async Task Counter_RetryBudgetAndAttemptResultsSurviveReopen(int maxCount,int retries,bool exhausted)
    {
        var service = Service();
        var graph = Graph([Node("ctr","counter",("maxCount",maxCount.ToString())),Node("finish","transform",("template","{{outputs.ctr.count}}"))],
            [Edge("ctr","withinLimit","ctr") with { IsLoopback=true,MaxRetries=retries },Edge("ctr","exceeded","finish")]);
        var runId = await Start(service,graph);
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(runId));
        var done = await Drain(Service(),runId);
        var counter = done.Nodes.Single(n=>n.NodeId=="ctr");
        Assert.AreEqual(2,counter.Attempt);
        Assert.AreEqual(2,JsonDocument.Parse(counter.OutputJson!).RootElement.GetProperty("count").GetInt32());
        if (exhausted)
        {
            Assert.AreEqual("loop.exhausted",counter.LastVerificationReason);
            Assert.IsTrue(done.Status is TaskPipelineRunStatus.AwaitingHumanInput or TaskPipelineRunStatus.Failed);
            Assert.AreEqual("Exhausted",done.EdgeDecisions.Single().Decision);
        }
        else Assert.AreEqual(TaskPipelineRunStatus.Completed,done.Status);
        using var cmd = _keepAlive!.CreateCommand();
        cmd.CommandText = "SELECT fired_port FROM pipeline_node_attempts WHERE run_id=$rid AND node_id='ctr' AND attempt=1";
        cmd.Parameters.AddWithValue("$rid",runId);
        Assert.AreEqual("withinLimit",await cmd.ExecuteScalarAsync());
    }

    [TestMethod]
    public async Task OutputSchemaFailure_SelectsFailureHandlerAndPrunesSuccess()
    {
        var service = Service();
        var graph = Graph([Node("source","transform",("template","17"),("enableErrorPort","true")) with { OutputSchemaJson = """{"type":"string"}""" },
            Node("success","transform"),Node("handler","transform")],[Edge("source","completed","success"),Edge("source","failed","handler")]);
        var done = await Drain(service,await Start(service,graph));
        Assert.AreEqual("output.schema_invalid",done.Nodes.Single(n=>n.NodeId=="source").LastVerificationReason);
        Assert.AreEqual("failed",done.Nodes.Single(n=>n.NodeId=="source").FiredPort);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Skipped,done.Nodes.Single(n=>n.NodeId=="success").Status);
        Assert.AreEqual(TaskPipelineRunStatus.Completed,done.Status);
    }

    [TestMethod]
    public async Task ConcurrentDispatch_ClaimsAndSettlesOnce()
    {
        var runId = await Start(Service(),Graph([Node("ctr","counter")],[]));
        var advances = await Task.WhenAll(Enumerable.Range(0,4).Select(_ => Task.Run(()=>Service().ExecuteNextReadyNodeAsync(runId))));
        Assert.AreEqual(1,advances.Count(v=>v));
        var done=(await Service().GetRunAsync(runId))!;
        Assert.AreEqual(1,JsonDocument.Parse(done.Nodes.Single().OutputJson!).RootElement.GetProperty("count").GetInt32());
    }

    [TestMethod]
    public async Task OnlineBackup_UpgradesOldRunTwice_AndResumesUnsettledJoin()
    {
        var graph = Graph([Node("old","transform"), Node("other","transform"), Node("join","transform")],
            [Edge("old","completed","join"), Edge("other","completed","join")]);
        var original = Service();
        var id = await Start(original,graph);
        Assert.IsTrue(await original.ExecuteNextReadyNodeAsync(id));
        var backupPath = Path.Combine(_tempDir,"backup.db");
        using var backup = new SqliteConnection($"Data Source={backupPath}");
        await backup.OpenAsync();
        _keepAlive!.BackupDatabase(backup);
        using (var sql = backup.CreateCommand())
        {
            sql.CommandText = """
                DROP TRIGGER pipeline_handoff_snapshot_insert;
                DROP TRIGGER pipeline_handoff_snapshot_update;
                DROP TABLE pipeline_node_attempts;
                DROP TABLE pipeline_edge_decisions;
                """;
            await sql.ExecuteNonQueryAsync();
        }
        _dbFactory = new TestDbContextFactory(backup.ConnectionString);
        await using var upgraded = _dbFactory.CreateDbContext();
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(upgraded);
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(upgraded);
        var before = (await Service().GetRunAsync(id))!;
        Assert.IsNull(before.Nodes.Single(n=>n.NodeId=="old").OutputJson);
        var done = await Drain(Service(),id);
        Assert.AreEqual(TaskPipelineRunStatus.Completed,done.Status);
        Assert.AreEqual(2,done.EdgeDecisions.Count(e=>e.Decision=="Taken"));
    }

    [TestMethod]
    public async Task InterruptedExecution_RequiresHumanResume_ThenSettlesExactlyOnce()
    {
        var service = Service();
        var id = await Start(service,Graph([Node("a","transform",("template","done"))],[]));
        await using (var sql = _keepAlive!.CreateCommand())
        {
            sql.CommandText = "UPDATE pipeline_node_runs SET status=$running,updated_at=1 WHERE run_id=$id";
            sql.Parameters.AddWithValue("$running",(int)PipelineNodeLifecycleStatus.Running);
            sql.Parameters.AddWithValue("$id",id);
            await sql.ExecuteNonQueryAsync();
        }
        await using var db = _dbFactory!.CreateDbContext();
        await SqliteTaskPipelineService.RecoverInterruptedNodesAsync(db,2,default);
        Assert.AreEqual(TaskPipelineRunStatus.AwaitingHumanInput,(await service.GetRunAsync(id))!.Status);
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(id));
        var resumed = await service.SendMessageToNodeAgentAsync(id,"a","继续",true);
        Assert.AreEqual(1, resumed.Nodes.Single().Attempt, "No command was consumed before the restart.");
        Assert.AreEqual(TaskPipelineRunStatus.Completed,(await Drain(service,id)).Status);
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(id));
    }

    [TestMethod]
    public async Task CatalogHttp_ResolvesDslPortsAndRejectsInvalidSavedEdge()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<ITaskPipelineService>(Service());
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(TaskPipelineApiController).Assembly);
        await using var app = builder.Build();
        app.UseRouting();
        app.Use(async (ctx,next) => { ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name,"fixture")],"fixture")); await next(); });
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single() + "/api/workspaces/default/pipelines/") };
        var catalog = await client.GetFromJsonAsync<TaskPipelineApiController.CatalogComponent[]>("component-catalog");
        CollectionAssert.AreEquivalent(PipelinePortCatalog.Components.Select(c=>c.Kind).ToArray(),catalog!.Select(c=>c.Kind).ToArray());
        var nodes = new[] { new TaskPipelineApiController.CatalogNode("a","scorer",new() { ["passThreshold"]="4" }) };
        var resolved = await client.PostAsJsonAsync("component-catalog/resolve",nodes);
        resolved.EnsureSuccessStatusCode();
        var ports = await resolved.Content.ReadFromJsonAsync<Dictionary<string,TaskPipelineApiController.CatalogPort[]>>();
        CollectionAssert.AreEqual(PipelinePortCatalog.GetOutputPorts("scorer",nodes[0].Config).Select(p=>p.Id).ToArray(),ports!["a"].Select(p=>p.Id).ToArray());
        var invalid = Graph([Node("a","judge"),Node("b","transform")],[Edge("a","illegal","b")]);
        var response = await client.PostAsJsonAsync("definitions",new { source=PipelineDslJson.Serialize(invalid),language="json" });
        Assert.AreEqual(HttpStatusCode.BadRequest,response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(),"a-illegal-b");
    }
}
