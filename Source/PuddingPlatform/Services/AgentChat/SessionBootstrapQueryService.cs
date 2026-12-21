using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPlatform.Data;
using System.Text.Json;

namespace PuddingPlatform.Services.AgentChat;

public sealed class SessionBootstrapQueryService(
    ISessionProjectionStore _projectionStore,
    IConversationEventStore _conversationEventStore,
    PlatformDbContext _db,
    IContextCompactionService _compactionService,
    TimeProvider clock,
    ILogger<SessionBootstrapQueryService> _logger)
{
    private const int BootstrapSubAgentEventLimit = 500;

    public async Task<object> QueryAsync(string conversationId, int messageLimit, int projectTimeoutMs, CancellationToken ct)
    {
        // Read projected cursor and actual event head from conversation_events
        var projectedCursor = await _projectionStore.GetProjectedCursorAsync(conversationId, ct);
        var eventHead = 0L;
        try
        {
            var bounds = await _conversationEventStore.GetBoundsAsync(conversationId, ct);
            eventHead = bounds.MaxSequence ?? 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep the existing zero-head fallback, distinguishing a read failure from an empty session.
            _logger.LogWarning(ex, "[Bootstrap] Event head unavailable conv={ConvId}", conversationId);
        }

        // If projection is behind, wait for it to catch up (up to projectTimeoutMs)
        if (projectedCursor < eventHead && eventHead > 0)
        {
            var deadline = clock.GetUtcNow().AddMilliseconds(projectTimeoutMs);
            while (clock.GetUtcNow() < deadline && projectedCursor < eventHead)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), clock, ct);
                projectedCursor = await _projectionStore.GetProjectedCursorAsync(conversationId, ct);
            }
            _logger.LogInformation(
                "[Bootstrap] Projection wait session={Session} projected={Projected} head={Head} remaining={Gap}",
                conversationId, projectedCursor, eventHead, eventHead - projectedCursor);
        }

        // ADR-059: snapshotCursor = projection checkpoint (not event head).
        // If projection hasn't caught up, SSE will replay the gap from checkpoint+1.
        var snapshotCursor = Math.Min(eventHead, projectedCursor);

        // Load recent messages from projected ChatMessages table
        var messageRows = await _db.ChatMessages
            .AsNoTracking()
            .Where(m => m.SessionId == conversationId)
            .OrderByDescending(m => m.CreatedAt)
            .Take(messageLimit)
            .Select(m => new
            {
                id = m.Id,
                role = m.Role,
                content = m.Content,
                createdAt = m.CreatedAt,
                contentPartsJson = m.ContentPartsJson,
            })
            .ToListAsync(ct);

        // ADR-077：canonical 信封解码为回放安全摘要（type/artifactId/detail）。
        var messages = messageRows
            .Select(m => new
            {
                m.id,
                m.role,
                m.content,
                m.createdAt,
                contentParts = PuddingCode.Models.ContentPartsEnvelope.Decode(m.contentPartsJson)?
                    .Select(part => part switch
                    {
                        PuddingCode.Models.LlmImagePart image => new
                        {
                            type = "image", artifactId = (string?)image.ArtifactId, detail = (string?)image.Detail,
                        },
                        _ => new { type = "text", artifactId = (string?)null, detail = (string?)null },
                    })
                    .ToList(),
            })
            .ToList();

        messages.Reverse();

        var hasMoreHistory = messages.Count >= messageLimit;

        // A snapshot cursor may only cover state that is present in this response.
        // Therefore include terminal Turns as well as active Turns; otherwise a
        // turn.failed before snapshotCursor can never be reconstructed by replay.
        var projectedTurns = new List<object>();
        var lifecycleEvents = new List<PublicSessionEvent>();
        var subAgentEvents = new List<PublicSessionEvent>();
        try
        {
            var recentEvents = await _conversationEventStore.ReadBackwardAsync(
                conversationId, long.MaxValue, limit: 500, ct);
            lifecycleEvents.AddRange(
                recentEvents.Events
                    .Where(e => e.Type is
                        ConversationEventTypes.ContextCompactionStarted or
                        ConversationEventTypes.ContextCompactionCompleted or
                        ConversationEventTypes.ContextCompactionFailed)
                    .OrderBy(e => e.Sequence)
                    .Select(PublicSessionEvent.FromHistory));
            var turnGroups = recentEvents.Events
                .Where(e => !string.IsNullOrWhiteSpace(e.TurnId))
                .GroupBy(e => e.TurnId!, StringComparer.Ordinal)
                .ToList();
            var turnIds = turnGroups.Select(group => group.Key).ToList();
            var commandIdentities = await _db.ChatExecutionCommands
                .AsNoTracking()
                .Where(command =>
                    command.SessionId == conversationId
                    && turnIds.Contains(command.TurnId))
                .Select(command => new
                {
                    command.TurnId,
                    command.UserMessageId,
                    AssistantMessageId = command.MessageId,
                })
                .ToDictionaryAsync(command => command.TurnId, ct);

            foreach (var group in turnGroups)
            {
                var ordered = group.OrderBy(e => e.Sequence).ToList();
                var accepted = ordered.FirstOrDefault(
                    e => e.Type == ConversationEventTypes.TurnAccepted);
                var terminal = ordered.LastOrDefault(e =>
                    e.Type is
                        ConversationEventTypes.TurnCompleted or
                        ConversationEventTypes.TurnFailed or
                        ConversationEventTypes.TurnCancelled);
                commandIdentities.TryGetValue(group.Key, out var identity);

                var status = terminal?.Type switch
                {
                    ConversationEventTypes.TurnCompleted => "completed",
                    ConversationEventTypes.TurnFailed => "failed",
                    ConversationEventTypes.TurnCancelled => "cancelled",
                    _ => "active",
                };

                projectedTurns.Add(new
                {
                    turnId = group.Key,
                    status,
                    userMessageId = identity?.UserMessageId
                        ?? ReadPayloadString(accepted?.Payload, "userMessageId"),
                    assistantMessageId = identity?.AssistantMessageId
                        ?? terminal?.MessageId,
                    createdAt = accepted?.OccurredAt.ToUnixTimeMilliseconds()
                        ?? ordered[0].OccurredAt.ToUnixTimeMilliseconds(),
                    terminalSequence = terminal?.Sequence,
                    errorCode = ReadPayloadString(terminal?.Payload, "errorCode"),
                    errorMessage = ReadPayloadString(terminal?.Payload, "errorMessage"),
                });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[Bootstrap] Failed to read turn snapshot conv={ConvId}", conversationId);
        }

        try
        {
            // Bootstrap is a bounded current-state snapshot, not a process-log
            // export. Terminal status reconciliation repairs a window that starts
            // inside an older run; complete process details remain lazy-loaded.
            var recentSubAgentEvents =
                await _conversationEventStore.ReadByTypePrefixBackwardAsync(
                    conversationId,
                    "subagent.",
                    long.MaxValue,
                    limit: BootstrapSubAgentEventLimit,
                    ct);
            subAgentEvents.AddRange(
                recentSubAgentEvents.Events.Select(PublicSessionEvent.FromHistory));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "[Bootstrap] Failed to read sub-agent snapshot conv={ConvId}",
                conversationId);
        }

        return new
        {
            conversation = new { conversationId, sessionId = conversationId },
            turns = projectedTurns.ToArray(),
            messages,
            lifecycleEvents = lifecycleEvents.ToArray(),
            subAgentEvents = subAgentEvents.ToArray(),
            snapshotCursor,
            hasMoreHistory,
            historyCursor = (long?)null,
            // 会话预初始化（用户 2026-09-19，方案 1）：压缩运行态由服务端权威给出。
            // 之前客户端靠「最后一个压缩事件是 started」推断，只会把 09-11 那类
            // 孤儿 started（无终态、进程已重启）在每次刷新后复活成「正在压缩」。
            compactionRunning = _compactionService.IsCompactionRunning(conversationId),
            activeCompaction = _compactionService.GetActiveCompaction(conversationId),
        };
    }

    private static string? ReadPayloadString(JsonElement? payload, string propertyName)
        => payload is { ValueKind: JsonValueKind.Object } value
           && value.TryGetProperty(propertyName, out var property)
           && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
}
