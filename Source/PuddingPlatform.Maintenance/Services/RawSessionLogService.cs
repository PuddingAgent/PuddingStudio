using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingFullTextIndex.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services;

/// <summary>
/// 基于 <c>conversation_events</c> 的原始会话日志查询服务。
/// <para>
/// 这是证据层服务：返回完整事件坐标和原始 payload，不做摘要、不做记忆提纯。
/// <c>conversation_events</c> 是唯一 canonical 事实源（ADR-057 方案2）；
/// raw 读直接返回其结构化 <c>type</c>（如 <c>message.content.appended</c> /
/// <c>turn.completed</c> / <c>usage.recorded</c> / <c>tool.call.requested</c>），
/// 不再伪造旧的 delta/done/usage 传输帧。
/// </para>
/// </summary>
public sealed partial class RawSessionLogService : IRawSessionLogService
{
    private const int MaxListLimit = 500;
    private const int MaxMessageLimit = 1_000;
    private const int MaxSearchLimit = 100;
    private const int MaxScanRows = 10_000;

    private readonly IDbContextFactory<PlatformDbContext> _dbFactory;
    private readonly IFullTextSearchEngine? _ftsEngine;
    private readonly PuddingDataPaths? _dataPaths;

    public RawSessionLogService(
        IDbContextFactory<PlatformDbContext> dbFactory,
        IFullTextSearchEngine? ftsEngine = null,
        PuddingDataPaths? dataPaths = null)
    {
        _dbFactory = dbFactory;
        _ftsEngine = ftsEngine;
        _dataPaths = dataPaths;
    }

    public async Task<RawSessionLogDayList> ListDaysAsync(
        string workspaceId,
        string? fromDay = null,
        string? toDay = null,
        int limit = 31,
        string? agentInstanceId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return new RawSessionLogDayList(Array.Empty<RawSessionLogDaySummary>());

        var rows = await LoadWorkspaceRowsAsync(workspaceId, sessionId: null, agentInstanceId, ct);
        var filtered = rows
            .Where(r => IsInDayRange(GetDay(r.OccurredAt), fromDay, toDay))
            .ToList();

        var days = filtered
            .GroupBy(r => GetDay(r.OccurredAt))
            .Where(g => !string.IsNullOrWhiteSpace(g.Key))
            .OrderByDescending(g => g.Key)
            .Take(Clamp(limit, 1, MaxListLimit))
            .Select(g => new RawSessionLogDaySummary(
                g.Key,
                g.Select(x => x.ConversationId).Distinct(StringComparer.Ordinal).Count(),
                g.Count()))
            .ToList();

        return new RawSessionLogDayList(days);
    }

    public async Task<RawSessionLogSessionList> ListSessionsAsync(
        string workspaceId,
        string day,
        int limit = 100,
        string? agentInstanceId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(day))
            return new RawSessionLogSessionList(Array.Empty<RawSessionLogSessionSummary>());

        var rows = await LoadWorkspaceRowsAsync(workspaceId, sessionId: null, agentInstanceId, ct);
        var sessions = rows
            .Where(r => string.Equals(GetDay(r.OccurredAt), day, StringComparison.Ordinal))
            .GroupBy(r => r.ConversationId)
            .OrderByDescending(g => g.Max(x => x.OccurredAt))
            .Take(Clamp(limit, 1, MaxListLimit))
            .Select(g =>
            {
                var ordered = g.OrderBy(x => x.Sequence).ToList();
                return new RawSessionLogSessionSummary(
                    g.Key,
                    workspaceId,
                    day,
                    ordered.Count,
                    ordered.First().Sequence,
                    ordered.Last().Sequence,
                    ordered.First().OccurredAt,
                    ordered.Last().OccurredAt);
            })
            .ToList();

