using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Pipelines;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 统一任务流水线 Control Plane HTTP API（ADR-100）。
/// 供合并后的任务看板/流水线前端、外部 Webhook 与触发器调用。
/// </summary>
[ApiController]
[Route("api/workspaces/{workspaceId}/pipelines")]
[Authorize]
public sealed class TaskPipelineApiController(ITaskPipelineService pipelines) : ControllerBase
{
    private string CurrentActor() =>
        User?.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? User?.FindFirstValue(ClaimTypes.Name)
        ?? "user";

    public sealed record CatalogNode(string NodeId, string Kind, Dictionary<string, string>? Config, bool LegacyRejected = false);
    public sealed record CatalogPort(string Id, string Label, string Tone);
    public sealed record CatalogComponent(string Kind, string DisplayName, string Category, IReadOnlyList<string> InputPorts,
        IReadOnlyList<CatalogPort> OutputPorts, IReadOnlyList<string> DynamicPortRules, IReadOnlyList<PipelineOutputField> OutputFields);

    private static CatalogPort[] DescribePorts(string kind, IReadOnlyDictionary<string,string>? config = null, bool legacy = false) =>
        PipelinePortCatalog.GetOutputPorts(kind, config, legacy)
            .Select(p => new CatalogPort(p.Id, p.Label, p.Tone.ToString().ToLowerInvariant())).ToArray();

    [HttpGet("component-catalog")]
    public IReadOnlyList<CatalogComponent> ComponentCatalog() => PipelinePortCatalog.Components
        .Select(c => new CatalogComponent(c.Kind,c.DisplayName,c.Category,c.InputPorts,DescribePorts(c.Kind),c.DynamicPortRules,c.OutputFields)).ToArray();

    [HttpPost("component-catalog/resolve")]
    public ActionResult<Dictionary<string,CatalogPort[]>> ResolvePorts([FromBody] List<CatalogNode> nodes)
    {
        var resolved = new Dictionary<string,CatalogPort[]>(StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            if (n is null || !PipelineNodeIds.IsValid(n.NodeId) || PipelinePortCatalog.FindComponent(n.Kind) is null)
                return BadRequest(new { message = $"无效的节点 ID 或组件类型 {n?.Kind}" });
            if (!resolved.TryAdd(n.NodeId, DescribePorts(n.Kind,n.Config,n.LegacyRejected)))
                return BadRequest(new { message = $"重复节点 {n.NodeId}" });
        }
        return Ok(resolved);
    }

    [HttpGet("definitions")]
    public async Task<ActionResult<IReadOnlyList<TaskPipelineDefinitionRecord>>> ListDefinitions(
        string workspaceId,
        CancellationToken ct,
        [FromQuery] bool includePlaybooks = false)
    {
        var definitions = await pipelines.ListDefinitionsAsync(workspaceId, ct);
        if (!includePlaybooks) return Ok(definitions);
        return Ok(PipelineDefinitionStore.Playbooks(workspaceId)
            .Concat(definitions.Where(d => !CollaborationPlaybooks.Contains(d.GraphId))).ToArray());
    }

    [HttpGet("definitions/{graphId}")]
    public async Task<ActionResult<TaskPipelineDefinitionRecord>> GetDefinition(
        string workspaceId,
        string graphId,
        CancellationToken ct)
    {
        var def = await pipelines.GetDefinitionAsync(workspaceId, graphId, ct);
        return def is null ? NotFound() : Ok(def);
    }

    public sealed record SaveDslBody(string Source, string? Language, int? ExpectedCurrentRevision);

