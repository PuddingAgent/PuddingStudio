using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingWorkspaceIsolation.Contracts;
using System.Data.Common;
using System.Text.Json;

namespace PuddingPlatform.Services.Pipelines;

internal static class WorkflowPlanStore
{
    internal static IQueryable<string> PreviousSlots(
        PlatformDbContext db, string workspace, string id)
        => db.Database.SqlQuery<string>($"""
            SELECT slots AS Value FROM task_workflow_plans WHERE workspace_id={workspace} AND task_id={id}
            ORDER BY delivery_revision DESC LIMIT 1
            """);

    internal static Task<int> WritePlanAsync(
        PlatformDbContext db, string workspace, string id, long revision, string slotsJson, string? policyHash,
        DateTimeOffset? policyWorkflowDeadline, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_workflow_plans(workspace_id,task_id,delivery_revision,slots,policy_hash,deadline)
            VALUES({workspace},{id},{revision},{slotsJson},{policyHash},{policyWorkflowDeadline})
            """, ct);

    internal static Task<int> WriteLinkAsync(
        PlatformDbContext db, string workspace, string id, long revision, string? replaced, string slotSlotId,
        bool slotRequired, string slotRunId, string slotRevisionId, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
                INSERT INTO task_workflow_links(workspace_id,task_id,delivery_revision,slot_id,required,run_id,revision_id,replaces_run_id)
                VALUES({workspace},{id},{revision},{slotSlotId},{slotRequired},{slotRunId},{slotRevisionId},{replaced})
                """, ct);

    internal static IQueryable<string> PreviousGraph(
        PlatformDbContext db, PipelineTriggerEventEnvelope envelope, string? chain)
        => db.Database.SqlQuery<string>($"""
                SELECT graph_id AS Value FROM pipeline_runs
                WHERE workspace_id={envelope.WorkspaceId} AND correlation_id={chain}
                """);

    internal static IQueryable<int> BoundRun(
        PlatformDbContext db, TaskPipelineRunRecord run, string policyHash)
        => db.Database.SqlQuery<int>($"""
            SELECT 1 AS Value FROM task_workflow_links l
            JOIN task_workflow_plans p USING(workspace_id,task_id,delivery_revision)
            JOIN workspace_tasks t USING(workspace_id,task_id,delivery_revision)
            WHERE l.run_id={run.RunId} AND l.workspace_id={run.WorkspaceId} AND l.task_id={run.TaskId}
              AND l.required=1 AND l.revision_id={run.RevisionId} AND p.policy_hash={policyHash}
              AND t.current_gate_run_id IS NULL AND t.active_assignment_id IS NULL
              AND t.status IN ({(int)WorkspaceTaskStatus.Ready},{(int)WorkspaceTaskStatus.NeedsReview})
            """);

    internal static Task<int> SubmitNodeAsync(
        PlatformDbContext db, string? head, TaskPipelineNodeRunRecord node, long now, TaskPipelineRunRecord run,
        WorkspaceIsolationLease lease, string gateGateRunId, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_node_runs SET status={(int)PipelineNodeLifecycleStatus.Verifying},head_commit_sha={head},
                verification_loop_count={node.Attempt},last_verification_reason='workflow.verifying',
                last_verification_summary={gateGateRunId},updated_at={now}
            WHERE run_id={run.RunId} AND node_id={node.NodeId} AND attempt={node.Attempt}
              AND status={(int)PipelineNodeLifecycleStatus.Running} AND lease_id={lease.LeaseId}
            """, ct);

    internal static Task<int> InsertWaitAsync(
        PlatformDbContext db, TaskPipelineRunRecord run, TaskPipelineNodeRunRecord node, string? head,
        WorkspaceIsolationLease lease, PipelineNodeAgentTurnResult turn, string gateGateRunId,
        DateTimeOffset policyWorkflowDeadline, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO pipeline_verification_waits(wait_id,run_id,node_id,attempt,commit_sha,worktree)
            VALUES({gateGateRunId},{run.RunId},{node.NodeId},{node.Attempt},{head},{lease.WorkingDirectoryPath});
            UPDATE gate_runs SET deadline_utc={policyWorkflowDeadline} WHERE gate_run_id={gateGateRunId};
            UPDATE pipeline_node_attempts SET sub_agent_run_id={turn.SubAgentRunId},actual_sub_session_id={turn.ActualSubSessionId}
              WHERE run_id={run.RunId} AND node_id={node.NodeId} AND attempt={node.Attempt}
            """, ct);

    internal static async Task<PipelineTriggerDispatchResult?> ReadDeliveryAsync(
        DbConnection conn, DbTransaction tx, PipelineTriggerEventEnvelope envelope, CancellationToken ct)
    {
        await using (var dup = conn.CreateCommand())
        {
            dup.Transaction = tx;
            dup.CommandText = "SELECT event_id, triggered_runs_json FROM pipeline_trigger_deliveries WHERE workspace_id = $ws AND idempotency_key = $ik;";
            TaskPipelineStore.AddParam(dup, "$ws", envelope.WorkspaceId);
            TaskPipelineStore.AddParam(dup, "$ik", envelope.IdempotencyKey);
            await using var reader = await dup.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var prevRuns = JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? Array.Empty<string>();
                return new PipelineTriggerDispatchResult
                {
                    EventId = reader.GetString(0),
                    Deduplicated = true,
                    TriggeredRunIds = prevRuns
                };
            }
        }
        return null;
    }

    internal static async Task InsertDeliveryAsync(
        DbConnection conn, DbTransaction tx, PipelineTriggerEventEnvelope envelope, List<string> runIds, CancellationToken ct)
    {
        await using (var record = conn.CreateCommand())
        {
            record.Transaction = tx;
            record.CommandText = """
                INSERT INTO pipeline_trigger_deliveries (
                    workspace_id, idempotency_key, event_id, triggered_runs_json, occurred_at,
                    event_type, source_kind, source_adapter, payload_json)
                VALUES ($ws, $ik, $eid, $runs, $at, $et, $sk, $sa, $pj);
                """;
            TaskPipelineStore.AddParam(record, "$ws", envelope.WorkspaceId);
            TaskPipelineStore.AddParam(record, "$ik", envelope.IdempotencyKey);
            TaskPipelineStore.AddParam(record, "$eid", envelope.EventId);
            TaskPipelineStore.AddParam(record, "$runs", JsonSerializer.Serialize(runIds));
            TaskPipelineStore.AddParam(record, "$at", envelope.OccurredAtUtc.ToUnixTimeMilliseconds());
            TaskPipelineStore.AddParam(record, "$et", envelope.EventType);
            TaskPipelineStore.AddParam(record, "$sk", (int)envelope.SourceKind);
            TaskPipelineStore.AddParam(record, "$sa", envelope.SourceAdapter);
            TaskPipelineStore.AddParam(record, "$pj", envelope.PayloadJson);
            await record.ExecuteNonQueryAsync(ct);
        }
    }

    internal static async Task<List<TaskPipelineDefinitionRecord>> ListDefinitionsAsync(
        DbConnection conn, string workspaceId, CancellationToken ct)
    {
        var list = new List<TaskPipelineDefinitionRecord>();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT graph_id, workspace_id, title, objective, current_revision, revision_id,
                   definition_json, created_by, created_at, updated_at
            FROM pipeline_definitions
            WHERE workspace_id = $ws
            ORDER BY updated_at DESC;
            """;
        TaskPipelineStore.AddParam(cmd, "$ws", workspaceId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(PipelineDefinitionStore.ReadDefinition(reader));
        return list;
    }
}
