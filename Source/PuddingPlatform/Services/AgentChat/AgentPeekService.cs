using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Diagnostics;
using PuddingCode.Platform;
using PuddingConversationReadModel;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.AgentChat;

/// <summary>Reads only one authorized run. The journal tail covers progress ahead of the asynchronous projector.</summary>
public sealed class AgentPeekService(IDbContextFactory<PlatformDbContext> factory) : IAgentPeekService
{
    private static readonly string[] Milestones =
    [
        ConversationEventTypes.TurnStarted, ConversationEventTypes.TurnCompleted, ConversationEventTypes.TurnFailed,
        ConversationEventTypes.TurnCancelled, ConversationEventTypes.TurnWaitingForTool,
        ConversationEventTypes.ToolCallRequested, ConversationEventTypes.ToolCallCompleted, ConversationEventTypes.ToolCallFailed,
        ConversationEventTypes.SubAgentRunCreated, ConversationEventTypes.SubAgentRunStarted,
        ConversationEventTypes.SubAgentRoundStarted, ConversationEventTypes.SubAgentRoundCompleted,
        ConversationEventTypes.SubAgentLlmStarted, ConversationEventTypes.SubAgentLlmCompleted,
        ConversationEventTypes.SubAgentToolStarted, ConversationEventTypes.SubAgentToolCompleted, ConversationEventTypes.SubAgentToolFailed,
        ConversationEventTypes.SubAgentRunCompleted, ConversationEventTypes.SubAgentRunCancelled, ConversationEventTypes.SubAgentRunFailed,
        ConversationEventTypes.SubAgentLlmFailed, ConversationEventTypes.SubAgentRunBudgetExhausted,
        ConversationEventTypes.SubAgentRunPaused, ConversationEventTypes.SubAgentRunTimedOut, ConversationEventTypes.SubAgentRunInterrupted
    ];

