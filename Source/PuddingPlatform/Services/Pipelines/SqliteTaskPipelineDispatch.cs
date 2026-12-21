using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PuddingCode.Pipelines;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    internal const int WorkerLimit = 8;
    internal const int WorkspaceLimit = 4;

    internal int ExecutionLimit => Math.Clamp(_gates?.CurrentValue.PipelineWorkers ?? WorkerLimit, 1, WorkerLimit);

    // 扫描只给出派发建议。手动推进和后台领取都在写事务里重新计算剩余名额。
    // 持久化等待不占计算槽。队列开始执行和核验领取均在写事务中重新检查容量。
    private const string DispatchCapacity = """
        WITH RECURSIVE suspended(run_id) AS (
            SELECT run_id FROM pipeline_runs WHERE status=$paused
            UNION ALL
            SELECT c.child_run_id FROM pipeline_child_runs c JOIN suspended s ON s.run_id=c.parent_run_id
        ), busy AS MATERIALIZED (
            SELECT n.run_id, r.workspace_id FROM pipeline_node_runs n
            JOIN pipeline_runs r USING(run_id)
            WHERE n.status=$claimed OR (n.status=$running AND NOT EXISTS (
                SELECT 1 FROM workflow_dispatches d WHERE d.run=n.run_id AND d.node=n.node_id
                    AND d.generation=n.attempt AND d.executing=0 AND d.state IN ('queued','sent','accepted')))
              OR (n.status=$verifying AND NOT EXISTS (
                SELECT 1 FROM pipeline_verification_waits w WHERE w.run_id=n.run_id
                    AND w.node_id=n.node_id AND w.attempt=n.attempt))
            UNION ALL SELECT run_id,workspace_id FROM workflow_verifier_slots
        ), capacity AS (
            SELECT r.run_id, r.workspace_id, r.updated_at,
                MAX(1, COALESCE(json_extract(r.definition_json,'$.maxConcurrency'),2))
                    - (SELECT COUNT(*) FROM busy b WHERE b.run_id=r.run_id) AS run_free,
                $workspaceLimit - (SELECT COUNT(*) FROM busy b WHERE b.workspace_id=r.workspace_id) AS workspace_free
            FROM pipeline_runs r WHERE r.status=$active
              AND NOT EXISTS (SELECT 1 FROM suspended s WHERE s.run_id=r.run_id)
        ), dispatchable AS (
            SELECT n.run_id, n.node_id, n.attempt, n.status FROM pipeline_node_runs n
            WHERE (n.status=$ready OR (n.status=$deferred AND COALESCE(n.next_eligible_at,0)<=$now))
              AND NOT EXISTS (
                  SELECT 1 FROM pipeline_child_runs c JOIN pipeline_runs child ON child.run_id=c.child_run_id
                  WHERE c.parent_run_id=n.run_id AND c.parent_node_id=n.node_id AND c.parent_attempt=n.attempt
                    AND child.status NOT IN ($done,$failed,$cancelled))
        )
        """;

    private static void BindDispatchParameters(DbCommand cmd, int workers)
    {
        AddParam(cmd, "$active", (int)TaskPipelineRunStatus.Active);
        AddParam(cmd, "$paused", (int)TaskPipelineRunStatus.Paused);
        AddParam(cmd, "$done", (int)TaskPipelineRunStatus.Completed);
        AddParam(cmd, "$failed", (int)TaskPipelineRunStatus.Failed);
        AddParam(cmd, "$cancelled", (int)TaskPipelineRunStatus.Cancelled);
        AddParam(cmd, "$claimed", (int)PipelineNodeLifecycleStatus.Claimed);
        AddParam(cmd, "$running", (int)PipelineNodeLifecycleStatus.Running);
        AddParam(cmd, "$verifying", (int)PipelineNodeLifecycleStatus.Verifying);
        AddParam(cmd, "$ready", (int)PipelineNodeLifecycleStatus.Ready);
        AddParam(cmd, "$deferred", (int)PipelineNodeLifecycleStatus.Deferred);
        AddParam(cmd, "$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        AddParam(cmd, "$workspaceLimit", WorkspaceLimit);
        AddParam(cmd, "$globalLimit", workers);
    }

    // Called *after* provisional verifier claim, inside the same transaction. The new
    // lease is already included in busy. Roll it back if either physical cap is exceeded.
    internal static async Task<bool> FitsVerifierAsync(PlatformDbContext db, string workspace, int workers, CancellationToken ct)
    {
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        cmd.CommandText = DispatchCapacity + """

            SELECT COUNT(*) <= $globalLimit AND COUNT(*) FILTER(WHERE workspace_id=$ws) <= $workspaceLimit FROM busy;
            """;
        BindDispatchParameters(cmd, Math.Clamp(workers, 1, WorkerLimit));
        AddParam(cmd, "$ws", workspace);
        return (long)(await cmd.ExecuteScalarAsync(ct))! == 1;
    }

    internal static async Task<List<string>> ListDispatchSlotsAsync(PlatformDbContext db, int limit, CancellationToken ct, int workers = WorkerLimit)
    {
        var conn = await OpenAsync(db, ct);
        await using var cmd = conn.CreateCommand();
        // 每个运行先取一个节点，再轮到各自的第二个。先过滤到期时间与容量，再截取本轮名额。
        cmd.CommandText = DispatchCapacity + """
            , candidates AS (
                SELECT c.*, ROW_NUMBER() OVER (PARTITION BY c.run_id ORDER BY n.node_id) AS position
                FROM capacity c JOIN dispatchable n USING(run_id)
                WHERE c.run_free>0 AND c.workspace_free>0
            ), ranked AS (
                SELECT *, ROW_NUMBER() OVER (PARTITION BY workspace_id ORDER BY position, updated_at, run_id) AS workspace_position
                FROM candidates WHERE position<=run_free
            )
            SELECT run_id FROM ranked WHERE workspace_position<=workspace_free
            ORDER BY workspace_position, updated_at, run_id
            LIMIT MAX(0, MIN($limit, $globalLimit - (SELECT COUNT(*) FROM busy)));
            """;
        BindDispatchParameters(cmd, workers);
        AddParam(cmd, "$limit", limit);
        var ids = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) ids.Add(reader.GetString(0));
        return ids;
    }

    private async Task<TaskPipelineNodeRunRecord?> ClaimReadyNodeAsync(TaskPipelineRunRecord run, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = DispatchCapacity + """

            SELECT n.node_id, n.attempt, n.status FROM capacity c JOIN dispatchable n USING(run_id)
            WHERE c.run_id=$rid AND c.run_free>0 AND c.workspace_free>0
              AND (SELECT COUNT(*) FROM busy)<$globalLimit
            ORDER BY n.node_id LIMIT 1;
            """;
        BindDispatchParameters(cmd, ExecutionLimit);
        AddParam(cmd, "$rid", run.RunId);
        TaskPipelineNodeRunRecord? node;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            node = run.Nodes.FirstOrDefault(n => n.NodeId == reader.GetString(0)
                && n.Attempt == reader.GetInt32(1) && (int)n.Status == reader.GetInt32(2));
        }
        // 若刚刚由上游交接唤醒，旧快照没有它的交付物，等下一次读取完整运行后再派发。
        if (node is null) return null;
        var claimed = await ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs SET status=$claimed,updated_at=$now
            WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt AND status=$expected;
            """, ct, ("$claimed",(int)PipelineNodeLifecycleStatus.Claimed),
            ("$now",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$rid",run.RunId), ("$nid",node.NodeId),
            ("$attempt",node.Attempt), ("$expected",(int)node.Status));
        if (claimed != 1) return null;
        await tx.CommitAsync(ct);
        return node;
    }
}
