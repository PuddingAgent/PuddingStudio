using Google.Protobuf;
using Microsoft.Data.Sqlite;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Agent;

/// <summary>Called under the engine lock. No requests, output, CLI inputs or session state on disk.</summary>
internal sealed class OperationJournal : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly TimeProvider _clock;

    public OperationJournal(string directory, TimeProvider clock)
    {
        _clock = clock;
        _db = new(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "node-ops.sqlite"), Pooling = false
        }.ToString());
        _db.Open();
        using var create = Command("""
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS ops(
                id TEXT PRIMARY KEY, hash BLOB NOT NULL, ack INTEGER NOT NULL DEFAULT 0,
                receipt BLOB, expires INTEGER
            );
            CREATE INDEX IF NOT EXISTS expiry ON ops(expires);
            """);
        create.ExecuteNonQuery();
        // A power failure between starting and recording the outcome is NOT a retry permit.
        using var query = Command("SELECT id, hash, ack FROM ops WHERE receipt IS NULL");
        List<OperationReceipt> interrupted = [];
        using (var rows = query.ExecuteReader())
            while (rows.Read())
                interrupted.Add(new()
                {
                    OpId = rows.GetString(0), PayloadHash = ByteString.CopyFrom((byte[])rows[1]),
                    LastSeq = (ulong)rows.GetInt64(2), ErrorCode = "node.interrupted", Status = Status.Failed
                });
        foreach (var receipt in interrupted) Complete(receipt);
    }

    private SqliteCommand Command(string sql, params (string Key, object Value)[] args)
    {
        var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in args) command.Parameters.AddWithValue(key, value);
        return command;
    }

    public void Reserve(ExecuteCommand op)
    {
        using var command = Command("INSERT INTO ops(id,hash) VALUES($id,$hash)",
            ("$id", op.OpId), ("$hash", op.PayloadHash.ToByteArray()));
        command.ExecuteNonQuery();
    }

    public void Acknowledge(string id, ulong through)
    {
        using var command = Command("UPDATE ops SET ack=$seq WHERE id=$id", ("$seq", (long)through), ("$id", id));
        command.ExecuteNonQuery();
    }

    public void Complete(OperationReceipt receipt)
    {
        using var command = Command("UPDATE ops SET receipt=$receipt, expires=$expiry WHERE id=$id",
            ("$receipt", receipt.ToByteArray()), ("$expiry", _clock.GetUtcNow().AddHours(24).ToUnixTimeSeconds()),
            ("$id", receipt.OpId));
        command.ExecuteNonQuery();
    }

    public OperationReceipt? Find(string id)
    {
        using var query = Command("SELECT receipt FROM ops WHERE id=$id", ("$id", id));
        return query.ExecuteScalar() is byte[] data ? OperationReceipt.Parser.ParseFrom(data) : null;
    }

    public void Purge()
    {
        using var command = Command("DELETE FROM ops WHERE expires <= $now",
            ("$now", _clock.GetUtcNow().ToUnixTimeSeconds()));
        command.ExecuteNonQuery();
    }

    public IEnumerable<OperationSummary> Recent()
    {
        using var command = Command("SELECT receipt FROM ops WHERE receipt IS NOT NULL ORDER BY expires DESC LIMIT 64");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var r = OperationReceipt.Parser.ParseFrom((byte[])reader[0]);
            yield return new() { OpId = r.OpId, PayloadHash = r.PayloadHash, Status = r.Status, LastSeq = r.LastSeq };
        }
    }

    public void Dispose() => _db.Dispose();
}
