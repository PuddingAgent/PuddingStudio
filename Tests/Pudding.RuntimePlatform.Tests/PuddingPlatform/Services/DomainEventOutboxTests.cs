using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingPlatform")]
public sealed class DomainEventOutboxTests
{
    private sealed class Probe : IOutboxCommitSignal
    {
        public int Count { get; private set; }
        public void Notify() => Count++;
        public ValueTask WaitAsync(CancellationToken ct, bool plugin = false) => throw new NotSupportedException();
    }

    [TestMethod]
    public async Task UnitOfWork_CommitSignalsOnceAndRollbackNeverSignals()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var factory = new PlatformDbContextFactory(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(connection).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        var probe = new Probe();
        var work = new EventOutboxUnitOfWork(factory, probe);
        async Task<int> WriteAsync(bool fail) => await work.ExecuteAsync<int>(async (_, view, ct) =>
        {
            await view.AppendAsync(new("id", "ws", "test", 1, "ws", "ref", "hash", "host", DateTimeOffset.UtcNow), ct);
            Assert.AreEqual(0, probe.Count);
            return fail ? throw new IOException() : 1;
        });
        await Assert.ThrowsExactlyAsync<IOException>(() => WriteAsync(true));
        Assert.AreEqual(0, probe.Count);
        await WriteAsync(false);
        Assert.AreEqual(1, probe.Count);
    }

    [TestMethod]
    public async Task TaskReady_OutboxFailureRollsBackStateAndLedger()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var signal = new Probe();
        var factory = new PlatformDbContextFactory(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(connection).Options, signal);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var store = new SqliteWorkspaceTaskStore(factory, signal);
        var task = await store.CreateTaskAsync(new() { WorkspaceId = "ws", Title = "fix", CreatedBy = "author" });
        var commands = new TaskCommandService(store, factory);
        Task<WorkspaceTask> Ready() => commands.PatchAsync("ws", task.TaskId, 1, null, null, null, null, null,
            null, null, null, null, WorkspaceTaskStatus.Ready, "operator");
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_ready BEFORE INSERT ON event_outbox WHEN NEW.kind='task.ready'
            BEGIN SELECT RAISE(ABORT, 'reject_ready'); END;
            """);
        var error = await Assert.ThrowsExactlyAsync<SqliteException>(Ready);
        StringAssert.Contains(error.Message, "reject_ready");
        Assert.AreEqual(WorkspaceTaskStatus.Backlog, (await db.WorkspaceTasks.AsNoTracking().SingleAsync()).Status);
        Assert.AreEqual(1, await db.TaskEvents.CountAsync());
        Assert.AreEqual("task.created", (await db.EventOutbox.SingleAsync()).Kind);
        Assert.AreEqual(1, signal.Count);

        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_ready");
        await Ready();
        Assert.AreEqual(2, signal.Count);
        var row = await db.EventOutbox.SingleAsync(e => e.Kind == "task.ready");
        var ledger = await db.TaskEvents.SingleAsync(e => e.EventType == TaskEventType.TaskReady);
        Assert.AreEqual("task:" + ledger.EventId, row.EventId);
        Assert.AreEqual($"task/{task.TaskId}/v2", row.PayloadRef);
        Assert.AreEqual("operator", row.Producer);
        Assert.AreEqual(2L, row.Sequence);
        Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(row.PayloadJson!))), row.PayloadHash);
        using var json = JsonDocument.Parse(row.PayloadJson!);
        Assert.AreEqual("operator", json.RootElement.GetProperty("actorId").GetString());
        Assert.AreEqual("Ready", json.RootElement.GetProperty("attributes").GetProperty("status").GetString());
    }

    [TestMethod]
    public async Task LegacySchema_MigratesTwicePreservesRowsAndRequiresLiveTransaction()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE event_outbox(event_id TEXT PRIMARY KEY,stream_id TEXT,sequence INTEGER);
            INSERT INTO event_outbox VALUES('legacy','ws',2);
            """);
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        Assert.AreEqual(1, await db.EventOutbox.CountAsync(e => e.EventId == "legacy" && e.PayloadJson == null && e.TriggerDepth == 0));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => DomainEventOutboxWriter.AppendAsync(db,
            new("event", "ws", "task.ready", "task/id/v1", "agent", "writer", "id", new(), DateTimeOffset.UtcNow), default));
    }

    [TestMethod]
    public async Task GateQueue_IsVisibleInsideTransactionAndVanishesOnRollback()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        db.WorkspaceTasks.Add(new() { WorkspaceId = "ws", TaskId = "id", Title = "fix", Status = WorkspaceTaskStatus.Ready });
        await db.SaveChangesAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        var task = await db.WorkspaceTasks.SingleAsync();
        await TaskGateStore.QueueAsync(db, task, "alice", "post", new { }, ["check"], default);
        Assert.AreEqual("gate.queued", (await db.EventOutbox.AsNoTracking().SingleAsync()).Kind);
        await tx.RollbackAsync();
        Assert.IsNull((await db.WorkspaceTasks.AsNoTracking().SingleAsync()).CurrentGateRunId);
        Assert.AreEqual(0, await db.EventOutbox.CountAsync());
    }
}
