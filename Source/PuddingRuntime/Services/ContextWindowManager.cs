using PuddingCode.Abstractions;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Globalization;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Services;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;
using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntime.Services;

public sealed record HistoryHydrationOutcome(
    bool Succeeded,
    bool ReplacedHistory,
    string Source,
    Exception? Error = null);

/// <summary>
/// 一串内存消息 → 持久 `MessageEntity.MessageId` 的解析结果（F2 覆盖标注的唯一依据）。
/// <see cref="AllResolved"/> 为 false 表示存在尚未绑定持久行的消息：必须提供完整来源交给提交服务解析或原子归档，
/// 绝不能只标注其中一部分去"凑齐"。
/// </summary>
internal sealed record DurableSpanResolution(
    bool AllResolved,
    IReadOnlyList<string> MessageIds,
    int UnresolvedCount);

/// <summary>
/// 上下文窗口与会话历史管理器。
/// 负责内存历史、DB/JSONL 回填、历史裁剪与过期清理。
/// </summary>
public sealed class ContextWindowManager
{


    private readonly AgentSessionManager _sessionManager;
    private readonly InMemoryRuntimeSessionStore _runtimeSessionStore;
    private readonly ExecutionControlRegistry _controlRegistry;
    private readonly ExecutionJournal _journal;
    private readonly IConversationMemoryFactory? _memoryDbFactory;
    private readonly PuddingCode.Services.JsonlSessionReader? _jsonlReader;
    private readonly IContextCompactionService? _compactionService;
    private readonly int _defaultToolCount;
    private readonly ConcurrentDictionary<string, List<ChatMessage>> _histories;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _historyLastAccessedAt;
    private readonly ConcurrentDictionary<string, TimeSpan> _historyTimeouts;
    private readonly ConcurrentDictionary<string, int> _activeExecutions;
    /// <summary>
    /// 会话内「内存消息对象 → 持久 MessageId」的**引用相等**登记表（F2 持久化尾款的基础设施）。
    /// 见 <see cref="PublishDurableMessageIds"/> 与 <see cref="ResolveDurableSpan"/> 的注释：
    /// 未登记即"没有持久行"，不可被覆盖标注。
    /// </summary>
    private readonly ConcurrentDictionary<string, ConditionalWeakTable<ChatMessage, string>> _durableMessageIds
        = new(StringComparer.Ordinal);
    internal readonly WarmPrefixCandidateRegistry<TurnCompactionCoordinator.WarmPrefixCommitBoundary, WarmPrefixCompactionOutcome> Candidates = new();
    private readonly TimeProvider _clock;
    private readonly ILogger<ContextWindowManager> _logger;
    private readonly AgentCompactionNotifier? _compactionNotifier;
    private readonly IPreCompactionFlushService? _preCompactionFlushService;
    private readonly ContextCompactionOptions? _compactionOptions;
    private readonly ISessionCompactionEventEmitter? _compactionEventEmitter;
    private readonly ITelemetryMetricSink? _telemetrySink;
    private readonly IContextTierPlanner _tierPlanner;
    private readonly ICompactionChatMessageStore? _canonicalMessageStore;
    private readonly CompactionCoordinator _compactionCoordinator;

        // 工作总结重试跟踪：每个 session 注入提示词的次数和首次注入时间
    private readonly ConcurrentDictionary<string, int> _workSummaryRetryCount = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _workSummaryFirstInjectedAt = new();
    private readonly ContextCompactionStrategy _strategy;

    // Per-session dedup of inbound message IDs to prevent duplicate LLM history entries
    // when Ack loss triggers retry dispatch of the same message.
    private readonly ConcurrentDictionary<string, HashSet<string>> _dispatchedMessageIds = new();

    private sealed record HydratedHistorySnapshot(List<ChatMessage> Messages, long LastCreatedAt);

    public ContextWindowManager(
        AgentSessionManager sessionManager,
        InMemoryRuntimeSessionStore runtimeSessionStore,
        ExecutionControlRegistry controlRegistry,
        ExecutionJournal journal,
        ILogger<ContextWindowManager> logger,
        IConversationMemoryFactory? memoryDbFactory = null,
        PuddingCode.Services.JsonlSessionReader? jsonlReader = null,
        IContextCompactionService? compactionService = null,
        AgentCompactionNotifier? compactionNotifier = null,
        IPreCompactionFlushService? preCompactionFlushService = null,
        ContextCompactionOptions? compactionOptions = null,
        ISessionCompactionEventEmitter? compactionEventEmitter = null,
        ITelemetryMetricSink? telemetrySink = null,
        int defaultToolCount = 50,
        IContextTierPlanner? tierPlanner = null,
        ICompactionChatMessageStore? canonicalMessageStore = null,
        CompactionCoordinator? compactionCoordinator = null,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _sessionManager = sessionManager;
        _runtimeSessionStore = runtimeSessionStore;
        _controlRegistry = controlRegistry;
        _journal = journal;
        _logger = logger;
        _memoryDbFactory = memoryDbFactory;
        _jsonlReader = jsonlReader;
        _compactionService = compactionService;
        _compactionNotifier = compactionNotifier;
        _preCompactionFlushService = preCompactionFlushService;
        _compactionOptions = compactionOptions;
        _compactionEventEmitter = compactionEventEmitter;
        _telemetrySink = telemetrySink;
                _defaultToolCount = defaultToolCount;
        _tierPlanner = tierPlanner ?? new ContextTierPlanner();
        _canonicalMessageStore = canonicalMessageStore;
        _compactionCoordinator = compactionCoordinator ?? new CompactionCoordinator();

        _strategy = new ContextCompactionStrategy(_logger, _workSummaryRetryCount, _workSummaryFirstInjectedAt);

        _histories = new ConcurrentDictionary<string, List<ChatMessage>>();
        _historyLastAccessedAt = new ConcurrentDictionary<string, DateTimeOffset>();
        _historyTimeouts = new ConcurrentDictionary<string, TimeSpan>();
        _activeExecutions = new ConcurrentDictionary<string, int>();
    }
    public List<ChatMessage> GetOrCreateHistory(string sessionId)
    {
        lock (_sessionManager.LifecycleLock(sessionId))
            return _histories.GetOrAdd(sessionId, _ => []);
    }

    public void TouchHistoryAccess(string sessionId, TimeSpan sessionTimeout)
    {
        lock (_sessionManager.LifecycleLock(sessionId))
        {
            _historyLastAccessedAt[sessionId] = _clock.GetUtcNow();
            _historyTimeouts[sessionId] = NormalizeSessionTimeout(sessionTimeout);
        }
    }

    /// <summary>
    /// 失效指定 session 的内存历史。压缩写库成功后调用：移除内存历史，
    /// 使下次访问通过 TryHydrateStreamHistoryFromDbAsync 从 DB 重新水合
    /// （此时已含压缩摘要与 CompactedBy 打标），解决压缩后内存历史 stale 的缺口。
    /// 只清理历史相关状态（_histories/_historyLastAccessedAt/_historyTimeouts），
    /// 不清除会话管理状态（_runtimeSessionStore/_controlRegistry/_journal/_dispatchedMessageIds）。
    /// </summary>
    public void InvalidateHistory(string sessionId)
    {
        lock (_sessionManager.LifecycleLock(sessionId))
            RemoveHistoryState(sessionId);
    }

    private bool RemoveHistoryState(string sessionId)
    {
        var removed = _histories.TryRemove(sessionId, out _);
        _historyLastAccessedAt.TryRemove(sessionId, out _);
        _historyTimeouts.TryRemove(sessionId, out _);
        _durableMessageIds.TryRemove(sessionId, out _);
        return removed;
    }

    /// <summary>
    /// 发布水合产物的「内存消息对象 → 持久 MessageId」登记，并保留仍在暖历史中的精确身份。
    /// <para>
    /// 为什么要这张旁路表：F2 的覆盖标注必须精确到 `MessageEntity` 行，而内存历史
    /// <c>List&lt;ChatMessage&gt;</c> 不携带持久 id。给 <c>ChatMessage</c>（record）加字段会把身份并入
    /// **值相等**语义，改变既有比较/去重；因此改为按**引用相等**登记的旁路表。
    /// </para>
    /// <para>
    /// DB 投影可能替换内存历史，也可能只向已验证的暖前缀追加；新登记包含两侧仍有用的对象，
    /// 不继续持有已经离开历史的旧对象。
    /// </para>
    /// <para>
    /// 未登记可能是未投影的原生工具消息，也可能是复制后丢失引用身份。提交时必须带上完整原文，
    /// 由服务端精确解析或与摘要一起原子归档，不能只覆盖已登记部分。
    /// </para>
    /// </summary>
    private void PublishDurableMessageIds(string sessionId, IReadOnlyList<(ChatMessage Message, string MessageId)> registrations)
    {
        // Discarded DB projections must not pin message bodies when the richer warm history wins.
        var map = new ConditionalWeakTable<ChatMessage, string>();
        var populated = false;
        // Hydration may keep the verified warm history instead of replacing it. Its exact
        // identities remain valid; a fresh DB projection must not erase those registrations.
        if (_durableMessageIds.TryGetValue(sessionId, out var previous)
            && _histories.TryGetValue(sessionId, out var retained))
            foreach (var message in retained)
                if (previous.TryGetValue(message, out var id))
                {
                    map.AddOrUpdate(message, id);
                    populated = true;
                }
        foreach (var (message, messageId) in registrations)
        {
            if (string.IsNullOrWhiteSpace(messageId))
                continue;
            map.AddOrUpdate(message, messageId);
            populated = true;
        }

        if (!populated)
            _durableMessageIds.TryRemove(sessionId, out _);
        else
            _durableMessageIds[sessionId] = map;
    }

    /// <summary>
    /// 解析一串内存消息已经登记的持久身份。未解析的消息由 CaptureCompactionSources 携带原文，
    /// 交由提交服务解析或原子归档；不得把部分 ID 当作完整覆盖集合。
    /// </summary>
    internal DurableSpanResolution ResolveDurableSpan(string sessionId, IReadOnlyList<ChatMessage> span)
    {
        if (span.Count == 0 || !_durableMessageIds.TryGetValue(sessionId, out var map))
            return new DurableSpanResolution(false, [], span.Count);

        var ids = new List<string>(span.Count);
        var unresolved = 0;
        foreach (var message in span)
        {
            if (map.TryGetValue(message, out var messageId) && !string.IsNullOrWhiteSpace(messageId))
                ids.Add(messageId);
            else
                unresolved++;
        }

        return new DurableSpanResolution(unresolved == 0, ids, unresolved);
    }

