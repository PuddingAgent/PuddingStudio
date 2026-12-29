using System.Data.Common;
using Microsoft.Data.Sqlite;
using PuddingScheduling;

namespace PuddingSchedulingTests;

[TestClass]
[TestCategory("Component.PuddingScheduling")]
[TestCategory("Domain.Governance")]
public sealed class SqliteScheduleStoreTests
{
    private static readonly DateTimeOffset Due = new(2026, 11, 18, 0, 0, 0, TimeSpan.Zero);
    private SqliteConnection _database = null!;
    private SqliteScheduleStore _store = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        var settings = new SqliteConnectionStringBuilder
        {
            DataSource = $"schedule-{Guid.NewGuid():N}",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
            DefaultTimeout = 5,
        };
        _database = new SqliteConnection(settings.ToString());
        await _database.OpenAsync();
        await SqliteScheduleStore.EnsureSchemaAsync(_database, CancellationToken.None);
        await using var command = _database.CreateCommand();
        command.CommandText = "CREATE TABLE test_tasks (id TEXT NOT NULL PRIMARY KEY);";
        await command.ExecuteNonQueryAsync();
        _store = new SqliteScheduleStore(_database, WriteTaskAsync);
    }

    [TestCleanup]
    public async Task CleanupAsync() => await _database.DisposeAsync();

    [TestMethod]
    public async Task SyncDefinitionAsync_PreservesCursorOnRestartAndFencesOldPlansAfterAnEdit()
    {
        var schedule = Schedule(next: Due);
        await _store.SyncDefinitionAsync(schedule, CancellationToken.None);
        await _store.SyncDefinitionAsync(schedule with { NextRunAtUtc = Due.AddDays(3) }, CancellationToken.None);
        Assert.AreEqual(schedule, (await _store.ListDueAsync(Due, 1, CancellationToken.None)).Single());

        var edited = schedule with { PayloadJson = "{\"workspaceId\":\"ops\"}", NextRunAtUtc = Due.AddDays(1) };
        await _store.SyncDefinitionAsync(edited, CancellationToken.None);

        var current = (await _store.ListDueAsync(Due.AddDays(1), 1, CancellationToken.None)).Single();
        Assert.AreEqual(edited with { Revision = 1 }, current);
        Assert.AreEqual(new ScheduleTickWrite(false, 0, 0),
            await _store.TryApplyTickAsync(schedule, Plan(schedule, Due), Due, CancellationToken.None));
    }

    [TestMethod]
    public async Task RebindingConfiguredSchedule_DoesNotMovePriorRunsOrLastFireToNewWorkspace()
    {
        var schedule = Schedule(Due) with { WorkspaceId = "ops" };
        await _store.SyncDefinitionAsync(schedule, default);
        await _store.TryApplyTickAsync(schedule, Plan(schedule, Due), Due, default);
        var original = (await _store.ListAsync("ops", schedule.Id, default)).Single();
        Assert.IsNotNull(original.Latest?.TaskId);

        await _store.SyncDefinitionAsync(schedule with { WorkspaceId = "other", NextRunAtUtc = Due.AddDays(1) }, default);
        await SqliteScheduleStore.EnsureSchemaAsync(_database, default);
        var moved = (await _store.ListAsync("other", schedule.Id, default)).Single();
        Assert.IsNull(moved.Latest);
        Assert.IsNull(moved.Schedule.LastRunAtUtc);
        Assert.IsNull(moved.Schedule.LastFireTimeUtc);
        Assert.AreEqual(0, (await _store.RunsAsync("other", schedule.Id, 10, default)).Total);
        Assert.AreEqual(1L, await CountAsync("SELECT COUNT(*) FROM automation_runs"));
        await _store.SyncDefinitionAsync(schedule, default);
        var restored = (await _store.ListAsync("ops", schedule.Id, default)).Single();
        Assert.AreEqual(original.Latest, restored.Latest);
        Assert.AreEqual(original.Schedule.LastRunAtUtc, restored.Schedule.LastRunAtUtc);
        Assert.AreEqual(original.Schedule.LastFireTimeUtc, restored.Schedule.LastFireTimeUtc);
    }

    [TestMethod]
    public async Task ListDueAsync_UsesUtcFiltersAndReturnsOldestFirst()
    {
        var old = Schedule(next: Due.AddDays(-1), payload: "{\"source\":\"test\"}");
        var today = Schedule(next: Due.ToOffset(TimeSpan.FromHours(8)));
        await _store.InsertAsync(today, CancellationToken.None);
        await _store.InsertAsync(old, CancellationToken.None);
        await _store.InsertAsync(Schedule(next: Due.AddDays(-2)) with { IsEnabled = false }, CancellationToken.None);
        await _store.InsertAsync(Schedule(next: Due.AddDays(1)), CancellationToken.None);
        await _store.InsertAsync(Schedule(next: Due) with { NextRunAtUtc = null }, CancellationToken.None);

        var found = await _store.ListDueAsync(Due, 10, CancellationToken.None);
        var first = await _store.ListDueAsync(Due, 1, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { old, today }, found.ToArray());
        Assert.AreEqual(TimeSpan.Zero, found[1].NextRunAtUtc!.Value.Offset);
        CollectionAssert.AreEqual(new[] { old }, first.ToArray());
    }

    [TestMethod]
    public async Task TryApplyTickAsync_ConsumesCanonicalKeyAndLinksOnlyOneTask()
    {
        var schedule = Schedule(next: Due);
        await _store.InsertAsync(schedule, CancellationToken.None);
        var plan = new TickPlan([Due, Due.ToOffset(TimeSpan.FromHours(8)).AddSeconds(10)], Due.AddDays(1), 0);

        var result = await _store.TryApplyTickAsync(schedule, plan, Due.AddSeconds(20), CancellationToken.None);

        Assert.AreEqual(new ScheduleTickWrite(true, 1, 1), result);
        Assert.AreEqual(1L, await CountAsync("SELECT COUNT(*) FROM automation_runs"));
        Assert.AreEqual(1L, await CountAsync("SELECT COUNT(*) FROM automation_runs JOIN test_tasks ON task_id = test_tasks.id"));
        var updated = (await _store.ListDueAsync(Due.AddDays(1), 1, CancellationToken.None)).Single();
        Assert.AreEqual(Due.AddDays(1), updated.NextRunAtUtc);
        Assert.AreEqual(Due.AddSeconds(20), updated.LastRunAtUtc);
        Assert.AreEqual(Due, updated.LastFireTimeUtc);
        Assert.AreEqual(1, updated.Revision);
    }

    [TestMethod]
    public async Task TryApplyTickAsync_FailedTaskWriteRollsBackCursorAndFiring()
    {
        var schedule = Schedule(next: Due);
        await _store.InsertAsync(schedule, CancellationToken.None);
        var plan = Plan(schedule, Due);
        var failingStore = new SqliteScheduleStore(_database, async (record, key, transaction, ct) =>
        {
            await WriteTaskAsync(record, key, transaction, ct);
            throw new InvalidOperationException("injected failure after writing the task");
        });

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => failingStore.TryApplyTickAsync(schedule, plan, Due, CancellationToken.None));

        Assert.AreEqual(0L, await CountAsync("SELECT COUNT(*) FROM automation_runs"));
        Assert.AreEqual(0L, await CountAsync("SELECT COUNT(*) FROM test_tasks"));
        Assert.AreEqual(schedule, (await _store.ListDueAsync(Due, 1, CancellationToken.None)).Single());
        Assert.AreEqual(new ScheduleTickWrite(true, 1, 0),
            await _store.TryApplyTickAsync(schedule, plan, Due, CancellationToken.None));
    }

    [TestMethod]
    public async Task TryApplyTickAsync_ConcurrentSnapshotsWriteOnlyOneTask()
    {
        var schedule = Schedule(next: Due);
        await _store.InsertAsync(schedule, CancellationToken.None);
        await using var secondConnection = new SqliteConnection(_database.ConnectionString);
        await secondConnection.OpenAsync();
        var secondStore = new SqliteScheduleStore(secondConnection, WriteTaskAsync);
        var plan = Plan(schedule, Due);

        var results = await Task.WhenAll(
            Task.Run(() => _store.TryApplyTickAsync(schedule, plan, Due, CancellationToken.None)),
            Task.Run(() => secondStore.TryApplyTickAsync(schedule, plan, Due, CancellationToken.None)));

        Assert.AreEqual(1, results.Count(result => result.Applied));
        Assert.AreEqual(1, results.Sum(result => result.Created));
        Assert.AreEqual(1L, await CountAsync("SELECT COUNT(*) FROM test_tasks"));
        Assert.AreEqual(1L, await CountAsync("SELECT COUNT(*) FROM automation_runs"));
    }

    [TestMethod]
    public async Task TryApplyTickAsync_RejectsStaleRevisionEvenIfTheCursorIsIdentical()
    {
        var previous = Schedule(next: Due);
        var edited = previous with { Revision = 1 };
        await _store.InsertAsync(edited, CancellationToken.None);

        var result = await _store.TryApplyTickAsync(previous, Plan(previous, Due), Due, CancellationToken.None);

        Assert.AreEqual(new ScheduleTickWrite(false, 0, 0), result);
        Assert.AreEqual(edited, (await _store.ListDueAsync(Due, 1, CancellationToken.None)).Single());
        Assert.AreEqual(0L, await CountAsync("SELECT COUNT(*) FROM test_tasks"));
    }

    [TestMethod]
    public async Task TryApplyTickAsync_SkipAdvancesWithoutChangingTheLastFire()
    {
        var schedule = Schedule(next: Due) with { LastRunAtUtc = Due.AddDays(-1), LastFireTimeUtc = Due.AddDays(-1) };
        await _store.InsertAsync(schedule, CancellationToken.None);
        var now = Due.AddMinutes(1);

        var result = await _store.TryApplyTickAsync(schedule, Plan(schedule, now), now, CancellationToken.None);

        Assert.AreEqual(new ScheduleTickWrite(true, 0, 0), result);
        Assert.AreEqual(0L, await CountAsync("SELECT COUNT(*) FROM automation_runs"));
        var updated = (await _store.ListDueAsync(Due.AddDays(1), 1, CancellationToken.None)).Single();
        Assert.AreEqual(schedule.LastFireTimeUtc, updated.LastFireTimeUtc);
        Assert.AreEqual(schedule.LastRunAtUtc, updated.LastRunAtUtc);
        Assert.AreEqual(Due.AddDays(1), updated.NextRunAtUtc);
    }

    [TestMethod]
    public async Task Upgrade_PreservesOldDefinitionsAndFireKeysOnRepeatedInitialization()
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE automation_schedules (id TEXT PRIMARY KEY, name TEXT, cron_expression TEXT,
                time_zone_id TEXT, handler TEXT, payload_json TEXT, catch_up_policy INTEGER, is_enabled INTEGER,
                next_run_at_utc TEXT, last_run_at_utc TEXT, last_fire_time_utc TEXT, revision INTEGER);
            CREATE TABLE automation_runs (id TEXT PRIMARY KEY, schedule_id TEXT, scheduled_fire_time_utc TEXT,
                task_id TEXT, started_at_utc TEXT, status INTEGER, error TEXT,
                CONSTRAINT ux_automation_runs_fire UNIQUE(schedule_id, scheduled_fire_time_utc));
            INSERT INTO automation_schedules VALUES ($id, 'Pilot', '0 0 * * *', 'UTC', 'inspect_house',
                NULL, 0, 1, $due, NULL, NULL, 7);
            INSERT INTO automation_runs VALUES ($run, $id, $due, 'old', $due, 0, NULL);
            """;
        var id = Guid.NewGuid();
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$run", Guid.NewGuid().ToString());
        cmd.Parameters.AddWithValue("$due", Due.UtcDateTime.ToString("O"));
        await cmd.ExecuteNonQueryAsync();
        await SqliteScheduleStore.EnsureSchemaAsync(db, default);
        await SqliteScheduleStore.EnsureSchemaAsync(db, default);
        cmd.CommandText = """
            SELECT name FROM pragma_index_list('automation_runs')
            WHERE name = 'ux_automation_runs_fire' AND "unique" = 1
            """;
        Assert.AreEqual(ScheduleStoreSchema.FireUniquenessIndexName, await cmd.ExecuteScalarAsync());
        var store = new SqliteScheduleStore(db, WriteTaskAsync);
        var row = (await store.ListAsync("default", id, default)).Single();
        Assert.AreEqual(7, row.Schedule.Revision);
        Assert.AreEqual(ConcurrencyPolicy.Forbid, row.Schedule.Concurrency);
        Assert.AreEqual("old", row.Latest!.TaskId);
        Assert.AreEqual(1, (await store.TryApplyTickAsync(row.Schedule, Plan(row.Schedule, Due), Due, default)).AlreadyRecorded);
        Assert.AreEqual(ScheduleTriggerMode.Scheduled, (await store.RunsAsync("default", id, 1, default)).Items.Single().TriggerMode);
    }

    [TestMethod]
    public async Task ManualFire_DoesNotConsumeScheduledMinuteOrRevision()
    {
        var schedule = Schedule(Due) with { WorkspaceId = "ops" };
        await _store.InsertAsync(schedule, default);
        await _store.TriggerAsync(schedule, Due, false, default);
        await _store.TriggerAsync(schedule, Due, false, default);
        var current = (await _store.ListDueAsync(Due, 1, default)).Single();
        Assert.AreEqual(schedule with { LastRunAtUtc = Due }, current);
        Assert.AreEqual(1, (await _store.TryApplyTickAsync(schedule, Plan(schedule, Due), Due, default)).Created);
        var page = await _store.RunsAsync("ops", schedule.Id, 2, default);
        Assert.AreEqual(3, page.Total);
        Assert.HasCount(2, page.Items);
        Assert.AreEqual(ScheduleTriggerMode.Scheduled, page.Items[0].TriggerMode);
        Assert.AreEqual(ScheduleTriggerMode.Manual, page.Items[1].TriggerMode);
        var tail = await _store.RunsAsync("ops", schedule.Id, 2, default, offset: 2);
        Assert.AreEqual(3, tail.Total);
        Assert.AreNotEqual(page.Items[1].RunId, tail.Items.Single().RunId);
        var empty = await _store.RunsAsync("ops", schedule.Id, 2, default, offset: 3);
        Assert.AreEqual(3, empty.Total);
        Assert.IsEmpty(empty.Items);
        Assert.AreEqual(0, (await _store.RunsAsync("other", schedule.Id, 1, default)).Total);
    }

    [TestMethod]
    public async Task WorkspaceSave_QuotaAndRevisionAreScopedAndAtomic()
    {
        var row = Schedule(Due) with { Description = "test", CreatedBy = "owner", CreatedAtUtc = Due };
        Assert.AreEqual(ScheduleSaveResult.Saved, await _store.SaveAsync(row, true, 1, default));
        Assert.AreEqual(ScheduleSaveResult.QuotaExceeded, await _store.SaveAsync(Schedule(Due), true, 1, default));
        Assert.AreEqual(ScheduleSaveResult.Saved, await _store.SaveAsync(Schedule(Due) with { WorkspaceId = "other" }, true, 1, default));
        Assert.AreEqual(row, (await _store.ListAsync("default", null, default)).Single().Schedule);
        Assert.AreEqual(ScheduleSaveResult.Saved, await _store.SaveAsync(row with { Name = "edit" }, false, 1, default));
        Assert.AreEqual(ScheduleSaveResult.Conflict, await _store.SaveAsync(row, false, 1, default));
        Assert.IsNull(await _store.TriggerAsync(row, Due, false, default));
        Assert.IsFalse(await _store.DeleteAsync("other", row.Id, default));
    }

    [TestMethod]
    [DataRow("0,30,31 * * * *", 1)]
    [DataRow("0,58 0,23 * * *", 2)]
    [DataRow("*/5 * * * *", 5)]
    [DataRow("0 0 * * 1", 10080)]
    public void MinimumInterval_IncludesClustersAndMidnight(string cron, int expected) =>
        Assert.AreEqual(expected, CronExpression.Parse(cron).MinimumIntervalMinutes(TimeZoneInfo.Utc, Due));

    private static AutomationScheduleRecord Schedule(DateTimeOffset next, string? payload = null) => new(
        Guid.NewGuid(), "Daily inspection", "0 0 * * *", TimeZoneInfo.Utc.Id, "inspect_house", payload,
        CatchUpPolicy.Skip, true, next, null, null);

    private static TickPlan Plan(AutomationScheduleRecord schedule, DateTimeOffset now) =>
        ScheduleTickPlanner.Plan(CronExpression.Parse(schedule.CronExpression), TimeZoneInfo.Utc, schedule.ToState(), now);

    private static async Task<string> WriteTaskAsync(
        AutomationScheduleRecord schedule,
        ScheduleFireKey key,
        DbTransaction transaction,
        CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO test_tasks (id) VALUES ($id);";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "$id";
        parameter.Value = id;
        command.Parameters.Add(parameter);
        await command.ExecuteNonQueryAsync(ct);
        return id;
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var command = _database.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
