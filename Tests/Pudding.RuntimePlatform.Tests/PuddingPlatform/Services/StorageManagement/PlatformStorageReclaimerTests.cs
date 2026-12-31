using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Storage;
using PuddingPlatform.Services;
using PuddingPlatform.Services.StorageManagement;

namespace PuddingPlatformTests.Services.StorageManagement;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class PlatformStorageReclaimerTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pudding-vacuum-");
    private PuddingDataPaths Paths => PuddingDataPaths.FromRoot(_root.FullName);

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    [TestMethod]
    public void ThresholdRequiresBoth128MiBAndTenPercent()
    {
        Assert.IsTrue(PlatformStorageReclaimPolicy.MeetsThreshold(32768, 4096, 327680));
        Assert.IsFalse(PlatformStorageReclaimPolicy.MeetsThreshold(32767, 4096, 327680 - 10));
        Assert.IsFalse(PlatformStorageReclaimPolicy.MeetsThreshold(32768, 4096, 327681));
        Assert.IsTrue(PlatformStorageReclaimPolicy.MeetsThreshold(16384, 8192, 163840));
    }

    [TestMethod]
    public void RejectsNoneAndSmallFreelists()
    {
        using var db = Open(StorageDataClassCatalog.PlatformDatabaseFile);
        Execute(db, "PRAGMA auto_vacuum=NONE; CREATE TABLE saved(id INTEGER);");
        Assert.AreEqual(ReclaimSkipReason.NotIncrementalMode, PlatformStorageReclaimer.ReclaimBatch(db).SkipReason);
        Execute(db, "PRAGMA auto_vacuum=INCREMENTAL; VACUUM;");
        CreateFreePages(db, 1);
        var before = Scalar(db, "PRAGMA freelist_count");
        Assert.AreEqual(ReclaimSkipReason.BelowThreshold, PlatformStorageReclaimer.ReclaimBatch(db).SkipReason);
        Assert.AreEqual(before, Scalar(db, "PRAGMA freelist_count"));
    }

    [TestMethod]
    public async Task Coordinator_ReclaimsInBoundedBatches_WhenAutomaticQueueIsIdle()
    {
        const string name = StorageDataClassCatalog.PlatformDatabaseFile;
        using var db = Open(name);
        Execute(db, "PRAGMA page_size=4096; PRAGMA auto_vacuum=INCREMENTAL; PRAGMA journal_mode=WAL;");
        CreateFreePages(db, 141);
        var before = Scalar(db, "PRAGMA freelist_count");
        var originalSize = new FileInfo(db.DataSource).Length;
        using (var writer = Open(name))
        using (writer.BeginTransaction())
        {
            db.DefaultTimeout = 1;
            Assert.AreEqual(ReclaimSkipReason.WriterBusy, PlatformStorageReclaimer.ReclaimBatch(db).SkipReason);
            Assert.AreEqual(before, Scalar(db, "PRAGMA freelist_count"));
        }

        var checks = 0;
        await PlatformStorageReclaimer.ReclaimIdleAsync(Paths, () => ++checks > 2, NullLogger.Instance, default);
        var remaining = Scalar(db, "PRAGMA freelist_count");
        Assert.AreEqual(1024L, before - remaining, "队列出现新工作后仅应完成首批");

        var store = new StorageMaintenanceJobStore(Paths, NullLogger<StorageMaintenanceJobStore>.Instance);
        var executor = new StorageCleanupExecutor(Paths, new RetentionArchiveWriter(Paths,
            NullLogger<RetentionArchiveWriter>.Instance), [], NullLogger<StorageCleanupExecutor>.Instance);
        using var coordinator = new StorageMaintenanceCoordinator(store, executor, [], Paths,
            NullLogger<StorageMaintenanceCoordinator>.Instance);
        await coordinator.StartAsync(default);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var job = await coordinator.SubmitAutomaticAsync([StorageAdminTargetIds.RuntimeActivity],
                DateTimeOffset.UtcNow.AddDays(-14), cts.Token);
            var result = await coordinator.WaitForNextCheckpointAsync(job.JobId, TimeSpan.FromSeconds(5), cts.Token);
            Assert.AreEqual(StorageCleanupJobStatus.Completed, result.Status);
            while (Scalar(db, "PRAGMA freelist_count") >= 32768)
                await Task.Delay(25, cts.Token);
        }
        finally { await coordinator.StopAsync(default); }

        var after = Scalar(db, "PRAGMA freelist_count");
        Assert.IsTrue(remaining - after >= 2048 && after >= 32768 - 1024);
        Assert.IsTrue(new FileInfo(db.DataSource).Length < originalSize);
        Assert.AreEqual(42L, Scalar(db, "SELECT id FROM saved_data"));
        Assert.IsFalse(File.Exists(Path.Combine(Paths.DatabasesRoot, StorageDataClassCatalog.MemoryDatabaseFile)));
    }

    private SqliteConnection Open(string name)
    {
        Directory.CreateDirectory(Paths.DatabasesRoot);
        var db = new SqliteConnection($"Data Source={Path.Combine(Paths.DatabasesRoot, name)};Pooling=false");
        db.Open();
        return db;
    }

    private static void CreateFreePages(SqliteConnection db, int megabytes) =>
        Execute(db, $"""
            CREATE TABLE saved_data(id INTEGER);
            INSERT INTO saved_data VALUES (42);
            CREATE TABLE scratch(data BLOB);
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < {megabytes})
                INSERT INTO scratch SELECT zeroblob(1048576) FROM n;
            DROP TABLE scratch;
            PRAGMA wal_checkpoint(TRUNCATE);
            """);

    private static void Execute(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