    internal void RegisterDurableCheckpoint(string sessionId, ChatMessage checkpoint, string messageId)
    {
        var map = _durableMessageIds.GetOrAdd(sessionId,
            _ => new ConditionalWeakTable<ChatMessage, string>());
        map.AddOrUpdate(checkpoint, messageId);
    }

    internal IReadOnlyList<WarmPrefixSourceMessage> CaptureCompactionSources(
        string sessionId, IReadOnlyList<ChatMessage> messages)
    {
        _durableMessageIds.TryGetValue(sessionId, out var ids);
        return messages.Select(message => new WarmPrefixSourceMessage(message,
            ids is not null && ids.TryGetValue(message, out var id) ? id : null)).ToArray();
    }

    /// <summary>
    /// 标记消息已成功 dispatch。首次调用返回 true，重复调用返回 false。
    /// 用于运行时层入站消息去重：同一 message_id 因 Ack 丢失/重试被重复 dispatch 时，
    /// 不再重复进入 LLM 历史、不再重复执行。
    /// </summary>
    public bool TryMarkMessageDispatched(string sessionId, string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
            return true; // 无 messageId 的消息不做去重

        var set = _dispatchedMessageIds.GetOrAdd(sessionId, _ => new HashSet<string>());
        lock (set)
        {
            return set.Add(messageId);
        }
    }

    /// <summary>
    /// 取消消息 dispatch 标记——执行失败时调用，允许后续重试。
    /// </summary>
    public void UnmarkMessageDispatched(string sessionId, string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
            return;

        if (_dispatchedMessageIds.TryGetValue(sessionId, out var set))
        {
            lock (set)
            {
                set.Remove(messageId);
            }
        }
    }

    public void MarkSessionExecuting(string sessionId)
    {
        lock (_sessionManager.LifecycleLock(sessionId))
            _activeExecutions.AddOrUpdate(sessionId, 1, static (_, current) => current + 1);
    }

    public void MarkSessionExecutionCompleted(string sessionId)
    {
        lock (_sessionManager.LifecycleLock(sessionId))
        {
            if (_activeExecutions.TryGetValue(sessionId, out var count) && count > 1)
                _activeExecutions[sessionId] = count - 1;
            else
                _activeExecutions.TryRemove(sessionId, out _);
        }
    }

    private bool Busy(string sessionId) =>
        IsSessionExecuting(sessionId) || _sessionManager.IsWaitingEvent(sessionId) || _compactionCoordinator.IsRunning(sessionId);

    public void CleanupExpiredSessions(string protectedSessionId)
    {
        CleanupExpiredHistories(protectedSessionId);

        var expiredSessions = _sessionManager.CleanupExpired(
            protectedSessionId,
            shouldSkip: Busy);

        if (expiredSessions.Count == 0)
            return;

        foreach (var sessionId in expiredSessions)
        {
            lock (_sessionManager.LifecycleLock(sessionId))
            {
                // The id may have been reused between instance expiry and runtime teardown.
                if (_sessionManager.Get(sessionId) is not null || Busy(sessionId))
                    continue;
                RemoveHistoryState(sessionId);
                _workSummaryRetryCount.TryRemove(sessionId, out _);
                _workSummaryFirstInjectedAt.TryRemove(sessionId, out _);
                _runtimeSessionStore.Terminate(sessionId, "timeout");
                _controlRegistry.Remove(sessionId);
                _journal.ClearAnchor(sessionId);
                _dispatchedMessageIds.TryRemove(sessionId, out _);
                _ = DiscardCandidateAsync(sessionId);
            }
        }

        _logger.LogInformation(
            "[AgentExec] Cleanup removed {Count} expired sessions (protected={ProtectedSession})",
            expiredSessions.Count,
            protectedSessionId);
    }