        return new RawSessionLogSessionList(sessions);
    }

    public async Task<RawSessionLogSearchResult> GrepAsync(
        RawSessionLogSearchRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.WorkspaceId) || string.IsNullOrWhiteSpace(request.Query))
            return new RawSessionLogSearchResult(Array.Empty<RawSessionLogMatch>(), HasMore: false);

        var limit = Clamp(request.Limit, 1, MaxSearchLimit);
        var rows = await LoadWorkspaceRowsAsync(request.WorkspaceId, request.SessionId, request.AgentInstanceId, ct);
        var filtered = rows
            .Where(r => IsInDayRange(GetDay(r.OccurredAt), request.Day ?? request.FromDay, request.Day ?? request.ToDay))
            .OrderByDescending(r => r.OccurredAt)
            .ThenByDescending(r => r.Sequence)
            .ToList();

        var matches = request.Regex
            ? RegexMatches(filtered, request.Query, limit)
            : TextMatches(filtered, request.Query, limit);

        return new RawSessionLogSearchResult(
            matches.Take(limit).ToList(),
            HasMore: matches.Count > limit);
    }

    public async Task<RawSessionLogSearchResult> GrepMessagesAsync(
        RawSessionLogSearchRequest request,
        CancellationToken ct = default)
    {
        var workspaceSearch = !request.Regex && string.IsNullOrWhiteSpace(request.SessionId)
            && string.IsNullOrWhiteSpace(request.AgentInstanceId);
        if (string.IsNullOrWhiteSpace(request.WorkspaceId) ||
            (string.IsNullOrWhiteSpace(request.Query) && !(workspaceSearch && !string.IsNullOrWhiteSpace(request.Day))))
            return new RawSessionLogSearchResult(Array.Empty<RawSessionLogMatch>(), HasMore: false);

        var limit = Clamp(request.Limit, 1, MaxSearchLimit);
        // The admin search has a workspace grant. Keep agent/event ownership checks,
        // regex bounds and the per-session event-fold fallback on the scoped path.
        if (workspaceSearch)
            return await SearchWorkspaceMessagesAsync(request, limit, ct);

        var messages = await LoadMessageTranscriptAsync(
            request.WorkspaceId,
            request.SessionId,
            request.AgentInstanceId,
            before: null,
            limit: MaxScanRows,
            ct);

        var filtered = messages
            .Where(m => IsInDayRange(GetDay(m.CreatedAt), request.Day ?? request.FromDay, request.Day ?? request.ToDay))
            .OrderByDescending(m => m.CreatedAt)
            .ToList();

        var matches = request.Regex
            ? RegexMessageMatches(filtered, request.Query, limit)
            : TextMessageMatches(filtered, request.Query, limit);

        return new RawSessionLogSearchResult(
            matches.Take(limit).ToList(),
            HasMore: matches.Count > limit);
    }

    private async Task<RawSessionLogSearchResult> SearchWorkspaceMessagesAsync(
        RawSessionLogSearchRequest request, int limit, CancellationToken ct)
    {
        static long? DayStart(string value) =>
            DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
                : null;

        var start = DayStart(request.Day ?? request.FromDay ?? "0001-01-01");
        var last = DayStart(request.Day ?? request.ToDay ?? "9999-12-31");
        if (start is null || last is null || start > last)
            return new([], false, "contract_error", "Invalid search date range.");
        var end = last.Value + (long)TimeSpan.FromDays(1).TotalMilliseconds;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = db.ChatMessages.AsNoTracking().Where(m => m.WorkspaceId == request.WorkspaceId
            && (m.Role == "user" || m.Role == "agent" || m.Role == "assistant")
            && m.CreatedAt >= start.Value && m.CreatedAt < end);

        var term = request.Query;
        if (term.Length > 0)
        {
            if (_ftsEngine is not IMessageFullTextIndex index)
                return new([], false, "unavailable", "Message index is not configured.");
            var ids = await index.SearchMessagesAsync(request.WorkspaceId, term, start.Value, end, limit + 1,
                (after, token) => ReadMessageChangesAsync(db, request.WorkspaceId, after, token), ct);
            // Recheck scope against the authoritative rows, including deletes and moves racing a search.
            rows = rows.Where(m => ids.Contains(m.Id));
        }

        var page = rows.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Take(limit + 1).Select(m => new ChatMessageEntity
            {
                Id = m.Id, SessionId = m.SessionId, CreatedAt = m.CreatedAt,
                Role = m.Role, Content = m.Content, TurnId = m.TurnId,
            });
        var matches = new List<RawSessionLogMatch>(limit);
        var parts = term.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var more = false;
        await foreach (var row in page.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (parts.Any(p => !row.Content.Contains(p, StringComparison.OrdinalIgnoreCase))) continue;
            if (matches.Count == limit) { more = true; break; }
            var first = parts.FirstOrDefault() ?? "";
            var offset = row.Content.IndexOf(first, StringComparison.OrdinalIgnoreCase);
            matches.Add(ToMessageMatch(ToMessage(row, request.WorkspaceId), BuildSnippet(row.Content, offset, first.Length)));
        }
        return new(matches, more, Coverage: parts.Length == 0 ? "date" : "lucene");
    }

    private static async IAsyncEnumerable<MessageIndexChange> ReadMessageChangesAsync(
        PlatformDbContext db, string workspaceId, long after,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // Release the SQLite reader between batches, including during Lucene commits.
        const int size = 256;
        while (true)
        {
            var batch = await db.Database.SqlQuery<MessageIndexChange>($"""
                SELECT c.Revision, c.MessageId AS Id, coalesce(m.CreatedAt, 0) AS CreatedAt, m.Content AS Body
                FROM ChatMessageIndexChanges c
                LEFT JOIN ChatMessages m ON m.Id = c.MessageId AND m.WorkspaceId = c.WorkspaceId
                    AND m.Role IN ('user','agent','assistant')
                WHERE c.WorkspaceId = {workspaceId} AND c.Revision > {after}
                ORDER BY c.Revision LIMIT {size}
                """).ToListAsync(ct);
            foreach (var change in batch) yield return change;
            if (batch.Count < size) yield break;
            after = batch[^1].Revision;
        }
    }

    public async Task<RawSessionLogMessagePage> ReadMessagesAsync(
        string workspaceId,
        string sessionId,
        string? agentInstanceId = null,
        long? before = null,
        int limit = 20,
        CancellationToken ct = default,
        string? turnId = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(sessionId))
            return new RawSessionLogMessagePage(Array.Empty<RawSessionLogMessage>(), HasMore: false, NextCursor: null);

        var pageSize = Clamp(limit, 1, MaxMessageLimit);
        var messages = await LoadMessageTranscriptAsync(workspaceId, sessionId, agentInstanceId, before, pageSize + 1, ct, turnId);
        var hasMore = messages.Count > pageSize;
        var page = messages
            .Take(pageSize)
            .OrderBy(m => ParseRecordedAtMillis(m.CreatedAt))
            .ToList();

        return new RawSessionLogMessagePage(
            page,
            hasMore,
            hasMore ? page.Min(m => ParseRecordedAtMillis(m.CreatedAt)) : null);
    }

    public async Task<RawSessionLogReadResult> ReadSessionAsync(
        string workspaceId,
        string sessionId,
        long? afterSequence = null,
        int limit = 100,
        string? agentInstanceId = null,
        CancellationToken ct = default,
        string? turnId = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(sessionId))
            return new RawSessionLogReadResult(Array.Empty<RawSessionLogEvent>(), HasMore: false, NextSequence: null);

        var pageSize = Clamp(limit, 1, MaxListLimit);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var query = db.ConversationEvents
            .AsNoTracking()
            .Where(e => e.WorkspaceId == workspaceId && e.ConversationId == sessionId);

        if (!string.IsNullOrWhiteSpace(turnId))
            query = query.Where(e => e.TurnId == turnId);

        if (!string.IsNullOrWhiteSpace(agentInstanceId))
            query = query.Where(e => e.AgentId == agentInstanceId);

        if (afterSequence is not null)
            query = query.Where(e => e.Sequence > afterSequence.Value);

        var rows = await query
            .OrderBy(e => e.Sequence)
            .Take(pageSize + 1)
            .ToListAsync(ct);

        var hasMore = rows.Count > pageSize;
        var events = rows
            .Take(pageSize)
            .Select(ToEvent)
            .ToList();

        return new RawSessionLogReadResult(
            events,
            hasMore,
            hasMore ? events.LastOrDefault()?.SequenceNum : null);
    }

    /// <summary>按 ChatMessages.Id 查询单条消息。</summary>
    public async Task<RawSessionLogMessage?> GetMessageByIdAsync(
        string workspaceId,
        long messageId,
        CancellationToken ct = default, string? agentInstanceId = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return null;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.ChatMessages
            .AsNoTracking()
            .Where(m => m.WorkspaceId == workspaceId && m.Id == messageId &&
                (agentInstanceId == null || m.AgentInstanceId == agentInstanceId))
            .FirstOrDefaultAsync(ct);

        return row is not null ? ToMessage(row, workspaceId) : null;
    }

    private async Task<List<RawSessionLogMessage>> LoadMessageTranscriptAsync(
        string workspaceId,
        string? sessionId,
        string? agentInstanceId,
        long? before,
        int limit,
        CancellationToken ct,
        string? turnId = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return [];

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var sessionIds = await GetWorkspaceSessionIdsAsync(db, workspaceId, sessionId, agentInstanceId, ct);
        if (sessionIds.Count == 0)
            return [];

        var pageSize = Clamp(limit, 1, MaxScanRows);
        var query = db.ChatMessages
            .AsNoTracking()
            .Where(m => sessionIds.Contains(m.SessionId));

        // Filter before pagination: an old turn must remain reachable in a long session.
        if (!string.IsNullOrWhiteSpace(turnId))
            query = query.Where(m => m.TurnId == turnId);

        if (!string.IsNullOrWhiteSpace(agentInstanceId))
            query = query.Where(m => m.AgentInstanceId == agentInstanceId);

        if (before is not null)
            query = query.Where(m => m.CreatedAt < before.Value);

        var materialized = await query
            .OrderByDescending(m => m.CreatedAt)
            .Take(pageSize)
            .ToListAsync(ct);

        if (materialized.Count > 0)
        {
            var workspaceBySession = sessionIds.ToDictionary(id => id, _ => workspaceId, StringComparer.Ordinal);
            return materialized
                .Select(m => ToMessage(m, workspaceBySession[m.SessionId]))
                .ToList();
        }

        if (string.IsNullOrWhiteSpace(sessionId))
            return [];

        return await BuildFallbackMessagesFromEventLogAsync(db, workspaceId, sessionId, agentInstanceId, before, pageSize, ct, turnId);
    }

    /// <summary>
    /// 列出工作区内存在原始事件的会话（conversation）ID。
    /// 会话 ID 即 conversation_events.conversation_id，与 ChatMessages.session_id 语义一致。
    /// </summary>
    private static async Task<List<string>> GetWorkspaceSessionIdsAsync(
        PlatformDbContext db,
        string workspaceId,
        string? sessionId,
        string? agentInstanceId,
        CancellationToken ct)
    {
        var query = db.ConversationEvents
            .AsNoTracking()
            .Where(e => e.WorkspaceId == workspaceId);

        if (!string.IsNullOrWhiteSpace(sessionId))
            query = query.Where(e => e.ConversationId == sessionId);

        if (!string.IsNullOrWhiteSpace(agentInstanceId))
            query = query.Where(e => e.AgentId == agentInstanceId);

        return await query
            .Select(e => e.ConversationId)
            .Distinct()
            .Take(MaxScanRows)
            .ToListAsync(ct);
    }

    /// <summary>
    /// ChatMessages 投影表为空时的降级路径：用 ConversationTranscriptFold
    /// 从 conversation_events 重建消息转录（用户消息 + 助手最终回复），
    /// 不伪造旧 delta/done/usage 传输帧。
    /// </summary>
    private static async Task<List<RawSessionLogMessage>> BuildFallbackMessagesFromEventLogAsync(
        PlatformDbContext db,
        string workspaceId,
        string sessionId,
        string? agentInstanceId,
        long? before,
        int limit,
        CancellationToken ct,
        string? turnId = null)
    {
        var entities = await db.ConversationEvents
            .AsNoTracking()
            .Where(e => e.WorkspaceId == workspaceId
                && e.ConversationId == sessionId
                && (string.IsNullOrWhiteSpace(turnId) || e.TurnId == turnId)
                && (string.IsNullOrWhiteSpace(agentInstanceId) || e.AgentId == agentInstanceId))
            .OrderBy(e => e.Sequence)
            .Take(MaxScanRows + 1)
            .ToListAsync(ct);

        if (entities.Count > MaxScanRows)
            throw new InvalidOperationException("Transcript reconstruction exceeded the bounded event scan. Use read_raw_events with diagnostic=true, session_id, turn_id and after_sequence to page through the original events.");

        var events = entities.Select(ToConversationEvent).ToList();
        var transcript = ConversationTranscriptFold.Fold(events);

        var messages = MapTranscriptToMessages(sessionId, workspaceId, transcript, events);

        var filtered = before is null
            ? messages
            : messages.Where(m => ParseRecordedAtMillis(m.CreatedAt) < before.Value).ToList();

        return filtered
            .OrderByDescending(m => ParseRecordedAtMillis(m.CreatedAt))
            .Take(limit)
            .ToList();
    }

    /// <summary>
    /// 把折叠后的 ConversationTranscript 映射为面向 Agent 的 RawSessionLogMessage 列表：
    /// 每个 turn 的 UserMessageText → role="user"，AssistantText（或 Reply）→ role="assistant"，
    /// 按 turn 首个事件 sequence 顺序排列；CreatedAt 取 turn 首个事件 OccurredAt。
    /// </summary>
    private static List<RawSessionLogMessage> MapTranscriptToMessages(
        string conversationId,
        string workspaceId,
        ConversationTranscript transcript,
        IReadOnlyList<ConversationEvent> events)
    {
        // turnId → 首个事件（用于 OccurredAt / WorkspaceId 定位）。
        var firstByTurn = events
            .GroupBy(e => e.TurnId, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(e => e.Sequence).First(),
                StringComparer.Ordinal);

        var messages = new List<RawSessionLogMessage>();
        foreach (var turn in transcript.Turns)
        {
            if (!firstByTurn.TryGetValue(turn.TurnId, out var first))
                continue;

            var occurredAt = OccurredAtString(first);
            var day = GetDay(occurredAt);

            if (!string.IsNullOrWhiteSpace(turn.UserMessageText))
            {
                var sequence = turn.UserMessageEvidence?.Sequence ?? turn.FirstSequence;
                messages.Add(new RawSessionLogMessage(
                    turn.UserMessageEvidence?.EventId ?? $"{turn.TurnId}-user",
                    conversationId,
                    workspaceId,
                    "user",
                    turn.UserMessageText,
                    occurredAt,
                    $"conversation-log:{day}:{conversationId}:{sequence}", TurnId: turn.TurnId));
            }

            var assistantText = !string.IsNullOrWhiteSpace(turn.AssistantText)
                ? turn.AssistantText
                : turn.Reply;
            if (!string.IsNullOrWhiteSpace(assistantText))
            {
                var sequence = turn.AssistantTextEvidence?.Sequence ?? turn.FirstSequence;
                messages.Add(new RawSessionLogMessage(
                    turn.AssistantTextEvidence?.EventId
                        ?? turn.TerminalEvidence?.EventId
                        ?? $"{turn.TurnId}-agent",
                    conversationId,
                    workspaceId,
                    "agent",
                    assistantText,
                    occurredAt,
                    $"conversation-log:{day}:{conversationId}:{sequence}", TurnId: turn.TurnId));
            }
        }

        return messages;
    }

    private async Task<List<ConversationEventEntity>> LoadWorkspaceRowsAsync(
        string workspaceId,
        string? sessionId,
        string? agentInstanceId,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var query = db.ConversationEvents
            .AsNoTracking()
            .Where(e => e.WorkspaceId == workspaceId);

        if (!string.IsNullOrWhiteSpace(sessionId))
            query = query.Where(e => e.ConversationId == sessionId);

        if (!string.IsNullOrWhiteSpace(agentInstanceId))
            query = query.Where(e => e.AgentId == agentInstanceId);

        return await query
            .OrderByDescending(e => e.OccurredAt)
            .Take(MaxScanRows)
            .ToListAsync(ct);
    }

    private static List<RawSessionLogMatch> TextMatches(
        IReadOnlyList<ConversationEventEntity> rows,
        string query,
        int limit)
    {
        var matches = new List<RawSessionLogMatch>();
        foreach (var row in rows)
        {
            var haystack = BuildSearchText(row);
            var index = haystack.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;

            matches.Add(ToMatch(row, BuildSnippet(haystack, index, query.Length)));
            if (matches.Count > limit) break;
        }
        return matches;
    }

    private static List<RawSessionLogMatch> RegexMatches(
        IReadOnlyList<ConversationEventEntity> rows,
        string pattern,
        int limit)
    {
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException)
        {
            return new List<RawSessionLogMatch>();
        }

        var matches = new List<RawSessionLogMatch>();
        foreach (var row in rows)
        {
            var haystack = BuildSearchText(row);
            var match = regex.Match(haystack);
            if (!match.Success) continue;

            matches.Add(ToMatch(row, BuildSnippet(haystack, match.Index, match.Length)));
            if (matches.Count > limit) break;
        }
        return matches;
    }

    private static string BuildSearchText(ConversationEventEntity row)
        => $"{row.Type}\n{row.Payload}";

    private static RawSessionLogMatch ToMatch(ConversationEventEntity row, string snippet)
        => new(
            row.ConversationId,
            row.WorkspaceId,
            GetDay(row.OccurredAt),
            row.Sequence,
            row.Type,
            row.OccurredAt,
            snippet,
            BuildEvidenceRef(row));

    private static RawSessionLogEvent ToEvent(ConversationEventEntity row)
        => new(
            row.ConversationId,
            row.WorkspaceId,
            GetDay(row.OccurredAt),
            row.Sequence,
            row.Type,
            row.Payload,
            row.OccurredAt,
            BuildEvidenceRef(row));

    private static RawSessionLogMessage ToMessage(ChatMessageEntity row, string workspaceId)
        => new(
            row.Id.ToString(),
            row.SessionId,
            workspaceId,
            row.Role,
            row.Content,
            DateTimeOffset.FromUnixTimeMilliseconds(row.CreatedAt).UtcDateTime.ToString("O"),
            $"session-message:{GetDay(DateTimeOffset.FromUnixTimeMilliseconds(row.CreatedAt).UtcDateTime.ToString("O"))}:{row.SessionId}:{row.Id}",
            TurnId: row.TurnId);

    private static string BuildEvidenceRef(ConversationEventEntity row)
        => $"conversation-log:{GetDay(row.OccurredAt)}:{row.ConversationId}:{row.Sequence}";

    // ── entity → ConversationEvent record 映射（供 ConversationTranscriptFold 使用）──

    private static ConversationEvent ToConversationEvent(ConversationEventEntity e)
        => new()
        {
            EventId = e.EventId,
            ConversationId = e.ConversationId,
            Sequence = e.Sequence,
            WorkspaceId = e.WorkspaceId,
            TurnId = e.TurnId,
            CommandId = e.CommandId,
            RunId = e.RunId,
            MessageId = e.MessageId,
            Type = e.Type,
            SchemaVersion = e.SchemaVersion,
            OccurredAt = ParseDateTimeOffset(e.OccurredAt),
            CommittedAt = ParseDateTimeOffset(e.CommittedAt),
            CorrelationId = e.CorrelationId,
            CausationId = e.CausationId,
            ProducerEventId = e.ProducerEventId,
            AgentId = e.AgentId,
            SourceKind = ParseSourceKind(e.SourceKind),
            Payload = ParsePayload(e.Payload),
        };

    private static DateTimeOffset ParseDateTimeOffset(string value)
        => DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.MinValue;

    private static JsonElement ParsePayload(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return default;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static ConversationEventSourceKind? ParseSourceKind(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        return Enum.TryParse<ConversationEventSourceKind>(raw, ignoreCase: true, out var kind)
            ? kind
            : null;
    }

    private static string OccurredAtString(ConversationEvent e)
        => e.OccurredAt == DateTimeOffset.MinValue ? string.Empty : e.OccurredAt.ToString("O");

    private static string GetDay(string recordedAt)
        => string.IsNullOrWhiteSpace(recordedAt)
            ? string.Empty
            : recordedAt.Length >= 10 ? recordedAt[..10] : recordedAt;

    private static bool IsInDayRange(string day, string? fromDay, string? toDay)
    {
        if (string.IsNullOrWhiteSpace(day)) return false;
        if (!string.IsNullOrWhiteSpace(fromDay) && string.CompareOrdinal(day, fromDay) < 0) return false;
        if (!string.IsNullOrWhiteSpace(toDay) && string.CompareOrdinal(day, toDay) > 0) return false;
        return true;
    }

    private static List<RawSessionLogMatch> TextMessageMatches(
        IReadOnlyList<RawSessionLogMessage> messages,
        string query,
        int limit)
    {
        var matches = new List<RawSessionLogMatch>();
        foreach (var message in messages)
        {
            var index = message.Content.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;

            matches.Add(ToMessageMatch(message, BuildSnippet(message.Content, index, query.Length)));
            if (matches.Count > limit) break;
        }
        return matches;
    }

    private static List<RawSessionLogMatch> RegexMessageMatches(
        IReadOnlyList<RawSessionLogMessage> messages,
        string pattern,
        int limit)
    {
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException)
        {
            return [];
        }

        var matches = new List<RawSessionLogMatch>();
        foreach (var message in messages)
        {
            var match = regex.Match(message.Content);
            if (!match.Success) continue;

            matches.Add(ToMessageMatch(message, BuildSnippet(message.Content, match.Index, match.Length)));
            if (matches.Count > limit) break;
        }
        return matches;
    }

    private static RawSessionLogMatch ToMessageMatch(RawSessionLogMessage message, string snippet)
        => new(
            message.SessionId,
            message.WorkspaceId,
            GetDay(message.CreatedAt),
            ParseMessageSequence(message.MessageId),
            "message",
            message.CreatedAt,
            snippet,
            message.EvidenceRef,
            message.Content,
            message.TurnId);

    private static string BuildSnippet(string text, int matchIndex, int matchLength)
    {
        const int context = 120;
        var start = Math.Max(0, matchIndex - context);
        var end = Math.Min(text.Length, matchIndex + Math.Max(matchLength, 1) + context);
        var snippet = text[start..end].Replace("\r", " ").Replace("\n", " ");
        if (start > 0) snippet = "..." + snippet;
        if (end < text.Length) snippet += "...";
        return snippet;
    }

    private static string? TryReadStringProperty(string json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static long ParseMessageSequence(string messageId)
        => long.TryParse(messageId, out var parsed)
            ? parsed
            : 0;

    private static long ParseRecordedAtMillis(string recordedAt)
        => DateTimeOffset.TryParse(recordedAt, out var parsed)
            ? parsed.ToUnixTimeMilliseconds()
            : 0;

    private static int Clamp(int value, int min, int max)
        => Math.Min(Math.Max(value, min), max);

}
