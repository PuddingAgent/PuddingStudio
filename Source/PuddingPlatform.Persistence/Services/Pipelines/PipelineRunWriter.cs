using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPipelinePolicy;
using PuddingPipelineRouting;
using System.Data.Common;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Text.Json;

namespace PuddingPlatform.Services.Pipelines;

internal static class PipelineRunWriter
{
    internal static string? BuildInitialInputPayloadJson(
        string? rawInputPayloadJson,
        string title,
        string? taskId,
        string? initialPrompt)
    {
        var hasRaw = !string.IsNullOrWhiteSpace(rawInputPayloadJson);
        var hasPrompt = !string.IsNullOrWhiteSpace(initialPrompt);
        if (!hasRaw && !hasPrompt)
            return null;

        if (hasRaw)
        {
            var trimmed = rawInputPayloadJson!.Trim();
            if (!hasPrompt)
                return trimmed;

            try
            {
                if (JsonNode.Parse(trimmed) is JsonObject obj)
                {
                    if (!obj.ContainsKey("initialPrompt") || string.IsNullOrWhiteSpace(obj["initialPrompt"]?.ToString()))
                        obj["initialPrompt"] = initialPrompt!.Trim();
                    if (!obj.ContainsKey("title") && !string.IsNullOrWhiteSpace(title))
                        obj["title"] = title;
                    if (!obj.ContainsKey("taskId") && !string.IsNullOrWhiteSpace(taskId))
                        obj["taskId"] = taskId;
                    return obj.ToJsonString(ReadableJsonOptions);
                }
            }
            catch
            {
                // 非对象 JSON 保留原始载荷
            }

            return trimmed;
        }

        var synthesized = new JsonObject
        {
            ["title"] = title,
            ["initialPrompt"] = initialPrompt!.Trim()
        };
        if (!string.IsNullOrWhiteSpace(taskId))
            synthesized["taskId"] = taskId;
        return synthesized.ToJsonString(ReadableJsonOptions);
    }

    internal static readonly JsonSerializerOptions ReadableJsonOptions = new(PipelineDslJson.Options)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Scheduled runs have no linked task or additional slots. Keep graph lookup, node creation and
    // the caller's firing ledger on one SQLite transaction, just like event-triggered runs.
    internal static async Task<string?> StartScheduledRunAsync(
        DbTransaction tx, StartPipelineRunRequest request, CancellationToken ct)
    {
        if (request.GraphId == PipelineDefinitionStore.SingleGraph || request.TaskId != null || request.AdditionalSlots.Count != 0)
            return null;
        var def = await PipelineDefinitionStore.ReadDefinitionAsync(tx.Connection!, tx, request.WorkspaceId, request.GraphId, ct);
        return def == null ? null : await InsertRunAsync(tx.Connection!, tx, def, request, ct);
    }

