using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PuddingCode.Platform;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Data;

internal static class ConversationEventOutbox
{
    public static async Task AddLedgerEventAsync(this PlatformDbContext db, ConversationEventEntity row, CancellationToken ct)
    {
        var tx = db.Database.CurrentTransaction ?? throw new InvalidOperationException("A ledger transaction is required.");
        db.ConversationEvents.Add(row);
        await AppendAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), row.ConversationId, row.Sequence,
            row.EventId, row.WorkspaceId, row.Type, row.SchemaVersion, row.Payload, row.OccurredAt,
            row.ProducerComponent, row.CorrelationId, row.CausationId, ct);
    }

    public static async Task AppendAsync(DbConnection connection, DbTransaction? transaction, string session,
        long sequence, string eventId, string? workspace, string type, int version, string payload, string occurredAt,
        string? producer, string? correlation, string? causation, CancellationToken ct)
    {
        // Legacy events without a workspace cannot be distributed to workspace subscribers.
        if (string.IsNullOrWhiteSpace(workspace)) return;
        var reference = $"conversation/{session}/{sequence.ToString(CultureInfo.InvariantCulture)}";
        var kind = type;
        if (type == ConversationEventTypes.ContextCompactionCompleted && producer == "runtime.compaction")
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("sourceSessionId", out var source) && root.TryGetProperty("newSessionId", out var next)
                && source.GetString() is { Length: > 0 } from && next.GetString() is { Length: > 0 } to && from != to)
                if (session == from) kind = "ContextCompacted";
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO event_outbox(event_id,stream_id,sequence,kind,schema_version,occurred_at,occurred_at_ms,
              workspace_id,payload_ref,payload_hash,producer,correlation_id,causation_id,business_ref,published)
            SELECT @id,@ws,COALESCE(MAX(sequence),0)+1,@kind,@version,@time,@ms,@ws,@ref,@hash,@producer,
              @correlation,@causation,@eventId,0 FROM event_outbox WHERE stream_id=@ws
            """;
        Add("@id", "conversation-" + Hash(reference));
        Add("@ws", workspace);
        Add("@kind", kind);
        Add("@version", version);
        Add("@time", occurredAt);
        Add("@ms", DateTimeOffset.Parse(occurredAt, CultureInfo.InvariantCulture).ToUnixTimeMilliseconds());
        Add("@ref", reference);
        Add("@hash", Hash(payload));
        Add("@producer", producer ?? "conversation.ledger");
        Add("@correlation", correlation);
        Add("@causation", causation);
        Add("@eventId", eventId);
        await cmd.ExecuteNonQueryAsync(ct);

        void Add(string key, object? value)
        {
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = key;
            parameter.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(parameter);
        }
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
