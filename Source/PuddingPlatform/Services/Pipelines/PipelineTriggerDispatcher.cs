using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPlatform.Data.Entities;
using System.Data;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class PipelineTriggerDispatcher(TaskPipelineContext pipeline)
{
    internal Task<PipelineTriggerDispatchResult> DispatchTriggerEventAsync(
        PipelineTriggerEventEnvelope envelope, CancellationToken ct = default)
        => DispatchStartAsync(null, envelope, ct);

    internal async Task<PipelineTriggerDispatchResult> DispatchStartAsync(TaskPipelineRunRecord? parent,
        PipelineTriggerEventEnvelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (PuddingCode.Abstractions.WorkflowEvents.IsReceipt(envelope.EventType)
            || envelope.SourceAdapter == "projection" || envelope.ActorKind == "projection"
            || parent?.TriggerEventId != null
            || parent == null && (envelope.SourceAdapter is "workflow_event_emit" or "component_hook"
                || envelope.ActorKind is "workflow" or "hook"))
            return new() { EventId = envelope.EventId };

        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);

        // 先识别重投，再检查依赖。所有匹配的运行和投递记录一起提交，受阻时可原样重试。
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var tx = transaction.GetDbTransaction();
        if (await WorkflowPlanStore.ReadDeliveryAsync(conn, tx, envelope, ct) is { } previousDelivery)
            return previousDelivery;
        var current = EventCausationContext.Current;
        var depth = Math.Max(envelope.TriggerDepth, (parent?.TriggerDepth ?? current?.TriggerDepth ?? -1) + 1);
        var chain = parent?.CorrelationId ?? parent?.RunId ?? current?.CorrelationId ?? envelope.CorrelationId ?? envelope.EventId;
        using var cause = EventCausationContext.Push(chain, envelope.EventId, depth, parent?.GraphId);
        var triggers = await PipelineTriggerStore.ReadTriggersAsync(conn, tx, envelope.WorkspaceId, ct);
        var matched = triggers.Where(t =>
            t.Enabled
            && t.GraphId != parent?.GraphId
            && t.SourceKind == envelope.SourceKind
            && (t.SourceAdapter == envelope.SourceAdapter ||
                t.SourceKind == PipelineTriggerSourceKind.InternalDomain && t.SourceAdapter == "event_hub")
            && string.Equals(t.EventType, envelope.EventType, StringComparison.OrdinalIgnoreCase)
            && MatchesFilter(t.Filter, envelope.Attributes)).ToArray();

        if (depth >= pipeline.MaxTriggerDepth)
        {
            pipeline.Logger.LogWarning("Trigger {EventId} stopped at depth {Depth} in chain {Chain}", envelope.EventId, depth, chain);
            matched = [];
        }
        else if (matched.Length > 0)
        {
            // Same SQLite writer lock as InsertRunAsync. A sibling or an indirect parent also counts.
            var previous = await WorkflowPlanStore.PreviousGraph(db, envelope, chain).ToListAsync(ct);
            var seen = previous.ToHashSet(StringComparer.Ordinal);
            var allowed = matched.Where(t => seen.Add(t.GraphId)).ToArray();
            if (allowed.Length != matched.Length)
                pipeline.Logger.LogWarning("Trigger {EventId} blocked reentry in chain {Chain}", envelope.EventId, chain);
            matched = allowed;
        }

        var runIds = new List<string>();
        var slots = new List<WorkflowLaunchWrites.Slot>();
        using var match = matched.Length > 0 ? TaskPipelineContext.TriggerActivities.StartActivity("trigger.matched") : null;
        match?.SetTag("event.kind", envelope.EventType);
        match?.SetTag("event.id", envelope.EventId);
        WorkspaceTaskEntity? task = null;
        if (matched.Length > 0)
        {
            if (envelope.TaskId is { } id)
            {
                task = await TaskStartCommand.RequireAvailableAsync(db, envelope.WorkspaceId, id, null, ct);
                if (PipelineStartup.Policy(pipeline.Gates?.CurrentValue, envelope.WorkspaceId, id) != null)
                    throw new PipelineTriggerRejectedException("单卡模板不可由自定义触发器替换。");
            }
            await PipelineLifecycle.CheckTaskDependenciesAsync(db, envelope.WorkspaceId, envelope.TaskId, ct);
        }
        foreach (var trigger in matched)
        {
            var def = await PipelineDefinitionStore.ReadDefinitionAsync(conn, tx, envelope.WorkspaceId, trigger.GraphId, ct);
            if (def is null)
            {
                pipeline.Logger.LogWarning("[TaskPipeline] Missing graph {GraphId} for event {EventId}", trigger.GraphId, envelope.EventId);
                continue;
            }
            if (trigger.GraphId == PipelineDefinitionStore.SingleGraph) throw new PipelineTriggerRejectedException("单卡模板不接受自定义触发器。");
            var request = new StartPipelineRunRequest
            {
                WorkspaceId = envelope.WorkspaceId,
                GraphId = trigger.GraphId,
                TaskId = envelope.TaskId,
                InputPayloadJson = envelope.PayloadJson,
                InitialPrompt = $"[触发事件 {envelope.EventType} / {envelope.SourceAdapter}]\n{envelope.PayloadJson ?? "(无附加载荷)"}",
                Actor = $"{envelope.ActorKind}:{envelope.ActorId}",
                TriggerEventId = envelope.EventId
            };
            if (PipelineIntake.IsTaskCreated(envelope.SourceKind, envelope.SourceAdapter, envelope.EventType)
                && def.Document.Nodes.Any(PipelineIntake.IsIssueIntake))
            {
                // 已保存的模板可能没有字段映射。只补本次运行的快照，不重存工作区定义或改变触发开关。
                var mapped = PipelineIntake.WithIssueInputMappings(def.Document);
                if (mapped != def.Document)
                    def = def with { Document = mapped, DefinitionJson = PipelineDslJson.Serialize(mapped) };
                request = request with
                {
                    Title = task?.Title,
                    InputPayloadJson = PipelineIntake.MapIssueInput(envelope.PayloadJson, task),
                    InitialPrompt = "请按任务正文和验收标准处理此问题。"
                };
            }
            runIds.Add(await PipelineRunWriter.InsertRunAsync(conn, tx, def, request, ct));
            slots.Add(new(trigger.TriggerId, true, runIds[^1], def.RevisionId));
        }
        if (slots.Count > 0 && envelope.TaskId != null)
            await WorkflowLaunchWrites.BindAsync(db, envelope.WorkspaceId, envelope.TaskId, slots, null, ct);

        await WorkflowPlanStore.InsertDeliveryAsync(conn, tx, envelope, runIds, ct);
        await transaction.CommitAsync(ct);

        return new PipelineTriggerDispatchResult
        {
            EventId = envelope.EventId,
            Deduplicated = false,
            TriggeredRunIds = runIds
        };
    }

    internal static bool MatchesFilter(IReadOnlyDictionary<string, string> filter, IReadOnlyDictionary<string, string> attrs)
    {
        foreach (var (key, expected) in filter)
        {
            if (!attrs.TryGetValue(key, out var actual))
                return false;
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
