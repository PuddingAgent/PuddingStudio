using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Storage;
using PuddingPlatform.Services;
using PuddingPlatform.Services.StorageManagement;

namespace PuddingPlatformTests.Services.StorageManagement;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class StorageAutomaticCleanupLoopTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pudding-retention-");
    private PuddingDataPaths Paths => PuddingDataPaths.FromRoot(_root.FullName);
    private string Config => Paths.SystemConfigFile("system.json");

    [TestInitialize]
    public void Initialize()
    {
        Directory.CreateDirectory(Paths.ConfigRoot);
        Directory.CreateDirectory(Paths.DatabasesRoot);
        File.WriteAllText(Config, """{"storageManagement":{"automaticCleanup":{"startupDelaySeconds":0}}}""");
    }

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    private StorageMaintenanceCoordinator CreateCoordinator(out StorageMaintenanceJobStore store)
    {
        store = new(Paths, NullLogger<StorageMaintenanceJobStore>.Instance);
        var handlers = HistoryCleanupHandler.Targets.Select(id => new HistoryCleanupHandler(Paths, id)).ToArray();
        var executor = new StorageCleanupExecutor(Paths, new RetentionArchiveWriter(Paths,
            NullLogger<RetentionArchiveWriter>.Instance), handlers, NullLogger<StorageCleanupExecutor>.Instance);
        return new(store, executor, handlers, Paths, NullLogger<StorageMaintenanceCoordinator>.Instance);
    }

    private StorageRetentionPolicyService Policy() => new(Paths, NullLogger<StorageRetentionPolicyService>.Instance);

    [TestMethod]
    public async Task DueAt_UsesFixedFirstDeadlineThenCompletionPlusInterval()
    {
        var policy = await Policy().GetEffectivePolicyAsync();
        var first = DateTimeOffset.UtcNow.AddMinutes(4);
        Assert.IsNull(policy.LastCompletedAtUtc);
        Assert.AreEqual(first, RetentionPruningService.DueAt(policy, first));
        var completed = first.AddMinutes(2);
        Assert.AreEqual(completed.AddHours(24),
            RetentionPruningService.DueAt(policy with { LastCompletedAtUtc = completed }, first));
    }

    [TestMethod]
    public async Task FirstDeadlineAcrossMultipleWakeups_ExecutesAndPersistsExactlyOneSweep()
    {
        File.WriteAllText(Config, """
            {"unrelated":"keep","storageManagement":{"automaticCleanup":{"startupDelaySeconds":0,"targets":{
              "diagnostics.runtime-activity":{"retentionDays":20},
              "diagnostics.telemetry-raw":{"enabled":true},
              "diagnostics.context-layer-raw":{"enabled":true},
              "diagnostics.logs.error":{"enabled":false}
            }}}}
            """);
        var dbPath = Path.Combine(Paths.DatabasesRoot, StorageDataClassCatalog.PlatformDatabaseFile);
        using var db = new SqliteConnection($"Data Source={dbPath};Pooling=false");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE runtime_activity(started_at_utc TEXT, metadata_json TEXT);
            INSERT INTO runtime_activity VALUES ($old, 'obsolete'), ($recent, 'details'), ($new, 'recent');
            CREATE TABLE telemetry_metric_events(occurred_at_utc TEXT, debug_json TEXT);
            INSERT INTO telemetry_metric_events VALUES ($old, 'debug');
            CREATE TABLE conversation_events(committed_at TEXT, payload TEXT);
            INSERT INTO conversation_events VALUES ($old, 'archive'), ($new, 'keep');
            CREATE TABLE ChatMessages(body TEXT);
            INSERT INTO ChatMessages VALUES ('protected');
            """;
        var now = DateTimeOffset.UtcNow;
        command.Parameters.AddWithValue("$old", now.AddDays(-40).ToString("O"));
        command.Parameters.AddWithValue("$recent", now.AddDays(-16).ToString("O"));
        command.Parameters.AddWithValue("$new", now.ToString("O"));
        command.ExecuteNonQuery();
        var logPath = Path.Combine(Paths.DataRoot, "logs", "system", "expired.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        File.WriteAllText(logPath, "expired");
        File.SetLastWriteTimeUtc(logPath, now.UtcDateTime.AddDays(-40));

        using var coordinator = CreateCoordinator(out var store);
        await coordinator.StartAsync(default);
        var options = new StorageAutomaticCleanupOptions
        {
            EvaluationInterval = TimeSpan.FromMilliseconds(20),
            FirstRunJitter = TimeSpan.FromMilliseconds(120),
        };
        using var scheduler = new RetentionPruningService(Policy(),
            new StorageAutomaticCleanupLoop(coordinator, NullLogger<StorageAutomaticCleanupLoop>.Instance),
            NullLogger<RetentionPruningService>.Instance, options);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var running = scheduler.RunLoopAsync(cts.Token);
        try
        {
            while ((await Policy().GetEffectivePolicyAsync(cts.Token)).LastCompletedAtUtc is null)
                await Task.Delay(20, cts.Token);
            await Task.Delay(100, cts.Token);
            var jobs = store.ListRecent();
            string[] expectedTargets =
            [
                StorageAdminTargetIds.DebugPayload, StorageAdminTargetIds.RuntimeActivity,
                StorageAdminTargetIds.LogsVerbose, StorageAdminTargetIds.Rollups,
                StorageAdminTargetIds.ConversationEventsEvidence, StorageAdminTargetIds.ConsumedOutbox,
                StorageAdminTargetIds.CompositionHistory,
            ];
            CollectionAssert.AreEquivalent(expectedTargets, jobs.Select(j => j.TargetIds.Single()).ToArray());
            foreach (var job in jobs.Where(j => HistoryCleanupHandler.Targets.Contains(j.TargetIds.Single())))
                Assert.IsEmpty(job.Warnings);
            Assert.IsTrue(jobs.All(j => j.Trigger == "automatic" && j.Status == StorageCleanupJobStatus.Completed));
            Assert.IsTrue(jobs.All(j => j.CreatedAtUtc >= now + options.FirstRunJitter));
            Assert.AreEqual(1L, jobs.Single(j => j.TargetIds.Contains(StorageAdminTargetIds.RuntimeActivity)).DeletedRows);
            // 两行过期运行活动元数据和一行遥测详情。
            Assert.AreEqual(3L, jobs.Single(j => j.TargetIds.Contains(StorageAdminTargetIds.DebugPayload)).ClearedRows);
            Assert.IsFalse(File.Exists(logPath));
            Assert.IsTrue(File.ReadAllText(Config).Contains("unrelated"));
            Assert.IsTrue(File.ReadAllText(Directory.GetFiles(Paths.RetentionArchiveRoot, "conversation_events.jsonl",
                SearchOption.AllDirectories).Single()).Contains("archive"));
            command.CommandText = "SELECT COUNT(*) FROM runtime_activity";
            Assert.AreEqual(2L, command.ExecuteScalar());
            command.CommandText = "SELECT COUNT(*) FROM runtime_activity WHERE started_at_utc=$recent AND metadata_json IS NULL";
            Assert.AreEqual(1L, command.ExecuteScalar());
            command.CommandText = "SELECT metadata_json FROM runtime_activity WHERE started_at_utc=$new";
            Assert.AreEqual("recent", command.ExecuteScalar());
            command.CommandText = "SELECT COUNT(*) FROM telemetry_metric_events WHERE debug_json IS NULL";
            Assert.AreEqual(1L, command.ExecuteScalar());
            command.CommandText = "SELECT payload FROM conversation_events";
            Assert.AreEqual("keep", command.ExecuteScalar());
            command.CommandText = "SELECT body FROM ChatMessages";
            Assert.AreEqual("protected", command.ExecuteScalar());
            var restored = new StorageMaintenanceJobStore(Paths, NullLogger<StorageMaintenanceJobStore>.Instance);
            await restored.LoadAsync();
            CollectionAssert.AreEquivalent(jobs.Select(j => j.JobId).ToArray(),
                restored.ListRecent().Select(j => j.JobId).ToArray());
        }
        finally
        {
            await cts.CancelAsync();
            try { await running; } catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            await coordinator.StopAsync(default);
        }
    }

    [TestMethod]
    public async Task ArchiveFailure_PreservesEvidenceAndTerminatesFailedJob()
    {
        var dbPath = Path.Combine(Paths.DatabasesRoot, StorageDataClassCatalog.PlatformDatabaseFile);
        using var db = new SqliteConnection($"Data Source={dbPath};Pooling=false");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE conversation_events(committed_at TEXT, payload TEXT);
            INSERT INTO conversation_events VALUES ('2001-01-01', 'protected');
            """;
        command.ExecuteNonQuery();
        File.WriteAllText(Paths.RetentionArchiveRoot, "block creation of archive folder");
        using var coordinator = CreateCoordinator(out var store);
        await coordinator.StartAsync(default);
        try
        {
            var loop = new StorageAutomaticCleanupLoop(coordinator, NullLogger<StorageAutomaticCleanupLoop>.Instance);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var policy = await Policy().GetEffectivePolicyAsync();
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => loop.RunAsync(policy, cts.Token));
            var job = store.ListRecent().Single(j => j.TargetIds.Contains(StorageAdminTargetIds.ConversationEventsEvidence));
            Assert.AreEqual(StorageCleanupJobStatus.Failed, job.Status);
            command.CommandText = "SELECT payload FROM conversation_events";
            Assert.AreEqual("protected", command.ExecuteScalar());
        }
        finally { await coordinator.StopAsync(default); }
    }

    [TestMethod]
    public async Task ProtectedAndUnaggregatedTargetsCannotEnterAutomaticQueue()
    {
        using var coordinator = CreateCoordinator(out var store);
        await coordinator.StartAsync(default);
        try
        {
            foreach (var id in new[] { StorageAdminTargetIds.TaskOrchestration, StorageAdminTargetIds.ContextLayerRaw,
                                       StorageAdminTargetIds.TelemetryRaw, StorageAdminTargetIds.BrowserCodeCache })
                await Assert.ThrowsExactlyAsync<StorageMaintenanceCoordinator.StorageAdminException>(() =>
                    coordinator.SubmitAutomaticAsync([id], DateTimeOffset.UtcNow.AddDays(-30)));
            Assert.IsEmpty(store.ListRecent());
        }
        finally { await coordinator.StopAsync(default); }
    }

    [TestMethod]
    public async Task NonPositiveInterval_ClampsInsteadOfHotSpinning_AndLongWaitCancelsPromptly()
    {
        using var coordinator = CreateCoordinator(out var store);
        var logger = new CapturingLogger<RetentionPruningService>();
        using var scheduler = new RetentionPruningService(Policy(),
            new StorageAutomaticCleanupLoop(coordinator, NullLogger<StorageAutomaticCleanupLoop>.Instance),
            logger, new StorageAutomaticCleanupOptions { EvaluationInterval = TimeSpan.Zero });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await scheduler.StartAsync(default);
        while (logger.CountContaining("clamped") == 0)
            await Task.Delay(10, cts.Token);
        await scheduler.StopAsync(cts.Token);
        Assert.IsTrue(scheduler.ExecuteTask!.IsCompleted);
        Assert.IsEmpty(store.ListRecent());
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

        public int CountContaining(string fragment) =>
            _messages.Count(message => message.Contains(fragment, StringComparison.Ordinal));

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            _messages.Enqueue(formatter(state, exception));
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