    private async Task DiscardCandidateAsync(string sessionId)
    {
        try { await Candidates.DiscardAsync(sessionId).ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to dispose expired compaction candidate"); }
    }

    internal IEnumerable<string> ExpiredHistoryIds()
    {
        var now = _clock.GetUtcNow();
        foreach (var pair in _historyLastAccessedAt)
            if (now - pair.Value > NormalizeSessionTimeout(_historyTimeouts.GetValueOrDefault(pair.Key)))
                yield return pair.Key;
    }

    internal bool EvictExpiredHistory(string sessionId, bool requireDurable)
    {
        lock (_sessionManager.LifecycleLock(sessionId))
        {
            if (Busy(sessionId) || !_historyLastAccessedAt.TryGetValue(sessionId, out var last)
                || _clock.GetUtcNow() - last <= NormalizeSessionTimeout(_historyTimeouts.GetValueOrDefault(sessionId)))
                return false;

            // Idle maintenance holds the execution gate and only evicts reconstructible history.
            if (requireDurable && _histories.TryGetValue(sessionId, out var history) && history.Count > 0
                && (_memoryDbFactory is null || !_durableMessageIds.TryGetValue(sessionId, out var ids)
                    || history.Any(m => m.Role != ChatRole.System && !ids.TryGetValue(m, out _))))
                return false;

            var removed = RemoveHistoryState(sessionId);
            if (!requireDurable)
                _dispatchedMessageIds.TryRemove(sessionId, out _);
            return removed;
        }
    }

    private void CleanupExpiredHistories(string protectedSessionId)
    {
        var removedCount = 0;
        foreach (var sessionId in ExpiredHistoryIds())
            if (sessionId != protectedSessionId && EvictExpiredHistory(sessionId, requireDurable: false))
                removedCount++;

        if (removedCount > 0)
        {
            _logger.LogInformation(
                "[AgentExec] Cleanup removed {Count} expired history entries (protected={ProtectedSession})",
                removedCount,
                protectedSessionId);
        }
    }

    private bool IsSessionExecuting(string sessionId) =>
        _activeExecutions.ContainsKey(sessionId);

    /// <summary>
    /// 从数据库构建会话上下文窗口（优先供 SSE 流式路径使用）。
    /// V1：按 token 预算（默认 8000）从新到旧取候选，再按旧到新组装，跳过已压缩消息。
    /// query 非空时，正文命中 query 的旧证据在 Tier 分级时被临时晋升（§8.1 有界晋升），
    /// 预算紧张时优先保留，避免被冷数据裁剪误伤。
    /// </summary>
    public async Task<List<ChatMessage>> BuildContextFromDbAsync(
        string sessionId,
                int maxTokenBudget = ContextWindowConstants.DefaultMaxTokenBudget,
        CancellationToken ct = default,
        string? query = null,
        string? currentMessageId = null,
        string? currentTurnId = null)
        => (await BuildContextFromDbSnapshotAsync(
            sessionId,
            maxTokenBudget,
            ct,
            query,
            currentMessageId,
            currentTurnId)).Messages;

    private async Task<HydratedHistorySnapshot> BuildContextFromDbSnapshotAsync(
        string sessionId,
        int maxTokenBudget = ContextWindowConstants.DefaultMaxTokenBudget,
        CancellationToken ct = default,
        string? query = null,
        string? currentMessageId = null,
        string? currentTurnId = null)
    {
        if (_memoryDbFactory is null)
            return new([], 0);

        if (_canonicalMessageStore is null)
        {
            throw new InvalidOperationException(
                $"Canonical ChatMessages source is required before hydrating session '{sessionId}' from the Runtime memory database.");
        }

        var stageSw = System.Diagnostics.Stopwatch.StartNew();
        await using var lease = await _compactionCoordinator.AcquireAsync(sessionId, ct);
        _logger.LogInformation("[HistoryHydration:Stage] session={Session} stage=compaction_lock durationMs={DurationMs}",
            sessionId, stageSw.ElapsedMilliseconds);
        stageSw.Restart();
        await using var db = await _memoryDbFactory.OpenAsync(ct);
        var sync = await db.SynchronizeAsync(
            _canonicalMessageStore,
            sessionId,
            fallbackWorkspaceId: null,
            fallbackAgentId: null,
            ct);
        _logger.LogInformation(
            "[AgentExec] Canonical transcript synchronized before DB hydration session={Session} rowsRead={RowsRead} imported={Imported} highWatermark={HighWatermark} durationMs={DurationMs}",
            sessionId,
            sync.RowsRead,
            sync.Imported,
            sync.HighWatermark, stageSw.ElapsedMilliseconds);
        stageSw.Restart();
        var entities = await db.HydrateAsync(sessionId, currentTurnId, currentMessageId,
            ContextWindowConstants.MaxDbFetchMessages, ct);
        _logger.LogInformation("[HistoryHydration:Stage] session={Session} stage=active_messages durationMs={DurationMs} rows={Rows}",
            sessionId, stageSw.ElapsedMilliseconds, entities.Count);

        // 按 Sequence 升序得到稳定有序的消息列表（Sequence 是稳定顺序）。
        var ordered = entities.OrderBy(m => m.Sequence).ToList();

        // 摘要链优先保证：compact_summary 不参与 tier 竞争（它按轮距会被判为 T3/T4 冷数据，
        // 在预算紧张时最先被驱逐），而是先占用预算、按 Sequence 追加在原文尾部。
        var summaryEntities = ordered
            .Where(m => string.Equals(
                m.ContentType,
                ContextWindowConstants.CompactSummaryContentType,
                StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.Sequence)
            .ToList();
        if (summaryEntities.Count > ContextWindowConstants.MaxActiveCompactSummaries)
            summaryEntities = summaryEntities
                .Skip(summaryEntities.Count - ContextWindowConstants.MaxActiveCompactSummaries)
                .ToList();
        var rawEntities = ordered
            .Where(m => !string.Equals(
                m.ContentType,
                ContextWindowConstants.CompactSummaryContentType,
                StringComparison.OrdinalIgnoreCase))
            .ToList();
        var summaryTokens = summaryEntities.Sum(m =>
            Math.Max(1, (m.Content ?? string.Empty).Length / ContextWindowConstants.TokenEstimateCharDivisor));

        // Tier 化分级：user 消息为轮次边界，最后 user 轮视为当前轮（T0），保证最近轮全保真。
        var inputs = MapToTierInputs(rawEntities, query);
        var plan = _tierPlanner.Plan(inputs, options: null);
        var assignments = plan.Assignments;

        // 按 Tier 保真度填充：T0 → T4，同 tier 内新的（Sequence 大）在前；
        // 预算耗尽后更冷 tier 整体不再填充（保新弃旧，替代旧的"从旧到新累加 + break"）。
        var selected = new List<MessageEntity>(rawEntities.Count);
        var estimatedTokens = summaryTokens;
        var budgetExhausted = false;

        foreach (var tier in Enum.GetValues<ContextSegmentTier>().OrderBy(t => (int)t))
        {
            if (budgetExhausted)
                break;

            foreach (var (entity, _) in assignments
                         .Select((a, i) => (Entity: rawEntities[i], a.Tier))
                         .Where(p => p.Tier == tier)
                         .OrderByDescending(p => p.Entity.Sequence))
            {
                var content = entity.Content ?? string.Empty;

                // 简化估算：约 1 token ≈ 3 字符（中英混排折中），最少按 1 token 计。
                var tokenEstimate = Math.Max(1, content.Length / ContextWindowConstants.TokenEstimateCharDivisor);
                if (estimatedTokens + tokenEstimate > maxTokenBudget && selected.Count > ContextWindowConstants.MinMessagesBeforeTokenBreak)
                {
                    budgetExhausted = true;
                    break;
                }

                estimatedTokens += tokenEstimate;
                selected.Add(entity);
            }
        }

        // 最终输出仍按 Sequence 升序（旧→新），摘要链追加在原文尾部（与 Sequence 语义一致：
        // 摘要 Sequence = 压缩时 max+1，本就晚于被压缩消息）。
        selected.AddRange(summaryEntities);
        var lastCreatedAt = selected.Count > 0 ? selected.Max(m => m.CreatedAt) : 0L;
        var orderedEntities = selected.OrderBy(m => m.Sequence).ToList();
        var messages = new List<ChatMessage>(orderedEntities.Count);
        var registrations = new List<(ChatMessage Message, string MessageId)>(orderedEntities.Count);
        foreach (var entity in orderedEntities)
        {
            var identity = TranscriptIdentity.ReadCanonicalIdentity(entity);
            var message = new ChatMessage(
                string.Equals(entity.ContentType, ContextWindowConstants.CompactSummaryContentType, StringComparison.OrdinalIgnoreCase)
                    ? ChatRole.Assistant
                    : ParseChatRole(entity.Role),
                entity.Content ?? string.Empty,
                ToolCallId: null,
                ToolCalls: null,
                ToolName: null,
                ReasoningContent: null,
                // ADR-077 §7.1：DB 水合必须恢复图片 part，不能只构造纯文本消息。
                ContentParts: ContentPartsEnvelope.Decode(entity.AttachmentsJson))
            {
                IsContextSummary = string.Equals(entity.ContentType,
                    ContextWindowConstants.CompactSummaryContentType, StringComparison.OrdinalIgnoreCase),
                SourceMessageId = identity.MessageId,
                SourceTurnId = identity.TurnId,
                SourceContentHash = ParseChatRole(entity.Role) == ChatRole.User
                    ? HistoryPrefixReconciler.ComputeSourceHash(
                        entity.Content, ContentPartsEnvelope.Decode(entity.AttachmentsJson))
                    : null,
            };
            messages.Add(message);
            if (!string.IsNullOrWhiteSpace(entity.MessageId))
                registrations.Add((message, entity.MessageId));
        }

        // 归一化（SanitizeForLlmContext → LlmMessageSequenceNormalizer）可能**复制/重排/丢弃**消息对象，
        // 于是上面按引用登记的实例就不再是真正进入历史的那批对象（流式水合实测就是这样退化成
        // `unresolved_durable_identities:29`，F2 落库被迫降级）。因此归一化之后还要**按内容把身份
        // 重新绑回**归一化产物：
        //   - 原对象优先保留精确 ID；只有复制后丢失引用身份时，才要求 (role, content) 唯一；
        //   - 绑不上就保持「没有持久行」，由 F2 的提交边界拒绝落库（安全默认）。
        var sanitized = SanitizeForLlmContext(messages);
        var uniqueByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguousKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (message, messageId) in registrations)
        {
            var key = DurableIdentityKey(message);
            if (!uniqueByKey.TryAdd(key, messageId))
                ambiguousKeys.Add(key);
        }

        var rebound = new List<(ChatMessage Message, string MessageId)>(sanitized.Count);
        var byReference = new Dictionary<ChatMessage, string>(ReferenceEqualityComparer.Instance);
        foreach (var (message, messageId) in registrations)
            byReference[message] = messageId;
        foreach (var message in sanitized)
        {
            // The normalizer normally preserves the object. Duplicate text is not an
            // ambiguous identity when this exact hydrated object already has a DB id.
            if (byReference.TryGetValue(message, out var exactId))
            {
                rebound.Add((message, exactId));
                continue;
            }
            var key = DurableIdentityKey(message);
            if (ambiguousKeys.Contains(key))
                continue;
            if (uniqueByKey.TryGetValue(key, out var messageId))
                rebound.Add((message, messageId));
        }

        // 登记「内存消息对象 → 持久 MessageId」，供 F2 的覆盖标注精确到行（引用相等，见字段注释）。
        PublishDurableMessageIds(sessionId, rebound);

        return new(sanitized, lastCreatedAt);
    }

    /// <summary>
    /// 持久身份重绑用的键：角色 + 正文（内容相同且角色相同的多条消息视为**不可分辨**，宁可不绑）。
    /// </summary>
    private static string DurableIdentityKey(ChatMessage message)
        => $"{message.Role}\u001f{message.Content ?? string.Empty}";

    /// <summary>
    /// SSE 路径优先按数据库重建上下文；失败时保持现有内存历史不变。
    /// 重水合预算受 <see cref="ContextCompactionOptions.MaxHydrationTokenBudget"/> 钳制（有界冷启动重组）：
    /// provider 前缀缓存过期后的首次重放只携带摘要链 + 近期原文 + query 命中晋升，
    /// 不再把整个模型窗口的原文一次性重传。
    /// </summary>
    public async Task<HistoryHydrationOutcome> TryHydrateStreamHistoryFromDbAsync(
        string sessionId,
        List<ChatMessage> history,
        int maxTokenBudget,
        CancellationToken ct,
        string? query = null,
        string? currentMessageId = null,
        string? currentTurnId = null)
    {
        try
        {
            var inMemorySource = history
                .Where(message => !IsRuntimeControlMessage(message))
                .ToList();
            var normalizedInMemory = LlmMessageSequenceNormalizer.Normalize(inMemorySource);
            var removedRuntimeControls = history.Count - inMemorySource.Count;
            if (normalizedInMemory.Changed || removedRuntimeControls > 0)
            {
                history.Clear();
                history.AddRange(normalizedInMemory.Messages);
                _logger.LogWarning(
                    "[AgentExec] Repaired in-memory LLM history before hydration session={Session} incompleteToolRounds={IncompleteToolRounds} orphanToolMessages={OrphanToolMessages} runtimeControls={RuntimeControls}",
                    sessionId,
                    normalizedInMemory.RepairedIncompleteToolRounds,
                    normalizedInMemory.DroppedOrphanToolMessages,
                    removedRuntimeControls);
            }

            // 有界冷启动重组：钳制重水合预算。预算从摘要链开始分摊——
            // 摘要链先保留（信息密度最高），剩余预算给原文 tier 填充。
            var summarySw = System.Diagnostics.Stopwatch.StartNew();
            var summaries = await LoadActiveCompactSummariesAsync(sessionId, ct);
            _logger.LogInformation("[HistoryHydration:Stage] session={Session} stage=active_summaries durationMs={DurationMs} rows={Rows}",
                sessionId, summarySw.ElapsedMilliseconds, summaries.Count);
            var summaryTokens = summaries.Sum(m =>
                Math.Max(1, (m.Content ?? string.Empty).Length / ContextWindowConstants.TokenEstimateCharDivisor));
            var hydrationBudget = maxTokenBudget;
            if (_compactionOptions is { MaxHydrationTokenBudget: > 0 })
                hydrationBudget = Math.Min(hydrationBudget, _compactionOptions.MaxHydrationTokenBudget);
            var rawBudget = Math.Max(
                ContextWindowConstants.MinMessagesBeforeTokenBreak + 1,
                hydrationBudget - summaryTokens);

            HydratedHistorySnapshot? hydrated = null;
            var hydratedFromJsonl = false;

            if (_memoryDbFactory is not null)
            {
                var dbHistory = await BuildContextFromDbSnapshotAsync(
                    sessionId,
                    rawBudget,
                    ct,
                    query,
                    currentMessageId,
                    currentTurnId);
                if (dbHistory.Messages.Count > 0)
                {
                    hydrated = dbHistory;
                }
            }

            if (_jsonlReader is not null)
            {
                var jsonlSw = System.Diagnostics.Stopwatch.StartNew();
                var jsonlHistory = await BuildContextFromJsonlSnapshotAsync(sessionId, rawBudget, ct, query);
                _logger.LogInformation("[HistoryHydration:Stage] session={Session} stage=jsonl durationMs={DurationMs} rows={Rows}",
                    sessionId, jsonlSw.ElapsedMilliseconds, jsonlHistory.Messages.Count);
                if (jsonlHistory.Messages.Count > 0
                    && (hydrated is null || jsonlHistory.LastCreatedAt > hydrated.LastCreatedAt))
                {
                    hydrated = jsonlHistory;
                    hydratedFromJsonl = true;
                }
            }

            if (hydrated is null || hydrated.Messages.Count == 0)
                return new(true, false, "no_persisted_history");

            // JSONL 不含压缩摘要（摘要只落 memory-DB）；JSONL 胜出时补拼摘要链，
            // 否则压缩过的会话重水合会静默丢摘要。DB 胜出路径的快照已内含摘要，不重复追加。
            if (summaries.Count > 0 && hydratedFromJsonl)
            {
                hydrated = new HydratedHistorySnapshot(
                    hydrated.Messages.Concat(summaries).ToList(),
                    hydrated.LastCreatedAt);
            }

            var hydratedContext = SanitizeForLlmContext(hydrated.Messages.Where(m => m.Role != ChatRole.System));

            // Apply history pruning if enabled (Batch2-4)
            if (_compactionOptions?.EnableHistoryPruning == true)
            {
                var maxPruned = _compactionOptions.HistoryPruningMaxMessages > 0
                    ? _compactionOptions.HistoryPruningMaxMessages
                    : ContextWindowConstants.DefaultHistoryPruningMaxMessages;
                var originalCount = hydratedContext.Count;
                // A UI preview is not model history: reconstructing from role/text loses
                // durable identity, source hashes, attachments and the full summary input.
                hydratedContext = PruneHydratedHistory(hydratedContext, maxPruned);
                _logger.LogInformation(
                    "[AgentExec] History pruning applied session={Session} original={OriginalCount} pruned={PrunedCount} maxMessages={MaxMessages} source={Source} unresolvedIdentities={Unresolved}",
                    sessionId, originalCount, hydratedContext.Count, maxPruned,
                    hydratedFromJsonl ? "jsonl" : "memory_db",
                    ResolveDurableSpan(sessionId, hydratedContext).UnresolvedCount);
            }

            // A transcript is a semantic projection, not an exact copy of provider messages.
            // Keep the verified warm prefix (envelopes, reasoning and complete tool rounds)
            // and append new canonical content instead of rewriting cached message bytes.
            if (HistoryPrefixReconciler.TryAppendCanonicalTail(history, hydratedContext, out var appended,
                    (live, persisted) =>
                    {
                        // Rendered user envelopes differ from canonical text. The verified
                        // ordered reconciliation is the authority for carrying their DB id.
                        if (_durableMessageIds.TryGetValue(sessionId, out var ids)
                            && ids.TryGetValue(persisted, out var id))
                            ids.AddOrUpdate(live, id);
                    }))
            {
                _logger.LogInformation(
                    "[HistoryHydration:Prefix] session={Session} retained={Retained} appended={Appended} source={Source}",
                    sessionId, history.Count - appended, appended, hydratedFromJsonl ? "jsonl" : "memory_db");
                return new(true, false, appended == 0 ? "warm_prefix_retained" : "warm_prefix_extended");
            }

            var existingContextCount = history.Count(m => m.Role != ChatRole.System);
            if (existingContextCount > 0 && hydratedContext.Count < existingContextCount)
            {
                _logger.LogInformation(
                    "[AgentExec] Skip stream history hydration because persisted context is shorter than in-memory context. session={Session} persisted={PersistedCount} memory={MemoryCount}",
                    sessionId,
                    hydratedContext.Count,
                    existingContextCount);
                return new(true, false, "richer_in_memory_history");
            }

            if (!hydratedFromJsonl && _canonicalMessageStore != null
                && hydratedContext.Count(HistoricalHeartbeatProjection.Candidate) > 1)
            {
                try
                {
                    var rows = await _canonicalMessageStore.GetRecentForSessionAsync(
                        sessionId, ContextWindowConstants.MaxDbFetchMessages + 1, ct);
                    HistoricalHeartbeatProjection.Apply(hydratedContext, rows, sessionId, (original, projected) =>
                    {
                        if (_durableMessageIds.TryGetValue(sessionId, out var ids)
                            && ids.TryGetValue(original, out var id))
                            ids.AddOrUpdate(projected, id);
                    });
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _logger.LogDebug(e, "Skipping optional heartbeat projection for {Session}", sessionId);
                }
            }

            history.Clear();
            history.AddRange(hydratedContext);
            return new(true, true, hydratedFromJsonl ? "jsonl" : "memory_db");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[AgentExec] Build context from db/jsonl failed; fallback to in-memory history. session={Session}",
                sessionId);
            return new(false, false, "in_memory_fail_closed", ex);
        }
    }

