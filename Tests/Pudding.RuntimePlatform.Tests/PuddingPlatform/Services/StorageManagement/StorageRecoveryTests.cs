using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingCode.Configuration;
using PuddingCode.Storage;
using PuddingPlatform.Services;
using PuddingPlatform.Services.StorageManagement;

namespace PuddingPlatformTests.Services.StorageManagement;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class StorageRecoveryTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pudding-reclaim-");
    private PuddingDataPaths Paths => new() { DataRoot = _root.FullName };

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    private string Write(string relativePath, int length = 10, int age = 30)
    {
        var file = Path.Combine(_root.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, new byte[length]);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-age));
        return file;
    }

    [TestMethod]
    public async Task InventoryIsDisjointAndSignalsTruncation()
    {
        Write("databases/a.db");
        Write("databases/a.db-wal");
        Write("workspaces/default/dev/a", 3);
        Write("other-folder/a", 6);
        Write("root.txt", 7);
        var disk = await StorageFileInventory.MeasureAsync(_root.FullName, default);
        Assert.IsFalse(disk.IsPartial);
        Assert.AreEqual(36L, disk.Directories.Sum(d => d.Bytes));
        Assert.AreEqual(20L, disk.Directories.Single(d => d.Key == "databases").Bytes);
        Assert.AreEqual(13L, disk.Directories.Single(d => d.Key == "other").Bytes);
        Assert.IsTrue((await StorageFileInventory.MeasureAsync(_root.FullName, default, 2)).IsPartial);
        var store = new StorageInventorySnapshotStore(Paths, NullLogger<StorageInventorySnapshotStore>.Instance);
        store.MergeSnapshot([], [], false, diskUsage: disk);
        Assert.IsTrue(await store.TryAppendHistoryPointAsync());
        var restored = new StorageInventorySnapshotStore(Paths, NullLogger<StorageInventorySnapshotStore>.Instance);
        await restored.LoadAsync();
        Assert.AreEqual(36L, restored.Current.DiskUsage!.Directories.Sum(d => d.Bytes));
    }

    [TestMethod]
    public async Task RuntimeAndTopEntriesDoNotInflateOrLeakIntoHistory()
    {
        Write("runtime/cli-session-bindings/a/one", 14);
        Write("runtime/cli-session-bindings/b/two", 12);
        Write("runtime/ptc/old", 21);
        Write("runtime/cache.tmp", 7);
        Write("output/artifact", 4);
        Write("misc/other", 3);
        var disk = await StorageFileInventory.MeasureAsync(_root.FullName, default);
        var runtime = disk.Directories.Single(d => d.Key == "runtime");
        Assert.AreEqual(54L, runtime.Bytes);
        Assert.AreEqual(61L, disk.TotalBytes);
        Assert.AreEqual(runtime.Bytes, runtime.Children!.Sum(item => item.Bytes));
        Assert.AreEqual(7L, runtime.Children!.Single(item => item.Key == "other").Bytes);
        Assert.AreEqual(3L, disk.Directories.Single(d => d.Key == "other").Bytes);
        Assert.AreEqual(new StorageDirectoryEntryDto("cli-session-bindings", true, 26, 2), runtime.TopEntries![0]);
        Assert.AreEqual(new StorageDirectoryEntryDto("cache.tmp", false, 7, 1), runtime.TopEntries[2]);
        var store = new StorageInventorySnapshotStore(Paths, NullLogger<StorageInventorySnapshotStore>.Instance);
        store.MergeSnapshot([], [], false, diskUsage: disk);
        Assert.IsTrue(await store.TryAppendHistoryPointAsync());
        Assert.AreEqual(61L, (await store.ReadTrendAsync(1)).Single().DiskTotalBytes);
        await store.LoadAsync();
        Assert.IsTrue(store.Current.DiskUsage!.Directories.All(d => d.TopEntries is null));
        var reloaded = store.Current.DiskUsage.Directories.Single(d => d.Key == "runtime");
        Assert.AreEqual(54L, reloaded.Children!.Sum(item => item.Bytes));
    }

    [TestMethod]
    public async Task ManualPreviewFreezesCandidatesAndRechecksOnExecution()
    {
        var cache = StorageDataClassCatalog.Require(StorageAdminTargetIds.BrowserCodeCache);
        Assert.IsFalse(cache.AutomaticCleanupAllowed);
        var folder = cache.FileRoots.First();
        var deleted = Write(folder + "/abc1234567890def_0", 15);
        var kept = new[]
        {
            Write(folder + "/index"), Write(folder + "/child/0000000000000000_0"),
            Write(folder + "/ffffffffffffffff_0", age: 1),
            Write("browser/workbench/user-data/EBWebView/Default/Network/Cookies"),
            Write("workspaces/default/.edgeprobe/Default/Code Cache/js/abc1234567890def_0"),
            Write("agents/default/memory/test.md"), Write("logs/system/ignored.db")
        };
        var log = Write("logs/system/old.log", 11);
        var modified = Write("logs/system/changed.jsonl", 12);
        var locked = Write("logs/components/sub/locked.log", 13);
        var executor = new StorageCleanupExecutor(Paths, new RetentionArchiveWriter(Paths,
            NullLogger<RetentionArchiveWriter>.Instance), [], NullLogger<StorageCleanupExecutor>.Instance);
        var store = new StorageMaintenanceJobStore(Paths, NullLogger<StorageMaintenanceJobStore>.Instance);
        using var coordinator = new StorageMaintenanceCoordinator(store, executor, [], Paths,
            NullLogger<StorageMaintenanceCoordinator>.Instance);
        var empty = new StorageInventorySnapshotStore(Paths, NullLogger<StorageInventorySnapshotStore>.Instance).Current;
        var request = new StorageCleanupPreviewRequestDto
        {
            TargetIds = [StorageAdminTargetIds.LogsVerbose, cache.TargetId], OlderThanDays = 14,
        };
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            coordinator.CreatePreviewAsync(request with { OlderThanDays = 1 }, 1, empty));
        var preview = await coordinator.CreatePreviewAsync(request, 1, empty);
        Assert.AreEqual(51L, preview.Targets.Sum(t => t.EstimatedBytes));
        Assert.IsTrue(File.Exists(deleted));
        var job = await coordinator.CreateJobFromPreviewAsync(preview.PreviewId, "once", "manual");
        var extra = Write("logs/system/arrived.log");
        File.AppendAllText(modified, "changed");
        using var handle = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None);
        var result = await executor.ExecuteRoundAsync(job, default);
        Assert.IsTrue(result.AllActionsComplete);
        Assert.IsFalse(File.Exists(deleted));
        Assert.IsFalse(File.Exists(log));
        Assert.IsTrue(kept.Append(modified).Append(extra).Append(locked).All(File.Exists));
        Assert.AreEqual(26L, job.ToDto().Progress.DeletedFileBytes);
        Assert.AreEqual(0L, job.ReusableBytesEstimate);
        Assert.AreEqual(2L, job.SkippedRows);
        Assert.AreEqual(4L, job.DiscoveredRows);
        Assert.AreEqual(4L, job.ProcessedRows);
        await executor.ExecuteRoundAsync(job, default);
        Assert.AreEqual(2L, job.DeletedFiles);
    }

    [TestMethod]
    public void OutOfScopeFileCannotBeDeletedByForgedManifest()
    {
        var file = new FileInfo(Write("workspaces/user.log"));
        var target = StorageDataClassCatalog.Require(StorageAdminTargetIds.LogsVerbose);
        var candidate = new StorageFileCandidate("logs/system/../../workspaces/user.log",
            file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        Assert.IsFalse(StorageFileInventory.TryDelete(_root.FullName, target, candidate, DateTimeOffset.UtcNow));
        Assert.IsTrue(File.Exists(file.FullName));
    }

    [TestMethod]
    public void OfflineCompactionRequiresLeaseAndPreservesDataAndBackup()
    {
        Directory.CreateDirectory(Paths.DatabasesRoot);
        var file = Path.Combine(Paths.DatabasesRoot, "pudding_platform.db");
        using (var db = new SqliteConnection($"Data Source={file};Pooling=false"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE saved(id INTEGER PRIMARY KEY, value TEXT);
                INSERT INTO saved VALUES (12, 'preserved');
                CREATE TABLE transient(payload BLOB);
                INSERT INTO transient VALUES (zeroblob(2000000));
                DROP TABLE transient;
                """;
            command.ExecuteNonQuery();
        }
        var plan = OfflinePlatformCompactor.Inspect(Paths);
        Assert.IsGreaterThan(1000000L, plan.FreePageBytes);
        using (File.Open(Path.Combine(_root.FullName, ".pudding-host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsExactly<IOException>(() => OfflinePlatformCompactor.Compact(Paths, Paths.DataRoot, _ => { }));
        var result = OfflinePlatformCompactor.Compact(Paths, _root.FullName, _ => { });
        Assert.IsLessThan(result.BeforeBytes, result.AfterBytes);
        Assert.AreEqual(0L, OfflinePlatformCompactor.Inspect(Paths).FreePageBytes);
        foreach (var path in new[] { file, result.BackupPath })
        {
            using var db = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=false");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT value FROM saved WHERE id=12";
            Assert.AreEqual("preserved", command.ExecuteScalar());
            command.CommandText = "PRAGMA auto_vacuum";
            Assert.AreEqual(path == file ? 2L : 0L, command.ExecuteScalar());
            if (path == file)
            {
                command.CommandText = "PRAGMA journal_mode";
                Assert.AreEqual("wal", command.ExecuteScalar());
            }
        }
    }

    [TestMethod]
    public void OfflineMemoryCompaction_EnablesIncrementalEvenWithoutFreePages_OnlyForSelectedDatabase()
    {
        Directory.CreateDirectory(Paths.DatabasesRoot);
        const OfflinePlatformCompactor.DatabaseKind kind = OfflinePlatformCompactor.DatabaseKind.Memory;
        var file = Path.Combine(Paths.DatabasesRoot, StorageDataClassCatalog.MemoryDatabaseFile);
        using (var db = new SqliteConnection($"Data Source={file};Pooling=false"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                PRAGMA auto_vacuum=NONE;
                PRAGMA journal_mode=WAL;
                CREATE TABLE Chapters(id INTEGER PRIMARY KEY, body TEXT);
                INSERT INTO Chapters VALUES (1, 'keep me');
                """;
            command.ExecuteNonQuery();
        }
        var before = OfflinePlatformCompactor.Inspect(Paths, kind);
        Assert.AreEqual(0L, before.FreePageBytes);
        Assert.IsTrue(before.RequiresCompaction);
        var result = OfflinePlatformCompactor.Compact(Paths, _root.FullName, _ => { }, kind);
        Assert.IsTrue(Path.GetFileName(result.BackupPath).StartsWith("pudding_memory-", StringComparison.Ordinal));
        Assert.IsFalse(File.Exists(Path.Combine(Paths.DatabasesRoot, StorageDataClassCatalog.PlatformDatabaseFile)));
        var after = OfflinePlatformCompactor.Inspect(Paths, kind);
        Assert.AreEqual(2L, after.AutoVacuumMode);
        Assert.IsFalse(after.RequiresCompaction);
        foreach (var path in new[] { file, result.BackupPath })
        {
            using var db = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=false");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT body FROM Chapters";
            Assert.AreEqual("keep me", command.ExecuteScalar());
        }
    }

    [TestMethod]
    public async Task ClearedPayloadIsNotCountedAgain()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TABLE e (t TEXT, payload TEXT); INSERT INTO e VALUES ('a', NULL), ('a','x'), ('b','y');";
        command.ExecuteNonQuery();
        var (count, _) = await StorageCleanupExecutor.ProbeCandidatesAsync(db, "e", "t", "b", default, ["payload"]);
        Assert.AreEqual(1L, count);
    }
}
