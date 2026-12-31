using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Storage;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.StorageManagement;

namespace PuddingPlatformTests.Services.StorageManagement;

[TestClass]
public sealed class HistoryCleanupTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private PuddingDataPaths Paths => PuddingDataPaths.FromRoot(_root.FullName);

    [TestCleanup]
    public void Cleanup() => _root.Delete(recursive: true);

    private async Task<SqliteConnection> OpenAsync(string name)
    {
        Directory.CreateDirectory(Paths.DatabasesRoot);
        var connection = new SqliteConnection($"Data Source={Path.Combine(Paths.DatabasesRoot, name)};Pooling=False");
        await connection.OpenAsync();
        return connection;
    }

    [TestMethod]
    public async Task DeltaDelivery_ChecksWorkspaceSubscriptionsBeforeEachAppend()
    {
        await using var connection = await OpenAsync("pudding_platform.db");
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(connection).Options);
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        using var tx = connection.BeginTransaction();
        Task Append(long number, string type) => ConversationEventOutbox.AppendAsync(connection, tx,
            "session", number, $"msg-{number}", "w", type, 1, "{}", DateTimeOffset.UtcNow.ToString("O"),
            null, null, null, default);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO agent_event_subscriptions(id,workspace,agent,pattern,created)
                VALUES ('a','w','owner','task.*,gate.*',1),('b','elsewhere','viewer','*',1)
            """;
        cmd.ExecuteNonQuery();
        await Append(1, ConversationEventTypes.MessageContentAppended);
        await Append(2, ConversationEventTypes.MessageThinkingSummaryAppended);
        await Append(3, "message.completed");
        cmd.CommandText = "UPDATE agent_event_subscriptions SET pattern='task.*,message.*' WHERE id='a'";
        cmd.ExecuteNonQuery();
        await Append(4, ConversationEventTypes.MessageContentAppended);
        cmd.CommandText = """
            DELETE FROM agent_event_subscriptions;
            INSERT INTO event_subscriptions(subscription_id,plugin_id,generation,workspace_id,kinds,created_at)
                VALUES ('p','p',1,'w','[]','now')
            """;
        cmd.ExecuteNonQuery();
        await Append(5, ConversationEventTypes.MessageThinkingSummaryAppended);
        cmd.CommandText = "SELECT group_concat(sequence) FROM (SELECT sequence FROM event_outbox ORDER BY sequence)";
        Assert.AreEqual("1,2,3", cmd.ExecuteScalar());
        cmd.CommandText = "SELECT business_ref FROM event_outbox WHERE sequence=1";
        Assert.AreEqual("msg-3", cmd.ExecuteScalar());
    }

    [TestMethod]
    public async Task Outbox_UsesStrictLocalCursorFloorAndCutoff_PreservesHeadAndPendingDelivery()
    {
        await using var connection = await OpenAsync("pudding_platform.db");
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(connection).Options);
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE workspace_tasks(workspace_id,task_id,preferred_agent_id,active_assignment_id,status);
            CREATE TABLE task_assignment_attempts(attempt_id,workspace_id,task_id,agent_id,released_at_utc);
            INSERT INTO agent_event_subscriptions(id,workspace,agent,pattern,created,cursor_sequence,bound_task_id)
                VALUES ('released','w','former-owner','task.*,gate.*',1,0,'closed');
            INSERT INTO event_consumer_cursors VALUES ('trigger','w',9,0,0),('trigger','other',99,0,0);
            INSERT INTO event_subscriptions(subscription_id,plugin_id,generation,workspace_id,kinds,cursor_sequence,created_at)
                VALUES ('plugin','p',1,'w','[]',6,'now');
            INSERT INTO agent_event_subscriptions(id,workspace,agent,pattern,created,cursor_sequence)
                VALUES ('agent','w','viewer','*',1,5);
            INSERT INTO event_deliveries(delivery_id,subscription_id,event_id,event_sequence,envelope_json,attempt,claimed_at)
                VALUES ('d','plugin','2',2,'{}',0,'now');
            INSERT INTO event_outbox(event_id,stream_id,sequence,kind,schema_version,occurred_at,occurred_at_ms,
              workspace_id,payload_ref,payload_hash,producer)
            SELECT CAST(value AS TEXT), 'w', value, CASE WHEN value=3 THEN 'agent.spawned' ELSE 'm' END, 1, 'time',
                CASE WHEN value=4 THEN $now ELSE 0 END, 'w','ref','hash','prod'
              FROM json_each('[1,2,3,4,5,6,7,8,9]');
            INSERT INTO event_outbox(event_id,stream_id,sequence,kind,schema_version,occurred_at,occurred_at_ms,
              workspace_id,payload_ref,payload_hash,producer) VALUES ('h','other',1,'m',1,'time',0,'other','ref','hash','prod'),
              ('missing','none',1,'m',1,'time',0,'none','ref','hash','prod');
            """;
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
        var handler = new HistoryCleanupHandler(Paths, StorageAdminTargetIds.ConsumedOutbox);
        var cutoff = DateTimeOffset.UtcNow;
        Assert.AreEqual(1L, (await handler.EstimateAsync(cutoff, default)).CandidateCount);
        cmd.CommandText = "UPDATE agent_event_subscriptions SET cursor_sequence=1 WHERE id='agent'";
        cmd.ExecuteNonQuery();
        Assert.AreEqual(0L, (await handler.ExecuteRoundAsync(cutoff, default)).ProcessedCount);
        cmd.CommandText = "UPDATE agent_event_subscriptions SET cursor_sequence=9 WHERE id='agent'";
        cmd.ExecuteNonQuery();
        Assert.AreEqual(2L, (await handler.ExecuteRoundAsync(cutoff, default)).ProcessedCount);
        cmd.CommandText = "SELECT group_concat(sequence) FROM (SELECT sequence FROM event_outbox WHERE stream_id='w' ORDER BY sequence)";
        Assert.AreEqual("2,3,4,6,7,8,9", cmd.ExecuteScalar());
        cmd.CommandText = "SELECT count(*) FROM event_outbox WHERE stream_id<>'w'";
        Assert.AreEqual(2L, cmd.ExecuteScalar());
    }

    [TestMethod]
    public async Task HistoricalSnapshots_SweepRespectsSessionHeadAndActivity()
    {
        await using var connection = await OpenAsync("pudding_memory.db");
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE CompositionSnapshots(SessionId TEXT, CompositionVersion INTEGER, CreatedAtUtc INTEGER,
                PRIMARY KEY(SessionId,CompositionVersion));
            INSERT INTO CompositionSnapshots SELECT s.value,v.value,CASE WHEN s.value='old' THEN 0 ELSE $now END
                FROM json_each('["old","active","periodic:job"]') s, json_each('[1,2,3,4,5,6,7,8,9,10,15]') v;
            """;
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
        var handler = new HistoryCleanupHandler(Paths, StorageAdminTargetIds.CompositionHistory);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-14);
        Assert.AreEqual(21L, (await handler.ExecuteRoundAsync(cutoff, default)).ProcessedCount);
        Assert.AreEqual(0L, (await handler.EstimateAsync(cutoff, default)).CandidateCount);
        cmd.CommandText = "SELECT count(*) FROM CompositionSnapshots WHERE CompositionVersion=15";
        Assert.AreEqual(3L, cmd.ExecuteScalar());
    }
}