    public async Task<List<ChatMessage>> BuildContextFromJsonlAsync(
        string sessionId,
        int maxTokenBudget,
        CancellationToken ct,
        string? query = null)
        => (await BuildContextFromJsonlSnapshotAsync(sessionId, maxTokenBudget, ct, query)).Messages;

    private async Task<HydratedHistorySnapshot> BuildContextFromJsonlSnapshotAsync(
        string sessionId,
        int maxTokenBudget,
        CancellationToken ct,
        string? query = null)
    {
        if (_jsonlReader is null)
            return new([], 0);

        var entries = (await _jsonlReader.ReadSessionAsync(sessionId, ct))
            .Where(IsJsonlMessageEntry)
            .ToList();
        if (entries.Count == 0)
            return new([], 0);

        var coverage = await LoadCoverageAsync(sessionId, ct);

        // generation 过滤：已被压缩覆盖的消息不再进入模型上下文（防止经 JSONL 旁路复活，方案 §9 去重规则）。
        var active = entries
            .Where(e => !coverage.CoveredMessageIds.Contains(e.MessageId))
            .ToList();
        if (active.Count == 0)
            return new([], 0);

        // 升序（旧→新）保证轮次推导正确；CreatedAt 全部为 0 时 OrderBy 稳定，保持原顺序。
        var ordered = active.OrderBy(e => e.CreatedAt).ToList();

        // Tier 分级（对齐 DB 路径 BuildContextFromDbSnapshotAsync）：
        // user 消息为轮次边界，最后 user 轮视为当前轮（T0），query 命中由 ContextTierPlanner 有界晋升。
        var inputs = MapToTierInputs(ordered, query);
        var plan = _tierPlanner.Plan(inputs, options: null);
        var assignments = plan.Assignments;

        // 按 Tier 保真度填充：T0 → T4，同 tier 内新的（CreatedAt 大）在前；
        // 预算耗尽后更冷 tier 整体不再填充（保新弃旧，替代旧的“倒序累加 + break”）。
        var selected = new List<JsonlEntry>(ordered.Count);
        var estimatedTokens = 0;
        var budgetExhausted = false;

        foreach (var tier in Enum.GetValues<ContextSegmentTier>().OrderBy(t => (int)t))
        {
            if (budgetExhausted)
                break;

            foreach (var (entry, _) in assignments
                         .Select((a, i) => (Entry: ordered[i], a.Tier))
                         .Where(p => p.Tier == tier)
                         .OrderByDescending(p => p.Entry.CreatedAt))
            {
                var content = entry.Content ?? string.Empty;

                // 简化估算：约 1 token ≈ 3 字符（中英混排折中），最少按 1 token 计。
                var tokenEstimate = Math.Max(1, content.Length / ContextWindowConstants.TokenEstimateCharDivisor);
                if (estimatedTokens + tokenEstimate > maxTokenBudget && selected.Count > ContextWindowConstants.MinMessagesBeforeTokenBreak)
                {
                    budgetExhausted = true;
                    break;
                }

                estimatedTokens += tokenEstimate;
                selected.Add(entry);
            }
        }

        // 最终输出按 CreatedAt 升序（旧→新），与历史直觉一致。
        // summary 消息处理保持旧行为：仅按 Role 映射，不特殊判断 ContentType（与 DB 路径不同，勿照搬）。
        var lastCreatedAt = selected.Count > 0 ? selected.Max(e => e.CreatedAt) : 0L;
        var messages = selected
            .OrderBy(e => e.CreatedAt)
            .Select(entry => new ChatMessage(
                ParseChatRole(entry.Role),
                entry.Content ?? string.Empty,
                ToolCallId: null,
                ToolCalls: null,
                ToolName: null,
                ReasoningContent: null))
            .ToList();

        return new(SanitizeForLlmContext(messages), lastCreatedAt);
    }

    private async Task<CompactionCoverage> LoadCoverageAsync(string sessionId, CancellationToken ct)
        => await new CompactionCoverageFilter(_memoryDbFactory).LoadAsync(sessionId, ct);

