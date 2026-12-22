using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PuddingCode.Configuration;
using PuddingCode.Pipelines;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    private ServiceProvider CrewHost(string driver = "builtin", bool weak = false) => RelayHost(weak, services =>
    {
        var crew = new Mock<ITaskCrewAgentService>(MockBehavior.Strict);
        var bindings = new Mock<IRuntimeBridgeBindingResolver>();
        var team = new List<CrewAgent>();
        foreach (var card in _policies)
        {
            var roster = new List<CrewAgent>();
            foreach (var role in new[] { "coder", "verifier" })
            {
                if (_parentCardId != null && role == "verifier" && card != _policies[0]) continue;
                var id = _parentCardId != null && role == "verifier" ? "verifier-shared" : role + "-" + card.TaskId;
                var selected = !_parallelCrew ? driver : role == "verifier" ? "antigravity" : card == _policies[0] ? "codex" : "dsh";
                var cli = selected != "builtin";
                roster.Add(new(id, id, role, "TaskBound", selected, null, true, null));
                crew.Setup(c => c.ReadCallerAsync("ws", id, It.IsAny<CancellationToken>())).ReturnsAsync(
                    new AgentInstanceManifest
                    {
                        AgentInstanceId = id, WorkspaceId = "ws", BoundTaskId = _parentCardId ?? card.TaskId, Lifecycle = "TaskBound",
                        Crew = new(role, selected, card.Checks[0].Paths, "digest", "owner"),
                        CliBinding = cli ? new("installation", "owner") : null,
                        PreferredProviderId = "provider-a", PreferredModelId = "model-a"
                    });
                if (cli) bindings.Setup(b => b.Resolve("ws", id, "owner")).Returns(new RuntimeBridgeProviderBinding("cli:" + selected, "rev"));
            }
            team.AddRange(roster);
            crew.Setup(c => c.ListAsync("ws", card.TaskId, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(_parentCardId == null ? roster.ToArray() : Array.Empty<CrewAgent>());
        }
        if (_parentCardId != null)
            crew.Setup(c => c.ListAsync("ws", _parentCardId, false, It.IsAny<CancellationToken>())).ReturnsAsync(team.ToArray());
        services.AddSingleton(crew.Object);
        services.AddSingleton(bindings.Object);
    });

    private async Task<string> PlanCrewAsync(ServiceProvider host, TaskGatePolicy card)
    {
        var service = host.GetRequiredService<SqliteTaskPipelineService>();
        var run = (await service.StartRunAsync(new() { WorkspaceId = "ws", TaskId = card.TaskId,
            GraphId = "authoritative-single", RequestId = card.TaskId, Actor = "owner" })).RunId;
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run));
        await service.ReconcileRelayAsync(default);
        await ExecuteTurnAsync(host);
        await service.ReconcileRelayAsync(default);
        return run;
    }

    [TestMethod]
    [DataRow("builtin")]
    [DataRow("codex")]
    [DataRow("antigravity")]
    [DataRow("dsh")]
    public async Task Crew_ReservesIdleWorker_ThenFreezesProvider(string driver)
    {
        var card = await RelayPolicyAsync();
        card.Workflow!.Relay!.ExecutorPool = new("taskCrew", "coder");
        await using var host = CrewHost(driver);
        var run = await PlanCrewAsync(host, card);
        var service = host.GetRequiredService<SqliteTaskPipelineService>();
        await using var db = _factory.CreateDbContext();
        db.AgentExecutionReservations.Add(new() { ReservationId = "busy", WorkspaceId = "ws", AgentId = "coder-one",
            Status = "active", TaskId = "another", LeaseUntilUtc = DateTimeOffset.UtcNow.AddMinutes(1) });
        await db.SaveChangesAsync();
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(run));
        await db.AgentExecutionReservations.ExecuteDeleteAsync();
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run));
        await service.ReconcileRelayAsync(default);
        var cmd = await db.ChatExecutionCommands.SingleAsync(c => c.AgentInstanceId == "coder-one");
        var invocation = JsonSerializer.Deserialize<WorkflowNodeInvocation>(cmd.WorkflowNodeJson!)!;
        Assert.IsEmpty(invocation.Request.ConversationHistory);
        Assert.IsTrue(File.Exists(Path.Combine(invocation.Request.WorkingDirectoryPath, ".git")));
        if (driver == "builtin")
        {
            Assert.IsNull(cmd.ExecutionProviderJson);
            await ExecuteTurnAsync(host);
            Assert.AreEqual("coder-one", _writers.Single().ParentAgentId);
        }
        else Assert.AreEqual("cli:" + driver, JsonSerializer.Deserialize<RuntimeBridgeProviderBinding>(cmd.ExecutionProviderJson!)!.ProviderId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Crew_SignatureRequiresCompleteBoundEvidence(bool omit)
    {
        var card = await RelayPolicyAsync();
        card.Workflow!.MaxCost = card.Workflow.MaxRounds = 6;
        card.Workflow.Relay!.ExecutorPool = new("taskCrew", "coder");
        card.Workflow.Relay.VerifierPool = new("taskCrew", "verifier");
        await using var host = CrewHost();
        var run = await PlanCrewAsync(host, card);
        var service = host.GetRequiredService<SqliteTaskPipelineService>();
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run));
        await service.ReconcileRelayAsync(default);
        await ExecuteTurnAsync(host);
        await service.ReconcileRelayAsync(default);
        await TickAsync(card, service);
        await using var db = _factory.CreateDbContext();
        var command = await db.ChatExecutionCommands.SingleAsync(c => c.AgentInstanceId == "verifier-one");
        var input = JsonSerializer.Deserialize<WorkflowNodeInvocation>(command.WorkflowNodeJson!)!.Request;
        Assert.Contains("trxHash", input.Prompt);
        Assert.Contains("diff --git", input.Prompt);
        Assert.DoesNotContain("writer-private", input.Prompt);
        Assert.IsEmpty(input.ConversationHistory);
        _omitCriterion = omit;
        await ExecuteTurnAsync(host);
        await TickAsync(card, service);
        if (omit)
        {
            Assert.Contains("returned:crew_evidence_gap", await StatesAsync());
            Assert.IsFalse(await db.ReviewJobs.AnyAsync());
            var ticket = (await service.GetRunAsync(run))!.Nodes.Last().LastVerificationSummary!;
            Assert.Contains("trxHash", ticket);
            Assert.Contains("verifier-one", ticket);
            return;
        }
        await ReviewAsync();
        await TickAsync(card, service);
        Assert.AreEqual(TaskPipelineRunStatus.Completed, (await service.GetRunAsync(run))!.Status, await StatesAsync());
        Assert.AreEqual(1, await db.ChatExecutionCommands.CountAsync(c => c.AgentInstanceId == "verifier-one"));
        Assert.IsFalse(await db.RoomMessages.AnyAsync(m => m.FromId == "verifier-one" || m.FromId == "coder-one"));
    }

    private string? _missingTest;

    [TestMethod]
    [DataRow("missing_trx")]
    [DataRow("coverage_gap")]
    [DataRow("mutation_survived")]
    public async Task Crew_MissingTestsReturnToWriterWithEvidence(string reason)
    {
        var card = await RelayPolicyAsync();
        card.Workflow!.MaxCost = card.Workflow.MaxRounds = 6;
        card.Workflow.Relay!.ExecutorPool = new("taskCrew", "coder");
        card.Workflow.Relay.VerifierPool = new("taskCrew", "verifier");
        _missingTest = reason == "mutation_survived" ? null : reason;
        await using var host = CrewHost(weak: true);
        var service = host.GetRequiredService<SqliteTaskPipelineService>();
        var run = await PlanCrewAsync(host, card);
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run));
        await service.ReconcileRelayAsync(default);
        await ExecuteTurnAsync(host);
        await service.ReconcileRelayAsync(default);
        await TickAsync(card, service);
        Assert.Contains("returned:" + reason, await StatesAsync());
        var result = (await service.GetRunAsync(run))!;
        Assert.IsEmpty(result.Handoffs);
        var ticket = result.Nodes.Last().LastVerificationSummary!;
        Assert.Contains("coder-one", ticket);
        Assert.Contains("diffRef", ticket);
        Assert.Contains("commit", ticket);
        Assert.Contains(reason, ticket);
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run));
        await service.ReconcileRelayAsync(default);
        await using var db = _factory.CreateDbContext();
        var next = await db.ChatExecutionCommands.SingleAsync(c => c.Status == "pending");
        Assert.AreEqual("coder-one", next.AgentInstanceId);
        var request = JsonSerializer.Deserialize<WorkflowNodeInvocation>(next.WorkflowNodeJson!)!.Request;
        Assert.Contains(reason, request.Prompt);
        Assert.DoesNotContain("writer-private", request.Prompt);
        Assert.IsEmpty(request.ConversationHistory);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Crew_ParentWriterCannotDeliverOutsideChildScope(bool verify)
    {
        var store = new SqliteWorkspaceTaskStore(_factory);
        _parentCardId = (await store.CreateTaskAsync(new() { WorkspaceId = "ws", Title = "parent" })).TaskId;
        // The parent writer and HG-3 allow both files, but this child owns only Second.cs.
        var card = await RelayPolicyAsync("two");
        card.Checks[0].Paths = ["Boundary.cs", "Second.cs"];
        card.Workflow!.MaxCost = card.Workflow.MaxRounds = 6;
        card.Workflow.Relay!.ExecutorPool = new("taskCrew", "coder");
        if (verify) card.Workflow.Relay.VerifierPool = new("taskCrew", "verifier");
        await using var host = CrewHost();
        var service = host.GetRequiredService<SqliteTaskPipelineService>();
        var run = await PlanCrewAsync(host, card);
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run));
        await service.ReconcileRelayAsync(default);
        await ExecuteTurnAsync(host);
        await service.ReconcileRelayAsync(default);
        await TickAsync(card, service);
        Assert.Contains("returned:crew_write_scope", await StatesAsync());
        var result = (await service.GetRunAsync(run))!;
        Assert.IsEmpty(result.Handoffs);
        Assert.Contains("Boundary.cs", result.Nodes.Last().LastVerificationSummary!);
        await using var db = _factory.CreateDbContext();
        Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync(c => c.AgentInstanceId == "verifier-shared"));
        Assert.IsFalse(await db.ReviewJobs.AnyAsync());
    }

    [TestMethod]
    [DataRow("closed")]
    [DataRow("detached")]
    [DataRow("scope")]
    public async Task Crew_ParentReservationRechecksAuthorityBeforeStart(string change)
    {
        var store = new SqliteWorkspaceTaskStore(_factory);
        _parentCardId = (await store.CreateTaskAsync(new() { WorkspaceId = "ws", Title = "parent" })).TaskId;
        var card = await MergeCardAsync("one");
        await using var host = CrewHost("codex");
        var service = host.GetRequiredService<SqliteTaskPipelineService>();
        var run = await PlanCrewAsync(host, card);
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(run));
        await service.ReconcileRelayAsync(default);
        await using var db = _factory.CreateDbContext();
        var command = await db.ChatExecutionCommands.SingleAsync(c => c.Status == "pending");
        var scopes = host.GetRequiredService<IServiceScopeFactory>();
        Task<bool> Valid() => MessageFabricNodeAdapter.RevalidateAsync(scopes, db, command.CommandId, default);
        Assert.IsTrue(await Valid());
        var task = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == (change == "closed" ? _parentCardId : card.TaskId));
        if (change == "closed") task.Status = WorkspaceTaskStatus.Cancelled;
        if (change == "detached") task.ParentTaskId = null;
        if (change == "scope") task.WritePlanJson = TaskWritePlans.Serialize(new(null, ["Second.cs"], null, null));
        await db.SaveChangesAsync();
        var failure = await Assert.ThrowsAsync<GateIssue>(Valid);
        Assert.AreEqual("workflow_member_changed", failure.Message);
    }

    private bool _omitCriterion;
    private string Sign(string prompt)
    {
        var lines = prompt.Split('\n');
        using var packet = JsonDocument.Parse(lines[^2]);
        var root = packet.RootElement;
        return JsonSerializer.Serialize(new { commit = root.GetProperty("commit"), bundle = root.GetProperty("bundle"),
            approved = true, supported = root.GetProperty("criteria").EnumerateArray().Skip(_omitCriterion ? 1 : 0) });
    }
}