    public async Task<AgentPeekSnapshot?> ReadAsync(AgentPeekTarget target, AgentPeekQuery query, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var events = db.ConversationEvents.AsNoTracking().Where(e => e.WorkspaceId == target.WorkspaceId &&
            e.ConversationId == target.SessionId && e.RunId == target.RunId);
        events = target.IsChild ? events.Where(e => e.ProducerComponent == "subagent.runtime")
            : events.Where(e => e.TurnId == target.TurnId && e.ProducerComponent != "subagent.runtime");

        var head = await events.MaxAsync(e => (long?)e.Sequence, ct) ?? 0;
        if (target.IsChild && head == 0) return null;
        var summary = target.IsChild ? null : await db.ConversationTurnSummaries.AsNoTracking()
            .SingleOrDefaultAsync(t => t.ConversationId == target.SessionId && t.TurnId == target.TurnId &&
                t.RootRunId == target.RunId, ct);
        var cursor = Math.Max(head, summary?.LastSequence ?? 0);
        var snapshot = new AgentPeekSnapshot(target.IsChild ? "sub_agent" : "main_agent",
            target.RuntimeKind, target.Status, cursor);
        if (query.SinceSeq == cursor) return snapshot;
        var count = query.Level == AgentPeekDetailLevel.Summary ? 1 : query.Limit;
        // Select only allowlisted fields in SQLite. Even a very large tool result must never
        // enter the process here or hide a tool name appearing after the output in the JSON.
        var steps = await db.Database.SqlQuery<StepRow>($"""
            SELECT sequence AS Seq, type AS Event,
                CASE WHEN type IN ('tool.call.requested','tool.call.completed','tool.call.failed',
                    'subagent.tool.started','subagent.tool.completed','subagent.tool.failed') AND json_valid(payload)
                THEN json_object(
                    'name', substr(coalesce(json_extract(payload,'$.name'), json_extract(payload,'$.toolName'),
                        json_extract(payload,'$.tool_name')),1,128),
                    'category', substr(json_extract(payload,'$.category'),1,32),
                    'exitCode', coalesce(json_extract(payload,'$.exitCode'), json_extract(payload,'$.exit_code')),
                    'success', json(CASE WHEN json_type(payload,'$.success')='false' THEN 'false' ELSE 'true' END),
                    'durationMs', coalesce(json_extract(payload,'$.durationMs'), json_extract(payload,'$.duration_ms')))
                ELSE json_object() END AS Payload
            FROM conversation_events WHERE workspace_id = {target.WorkspaceId} AND conversation_id = {target.SessionId}
                AND run_id = {target.RunId} AND sequence > {query.SinceSeq ?? 0} AND sequence <= {cursor}
                AND (({target.IsChild} AND producer_component = 'subagent.runtime') OR
                    (NOT {target.IsChild} AND turn_id = {target.TurnId} AND coalesce(producer_component,'') <> 'subagent.runtime'))
            """).Where(e => Milestones.Contains(e.Event)).OrderByDescending(e => e.Seq).Take(count).ToListAsync(ct);
        var recent = steps.AsEnumerable().Reverse().Select(row =>
        {
            using var json = JsonDocument.Parse(row.Payload);
            return AgentPeekStep.FromEvent(row.Seq, row.Event, json.RootElement);
        }).ToArray();
        if (query.Level == AgentPeekDetailLevel.Delta) return snapshot with { Recent = recent };

        var last = recent.LastOrDefault();
        var action = last?.ToolName ?? last?.Event ?? target.Status;
        var rounds = await events.CountAsync(e => e.Sequence <= cursor && e.Type == (target.IsChild
            ? ConversationEventTypes.SubAgentRoundStarted : ConversationEventTypes.UsageRecorded), ct);
        var tools = summary?.ToolCallRequestedCount ?? 0;
        if (head > (summary?.LastSequence ?? 0))
            tools += await events.CountAsync(e => e.Sequence <= cursor && e.Sequence > (summary == null ? 0 : summary.LastSequence) &&
                e.Type == (target.IsChild ? ConversationEventTypes.SubAgentToolStarted : ConversationEventTypes.ToolCallRequested), ct);
        var active = 0;
        AgentPeekLatency? latency = null;
        if (!target.IsChild)
        {
            var runs = await db.ConversationReadStates.AsNoTracking().Where(s => s.ConversationId == target.SessionId)
                .Select(s => s.SubAgentRunsJson).SingleOrDefaultAsync(ct);
            active = ConversationReadModelProjectionStore.DeserializeSubAgentRuns(runs, target.SessionId)
                .Count(r => r.IsActive && r.TurnId == target.TurnId);
        }
        else if (query.Level == AgentPeekDetailLevel.Recent)
        {
            var durations = await db.Database.SqlQuery<Durations>($"""
                SELECT COALESCE(SUM(CASE WHEN type = 'subagent.llm.completed' THEN json_extract(payload, '$.duration_ms') END), 0) AS Llm,
                       COALESCE(SUM(CASE WHEN type IN ('subagent.tool.completed','subagent.tool.failed')
                                THEN json_extract(payload, '$.duration_ms') END), 0) AS Tools
                FROM conversation_events WHERE workspace_id = {target.WorkspaceId} AND conversation_id = {target.SessionId}
                    AND run_id = {target.RunId} AND producer_component = 'subagent.runtime' AND sequence <= {cursor}
                    AND type IN ('subagent.llm.completed','subagent.tool.completed','subagent.tool.failed') AND json_valid(payload)
                """).SingleAsync(ct);
            latency = new(durations.Llm, durations.Tools, Math.Max(0, target.ElapsedMs - durations.Llm - durations.Tools));
        }
        var preview = summary?.ActivePreview;
        return snapshot with
        {
            CurrentAction = action, Recent = recent, ElapsedMs = target.ElapsedMs, Latency = latency,
            TurnRound = rounds, ToolCallCount = tools, ActiveSubAgentCount = active,
            ProgressSummary = string.IsNullOrWhiteSpace(preview) || target.Status is not ("running" or "waiting_input")
                ? action : DiagnosticEvidenceRedactor.LooksLikeSecret(preview) ? DiagnosticEvidenceRedactor.RedactedValue
                : DiagnosticEvidenceRedactor.Sanitize("progress", AgentPeekSnapshot.PreviewTail(preview))
        };
    }

    private sealed record StepRow(long Seq, string Event, string Payload);
    private sealed record Durations(long Llm, long Tools);
}