    [HttpPost("definitions")]
    public async Task<ActionResult<TaskPipelineDefinitionRecord>> SaveDefinition(
        string workspaceId,
        [FromBody] SaveDslBody body,
        CancellationToken ct)
    {
        try
        {
            var saved = await pipelines.SaveDefinitionFromDslAsync(new SavePipelineDslRequest
            {
                WorkspaceId = workspaceId,
                Source = body.Source,
                Language = body.Language ?? "auto",
                ExpectedCurrentRevision = body.ExpectedCurrentRevision,
                Actor = CurrentActor()
            }, ct);
            return Ok(saved);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpDelete("definitions/{graphId}")]
    public async Task<IActionResult> DeleteDefinition(
        string workspaceId,
        string graphId,
        CancellationToken ct)
    {
        var deleted = await pipelines.DeleteDefinitionAsync(workspaceId, graphId, ct);
        return deleted ? NoContent() : NotFound();
    }

    public sealed record ConvertDslBody(string Source, string? SourceLanguage, string? TargetLanguage);

    /// <summary>在 YAML / JSON / 声明式 JS 之间无副作用互转并校验 DAG 与多终态边。</summary>
    [HttpPost("dsl/convert")]
    public ActionResult ConvertDsl([FromBody] ConvertDslBody body)
    {
        var compiled = DeclarativeJsPipelineCompiler.Compile(body.Source, body.SourceLanguage ?? "auto");
        if (!compiled.Success || compiled.Document is null || compiled.NormalizedJson is null)
            return BadRequest(new { errors = compiled.Errors, message = string.Join("；", compiled.Errors) });
        if (compiled.Document.Nodes.Any(n => !PipelineNodeIds.IsValid(n.NodeId)))
            return BadRequest(new { message = PipelineNodeIds.Error });

        var target = (body.TargetLanguage ?? "yaml").Trim().ToLowerInvariant();
        var output = target is "yaml" or "yml"
            ? PipelineYamlConverter.ToYaml(compiled.Document)
            : compiled.NormalizedJson;

        return Ok(new
        {
            document = compiled.Document,
            json = compiled.NormalizedJson,
            yaml = PipelineYamlConverter.ToYaml(compiled.Document),
            output
        });
    }

    [HttpPost("templates/issue-to-commit")]
    public async Task<ActionResult<TaskPipelineDefinitionRecord>> SeedIssueToCommit(
        string workspaceId,
        CancellationToken ct)
        => Ok(await pipelines.SeedIssueToCommitTemplateAsync(workspaceId, CurrentActor(), ct));

    [HttpPost("templates/main-agent-direct")]
    public async Task<ActionResult<TaskPipelineDefinitionRecord>> SeedMainAgentDirect(
        string workspaceId,
        CancellationToken ct)
        => Ok(await pipelines.SeedMainAgentDirectTemplateAsync(workspaceId, CurrentActor(), ct));

    [HttpGet("runs")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<IReadOnlyList<TaskPipelineRunRecord>>> ListRuns(
        string workspaceId,
        [FromQuery] string? taskId,
        [FromQuery] string? rootSessionId,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
        => Ok(await pipelines.ListRunsAsync(workspaceId, taskId, limit, ct, rootSessionId));

    [HttpGet("runs/{runId}")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<TaskPipelineRunRecord>> GetRun(
        string workspaceId,
        string runId,
        CancellationToken ct)
    {
        var run = await pipelines.GetRunAsync(runId, ct);
        if (run is null || !string.Equals(run.WorkspaceId, workspaceId, StringComparison.Ordinal))
            return NotFound();
        return Ok(run);
    }

    /// <summary>SSE 实时推送流水线运行状态、子代理消息与 Checker 裁决变化。</summary>
    [HttpGet("runs/{runId}/stream")]
    [WorkspaceEvidenceAccess]
    public async Task StreamRun(string workspaceId, string runId, CancellationToken ct)
    {
        Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers.Connection = "keep-alive";

        string? lastFingerprint = null;
        while (!ct.IsCancellationRequested)
        {
            var run = await pipelines.GetRunAsync(runId, ct);
            if (run is null || !string.Equals(run.WorkspaceId, workspaceId, StringComparison.Ordinal))
            {
                await Response.WriteAsync("event: error\ndata: {\"message\":\"run not found\"}\n\n", ct);
                await Response.Body.FlushAsync(ct);
                return;
            }

            var msgCount = run.Nodes.Sum(n => n.Messages.Count);
            var verCount = run.Nodes.Sum(n => n.Verifications.Count);
            var fp = $"{run.UpdatedAtUtc.ToUnixTimeMilliseconds()}:{run.Events.Count}:{msgCount}:{verCount}:{run.Handoffs.Sum(h => h.Version)}";
            if (!string.Equals(fp, lastFingerprint, StringComparison.Ordinal))
            {
                lastFingerprint = fp;
                var json = JsonSerializer.Serialize(run, PipelineDslJson.Options);
                await Response.WriteAsync($"event: run_update\ndata: {json}\n\n", ct);
                await Response.Body.FlushAsync(ct);
            }
            else
            {
                await Response.WriteAsync(": ping\n\n", ct);
                await Response.Body.FlushAsync(ct);
            }

            if (run.Status is TaskPipelineRunStatus.Completed or TaskPipelineRunStatus.Cancelled)
                return;

            try { await Task.Delay(TimeSpan.FromMilliseconds(1200), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    public sealed record StartRunBody(
        string GraphId,
        string? TaskId,
        string? RootSessionId,
        string? Title,
        string? InputPayloadJson,
        string? InitialPrompt,
        string? DefaultNodeRouteKey = null,
        string? DefaultCheckerRouteKey = null,
        string? RequestId = null,
        int? ExpectedTaskVersion = null,
        PipelineStartSlot[]? AdditionalSlots = null);

    [HttpPost("runs")]
    [WorkspaceEvidenceAccess]
    public Task<ActionResult<TaskPipelineRunRecord>> StartRun(
        string workspaceId,
        [FromBody] StartRunBody body,
        CancellationToken ct)
        => LaunchAsync(() => pipelines.StartRunAsync(new StartPipelineRunRequest
        {
            WorkspaceId = workspaceId,
            GraphId = body.GraphId,
            TaskId = body.TaskId,
            RequestId = body.RequestId,
            ExpectedTaskVersion = body.ExpectedTaskVersion,
            AdditionalSlots = body.AdditionalSlots ?? [],
            RootSessionId = body.RootSessionId,
            Title = body.Title,
            InputPayloadJson = body.InputPayloadJson,
            InitialPrompt = body.InitialPrompt,
            DefaultNodeRouteKey = body.DefaultNodeRouteKey,
            DefaultCheckerRouteKey = body.DefaultCheckerRouteKey,
            Actor = CurrentActor()
        }, ct));

    private async Task<ActionResult<T>> LaunchAsync<T>(Func<Task<T>> start)
    {
        try
        {
            return Ok(await start());
        }
        catch (PipelineTaskBlockedException ex)
        {
            return Conflict(new { message = ex.Message, code = ex.Dependency.ReasonCode,
                ex.Dependency.WaitingOnTaskIds, ex.Dependency.BrokenByTaskIds });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (TaskStartConflict ex) when (ex.Kind == TaskTriage.Code)
        {
            return Conflict(new { code = TaskTriage.Code, errorCode = TaskTriage.Code });
        }
        catch (TaskStartConflict ex)
        {
            return Conflict(new { message = ex.Message, code = "task_owned", ownerKind = ex.Kind, executionId = ex.Id });
        }
        catch (InvalidOperationException ex) { return Conflict(new { message = ex.Message }); }
    }

    [HttpPost("runs/{runId}/pause")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<TaskPipelineRunRecord>> PauseRun(string workspaceId, string runId, CancellationToken ct)
        => Ok(await pipelines.PauseRunAsync(runId, CurrentActor(), ct));

    [HttpPost("runs/{runId}/resume")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<TaskPipelineRunRecord>> ResumeRun(string workspaceId, string runId, CancellationToken ct)
        => Ok(await pipelines.ResumeRunAsync(runId, CurrentActor(), ct));

    [HttpPost("runs/{runId}/cancel")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<TaskPipelineRunRecord>> CancelRun(string workspaceId, string runId, CancellationToken ct)
    {
        try { return Ok(await pipelines.CancelRunAsync(runId, CurrentActor(), ct)); }
        catch (InvalidOperationException ex) { return Conflict(new { message = ex.Message }); }
    }

    public sealed record RollbackBody(string TargetNodeId, string? Reason);

    [HttpPost("runs/{runId}/rollback")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<TaskPipelineRunRecord>> RollbackRun(
        string workspaceId,
        string runId,
        [FromBody] RollbackBody body,
        CancellationToken ct)
    {
        try
        {
            return Ok(await pipelines.RollbackRunToNodeAsync(runId, body.TargetNodeId, body.Reason, CurrentActor(), ct));
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost("runs/{runId}/step")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<TaskPipelineRunRecord>> ExecuteStep(string workspaceId, string runId, CancellationToken ct)
    {
        await pipelines.ExecuteNextReadyNodeAsync(runId, ct);
        var updated = await pipelines.GetRunAsync(runId, ct);
        return updated is null ? NotFound() : Ok(updated);
    }

    public sealed record UpdateGateBody(PipelineApprovalGateMode Mode);

    [HttpPatch("runs/{runId}/nodes/{nodeId}/gate")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<TaskPipelineRunRecord>> UpdateNodeGate(
        string workspaceId,
        string runId,
        string nodeId,
        [FromBody] UpdateGateBody body,
        CancellationToken ct)
        => Ok(await pipelines.UpdateNodeApprovalGateAsync(runId, nodeId, body.Mode, CurrentActor(), ct));

    public sealed record ApproveNodeBody(string? Note, string? UpdatedDownstreamMessage);

    [HttpPost("runs/{runId}/nodes/{nodeId}/approve")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<TaskPipelineRunRecord>> ApproveNode(
        string workspaceId,
        string runId,
        string nodeId,
        [FromBody] ApproveNodeBody? body,
        CancellationToken ct)
    {
        try
        {
            return Ok(await pipelines.ApproveNodeAsync(
                runId,
                nodeId,
                body?.Note,
                body?.UpdatedDownstreamMessage,
                CurrentActor(),
                ct));
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    public sealed record RejectNodeBody(string Reason);

    [HttpPost("runs/{runId}/nodes/{nodeId}/reject")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<TaskPipelineRunRecord>> RejectNode(
        string workspaceId,
        string runId,
        string nodeId,
        [FromBody] RejectNodeBody body,
        CancellationToken ct)
        => Ok(await pipelines.RejectNodeAsync(runId, nodeId, body.Reason, CurrentActor(), ct));

    public sealed record SendNodeMessageBody(string Content, bool ResumeIfWaiting = true);

    [HttpPost("runs/{runId}/nodes/{nodeId}/messages")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<TaskPipelineRunRecord>> SendNodeMessage(
        string workspaceId,
        string runId,
        string nodeId,
        [FromBody] SendNodeMessageBody body,
        CancellationToken ct)
        => Ok(await pipelines.SendMessageToNodeAgentAsync(
            runId,
            nodeId,
            body.Content,
            body.ResumeIfWaiting,
            CurrentActor(),
            role: "user",
            ct));

    public sealed record EscalateMainAgentBody(string? Reason);

    [HttpPost("runs/{runId}/nodes/{nodeId}/escalate-main-agent")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<TaskPipelineRunRecord>> EscalateNodeToMainAgent(
        string workspaceId,
        string runId,
        string nodeId,
        [FromBody] EscalateMainAgentBody? body,
        CancellationToken ct)
        => Ok(await pipelines.EscalateNodeToMainAgentAsync(runId, nodeId, body?.Reason, CurrentActor(), ct));

    public sealed record EditHandoffBody(
        int? ExpectedVersion,
        string? SummaryMarkdown,
        string? DownstreamContextMode,
        string DownstreamMessageMarkdown,
        string? Comment);

    [HttpPut("runs/{runId}/handoffs/{fromNodeId}")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<TaskPipelineHandoffRecord>> EditHandoff(
        string workspaceId,
        string runId,
        string fromNodeId,
        [FromBody] EditHandoffBody body,
        CancellationToken ct)
    {
        try
        {
            var updated = await pipelines.EditHandoffAsync(new EditPipelineHandoffRequest
            {
                RunId = runId,
                FromNodeId = fromNodeId,
                ExpectedVersion = body.ExpectedVersion,
                SummaryMarkdown = body.SummaryMarkdown,
                DownstreamContextMode = body.DownstreamContextMode ?? "append",
                DownstreamMessageMarkdown = body.DownstreamMessageMarkdown,
                Comment = body.Comment,
                Actor = CurrentActor()
            }, ct);
            return Ok(updated);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    // ─── Triggers & Event Hook Ingress (Phase 3) ─────────────────────────

    [HttpGet("triggers")]
    public async Task<ActionResult<IReadOnlyList<TaskPipelineTriggerRecord>>> ListTriggers(
        string workspaceId,
        CancellationToken ct)
        => Ok(await pipelines.ListTriggersAsync(workspaceId, ct));

    [HttpPut("triggers")]
    public async Task<ActionResult<TaskPipelineTriggerRecord>> UpsertTrigger(
        string workspaceId,
        [FromBody] TaskPipelineTriggerRecord trigger,
        CancellationToken ct)
        => Ok(await pipelines.UpsertTriggerAsync(trigger with { WorkspaceId = workspaceId }, ct));

    [HttpDelete("triggers/{triggerId}")]
    public async Task<IActionResult> DeleteTrigger(string workspaceId, string triggerId, CancellationToken ct)
        => await pipelines.DeleteTriggerAsync(workspaceId, triggerId, ct) ? NoContent() : NotFound();

    [HttpGet("events/deliveries")]
    public async Task<ActionResult<IReadOnlyList<TaskPipelineTriggerDeliveryRecord>>> ListDeliveries(
        string workspaceId,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
        => Ok(await pipelines.ListTriggerDeliveriesAsync(workspaceId, limit, ct));

    // ─── Custom Events & Custom Hooks Registry ───────────────────────────

    [HttpGet("custom-events")]
    public async Task<ActionResult<IReadOnlyList<TaskPipelineCustomEventRecord>>> ListCustomEvents(
        string workspaceId,
        CancellationToken ct)
        => Ok(await pipelines.ListCustomEventsAsync(workspaceId, ct));

    [HttpPut("custom-events")]
    public async Task<ActionResult<TaskPipelineCustomEventRecord>> UpsertCustomEvent(
        string workspaceId,
        [FromBody] TaskPipelineCustomEventRecord record,
        CancellationToken ct)
        => Ok(await pipelines.UpsertCustomEventAsync(record with { WorkspaceId = workspaceId }, ct));

    [HttpDelete("custom-events/{eventType}")]
    public async Task<IActionResult> DeleteCustomEvent(string workspaceId, string eventType, CancellationToken ct)
        => await pipelines.DeleteCustomEventAsync(workspaceId, eventType, ct) ? NoContent() : NotFound();

    [HttpGet("custom-hooks")]
    public async Task<ActionResult<IReadOnlyList<TaskPipelineCustomHookRecord>>> ListCustomHooks(
        string workspaceId,
        CancellationToken ct)
        => Ok(await pipelines.ListCustomHooksAsync(workspaceId, ct));

    [HttpPut("custom-hooks")]
    public async Task<ActionResult<TaskPipelineCustomHookRecord>> UpsertCustomHook(
        string workspaceId,
        [FromBody] TaskPipelineCustomHookRecord record,
        CancellationToken ct)
        => Ok(await pipelines.UpsertCustomHookAsync(record with { WorkspaceId = workspaceId }, ct));

    [HttpDelete("custom-hooks/{hookId}")]
    public async Task<IActionResult> DeleteCustomHook(string workspaceId, string hookId, CancellationToken ct)
        => await pipelines.DeleteCustomHookAsync(workspaceId, hookId, ct) ? NoContent() : NotFound();

    public sealed record DispatchEventBody(
        PipelineTriggerSourceKind? SourceKind,
        string? SourceAdapter,
        string EventType,
        string? IdempotencyKey,
        string? TaskId,
        JsonElement? Payload,
        Dictionary<string, string>? Attributes);

    [HttpPost("events/dispatch")]
    public Task<ActionResult<PipelineTriggerDispatchResult>> DispatchEvent(
        string workspaceId,
        [FromBody] DispatchEventBody body,
        CancellationToken ct)
        => LaunchAsync(() => pipelines.DispatchTriggerEventAsync(new PipelineTriggerEventEnvelope
        {
            SourceKind = body.SourceKind ?? PipelineTriggerSourceKind.Webhook,
            SourceAdapter = body.SourceAdapter ?? "http_hook",
            EventType = body.EventType,
            WorkspaceId = workspaceId,
            IdempotencyKey = string.IsNullOrWhiteSpace(body.IdempotencyKey)
                ? $"evt:{body.EventType}:{Guid.NewGuid():N}"
                : body.IdempotencyKey.Trim(),
            ActorKind = "user",
            ActorId = CurrentActor(),
            TaskId = body.TaskId,
            PayloadJson = body.Payload.HasValue ? body.Payload.Value.GetRawText() : null,
            Attributes = body.Attributes ?? new Dictionary<string, string>(StringComparer.Ordinal)
        }, ct));
}
