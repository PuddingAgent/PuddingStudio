using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.Eventing;

internal sealed record DomainOutboxEvent(string EventId, string WorkspaceId, string Kind, string PayloadRef,
    string ActorKind, string ActorId, string? TaskId, Dictionary<string, string> Attributes, DateTimeOffset OccurredAt,
    string? CausationId = null, string? CorrelationId = null);

internal sealed record DomainPayload(string? TaskId, string ActorKind, string ActorId, Dictionary<string, string> Attributes);

/// <summary>Never owns a commit. A failed insert must abort the same transaction as the business operation.</summary>
internal static class DomainEventOutboxWriter
{
    internal static Task AppendAsync(PlatformDbContext db, DomainOutboxEvent item, CancellationToken ct)
    {
        var tx = db.Database.CurrentTransaction ?? throw new InvalidOperationException("Domain events require a transaction.");
        return AppendAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), item, ct);
    }

    internal static async Task AppendAsync(DbConnection connection, DbTransaction tx, DomainOutboxEvent item, CancellationToken ct)
    {
        if (tx.Connection != connection) throw new InvalidOperationException("Mismatched outbox transaction.");
        ArgumentException.ThrowIfNullOrWhiteSpace(item.ActorId);
        var chain = EventCausationContext.Current;
        var payload = JsonSerializer.Serialize(new DomainPayload(item.TaskId, item.ActorKind, item.ActorId, item.Attributes),
            JsonSerializerOptions.Web);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        // Ignore only a replay of this event. Constraint failures (including sequence conflicts) must roll back.
        cmd.CommandText = """
            INSERT INTO event_outbox(event_id,stream_id,sequence,kind,schema_version,occurred_at,occurred_at_ms,
              workspace_id,payload_ref,payload_hash,producer,correlation_id,causation_id,business_ref,published,
              payload_json,trigger_depth)
            SELECT @id,@ws,COALESCE(MAX(sequence),0)+1,@kind,1,@time,@ms,@ws,@ref,@hash,@producer,
              @correlation,@causation,@task,0,@json,@depth FROM event_outbox WHERE stream_id=@ws
            ON CONFLICT(event_id) DO NOTHING
            """;
        Add("@id", item.EventId);
        Add("@ws", item.WorkspaceId);
        Add("@kind", item.Kind);
        Add("@time", item.OccurredAt.ToString("O"));
        Add("@ms", item.OccurredAt.ToUnixTimeMilliseconds());
        Add("@ref", item.PayloadRef);
        Add("@hash", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload))));
        Add("@producer", item.ActorId);
        Add("@correlation", chain?.CorrelationId ?? item.CorrelationId ?? item.EventId);
        Add("@causation", chain?.CausationId ?? item.CausationId);
        Add("@task", item.TaskId);
        Add("@json", payload);
        Add("@depth", chain == null ? 0 : checked(chain.TriggerDepth + 1));
        if (await cmd.ExecuteNonQueryAsync(ct) > 0)
        {
            // A spawn can race a terminal commit. Reconcile on both sides, never before commit.
            var terminal = item.Kind.StartsWith("task.", StringComparison.Ordinal) &&
                Enum.TryParse<WorkspaceTaskStatus>(item.Attributes.GetValueOrDefault("status"), out var status) &&
                TaskStateMachine.IsTerminal(status);
            OutboxCommitInterceptor.Mark(tx, terminal || item.Kind is "agent.spawned" or "agent.reclaimed" ||
                item.Attributes.GetValueOrDefault("reasonCode") == "execution_stopped");
        }

        void Add(string key, object? value)
        {
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = key;
            parameter.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(parameter);
        }
    }

    internal static Task AppendTaskAsync(DbConnection conn, DbTransaction tx, WorkspaceTask task, TaskEvent evt,
        string? actor, CancellationToken ct) =>
        AppendAsync(conn, tx, new("task:" + evt.EventId, task.WorkspaceId, TaskWireMaps.EventTypeToString(evt.EventType),
            $"task/{task.TaskId}/v{task.Version}", ActorKind(actor), Actor(actor), task.TaskId,
            Attributes(task.TaskType, task.Status, task.Priority, evt.DecisionCode), evt.CreatedAtUtc,
            evt.CausationId, evt.CorrelationId), ct);

    // Capture all added ledger entries, including children changed in a cascade, before SaveChanges accepts them.
    internal static async Task SaveTaskChangesAsync(this PlatformDbContext db, string? actor, CancellationToken ct,
        string? actorKind = null)
    {
        var events = db.ChangeTracker.Entries<TaskEventEntity>().Where(x => x.State == EntityState.Added)
            .Select(x => x.Entity).OrderBy(e => e.Sequence).ToArray();
        var tasks = db.WorkspaceTasks.Local.ToDictionary(t => t.TaskId);
        foreach (var evt in events)
        {
            var task = tasks[evt.TaskId];
            // Automatic Goal dispatch advances two versions in one commit. Local EF entry order
            // is unspecified, and the tracked row already holds the final Assigned state.
            var reserved = evt.EventType == TaskEventType.TaskReserved && task.Status == WorkspaceTaskStatus.Assigned;
            var version = reserved ? task.Version - 1 : task.Version;
            var status = reserved ? WorkspaceTaskStatus.Reserved : task.Status;
            await AppendAsync(db, new("task:" + evt.EventId, task.WorkspaceId, TaskWireMaps.EventTypeToString(evt.EventType),
                $"task/{task.TaskId}/v{version}", actorKind ?? ActorKind(actor), Actor(actor), task.TaskId,
                Attributes(task.TaskType, status, task.Priority, evt.DecisionCode ?? task.BlockerKind ?? task.FailureCode),
                evt.CreatedAtUtc, evt.CausationId, evt.CorrelationId), ct);
        }
        await db.SaveChangesAsync(ct);
    }

    internal static Task GateAsync(PlatformDbContext db, WorkspaceTaskEntity task, string gateId, string status,
        int attempt, string actor, string actorKind, DateTimeOffset now, CancellationToken ct, string? reason = null)
    {
        var attributes = Attributes(task.TaskType, task.Status, task.Priority, reason);
        attributes["gateRunId"] = gateId;
        attributes["status"] = status;
        attributes["attempt"] = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return AppendAsync(db, new($"gate:{gateId}:{status}:{attempt}", task.WorkspaceId, "gate." + status,
            $"gate/{gateId}/{status}", actorKind, actor, task.TaskId, attributes, now, gateId, gateId), ct);
    }

    private static string Actor(string? id) => string.IsNullOrWhiteSpace(id) ? "task-service" : id;
    private static string ActorKind(string? id) => string.IsNullOrWhiteSpace(id) ? "system" : "user";

    private static Dictionary<string, string> Attributes(string type, WorkspaceTaskStatus status, TaskPriority priority,
        string? reason) => new()
    {
        ["taskType"] = type, ["status"] = TaskWireMaps.StatusToString(status),
        ["priority"] = TaskWireMaps.PriorityToString(priority), ["reasonCode"] = reason ?? ""
    };
}