    internal static async Task<string> InsertRunAsync(DbConnection conn, DbTransaction tx,
        TaskPipelineDefinitionRecord def, StartPipelineRunRequest request, CancellationToken ct, string? childId = null)
    {
        var now = DateTimeOffset.UtcNow;
        var nowMs = now.ToUnixTimeMilliseconds();
        var runId = childId ?? $"prun_{Guid.NewGuid():N}"[..24];
        var title = string.IsNullOrWhiteSpace(request.Title) ? def.Title : request.Title.Trim();
        var rootSessionId = string.IsNullOrWhiteSpace(request.RootSessionId)
            ? $"ws-{request.WorkspaceId}-main"
            : request.RootSessionId.Trim();

        var doc = def.Document;
        PipelineNodeIds.Validate(doc);
        var router = new PipelinePortRouter(doc);

        var anyAwaitingStart = false;
        var nodeInitialStatuses = new Dictionary<string, PipelineNodeLifecycleStatus>(StringComparer.Ordinal);
        foreach (var node in doc.Nodes)
        {
            PipelineNodeLifecycleStatus initialStatus;
            if (router.IsEntry(node.NodeId))
            {
                initialStatus = PipelineCompletionGateEvaluator.ResolveInitialDispatchStatus(node.ApprovalGateMode);
                if (initialStatus == PipelineNodeLifecycleStatus.AwaitingStartApproval)
                    anyAwaitingStart = true;
            }
            else
            {
                initialStatus = PipelineNodeLifecycleStatus.Pending;
            }
            nodeInitialStatuses[node.NodeId] = initialStatus;
        }

        var initialRunStatus = anyAwaitingStart && !nodeInitialStatuses.Values.Any(s => s == PipelineNodeLifecycleStatus.Ready)
            ? TaskPipelineRunStatus.AwaitingApproval
            : TaskPipelineRunStatus.Active;

        var runDefaultNodeRouteKey = string.IsNullOrWhiteSpace(request.DefaultNodeRouteKey) ? null : request.DefaultNodeRouteKey.Trim();
        var runDefaultCheckerRouteKey = string.IsNullOrWhiteSpace(request.DefaultCheckerRouteKey) ? null : request.DefaultCheckerRouteKey.Trim();
        var effectiveInputPayloadJson = BuildInitialInputPayloadJson(
            request.InputPayloadJson,
            title,
            request.TaskId,
            request.InitialPrompt);

        await using (var insertRun = conn.CreateCommand())
        {
            insertRun.Transaction = tx;
            insertRun.CommandText = """
                INSERT INTO pipeline_runs (
                    run_id, graph_id, revision_id, workspace_id, task_id, root_session_id,
                    title, status, definition_json, input_payload_json, trigger_event_id,
                    default_node_route_key, default_checker_route_key,
                    created_by, created_at, updated_at, trigger_depth, correlation_id)
                VALUES ($rid, $gid, $revId, $ws, $tid, $rsid, $title, $status, $defJson, $input, $tevt, $dnr, $dcr, $by, $cat, $uat, $depth, $chain);
                """;
            TaskPipelineStore.AddParam(insertRun, "$rid", runId);
            TaskPipelineStore.AddParam(insertRun, "$gid", def.GraphId);
            TaskPipelineStore.AddParam(insertRun, "$revId", def.RevisionId);
            TaskPipelineStore.AddParam(insertRun, "$ws", request.WorkspaceId);
            TaskPipelineStore.AddParam(insertRun, "$tid", request.TaskId);
            TaskPipelineStore.AddParam(insertRun, "$rsid", rootSessionId);
            TaskPipelineStore.AddParam(insertRun, "$title", title);
            TaskPipelineStore.AddParam(insertRun, "$status", (int)initialRunStatus);
            TaskPipelineStore.AddParam(insertRun, "$defJson", def.DefinitionJson);
            TaskPipelineStore.AddParam(insertRun, "$input", effectiveInputPayloadJson);
            TaskPipelineStore.AddParam(insertRun, "$tevt", request.TriggerEventId);
            TaskPipelineStore.AddParam(insertRun, "$depth", EventCausationContext.Current?.TriggerDepth ?? 0);
            TaskPipelineStore.AddParam(insertRun, "$chain", EventCausationContext.Current?.CorrelationId ?? runId);
            TaskPipelineStore.AddParam(insertRun, "$dnr", runDefaultNodeRouteKey);
            TaskPipelineStore.AddParam(insertRun, "$dcr", runDefaultCheckerRouteKey);
            TaskPipelineStore.AddParam(insertRun, "$by", request.Actor);
            TaskPipelineStore.AddParam(insertRun, "$cat", nowMs);
            TaskPipelineStore.AddParam(insertRun, "$uat", nowMs);
            await insertRun.ExecuteNonQueryAsync(ct);
        }

        foreach (var node in doc.Nodes)
        {
            var status = nodeInitialStatuses[node.NodeId];
            var subSessionId = $"pipe-{runId}-{node.NodeId}";
            await using var insertNode = conn.CreateCommand();
            insertNode.Transaction = tx;
            insertNode.CommandText = """
                INSERT INTO pipeline_node_runs (
                    run_id, node_id, title, kind, status, approval_gate_mode,
                    attempt, verification_loop_count, consecutive_no_progress_count,
                    sub_session_id, updated_at)
                VALUES ($rid, $nid, $title, $kind, $status, $gate, 1, 0, 0, $ssid, $uat);
                """;
            TaskPipelineStore.AddParam(insertNode, "$rid", runId);
            TaskPipelineStore.AddParam(insertNode, "$nid", node.NodeId);
            TaskPipelineStore.AddParam(insertNode, "$title", node.Title);
            TaskPipelineStore.AddParam(insertNode, "$kind", node.Kind);
            TaskPipelineStore.AddParam(insertNode, "$status", (int)status);
            TaskPipelineStore.AddParam(insertNode, "$gate", (int)node.ApprovalGateMode);
            TaskPipelineStore.AddParam(insertNode, "$ssid", subSessionId);
            TaskPipelineStore.AddParam(insertNode, "$uat", nowMs);
            await insertNode.ExecuteNonQueryAsync(ct);

            if (!string.IsNullOrWhiteSpace(request.InitialPrompt) && router.IsEntry(node.NodeId))
            {
                await TaskPipelineStore.AppendMessageInternalAsync(conn, tx, runId, node.NodeId, "user", request.Actor, request.InitialPrompt, null, null, nowMs, ct);
            }
        }

        await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.RunCreated, null, request.Actor,
            $"已启动流水线「{title}」（{doc.Nodes.Count} 个节点）", nowMs, ct);
        return runId;
    }
}
