using Microsoft.Data.Sqlite;
using PuddingCode.Configuration;

namespace PuddingPlatform.Services.StorageManagement;

/// <summary>只供进程外维护入口使用。没有 Web 写端点，不替换主文件、不手工操作 WAL。</summary>
public static class OfflinePlatformCompactor
{
    public enum DatabaseKind { Platform, Memory }

    public sealed record PlatformCompactionPlan(
        long DatabaseBytes, long FreePageBytes, long RequiredBytes, long AvailableBytes, long AutoVacuumMode)
    {
        // NONE 即使当前无空闲页，也要重建文件才能使后续 incremental_vacuum 生效。
        public bool RequiresCompaction => FreePageBytes > 0 || AutoVacuumMode != PlatformStorageReclaimPolicy.IncrementalAutoVacuumMode;
    }
    public sealed record PlatformCompactionResult(string BackupPath, long BeforeBytes, long AfterBytes);

    private static string Database(PuddingDataPaths paths, DatabaseKind database) =>
        Path.Combine(paths.DatabasesRoot, database switch
        {
            DatabaseKind.Platform => StorageDataClassCatalog.PlatformDatabaseFile,
            DatabaseKind.Memory => StorageDataClassCatalog.MemoryDatabaseFile,
            _ => throw new ArgumentOutOfRangeException(nameof(database)),
        });

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, Cache = SqliteCacheMode.Private, DefaultTimeout = 3,
        }.ToString());
        db.Open();
        return db;
    }

    private static object? Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static long Available(string path) => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;

    public static PlatformCompactionPlan Inspect(PuddingDataPaths paths, DatabaseKind database = DatabaseKind.Platform)
    {
        var file = Database(paths, database);
        if (!StorageFileInventory.SafePath(paths.DataRoot, file))
            throw new IOException("数据库路径包含链接，无法安全维护。");
        using var db = Open(file, SqliteOpenMode.ReadOnly);
        var pageBytes = (long)Scalar(db, "PRAGMA page_size")!;
        var size = pageBytes * (long)Scalar(db, "PRAGMA page_count")!;
        var reusable = pageBytes * (long)Scalar(db, "PRAGMA freelist_count")!;
        return new(size, reusable, checked(2 * size + 256L * 1024 * 1024), Available(file),
            (long)Scalar(db, "PRAGMA auto_vacuum")!);
    }

    private static void Verify(SqliteConnection db)
    {
        if (!Equals(Scalar(db, "PRAGMA integrity_check"), "ok"))
            throw new InvalidDataException("数据库完整性检查失败，请保留备份并检查数据库。");
    }

    private static Dictionary<string, long> RowCounts(SqliteConnection db)
    {
        var names = new List<string>();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%'";
        using (var reader = command.ExecuteReader())
            while (reader.Read()) names.Add(reader.GetString(0));
        return names.ToDictionary(name => name,
            name => (long)Scalar(db, $"SELECT COUNT(*) FROM \"{name.Replace("\"", "\"\"")}\"")!);
    }

    public static PlatformCompactionResult Compact(
        PuddingDataPaths paths, string backupDirectory, Action<string> report, DatabaseKind database = DatabaseKind.Platform)
    {
        if (!Path.IsPathFullyQualified(backupDirectory) || !Directory.Exists(backupDirectory))
            throw new ArgumentException("请提供已存在的本机备份目录的完整路径。");

        // 与 PuddingDataRootLease 相同的独占句柄。持有至校验完成，防止中途点火。
        using var lease = File.Open(Path.Combine(paths.DataRoot, ".pudding-host.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var file = Database(paths, database);
        foreach (var path in new[] { file, file + "-wal", file + "-shm", file + "-journal" })
        {
            if (!File.Exists(path)) continue;
            if (!StorageFileInventory.SafePath(paths.DataRoot, path))
                throw new IOException("数据库路径包含链接，已停止。");
            using var probe = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        var plan = Inspect(paths, database);
        if (!plan.RequiresCompaction) throw new InvalidOperationException("当前没有空闲页，无需压缩。");
        if (plan.AvailableBytes < plan.RequiredBytes || Available(backupDirectory) < plan.DatabaseBytes)
            throw new IOException("可用空间不足，请先释放空间或换用其他备份磁盘。");

        using var db = Open(file, SqliteOpenMode.ReadWrite);
        Scalar(db, "PRAGMA locking_mode=EXCLUSIVE");
        Scalar(db, "PRAGMA synchronous=FULL");
        Scalar(db, "BEGIN EXCLUSIVE");
        Scalar(db, "COMMIT");
        if ((long)Scalar(db, "PRAGMA wal_checkpoint(TRUNCATE)")! != 0)
            throw new IOException("仍有数据库操作，请关闭占用程序再试。");
        var before = new FileInfo(file).Length;
        var backup = Path.Combine(backupDirectory, $"{Path.GetFileNameWithoutExtension(file)}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db");
        report($"正在备份至 {backup}");
        using (File.Open(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using (var copy = Open(backup, SqliteOpenMode.ReadWrite))
        {
            db.BackupDatabase(copy);
            Verify(copy);
        }
        var counts = RowCounts(db);
        if (Available(file) < plan.RequiredBytes)
            throw new IOException("备份完成后临时空间不足，请转移备份后重试。");
        report($"备份完整性检查通过，正在压缩 {Path.GetFileName(file)} 并开启增量回收，请勿关闭窗口。");
        var journalMode = Scalar(db, "PRAGMA journal_mode");
        Scalar(db, "PRAGMA auto_vacuum=INCREMENTAL");
        Scalar(db, "VACUUM");
        if ((long)Scalar(db, "PRAGMA wal_checkpoint(TRUNCATE)")! != 0)
            throw new IOException("未能完成写入，请保留备份并检查数据库。");
        Verify(db);
        if ((long)Scalar(db, "PRAGMA auto_vacuum")! != PlatformStorageReclaimPolicy.IncrementalAutoVacuumMode
            || (long)Scalar(db, "PRAGMA freelist_count")! != 0
            || !Equals(Scalar(db, "PRAGMA journal_mode"), journalMode))
            throw new InvalidDataException("压缩后未通过增量回收模式、空闲页或日志模式检查，请保留备份。");
        var after = RowCounts(db);
        if (counts.Count != after.Count || counts.Any(pair => !after.TryGetValue(pair.Key, out var rows) || rows != pair.Value))
            throw new InvalidDataException("压缩前后表行数不一致，请保留备份并检查数据库。");
        db.Close();
        return new(backup, before, new FileInfo(file).Length);
    }
}
