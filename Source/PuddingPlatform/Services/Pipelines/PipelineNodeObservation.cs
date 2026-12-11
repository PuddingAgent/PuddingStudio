using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Pipelines;

internal sealed record NodeActivity(long Sequence, string Type, string Summary, long OccurredAt);
internal sealed record NodeSnapshot(string NodeId, int Attempt, PipelineNodeLifecycleStatus Status,
    TaskPipelineRunStatus RunStatus, string? FiredPort, string? OutputJson, long? StartedAt, long? FinishedAt, long UpdatedAt)
{
    public bool IsTerminal => RunStatus is TaskPipelineRunStatus.Completed or TaskPipelineRunStatus.Cancelled or TaskPipelineRunStatus.Failed
        || Status is PipelineNodeLifecycleStatus.Completed or PipelineNodeLifecycleStatus.Cancelled or PipelineNodeLifecycleStatus.Skipped
            or PipelineNodeLifecycleStatus.Failed or PipelineNodeLifecycleStatus.RolledBack;
}

internal sealed record PipelineNodeObservation(NodeSnapshot Snapshot, List<NodeActivity> Events)
{
    public const int ReplayLimit = 128;

    public static async Task<PipelineNodeObservation?> ReadAsync(PlatformDbContext db, string workspaceId,
        string runId, string nodeId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = """
            SELECT n.attempt, n.status, r.status, a.fired_port, a.output_json, a.started_at, a.finished_at, n.updated_at,
                   e.sequence, e.event_type, e.summary, e.occurred_at
            FROM pipeline_runs r JOIN pipeline_node_runs n USING (run_id)
            LEFT JOIN pipeline_node_attempts a USING (run_id,node_id,attempt)
            LEFT JOIN (SELECT sequence,event_type,summary,occurred_at FROM pipeline_events
                       WHERE run_id=$run AND node_id=$node ORDER BY sequence DESC LIMIT $limit) e ON 1=1
            WHERE r.workspace_id=$workspace AND r.run_id=$run AND n.node_id=$node ORDER BY e.sequence
            """;
        foreach (var (name, value) in new (string, object)[] { ("$workspace", workspaceId), ("$run", runId),
                     ("$node", nodeId), ("$limit", ReplayLimit) })
        {
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            cmd.Parameters.Add(parameter);
        }
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var snapshot = new NodeSnapshot(nodeId, reader.GetInt32(0), (PipelineNodeLifecycleStatus)reader.GetInt32(1),
            (TaskPipelineRunStatus)reader.GetInt32(2), reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt64(5),
            reader.IsDBNull(6) ? null : reader.GetInt64(6), reader.GetInt64(7));
        var events = new List<NodeActivity>();
        do
        {
            if (!reader.IsDBNull(8))
                events.Add(new(reader.GetInt64(8), reader.GetString(9), reader.GetString(10), reader.GetInt64(11)));
        } while (await reader.ReadAsync(ct));
        return new(snapshot, events);
    }
}
