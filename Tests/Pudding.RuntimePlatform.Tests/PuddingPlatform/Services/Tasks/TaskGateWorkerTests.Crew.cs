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
        foreach (var card in _policies)
        {
            var roster = new List<CrewAgent>();
            foreach (var role in new[] { "coder", "verifier" })
            {
                var id = role + "-" + card.TaskId;
                var cli = driver != "builtin";
                roster.Add(new(id, id, role, "TaskBound", driver, null, true, null));
                crew.Setup(c => c.ReadCallerAsync("ws", id, It.IsAny<CancellationToken>())).ReturnsAsync(
                    new AgentInstanceManifest
                    {
                        AgentInstanceId = id, WorkspaceId = "ws", BoundTaskId = card.TaskId, Lifecycle = "TaskBound",
                        Crew = new(role, driver, ["Boundary.cs"], "digest", "owner"),
                        CliBinding = cli ? new("installation", "owner") : null,
                        PreferredProviderId = "provider-a", PreferredModelId = "model-a"
                    });
                if (cli) bindings.Setup(b => b.Resolve("ws", id, "owner")).Returns(new RuntimeBridgeProviderBinding("cli:" + driver, "rev"));
            }
            crew.Setup(c => c.ListAsync("ws", card.TaskId, false, It.IsAny<CancellationToken>())).ReturnsAsync(roster.ToArray());
        }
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
}
