using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    private const int MaxWorkflowDepth = 4;
    private const int MaxDescendants = 128;

    private sealed record ChildResult(string RunId, string GraphId, string RevisionId, string Status,
        Dictionary<string, JsonElement> Outputs);

    private async Task<bool> ExecuteWorkflowCallAsync(TaskPipelineRunRecord run, TaskPipelineNodeRunRecord node,
        PipelineNodeSpec spec, WorkspaceIsolationLease lease, CancellationToken ct)
    {
        // 首次执行只负责把计划和子运行一起落库。等待期间父节点不占用执行名额。
        // 恢复时以已保存的子运行清单为准，不能按最新模板重拆需求。
        List<ChildResult> children;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var conn = await OpenAsync(db, ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var tx = transaction.GetDbTransaction();
            children = await ReadChildrenAsync(conn, tx, run.RunId, node, ct);
            if (children.Count == 0)
            {
                await CheckTaskDependenciesAsync(db, run.WorkspaceId, run.TaskId, ct);
                await ExpandWorkflowAsync(conn, tx, run, node, spec, ct);
                await transaction.CommitAsync(ct);
                return true;
            }
            await transaction.CommitAsync(ct);
        }

        var failed = children.Where(c => c.Status != nameof(TaskPipelineRunStatus.Completed)).ToArray();
        var summary = failed.Length == 0
            ? $"已汇总 {children.Count} 个子工作流的结果。"
            : $"有 {failed.Length} 个子工作流未完成，请检查 " + string.Join("、", failed.Select(c => c.RunId));
        var output = JsonSerializer.Serialize(new { count = children.Count, results = children }, PipelineDslJson.Options);
        return await CompleteDeterministicOrBranchComponentAsync(run, spec with { ApprovalGateMode = node.ApprovalGateMode },
            lease, failed.Length == 0, failed.Length == 0 ? "completed" : "failed", summary,
            failed.Length == 0 ? "workflow.joined" : "workflow.child_failed", output, ct);
    }

    private static async Task ExpandWorkflowAsync(DbConnection conn, DbTransaction tx, TaskPipelineRunRecord run,
        TaskPipelineNodeRunRecord node, PipelineNodeSpec spec, CancellationToken ct)
    {
        var plan = PipelineWorkflowCall.Parse(run.GraphId, spec.Config);
        var context = ExpressionContext(run, node.NodeId, "");
        var calls = plan.Expand(context);
        var lineage = new HashSet<string>(StringComparer.Ordinal);
        var rootId = run.RunId;
        await using (var parents = conn.CreateCommand())
        {
            parents.Transaction = tx;
            parents.CommandText = """
                WITH RECURSIVE lineage(run_id) AS (
                    SELECT $rid UNION ALL
                    SELECT c.parent_run_id FROM pipeline_child_runs c JOIN lineage l ON c.child_run_id=l.run_id
                )
                SELECT r.graph_id, COALESCE(c.root_run_id,r.run_id) FROM lineage l
                JOIN pipeline_runs r USING(run_id) LEFT JOIN pipeline_child_runs c ON c.child_run_id=l.run_id;
                """;
            AddParam(parents, "$rid", run.RunId);
            await using var reader = await parents.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                lineage.Add(reader.GetString(0));
                rootId = reader.GetString(1);
            }
        }
        if (lineage.Count > MaxWorkflowDepth || plan.GraphIds.Any(lineage.Contains))
            throw new InvalidOperationException($"工作流不能循环调用或嵌套超过 {MaxWorkflowDepth} 层。");
        await using (var count = conn.CreateCommand())
        {
            count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM pipeline_child_runs WHERE root_run_id=$root";
            AddParam(count, "$root", rootId);
            if (Convert.ToInt32(await count.ExecuteScalarAsync(ct)) + calls.Count > MaxDescendants)
                throw new InvalidOperationException($"本次执行最多可创建 {MaxDescendants} 个子工作流，请缩小拆分范围。");
        }

        var definitions = new Dictionary<string, TaskPipelineDefinitionRecord>(StringComparer.Ordinal);
        foreach (var graphId in plan.GraphIds)
            definitions[graphId] = await ReadDefinitionAsync(conn, tx, run.WorkspaceId, graphId, ct)
                ?? throw new InvalidOperationException($"当前工作区找不到子工作流「{graphId}」，请检查工作流设置。");

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var summary = $"已派发 {calls.Count} 个子工作流，等待全部完成。";
        var changed = await ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs SET status=$waiting, next_eligible_at=NULL, updated_at=$now,
                last_verification_reason='workflow.waiting', last_verification_summary=$summary
            WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt AND status=$running;
            """, ct, ("$waiting",(int)PipelineNodeLifecycleStatus.Deferred), ("$now",now), ("$summary",summary),
            ("$rid",run.RunId), ("$nid",node.NodeId), ("$attempt",node.Attempt), ("$running",(int)PipelineNodeLifecycleStatus.Running));
        if (changed != 1) return;

        // 只把本次交接的直接上游结果交给下游，避免每层复制整棵执行树。
        var sources = CollectUpstreamHandoffs(run, spec.NodeId).Select(h => h.FromNodeId).ToHashSet(StringComparer.Ordinal);
        var outputs = context.Outputs.Where(pair => sources.Contains(pair.Key)).ToDictionary(StringComparer.Ordinal);
        var manifest = new List<object>();
        for (var i = 0; i < calls.Count; i++)
        {
            var (graphId, item) = calls[i];
            var definition = definitions[graphId];
            var input = JsonSerializer.Serialize(new
            {
                parentRunId = run.RunId, parentNodeId = node.NodeId, index = i, item,
                input = context.Input,
                outputs = item is null ? outputs : null
            });
            var childId = $"prun_{Guid.NewGuid():N}"[..24];
            await ExecAsync(conn, tx, """
                INSERT INTO pipeline_child_runs(parent_run_id,parent_node_id,parent_attempt,ordinal,child_run_id,root_run_id)
                VALUES($rid,$nid,$attempt,$ordinal,$child,$root);
                """, ct, ("$rid",run.RunId), ("$nid",node.NodeId), ("$attempt",node.Attempt),
                ("$ordinal",i), ("$child",childId), ("$root",rootId));
            await InsertRunAsync(conn, tx, definition, new StartPipelineRunRequest
            {
                WorkspaceId = run.WorkspaceId, TaskId = run.TaskId, RootSessionId = run.RootSessionId,
                Actor = run.CreatedBy, GraphId = graphId, InputPayloadJson = input,
                Title = $"{definition.Title} · {i + 1}/{calls.Count}",
                DefaultNodeRouteKey = run.DefaultNodeRouteKey, DefaultCheckerRouteKey = run.DefaultCheckerRouteKey
            }, ct, childId);
            manifest.Add(new { runId = childId, graphId, revisionId = definition.RevisionId });
        }
        await ExecAsync(conn, tx, """
            UPDATE pipeline_node_attempts SET output_json=$manifest WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt;
            """, ct, ("$manifest",JsonSerializer.Serialize(new { count = manifest.Count, results = manifest })),
            ("$rid",run.RunId), ("$nid",node.NodeId), ("$attempt",node.Attempt));
        await AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.NodeDeferred, node.NodeId, "system", summary, now, ct);
    }

    private static async Task<List<ChildResult>> ReadChildrenAsync(DbConnection conn, DbTransaction tx, string runId,
        TaskPipelineNodeRunRecord node, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT c.child_run_id, r.graph_id, r.revision_id, r.status, n.node_id, a.output_json
            FROM pipeline_child_runs c JOIN pipeline_runs r ON r.run_id=c.child_run_id
            LEFT JOIN pipeline_node_runs n ON n.run_id=r.run_id AND n.status=$done
            LEFT JOIN pipeline_node_attempts a ON a.run_id=n.run_id AND a.node_id=n.node_id AND a.attempt=n.attempt
            WHERE c.parent_run_id=$rid AND c.parent_node_id=$nid AND c.parent_attempt=$attempt
            ORDER BY c.ordinal,n.node_id;
            """;
        AddParam(cmd, "$rid", runId);
        AddParam(cmd, "$nid", node.NodeId);
        AddParam(cmd, "$attempt", node.Attempt);
        AddParam(cmd, "$done", (int)PipelineNodeLifecycleStatus.Completed);
        var results = new List<ChildResult>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetString(0);
            if (results.Count == 0 || results[^1].RunId != id)
                results.Add(new(id, reader.GetString(1), reader.GetString(2),
                    ((TaskPipelineRunStatus)reader.GetInt32(3)).ToString(), new(StringComparer.Ordinal)));
            if (!reader.IsDBNull(5))
                results[^1].Outputs[reader.GetString(4)] = JsonSerializer.Deserialize<JsonElement>(reader.GetString(5));
        }
        return results;
    }

    private static async Task CancelChildRunsAsync(DbConnection conn, DbTransaction tx, string parentId,
        string? nodeId, long now, CancellationToken ct)
    {
        const string descendants = """
            WITH RECURSIVE children(run_id) AS (
                SELECT child_run_id FROM pipeline_child_runs WHERE parent_run_id=$parent AND ($node IS NULL OR parent_node_id=$node)
                UNION ALL
                SELECT c.child_run_id FROM pipeline_child_runs c JOIN children p ON c.parent_run_id=p.run_id
            )

            """;
        await ExecAsync(conn, tx, descendants + """
            UPDATE pipeline_runs SET status=$cancel, completed_at=$now, updated_at=$now
            WHERE run_id IN children AND status NOT IN ($done,$failed,$cancel);
            """ + "\n" + descendants + """
            UPDATE pipeline_node_runs SET status=$cancelNode, updated_at=$now
            WHERE run_id IN (SELECT run_id FROM pipeline_runs WHERE run_id IN children AND status=$cancel)
              AND status NOT IN ($doneNode,$failedNode,$cancelNode);
            """, ct, ("$parent",parentId), ("$node",nodeId), ("$now",now),
            ("$cancel",(int)TaskPipelineRunStatus.Cancelled), ("$done",(int)TaskPipelineRunStatus.Completed),
            ("$failed",(int)TaskPipelineRunStatus.Failed), ("$cancelNode",(int)PipelineNodeLifecycleStatus.Cancelled),
            ("$doneNode",(int)PipelineNodeLifecycleStatus.Completed), ("$failedNode",(int)PipelineNodeLifecycleStatus.Failed));
    }
}
