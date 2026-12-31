using Microsoft.Data.Sqlite;

namespace PuddingCliRuntime;

/// <summary>The completed operation receipt is the durable expiry queue. A pending dispatch must remain recoverable.</summary>
public static class CliSessionMaintenance
{
    // A runner must not race the gap between closing session.lock and moving an expired directory on Windows.
    // Only opening a session is serialized here. Actual turns continue to hold their own OS lease.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static SemaphoreSlim Gate(string path) =>
        Gates[StringComparer.OrdinalIgnoreCase.GetHashCode(path) & (Gates.Length - 1)];

    internal static async Task<FileStream> AcquireAsync(string directory, CancellationToken ct)
    {
        var gate = Gate(directory);
        await gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(directory);
            return File.Open(Path.Combine(directory, "session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        finally { gate.Release(); }
    }

    public static (int Removed, int Checkpointed, int Deferred) Collect(string stateRoot, DateTimeOffset now, CancellationToken ct)
    {
        var root = new DirectoryInfo(stateRoot);
        for (var parent = root; parent != null; parent = parent.Parent)
            if (!Local(parent)) return default;

        int removed = 0, checkpointed = 0, deferred = 0;
        foreach (var dir in root.EnumerateDirectories())
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(dir.Name, "N", out _) || !Local(dir)) continue;
            var gate = Gate(dir.FullName);
            if (!gate.Wait(0)) continue;
            try
            {
                var lockPath = Path.Combine(dir.FullName, "session.lock");
                var binding = Path.Combine(dir.FullName, "binding.sqlite");
                if (!Local(new FileInfo(lockPath)) || !Local(new FileInfo(binding))) continue;
                using var lease = File.Open(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var files = Inspect(dir, ct, out var generations);
                if (files == null) continue;

                // Read only metadata for the current generation. Never infer a temporary turn from directory age.
                var receipt = ReadReceipt(binding, generations);
                if (receipt == null) continue;
                var (temporary, lastUsed) = receipt.Value;
                var cutoff = now - (temporary ? TimeSpan.FromHours(24) : TimeSpan.FromDays(7));
                if (lastUsed < cutoff && files.All(f => f.LastWriteTimeUtc < cutoff.UtcDateTime))
                {
                    // Check native processes that may have outlived their host, then detach the entire binding
                    // before deleting anything. A new turn can never see a partially deleted database.
                    foreach (var file in files)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (file.FullName != lockPath) ProbeIdle(file.FullName);
                    }
                    var retired = Path.Combine(root.FullName, $".expired-{Guid.NewGuid():N}");
                    lease.Dispose();
                    Directory.Move(dir.FullName, retired);
                    Directory.Delete(retired, recursive: true);
                    removed++;
                    continue;
                }

                if (temporary) continue; // Do not reset a short-lived binding's age through our own writes.
                foreach (var wal in files.Where(f => f.Length > 0 && (f.Name.EndsWith(".sqlite-wal", StringComparison.Ordinal)
                    || f.Name.EndsWith(".db-wal", StringComparison.Ordinal))))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Checkpoint(wal.FullName[..^4])) checkpointed++;
                    else deferred++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                // Busy, damaged or changing: no forced unlock and no manual WAL/SHM deletion.
                deferred++;
            }
            finally { gate.Release(); }
        }
        return (removed, checkpointed, deferred);
    }

    private static bool Local(FileSystemInfo entry) => entry.Exists && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static List<FileInfo>? Inspect(DirectoryInfo directory, CancellationToken ct, out HashSet<string> generations)
    {
        generations = new(StringComparer.Ordinal);
        List<FileInfo> files = [];
        var pending = new Stack<DirectoryInfo>();
        pending.Push(directory);
        int entries = 0;
        while (pending.TryPop(out var parent))
        {
            foreach (var entry in parent.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (++entries > 50_000 || !Local(entry)) return null;
                if (entry is DirectoryInfo child)
                {
                    if (parent == directory)
                    {
                        if (!Guid.TryParseExact(child.Name, "N", out _)) return null;
                        generations.Add(child.Name);
                    }
                    if (child.Name is ".git" or "output" or "workspaces") return null;
                    pending.Push(child);
                }
                else
                {
                    if (parent == directory && entry.Name is not ("session.lock" or "binding.sqlite"
                        or "binding.sqlite-wal" or "binding.sqlite-shm")) return null;
                    if (parent.Parent?.FullName == directory.FullName && !NativeStateFile(entry.Name)) return null;
                    files.Add((FileInfo)entry);
                }
            }
        }
        return files;
    }

    private static bool NativeStateFile(string name) =>
        name == "session.yml" || name.StartsWith("rollout-", StringComparison.Ordinal) &&
        name.EndsWith(".jsonl", StringComparison.Ordinal) ||
        Path.GetExtension(name) is ".sqlite" or ".sqlite-wal" or ".sqlite-shm" or ".db" or ".db-wal" or ".db-shm";

    private static SqliteConnection Connection(string path, SqliteOpenMode mode) => new(new SqliteConnectionStringBuilder
    {
        DataSource = path, Pooling = false, Mode = mode, DefaultTimeout = 1
    }.ToString());

    private static (bool Temporary, DateTimeOffset LastUsed)? ReadReceipt(string binding, HashSet<string> generations)
    {
        using var db = Connection(binding, SqliteOpenMode.ReadOnly);
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT json_extract(o.dispatch,'$.Reason'), json_extract(b.data,'$.LastUsedAt'), json_extract(b.data,'$.Generation')
            FROM binding b JOIN operations o ON o.id=json_extract(b.data,'$.Operation')
            WHERE b.id=1 AND o.reply IS NOT NULL
              AND json_extract(o.dispatch,'$.Binding.Generation')=json_extract(b.data,'$.Generation')
            """;
        using var reader = query.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1) ||
            !DateTimeOffset.TryParse(reader.GetString(1), out var lastUsed)) return null;
        var temporary = reader.GetString(0) == "temporary";
        if (!generations.Remove(reader.GetString(2))) return null;
        if (generations.Count > 0)
        {
            // A directory name alone is not sufficient evidence that a prior generation belongs to this binding.
            reader.Close();
            query.CommandText = "SELECT DISTINCT json_extract(dispatch,'$.Binding.Generation') FROM operations";
            using var previous = query.ExecuteReader();
            while (previous.Read())
                if (!previous.IsDBNull(0)) generations.Remove(previous.GetString(0));
            if (generations.Count > 0) return null;
        }
        return (temporary, lastUsed);
    }

    private static void ProbeIdle(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None);
    }

    private static bool Checkpoint(string path)
    {
        if (!Local(new FileInfo(path))) return false;
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            if (File.Exists(file)) ProbeIdle(file);
        using var db = Connection(path, SqliteOpenMode.ReadWrite);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        using var result = command.ExecuteReader();
        return result.Read() && result.GetInt32(0) == 0 && result.GetInt32(1) == 0;
    }
}
