using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingChatScope;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Execution;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskCrewAgentServiceTests
{
    [TestMethod]
    [DataRow("expired", "turn.cancelled")]
    [DataRow("stopped", "turn.cancelled")]
    [DataRow("failed", "turn.failed")]
    [DataRow("completed", "turn.completed")]
    [DataRow("acquire", "turn.cancelled")]
    [DataRow("release", "turn.failed")]
    [DataRow("live", null)]
    [DataRow("retry", null)]
    [DataRow("waiting_child", null)]
    [DataRow("pending", null)]
    public async Task TaskChat_InterruptedTurnIsClosedOnceWithoutInterruptingLiveWork(string scenario, string? expected)
    {
        var id = await FirstWorker();
        var session = new ScopedSessionKey("ws", "user", SessionScope.TaskBound, id, _task).TaskSessionId();
        var now = DateTimeOffset.UtcNow;
        var due = now.AddMinutes(scenario is "live" or "release" ? 2 : -1);
        await using var provider = new ServiceCollection().AddScoped(_ => _factory.CreateDbContext()).BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var events = new CommittedEventSignal();
        var store = new ConversationEventStore(scopes, events, NullLogger<ConversationEventStore>.Instance,
                PuddingPlatform.Services.Mobile.ApprovalGrants.ProjectAsync);
        var projector = new ConversationProjector(scopes, _factory, store,
            new(scopes, NullLogger<ChatTranscriptWriter>.Instance),
            new(NullLogger<ConversationReadModelProjectionStore>.Instance), NullLogger<ConversationProjector>.Instance);
        var query = new ConversationOpenQueryService(_factory, NullLogger<ConversationOpenQueryService>.Instance);
        using var worker = new TaskCrewReclaimer(_factory, _service, NullLogger<TaskCrewReclaimer>.Instance,
            _commits, events, projector);
        await using var db = _factory.CreateDbContext();
        var state = scenario is "failed" or "waiting_child" or "pending" ? scenario : "running";
        db.ChatExecutionCommands.Add(new() { WorkspaceId = "ws", SessionId = session, AgentInstanceId = id,
            CommandId = "cmd", TurnId = "turn", MessageId = "answer", Status = state, LeaseOwner = "worker" });
        db.ConversationTurns.Add(new() { WorkspaceId = "ws", ConversationId = session, CommandId = "cmd",
            TurnId = "turn", Status = "running" });
        if (scenario == "stopped")
        {
            var task = await db.WorkspaceTasks.SingleAsync();
            task.Status = WorkspaceTaskStatus.Blocked;
            task.BlockerKind = "execution_stopped";
        }
        else
            db.ExecutionRuns.Add(new() { RunId = "run", WorkerId = "worker", CommandId = "cmd", TurnId = "turn",
                ConversationId = session, Attempt = 1, Status = state, LeaseUntil = due.ToUnixTimeMilliseconds(),
                CompletedAt = scenario == "failed" ? now.ToUnixTimeMilliseconds() : null });
        if (scenario == "retry")
            db.ExecutionRuns.Add(new() { RunId = "new-run", WorkerId = "next", CommandId = "cmd", TurnId = "turn",
                ConversationId = session, Attempt = 2, Status = "running", LeaseUntil = now.AddMinutes(1).ToUnixTimeMilliseconds() });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        NewConversationEvent Frame(string type) => new(Guid.NewGuid().ToString("N"), type, 1, "ws", "turn",
            "cmd", "run", "answer", session, "turn", null, JsonSerializer.SerializeToElement(new { delta = "已有内容" }));
        await store.AppendAsync(session, 0, [Frame("turn.started"), Frame("message.content.appended")],
            EventWriteCondition.ForRun("run", 1), default);
        Assert.IsNull((await projector.ProjectAsync(session)).Error);
        Assert.IsNotNull((await query.OpenAsync(session)).ActiveTurn);
        var leases = new SqliteExecutionLeaseStore(scopes, NullLogger<SqliteExecutionLeaseStore>.Instance, events);
        if (scenario == "completed")
            await store.AppendAsync(session, 2, [Frame("turn.completed")], EventWriteCondition.ForRun("run", 1), default);
        if (scenario is "acquire" or "retry")
            Assert.IsNull(await leases.TryAcquireAsync("next", TimeSpan.FromMinutes(1), default));
        if (scenario == "release")
            await leases.ReleaseAsync(new("cmd", "worker", "ws", session, "turn", "run",
                (await db.ExecutionRuns.SingleAsync()).FencingToken, due) { TraceId = null }, RunStatus.Failed, default);
        if (scenario is "acquire" or "release")
            Assert.AreEqual(3L, (await db.ConversationHeads.SingleAsync()).HeadSequence);

        Assert.IsFalse(await worker.ProcessOnceAsync(default));
        Assert.IsFalse(await worker.ProcessOnceAsync(default));
        var snapshot = await query.OpenAsync(session);
        var terminals = await db.ConversationEvents.Where(e => e.Sequence > 2).ToListAsync();
        if (expected == null)
        {
            Assert.IsEmpty(terminals);
            Assert.IsNotNull(snapshot.ActiveTurn);
            Assert.AreEqual(state, (await db.ChatExecutionCommands.SingleAsync()).Status);
            return;
        }
        Assert.IsNull(snapshot.ActiveTurn);
        Assert.AreEqual(expected, terminals.Single().Type);
        if (scenario == "completed") return;
        Assert.AreEqual("execution_interrupted", JsonDocument.Parse(terminals.Single().Payload).RootElement.GetProperty("reason").GetString());
        Assert.AreEqual(3L, (await db.ChatExecutionCommands.SingleAsync()).TerminalSequence);
        Assert.AreEqual(3L, (await db.ConversationTurns.SingleAsync()).TerminalSequence);
        if (expected == "turn.cancelled") Assert.AreEqual("已有内容", snapshot.History.Items.Single().Preview);
    }
}
