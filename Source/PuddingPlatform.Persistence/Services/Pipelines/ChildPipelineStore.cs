using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPipelineRouting;
using System.Data.Common;
using System.Data;
using System.Text.Json;

namespace PuddingPlatform.Services.Pipelines;

internal static class ChildPipelineStore
{
    internal const int MaxWorkflowDepth = 4;
    internal const int MaxDescendants = 128;

    internal sealed record ChildResult(string RunId, string GraphId, string RevisionId, string Status,
        Dictionary<string, JsonElement> Outputs);

    internal static async Task ExpandWorkflowAsync(DbConnection conn, DbTransaction tx, TaskPipelineRunRecord run,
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
            TaskPipelineStore.AddParam(parents, "$rid", run.RunId);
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
            TaskPipelineStore.AddParam(count, "$root", rootId);
            if (Convert.ToInt32(await count.ExecuteScalarAsync(ct)) + calls.Count > MaxDescendants)
                throw new InvalidOperationException($"本次执行最多可创建 {MaxDescendants} 个子工作流，请缩小拆分范围。");
        }

        var definitions = new Dictionary<string, TaskPipelineDefinitionRecord>(StringComparer.Ordinal);
        foreach (var graphId in plan.GraphIds)
            definitions[graphId] = await PipelineDefinitionStore.ReadDefinitionAsync(conn, tx, run.WorkspaceId, graphId, ct)
                ?? throw new InvalidOperationException($"当前工作区找不到子工作流「{graphId}」，请检查工作流设置。");

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var summary = $"已派发 {calls.Count} 个子工作流，等待全部完成。";
        var changed = await TaskPipelineStore.ExecAsync(conn, tx, """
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
            await TaskPipelineStore.ExecAsync(conn, tx, """
                INSERT INTO pipeline_child_runs(parent_run_id,parent_node_id,parent_attempt,ordinal,child_run_id,root_run_id)
                VALUES($rid,$nid,$attempt,$ordinal,$child,$root);
                """, ct, ("$rid",run.RunId), ("$nid",node.NodeId), ("$attempt",node.Attempt),
                ("$ordinal",i), ("$child",childId), ("$root",rootId));
            await PipelineRunWriter.InsertRunAsync(conn, tx, definition, new StartPipelineRunRequest
            {
                WorkspaceId = run.WorkspaceId, TaskId = run.TaskId, RootSessionId = run.RootSessionId,
                Actor = run.CreatedBy, GraphId = graphId, InputPayloadJson = input,
                Title = $"{definition.Title} · {i + 1}/{calls.Count}",
                DefaultNodeRouteKey = run.DefaultNodeRouteKey, DefaultCheckerRouteKey = run.DefaultCheckerRouteKey
            }, ct, childId);
            manifest.Add(new { runId = childId, graphId, revisionId = definition.RevisionId });
        }
        await TaskPipelineStore.ExecAsync(conn, tx, """
            UPDATE pipeline_node_attempts SET output_json=$manifest WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt;
            """, ct, ("$manifest",JsonSerializer.Serialize(new { count = manifest.Count, results = manifest })),
            ("$rid",run.RunId), ("$nid",node.NodeId), ("$attempt",node.Attempt));
        await TaskPipelineStore.AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.NodeDeferred, node.NodeId, "system", summary, now, ct);
    }

    internal static async Task<List<ChildResult>> ReadChildrenAsync(DbConnection conn, DbTransaction tx, string runId,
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
        TaskPipelineStore.AddParam(cmd, "$rid", runId);
        TaskPipelineStore.AddParam(cmd, "$nid", node.NodeId);
        TaskPipelineStore.AddParam(cmd, "$attempt", node.Attempt);
        TaskPipelineStore.AddParam(cmd, "$done", (int)PipelineNodeLifecycleStatus.Completed);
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

    internal static JsonElement? TryParseJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonSerializer.Deserialize<JsonElement>(text); }
        catch (JsonException) { return null; }
    }

    internal static JsonElement ParseJsonOrText(string text) => TryParseJson(text) ?? JsonSerializer.SerializeToElement(text);

    internal static PipelineExpressionContext ExpressionContext(TaskPipelineRunRecord run, string nodeId, string upstream)
    {
        var selected = run.EdgeDecisions.Where(e => e.Decision == nameof(PipelineEdgeDecision.Taken))
            .Select(e => e.EdgeId).ToHashSet(StringComparer.Ordinal);
        var incoming = run.Definition!.Edges.Where(e => selected.Contains(e.EdgeId)).ToLookup(e => e.ToNodeId);
        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(nodeId);
        while (queue.TryDequeue(out var id))
            foreach (var edge in incoming[id])
                if (ancestors.Add(edge.FromNodeId)) queue.Enqueue(edge.FromNodeId);
        return new()
        {
            Input = ParseJsonOrText(run.InputPayloadJson ?? ""), RunId = run.RunId, NodeId = nodeId, Upstream = upstream,
            Outputs = run.Nodes.Where(n => ancestors.Contains(n.NodeId) && n.OutputJson is not null)
                .ToDictionary(n => n.NodeId, n => JsonSerializer.Deserialize<JsonElement>(n.OutputJson!), StringComparer.Ordinal)
        };
    }

    internal static IReadOnlyList<TaskPipelineHandoffRecord> CollectUpstreamHandoffs(TaskPipelineRunRecord run, string nodeId)
    {
        var upstreamIds = run.Definition!.Edges
            .Where(e => e.ToNodeId == nodeId)
            .Select(e => e.FromNodeId)
            .ToHashSet(StringComparer.Ordinal);
        return run.Handoffs
            .Where(h => upstreamIds.Contains(h.FromNodeId) && h.ToNodeIds.Contains(nodeId) && h.Status == "committed")
            .Select(h =>
            {
                var edges = run.Definition.Edges.Where(e => e.FromNodeId == h.FromNodeId && e.ToNodeId == nodeId
                    && run.EdgeDecisions.Any(d => d.EdgeId == e.EdgeId && d.Decision == nameof(PipelineEdgeDecision.Taken)));
                var context = ExpressionContext(run, nodeId, h.SummaryMarkdown);
                var instructions = edges.Where(e => !string.IsNullOrWhiteSpace(e.HandoffTemplate))
                    .Select(e => PipelineTemplateRenderer.Render(e.HandoffTemplate!, context));
                return h with { DownstreamMessageMarkdown = string.Join("\n", instructions.Prepend(h.DownstreamMessageMarkdown).Where(t => t.Length > 0)) };
            })
            .ToArray();
    }
}
