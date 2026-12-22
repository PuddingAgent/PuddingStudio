using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingChatScope;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskCrewAgentServiceTests
{
    [TestMethod]
    public async Task TerminalCommit_OnlyNotifiesAfterCommit_AndNeverOnRollback()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var hint = _commits.WaitForCrewAsync(timeout.Token).AsTask();
        await using var db = _factory.CreateDbContext();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var current = await db.WorkspaceTasks.SingleAsync();
            current.Status = WorkspaceTaskStatus.Closed;
            db.TaskEvents.Add(new() { WorkspaceId = "ws", TaskId = _task, EventId = "rolled-back",
                EventType = TaskEventType.TaskClosed, Sequence = 2, CreatedAtUtc = DateTimeOffset.UtcNow });
            await db.SaveTaskChangesAsync("user", default);
            Assert.IsFalse(hint.IsCompleted);
            await tx.RollbackAsync();
        }
        Assert.IsFalse(hint.IsCompleted);
        var commands = new TaskCommandService(new SqliteWorkspaceTaskStore(_factory), _factory);
        await commands.ApplyCommandAsync("ws", _task, TaskCommand.Cancel, 1, updatedBy: "user");
        Assert.IsTrue(await hint);
    }

    [TestMethod]
    public async Task TerminalWorker_CloseDrainsBothWorkersAndReleasesCleanWorktreePreservingHistory()
    {
        var id = await FirstWorker();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await _commits.WaitForCrewAsync(timeout.Token); // Spawn also covers a late manifest racing closure.
        Git("init", "-q");
        Git("-c", "user.name=test", "-c", "user.email=test@example.org", "commit", "--allow-empty", "-m", "base");
        var lease = await _trees.AcquireAsync("ws", id, new()
        {
            WorkspaceRoot = _root, PipelineStorageRoot = _root, RunId = "run", NodeId = "worker"
        }, default);
        var key = new ScopedSessionKey("ws", "user", SessionScope.TaskBound, id, _task);
        await using var db = _factory.CreateDbContext();
        db.ChatMessages.Add(new() { WorkspaceId = "ws", AgentInstanceId = id, SessionId = key.TaskSessionId(),
            MessageId = "msg", Content = "history" });
        db.ChatExecutionCommands.Add(new() { WorkspaceId = "ws", AgentInstanceId = id, CommandId = "command",
            TurnId = "turn", RunId = "run", SessionId = key.TaskSessionId(), Status = "running" });
        await db.SaveChangesAsync();
        var cancelled = false;
        _controls.Cancel = async command =>
        {
            await using var drain = _factory.CreateDbContext();
            cancelled = command.Kind == ControlMessageKind.CancelRequested && Directory.Exists(lease.WorkingDirectoryPath)
                && (await _service.ReadCallerAsync("ws", id, default))!.ReclaimedAtUtc == null;
            await drain.ChatExecutionCommands.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "cancelled"));
        };
        using var worker = new TaskCrewReclaimer(_factory, _service, NullLogger<TaskCrewReclaimer>.Instance, _commits);
        await worker.StartAsync(timeout.Token);
        try
        {
            var commands = new TaskCommandService(new SqliteWorkspaceTaskStore(_factory), _factory);
            await commands.ApplyCommandAsync("ws", _task, TaskCommand.Close, 1, updatedBy: "user", reason: "已签收");
            while (await db.EventOutbox.CountAsync(e => e.Kind == "agent.reclaimed", timeout.Token) < 2)
                await _commits.WaitForOwnersAsync(timeout.Token);
        }
        finally { await worker.StopAsync(default); }
        Assert.IsTrue(cancelled);
        Assert.IsFalse(Directory.Exists(lease.WorkingDirectoryPath));
        Assert.IsEmpty(await _service.ListAsync("ws", _task, false, default));
        Assert.HasCount(2, await _service.ListAsync("ws", _task, true, default));
        var agent = (await _files.FindChatAgentAsync("ws", id, default))!.Identity;
        Assert.IsTrue(agent.Allows(key, ChatGrant.Read, ChatOperation.History));
        Assert.IsFalse(agent.Allows(key, ChatGrant.Write, ChatOperation.Submit));
        Assert.AreEqual("history", (await db.ChatMessages.SingleAsync()).Content);
        Assert.IsFalse(await worker.ProcessOnceAsync(default));
        Assert.AreEqual(2, await db.EventOutbox.CountAsync(e => e.Kind == "agent.reclaimed"));
    }

    [TestMethod]
    public async Task TerminalWorker_FailedDrainNeedsRetryAndUnrelatedCrewStaysActive()
    {
        var id = await FirstWorker();
        var store = new SqliteWorkspaceTaskStore(_factory);
        var other = await store.CreateTaskAsync(new() { WorkspaceId = "ws", Title = "其他单据" });
        await Call(Spawn with { BoundTaskId = other.TaskId, OperationId = "other" });
        await using var db = _factory.CreateDbContext();
        await db.WorkspaceTasks.Where(t => t.TaskId == _task)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkspaceTaskStatus.Failed));
        db.ChatExecutionCommands.Add(new() { WorkspaceId = "ws", AgentInstanceId = id, CommandId = "failed",
            TurnId = "turn", SessionId = "task", Status = "running" });
        await db.SaveChangesAsync();
        _controls.Cancel = _ => throw new InvalidOperationException("stop unconfirmed");
        using var worker = new TaskCrewReclaimer(_factory, _service, NullLogger<TaskCrewReclaimer>.Instance, _commits);
        Assert.IsTrue(await worker.ProcessOnceAsync(default));
        Assert.IsNull((await _service.ReadCallerAsync("ws", id, default))!.ReclaimedAtUtc);
        await db.ChatExecutionCommands.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "cancelled"));
        Assert.IsFalse(await worker.ProcessOnceAsync(default));
        Assert.IsEmpty(await _service.ListAsync("ws", _task, false, default));
        Assert.HasCount(2, await _service.ListAsync("ws", other.TaskId, false, default));
    }
}
