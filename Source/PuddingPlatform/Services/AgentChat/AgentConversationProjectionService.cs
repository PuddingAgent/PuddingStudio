using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Services;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;
using System.Text;
using System.Text.Json;

namespace PuddingPlatform.Services.AgentChat;

/// <summary>Builds renderable Agent conversation projections from the canonical Conversation Event Store.</summary>
public interface IAgentConversationProjectionService
{
    Task<AgentConversationView> GetConversationAsync(string workspaceId, string ownerUserId, string agentId, CancellationToken ct);

    Task<MessageProcessDetailsView?> GetMessageProcessItemsAsync(
        string workspaceId,
        string ownerUserId,
        string agentId,
        string messageId,
        CancellationToken ct);

    /// <summary>Lightweight cursor check — returns the canonical conversation head.</summary>
    Task<long> GetConversationCursorAsync(string workspaceId, string ownerUserId, string agentId, CancellationToken ct);
}

/// <summary>Default conversation projection service for the single-user Agent chat client.</summary>
public sealed class AgentConversationProjectionService(
    PlatformApiClient api,
    WorkspaceAgentFileService workspaceAgentFileService,
    SessionRedirectStore redirectStore,
    PlatformDbContext db,
    ILogger<AgentConversationProjectionService> logger,
    AgentMainSessionResolver? mainSessionResolver = null) : IAgentConversationProjectionService
{
    private const string DefaultOwnerUserId = "single-user";
    private const int ConversationMessageLimit = 20;
    private const int ConversationMessageCandidateLimit = ConversationMessageLimit * 3;
    private const int ActiveRunProcessItemLimit = 64;
    private static readonly TimeSpan ActiveRunStaleAfter = TimeSpan.FromMinutes(5);
    private static readonly string[] ActiveRunVisibleProcessEventTypes =
    [
        // 正文增量也进活动快照过程项（kind=text）：前端 TurnSurfaceStore 才能
        // 在运行态就构建「文本段 ⇄ 思考 ⇄ 工具 ⇄ 委派」交错投影，与完成态
        // 明细水合同构，消除运行/终态的投影源切换与节点重排。64 条窗口只
        // 覆盖最近活动，完整轨迹仍由完成态明细接口提供。
        ConversationEventTypes.MessageContentAppended,
        ConversationEventTypes.MessageThinkingSummaryAppended,
        ConversationEventTypes.ToolCallRequested,
        ConversationEventTypes.ToolCallCompleted,
        ConversationEventTypes.ToolCallFailed,
        // 委派轨迹：live 快照也带子代理生命周期（64 条窗口内），
        // 前端 DelegationRow 才能在运行中渲染委派行。
        ConversationEventTypes.SubAgentRunCreated,
        ConversationEventTypes.SubAgentRunCompleted,
        ConversationEventTypes.SubAgentRunBudgetExhausted,
        ConversationEventTypes.SubAgentRunFailed,
        ConversationEventTypes.SubAgentRunCancelled,
        ConversationEventTypes.SubAgentRunTimedOut,
        ConversationEventTypes.SubAgentRunInterrupted,
    ];
    /// <summary>
    /// 子代理运行生命周期事件（canonical 名，见 ConversationEventTypes）。挂在父回复的
    /// message_id 下、run_id 为子 run，因此明细查询需放宽 run 过滤才能恢复委派轨迹。
    /// </summary>
    private static readonly string[] SubAgentRunLifecycleEventTypes =
    [
        ConversationEventTypes.SubAgentRunCreated,
        ConversationEventTypes.SubAgentRunStarted,
        ConversationEventTypes.SubAgentRunCompleted,
        ConversationEventTypes.SubAgentRunBudgetExhausted,
        ConversationEventTypes.SubAgentRunFailed,
        ConversationEventTypes.SubAgentRunCancelled,
        ConversationEventTypes.SubAgentRunTimedOut,
        ConversationEventTypes.SubAgentRunInterrupted,
    ];
    private static readonly string[] MessageProcessEventTypes =
    [
        ConversationEventTypes.MessageThinkingSummaryAppended,
        ConversationEventTypes.ToolCallRequested,
        ConversationEventTypes.ToolCallCompleted,
        ConversationEventTypes.ToolCallFailed,
        .. SubAgentRunLifecycleEventTypes,
    ];
    /// <summary>
    /// 单消息全量明细额外包含 message.content.appended（kind=text），供前端在
    /// bootstrap 时按同一事件流重建「正文段 ⇄ 思考 ⇄ 工具 ⇄ 委派」的交错顺序。
    /// 会话级摘要计数（TotalItems 等）不把正文增量算作过程条目，故不并入 MessageProcessEventTypes。
    /// </summary>
    private static readonly string[] MessageDetailEventTypes =
    [
        .. MessageProcessEventTypes,
        ConversationEventTypes.MessageContentAppended,
    ];
    private static readonly string[] MessageProjectionEventTypes =
    [
        .. MessageProcessEventTypes,
        ConversationEventTypes.TurnCompleted,
    ];

    public async Task<AgentConversationView> GetConversationAsync(
        string workspaceId,
        string ownerUserId,
        string agentId,
        CancellationToken ct)
    {
        ownerUserId = NormalizeOwnerUserId(ownerUserId);

        var agent = await workspaceAgentFileService.GetAgentAsync(workspaceId, agentId, ct);
        SessionRecord? main;
        if (mainSessionResolver is not null)
        {
            // 有界身份解析：redirect → Manifest MainSessionId → FindMainAsync，不拉整个工作区会话列表。
            main = await mainSessionResolver.ResolveAsync(workspaceId, ownerUserId, agentId, ct);
        }
        else
        {
            var sessions = await api.GetSessionsAsync(workspaceId, ct);
            main = await ResolveAgentMainSessionAsync(
                workspaceId,
                ownerUserId,
                agentId,
                agent,
                sessions,
                ct);
        }

        if (main is null)
        {
            return new AgentConversationView(
                workspaceId,
                ownerUserId,
                agentId,
                "",
                [],
                null,
                0,
                DateTimeOffset.UtcNow);
        }

        var agentDisplayName = ResolveAgentDisplayName(agent, agentId);
        var messageRows = await db.ChatMessages
            .AsNoTracking()
            .Where(m => m.SessionId == main.SessionId)
            .Where(m => m.Content != RuntimeDispatchMarkers.DuplicateMessagePlaceholder)
            .Where(m => m.Content != RuntimeDispatchMarkers.DuplicateMessagePlaceholderLegacyHyphen)
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Take(ConversationMessageCandidateLimit)
            .Select(m => new ConversationMessageRow(
                m.Id,
                m.MessageId,
                m.Role,
                m.Content,
                m.TurnId,
                m.MetadataJson,
                m.ContentPartsJson,
                m.CreatedAt))
            .ToListAsync(ct);
        messageRows.Reverse();
        messageRows = DeduplicateCanonicalMessageRows(messageRows)
            .TakeLast(ConversationMessageLimit)
            .ToList();

        var messageIds = messageRows
            .Select(m => m.MessageId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var messageTurnRows = messageIds.Count == 0
            ? []
            : await db.ChatExecutionCommands
                .AsNoTracking()
                .Where(c => c.SessionId == main.SessionId)
                .Where(c => messageIds.Contains(c.UserMessageId) || messageIds.Contains(c.MessageId))
                .Select(c => new { c.UserMessageId, c.MessageId, c.TurnId })
                .ToListAsync(ct);
        var turnIdByMessageId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var command in messageTurnRows)
        {
            if (!string.IsNullOrWhiteSpace(command.UserMessageId))
                turnIdByMessageId[command.UserMessageId] = command.TurnId;
            if (!string.IsNullOrWhiteSpace(command.MessageId))
                turnIdByMessageId[command.MessageId] = command.TurnId;
        }
        var messageEvents = await LoadMessageProcessEventsAsync(
            main.SessionId, messageIds, ct);

        var completedProcessByMessageId = BuildCompletedProcessSummaryByMessageId(messageEvents);
        var messages = messageRows
            .Select(m => BuildConversationMessageView(
                m,
                ownerUserId,
                agentId,
                agentDisplayName,
                !string.IsNullOrWhiteSpace(m.TurnId)
                    ? m.TurnId
                    : turnIdByMessageId.GetValueOrDefault(m.MessageId),
                completedProcessByMessageId))
            .ToList();

        // Failed turns may have no ChatMessages reply. Project their outcome onto
        // the visible input, without inventing an assistant transcript message.
        var visibleTurnIds = messages.Select(m => m.TurnId).OfType<string>().Distinct().ToList();
        var terminalEvents = await LoadTerminalEventsAsync(
            main.SessionId, visibleTurnIds, ct);
        var outcomes = terminalEvents.GroupBy(e => e.TurnId)
            .ToDictionary(g => g.Key, g => ProjectTurnOutcome(g.Last()), StringComparer.Ordinal);
        messages = messages.Select(m => m with
        {
            TurnOutcome = m.TurnId is not null ? outcomes.GetValueOrDefault(m.TurnId) : null,
        }).ToList();

        // 根 run 选择（2026-08-25 修复子代理抢占 active 快照）：不再取「最新任意
        // runId 事件」——子代理生命周期事件挂父 message_id 但携带子 run_id，会
        // 整体抢占快照。根 run = 最新 turn.started 的 RunId；快照按其 TurnId
        // 聚合父 Agent 正文/思考/工具与子代理生命周期事件（正文按根 RunId 收敛，
        // 子 run 的 content 不并入父快照）；根 run 已终态 → 无 active run。
        // 2026-10-18：先由最近 ChatExecutionCommand 得到当前 Turn，再走
        // (conversation_id,turn_id,sequence) 收敛查询，避免扫描整会话事件。
        var currentTurnId = await db.ChatExecutionCommands
            .AsNoTracking()
            .Where(command => command.SessionId == main.SessionId)
            .OrderByDescending(command => command.CreatedAt)
            .ThenByDescending(command => command.Id)
            .Select(command => command.TurnId)
            .FirstOrDefaultAsync(ct);
        ConversationEventEntity? rootTurnStarted = null;
        if (!string.IsNullOrWhiteSpace(currentTurnId))
        {
            rootTurnStarted = await db.ConversationEvents
                .AsNoTracking()
                .Where(e => e.ConversationId == main.SessionId && e.TurnId == currentTurnId)
                .Where(e => e.Type == ConversationEventTypes.TurnStarted)
                .OrderByDescending(e => e.Sequence)
                .FirstOrDefaultAsync(ct);
        }

        if (rootTurnStarted is null)
        {
            rootTurnStarted = await db.ConversationEvents
                .AsNoTracking()
                .Where(e => e.ConversationId == main.SessionId)
                .Where(e => e.Type == ConversationEventTypes.TurnStarted)
                .OrderByDescending(e => e.Sequence)
                .FirstOrDefaultAsync(ct);
        }

        AgentRunView? activeRun = null;
        string? latestTurnEventAt = null;
        if (rootTurnStarted is not null && !string.IsNullOrWhiteSpace(rootTurnStarted.RunId))
        {
            var rootRunId = rootTurnStarted.RunId;
            var rootTerminalExists = await db.ConversationEvents
                .AsNoTracking()
                .Where(e => e.ConversationId == main.SessionId && e.TurnId == rootTurnStarted.TurnId)
                .Where(e => TerminalEventTypes.Contains(e.Type))
                .AnyAsync(ct);
            if (!rootTerminalExists)
            {
                var activeRunQuery = db.ConversationEvents
                    .AsNoTracking()
                    .Where(e => e.ConversationId == main.SessionId && e.TurnId == rootTurnStarted.TurnId);
                var firstRunEventAt = await activeRunQuery
                    .OrderBy(e => e.Sequence)
                    .Select(e => e.OccurredAt)
                    .FirstOrDefaultAsync(ct);
                var outputEvents = await activeRunQuery
                    .Where(e => e.RunId == rootRunId)
                    .Where(e =>
                        e.Type == ConversationEventTypes.TurnStarted
                        || e.Type == ConversationEventTypes.MessageContentAppended
                        || e.Type == ApprovalEventTypes.ApprovalRequested
                        || e.Type == ApprovalEventTypes.ApprovalResolved)
                    .OrderBy(e => e.Sequence)
                    .ToListAsync(ct);
                var processMetadata = await activeRunQuery
                    .Where(e => ActiveRunVisibleProcessEventTypes.Contains(e.Type))
                    .OrderBy(e => e.Sequence)
                    .Select(e => new ActiveProcessEventMetadata(e.Type, e.Sequence, e.OccurredAt))
                    .ToListAsync(ct);
                var recentProcessEvents = await activeRunQuery
                    .Where(e => ActiveRunVisibleProcessEventTypes.Contains(e.Type))
                    .OrderByDescending(e => e.Sequence)
                    .Take(ActiveRunProcessItemLimit)
                    .ToListAsync(ct);
                recentProcessEvents.Reverse();
                var latestTurnEvent = await activeRunQuery
                    .OrderByDescending(e => e.Sequence)
                    .Select(e => new { e.Sequence, e.OccurredAt, e.CommandId })
                    .FirstOrDefaultAsync(ct);
                latestTurnEventAt = latestTurnEvent?.OccurredAt;
                // CommandId：根 turn 事件链中最近非空值（子代理事件不携带）。
                var commandId = latestTurnEvent?.CommandId
                    ?? rootTurnStarted.CommandId;
                var commandClientId = string.IsNullOrWhiteSpace(commandId)
                    ? null
                    : await db.ChatExecutionCommands
                        .AsNoTracking()
                        .Where(c => c.CommandId == commandId)
                        .Select(c => c.UserMessageId)
                        .FirstOrDefaultAsync(ct);

                // 窗口边界：64 条窗口只是最近活动；更早轨迹由完成态明细水合恢复。
                var window = new TurnEventWindow(
                    rootTurnStarted.TurnId,
                    latestTurnEvent?.Sequence ?? rootTurnStarted.Sequence,
                    processMetadata.Count > 0 ? processMetadata[0].Sequence : rootTurnStarted.Sequence,
                    processMetadata.Count > 0 ? processMetadata[^1].Sequence : rootTurnStarted.Sequence,
                    recentProcessEvents.Count < processMetadata.Count);

                activeRun = BuildActiveRun(
                    workspaceId,
                    ownerUserId,
                    agentId,
                    main,
                    commandClientId,
                    rootRunId,
                    latestTurnEvent?.OccurredAt ?? rootTurnStarted.OccurredAt,
                    latestTurnEvent?.Sequence ?? rootTurnStarted.Sequence,
                    firstRunEventAt,
                    outputEvents,
                    recentProcessEvents,
                    BuildActiveProcessSummary(processMetadata),
                    window);
            }
        }

        var eventCursor = await GetEventCursorAsync(main.SessionId, ct);
        var updatedAt = latestTurnEventAt is null
            ? main.LastActiveAt
            : ParseOccurredAt(latestTurnEventAt);

        return new AgentConversationView(
            workspaceId,
            ownerUserId,
            agentId,
            main.SessionId,
            messages,
            activeRun,
            eventCursor,
            updatedAt);
    }

    internal static ConversationTurnOutcomeView ProjectTurnOutcome(ConversationEventEntity evt)
    {
        var status = evt.Type == ConversationEventTypes.TurnFailed ? "failed"
            : evt.Type == ConversationEventTypes.TurnCancelled ? "cancelled" : "succeeded";
        string? errorCode = null;
        string? errorMessage = null;
        try
        {
            using var payload = JsonDocument.Parse(evt.Payload);
            if (payload.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (payload.RootElement.TryGetProperty("errorCode", out var code) && code.ValueKind == JsonValueKind.String)
                    errorCode = code.GetString();
                if (payload.RootElement.TryGetProperty("errorMessage", out var message) && message.ValueKind == JsonValueKind.String)
                    errorMessage = message.GetString();
            }
        }
        catch (JsonException) { /* The canonical terminal status remains visible. */ }
        return new(status, errorCode, errorMessage);
    }

    public async Task<MessageProcessDetailsView?> GetMessageProcessItemsAsync(
        string workspaceId,
        string ownerUserId,
        string agentId,
        string messageId,
        CancellationToken ct)
    {
        ownerUserId = NormalizeOwnerUserId(ownerUserId);
        if (string.IsNullOrWhiteSpace(messageId))
            return null;

        SessionRecord? main;
        if (mainSessionResolver is not null)
        {
            main = await mainSessionResolver.ResolveAsync(workspaceId, ownerUserId, agentId, ct);
        }
        else
        {
            var sessions = await api.GetSessionsAsync(workspaceId, ct);
            var agent = await workspaceAgentFileService.GetAgentAsync(workspaceId, agentId, ct);
            main = await ResolveAgentMainSessionAsync(
                workspaceId,
                ownerUserId,
                agentId,
                agent,
                sessions,
                ct);
        }
        if (main is null)
            return null;

        var message = await db.ChatMessages
            .AsNoTracking()
            .FirstOrDefaultAsync(
                m => m.SessionId == main.SessionId && m.MessageId == messageId,
                ct);
        if (message is null)
            return null;

        // 消息存在但非助手回复角色（如 user / peer-input / system）时合法无过程项，返回 200 空列表而非 404。
        if (!IsAssistantMessageRole(message.Role))
            return new MessageProcessDetailsView(messageId, null, Array.Empty<ProcessSummaryItem>(), null);

        var completedRunId = await db.ConversationEvents
            .AsNoTracking()
            .Where(e => e.ConversationId == main.SessionId)
            .Where(e => e.MessageId == messageId)
            .Where(e => e.Type == ConversationEventTypes.TurnCompleted)
            .OrderByDescending(e => e.Sequence)
            .Select(e => e.RunId)
            .FirstOrDefaultAsync(ct);

        IReadOnlyList<ProcessSummaryItem> processItems;
        TurnEventWindow? window = null;
        if (string.IsNullOrWhiteSpace(completedRunId))
        {
            processItems = BuildTranscriptProcessItems(message, logger);
        }
        else
        {
            var processEvents = await db.ConversationEvents
                .AsNoTracking()
                .Where(e => e.ConversationId == main.SessionId)
                .Where(e => e.MessageId == messageId)
                // 父 run 事件按 completedRunId 收敛；子代理事件挂同一 message_id 但携带
                // 子 run_id，放宽为按类型纳入，委派轨迹才能在完成后被回放。
                .Where(e => e.RunId == completedRunId || SubAgentRunLifecycleEventTypes.Contains(e.Type))
                .Where(e => MessageDetailEventTypes.Contains(e.Type))
                .OrderBy(e => e.Sequence)
                .ToListAsync(ct);
            var eventItems = processEvents
                .Select(e => TryBuildEventProcessItem(e, out var item) ? item : null)
                .Where(item => item is not null)
                .Cast<ProcessSummaryItem>()
                .ToList();
            processItems = MergeMessageProcessItems(message, eventItems, logger);
            // 明细为全量集合（无截断）：窗口边界供前端对齐 sequence 游标。
            if (processEvents.Count > 0
                && !string.IsNullOrWhiteSpace(message.TurnId ?? completedRunId))
            {
                window = new TurnEventWindow(
                    message.TurnId ?? completedRunId!,
                    processEvents[^1].Sequence,
                    processEvents[0].Sequence,
                    processEvents[^1].Sequence,
                    HasMoreBefore: false);
            }
        }

        return new MessageProcessDetailsView(messageId, completedRunId, processItems, window);
    }

    public async Task<long> GetConversationCursorAsync(
        string workspaceId,
        string ownerUserId,
        string agentId,
        CancellationToken ct)
    {
        ownerUserId = NormalizeOwnerUserId(ownerUserId);

        var sessions = await api.GetSessionsAsync(workspaceId, ct);
        var agent = await workspaceAgentFileService.GetAgentAsync(workspaceId, agentId, ct);
        var main = await ResolveAgentMainSessionAsync(
            workspaceId,
            ownerUserId,
            agentId,
            agent,
            sessions,
            ct);

        return main is null ? 0 : await GetEventCursorAsync(main.SessionId, ct);
    }

    private async Task<List<MessageProcessEvent>> LoadMessageProcessEventsAsync(
        string conversationId,
        IReadOnlyList<string> messageIds,
        CancellationToken ct)
    {
        var result = new List<MessageProcessEvent>();
        foreach (var messageId in messageIds
                     .Where(id => !string.IsNullOrWhiteSpace(id))
                     .Distinct(StringComparer.Ordinal))
        {
            var id = messageId;
            var events = await db.ConversationEvents
                .AsNoTracking()
                .Where(e => e.ConversationId == conversationId && e.MessageId == id)
                .Where(e => MessageProjectionEventTypes.Contains(e.Type))
                .OrderBy(e => e.Sequence)
                .Select(e => new MessageProcessEvent(
                    e.MessageId!,
                    e.RunId,
                    e.Type,
                    e.Sequence,
                    e.OccurredAt))
                .ToListAsync(ct);
            result.AddRange(events);
        }

        result.Sort((left, right) => left.Sequence.CompareTo(right.Sequence));
        return result;
    }

    private async Task<List<ConversationEventEntity>> LoadTerminalEventsAsync(
        string conversationId,
        IReadOnlyList<string> turnIds,
        CancellationToken ct)
    {
        var result = new List<ConversationEventEntity>();
        foreach (var turnId in turnIds
                     .Where(id => !string.IsNullOrWhiteSpace(id))
                     .Distinct(StringComparer.Ordinal))
        {
            var id = turnId;
            var events = await db.ConversationEvents
                .AsNoTracking()
                .Where(e => e.ConversationId == conversationId && e.TurnId == id)
                .Where(e => TerminalEventTypes.Contains(e.Type))
                .OrderBy(e => e.Sequence)
                .ToListAsync(ct);
            result.AddRange(events);
        }

        result.Sort((left, right) => left.Sequence.CompareTo(right.Sequence));
        return result;
    }

    private async Task<long> GetEventCursorAsync(string conversationId, CancellationToken ct)
    {
        var head = await db.ConversationHeads
            .AsNoTracking()
            .Where(item => item.ConversationId == conversationId)
            .Select(item => (long?)item.HeadSequence)
            .FirstOrDefaultAsync(ct);
        if (head.HasValue)
            return head.Value;

        var maxSequence = await db.ConversationEvents
            .AsNoTracking()
            .Where(e => e.ConversationId == conversationId)
            .MaxAsync(e => (long?)e.Sequence, ct);
        return maxSequence ?? 0;
    }

    private static string NormalizeOwnerUserId(string? ownerUserId)
        => string.IsNullOrWhiteSpace(ownerUserId) || ownerUserId == "admin"
            ? DefaultOwnerUserId
            : ownerUserId;

    private async Task<SessionRecord?> ResolveAgentMainSessionAsync(
        string workspaceId,
        string ownerUserId,
        string agentId,
        WorkspaceAgentDto? agent,
        IReadOnlyList<SessionRecord> sessions,
        CancellationToken ct)
    {
        var redirectedSessionId = redirectStore.Resolve("main", workspaceId, agentId);
        var preferredSessionIds = new[]
            {
                string.Equals(redirectedSessionId, "main", StringComparison.OrdinalIgnoreCase) ? null : redirectedSessionId,
                agent?.MainSessionId,
            }
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Cast<string>();

        foreach (var preferredSessionId in preferredSessionIds)
        {
            var preferred = sessions.FirstOrDefault(s => string.Equals(s.SessionId, preferredSessionId, StringComparison.Ordinal))
                ?? await api.GetSessionAsync(preferredSessionId, ct);
            if (preferred is not null && string.Equals(preferred.WorkspaceId, workspaceId, StringComparison.Ordinal))
                return preferred;
        }

        return sessions
            .Where(s => s.SessionRole == SessionRole.Main)
            .Where(s => string.Equals(s.PrincipalKind, "agent", StringComparison.OrdinalIgnoreCase))
            .Where(s => string.Equals(s.PrincipalId ?? s.AgentInstanceId ?? s.AgentTemplateId, agentId, StringComparison.Ordinal))
            .Where(s => string.Equals(NormalizeOwnerUserId(s.OwnerUserId), ownerUserId, StringComparison.Ordinal))
            .OrderByDescending(s => s.LastActiveAt)
            .FirstOrDefault();
    }

    private static string ResolveAgentDisplayName(
        WorkspaceAgentDto? agent,
        string agentId)
    {
        if (!string.IsNullOrWhiteSpace(agent?.DisplayName))
            return agent.DisplayName.Trim();
        if (!string.IsNullOrWhiteSpace(agent?.Name))
            return agent.Name.Trim();
        return agentId;
    }

    private static AgentRunView? BuildActiveRun(
        string workspaceId,
        string ownerUserId,
        string agentId,
        SessionRecord main,
        string? commandClientId,
        string rootRunId,
        string latestTurnEventAt,
        long latestTurnSequence,
        string? firstRunEventAt,
        IReadOnlyList<ConversationEventEntity> outputEvents,
        IReadOnlyList<ConversationEventEntity> recentProcessEvents,
        ConversationProcessSummary? processSummary,
        TurnEventWindow window)
    {
        if (string.IsNullOrWhiteSpace(rootRunId))
            return null;

        var markdown = new StringBuilder();
        foreach (var evt in outputEvents)
        {
            if (evt.Type == ConversationEventTypes.MessageContentAppended)
            {
                markdown.Append(ReadString(evt.Payload, "delta")
                    ?? ReadString(evt.Payload, "text")
                    ?? ReadString(evt.Payload, "content")
                    ?? "");
            }
        }
        var processItems = BuildActiveProcessItems(outputEvents, recentProcessEvents);

        var startedAt = ParseOccurredAt(
            outputEvents.FirstOrDefault(e => e.Type == ConversationEventTypes.TurnStarted)?.OccurredAt
            ?? firstRunEventAt
            ?? latestTurnEventAt);
        var updatedAt = ParseOccurredAt(latestTurnEventAt);
        if (DateTimeOffset.UtcNow - updatedAt > ActiveRunStaleAfter)
            return null;

        return new AgentRunView(
            rootRunId,
            workspaceId,
            ownerUserId,
            agentId,
            main.SessionId,
            commandClientId,
            "running",
            "正在输出",
            main.Title ?? "",
            latestTurnSequence,
            new AgentOutputSnapshot(markdown.ToString(), processItems, processSummary, window)
            {
                ApprovalCard = PendingApproval(outputEvents, DateTimeOffset.UtcNow)
            },
            startedAt,
            updatedAt,
            null);
    }

    // CLI tool requests are serialized by the worker. A refresh while the
    // worker waits must recover the same request, never mint a new decision.
    internal static PendingCliApproval? PendingApproval(IReadOnlyList<ConversationEventEntity> events, DateTimeOffset now)
    {
        var request = events.LastOrDefault(e => e.Type == ApprovalEventTypes.ApprovalRequested);
        if (request == null || ReadString(request.Payload, "source") != "studio-cli" ||
            ReadString(request.Payload, "approvalId") is not { Length: > 0 } id ||
            !DateTimeOffset.TryParse(ReadString(request.Payload, "expiresAt"), out var expires) || expires <= now ||
            events.Any(e => e.Type == ApprovalEventTypes.ApprovalResolved &&
                e.Sequence > request.Sequence && ReadString(e.Payload, "approvalId") == id)) return null;
        return new(id, ReadString(request.Payload, "toolName") ?? "本机工具",
            ReadString(request.Payload, "description") ?? "", request.OccurredAt, expires);
    }

    /// <summary>
    /// 活动快照过程项：正文增量（kind=text）全量并入 + 最近活动有界窗口。
    /// 正文与 markdown 字段同源（outputEvents 已无界加载，量级相同）；64 条窗口
    /// 只界最近活动——若正文也被窗口截断，前端「分段并集覆盖 answerMarkdown」
    /// 守卫会失败，整段正文退回底部气泡、行为组失去正文锚点（2026-08-25 实测）。
    /// </summary>
    private static IReadOnlyList<ProcessSummaryItem> BuildActiveProcessItems(
        IReadOnlyList<ConversationEventEntity> outputEvents,
        IReadOnlyList<ConversationEventEntity> recentProcessEvents)
    {
        var byId = new Dictionary<string, ProcessSummaryItem>(StringComparer.Ordinal);
        foreach (var evt in outputEvents)
        {
            if (evt.Type != ConversationEventTypes.MessageContentAppended) continue;
            if (TryBuildEventProcessItem(evt, out var textItem))
                byId[textItem.Id] = textItem;
        }
        foreach (var evt in recentProcessEvents)
        {
            if (TryBuildEventProcessItem(evt, out var item) && !byId.ContainsKey(item.Id))
                byId[item.Id] = item;
        }
        return byId.Values.OrderBy(item => item.Sequence).ToList();
    }

    private static ConversationProcessSummary? BuildActiveProcessSummary(
        IReadOnlyList<ActiveProcessEventMetadata> events)
    {
        if (events.Count == 0)
            return null;

        var thinkingRounds = 0;
        var sawThinkingInRound = false;
        var sawToolInRound = false;
        foreach (var processEvent in events)
        {
            if (processEvent.Type == ConversationEventTypes.MessageThinkingSummaryAppended)
            {
                if (!sawThinkingInRound || sawToolInRound)
                {
                    thinkingRounds++;
                    sawThinkingInRound = true;
                    sawToolInRound = false;
                }
            }
            else
            {
                sawToolInRound = true;
            }
        }

        var firstAt = ParseOccurredAt(events[0].OccurredAt);
        var lastAt = ParseOccurredAt(events[^1].OccurredAt);
        return new ConversationProcessSummary(
            events.Count,
            thinkingRounds,
            events.Count(e => e.Type == ConversationEventTypes.MessageThinkingSummaryAppended),
            events.Count(e => e.Type == ConversationEventTypes.ToolCallRequested),
            events.Count(e => e.Type is ConversationEventTypes.ToolCallCompleted or ConversationEventTypes.ToolCallFailed),
            events.Count(e => e.Type == ConversationEventTypes.ToolCallFailed),
            Math.Max(0, (long)(lastAt - firstAt).TotalMilliseconds),
            false);
    }

    private static IEnumerable<ConversationMessageRow> DeduplicateCanonicalMessageRows(
        IReadOnlyList<ConversationMessageRow> messages)
    {
        var envelopeMessageIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (RuntimeDispatchMarkers.IsDuplicateMessagePlaceholder(message.Content))
                continue;

            var envelopeMessageId = AgentContextEnvelopeRenderer.TryParse(message.Content)?.MessageId;
            if (!string.IsNullOrWhiteSpace(envelopeMessageId)
                && !envelopeMessageIds.Add(envelopeMessageId))
            {
                continue;
            }

            yield return message;
        }
    }

    private static ConversationMessageView BuildConversationMessageView(
        ConversationMessageRow message,
        string ownerUserId,
        string agentId,
        string agentDisplayName,
        string? turnId,
        IReadOnlyDictionary<string, CompletedMessageProcess> completedProcessByMessageId)
    {
        var envelope = AgentContextEnvelopeRenderer.TryParse(message.Content);
        var metadata = ParsePuddingMessageMetadata(envelope);
        var sourceKind = metadata?.SourceKind
            ?? (string.Equals(message.Role, "agent", StringComparison.OrdinalIgnoreCase) ? "agent" : "user");
        var sourceId = metadata?.SourceId
            ?? (string.Equals(sourceKind, "agent", StringComparison.OrdinalIgnoreCase) ? agentId : ownerUserId);
        var sourceName = metadata?.SourceName
            ?? (string.Equals(sourceKind, "agent", StringComparison.OrdinalIgnoreCase) ? agentDisplayName : "Pudding Admin");
        var messageType = metadata?.MessageType
            ?? (string.Equals(message.Role, "agent", StringComparison.OrdinalIgnoreCase) ? "agent_output" : "user_message");
        var uiRole = string.Equals(sourceKind, "agent", StringComparison.OrdinalIgnoreCase)
            ? "agent"
            : string.Equals(sourceKind, "system", StringComparison.OrdinalIgnoreCase)
                ? "system"
                : "user";
        // Canonical Message Fabric handoff stores the complete pudding-message
        // envelope for Runtime context, while the Chat UI must render its human
        // payload. This applies to Agent messages and heartbeat/system messages;
        // exposing the transport JSON would make the accepted input card useless.
        var displayContent = !string.IsNullOrWhiteSpace(envelope?.Context.Text)
            ? envelope.Context.Text
            : message.Content;
        completedProcessByMessageId.TryGetValue(message.MessageId, out var completedProcess);

        return new ConversationMessageView(
            string.IsNullOrWhiteSpace(message.MessageId) ? message.Id.ToString() : message.MessageId,
            completedProcess?.RunId,
            uiRole,
            sourceId,
            sourceName,
            DateTimeOffset.FromUnixTimeMilliseconds(message.CreatedAt),
            displayContent,
            "succeeded",
            [])
        {
            TurnId = turnId,
            SourceKind = sourceKind,
            MessageType = messageType,
            LlmRole = message.Role,
            Metadata = ParseMetadataJson(message.MetadataJson),
            ContentParts = ProjectContentParts(message.ContentPartsJson),
            ProcessSummary = completedProcess?.Summary,
        };
    }

    /// <summary>ADR-077：从 canonical 信封恢复只含 type/artifactId/detail 的安全摘要。</summary>
    private static IReadOnlyList<ConversationContentPartView>? ProjectContentParts(string? contentPartsJson)
    {
        var parts = ContentPartsEnvelope.Decode(contentPartsJson);
        return parts is null
            ? null
            : parts
                .Select(part => part switch
                {
                    LlmTextPart => new ConversationContentPartView("text", null, null),
                    LlmImagePart image => new ConversationContentPartView("image", image.ArtifactId, image.Detail),
                    _ => new ConversationContentPartView("text", null, null),
                })
                .ToList();
    }

    private static PuddingMessageMetadata? ParsePuddingMessageMetadata(AgentContextEnvelope? envelope)
    {
        if (envelope is null)
            return null;

        var from = envelope.From;
        return new PuddingMessageMetadata(
            string.IsNullOrWhiteSpace(from?.Kind) ? null : from!.Kind,
            string.IsNullOrWhiteSpace(from?.Id) ? null : from!.Id,
            string.IsNullOrWhiteSpace(from?.DisplayName) ? null : from!.DisplayName,
            string.IsNullOrWhiteSpace(envelope.MessageType) ? null : envelope.MessageType);
    }

    private static IReadOnlyList<ProcessSummaryItem> MergeMessageProcessItems(
        ChatMessageEntity message,
        IReadOnlyList<ProcessSummaryItem> eventItems,
        ILogger logger)
    {
        var transcriptItems = BuildTranscriptProcessItems(message, logger);
        if (eventItems.Count == 0)
            return transcriptItems;

        if (eventItems.Any(item => item.Kind == "thinking") || transcriptItems.Count == 0)
            return eventItems;

        return transcriptItems.Concat(eventItems).ToList();
    }

    private static IReadOnlyDictionary<string, CompletedMessageProcess> BuildCompletedProcessSummaryByMessageId(
        IReadOnlyList<MessageProcessEvent> events)
    {
        var byMessageId = new Dictionary<string, CompletedMessageProcess>(StringComparer.Ordinal);
        var grouped = events
            .Where(e => !string.IsNullOrWhiteSpace(e.MessageId))
            .GroupBy(e => e.MessageId!, StringComparer.Ordinal);

        foreach (var group in grouped)
        {
            var completed = group
                .Where(e => e.Type == ConversationEventTypes.TurnCompleted)
                .OrderBy(e => e.Sequence)
                .LastOrDefault();
            if (completed is null)
                continue;

            var runEvents = group
                .Where(e => string.Equals(e.RunId, completed.RunId, StringComparison.Ordinal))
                .Where(e => MapProcessKind(e.Type) is not null)
                .OrderBy(e => e.Sequence)
                .ToList();

            if (runEvents.Count == 0)
                continue;

            var thinkingRounds = 0;
            var sawThinkingInRound = false;
            var sawToolInRound = false;
            foreach (var processEvent in runEvents)
            {
                var kind = MapProcessKind(processEvent.Type);
                if (kind == "thinking")
                {
                    if (!sawThinkingInRound || sawToolInRound)
                    {
                        thinkingRounds++;
                        sawThinkingInRound = true;
                        sawToolInRound = false;
                    }
                }
                else if (kind is "tool_call" or "tool_result")
                {
                    sawToolInRound = true;
                }
            }

            var firstAt = ParseOccurredAt(runEvents[0].OccurredAt);
            var lastAt = ParseOccurredAt(runEvents[^1].OccurredAt);
            var summary = new ConversationProcessSummary(
                runEvents.Count,
                thinkingRounds,
                runEvents.Count(e => e.Type == ConversationEventTypes.MessageThinkingSummaryAppended),
                runEvents.Count(e => e.Type == ConversationEventTypes.ToolCallRequested),
                runEvents.Count(e => e.Type is ConversationEventTypes.ToolCallCompleted or ConversationEventTypes.ToolCallFailed),
                runEvents.Count(e => e.Type == ConversationEventTypes.ToolCallFailed),
                Math.Max(0, (long)(lastAt - firstAt).TotalMilliseconds),
                true);
            byMessageId[group.Key] = new CompletedMessageProcess(completed.RunId, summary);
        }

        return byMessageId;
    }

    private static bool IsAssistantMessageRole(string? role)
        => string.Equals(role, "agent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<ProcessSummaryItem> BuildTranscriptProcessItems(
        ChatMessageEntity message,
        ILogger logger)
    {
        if (!IsAssistantMessageRole(message.Role) || string.IsNullOrWhiteSpace(message.ThinkingJson))
            return Array.Empty<ProcessSummaryItem>();

        // P1-3 T3：ThinkingJson 支持旧数组 / v2 紧凑双格式，统一由 ReasoningCompactCodec 解析
        // （utf8 字节偏移切片、timestamp delta 还原、SHA-256 校验均已封装在 codec 内）。
        var decoded = ReasoningCompactCodec.Decode(message.ThinkingJson);
        if (decoded is null)
        {
            // 结构无效（非法 JSON / 乱序偏移 / 偏移切在多字节字符中间）：fail-open，不阻断 UI。
            logger.LogWarning(
                "[Projection] Failed to decode ThinkingJson for message {MessageId}; process items omitted (fail-open).",
                message.MessageId);
            return Array.Empty<ProcessSummaryItem>();
        }

        if (!decoded.HashValid)
        {
            // hash 与 text 不匹配：数据可能被篡改，fail-open 返回空，不展示不可信的推理内容。
            logger.LogWarning(
                "[Projection] ThinkingJson hash mismatch for message {MessageId}; process items omitted (fail-open).",
                message.MessageId);
            return Array.Empty<ProcessSummaryItem>();
        }

        var items = new List<ProcessSummaryItem>();
        var index = 0;
        foreach (var chunk in decoded.Chunks)
        {
            if (string.IsNullOrWhiteSpace(chunk.Text))
                continue;

            // Transcript 兜底无 canonical 事件：以明细序号退化为 sequence（仅保
            // 相对顺序；有 canonical 事件的正常路径不走此处）。
            items.Add(new ProcessSummaryItem(
                $"{message.MessageId}:thinking:{index}",
                "thinking",
                "done",
                chunk.Text,
                DateTimeOffset.FromUnixTimeMilliseconds(chunk.Timestamp),
                index));
            index++;
        }

        return items;
    }

    private static string? ReadString(string json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty(propertyName, out var value))
                return null;
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Object or JsonValueKind.Array => value.GetRawText(),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? ReadInt(string json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty(propertyName, out var value))
                return null;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
                return number;
            if (value.ValueKind == JsonValueKind.String
                && int.TryParse(value.GetString(), out var parsed))
                return parsed;
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryBuildEventProcessItem(
        ConversationEventEntity evt,
        out ProcessSummaryItem item)
    {
        var kind = MapProcessKind(evt.Type);
        if (kind is null)
        {
            item = null!;
            return false;
        }

        var name = ReadString(evt.Payload, "name");
        var arguments = ReadString(evt.Payload, "arguments");
        var output = ReadString(evt.Payload, "output");
        var error = ReadString(evt.Payload, "error");
        var exitCode = ReadInt(evt.Payload, "exitCode") ?? ReadInt(evt.Payload, "exit_code");
        string? delegationRunId = null;
        if (kind == "delegation")
        {
            // created 带 template/task_summary；终态带 reply/error。sub_agent_id 在
            // 两类 payload 中都存在，是委派节点跨事件分组的稳定键（优先于
            // RunId 列：终态事件经由事件总线落库，RunId 归属不做保证）。
            name ??= ReadString(evt.Payload, "template") ?? ReadString(evt.Payload, "sub_agent_id");
            delegationRunId = ReadString(evt.Payload, "sub_agent_id") ?? evt.RunId;
        }
        var message = ReadString(evt.Payload, "message")
            ?? BuildToolProcessMessage(kind, name, arguments, output, error, exitCode);
        var toolCallId = ReadString(evt.Payload, "toolCallId");
        var text = ReadString(evt.Payload, "delta")
            ?? ReadString(evt.Payload, "text")
            ?? (kind == "delegation"
                ? ReadString(evt.Payload, "task_summary") ?? ReadString(evt.Payload, "reply")
                : null)
            ?? message
            ?? output
            ?? error
            ?? name
            ?? kind;
        if (string.IsNullOrWhiteSpace(text))
        {
            item = null!;
            return false;
        }

        var status = kind switch
        {
            // 委派状态由事件类型决定：payload 的 status 是子代理侧状态机值
            //（created/budget_exhausted 等），不直接对应 UI 运行态。
            "delegation" when evt.Type is ConversationEventTypes.SubAgentRunCreated
                or ConversationEventTypes.SubAgentRunStarted => "running",
            "delegation" when evt.Type == ConversationEventTypes.SubAgentRunCompleted => "success",
            "delegation" when evt.Type is ConversationEventTypes.SubAgentRunFailed
                or ConversationEventTypes.SubAgentRunTimedOut => "error",
            "delegation" when evt.Type == ConversationEventTypes.SubAgentRunBudgetExhausted => "budget_exhausted",
            "delegation" => "cancelled",
            "text" => "done",
            _ => ReadString(evt.Payload, "status") ?? FallbackToolStatus(kind, error, exitCode),
        };

        item = new ProcessSummaryItem(
            string.IsNullOrWhiteSpace(evt.EventId) ? $"{evt.ConversationId}:{evt.Sequence}" : evt.EventId,
            kind,
            status,
            text,
            ParseOccurredAt(evt.OccurredAt),
            // canonical 事实必填（2026-08-25 硬切）：真实 sequence + turnId，
            // 前端 TurnSurfaceStore 直接按其交错排序/别名归并，零合成顺序。
            evt.Sequence,
            name,
            arguments,
            output,
            exitCode,
            message,
            toolCallId,
            delegationRunId,
            string.IsNullOrWhiteSpace(evt.TurnId) ? null : evt.TurnId,
            evt.RunId);
        return true;
    }

    private static string FallbackToolStatus(string kind, string? error, int? exitCode)
        => kind == "tool_call"
            ? "running"
            : !string.IsNullOrWhiteSpace(error)
                ? "error"
                : exitCode is not null and not 0
                    ? "error"
                    : "success";

    private static string? MapProcessKind(string eventType)
        => eventType switch
        {
            ConversationEventTypes.MessageContentAppended => "text",
            ConversationEventTypes.MessageThinkingSummaryAppended => "thinking",
            ConversationEventTypes.ToolCallRequested => "tool_call",
            ConversationEventTypes.ToolCallCompleted or ConversationEventTypes.ToolCallFailed => "tool_result",
            ConversationEventTypes.SubAgentRunCreated or ConversationEventTypes.SubAgentRunStarted => "delegation",
            ConversationEventTypes.SubAgentRunCompleted
                or ConversationEventTypes.SubAgentRunBudgetExhausted
                or ConversationEventTypes.SubAgentRunFailed
                or ConversationEventTypes.SubAgentRunCancelled
                or ConversationEventTypes.SubAgentRunTimedOut
                or ConversationEventTypes.SubAgentRunInterrupted => "delegation",
            _ => null,
        };

    private static string? BuildToolProcessMessage(
        string eventType,
        string? name,
        string? arguments,
        string? output,
        string? error,
        int? exitCode)
    {
        if (eventType == "tool_call")
            return $"调用工具: {name ?? "工具"}{(string.IsNullOrWhiteSpace(arguments) ? "" : $"\n参数: {arguments}")}";
        if (eventType == "tool_result")
            return $"{name ?? "工具"} {(!string.IsNullOrWhiteSpace(error) || exitCode is not null and not 0 ? "✗" : "✓")}\n{output ?? error ?? "(empty)"}";
        return null;
    }

    private static DateTimeOffset ParseOccurredAt(string value)
        => DateTimeOffset.TryParse(value, out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow;

    private static bool IsTerminalEvent(string eventType)
        => TerminalEventTypes.Contains(eventType);

    private static readonly string[] TerminalEventTypes =
    [
        ConversationEventTypes.TurnCompleted,
        ConversationEventTypes.TurnFailed,
        ConversationEventTypes.TurnCancelled,
        ConversationEventTypes.RunLeaseLost,
    ];

    private sealed record CompletedMessageProcess(
        string? RunId,
        ConversationProcessSummary Summary);

    private sealed record ActiveProcessEventMetadata(string Type, long Sequence, string OccurredAt);

    private sealed record ConversationMessageRow(
        long Id,
        string MessageId,
        string Role,
        string Content,
        string? TurnId,
        string? MetadataJson,
        string? ContentPartsJson,
        long CreatedAt);

    private sealed record MessageProcessEvent(
        string MessageId,
        string? RunId,
        string Type,
        long Sequence,
        string OccurredAt);

    private sealed record PuddingMessageMetadata(
        string? SourceKind,
        string? SourceId,
        string? SourceName,
        string? MessageType);

    private static IReadOnlyDictionary<string, string>? ParseMetadataJson(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
            return null;

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(metadataJson);
        }
        catch
        {
            return null;
        }
    }
}
