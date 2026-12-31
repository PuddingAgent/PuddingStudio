#:package Microsoft.Data.Sqlite@10.0.9
// Run with dotnet run --file TestScripts/test-sqlite-page-cache.cs
// Synthetic, fixed-seed test. Never opens a platform database. Cache figures exclude the OS file cache.
using Microsoft.Data.Sqlite;
using SQLitePCL;
using System.Diagnostics;
using System.Globalization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var file = Path.Combine(Path.GetTempPath(), $"pudding-cache-{Guid.NewGuid():N}.db");
try
{
    using (var setup = Open())
    {
        using var create = setup.CreateCommand();
        create.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE events(id INTEGER PRIMARY KEY, payload BLOB);
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<12000)
            INSERT INTO events SELECT i, zeroblob(3200) FROM n;
            """;
        create.ExecuteNonQuery();
    }
    Console.WriteLine("workload,limitMiB,connections,cacheMiB,hits,misses,hitPct,readP95Us,writeP95Us");
    foreach (var mixed in new[] { false, true })
    foreach (int size in new[] { 32, 16, 8, 8, 16, 32, 16, 32, 8 })
        Measure(size, mixed);
}
finally
{
    foreach (var suffix in new[] { "", "-wal", "-shm" })
        File.Delete(file + suffix);
}

SqliteConnection Open()
{
    var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
    db.Open();
    return db;
}

void Measure(int size, bool mixed)
{
    using var reader1 = Open();
    using var reader2 = Open();
    using var writer = Open();
    SqliteConnection[] connections = [reader1, reader2, writer];
    foreach (var connection in connections)
    {
        using var setup = connection.CreateCommand();
        setup.CommandText = $"PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA wal_autocheckpoint=4000; PRAGMA cache_size=-{size * 1024};";
        setup.ExecuteNonQuery();
        setup.CommandText = "PRAGMA cache_size";
        if (Convert.ToInt32(setup.ExecuteScalar()) != -size * 1024)
            throw new InvalidOperationException("Cache setting not applied");
    }

    using var read1 = Lookup(reader1);
    using var read2 = Lookup(reader2);
    using var update = writer.CreateCommand();
    update.CommandText = "UPDATE events SET payload=zeroblob($n) WHERE id=$id";
    update.Parameters.Add("$n", SqliteType.Integer);
    update.Parameters.Add("$id", SqliteType.Integer);
    var rng = new Random(558);
    var reads = new List<double>();
    var writes = new List<double>();
    for (int pass = 0; pass < 2; pass++)
    {
        foreach (var db in connections)
        {
            Status(db, raw.SQLITE_DBSTATUS_CACHE_HIT, 1);
            Status(db, raw.SQLITE_DBSTATUS_CACHE_MISS, 1);
        }
        for (int i = 0; i < 24000; i++)
        {
            var query = i % 2 == 0 ? read1 : read2;
            query.Parameters[0].Value = rng.Next(1, i % 7 == 0 ? 12001 : 6001);
            var start = Stopwatch.GetTimestamp();
            if (query.ExecuteScalar() is null) throw new InvalidOperationException("Missing fixture row");
            if (pass == 1) reads.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            if (!mixed || i % 100 != 0) continue;
            update.Parameters[0].Value = 3200 + pass;
            update.Parameters[1].Value = i / 100 + 1;
            start = Stopwatch.GetTimestamp();
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("Update failed");
            if (pass == 1) writes.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
        }
    }
    var hits = connections.Sum(db => Status(db, raw.SQLITE_DBSTATUS_CACHE_HIT));
    var misses = connections.Sum(db => Status(db, raw.SQLITE_DBSTATUS_CACHE_MISS));
    var used = connections.Sum(db => Status(db, raw.SQLITE_DBSTATUS_CACHE_USED));
    Console.WriteLine($"{(mixed ? "mixed" : "read")},{size},{connections.Length},{used / 1048576d:F2},{hits},{misses},{100d * hits / (hits + misses):F2},{P95(reads):F2},{(mixed ? P95(writes) : double.NaN):F2}");
}

static int Status(SqliteConnection db, int stat, int reset = 0)
{
    int code = raw.sqlite3_db_status(db.Handle, stat, out int current, out _, reset);
    if (code != raw.SQLITE_OK) throw new InvalidOperationException($"db_status {stat} failed ({code})");
    return current;
}

static double P95(List<double> data)
{
    data.Sort();
    return data[(int)Math.Ceiling(data.Count * .95) - 1];
}

static SqliteCommand Lookup(SqliteConnection db)
{
    var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT length(payload) FROM events WHERE id=$id";
    cmd.Parameters.Add("$id", SqliteType.Integer);
    cmd.Prepare();
    return cmd;
}
