using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Models;
using PuddingCode.Pipelines;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Pipelines;
using PuddingRuntime.Services.Events;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    [TestMethod]
    [DataRow("dead")]
    [DataRow("timeout")]
    [DataRow("capability")]
    [DataRow("name")]
    [DataRow("task")]
    public async Task WorkflowRelay_FailureVisibleAndFenced(string fault)
    {
        var card = await RelayPolicyAsync();
        var relay = card.Workflow!.Relay!;
        if (fault == "capability") relay.ExecutorCapabilities["writer"] = ["file_read"];
        if (fault == "name")
        {
            relay.PlannerId = "same";
            relay.ExecutorCapabilities["same"] = ["plan"];
        }
        await using var host = RelayHost();
        var service = host.GetRequiredService<SqliteTaskPipelineService>();
        var run = await StartRelayAsync(service);
        await service.ExecuteNextReadyNodeAsync(run.RunId);
        await using var db = _factory.CreateDbContext();
        await service.ReconcileRelayAsync(default);
        if (fault == "dead")
        {
            await db.MessageDeliveries.ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, MessageDeliveryStatuses.DeadLetter));
        }
        if (fault == "timeout") await db.Database.ExecuteSqlRawAsync("UPDATE workflow_dispatches SET due=1");
        if (fault == "task")
            await db.Database.ExecuteSqlRawAsync("UPDATE workspace_tasks SET description='revised',version=version+1");
        await service.ReconcileRelayAsync(default);
        await service.ReconcileRelayAsync(default);
        var failed = (await service.GetRunAsync(run.RunId))!;
        Assert.AreEqual(TaskPipelineRunStatus.Failed, failed.Status);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Failed, failed.Nodes[0].Status);
        Assert.Contains(fault switch
        {
            "capability" => "workflow_missing_capability", "name" => "workflow_planner_unavailable",
            "dead" => "message.dead_letter", "task" => "workflow_binding_changed", _ => "timer.timeout"
        }, failed.Nodes[0].LastVerificationSummary!);
        if (fault == "task")
            Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>("SELECT count(*) Value FROM workflow_receipts WHERE kind='task.updated'").SingleAsync());
        Assert.IsFalse(await service.ExecuteNextReadyNodeAsync(run.RunId));
        Assert.IsFalse(await db.ExecutionBudgetAccounts.AnyAsync(a => a.ActiveAttempts > 0));
        Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("SELECT count(*) Value FROM workflow_subscriptions").SingleAsync());
        Assert.AreEqual(fault is "capability" or "name" ? 0 : 1, await db.ChatExecutionCommands.CountAsync());
        Assert.AreEqual(fault is "capability" or "name" ? 0 : 1, await db.ControlMessages.CountAsync());
        Assert.IsEmpty(failed.Handoffs);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public async Task WorkflowRelay_ResultVsTimeout_SerializedByAcceptanceTime(int delta)
    {
        await RelayPolicyAsync();
        await using var host = RelayHost();
        var service = host.GetRequiredService<SqliteTaskPipelineService>();
        var run = await StartRelayAsync(service);
        await service.ExecuteNextReadyNodeAsync(run.RunId);
        await using var db = _factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("UPDATE workflow_dispatches SET owner='gone', lease_until=1");
        await service.ReconcileRelayAsync(default);
        await ExecuteTurnAsync(host);
        var terminal = await db.ChatExecutionCommands.AsNoTracking().SingleAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE workflow_dispatches SET due={terminal.CompletedAt!.Value + delta}");
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => service.ReconcileRelayAsync(default))));
        var final = (await service.GetRunAsync(run.RunId))!;
        Assert.AreEqual(delta == 0 ? PipelineNodeLifecycleStatus.Ready : PipelineNodeLifecycleStatus.Pending, final.Nodes[1].Status);
        Assert.HasCount(delta == 0 ? 1 : 0, final.EdgeDecisions);
        Assert.AreEqual(delta == 0 ? 0 : 1, await db.Database.SqlQueryRaw<int>(
            "SELECT count(*) Value FROM workflow_receipts WHERE kind='timer.timeout'").SingleAsync());
        Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>(
            "SELECT count(*) Value FROM workflow_receipts WHERE kind='workflow.node.result'").SingleAsync());
        Assert.AreEqual(1, await db.ChatExecutionCommands.CountAsync());
    }

    [TestMethod]
    public async Task WorkflowRelay_StaleGenerationCannotCrossCardsOrStartAnotherRun()
    {
        await RelayPolicyAsync();
        await RelayPolicyAsync("two");
        await using var host = RelayHost();
        var service = host.GetRequiredService<SqliteTaskPipelineService>();
        var run = await StartRelayAsync(service);
        var second = await StartRelayAsync(service, "two");
        await service.ExecuteNextReadyNodeAsync(run.RunId);
        await service.ReconcileRelayAsync(default);
        await ExecuteTurnAsync(host);
        await using var db = _factory.CreateDbContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_node_runs SET attempt=2,status={(int)PipelineNodeLifecycleStatus.Running}
            WHERE run_id={run.RunId} AND node_id='plan'
            """);
        await service.ReconcileRelayAsync(default);
        Assert.IsEmpty((await service.GetRunAsync(run.RunId))!.EdgeDecisions);
        Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>(
            "SELECT count(*) Value FROM workflow_dispatches WHERE state='revoked'").SingleAsync());
        Assert.AreEqual(PipelineNodeLifecycleStatus.Running, (await service.GetRunAsync(run.RunId))!.Nodes[0].Status);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_node_runs SET status={(int)PipelineNodeLifecycleStatus.Ready}
            WHERE run_id={run.RunId} AND node_id='plan'
            """);
        Assert.IsTrue(await service.ExecuteNextReadyNodeAsync(second.RunId));
        await service.ReconcileRelayAsync(default);
        Assert.AreEqual(PipelineNodeLifecycleStatus.Running, (await service.GetRunAsync(second.RunId))!.Nodes[0].Status);
        var template = await service.SeedIssueToCommitTemplateAsync("ws");
        foreach (var kind in new[] { "message.replied", "workflow.node.result", "message.delivered", "gate.result",
            "task.updated", "message.dead_letter", "timer.timeout", "pipeline.gate.projected" })
        {
            await service.UpsertTriggerAsync(new() { TriggerId = kind, EventType = kind, WorkspaceId = "ws", GraphId = template.GraphId });
            var result = await service.DispatchTriggerEventAsync(new()
            {
                EventType = kind, WorkspaceId = "ws", IdempotencyKey = kind, PayloadJson = """{"reply":"补测通过"}"""
            });
            Assert.IsEmpty(result.TriggeredRunIds);
        }
        Assert.HasCount(2, await service.ListRunsAsync("ws"));
        Assert.AreEqual(2, await db.ChatExecutionCommands.CountAsync());
    }

    [TestMethod]
    public async Task WorkflowRelay_CommandCommittedBeforeAck_RecoveryOnlyProjectsMissingReceipt()
    {
        await RelayPolicyAsync();
        await using var db = _factory.CreateDbContext();
        string run;
        await using (var first = RelayHost())
        {
            var service = first.GetRequiredService<SqliteTaskPipelineService>();
            run = (await StartRelayAsync(service)).RunId;
            await service.ExecuteNextReadyNodeAsync(run);
            await service.ReconcileRelayAsync(default);
            await ExecuteTurnAsync(first);
            // Durable queue committed, but its caller never persisted the acceptance response.
            await db.Database.ExecuteSqlRawAsync("""
                DELETE FROM workflow_receipts;
                UPDATE workflow_dispatches SET command=NULL,state='queued',lease_until=0,owner='lost';
                UPDATE message_deliveries SET status='delivering',ack_at=NULL
                """);
        }
        await using var restarted = RelayHost();
        var worker = restarted.GetRequiredService<SqliteTaskPipelineService>();
        await worker.ReconcileRelayAsync(default);
        await worker.ReconcileRelayAsync(default);
        Assert.AreEqual(1, await db.ChatExecutionCommands.CountAsync());
        Assert.AreEqual(1, await db.MessageDeliveries.CountAsync());
        Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>(
            "SELECT count(*) Value FROM workflow_receipts WHERE kind='message.delivered'").SingleAsync());
        Assert.AreEqual(PipelineNodeLifecycleStatus.Ready, (await worker.GetRunAsync(run))!.Nodes.Last().Status);
        Assert.HasCount(1, _planners);
        Assert.IsEmpty(_writers);
    }

    [TestMethod]
    public async Task WorkflowRelay_SubscriptionsSurviveRestartAndStayPrivate()
    {
        await using var db = _factory.CreateDbContext();
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        EventSubscriptionTool Tool() => new(new AgentSubscriptionStore(_factory), NullLogger<EventSubscriptionTool>.Instance);
        var sub = await Tool().SubscribeAsync("owner", "ws", ["sensor.*", "*"], "priority>=0");
        Assert.HasCount(1, await Tool().ListSubscriptionsAsync("owner", "ws"));
        var evt = new InternalEvent { Type = "sensor.temp", WorkspaceId = "ws", AgentId = "owner" };
        Assert.HasCount(1, await Tool().MatchSubscriptionsAsync(evt));
        Assert.IsEmpty(await Tool().MatchSubscriptionsAsync(evt with { WorkspaceId = "else" }));
        Assert.IsEmpty(await Tool().MatchSubscriptionsAsync(evt with { AgentId = "other" }));
        Assert.IsEmpty(await Tool().MatchSubscriptionsAsync(evt with { Type = "message.replied" }));
        await new AgentSubscriptionStore(_factory).RemoveAsync(sub.SubscriptionId, "ws", "other", default);
        Assert.HasCount(1, await Tool().ListSubscriptionsAsync("owner", "ws"));
        await Tool().UnsubscribeAsync(sub.SubscriptionId);
        Assert.IsEmpty(await Tool().ListSubscriptionsAsync("owner", "ws"));
    }
}
