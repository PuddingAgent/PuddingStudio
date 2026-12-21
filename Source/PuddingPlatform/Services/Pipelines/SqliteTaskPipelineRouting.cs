using System.Data.Common;
using System.Text.Json;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy;
using PuddingPipelinePolicy.Contracts;
using PuddingPipelineRouting;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    // Older definitions named the successful exit "completed" even on typed operator nodes.
    // Expand only stored definitions. Explicit sourcePort and newly submitted DSL remain strict.
    private static PipelineGraphDocument ReadStoredGraph(string json)
    {
        var graph = JsonSerializer.Deserialize<PipelineGraphDocument>(json, PipelineDslJson.Options)!;
        var nodes = graph.Nodes.ToDictionary(n => n.NodeId, StringComparer.Ordinal);
        var ids = graph.Edges.Select(e => e.EdgeId).ToHashSet(StringComparer.Ordinal);
        var edges = new List<PipelineEdgeSpec>();
        foreach (var edge in graph.Edges)
        {
            if (edge.SourcePort is not null || edge.EffectiveSourcePort != "completed" || !nodes.TryGetValue(edge.FromNodeId, out var node))
            {
                edges.Add(edge);
                continue;
            }
            var legal = PipelinePortCatalog.GetOutputPorts(node.Kind, node.Config);
            if (legal.Any(p => p.Id == "completed"))
            {
                edges.Add(edge);
                continue;
            }
            var expected = node.Config.GetValueOrDefault("expectedChoice");
            var selected = node.Kind.ToLowerInvariant() switch
            {
                "classifier" when !string.IsNullOrWhiteSpace(expected) => [PipelineOperatorOutput.Classifier(node.Config,expected).FiredPort],
                "classifier" => legal.Select(p => p.Id).Where(id => id != "failed").ToArray(),
                "judge" or "condition" => ["true"],
                "scorer" => ["pass"],
                "counter" => ["withinLimit"],
                _ => new[] { "completed" }
            };
            for (var index = 0; index < selected.Length; index++)
            {
                var id = edge.EdgeId;
                if (index > 0)
                {
                    id += "_port" + index;
                    while (!ids.Add(id)) id += "_";
                }
                edges.Add(edge with { EdgeId = id, SourcePort = selected[index] });
            }
        }
        return graph with { Edges = edges };
    }

    internal static async Task RecoverInterruptedNodesAsync(PuddingPlatform.Data.PlatformDbContext db, long startedBefore, CancellationToken ct)
    {
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var runs = new List<string>();
        await using (var query = conn.CreateCommand())
        {
            query.Transaction = tx;
            query.CommandText = """
                SELECT DISTINCT n.run_id FROM pipeline_node_runs n JOIN pipeline_runs r USING(run_id)
                WHERE n.status IN ($claim,$running,$verify) AND n.updated_at < $start AND r.status NOT IN ($cancel,$done)
                  AND NOT EXISTS (SELECT 1 FROM workflow_dispatches d WHERE d.run=n.run_id AND d.node=n.node_id
                    AND d.generation=n.attempt);
                """;
            AddParam(query,"$claim",(int)PipelineNodeLifecycleStatus.Claimed);
            AddParam(query,"$running",(int)PipelineNodeLifecycleStatus.Running);
            AddParam(query,"$verify",(int)PipelineNodeLifecycleStatus.Verifying);
            AddParam(query,"$cancel",(int)TaskPipelineRunStatus.Cancelled);
            AddParam(query,"$done",(int)TaskPipelineRunStatus.Completed);
            AddParam(query,"$start",startedBefore);
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) runs.Add(reader.GetString(0));
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var id in runs)
        {
            await ExecAsync(conn,tx,"""
                UPDATE pipeline_node_runs SET
                    last_question_for_human=CASE WHEN status=$claim OR lower(kind)='workflow' THEN NULL ELSE '执行期间服务重启，请核对已产生的结果后恢复。' END,
                    status=CASE WHEN status=$claim OR lower(kind)='workflow' THEN $ready ELSE $human END,updated_at=$now
                WHERE run_id=$rid AND status IN ($claim,$running,$verify) AND updated_at < $start
                  AND NOT EXISTS(SELECT 1 FROM workflow_dispatches d WHERE d.run=pipeline_node_runs.run_id
                      AND d.node=pipeline_node_runs.node_id AND d.generation=pipeline_node_runs.attempt)
                  AND NOT (status=$verify AND EXISTS(SELECT 1 FROM pipeline_verification_waits w
                      WHERE w.run_id=pipeline_node_runs.run_id AND w.node_id=pipeline_node_runs.node_id
                        AND w.attempt=pipeline_node_runs.attempt));
                """,ct, ("$rid",id), ("$start",startedBefore), ("$now",now), ("$claim",(int)PipelineNodeLifecycleStatus.Claimed),
                ("$running",(int)PipelineNodeLifecycleStatus.Running), ("$verify",(int)PipelineNodeLifecycleStatus.Verifying),
                ("$ready",(int)PipelineNodeLifecycleStatus.Ready), ("$human",(int)PipelineNodeLifecycleStatus.AwaitingHumanInput));
            await RecomputeRunStatusInternalAsync(conn,tx,null,id,now,ct);
        }
        await tx.CommitAsync(ct);
    }

    private static async Task<List<TaskPipelineEdgeRunRecord>> ReadCurrentEdgesAsync(
        DbConnection conn, DbTransaction? tx, string runId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        if (tx is not null) cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT e.edge_id,e.from_node_id,e.attempt,e.decision FROM pipeline_edge_decisions e
            JOIN pipeline_node_runs n ON n.run_id=e.run_id AND n.node_id=e.from_node_id AND n.attempt=e.attempt
            WHERE e.run_id=$rid;
            """;
        AddParam(cmd,"$rid",runId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var records = new List<TaskPipelineEdgeRunRecord>();
        while (await reader.ReadAsync(ct))
            records.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2),
                ((PipelineEdgeDecision)reader.GetInt32(3)).ToString()));
        return records;
    }

    private static async Task<PipelineNodeLifecycleStatus?> SettlePortAsync(DbConnection conn, DbTransaction tx, PipelineGraphDocument doc,
        string runId, string sourceId, string port, long now, CancellationToken ct)
    {
        await using (var legacy = conn.CreateCommand())
        {
            legacy.Transaction = tx;
            legacy.CommandText = """
                SELECT n.node_id,n.attempt,n.status,h.to_node_ids_json
                FROM pipeline_node_runs n LEFT JOIN pipeline_node_attempts a USING(run_id,node_id,attempt)
                LEFT JOIN pipeline_handoff_envelopes h ON h.run_id=n.run_id AND h.from_node_id=n.node_id AND h.status='committed'
                WHERE n.run_id=$rid AND a.run_id IS NULL AND n.status IN ($completed,$failed,$skip)
                    AND NOT EXISTS(SELECT 1 FROM pipeline_edge_decisions d WHERE d.run_id=n.run_id AND d.from_node_id=n.node_id AND d.attempt=n.attempt);
                """;
            AddParam(legacy,"$rid",runId);
            AddParam(legacy,"$completed",(int)PipelineNodeLifecycleStatus.Completed);
            AddParam(legacy,"$failed",(int)PipelineNodeLifecycleStatus.Failed);
            AddParam(legacy,"$skip",(int)PipelineNodeLifecycleStatus.Skipped);
            var prior = new List<(string Id,int Attempt,PipelineNodeLifecycleStatus Status,string[] Targets)>();
            await using (var reader = await legacy.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    prior.Add((reader.GetString(0),reader.GetInt32(1),(PipelineNodeLifecycleStatus)reader.GetInt32(2),
                        reader.IsDBNull(3) ? [] : JsonSerializer.Deserialize<string[]>(reader.GetString(3)) ?? []));
            foreach (var node in prior)
                foreach (var edge in doc.Edges.Where(e => e.FromNodeId == node.Id && !PipelinePortCatalog.IsLoopbackCapableEdge(e)))
                {
                    bool taken = node.Status == PipelineNodeLifecycleStatus.Failed ? edge.EffectiveSourcePort == "failed"
                        : node.Status == PipelineNodeLifecycleStatus.Completed && node.Targets.Contains(edge.ToNodeId)
                            && PipelineEdgeOutcomes.IsForwardCompletionOutcome(edge.Outcome);
                    await ExecAsync(conn,tx,"INSERT INTO pipeline_edge_decisions(run_id,edge_id,from_node_id,attempt,decision) VALUES($rid,$edge,$node,$attempt,$decision)",
                        ct, ("$rid",runId), ("$edge",edge.EdgeId), ("$node",node.Id), ("$attempt",node.Attempt),
                        ("$decision",(int)(taken ? PipelineEdgeDecision.Taken : PipelineEdgeDecision.Pruned)));
                }
        }
        var current = (await ReadCurrentEdgesAsync(conn, tx, runId, ct))
            .ToDictionary(e => e.EdgeId, e => Enum.Parse<PipelineEdgeDecision>(e.Decision), StringComparer.Ordinal);
        var states = new Dictionary<string, (int Attempt, PipelineNodeLifecycleStatus Status, PipelineApprovalGateMode Gate)>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT node_id,attempt,status,approval_gate_mode FROM pipeline_node_runs WHERE run_id=$rid";
            AddParam(cmd,"$rid",runId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                states.Add(reader.GetString(0), (reader.GetInt32(1),(PipelineNodeLifecycleStatus)reader.GetInt32(2),(PipelineApprovalGateMode)reader.GetInt32(3)));
        }
        var retries = new Dictionary<string,int>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT edge_id,COUNT(*) FROM pipeline_edge_decisions WHERE run_id=$rid AND decision=$retry GROUP BY edge_id";
            AddParam(cmd,"$rid",runId);
            AddParam(cmd,"$retry",(int)PipelineEdgeDecision.Retry);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) retries.Add(reader.GetString(0),reader.GetInt32(1));
        }
        var pending = states.Where(p => p.Value.Status == PipelineNodeLifecycleStatus.Pending)
            .Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        var edges = doc.Edges.ToDictionary(e => e.EdgeId, StringComparer.Ordinal);
        var plan = new PipelinePortRouter(doc).Settle(sourceId, port, current, pending, retries);
        foreach (var (edgeId, decision) in plan.EdgeDecisions)
        {
            var from = edges[edgeId].FromNodeId;
            await ExecAsync(conn, tx, """
                INSERT INTO pipeline_edge_decisions(run_id,edge_id,from_node_id,attempt,decision)
                VALUES($rid,$edge,$from,$attempt,$decision)
                """,ct, ("$rid",runId), ("$edge",edgeId), ("$from",from),
                ("$attempt",states[from].Attempt), ("$decision",(int)decision));
        }
        if (plan.ExhaustedEdges.Count > 0)
        {
            var node = doc.Nodes.First(n => n.NodeId == sourceId);
            var status = node.CompletionGate.ExhaustionBehavior == PipelineExhaustionBehavior.AwaitHuman
                ? PipelineNodeLifecycleStatus.AwaitingHumanInput : PipelineNodeLifecycleStatus.Failed;
            var reason = $"回环达到重试上限 · {string.Join(", ", plan.ExhaustedEdges)}";
            await ExecAsync(conn, tx, """
                UPDATE pipeline_node_runs SET status=$st, last_verification_reason='loop.exhausted',last_verification_summary=$reason,
                    last_question_for_human=$question,updated_at=$now WHERE run_id=$rid AND node_id=$id;
                UPDATE pipeline_handoff_envelopes SET status='superseded',updated_at=$now WHERE run_id=$rid AND from_node_id=$id;
                """, ct, ("$rid",runId), ("$id",sourceId), ("$st",(int)status), ("$now",now),
                ("$reason",reason), ("$question",status == PipelineNodeLifecycleStatus.AwaitingHumanInput ? reason : null));
            await AppendEventInternalAsync(conn,tx,runId,TaskPipelineEventTypes.OutcomeRouted,sourceId,"system",reason,now,ct);
            return status;
        }
        foreach (var id in plan.ResetNodes)
        {
            await CancelChildRunsAsync(conn, tx, runId, id, now, ct);
            var status = plan.RetryTargets.Contains(id) ? PipelineCompletionGateEvaluator.ResolveInitialDispatchStatus(states[id].Gate)
                : PipelineNodeLifecycleStatus.Pending;
            await ExecAsync(conn,tx,"""
                UPDATE pipeline_node_runs SET attempt=attempt+1,status=$st,verification_loop_count=0,
                    consecutive_no_progress_count=0,last_evidence_fingerprint=NULL,last_question_for_human=NULL,
                    next_eligible_at=NULL,last_reply=NULL,last_verification_decision=NULL,last_verification_reason=NULL,last_verification_summary=NULL,
                    lease_id=NULL,working_directory_path=NULL,git_branch_name=NULL,base_commit_sha=NULL,head_commit_sha=NULL,shared_from_lease_id=NULL,updated_at=$now WHERE run_id=$rid AND node_id=$id;
                UPDATE pipeline_handoff_envelopes SET status='superseded',updated_at=$now WHERE run_id=$rid AND from_node_id=$id;
                """,ct, ("$rid",runId), ("$id",id), ("$st",(int)status), ("$now",now));
        }
        foreach (var id in plan.ReadyNodes.Concat(plan.SkippedNodes))
        {
            var status = plan.SkippedNodes.Contains(id) ? PipelineNodeLifecycleStatus.Skipped
                : PipelineCompletionGateEvaluator.ResolveInitialDispatchStatus(states[id].Gate);
            await ExecAsync(conn,tx,"UPDATE pipeline_node_runs SET status=$st,updated_at=$now WHERE run_id=$rid AND node_id=$id AND status=$pending",
                ct, ("$rid",runId), ("$id",id), ("$st",(int)status), ("$now",now), ("$pending",(int)PipelineNodeLifecycleStatus.Pending));
            var eventType = status switch
            {
                PipelineNodeLifecycleStatus.Skipped => "pipeline.node.skipped",
                PipelineNodeLifecycleStatus.AwaitingStartApproval => TaskPipelineEventTypes.NodeAwaitingStartApproval,
                _ => TaskPipelineEventTypes.NodeReady
            };
            await AppendEventInternalAsync(conn,tx,runId,eventType,id,"system",$"节点 {id} · {status}",now,ct);
        }
        foreach (var (edgeId, decision) in plan.EdgeDecisions.Where(e => e.Value is PipelineEdgeDecision.Taken or PipelineEdgeDecision.Retry))
            await AppendEventInternalAsync(conn,tx,runId,TaskPipelineEventTypes.OutcomeRouted,sourceId,"system",
                $"{sourceId} [{port}] → {edges[edgeId].ToNodeId} · {decision}",now,ct);
        return null;
    }

    private static JsonElement? TryParseJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonSerializer.Deserialize<JsonElement>(text); }
        catch (JsonException) { return null; }
    }

    private static JsonElement ParseJsonOrText(string text) => TryParseJson(text) ?? JsonSerializer.SerializeToElement(text);

    private static PipelineExpressionContext ExpressionContext(TaskPipelineRunRecord run, string nodeId, string upstream)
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

    private static PipelineOperatorOutput? ResolveOperator(PipelineNodeSpec node, PipelineOperatorEvalResult result)
        => !result.Succeeded ? null : node.Kind.ToLowerInvariant() switch
        {
            "judge" when result.Probability is >= 0 and <= 1 => PipelineOperatorOutput.Judge(node.Config,result.Probability.Value,result.Confidence),
            "scorer" when result.Score.HasValue && double.IsFinite(result.Score.Value) => PipelineOperatorOutput.Scorer(node.Config,result.Score.Value,result.Confidence),
            "classifier" => PipelineOperatorOutput.Classifier(node.Config,result.SelectedLabel,result.Confidence),
            _ => null
        };

    private static readonly JsonSerializerOptions SchemaOptions = new(PipelineDslJson.Options)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    private static string? ValidateOutput(PipelineNodeSpec node, string outputJson)
    {
        if (string.IsNullOrWhiteSpace(node.OutputSchemaJson)) return null;
        try
        {
            var declaration = JsonSerializer.Deserialize<JsonElement>(node.OutputSchemaJson);
            if (declaration.ValueKind == JsonValueKind.True) return null;
            if (declaration.ValueKind == JsonValueKind.False) return "输出 schema 为 false";
            var schema = declaration.Deserialize<PuddingCode.Tools.Definitions.JsonSchema>(SchemaOptions)!;
            var output = JsonSerializer.Deserialize<JsonElement>(outputJson);
            var field = node.Kind switch
            {
                PipelineNodeKinds.SubAgent or PipelineNodeKinds.MainAgent => "structuredOutput",
                PipelineNodeKinds.Transform => "value",
                _ => null
            };
            if (field is not null) output = output.GetProperty(field);
            return schema.Validate(output).FirstOrDefault();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return ex.Message;
        }
    }

    private static string DefaultOutput(PipelineNodeSpec node, TaskPipelineRunRecord run, WorkspaceIsolationSnapshot snapshot,
        string reply, PipelineVerificationOutcome outcome, PipelineNodeAgentTurnResult? turn)
    {
        object value = node.Kind switch
        {
            PipelineNodeKinds.Tool => new { result = ParseJsonOrText(reply) },
            PipelineNodeKinds.HumanGate => new { decision = "pending", comment = "", editedHandoff = "" },
            PipelineNodeKinds.EventEmit => new { eventType = node.EmitEventType ?? $"workflow.{node.NodeId}.emitted", payload = TryParseJson(run.InputPayloadJson) },
            PipelineNodeKinds.Checker => new { decision = outcome.FinalDecision.ToString(), reasonCode = outcome.ReasonCode, summary = outcome.Summary },
            _ => new { summary = reply, changedFiles = snapshot.ChangedFiles, headCommitSha = snapshot.HeadCommitSha,
                verificationDecision = outcome.FinalDecision.ToString(), subAgentRunId = turn?.SubAgentRunId, structuredOutput = TryParseJson(reply) }
        };
        return JsonSerializer.Serialize(value);
    }
}
