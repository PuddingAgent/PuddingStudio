using Microsoft.Data.Sqlite;
using PuddingCode.Configuration;

namespace PuddingPlatform.Services.StorageManagement;

/// <summary>仅由维护协调器在空闲时调用。每批结束都释放写锁，前台有请求就结束本次切片。</summary>
internal static class PlatformStorageReclaimer
{
    private const int MaxBatchesPerDatabase = 32;
    private static readonly TimeSpan BatchDelay = TimeSpan.FromMilliseconds(100);

    internal static async Task ReclaimIdleAsync(
        PuddingDataPaths paths, Func<bool> hasQueuedWork, ILogger logger, CancellationToken ct)
    {
        foreach (var name in new[] { StorageDataClassCatalog.PlatformDatabaseFile, StorageDataClassCatalog.MemoryDatabaseFile })
        {
            ct.ThrowIfCancellationRequested();
            if (hasQueuedWork()) return;
            var file = Path.Combine(paths.DatabasesRoot, name);
            try
            {
                if (!File.Exists(file) || !StorageFileInventory.SafePath(paths.DataRoot, file))
                    continue;

                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = file, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private,
                    Pooling = false, DefaultTimeout = 1,
                }.ToString());
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "PRAGMA busy_timeout=100";
                command.ExecuteNonQuery();

                for (var batch = 0; batch < MaxBatchesPerDatabase; batch++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (hasQueuedWork()) return;
                    var result = ReclaimBatch(db);
                    if (!result.ShouldReclaim)
                    {
                        logger.LogInformation("[StorageMaintenance] reclaim database={Database} skipped={Reason}", name, result.SkipReason);
                        break;
                    }
                    logger.LogInformation("[StorageMaintenance] reclaim database={Database} batch={Batch} pages={Pages}",
                        name, batch + 1, result.PagesToReclaim);
                    if (batch + 1 < MaxBatchesPerDatabase)
                        await Task.Delay(BatchDelay, ct);
                }
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                // 回收是尽力而为的独立维护步骤，不能导致队列退出或重跑已成功的删除。
                logger.LogWarning(ex, "[StorageMaintenance] cannot reclaim database={Database}", name);
            }
        }
    }

    internal static ReclaimDecision ReclaimBatch(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        long Scalar(string sql)
        {
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }

        try
        {
            var mode = (int)Scalar("PRAGMA auto_vacuum");
            var free = Scalar("PRAGMA freelist_count");
            var decision = PlatformStorageReclaimPolicy.Evaluate(free, mode);
            if (!decision.ShouldReclaim)
                return decision;
            if (!PlatformStorageReclaimPolicy.MeetsThreshold(free, Scalar("PRAGMA page_size"), Scalar("PRAGMA page_count")))
                return ReclaimDecision.Skip(ReclaimSkipReason.BelowThreshold);

            // incremental_vacuum 为每个回收页返回一行，必须执行至结束，不能只取第一行。
            command.CommandText = FormattableString.Invariant($"PRAGMA incremental_vacuum({decision.PagesToReclaim})");
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
            command.ExecuteNonQuery();
            return decision;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            return ReclaimDecision.Skip(ReclaimSkipReason.WriterBusy);
        }
    }
}