    /// <summary>
    /// 读取会话当前生效的压缩摘要链（active compact_summary，旧→新）。
    /// 滚动摘要链改造后旧代摘要会被下一代标记 CompactedBy，这里只取仍生效的；
    /// 兜底最多保留最近 4 代，防止历史多代堆积撑爆重水合预算。
    /// </summary>
    private async Task<List<ChatMessage>> LoadActiveCompactSummariesAsync(string sessionId, CancellationToken ct)
    {
        if (_memoryDbFactory is null)
            return [];

        try
        {
            await using var db = await _memoryDbFactory.OpenAsync(ct);
            var summaries = await db.ActiveSummariesAsync(sessionId,
                ContextWindowConstants.CompactSummaryContentType, ContextWindowConstants.MaxActiveCompactSummaries, ct);

            return summaries
                .OrderBy(m => m.Sequence)
                .Select(m => ChatMessage.ContextSummary(m.Content ?? string.Empty))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "[AgentExec] Load compact summaries failed session={Session}; hydrate without summaries",
                sessionId);
            return [];
        }
    }

    private static bool IsJsonlMessageEntry(JsonlEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Content))
            return false;

        return entry.Role.Trim().ToLowerInvariant() is "user" or "assistant" or "agent" or "system" or "tool";
    }

    /// <summary>
    /// JSONL 冷启动专用：<see cref="JsonlEntry"/> 无 Sequence，用 CreatedAt 升序隐含顺序；
    /// Role == "user" 作为轮次边界（0-based 递增），最后 user 轮视为当前轮（T0）；
    /// query 命中（正文包含 query 的有效 token）→ IsQueryHit=true。
    /// internal 以便单测直接验证（沿用 ExtractQueryHits 的 InternalsVisibleTo 约定）。
    /// </summary>
    internal static List<TierPlannerSegmentInput> MapToTierInputs(
        IReadOnlyList<JsonlEntry> entries,
        string? query = null)
        => BuildTierInputs(
            entries,
            segmentIdSelector: (e, _) => e.MessageId,
            isUserBoundary: e => string.Equals(e.Role, "user", StringComparison.OrdinalIgnoreCase),
            contentSelector: e => e.Content ?? string.Empty,
            query);

    public async Task TrimHistoryAsync(
        string sessionId,
        List<ChatMessage> history,
        int maxTokenBudget,
        bool preferDbContextWindow,
        CancellationToken ct,
        string? traceId = null,
        string? query = null,
        string? currentMessageId = null,
        string? currentTurnId = null)
        => await TrimHistoryAsync(
            sessionId,
            history,
            maxTokenBudget,
            preferDbContextWindow,
            workspaceId: null,
            agentId: null,
            ct,
            traceId: traceId,
            query: query,
            currentMessageId: currentMessageId,
            currentTurnId: currentTurnId);

    public async Task TrimHistoryAsync(
        string sessionId,
        List<ChatMessage> history,
        int maxTokenBudget,
        bool preferDbContextWindow,
        string? workspaceId,
        string? agentId,
        CancellationToken ct,
        int? maxOutputTokens = null,
        int? maxInputTokens = null,
        string? agentTemplateId = null,
        string? traceId = null,
        string? query = null,
        string? currentMessageId = null,
        string? currentTurnId = null,
        // R2：本次裁剪是否为**后台可选维护**（终态后维护走这里 ⇒ true）。
        // 后台压缩在提交前会重验前台需求，有需求即零写入让位。
        bool isBackground = false,
        double? autoTriggerRatio = null)
    {
        var autoCompacted = await TryAutoCompactAsync(
            sessionId,
            workspaceId,
            agentId,
            maxTokenBudget,
            maxOutputTokens,
            maxInputTokens,
            agentTemplateId,
            traceId,
            ct,
            isBackground, autoTriggerRatio);

        var hasLiveContext = history.Any(message => message.Role != ChatRole.System);
        if (preferDbContextWindow && hasLiveContext && !autoCompacted)
        {
            _logger.LogDebug(
                "[AgentExec] Preserved live history instead of applying a pre-projection DB snapshot session={Session} liveCount={LiveCount}",
                sessionId,
                history.Count);
        }

        if ((autoCompacted || (preferDbContextWindow && !hasLiveContext))
            && _memoryDbFactory is not null)
        {
            try
            {
                var liveCurrentTurn = autoCompacted
                    ? await CaptureCurrentTurnWithRecoveryAsync(history, sessionId, currentMessageId, currentTurnId, ct)
                    : [];
                var dbHistory = await BuildContextFromDbAsync(
                    sessionId,
                    maxTokenBudget,
                    ct,
                    query,
                    currentMessageId,
                    currentTurnId);
                if (dbHistory.Count > 0)
                {
                    var system = history.FirstOrDefault(m => m.Role == ChatRole.System);
                    history.Clear();
                    if (system is not null)
                        history.Add(system);
                    history.AddRange(SanitizeForLlmContext(dbHistory.Where(m => m.Role != ChatRole.System)));
                    history.AddRange(liveCurrentTurn);
                    if (liveCurrentTurn.Count > 0)
                    {
                        _logger.LogInformation(
                            "[AgentExec] Merged persisted compacted history with live current turn session={Session} persisted={PersistedCount} liveTurn={LiveTurnCount}",
                            sessionId,
                            dbHistory.Count,
                            liveCurrentTurn.Count);
                    }
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[AgentExec] TrimHistory db path failed; fallback to legacy trimming. session={Session}",
                    sessionId);
            }
        }

        TrimHistory(history, maxTokenBudget, query);
    }

    private static List<ChatMessage> CaptureCurrentTurn(
        List<ChatMessage> history,
        string? currentMessageId,
        string? currentTurnId)
    {
        if (string.IsNullOrWhiteSpace(currentMessageId)
            && string.IsNullOrWhiteSpace(currentTurnId))
        {
            return [];
        }

        var currentUserIndex = history.FindLastIndex(message => message.Role == ChatRole.User);
        if (currentUserIndex < 0)
            return [];

        var currentUserContent = history[currentUserIndex].Content;
        const string openingPrefix = "[CURRENT USER TURN input_sha256=";
        var openingStart = currentUserContent?.LastIndexOf(openingPrefix, StringComparison.Ordinal) ?? -1;
        if (openingStart < 0)
            return [];

        var hashStart = openingStart + openingPrefix.Length;
        var hashEnd = currentUserContent!.IndexOf(']', hashStart);
        if (hashEnd < 0)
            return [];

        var inputHash = currentUserContent[hashStart..hashEnd];
        if (inputHash.Length != 64 || inputHash.Any(character => !Uri.IsHexDigit(character)))
            return [];

        var expectedClosing = $"[/CURRENT USER TURN input_sha256={inputHash}]";
        if (!currentUserContent.Contains(expectedClosing, StringComparison.Ordinal))
            return [];

        return SanitizeForLlmContext(history.Skip(currentUserIndex));
    }

    /// <summary>
    /// P0-TXN Phase 1（事故1 补救）：CaptureCurrentTurn 解析失败时的补救路径——
    /// 先从 DB 原始历史（未裁剪、不过滤 CompactedBy）按当前轮身份/围栏重查，仍找不到才返回空。
    /// 无当前轮身份或 DB 工厂不可用时维持原行为（返回空），不产生额外日志噪音。
    /// internal 以便单测直接验证（沿用 InternalsVisibleTo 约定）。
    /// </summary>
    internal async Task<List<ChatMessage>> CaptureCurrentTurnWithRecoveryAsync(
        List<ChatMessage> history,
        string? sessionId,
        string? currentMessageId,
        string? currentTurnId,
        CancellationToken ct)
    {
        var segment = CaptureCurrentTurn(history, currentMessageId, currentTurnId);
        if (segment.Count > 0)
            return segment;

        if ((string.IsNullOrWhiteSpace(currentMessageId) && string.IsNullOrWhiteSpace(currentTurnId))
            || _memoryDbFactory is null
            || string.IsNullOrWhiteSpace(sessionId))
        {
            return [];
        }

        _logger.LogWarning(
            "[ContextWindow] Current turn fence parse failed; attempting raw DB recovery session={Session} message={MessageId} turn={TurnId}",
            sessionId,
            currentMessageId ?? "<none>",
            currentTurnId ?? "<none>");

        var recovered = await CurrentTurnDbRecovery.TryRecoverCurrentTurnTailAsync(
            _memoryDbFactory,
            _canonicalMessageStore,
            sessionId,
            currentMessageId,
            currentTurnId,
            _logger,
            ct);
        if (recovered.Count == 0)
        {
            _logger.LogWarning(
                "[ContextWindow] Current turn raw DB recovery returned empty; continuing without current turn segment session={Session} message={MessageId}",
                sessionId,
                currentMessageId ?? "<none>");
            return [];
        }

        _logger.LogInformation(
            "[ContextWindow] Recovered current turn segment from raw DB session={Session} message={MessageId} recoveredCount={RecoveredCount}",
            sessionId,
            currentMessageId ?? "<none>",
            recovered.Count);
        return SanitizeForLlmContext(recovered);
    }

    /// <summary>
    /// P0-TXN Phase 1（事故1 补救）：按 input_sha256 从 DB 原始历史（不过滤 CompactedBy、
    /// 不排除当前 Turn）精确找回 accepted current turn 消息。找不到返回 null，调用方继续 fail-closed。
    /// </summary>
    public Task<ChatMessage?> TryFindCurrentTurnMessageByInputHashAsync(
        string sessionId,
        string inputSha256,
        CancellationToken ct)
        => CurrentTurnDbRecovery.TryFindMessageByInputHashAsync(
            _memoryDbFactory,
            _canonicalMessageStore,
            sessionId,
            inputSha256,
            _logger,
            ct);

    private bool _compactionServiceNullLogged;

    private async Task<bool> TryAutoCompactAsync(
        string sessionId,
        string? workspaceId,
        string? agentId,
        int maxTokenBudget,
        int? maxOutputTokens,
        int? maxInputTokens,
        string? agentTemplateId,
        string? traceId,
        CancellationToken ct,
        bool isBackground = false,
        double? autoTriggerRatio = null)
    {
        if (_compactionService is null || string.IsNullOrWhiteSpace(workspaceId))
        {
            if (_compactionService is null && !_compactionServiceNullLogged)
            {
                _compactionServiceNullLogged = true;
                _logger.LogWarning("[ContextWindow] Auto compact disabled: IContextCompactionService not registered");
            }
            return false;
        }

        // compactionId 提升到 try 外声明：started/completed/failed 三态必须携带同一 id，
        // 否则前端无法把失败的终态事件关联到已点亮的压缩 turn，孤儿 started 会永久冒充「运行中」。
        string? compactionId = null;
        try
        {
            var compressionWatch = System.Diagnostics.Stopwatch.StartNew();
            var healthStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var health = await _compactionService.GetHealthAsync(
                sessionId,
                ct,
                contextWindowTokens: maxTokenBudget,
                maxOutputTokens: maxOutputTokens,
                maxInputTokens: maxInputTokens,
                toolCount: _defaultToolCount);
            // 分母必须是**有效输入窗口**，与评估器的 gateRatio 同源（用户裁定 2026-10-24）。
            // 此前这里用 maxTokenBudget（模型窗口）作分母，而评估器/面板按有效窗口判定：
            // 模型窗口 1,000,000 + 有效窗口 935,000 时，0.65 的触发点因此从「有效窗口 65%」
            // 偏到「有效窗口 69.5%」，同一次请求出现两套水位 —— 面板显示 20% 而已在压缩，
            // 就是这两套水位叠加本地估算偏高后的必然结果。
            if (autoTriggerRatio is > 0 and <= 1)
                health = health with
                {
                    // 判定收敛到快照自身（ExceedsAutoCompactRatio），分母固定为有效输入窗口：
                    // 面板显示与压缩门禁因此不可能再各用一套分母。
                    ShouldAutoCompact = health.ExceedsAutoCompactRatio(autoTriggerRatio.Value)
                        || health.UsedTokens >= health.EffectiveWindowTokens,
                };
            var healthMs = (System.Diagnostics.Stopwatch.GetTimestamp() - healthStart) * 1000 / System.Diagnostics.Stopwatch.Frequency;

            _logger.LogInformation(
                "[ContextWindow:AutoCompact] healthCheck session={Session} state={State} ratio={Ratio:F2} used={UsedTokens} effective={EffectiveTokens} remaining={RemainingTokens} budget={TokenBudget} elapsedMs={ElapsedMs}",
                sessionId, health.State, health.UsageRatio, health.UsedTokens, health.EffectiveWindowTokens, health.RemainingTokens, maxTokenBudget, healthMs);

            await RecordAutoCompactionMetricAsync(
                sessionId,
                workspaceId,
                agentId,
                TelemetryMetricStatuses.Recorded,
                "context.auto_compaction.health",
                numericValue: health.UsageRatio,
                durationMs: healthMs,
                dimensions: BuildHealthDimensions(health, maxTokenBudget),
                ct: ct);

            if (!health.ShouldAutoCompact)
            {
                compressionWatch.Stop();
                return false;
            }

            _logger.LogInformation(
                "[ContextWindow:AutoCompact] triggering session={Session} state={State} ratio={Ratio:F2} budget={TokenBudget}",
                sessionId, health.State, health.UsageRatio, maxTokenBudget);

            // 检查历史中是否有 Agent 的工作总结，由策略决定下一步动作
            var agentWorkSummary = ExtractAgentWorkSummaryFromHistory(sessionId);
            var decision = isBackground ? CompactionDecision.Proceed : _strategy.Decide(
                sessionId, health, agentWorkSummary, _compactionOptions,
                hasCompactionNotifier: _compactionNotifier is not null);

            if (decision == CompactionDecision.WaitForSummary)
            {
                InjectAgentWorkSummaryPrompt(sessionId);

                await RecordAutoCompactionMetricAsync(
                    sessionId,
                    workspaceId,
                    agentId,
                    TelemetryMetricStatuses.Recorded,
                    "context.auto_compaction.waiting_summary",
                    countValue: _strategy.GetRetryCount(sessionId),
                    numericValue: _strategy.GetElapsedTime(sessionId).TotalSeconds,
                    dimensions: new Dictionary<string, string>
                    {
                        ["reason"] = _strategy.GetRetryCount(sessionId) <= 1 ? "first_injection" : "retry",
                        ["max_retries"] = (_compactionOptions?.MaxWorkSummaryRetries ?? ContextWindowConstants.DefaultMaxWorkSummaryRetries).ToString(CultureInfo.InvariantCulture),
                        ["max_wait_seconds"] = (_compactionOptions?.MaxWaitForWorkSummarySeconds ?? ContextWindowConstants.DefaultMaxWaitForWorkSummarySeconds).ToString(CultureInfo.InvariantCulture),
                        ["health_state"] = health.State.ToString(),
                        ["usage_ratio"] = health.UsageRatio.ToString("F4", CultureInfo.InvariantCulture),
                    },
                    ct: ct);

                return false;
            }

            compactionId = Guid.NewGuid().ToString("N");

            await RecordAutoCompactionMetricAsync(
                sessionId,
                workspaceId,
                agentId,
                TelemetryMetricStatuses.Started,
                "context.auto_compaction",
                numericValue: health.UsageRatio,
                dimensions: BuildHealthDimensions(health, maxTokenBudget),
                ct: ct);

            // ---- Pre-Compaction Flush（借鉴 Claude Code）----
            // 压缩前用 Flash LLM 快速提取关键事实，防止信息丢失。
            // 失败不影响压缩继续执行。
            IReadOnlyList<string> preCompactionFacts = [];
            if (_preCompactionFlushService is not null)
            {
                preCompactionFacts = await FlushMemoriesBeforeCompactionAsync(
                    sessionId, workspaceId, agentId, agentTemplateId, agentWorkSummary, compactionId, ct);
            }

            var compactStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = await _compactionService.CompactAsync(
                new ContextCompactionRequest(
                    workspaceId,
                    sessionId,
                    agentId,
                                        ContextCompactionMode.Auto,
                    ContextCompactionLevel.Full,
                    ContextWindowConstants.AutoCompactionReason,
                    AgentWorkSummary: agentWorkSummary,
                    CompactionId: compactionId,
                    AgentTemplateId: agentTemplateId,
                    PreCompactionFacts: preCompactionFacts.Count > 0 ? preCompactionFacts : null)
                {
                    TraceId = traceId,
                    // R2：后台维护标记 ⇒ 提交前重验前台需求，有需求即零写入让位。
                    IsBackground = isBackground,
                },
                ct);
            var compactMs = (System.Diagnostics.Stopwatch.GetTimestamp() - compactStart) * 1000 / System.Diagnostics.Stopwatch.Frequency;
            compressionWatch.Stop();

            var compressionRatio = result.BeforeTokens > 0
                ? (double)(result.BeforeTokens - result.AfterTokens) / result.BeforeTokens
                : 0.0;

            _logger.LogInformation(
                "[ContextWindow:AutoCompact] completed session={Session} agent={AgentId} compacted={CompactedCount} before={BeforeTokens} after={AfterTokens} ratio={CompressionRatio:P1} compactMs={CompactMs} totalMs={TotalMs} summaryId={SummaryId}",
                sessionId,
                agentId,
                result.CompactedMessageCount,
                result.BeforeTokens,
                result.AfterTokens,
                compressionRatio,
                compactMs,
                compressionWatch.ElapsedMilliseconds,
                result.SummaryMessageId);

            if (result.CompactedMessageCount > 0)
            {
                _logger.LogInformation(
                    "[ContextWindow:AutoCompact] quality session={Session} summaryPreview={Preview} hasAgentWorkSummary={HasSummary}",
                    sessionId,
                    TruncateForLog(result.SummaryPreview, ContextWindowConstants.CompactionSummaryLogPreviewLength),
                    !string.IsNullOrWhiteSpace(agentWorkSummary));
            }

            // A2 无收益抑制：applied 才算真正压缩成功；跳过（no-gain/无候选/守卫/冷却）不再记成 Succeeded。
            // return false 与原 CompactedMessageCount > 0 判定等价，调用方继续走既有 ShouldBlockSend / 出站硬限制路径，硬限制不放宽。
            var applied = result.CompactedMessageCount > 0
                && result.Outcome == ContextCompactionOutcome.Applied;

            await RecordAutoCompactionMetricAsync(
                sessionId,
                workspaceId,
                agentId,
                applied ? TelemetryMetricStatuses.Succeeded : TelemetryMetricStatuses.Recorded,
                applied ? "context.auto_compaction" : "context.auto_compaction.skipped",
                countValue: result.CompactedMessageCount,
                numericValue: compressionRatio,
                durationMs: compressionWatch.ElapsedMilliseconds,
                dimensions: applied
                    ? BuildCompletionDimensions(health, result, compactMs, maxTokenBudget, agentWorkSummary)
                    : new Dictionary<string, string>
                    {
                        ["outcome"] = result.Outcome.ToString(),
                        ["health_state"] = health.State.ToString(),
                        ["usage_ratio"] = health.UsageRatio.ToString("F4", CultureInfo.InvariantCulture),
                    },
                ct: ct);

            await EmitCompactionLifecycleEventAsync(
                sessionId,
                workspaceId,
                SseEventTypes.ContextCompactionCompleted,
                new
                {
                    compactionId,
                    sessionId,
                    mode = "Auto",
                                        level = "Full",
                    reason = ContextWindowConstants.AutoCompactionReason,
                    applied,
                    outcome = result.Outcome.ToString(),
                    compaction = result,
                    diagnostics = result.Diagnostics,
                    compactedCount = result.CompactedMessageCount,
                    beforeTokens = result.BeforeTokens,
                    afterTokens = result.AfterTokens,
                    compressionRatio,
                    compactMs,
                    totalMs = compressionWatch.ElapsedMilliseconds,
                    summaryId = result.SummaryMessageId,
                    hasAgentWorkSummary = !string.IsNullOrWhiteSpace(agentWorkSummary),
                },
                traceId,
                ct);

            if (applied)
            {
                // 清理重试状态（仅 applied；跳过路径保持「未真正压缩」语义）
                _strategy.ClearRetryState(sessionId);
            }

            return applied;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[ContextWindow] Auto compact failed; fallback to in-memory trim. session={Session} agent={AgentId}",
                sessionId,
                agentId);

            await RecordAutoCompactionMetricAsync(
                sessionId,
                workspaceId,
                agentId,
                TelemetryMetricStatuses.Failed,
                "context.auto_compaction",
                error: ex,
                ct: CancellationToken.None);

            await EmitCompactionLifecycleEventAsync(
                sessionId,
                workspaceId,
                SseEventTypes.ContextCompactionFailed,
                new
                {
                    compactionId,
                    sessionId,
                    mode = "Auto",
                    level = "Full",
                    reason = ContextWindowConstants.AutoCompactionReason,
                    outcome = ContextCompactionOutcome.Failed.ToString(),
                    error = ex.Message,
                    errorType = ex.GetType().Name,
                },
                traceId,
                CancellationToken.None);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            return false;
        }
    }

    /// <summary>
    /// 发布 warm-prefix（长 Agent 循环前缀重放）压缩的生命周期事实。
    /// <para>
    /// 复用 canonical Conversation 事件管道与 <see cref="ISessionCompactionEventEmitter"/>：
    /// 不新增第二套事件库、不新增轮询（ADR-095 D7）。emitter 缺失/写入失败按既有策略记 metric 并告警，不抛。
    /// </para>
    /// <para>
    /// 只传事实（compactionId/reason/applied/前后估算/耗时），不带摘要原文、Prompt 或密钥。
    /// </para>
    /// </summary>
    internal Task EmitWarmPrefixCompactionLifecycleAsync(
        string sessionId,
        string? workspaceId,
        string eventType,
        object payload,
        string? traceId,
        CancellationToken ct)
        => EmitCompactionLifecycleEventAsync(
            sessionId,
            workspaceId ?? string.Empty,
            eventType,
            payload,
            traceId,
            ct);

    /// <summary>
    /// 发布「**本次请求副本**被出站硬预算裁剪」这一独立事实（修复方案 §2）。
    /// 它不是持久摘要压缩：完整会话记录仍在，只影响这一次出站副本；因此走同一个 canonical 管道，
    /// 但事件类型与文案都不得与 <c>context.compaction.*</c> 混用。
    /// </summary>
    internal Task EmitRequestCopyTrimmedAsync(
        string sessionId,
        string? workspaceId,
        object payload,
        string? traceId,
        CancellationToken ct)
        => EmitCompactionLifecycleEventAsync(
            sessionId,
            workspaceId ?? string.Empty,
            SseEventTypes.ContextRequestTrimmed,
            payload,
            traceId,
            ct);

    /// <summary>
    /// 读取会话的**持久**压缩代际（<c>Session.CompactionGeneration</c>）；会话不存在或无库时为 0。
    /// F2：warm-prefix 冻结候选时必须带上它，落库前再 CAS 一次 —— 否则「仅代次变化」这一路
    /// 抓不到（durable compaction 与 warm-prefix 交错时会用旧候选覆盖新事实）。
    /// </summary>
    internal async Task<int> GetCompactionGenerationAsync(string sessionId, CancellationToken ct = default)
    {
        if (_memoryDbFactory is null)
            return 0;

        await using var db = await _memoryDbFactory.OpenAsync(ct);
        return await db.GetGenerationAsync(sessionId, ct);
    }

    /// <summary>
    /// 获取**压缩提交单飞租约**（ADR-095 D4）：把「候选校验 + 内存历史替换」放进同一个短临界区。
    /// <para>
    /// 为什么 warm-prefix 必须接这个锁：DB 水合（本类 298 行）与自动/手动压缩都走
    /// <see cref="CompactionCoordinator"/>，而 warm-prefix 原先绕开它 —— 不接入就没有
    /// 「同一会话同时只有一个压缩提交者」的保证。
    /// </para>
    /// <para>
    /// 纪律：① **不包住**远端摘要调用（那会持锁跨网络，D4 明禁）；② 调用方必须已持有
    /// <c>SessionExecutionGate</c>（锁序：执行锁 → 压缩锁，反向会死锁）；
    /// ③ 临界区内不得等待消息 dispatch 回执。
    /// </para>
    /// </summary>
    internal async Task<IAsyncDisposable> AcquireCompactionCommitLeaseAsync(
        string sessionId,
        CancellationToken ct)
        => await _compactionCoordinator.AcquireAsync(sessionId, ct);

    /// <summary>
    /// 提交成功后登记完成事实：记录冷却时间并清除该会话的「无收益抑制」。
    /// 只应在**真的改写了历史**之后调用（延期/被拒/无收益都不算）。
    /// </summary>
    internal void RecordCompactionCommitCompleted(string sessionId)
        => _compactionCoordinator.RecordCompactionCompleted(sessionId);

    private async Task EmitCompactionLifecycleEventAsync(
        string sessionId,
        string workspaceId,
        string eventType,
        object payload,
        string? traceId,
        CancellationToken ct)
    {
        if (_compactionEventEmitter is null)
        {
            _logger.LogWarning(
                "[ContextWindow:AutoCompact] compaction lifecycle emitter unavailable session={Session} event={EventType}",
                sessionId,
                eventType);

            await RecordAutoCompactionMetricAsync(
                sessionId,
                workspaceId,
                agentId: null,
                status: TelemetryMetricStatuses.Failed,
                name: "context.auto_compaction.event_missing",
                dimensions: new Dictionary<string, string> { ["event_type"] = eventType },
                ct: CancellationToken.None);
            return;
        }

        try
        {
            await _compactionEventEmitter.EmitAsync(sessionId, workspaceId, eventType, payload, traceId, ct);
            _logger.LogInformation(
                "[ContextWindow:AutoCompact] emitted lifecycle event session={Session} event={EventType}",
                sessionId,
                eventType);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[ContextWindow:AutoCompact] failed to emit lifecycle event session={Session} event={EventType}",
                sessionId,
                eventType);

            await RecordAutoCompactionMetricAsync(
                sessionId,
                workspaceId,
                agentId: null,
                status: TelemetryMetricStatuses.Failed,
                name: "context.auto_compaction.event_emit",
                error: ex,
                dimensions: new Dictionary<string, string> { ["event_type"] = eventType },
                ct: CancellationToken.None);
        }
    }

    private async Task RecordAutoCompactionMetricAsync(
        string sessionId,
        string? workspaceId,
        string? agentId,
        string status,
        string name,
        long? countValue = null,
        double? numericValue = null,
        long? durationMs = null,
        IReadOnlyDictionary<string, string>? dimensions = null,
        Exception? error = null,
        CancellationToken ct = default)
    {
        if (_telemetrySink is null)
            return;

        try
        {
            var trace = RuntimeTraceContext
                .CreateNew(sessionId: sessionId, workspaceId: workspaceId)
                .WithAgent(agentId);
            await _telemetrySink.RecordAsync(new TelemetryMetric
            {
                Trace = trace,
                Source = "pudding.runtime.context_window_manager",
                Category = TelemetryMetricCategories.Context,
                Name = name,
                Status = status,
                DurationMs = durationMs,
                CountValue = countValue,
                NumericValue = numericValue,
                Unit = name.EndsWith(".health", StringComparison.Ordinal) ? "usage_ratio" : null,
                Severity = status == TelemetryMetricStatuses.Failed ? "warning" : "info",
                Summary = BuildAutoCompactionMetricSummary(name, status),
                Dimensions = dimensions,
                ErrorCode = error?.GetType().Name,
                ErrorMessage = error?.Message,
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[ContextWindow:AutoCompact] failed to record telemetry metric session={Session} name={MetricName}",
                sessionId,
                name);
        }
    }

    private Dictionary<string, string> BuildHealthDimensions(ContextHealthSnapshot health, int maxTokenBudget) =>
        new()
        {
            ["state"] = health.State.ToString(),
            ["used_tokens"] = health.UsedTokens.ToString(CultureInfo.InvariantCulture),
            ["context_window_tokens"] = health.ContextWindowTokens.ToString(CultureInfo.InvariantCulture),
            ["effective_window_tokens"] = health.EffectiveWindowTokens.ToString(CultureInfo.InvariantCulture),
            ["remaining_tokens"] = health.RemainingTokens.ToString(CultureInfo.InvariantCulture),
            ["usage_ratio"] = health.UsageRatio.ToString("F4", CultureInfo.InvariantCulture),
            ["usage_source"] = health.UsageSource,
            ["usage_confidence"] = health.UsageConfidence,
            ["should_auto_compact"] = health.ShouldAutoCompact ? "true" : "false",
            ["should_block_send"] = health.ShouldBlockSend ? "true" : "false",
            ["should_suggest_compact"] = health.ShouldSuggestCompact ? "true" : "false",
            ["token_budget"] = maxTokenBudget.ToString(CultureInfo.InvariantCulture),
            ["tool_count"] = _defaultToolCount.ToString(CultureInfo.InvariantCulture),
            ["provider_prompt_tokens"] = health.ProviderPromptTokens?.ToString(CultureInfo.InvariantCulture) ?? "",
            ["provider_total_tokens"] = health.ProviderTotalTokens?.ToString(CultureInfo.InvariantCulture) ?? "",
        };

    private Dictionary<string, string> BuildCompletionDimensions(
        ContextHealthSnapshot health,
        ContextCompactionResult result,
        long compactMs,
        int maxTokenBudget,
        string? agentWorkSummary)
    {
        var dimensions = BuildHealthDimensions(health, maxTokenBudget);
        dimensions["before_tokens"] = result.BeforeTokens.ToString(CultureInfo.InvariantCulture);
        dimensions["after_tokens"] = result.AfterTokens.ToString(CultureInfo.InvariantCulture);
        dimensions["compacted_message_count"] = result.CompactedMessageCount.ToString(CultureInfo.InvariantCulture);
        dimensions["summary_id"] = result.SummaryMessageId;
        dimensions["compact_ms"] = compactMs.ToString(CultureInfo.InvariantCulture);
        dimensions["has_agent_work_summary"] = string.IsNullOrWhiteSpace(agentWorkSummary) ? "false" : "true";
        return dimensions;
    }

    private static string BuildAutoCompactionMetricSummary(string name, string status) =>
        $"{name} {status}";

        public void TrimHistory(List<ChatMessage> history, int maxTokenBudget, string? query = null)
    {
        // Proportional to token budget (~2500 tokens/msg), floor at 40.
        // A 1M window → 400 messages; a 128k window → 51 messages.
        int maxMessages = Math.Max(ContextWindowConstants.MinMaxMessagesFloor, Math.Max(1, maxTokenBudget) / ContextWindowConstants.TokenToMessageRatio);
        if (history.Count <= maxMessages + 1) return;

        var system = history.FirstOrDefault(m => m.Role == ChatRole.System);
        var nonSystem = history.Where(m => m.Role != ChatRole.System).ToList();

        if (nonSystem.Count > maxMessages)
        {
            // Tier 化裁剪：从最冷 tier 的最旧消息开始裁，直到条数 ≤ maxMessages；
            // 替代旧的扁平 TakeLast（无差别保最近 N 条）。
            var inputs = MapToTierInputs(nonSystem, query);
            var assignments = _tierPlanner.Plan(inputs, options: null).Assignments;
            var removeCount = nonSystem.Count - maxMessages;

            var removeIndexes = assignments
                .Select((a, i) => (Index: i, a.Tier))
                .OrderByDescending(x => (int)x.Tier)   // 最冷 tier 先裁
                .ThenBy(x => x.Index)                  // 同 tier 内最旧先裁
                .Take(removeCount)
                .Select(x => x.Index)
                .ToHashSet();

            var kept = new List<ChatMessage>(maxMessages);
            for (var i = 0; i < nonSystem.Count; i++)
            {
                if (!removeIndexes.Contains(i))
                    kept.Add(nonSystem[i]);
            }

            nonSystem = kept;
        }

        history.Clear();
        if (system is not null) history.Add(system);
        history.AddRange(SanitizeForLlmContext(nonSystem));
    }

    /// <summary>
    /// 把有序 <see cref="MessageEntity"/> 列表映射为 TierPlanner 输入（v1）。
    /// 规则：Role == "user" 作为轮次边界（0-based 递增），最后 user 轮视为当前轮（T0）；
    /// query 命中（正文包含 query 的有效 token）→ IsQueryHit=true；AtomicGroupId 恒 null（原子组留 Task E）。
    /// </summary>
    private static List<TierPlannerSegmentInput> MapToTierInputs(
        IReadOnlyList<MessageEntity> entities,
        string? query = null)
        => BuildTierInputs(
            entities,
            segmentIdSelector: (e, _) => e.MessageId,
            isUserBoundary: e => string.Equals(e.Role, "user", StringComparison.OrdinalIgnoreCase),
            contentSelector: e => e.Content ?? string.Empty,
            query);

    /// <summary>
    /// TrimHistory 专用：ChatMessage 无 MessageId，用稳定索引字符串作为 SegmentId。
    /// </summary>
    private static List<TierPlannerSegmentInput> MapToTierInputs(
        IReadOnlyList<ChatMessage> messages,
        string? query = null)
        => BuildTierInputs(
            messages,
            segmentIdSelector: (_, i) => i.ToString(CultureInfo.InvariantCulture),
            isUserBoundary: m => m.Role == ChatRole.User,
            contentSelector: m => m.Content ?? string.Empty,
            query);

    /// <summary>
    /// 通用轮次推导：按序遇到 user 边界开启新轮（0-based），消息归属当前轮；
    /// 最后 user 轮标记为当前轮（IsCurrentTurn → T0），保证最近一轮全保真；
    /// query 非空时正文包含命中串的消息标记 IsQueryHit（由 ContextTierPlanner 有界晋升）。
    /// 输出与输入同序。
    /// </summary>
    private static List<TierPlannerSegmentInput> BuildTierInputs<T>(
        IReadOnlyList<T> items,
        Func<T, int, string> segmentIdSelector,
        Func<T, bool> isUserBoundary,
        Func<T, string> contentSelector,
        string? query = null)
    {
        var inputs = new List<TierPlannerSegmentInput>(items.Count);
        var turnOrdinal = -1;       // 遇到第一条 user 后从 0 开始
        var lastUserTurn = -1;      // 最后一条 user 开启的轮号（无 user 时为 -1）
        var queryHits = ExtractQueryHits(query);

        for (var i = 0; i < items.Count; i++)
        {
            var isUser = isUserBoundary(items[i]);
            if (isUser)
            {
                turnOrdinal++;
                lastUserTurn = turnOrdinal;
            }

            var content = contentSelector(items[i]) ?? string.Empty;
            var isQueryHit = queryHits.Count > 0
                && content.Length > 0
                && queryHits.Any(hit => content.Contains(hit, StringComparison.OrdinalIgnoreCase));

            inputs.Add(new TierPlannerSegmentInput(
                segmentIdSelector(items[i], i),
                turnOrdinal,
                IsCurrentTurn: false,
                IsQueryHit: isQueryHit,
                AtomicGroupId: null));
        }

        if (lastUserTurn >= 0)
        {
            for (var i = 0; i < inputs.Count; i++)
            {
                if (inputs[i].TurnOrdinal == lastUserTurn)
                    inputs[i] = inputs[i] with { IsCurrentTurn = true };
            }
        }

        return inputs;
    }

    /// <summary>
    /// 从当前用户 query 提取「命中串」列表（纯内存、确定性、无 I/O）：
    /// 按空白/常见标点切分 → 小写 → 过滤长度 &lt; 2 或纯数字/纯符号的 token → 去重。
    /// query 为 null/空白 → 空列表；无有效 token → 以 query 整体小写作为单一命中串。
    /// </summary>
    internal static IReadOnlyList<string> ExtractQueryHits(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<string>();

        const string Separators = " \t\r\n,，。;；:：.！!？?()（）[]【】{}<>《》\"'\"'-_/\\|@#$%^&*+=~`";

        var tokens = query
            .Split(Separators.ToCharArray(), StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToLowerInvariant())
            .Where(t => t.Length >= 2 && !IsNumericOrSymbolOnly(t))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (tokens.Count == 0)
        {
            var fallback = query.Trim().ToLowerInvariant();
            return string.IsNullOrWhiteSpace(fallback) ? Array.Empty<string>() : [fallback];
        }

        return tokens;
    }

    /// <summary>token 是否不含任何字母/表意字符（纯数字或纯符号）→ 无检索语义，应过滤。</summary>
    private static bool IsNumericOrSymbolOnly(string token)
    {
        foreach (var c in token)
        {
            if (char.IsLetter(c))
                return false;
        }

        return true;
    }

    /// <summary>Select messages without changing their payload or identity; tool batches are indivisible.</summary>
    internal static List<ChatMessage> PruneHydratedHistory(IReadOnlyList<ChatMessage> history, int maxMessages)
    {
        var candidates = history.Where(message =>
        {
            if (message.Role == ChatRole.System) return false;
            if (message.Role == ChatRole.Tool || message.ToolCalls is { Count: > 0 }) return true;
            // Visual/audio-only messages and provider continuation are real history too.
            if (message.ContentParts is { Count: > 0 } || message.VisualArtifactIds is { Count: > 0 }
                || message.AudioArtifactIds is { Count: > 0 } || message.ContinuationState is not null
                || !string.IsNullOrWhiteSpace(message.ReasoningContent)) return true;
            var content = message.Content?.TrimStart();
            return !string.IsNullOrWhiteSpace(content)
                && !content.StartsWith("[HEARTBEAT]", StringComparison.OrdinalIgnoreCase)
                && !content.StartsWith("[SYSTEM]", StringComparison.OrdinalIgnoreCase);
        }).ToList();
        var start = Math.Max(0, candidates.Count - Math.Max(1, maxMessages));
        while (start > 0 && candidates[start].Role == ChatRole.Tool)
            start--; // Include the assistant call and every result in a boundary batch.
        return candidates.Skip(start).ToList();
    }

    private static List<ChatMessage> SanitizeForLlmContext(IEnumerable<ChatMessage> source)
    {
        var messages = source.Where(message => !IsRuntimeControlMessage(message));
        return LlmMessageSequenceNormalizer.Normalize(messages).Messages.ToList();
    }

    private static bool IsRuntimeControlMessage(ChatMessage message)
    {
        if (message.Role != ChatRole.Assistant)
            return false;

        var text = message.Content?.Trim();
        if (string.IsNullOrWhiteSpace(text))
            return false;

        if (text.StartsWith("Session fuse triggered.", StringComparison.Ordinal))
            return true;

        if (text.Contains("State: Faulted", StringComparison.Ordinal)
            && text.Contains("Recovery: Send /resume", StringComparison.Ordinal))
            return true;

        if (text.StartsWith("Session '", StringComparison.Ordinal)
            && (text.Contains("Fuse is no longer active", StringComparison.Ordinal)
                || text.Contains("has been reset from Faulted to Running", StringComparison.Ordinal)))
            return true;

        return text.StartsWith("Runtime mode is now ", StringComparison.Ordinal);
    }

    /// <summary>
    /// 从历史消息中提取 Agent 的工作总结。
    /// 检查最后几条 Assistant 消息，判断是否包含工作纪要特征。
    /// </summary>
    private string? ExtractAgentWorkSummaryFromHistory(string sessionId)
    {
        if (_compactionNotifier is null)
            return null;

        if (!_histories.TryGetValue(sessionId, out var history))
            return null;

        // 从后往前检查最近的 5 条 Assistant 消息
        var recentAssistantMessages = history
            .Where(m => m.Role == ChatRole.Assistant)
            .TakeLast(ContextWindowConstants.WorkSummarySearchWindow)
            .Reverse()
            .ToList();

        foreach (var message in recentAssistantMessages)
        {
            if (string.IsNullOrWhiteSpace(message.Content))
                continue;

            if (_compactionNotifier.IsAgentWorkSummaryResponse(message.Content))
            {
                return message.Content;
            }
        }

        return null;
    }

    /// <summary>
    /// 向当前会话历史注入系统指令，让 Agent 生成工作总结。
    /// </summary>
    private void InjectAgentWorkSummaryPrompt(string sessionId)
    {
        if (_compactionNotifier is null)
            return;

        var history = GetOrCreateHistory(sessionId);
        var prompt = _compactionNotifier.GetWorkSummaryPrompt();

        // 检查是否已经有这个提示词，避免重复注入
        var alreadyInjected = history.Any(m =>
            m.Role == ChatRole.System &&
            m.Content != null &&
            m.Content.Contains(ContextWindowConstants.WorkSummaryPromptMarker));

        if (alreadyInjected)
            return;

        history.Add(new ChatMessage(ChatRole.System, prompt));

                _logger.LogInformation(
            "[ContextWindow] Injected agent work summary prompt session={Session}",
            sessionId);
    }

    /// <summary>
    /// 压缩前冲洗：用 Flash LLM 从当前会话中提取关键事实。
    /// 借鉴 Claude Code 的 pre-compaction flush 模式。
    /// 冲洗结果写入会话历史，供后续潜意识 LLM 转化为正式记忆。
    /// 失败不抛异常，只记录日志。
    /// </summary>
    private async Task<IReadOnlyList<string>> FlushMemoriesBeforeCompactionAsync(
        string sessionId,
        string workspaceId,
        string? agentId,
        string? agentTemplateId,
        string? agentWorkSummary,
        string compactionId,
        CancellationToken ct)
    {
        if (_preCompactionFlushService is null)
            return [];

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _logger.LogInformation(
                "[PreCompactFlush] Started session={Session} agent={AgentId}",
                sessionId, agentId);

            // 构建消息列表
            var messages = new List<ContextCompactionMessage>();
            if (_histories.TryGetValue(sessionId, out var history))
            {
                long seq = 0;
                foreach (var msg in history)
                {
                    if (!string.IsNullOrWhiteSpace(msg.Content)
                        && (msg.Role == ChatRole.User || msg.Role == ChatRole.Assistant))
                    {
                        messages.Add(new ContextCompactionMessage(
                            MessageId: $"flush-{seq}",
                            Sequence: seq++,
                            Role: msg.Role.ToString().ToLowerInvariant(),
                            Content: msg.Content));
                    }
                }
            }

            var request = new PreCompactionFlushRequest(
                workspaceId,
                sessionId,
                agentId,
                                messages,
                ContextWindowConstants.AutoCompactionReason)
            {
                AgentTemplateId = agentTemplateId,
                AgentWorkSummary = agentWorkSummary,
            };

            var result = await _preCompactionFlushService.FlushAsync(request, ct);

            sw.Stop();

            if (result.Success)
            {
                _logger.LogInformation(
                    "[PreCompactFlush] Succeeded session={Session} facts={Count} duration={DurationMs}ms",
                    sessionId, result.FactsExtracted, sw.ElapsedMilliseconds);

                // 将冲洗结果保存为系统消息，标记来源
                if (!string.IsNullOrWhiteSpace(result.FlushContent))
                {
                    var flushMessage = new ChatMessage(
                        ChatRole.System,
                        $"[PreCompactFlush compaction={compactionId}]\n{result.FlushContent}");
                    history?.Add(flushMessage);
                }

                return result.Facts ?? [];
            }
            else
            {
                _logger.LogInformation(
                    "[PreCompactFlush] No facts extracted session={Session} duration={DurationMs}ms",
                    sessionId, sw.ElapsedMilliseconds);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(
                ex,
                "[PreCompactFlush] Failed (non-blocking) session={Session}: {Message}",
                sessionId, ex.Message);
        }

        return [];
    }

    private static ChatRole ParseChatRole(string role)
    {
        var normalized = role.Trim().ToLowerInvariant();
        return normalized switch
        {
            "assistant" or "agent" => ChatRole.Assistant,
            "system" => ChatRole.System,
            "tool" => ChatRole.Tool,
            _ => ChatRole.User,
        };
    }

        private static TimeSpan NormalizeSessionTimeout(TimeSpan timeout) =>
        timeout > TimeSpan.Zero ? timeout : ContextWindowConstants.DefaultSessionTimeout;

    private static string TruncateForLog(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var normalized = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength] + "…";
    }
}
