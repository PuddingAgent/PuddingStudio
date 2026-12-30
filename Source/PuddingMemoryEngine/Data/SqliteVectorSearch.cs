using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace PuddingMemoryEngine.Data;

internal static class SqliteVectorSearch
{
    // A deferred transaction pins a read snapshot across ranking and hydration, without taking a writer lock.
    internal static SqliteTransaction BeginRead(DbContext db)
    {
        db.Database.OpenConnection();
        var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        try
        {
            db.Database.UseTransaction(transaction);
            return transaction;
        }
        catch
        {
            transaction.Dispose();
            throw;
        }
    }

    internal readonly record struct Hit(string Id, double Score);

    // Column zero is the key. The provider owns sqlite3_step, error handling and statement lifetime.
    internal static Hit[] Rank(DbCommand command, float[] query, int topK, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (topK <= 0)
            return [];

        var best = new PriorityQueue<string, (double Score, long ReverseOrder)>();
        using var reader = (SqliteDataReader)command.ExecuteReader();
        long order = 0;
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            // The borrowed span must be consumed before another column access or step.
            var score = VectorSimilarity.CosineSimilarityFromBytes(query,
                SQLitePCL.raw.sqlite3_column_blob(reader.Handle, 1));
            if (best.Count == topK && best.TryPeek(out _, out var worst))
            {
                if (score.CompareTo(worst.Score) <= 0)
                    continue;
                best.Dequeue();
            }
            best.Enqueue(reader.GetString(0), (score, -order++));
        }

        ct.ThrowIfCancellationRequested();
        var hits = new Hit[best.Count];
        while (best.TryDequeue(out var id, out var rank))
            hits[best.Count] = new Hit(id, rank.Score);
        return hits;
    }
}
