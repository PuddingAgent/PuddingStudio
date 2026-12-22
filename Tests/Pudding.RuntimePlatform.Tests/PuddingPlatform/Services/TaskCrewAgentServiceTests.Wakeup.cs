using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.Events;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskCrewAgentServiceTests
{
    private sealed class WakeClock(long now) : TimeProvider
    {
        public long Now = now;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Now);
    }

    private TaskOwnerWakeupWorker Worker(ServiceProvider provider, TimeProvider clock) =>
        new(_factory, provider.GetRequiredService<IServiceScopeFactory>(), _commits, new(), clock,
            NullLogger<TaskOwnerWakeupWorker>.Instance);

    private async Task ChildAsync(string parent, string id, WorkspaceTaskStatus status, string kind, long ms,
        string reason = "", string workspace = "ws")
    {
        await using var db = _factory.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        db.WorkspaceTasks.Add(new() { WorkspaceId = workspace, TaskId = id, ParentTaskId = parent, Title = id, Status = status });
        await db.SaveChangesAsync();
        await DomainEventOutboxWriter.AppendAsync(db, new("event-" + id, workspace, kind, $"task/{id}/v1",
            "agent", "worker", id, new() { ["reasonCode"] = reason }, DateTimeOffset.FromUnixTimeMilliseconds(ms)), default);
        await tx.CommitAsync();
    }

    [TestMethod]
    public async Task Wake_OldSubscriptionMigratesTwiceAndPreferencesCannotClaimTaskScope()
    {
        await using var db = _factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE agent_event_subscriptions(id TEXT PRIMARY KEY,workspace TEXT,agent TEXT,pattern TEXT,filter TEXT,created INTEGER);
            INSERT INTO agent_event_subscriptions VALUES('old','ws','lead','mqtt.*',NULL,123);
            """);
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        var store = new AgentSubscriptionStore(_factory);
        var sub = new EventSubscription { AgentId = "lead", WorkspaceId = "ws", EventTypePattern = "task.*",
            BoundTaskId = _task, CursorSequence = 17, CoalesceWindowMs = 350 };
        await store.AddAsync(sub, default);
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        var all = await store.ReadAsync("ws", "lead", default);
        Assert.HasCount(2, all);
        Assert.IsTrue(all[0] is { SubscriptionId: "old", BoundTaskId: null, CursorSequence: 0, CoalesceWindowMs: 5000 });
        Assert.AreEqual(sub, all[1]);
        var tool = new EventSubscriptionTool(store, NullLogger<EventSubscriptionTool>.Instance);
        Assert.IsEmpty(await tool.MatchSubscriptionsAsync(new() { Type = "task.completed", WorkspaceId = "ws", AgentId = "lead" }));
        await store.RemoveAsync(sub.SubscriptionId, "ws", "lead", default);
        Assert.HasCount(2, await store.ReadAsync("ws", "lead", default));
    }

    [TestMethod]
    public async Task Wake_FourChildren_OneTaskTurnAfterDeadline_CursorAndAcceptanceRollbackTogether()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var result = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "父卡" }, "user", null, default);
        var id = result.Task.TaskId;
        var store = new AgentSubscriptionStore(_factory);
        async Task<long> Cursor() => (await store.ReadAsync("ws", result.AgentId, default)).Single().CursorSequence;
        var start = await Cursor();
        var clock = new WakeClock(4999);
        using var worker = Worker(provider, clock);
        for (int i = 0; i < 4; i++)
        {
            await ChildAsync(id, "item-" + i, WorkspaceTaskStatus.Closed, "task.closed", i * 1500);
            Assert.AreEqual(5000L, await worker.ProcessOnceAsync(default));
        }
        await ChildAsync(_task, "unrelated", WorkspaceTaskStatus.Closed, "task.closed", 4500);
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual(0, await db.ChatExecutionCommands.CountAsync());
        Assert.AreEqual(start, await Cursor());
        clock.Now = 5000;
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_turn BEFORE INSERT ON chat_execution_commands BEGIN SELECT RAISE(ABORT,'reject_turn'); END;
            """);
        Assert.IsNotNull(await worker.ProcessOnceAsync(default));
        Assert.AreEqual(start, await Cursor());
        Assert.AreEqual(0, await db.AcceptanceBatches.CountAsync());
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_turn");
        using var replay = Worker(provider, clock);
        Assert.IsNull(await replay.ProcessOnceAsync(default));
        Assert.IsNull(await worker.ProcessOnceAsync(default));
        var cmd = await db.ChatExecutionCommands.SingleAsync();
        Assert.AreEqual(result.SessionId, cmd.SessionId);
        Assert.AreEqual(result.AgentId, cmd.AgentInstanceId);
        Assert.AreEqual("user", cmd.UserId);
        var content = (await db.ChatMessages.SingleAsync(m => m.MessageId == cmd.UserMessageId)).Content;
        var digest = JsonSerializer.Deserialize<JsonElement>(content.Split('\n').Last());
        Assert.AreEqual(4, digest.GetProperty("eventCount").GetInt32());
        Assert.AreEqual(id, digest.GetProperty("taskId").GetString());
        CollectionAssert.AreEqual(new[] { "item-0", "item-1", "item-2", "item-3" },
            digest.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("taskId").GetString()).ToArray());
        Assert.AreEqual((await db.EventOutbox.SingleAsync(e => e.BusinessRef == "item-3")).Sequence, await Cursor());
    }

    [TestMethod]
    public async Task Wake_NormalFlowAndPartialCompletionStaySilent_ClarificationAndEscalationWakeOnce()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var result = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "父卡" }, "user", null, default);
        var id = result.Task.TaskId;
        using var worker = Worker(provider, new WakeClock(12000));
        await ChildAsync(id, "ready", WorkspaceTaskStatus.Ready, "task.ready", 0);
        await ChildAsync(id, "repair", WorkspaceTaskStatus.Reserved, "gate.rejected", 50);
        await ChildAsync(id, "done", WorkspaceTaskStatus.Closed, "task.closed", 100);
        await ChildAsync(_task, "else", WorkspaceTaskStatus.Blocked, "gate.needs_human_choice", 101);
        await ChildAsync(id, "other-ws", WorkspaceTaskStatus.Blocked, "gate.needs_human_choice", 102, workspace: "other");
        Assert.IsNull(await worker.ProcessOnceAsync(default));
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual(0, await db.ChatExecutionCommands.CountAsync());
        var sub = (await new AgentSubscriptionStore(_factory).ReadAsync("ws", result.AgentId, default)).Single();
        Assert.AreEqual((await db.EventOutbox.SingleAsync(e => e.BusinessRef == "done")).Sequence, sub.CursorSequence);
        await ChildAsync(id, "question", WorkspaceTaskStatus.Blocked, "task.blocked", 6000, "needs_input");
        await ChildAsync(id, "attention", WorkspaceTaskStatus.Blocked, "gate.needs_human_choice", 6300);
        Assert.IsNull(await worker.ProcessOnceAsync(default));
        Assert.AreEqual(1, await db.ChatExecutionCommands.CountAsync());
        var message = (await db.ChatMessages.SingleAsync()).Content;
        StringAssert.Contains(message, "needs_input");
        StringAssert.Contains(message, "gate.needs_human_choice");
    }

    [TestMethod]
    public async Task Wake_BackgroundWorkerReplaysAndWaitsForNextCommit()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var result = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "父卡" }, "user", null, default);
        var id = result.Task.TaskId;
        var accepted = provider.GetRequiredService<ICommittedEventSignal>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ChildAsync(id, "before", WorkspaceTaskStatus.Blocked, "task.blocked", 0, "needs_input");
        await _commits.WaitForOwnersAsync(timeout.Token); // Discard the hint to simulate downtime.
        using var worker = Worker(provider, TimeProvider.System);
        var replay = accepted.WaitForChangeAsync(result.SessionId, 0, timeout.Token);
        await worker.StartAsync(timeout.Token);
        try
        {
            await replay;
            timeout.Token.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await ChildAsync(id, "after", WorkspaceTaskStatus.Blocked, "gate.needs_human_choice", now - 4700);
            await accepted.WaitForChangeAsync(result.SessionId, 1, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
        }
        finally { await worker.StopAsync(default); }
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual(2, await db.ChatExecutionCommands.CountAsync(c => c.SessionId == result.SessionId));
    }

    [TestMethod]
    public async Task Wake_AssignmentReleasedDuringWindow_NoStaleTurn()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var result = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "父卡" }, "user", null, default);
        var clock = new WakeClock(0);
        using var worker = Worker(provider, clock);
        await ChildAsync(result.Task.TaskId, "attention", WorkspaceTaskStatus.Blocked, "gate.needs_human_choice", 0);
        Assert.AreEqual(5000L, await worker.ProcessOnceAsync(default));
        await f.Commands.StopAsync("ws", result.Task.TaskId, result.Task.Version, "user", default);
        clock.Now = 5000;
        Assert.IsNull(await worker.ProcessOnceAsync(default));
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual(0, await db.ChatExecutionCommands.CountAsync());
    }
}
