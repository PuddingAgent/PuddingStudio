using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;

namespace PuddingRuntime.Services;

public sealed class ContextCompactionService : IContextCompactionService
{
    private const int RecentMessagesToKeep = 6;
    private const int MinCompactionInputMessages = 20;
    // 500 is a database page size, never a session-coverage limit.  A previous
    // implementation used it as Take(500), then marked messages outside the
    // summary input as compacted.
    private const int ActiveMessageLoadPageSize = 500;
    private const int MaxMessagesPerSummaryChunk = 80;
    private const int CanonicalTranscriptEstimateSampleSize = 500;
    private const int MaxHealthEstimateSampleSize = 2000;
    private const int DefaultMaxVerbatimMessageBytes = 16 * 1024;

    /// <summary>
    /// 容量未给出输出预算时，健康门禁使用的回退预留。这是**历史门禁行为**（保持不放宽硬保护），
    /// 不是用户配置的实际输出预算；快照经 <c>RequestedOutputBudgetTokens = null</c> +
    /// <c>EffectiveWindowSource = fallback_output_reserve</c> 如实区分（诊断 2026-10-07 §4.4）。
    /// </summary>
    private const int DefaultOutputReserveTokens = 2_048;
    private const string CompactionRequestedEventType = "context.compaction.requested";
    // A2 无收益抑制：候选窗口指纹版本号（算法演进时递增，旧指纹自然失效）。
    private const string CompactionCandidateFingerprintVersion = "v1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IDbContextFactory<MemoryDbContext> _dbFactory;
    private readonly IContextCompactionSummaryGenerator _summaryGenerator;
    private readonly ILogger<ContextCompactionService> _logger;
    private readonly IAgentContentSummaryService? _contentSummaryService;
    private readonly ITokenUsageEventRepository? _tokenUsageRepo;
    private readonly ICompactionChatMessageStore? _messageStore;
    private readonly SessionSummaryStore? _sessionSummaryStore;
    private readonly ContextUsageSnapshotStore? _contextUsageSnapshotStore;
    private readonly ContextCompactionOptions? _options;

    /// <summary>R2：前后台准入（可选）。仅用于**后台**压缩在提交前重验前台需求。</summary>
    private readonly PuddingRuntime.Services.Messaging.AgentExecutionAdmissionCoordinator? _admission;

    /// <summary>复核 P1：会话执行门（可选）。后台提交按 SessionExecutionGate → CompactionCoordinator 锁序。</summary>
    private readonly ISessionExecutionGate? _sessionExecutionGate;    private readonly IHookPublisher? _hookPublisher;
    private readonly PuddingDataPaths? _dataPaths;
    private readonly CompactionCoordinator _coordinator;
    private readonly ISessionCompactionEventEmitter? _compactionEventEmitter;

    public ContextCompactionService(
        IDbContextFactory<MemoryDbContext> dbFactory,
        IContextCompactionSummaryGenerator summaryGenerator,
        ILogger<ContextCompactionService> logger,
        IAgentContentSummaryService? contentSummaryService = null,
        ITokenUsageEventRepository? tokenUsageRepo = null,
        ICompactionChatMessageStore? messageStore = null,
        SessionSummaryStore? sessionSummaryStore = null,
        ContextUsageSnapshotStore? contextUsageSnapshotStore = null,
        ContextCompactionOptions? options = null,
        IHookPublisher? hookPublisher = null,
        PuddingDataPaths? dataPaths = null,
        CompactionCoordinator? compactionCoordinator = null,
        ISessionCompactionEventEmitter? compactionEventEmitter = null,
        // R2：前后台准入（与消息受理/维护调度共用同一实例）。仅用于**后台**压缩在提交前重验
        // 「是否已出现前台需求」——有需求就让位给下一条消息，绝不把可选维护变成阻塞。
        PuddingRuntime.Services.Messaging.AgentExecutionAdmissionCoordinator? admissionCoordinator = null,
        // 复核 P1（锁序）：后台压缩提交按规定锁序 **SessionExecutionGate → CompactionCoordinator**，
        // 锁内重验前台需求；前台执行者（Turn）持租约期间后台不得抢提交。
        ISessionExecutionGate? sessionExecutionGate = null)
    {
        _dbFactory = dbFactory;
        _summaryGenerator = summaryGenerator;
        _logger = logger;
        _contentSummaryService = contentSummaryService;
        _tokenUsageRepo = tokenUsageRepo;
        _messageStore = messageStore;
        _sessionSummaryStore = sessionSummaryStore;
        _contextUsageSnapshotStore = contextUsageSnapshotStore;
        _options = options;
        _hookPublisher = hookPublisher;
        _dataPaths = dataPaths;
        _coordinator = compactionCoordinator ?? new CompactionCoordinator();
        _compactionEventEmitter = compactionEventEmitter;
        _admission = admissionCoordinator;
        _sessionExecutionGate = sessionExecutionGate;
    }

    // Only protects admission and immutable status snapshots. Never hold across database or model I/O.
    private readonly object _activityLock = new();
    private readonly Dictionary<string, ActiveCompactionSnapshot> _activeCompactions = new();
    private readonly Dictionary<string, ActiveCompactionSnapshot> _preparedCompactions = new();

    public bool IsCompactionRunning(string sessionId) => GetActiveCompaction(sessionId) is not null;
    public ActiveCompactionSnapshot? GetActiveCompaction(string sessionId)
    {
        lock (_activityLock)
        {
            var candidate = _preparedCompactions.GetValueOrDefault(sessionId);
            // Hard input protection has priority over optional work.
            return candidate is { Background: false } ? candidate : _activeCompactions.GetValueOrDefault(sessionId) ?? candidate;
        }
    }

    public bool TryBeginPreparedCompaction(string sessionId, string compactionId, bool background)
    {
        lock (_activityLock)
        {
            if (background && _activeCompactions.ContainsKey(sessionId)) return false;
            return _preparedCompactions.TryAdd(sessionId, new(compactionId, DateTimeOffset.UtcNow,
                background ? "preparing" : "waiting", background));
        }
    }

    public void ReportPreparedProgress(string sessionId, string compactionId, int completed, int total, bool merging)
    {
        lock (_activityLock)
        {
            if (_preparedCompactions.TryGetValue(sessionId, out var current) && current.CompactionId == compactionId)
                _preparedCompactions[sessionId] = current with { CompletedParts = completed, TotalParts = total, Merging = merging };
        }
    }

    public void UpdatePreparedCompaction(string sessionId, string compactionId, string stage, bool background)
    {
        lock (_activityLock)
        {
            if (!_preparedCompactions.TryGetValue(sessionId, out var current) || current.CompactionId != compactionId) return;
            // A late wait notification must not move a ready candidate backwards.
            if (stage == "waiting" && current.Stage is "prepared" or "applying") return;
            _preparedCompactions[sessionId] = current with { Stage = stage, Background = background, Merging = false };
        }
    }

    public void EndPreparedCompaction(string sessionId, string compactionId)
    {
        lock (_activityLock)
        {
            if (_preparedCompactions.TryGetValue(sessionId, out var current) && current.CompactionId == compactionId)
                _preparedCompactions.Remove(sessionId);
        }
    }

    private bool CanStartSummary(ContextCompactionRequest request)
    {
        // A parked, already prepared candidate is idle until the next turn. Do not lock
        // users out of a manual session switch while waiting for that turn.
        return !_activeCompactions.ContainsKey(request.SessionId) &&
            (!_preparedCompactions.TryGetValue(request.SessionId, out var candidate) ||
                (candidate.Stage == "prepared" && request.Mode == ContextCompactionMode.Manual));
    }

    public async Task<ContextHealthSnapshot> GetHealthAsync(
        string sessionId,
        CancellationToken ct = default,
        int? contextWindowTokens = null,
        int? maxOutputTokens = null,
        int? maxInputTokens = null,
        int toolCount = 0)
    {
        if (contextWindowTokens is not > 0)
            throw new InvalidOperationException(
                $"Context window tokens were not resolved for session '{sessionId}'.");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var usage = await ResolveCurrentContextUsageAsync(db, sessionId, ct);

        // F1 尾款：主调用的实测槽位（与「当前准备请求」的预算估算分开）。
        MeasuredRequestUsage? measuredMain = null;
        _contextUsageSnapshotStore?.TryGetLastMeasuredRequest(sessionId, out measuredMain);

        var threshold = _options?.AutoCompactionThreshold is > 0 and <= 1
            ? _options.AutoCompactionThreshold
            : ContextCompactionDefaults.TriggerRatio;
                // 预留输出必须等于「本轮真实申请的输出上限」（LlmReplyBudget.PerTurnOutputCapTokens 收敛），
        // 而不是资源池登记的模型最大输出能力：执行路径（Buffered/Streaming）已按此口径预留，
        // 健康口径若仍用登记值（deepseek-flash 393,216）就会同一次请求出现两套水位 ——
        // 面板会报 605.8K 有效输入，而实际按 935.0K 判定压缩。
        var reservedOutputTokens = LlmReplyBudget.ResolveRequestTokens(maxOutputTokens);
        var snapshot = new ContextHealthEvaluator().Evaluate(
            sessionId,
            usage.UsedTokens,
            contextWindowTokens: contextWindowTokens.Value,
            maxOutputTokens: reservedOutputTokens ?? DefaultOutputReserveTokens,
            // 方案 §2.5：健康口径与出站硬门禁共享同一冻结参数。此前健康口径不含安全余量，
            // 而 LlmRequestBudgetGuard 含 DefaultSafetyBufferTokens(1,024)，于是同一次请求会
            // 出现「有效输入约 606,784 / 日志硬上限 605,760」两个数（诊断 §4.4）。这里统一。
            safetyBufferTokens: LlmRequestBudgetGuard.DefaultSafetyBufferTokens,
            maxInputTokens: maxInputTokens,
            compactionThreshold: threshold,
            // 回退值只为保持既有门禁行为，它不是容量给出的预算 ⇒ 如实报告为 null，
            // 让 EffectiveWindowSource 落到 fallback_output_reserve 而不是谎称「预留输出」。
            requestedOutputBudgetTokens: reservedOutputTokens,
            outputBudgetIsFallback: reservedOutputTokens is not > 0);

        return snapshot with
        {
            UsageSource = usage.Source,
            UsageConfidence = usage.Confidence,
            UsageRecordedAtUtc = usage.RecordedAt == default ? null : usage.RecordedAt.ToString("O"),
            MessageTokens = usage.MessageTokens,
            ToolDefinitionTokens = usage.ToolDefinitionTokens,
            SystemMessageTokens = usage.SystemMessageTokens,
            HistoryMessageTokens = usage.HistoryMessageTokens,
            SystemPromptTokens = usage.SystemPromptTokens,
            CompactionSummaryTokens = usage.CompactionSummaryTokens,
            ConversationTokens = usage.ConversationTokens,
            ToolResultTokens = usage.ToolResultTokens,
            ReasoningTokens = usage.ReasoningTokens,
            MessageCount = usage.MessageCount,
            ToolCount = usage.ToolCount,
            // R1：准备槽位不再被 Provider usage 改写，因此 Provider 报数一律取自**实测槽位**
            // （已按 invocation/attempt 配对）。这样「Provider 输入」与「当前预算估算」两个口径
            // 各自有独立来源，不会随到达顺序互相覆盖。
            ProviderPromptTokens = measuredMain?.ProviderPromptTokens ?? usage.ProviderPromptTokens,
            ProviderCompletionTokens = measuredMain?.ProviderCompletionTokens ?? usage.ProviderCompletionTokens,
            ProviderTotalTokens = measuredMain?.ProviderTotalTokens ?? usage.ProviderTotalTokens,
            // F1 尾款：**上一次主请求的 Provider 实测输入**单独成一组事实，与上面的
            // UsedTokens/UsageSource（可能是「当前准备好但还没发出去的请求」的预算估算）并排展示。
            // 诊断 §4.1 的问题就是两者共用一个数值槽位、随来源切换而跳变（463.8K ↔ 164.7K）。
            // 只取主调用槽位：压缩/审批等辅助调用不得污染这个口径（它们有自己的槽位）。
            LastMeasuredPromptTokens = measuredMain?.ProviderPromptTokens,
            LastMeasuredRawEstimatedTokens = measuredMain?.RawEstimatedTokens,
            LastMeasuredInvocationId = measuredMain?.InvocationId,
            LastMeasuredAtUtc = measuredMain?.RecordedAtUtc.ToString("O"),
            // 与 LastMeasured* 同源：只有「给那次实测定价的 modelId」才能和实测输入对齐着看。
            // 拿当前会话的 ModelId 会掩盖「上一笔用的是别的模型」这种情况（辅助调用、路由切换）。
            ModelId = measuredMain?.ModelId ?? usage.ModelId,
        };
    }

    private async Task<ContextUsageSnapshot> ResolveCurrentContextUsageAsync(
        MemoryDbContext db,
        string sessionId,
        CancellationToken ct)
    {
        ContextUsageSnapshot? snapshot = null;
        if (_contextUsageSnapshotStore is not null)
            _contextUsageSnapshotStore.TryGet(sessionId, out snapshot);

        // A successful checkpoint changes the context generation. Usage measured before
        // it cannot describe the retained history, including after a process restart.
        // Reuse the durable coverage manifest rather than another in-memory cooldown.
        var checkpointAt = await db.CompactionCoverageManifests.AsNoTracking()
            .Where(m => m.SessionId == sessionId && m.FinalSummaryId != null)
            .OrderByDescending(m => m.TargetGeneration)
            .Select(m => (long?)m.CreatedAtUtc)
            .FirstOrDefaultAsync(ct);
        bool IsCurrent(ContextUsageSnapshot? candidate) => candidate is not null
            && (checkpointAt is null || candidate.RecordedAt.ToUnixTimeMilliseconds() > checkpointAt);

        // A freshly assembled request already reflects pruning/new input. Do not replace
        // it with the previous request's database usage, even when that usage is larger.
        if (IsCurrent(snapshot))
            return snapshot!;

        // MessageCount 必须如实回填：前端据它判定「会话尚未开始」（messageCount==0）。
        // 回退源此前不填该字段（默认 0），会把「有历史但走了回退」误报成「未开始」。
        var latestUsage = await TryGetLatestProviderUsageAsync(
            sessionId,
            await CountActiveMessagesAsync(db, sessionId, ct),
            ct);
        if (IsCurrent(latestUsage))
            return latestUsage!;

        var active = await EstimateActiveTokensAsync(db, sessionId, ct);
        if (active.Tokens > 0)
        {
            return new ContextUsageSnapshot
            {
                SessionId = sessionId,
                RecordedAt = DateTimeOffset.UtcNow,
                UsedTokens = active.Tokens,
                MessageTokens = active.Tokens,
                HistoryMessageTokens = active.Tokens,
                MessageCount = active.MessageCount,
                Source = "active_session_messages",
                Confidence = "estimated",
            };
        }

        var transcriptEstimate = await TryEstimateCanonicalTranscriptAsync(sessionId, ct);
        if (transcriptEstimate is not null)
            return transcriptEstimate;

        return new ContextUsageSnapshot
        {
            SessionId = sessionId,
            RecordedAt = DateTimeOffset.UtcNow,
            UsedTokens = 0,
            MessageTokens = 0,
            HistoryMessageTokens = 0,
            Source = "active_session_messages",
            Confidence = "estimated",
        };
    }

    private async Task<ContextUsageSnapshot?> TryEstimateCanonicalTranscriptAsync(
        string sessionId,
        CancellationToken ct)
    {
        if (_messageStore is null)
            return null;

        try
        {
            var messages = await _messageStore.GetRecentForSessionAsync(
                sessionId,
                CanonicalTranscriptEstimateSampleSize,
                ct);
            if (messages.Count == 0)
                return null;

            var estimatedTokens = Math.Max(
                1,
                messages.Sum(message => ContextUsageSnapshotStore.CountTokens(message.Content)));
            return new ContextUsageSnapshot
            {
                SessionId = sessionId,
                RecordedAt = DateTimeOffset.UtcNow,
                UsedTokens = estimatedTokens,
                MessageTokens = estimatedTokens,
                HistoryMessageTokens = estimatedTokens,
                MessageCount = messages.Count,
                Source = "canonical_chat_transcript",
                Confidence = "estimated",
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[ContextCompaction] Failed to estimate canonical transcript session={SessionId}",
                sessionId);
            return null;
        }
    }

    private async Task<ContextUsageSnapshot?> TryGetLatestProviderUsageAsync(
        string sessionId,
        int messageCount,
        CancellationToken ct)
    {
        if (_tokenUsageRepo is null)
            return null;

        try
        {
            var latest = await _tokenUsageRepo.GetLatestStatsAsync(sessionId, ct);

            if (latest is null)
                return null;

            // 上下文占用按 prompt 计：TotalTokens 含 completion（输出），拿它当「已使用」
            // 等于把输出算进输入窗口，百分比会明显虚高（实测可差数倍）。
            var usedTokens = latest.PromptTokens > 0
                ? latest.PromptTokens
                : latest.TotalTokens;

            // 分层明细回退：分层六桶只在请求组装点算得出（内存态快照），进程重启即失。
            // 它们随 usage 一并落账，这里读回，使面板在重启后仍能画出分段彩色条。
            var layers = await TryGetFullLayerBreakdownAsync(sessionId, ct);
            return new ContextUsageSnapshot
            {
                SessionId = sessionId,
                RecordedAt = latest.OccurredAtUtc,
                UsedTokens = usedTokens > int.MaxValue ? int.MaxValue : (int)Math.Max(0, usedTokens),
                MessageCount = messageCount,
                MessageTokens = layers?.MessageTokens ?? 0,
                ToolDefinitionTokens = layers?.ToolDefinitionTokens ?? 0,
                SystemMessageTokens = layers?.SystemMessageTokens ?? 0,
                HistoryMessageTokens = layers?.HistoryMessageTokens ?? 0,
                SystemPromptTokens = layers?.SystemPromptTokens ?? 0,
                CompactionSummaryTokens = layers?.CompactionSummaryTokens ?? 0,
                ConversationTokens = layers?.ConversationTokens ?? 0,
                ToolResultTokens = layers?.ToolResultTokens ?? 0,
                ReasoningTokens = layers?.ReasoningTokens ?? 0,
                // 总量仍是 provider 报数（可直接采信）；分层比例来自落账的测量值，
                // 前端据此在面板上注明分层的口径。
                Source = layers is null ? "provider_usage_db" : "provider_usage_db_layers",
                Confidence = "provider_reported",
                ProviderPromptTokens = latest.PromptTokens > int.MaxValue ? int.MaxValue : (int?)latest.PromptTokens,
                ProviderCompletionTokens = latest.CompletionTokens > int.MaxValue ? int.MaxValue : (int?)latest.CompletionTokens,
                ProviderTotalTokens = latest.TotalTokens > int.MaxValue ? int.MaxValue : (int?)latest.TotalTokens,
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[ContextCompaction] Failed to load latest prompt tokens session={SessionId}; falling back to local estimate",
                sessionId);
            return null;
        }
    }

    /// <summary>
    /// 仅当账本行携带**完整**的新五桶时才返回分层明细。
    ///
    /// 旧行（本改动前的写入路径）只持久化了旧四字段，用它渲染会漏桶：
    /// 例如「对话消息 0%」而会话显然有消息 —— 这正是用户投诉过的「显示错误的信息」。
    /// 因此按 fail-safe 返回 null，由前端回落单色条并给出不可用说明。
    /// </summary>
    private async Task<SessionTokenDiagnostics?> TryGetFullLayerBreakdownAsync(
        string sessionId,
        CancellationToken ct)
    {
        if (_tokenUsageRepo is null)
            return null;

        try
        {
            var diagnostics = await _tokenUsageRepo.GetLatestLayerDiagnosticsAsync(sessionId, ct);
            if (diagnostics is null)
                return null;

            var complete = diagnostics.SystemPromptTokens is not null
                && diagnostics.CompactionSummaryTokens is not null
                && diagnostics.ConversationTokens is not null
                && diagnostics.ToolResultTokens is not null
                && diagnostics.ReasoningTokens is not null;
            return complete ? diagnostics : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[ContextCompaction] Failed to load layer diagnostics session={SessionId}",
                sessionId);
            return null;
        }
    }

    /// <summary>
    /// 跨度回退解析用的行键：角色 + 正文。
    /// <para>
    /// 角色必须**规范化成与内存侧同一个 token**，否则两侧永远匹配不上：库里的 Role 是字符串
    /// （`user` / `agent` / `system` / `tool`），而调用方给的是 <c>ChatRole</c> 枚举名
    /// （`User` / `Assistant` / …）。这里的映射与 <c>ContextWindowManager.ParseChatRole</c>
    /// **保持同一套语义**（`agent` 等价于 `assistant`；未知角色按 user 处理），
    /// 改成枚举名作为规范 token。
    /// </para>
    /// </summary>
    private static string ActiveRowKey(MessageEntity row)
        => $"{(row.ContentType == ContextWindowConstants.CompactSummaryContentType ? nameof(ChatRole.Assistant) : CanonicalRoleToken(row.Role))}\u001f{row.Content ?? string.Empty}";

    private static string CanonicalRoleToken(string? dbRole)
        => (dbRole ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "assistant" or "agent" => nameof(ChatRole.Assistant),
            "system" => nameof(ChatRole.System),
            "tool" => nameof(ChatRole.Tool),
            _ => nameof(ChatRole.User),
        };

    private static bool IsToolProtocol(ChatMessage message)
        => message.Role == ChatRole.Tool || message.ToolCalls is { Count: > 0 };

    private static IReadOnlyList<MessageEntity>[] MatchWarmPrefixSources(
        IReadOnlyList<WarmPrefixSourceMessage> sources, IReadOnlyList<MessageEntity> sessionRows)
    {
        var byId = sessionRows.ToDictionary(row => row.MessageId, StringComparer.Ordinal);
        var active = sessionRows.Where(row => row.CompactedBy == null).ToArray();
        var byText = active.GroupBy(ActiveRowKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var transcript = active.Where(row => row.Source == "chat_transcript").OrderBy(row => row.Sequence).ToArray();
        var byIngress = transcript.ToLookup(row =>
            (CanonicalRoleToken(row.Role), CanonicalChatTranscriptSynchronizer.ReadCanonicalIdentity(row).MessageId));
        var matches = new IReadOnlyList<MessageEntity>[sources.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            var message = source.Message;
            if (!string.IsNullOrWhiteSpace(source.DurableMessageId))
                matches[i] = byId.TryGetValue(source.DurableMessageId, out var exact) ? [exact] : [];
            else if (IsToolProtocol(message))
                matches[i] = [];
            else if (!string.IsNullOrWhiteSpace(message.SourceMessageId))
                matches[i] = byIngress[(message.Role.ToString(), message.SourceMessageId)].ToArray();
            else if (message.Role == ChatRole.User && !string.IsNullOrWhiteSpace(message.SourceContentHash))
                matches[i] = active.Where(row => CanonicalRoleToken(row.Role) == nameof(ChatRole.User)
                    && HistoryPrefixReconciler.ComputeSourceHash(row.Content, ContentPartsEnvelope.Decode(row.AttachmentsJson))
                        == message.SourceContentHash).ToArray();
            else
            {
                var candidates = byText.GetValueOrDefault($"{message.Role}\u001f{message.Content ?? string.Empty}") ?? [];
                matches[i] = message.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(message.SourceTurnId)
                    ? candidates.Where(row => CanonicalChatTranscriptSynchronizer.ReadCanonicalIdentity(row).TurnId
                        == message.SourceTurnId).ToArray()
                    : candidates;
            }
        }

        // Older warm replies lack turn provenance. Match a complete user/reply/user triple on
        // both timelines. Native tool frames have no transcript row and are archived separately.
        var projected = Enumerable.Range(0, sources.Count).Where(i => !IsToolProtocol(sources[i].Message)).ToArray();
        var positions = transcript.Select((row, pos) => (row.MessageId, pos)).ToDictionary(x => x.MessageId, x => x.pos);
        for (var i = 1; i + 1 < projected.Length; i++)
        {
            var index = projected[i];
            var reply = sources[index].Message;
            if (matches[index].Count < 2 || reply.Role != ChatRole.Assistant || reply.IsContextSummary
                || !string.IsNullOrEmpty(reply.SourceTurnId) || !string.IsNullOrEmpty(reply.SourceMessageId))
                continue;

            var left = InputPosition(projected[i - 1]);
            var right = InputPosition(projected[i + 1]);
            if (left < 0 || right != left + 2)
                continue;
            var middle = transcript[left + 1];
            // A gap can hide an already covered turn. In that case the neighbors do not prove identity.
            if (middle.Sequence - transcript[left].Sequence == 1 && transcript[right].Sequence - middle.Sequence == 1
                && (left == 0 || transcript[left - 1].Sequence < transcript[left].Sequence)
                && (right + 1 == transcript.Length || transcript[right].Sequence < transcript[right + 1].Sequence)
                && transcript[left].BranchType == middle.BranchType && middle.BranchType == transcript[right].BranchType
                && matches[index].Contains(middle))
                matches[index] = [middle];
        }
        return matches;

        int InputPosition(int i)
        {
            var source = sources[i];
            if (source.Message.Role != ChatRole.User || matches[i].Count != 1
                || (string.IsNullOrWhiteSpace(source.DurableMessageId) && string.IsNullOrWhiteSpace(source.Message.SourceMessageId)))
                return -1;
            var row = matches[i][0];
            return CanonicalRoleToken(row.Role) == nameof(ChatRole.User) && positions.TryGetValue(row.MessageId, out var pos)
                ? pos : -1;
        }
    }

    /// <summary>
    /// F2：把 warm-prefix checkpoint 落库。**不取锁**（调用方已持压缩提交单飞租约，再取会自死锁），
    /// **不调用模型**（候选与摘要由调用方产出），只做「同一事务写入」。
    /// </summary>
    public async Task<WarmPrefixCheckpointCommitResult> CommitWarmPrefixCheckpointAsync(
        WarmPrefixCheckpointCommitRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Summary);

        var coveredIds = request.CoveredMessageIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var sources = request.SourceMessages ?? [];
        if (coveredIds.Length == 0 && sources.Count == 0)
            return new WarmPrefixCheckpointCommitResult(
                WarmPrefixCheckpointCommitStatus.CoveredMessagesNotFound,
                ProblemMessageIds: []);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var session = await db.Sessions.FirstOrDefaultAsync(s => s.SessionId == request.SessionId, ct);
        if (session is null)
            return new WarmPrefixCheckpointCommitResult(WarmPrefixCheckpointCommitStatus.SessionNotFound);

        // 代际 CAS（D5）：候选冻结时的代际与当前不一致 ⇒ 一律不写。
        if (session.CompactionGeneration != request.ExpectedSourceGeneration)
            return new WarmPrefixCheckpointCommitResult(
                WarmPrefixCheckpointCommitStatus.GenerationMismatch,
                TargetGeneration: session.CompactionGeneration);

        var archives = new List<MessageEntity>();
        if (sources.Count > 0)
        {
            var sourceIds = sources.Select(s => s.DurableMessageId).Where(id => id != null).ToArray();
            var sessionRows = await db.Messages.AsNoTracking()
                .Where(m => m.SessionId == request.SessionId && (m.CompactedBy == null || sourceIds.Contains(m.MessageId)))
                .ToListAsync(ct);
            var sourceMatches = MatchWarmPrefixSources(sources, sessionRows);
            var resolved = new List<string>(sources.Count);
            var problems = new List<string>();
            var sequence = await db.Messages.Where(m => m.SessionId == request.SessionId)
                .MaxAsync(m => (long?)m.Sequence, ct) ?? 0;
            for (var index = 0; index < sources.Count; index++)
            {
                var source = sources[index];
                var message = source.Message;
                var matches = sourceMatches[index];
                if (matches.Count == 0 && !string.IsNullOrWhiteSpace(source.DurableMessageId))
                {
                    problems.Add($"source[{index}]:{message.Role}:missing_id");
                    continue;
                }
                if (matches.Count > 1)
                {
                    problems.Add($"source[{index}]:{message.Role}:ambiguous:{matches.Count}");
                    continue;
                }
                var matched = matches.SingleOrDefault();
                if (matched is not null)
                {
                    if (resolved.Contains(matched.MessageId, StringComparer.Ordinal))
                    {
                        problems.Add($"source[{index}]:{message.Role}:duplicate_id");
                        continue;
                    }
                    resolved.Add(matched.MessageId);
                }
                // Preserve exact runtime evidence missing from the canonical projection,
                // including empty tool calls, reasoning, continuation and typed parts.
                // Archive rows become covered in the SAME transaction as the checkpoint.
                if (matched is null || IsToolProtocol(message) || message.ReasoningContent is not null
                    || message.ContinuationState is not null || message.Content != matched.Content)
                {
                    var snapshot = JsonSerializer.Serialize(message, JsonOptions);
                    archives.Add(new MessageEntity
                    {
                        MessageId = Guid.NewGuid().ToString("N"), SessionId = request.SessionId,
                        Sequence = ++sequence, Role = message.Role.ToString().ToLowerInvariant(),
                        ContentType = "warm_prefix_source", Content = snapshot,
                        // LlmContentPart is polymorphic; its canonical envelope preserves
                        // image artifact IDs/details that plain base-type JSON omits.
                        AttachmentsJson = message.ContentParts is { Count: > 0 }
                            ? ContentPartsEnvelope.Encode(message.ContentParts) : null,
                        Source = "warm_prefix_checkpoint", CanonicalContentHash = CompositionSnapshot.Sha256Hex(snapshot),
                        Metadata = JsonSerializer.Serialize(new { request.CompactionId, sourceIndex = index,
                            sourceMessageId = message.SourceMessageId, sourceTurnId = message.SourceTurnId,
                            canonicalMessageId = matched?.MessageId }, JsonOptions),
                    });
                }
            }
            if (problems.Count > 0)
                return new WarmPrefixCheckpointCommitResult(
                    WarmPrefixCheckpointCommitStatus.CoveredMessagesNotFound,
                    ProblemMessageIds: problems);
            coveredIds = resolved.ToArray();
        }

        if (coveredIds.Length == 0 && archives.Count == 0)
            return new WarmPrefixCheckpointCommitResult(
                WarmPrefixCheckpointCommitStatus.CoveredMessagesNotFound,
                ProblemMessageIds: []);

        var rows = await db.Messages
            .Where(m => m.SessionId == request.SessionId && coveredIds.Contains(m.MessageId))
            .ToListAsync(ct);
        var foundIds = rows.Select(r => r.MessageId).ToHashSet(StringComparer.Ordinal);
        var missing = coveredIds.Where(id => !foundIds.Contains(id)).ToArray();
        if (missing.Length > 0)
        {
            // 绝不能只标注「找得到的那部分」：那会让跨度与摘要脱节，等于静默隐藏/重复内容。
            return new WarmPrefixCheckpointCommitResult(
                WarmPrefixCheckpointCommitStatus.CoveredMessagesNotFound,
                ProblemMessageIds: missing);
        }

        var alreadyCovered = rows.Where(r => !string.IsNullOrEmpty(r.CompactedBy))
            .Select(r => r.MessageId)
            .ToArray();
        if (alreadyCovered.Length > 0)
            return new WarmPrefixCheckpointCommitResult(
                WarmPrefixCheckpointCommitStatus.AlreadyCovered,
                ProblemMessageIds: alreadyCovered);

        // Manifest IDs and hashes must share ordering, independent of DB query order.
        rows = coveredIds.Select(id => rows.Single(row => row.MessageId == id)).Concat(archives).ToList();
        coveredIds = rows.Select(row => row.MessageId).ToArray();
        var sourceGeneration = session.CompactionGeneration;
        var targetGeneration = sourceGeneration + 1;
        var summaryMessageId = Guid.NewGuid().ToString("N");
        var summaryHash = CompositionSnapshot.Sha256Hex(request.Summary);
        var summarySequence = (await db.Messages
            .Where(m => m.SessionId == request.SessionId)
            .MaxAsync(m => (long?)m.Sequence, ct) ?? 0L) + archives.Count + 1;

        var summaryMessage = new MessageEntity
        {
            MessageId = summaryMessageId,
            SessionId = request.SessionId,
            Sequence = summarySequence,
            Role = "system",
            ContentType = ContextWindowConstants.CompactSummaryContentType,
            Content = request.Summary,
            CanonicalContentHash = summaryHash,
            Source = "warm_prefix_checkpoint",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Metadata = JsonSerializer.Serialize(new
            {
                compactionId = request.CompactionId,
                mode = "WarmPrefix",
                reason = request.Reason,
                coveredMessageCount = rows.Count,
                messagesBefore = request.MessagesBefore,
                messagesAfter = request.MessagesAfter,
                tokensBefore = request.TokensBefore,
                measuredTokensAfter = request.MeasuredTokensAfter,
                coverageComplete = true,
                sourceGeneration,
                targetGeneration,
            }, JsonOptions),
        };

        var manifestEntity = new CompactionCoverageManifestEntity
        {
            CompactionId = request.CompactionId,
            SessionId = request.SessionId,
            SourceGeneration = sourceGeneration,
            TargetGeneration = targetGeneration,
            SourceMessageIds = JsonSerializer.Serialize(coveredIds, JsonOptions),
            SourceHashes = JsonSerializer.Serialize(
                rows.Select(r => r.CanonicalContentHash ?? CompositionSnapshot.Sha256Hex(r.Content ?? string.Empty)).ToArray(),
                JsonOptions),
            CoveredCount = rows.Count,
            OmittedCount = 0,
            DuplicateCount = coveredIds.Length - rows.Count,
            RawUtf8BytesBefore = rows.Sum(r => Utf8ByteCount(r.Content ?? string.Empty)),
            RawUtf8BytesAfter = Utf8ByteCount(request.Summary),
            TokensBefore = request.TokensBefore,
            TokensAfter = request.MeasuredTokensAfter,
            FinalSummaryId = summaryMessageId,
            FinalSummaryHash = summaryHash,
            Generator = "warm_prefix_checkpoint",
            Degraded = false,
            FailureReason = null,
            CreatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        // ── R2/R3：**唯一提交原语** ──
        // warm-prefix/hard-protection 与普通压缩共用同一段「先持久化 + 真实 CAS」写入：
        // 事务内先插摘要行与覆盖清单（覆盖标注的外键指向摘要行），再条件推进代次与逐行覆盖标注，
        // 任一受影响行数不为 1 即整体回滚。调用方只有在拿到 Committed 之后才允许改内存。
        var commitResult = await WriteCheckpointAtomicallyAsync(
            db,
            request.SessionId,
            request.CompactionId,
            request.ExpectedSourceGeneration,
            targetGeneration,
            summaryMessage,
            manifestEntity,
            rows,
            ct,
            archiveRows: archives);
        if (commitResult.Status != WarmPrefixCheckpointCommitStatus.Committed)
            return commitResult;

        // 不调用 InvalidateHistory：调用方（warm-prefix）的内存历史已经是压缩后的版本，
        // 失效会强制从 DB 重水合并丢掉本次延迟收益；DB 与内存此时是一致的。
        _logger.LogInformation(
            "[ContextCompaction] Warm-prefix checkpoint committed session={Session} compactionId={CompactionId} summaryId={SummaryId} covered={Covered} generation={Source}->{Target}",
            request.SessionId,
            request.CompactionId,
            summaryMessageId,
            rows.Count,
            sourceGeneration,
            targetGeneration);

        return commitResult with { ArchivedMessageCount = archives.Count };
    }

    /// <summary>
    /// **唯一提交原语**（R2 §2 / R3）：普通压缩与 warm-prefix/hard-protection 都走这里。
    /// <para>
    /// 一个显式事务内：① 先插入摘要行与覆盖清单（覆盖标注的外键指向摘要行，必须先存在）；
    /// ② **条件更新**代次（<c>WHERE CompactionGeneration = expected</c>，受影响行数必须为 1）；
    /// ③ **逐行条件更新**覆盖标注（<c>WHERE CompactedBy IS NULL</c>，每行受影响行数必须为 1）；
    /// ④ 提交。任一条件不满足即整体回滚 —— 绝不出现「写了一半」的历史。
    /// </para>
    /// <para>
    /// 覆盖行必须**不**由 EF 跟踪修改（本原语用原始 SQL 打标），否则跟踪实体会把陈旧值写回去。
    /// </para>
    /// </summary>
    private async Task<WarmPrefixCheckpointCommitResult> WriteCheckpointAtomicallyAsync(
        MemoryDbContext db,
        string sessionId,
        string compactionId,
        int expectedGeneration,
        int targetGeneration,
        MessageEntity summaryMessage,
        CompactionCoverageManifestEntity manifestEntity,
        IReadOnlyList<MessageEntity> rows,
        CancellationToken ct,
        /// <summary>
        /// 冻结的候选行版本期望（顺序与 <paramref name="rows"/> 对应）。给出时，覆盖标注的
        /// 条件更新会额外要求 **顺序 + 角色 + 正文 hash** 未变 —— 把版本条件纳入事务内 CAS，
        /// 而不只是「未覆盖」。为 null 时保持原语义（warm-prefix 的身份 CAS 在应用边界完成）。
        /// </summary>
        IReadOnlyList<FrozenCoverageRow>? expectedRows = null,
        IReadOnlyList<MessageEntity>? archiveRows = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        if (archiveRows is { Count: > 0 })
            db.Messages.AddRange(archiveRows);

        db.Messages.Add(summaryMessage);
        db.CompactionCoverageManifests.Add(manifestEntity);
        await db.SaveChangesAsync(ct);

        var advancedRows = await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE Sessions SET CompactionGeneration = {targetGeneration}
             WHERE SessionId = {sessionId} AND CompactionGeneration = {expectedGeneration}
             """,
            ct);
        if (advancedRows != 1)
        {
            await transaction.RollbackAsync(ct);
            var currentGeneration = await db.Sessions
                .AsNoTracking()
                .Where(s => s.SessionId == sessionId)
                .Select(s => s.CompactionGeneration)
                .FirstOrDefaultAsync(ct);
            _logger.LogWarning(
                "[ContextCompaction] Checkpoint commit lost generation CAS session={Session} compactionId={CompactionId} expected={Expected} current={Current}",
                sessionId,
                compactionId,
                expectedGeneration,
                currentGeneration);
            return new WarmPrefixCheckpointCommitResult(
                WarmPrefixCheckpointCommitStatus.GenerationMismatch,
                TargetGeneration: currentGeneration);
        }

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var fallbackHash = row.CanonicalContentHash ?? CompositionSnapshot.Sha256Hex(row.Content ?? string.Empty);
            var expected = expectedRows is not null && index < expectedRows.Count ? expectedRows[index] : null;

            // 版本条件（给出期望时）：顺序 + 角色 + 正文 hash 必须与冻结值一致。
            // 正文 hash 用 SQLite 侧 sha256 不现实，因此把冻结 hash 与「读库重算」分开：
            // 这里比较 Sequence/Role（廉价、可入 WHERE），正文一致性由上层的读库重算把关 +
            // 下方 `Content` 全等条件兜底（Content 为 NULL 时用 IS NULL 语义处理）。
            var markedRows = expected is null
                ? await db.Database.ExecuteSqlAsync(
                    $"""
                     UPDATE Messages SET CompactedBy = {summaryMessage.MessageId},
                         CanonicalContentHash = COALESCE(CanonicalContentHash, {fallbackHash})
                     WHERE MessageId = {row.MessageId} AND SessionId = {sessionId} AND CompactedBy IS NULL
                     """,
                    ct)
                : await db.Database.ExecuteSqlAsync(
                    $"""
                     UPDATE Messages SET CompactedBy = {summaryMessage.MessageId},
                         CanonicalContentHash = COALESCE(CanonicalContentHash, {fallbackHash})
                     WHERE MessageId = {row.MessageId} AND SessionId = {sessionId} AND CompactedBy IS NULL
                         AND Sequence = {expected.Sequence} AND Role = {expected.Role}
                         AND Content IS NOT NULL AND Content = {row.Content}
                     """,
                    ct);

            if (markedRows != 1)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogWarning(
                    "[ContextCompaction] Checkpoint commit lost coverage CAS session={Session} compactionId={CompactionId} messageId={MessageId} versionChecked={VersionChecked}",
                    sessionId,
                    compactionId,
                    row.MessageId,
                    expected is not null);
                return new WarmPrefixCheckpointCommitResult(
                    WarmPrefixCheckpointCommitStatus.AlreadyCovered,
                    ProblemMessageIds: [row.MessageId]);
            }
        }

        await transaction.CommitAsync(ct);
        return new WarmPrefixCheckpointCommitResult(
            WarmPrefixCheckpointCommitStatus.Committed,
            summaryMessage.MessageId,
            targetGeneration,
            rows.Count);
    }

    public async Task<ContextCompactionResult> CompactAsync(
        ContextCompactionRequest request,
        CancellationToken ct = default)
    {
        if (request.Level != ContextCompactionLevel.Full)
            throw new NotSupportedException($"Context compaction level '{request.Level}' is not implemented yet.");

        // compactionId 前置生成：供 requested 前置事件与后续阶段复用。
        var compactionId = string.IsNullOrWhiteSpace(request.CompactionId)
            ? Guid.NewGuid().ToString("N")
            : request.CompactionId.Trim();

        // 前置事件（仅可观测性）：在锁外、冷却检查前记录一次 compaction 请求进入，
        // 使工具/自动/API 三触发源都能在压缩真正开始（started）前被观测到。fire-and-forget，不改变同步语义。
        EmitCompactionRequestedEvent(request, compactionId);

        // per-session 单飞锁：一处拦截工具/自动/API 三触发源，保证同一 session 压缩互斥执行。
        // 锁内禁止获取执行锁（ChatExecutionWorker._sessionLocks）、禁止等待消息 dispatch（见 CompactionCoordinator 注释）。
        await using var lease = await _coordinator.AcquireAsync(request.SessionId, ct);

        ContextCompactionResult AlreadyRunning() => new(request.SessionId, string.Empty, request.Mode,
            request.Level, 0, 0, 0, string.Empty, string.Empty, [], Outcome: ContextCompactionOutcome.SkippedInProgress);
        lock (_activityLock)
            if (!CanStartSummary(request)) return AlreadyRunning();

        // 冷却限流：同 session 冷却窗口内的重复压缩直接跳过（返回明确原因）。
        if (_coordinator.TryGetCooldownSkipReason(request.SessionId, out var cooldownReason))
        {
            _logger.LogInformation("[ContextCompaction] {SkipReason}", cooldownReason);
            return new ContextCompactionResult(
                request.SessionId,
                SummaryMessageId: string.Empty,
                request.Mode,
                request.Level,
                BeforeTokens: 0,
                AfterTokens: 0,
                CompactedMessageCount: 0,
                SummaryPreview: string.Empty,
                SummaryMarkdown: string.Empty,
                MemoryNotes: [],
                Outcome: ContextCompactionOutcome.SkippedCooldown);
        }

        var admitted = false;
        try
        {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var startedAtUtc = DateTimeOffset.UtcNow;

        _logger.LogInformation(
            "[ContextCompaction:Phase] start compactionId={CompactionId} session={SessionId} mode={Mode} reason={Reason}",
            compactionId, request.SessionId, request.Mode, request.Reason);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        // platform 转录是 canonical 事实源：CoordinatorCanonical 轮次 Runtime 不直写 memory DB
        // （P0-4f-3 JSONL 门禁后无旁路），active 消息只能靠这里镜像。导入按 MessageId 幂等，
        // 必须每次压缩前执行——只在 active 为空时导入会让 memory DB 停留在旧代，
        // 水合/压缩输入/健康度统计全部看不到新对话（会话失忆回归）。
        await TryImportCurrentSessionTranscriptAsync(db, request, ct);
        var activeMessages = await LoadActiveMessagesAsync(db, request.SessionId, ct);
        var loadMs = sw.ElapsedMilliseconds;
        _logger.LogInformation(
            "[ContextCompaction:Phase] loadActive session={SessionId} count={Count} elapsedMs={ElapsedMs}",
            request.SessionId, activeMessages.Count, loadMs);

        // 滚动摘要链：旧代 compact_summary 与普通 text 消息一起进入下一代压缩输入，
        // 压缩后由新摘要统一标记 CompactedBy——否则每代压缩各留一条独立摘要，
        // 重水合窗口里逐代堆积（设计 §9"唯一 summary chain"）。
        // **冻结与提交共用同一个选择函数**：提交时重新读库重算，才能发现候选窗口已变。
        var window = SelectCandidateWindow(activeMessages);
        var candidates = window.Candidates;
        var messagesToCompact = window.ToCompact;

        _logger.LogInformation(
            "[ContextCompaction:Phase] filter session={SessionId} candidates={Candidates} toCompact={ToCompact} keepRecent={KeepRecent}",
            request.SessionId, candidates.Count, messagesToCompact.Count, RecentMessagesToKeep);

        // 冻结候选行的**版本期望**（提交时既用于重算比对，也用于事务内条件更新）。
        var frozenCoverageRows = ProjectCoverageRows(messagesToCompact);
        // 冻结**整个候选窗口**（含保留尾部）：复核要求提交时同时核对「候选行及保留区间」。
        var frozenCandidateRows = ProjectCoverageRows(candidates);

        if (candidates.Count == 0)
        {
            // 无可压缩候选：不存在有效窗口，不记录抑制（后续出现新原文仍正常压缩）。
            return await FinishNoOpAsync(ContextCompactionOutcome.SkippedNoCandidate);
        }

        // ── P0-TXN Phase 1（事故1 不变量）：current turn 不落入压缩区间 ──
        // accepted 的当前轮用户消息（含 [CURRENT USER TURN input_sha256= 围栏，或按
        // Sequence 判定的最后一条 User 消息）一旦落入 messagesToCompact，会被摘要吞掉，
        // 下一轮 EnsureCurrentTurnInputPresent fail-closed 直接报废 Run。
        // 命中即中止：不写库、不生成摘要，原 history 完整保留，仅记录 compaction-log。
        if (CurrentTurnCompactionGuard.ShouldAbortCompaction(
                candidates.Select(m => new CurrentTurnCompactionGuardMessage(m.MessageId, m.Role, m.Content)).ToList(),
                messagesToCompact.Select(m => new CurrentTurnCompactionGuardMessage(m.MessageId, m.Role, m.Content)).ToList()))
        {
            return await AbortForCurrentTurnInScopeAsync(
                request,
                compactionId,
                messagesToCompact,
                EstimateMessages(activeMessages),
                sw,
                ct);
        }

        // ── 尺寸驱逐：保留窗口内超大消息不再原样保留全文 ──
        // 事故背景：保留窗口内存在一条数百 KB 的巨型 tool_output（如 grep 命中整个 minified JS bundle）时，
        // 按"最近 N 条原样保留"规则它永远豁免压缩，导致压缩后上下文仍接近满窗。
        // 这里在保留逻辑内增加尺寸判定：单条消息（含 tool 载荷）超过 MaxVerbatimMessageBytes 时，
        // 保留副本被截断为"头部摘要 + 截断标记"，完整原文以克隆形式进入摘要侧输入照常参与摘要处理；
        // 尺寸正常的最近消息仍按原规则原样保留，逐条保留数量逻辑不变。
        var beforeTokens = EstimateMessages(activeMessages); // 截断前快照，保证诊断口径准确
        var rawBytesBefore = EstimateUtf8Bytes(activeMessages); // 截断前快照（UTF-8 字节）
        var verbatimEvictionClones = ApplyVerbatimSizeEviction(candidates, messagesToCompact);

        // ── A2 无收益抑制 ──
        // 窗口在尺寸驱逐后最终确定：此处计算候选窗口指纹（v1 = 代际 + MessageId + 正文 hash），
        // 只用已加载内存实体，不额外扫描历史。指纹相同 ⇔ 同一会话同一候选窗口未变。
        var compactionGeneration = await TryGetCompactionGenerationAsync(db, request.SessionId, ct);
        var candidateFingerprint = ComputeCandidateFingerprint(compactionGeneration, messagesToCompact);

        if (request.Mode == ContextCompactionMode.Manual)
        {
            // 手动压缩 = 显式重试：清除抑制并放行，不做抑制判定。
            _coordinator.ClearNoGain(request.SessionId);
        }
        else if (_coordinator.TryGetNoGainSkipReason(request.SessionId, candidateFingerprint, out var noGainReason))
        {
            // 抑制闸门（必须位于摘要模型调用之前）：不调用生成器、不写库、不写 manifest；
            // 复用 no-op 收尾路径（写 compaction-log）并返回显式 SkippedNoGain 终态。
            _logger.LogInformation(
                "[ContextCompaction:NoGainSuppression] skip auto compaction session={SessionId} generation={Generation} reason={Reason}",
                request.SessionId, compactionGeneration, noGainReason);
            return await FinishNoOpAsync(ContextCompactionOutcome.SkippedNoGain);
        }

        // 滚动摘要链必须由新原文驱动：摘要侧输入只剩上一代 compact_summary（无新对话导入、
        // 无尺寸驱逐）时，再压缩只会产出"摘要的摘要"叠加范围提示，信息趋零体积逐代膨胀。
        if (!HasRawTextInput(messagesToCompact, verbatimEvictionClones))
        {
            // summary-only 窗口 = 候选未变且必然无收益（A2 no-op）：记录抑制并显式返回 SkippedNoGain。
            _coordinator.RecordNoGain(request.SessionId, candidateFingerprint, compactionGeneration);
            return await FinishNoOpAsync(ContextCompactionOutcome.SkippedNoGain);
        }

        var expandStart = sw.ElapsedMilliseconds;
        var summaryBaseMessages = messagesToCompact.Count > 0
            ? messagesToCompact
            : candidates;
        if (verbatimEvictionClones.Count > 0)
        {
            // 保留窗口内被驱逐的消息：摘要侧输入用携带完整原文的克隆替换截断副本；
            // 若截断副本不在基础列表中（常规情况），则直接把克隆追加进摘要输入。
            var baseIds = summaryBaseMessages
                .Select(m => m.MessageId)
                .ToHashSet(StringComparer.Ordinal);
            var evictionById = verbatimEvictionClones
                .ToDictionary(c => c.MessageId, StringComparer.Ordinal);
            summaryBaseMessages = summaryBaseMessages
                .Select(m => evictionById.TryGetValue(m.MessageId, out var fullClone) ? fullClone : m)
                .Concat(verbatimEvictionClones.Where(c => !baseIds.Contains(c.MessageId)))
                .OrderBy(m => m.Sequence)
                .ToList();
        }

        var expandedInput = await ExpandToMinimumInputAsync(db, request.SessionId, summaryBaseMessages, ct);
        _logger.LogInformation(
            "[ContextCompaction:Phase] expandInput session={SessionId} baseCount={BaseCount} expandedCount={ExpandedCount} supBefore={SuppBefore} elapsedMs={ElapsedMs}",
            request.SessionId, summaryBaseMessages.Count, expandedInput.Messages.Count, expandedInput.SupplementalBeforeCount, sw.ElapsedMilliseconds - expandStart);

        var windowStart = sw.ElapsedMilliseconds;
        var summaryInput = SelectSummaryInputWindow(expandedInput);
        var coverage = EnsureCompactionCoverage(messagesToCompact, summaryInput.Messages);
        _logger.LogInformation(
            "[ContextCompaction:Phase] selectWindow session={SessionId} windowCount={WindowCount} firstSeq={FirstSeq} lastSeq={LastSeq} omitted={Omitted}",
            request.SessionId, summaryInput.Messages.Count, summaryInput.FirstIncludedSequence, summaryInput.LastIncludedSequence, summaryInput.OmittedBeforeCount);

        // Only admitted work may advertise a running compaction. Cooldown, empty
        // candidates and no-gain suppression above never start an animation.
        var active = new ActiveCompactionSnapshot(compactionId, DateTimeOffset.UtcNow, "preparing", request.IsBackground,
            Manual: request.Mode == ContextCompactionMode.Manual);
        lock (_activityLock)
        {
            if (!CanStartSummary(request)) return AlreadyRunning();
            _activeCompactions.Add(request.SessionId, active);
            admitted = true;
        }
        if (_compactionEventEmitter is not null)
            await _compactionEventEmitter.EmitAsync(request.SessionId, request.WorkspaceId,
                "context.compaction.started", new
                {
                    compactionId, sessionId = request.SessionId, mode = request.Mode.ToString(),
                    reason = request.Reason, startedAt = active.StartedAt,
                    stage = active.Stage, background = active.Background, manual = active.Manual,
                }, request.TraceId, ct);
        var summaryStart = sw.ElapsedMilliseconds;

        // ── R2：冻结阶段（短锁）到此结束，**生成阶段不持提交锁** ──
        // 远端摘要生成若继续持 per-session 单飞锁，下一条请求的水合/硬保护就会在这把锁上排队
        // （复核 §3 探针）。CompactionLease 释放幂等，方法退出时的 await using 再释放无副作用。
        await lease.DisposeAsync();
        
        // 如果有 Agent 工作总结，记录日志
                if (!string.IsNullOrWhiteSpace(request.AgentWorkSummary))
        {
            var wsPreview = request.AgentWorkSummary.Replace("\r", " ").Replace("\n", " ").Trim();
            if (wsPreview.Length > 120) wsPreview = wsPreview[..120] + "…";
            _logger.LogInformation(
                "[ContextCompaction:Phase] agentWorkSummary provided session={SessionId} len={Len} preview={Preview}",
                request.SessionId, request.AgentWorkSummary.Length, wsPreview);
        }
        
        void Progress(int completed, int total, bool merging)
        {
            lock (_activityLock)
            {
                if (completed < active.CompletedParts) return;
                active = active with { CompletedParts = completed, TotalParts = total, Merging = merging };
                _activeCompactions[request.SessionId] = active;
            }
        }
        var summaryGeneration = await GenerateSummaryTreeAsync(request, summaryInput.Messages, Progress, ct);
        var summary = summaryGeneration.Summary;

        if (string.IsNullOrWhiteSpace(summary))
            throw new InvalidOperationException("Context compaction summary generator returned an empty summary.");
        summary = ApplySummaryInputNotice(summary, summaryInput);
        // This locator is deterministic and is measured/persisted with the summary. The
        // existing transaction publishes its coverage manifest before it becomes visible.
        summary += CompactionEvidenceLocator.Build(request.SessionId, compactionId);
        var summaryMs = sw.ElapsedMilliseconds - summaryStart;
        _logger.LogInformation(
            "[ContextCompaction:Phase] generateSummary session={SessionId} summaryLen={SummaryLen} elapsedMs={ElapsedMs}",
            request.SessionId, summary.Length, summaryMs);

                // SkipWhenSummaryIncreasesTokens: 摘要 token 数 ≥ 被压缩内容 token 数时跳过本次压缩
        var skipDueToTokenIncrease = false;
        if (_options is not null && _options.SkipWhenSummaryIncreasesTokens)
        {
            var summaryTokens = ContextUsageSnapshotStore.CountTokens(summary);
            var inputTokens = summaryInput.Messages.Sum(m => ContextUsageSnapshotStore.CountTokens(m.Content ?? string.Empty));
            if (summaryTokens >= inputTokens)
            {
                _logger.LogWarning(
                    "[ContextCompaction] Skipping compaction summary increases tokens compactionId={CompactionId} session={SessionId} summaryTokens={SummaryTokens} inputTokens={InputTokens}",
                    compactionId, request.SessionId, summaryTokens, inputTokens);

                // 向 compaction-log.jsonl 追加跳过记录
                try
                {
                    var logDir = _dataPaths is not null
                        ? _dataPaths.DiagnosticsLogsRoot
                        : Path.Combine(Directory.GetCurrentDirectory(), "data");
                    Directory.CreateDirectory(logDir);
                    var logPath = Path.Combine(logDir, "compaction-log.jsonl");
                    var logLine = JsonSerializer.Serialize(new
                    {
                        timestamp = DateTimeOffset.UtcNow.ToString("O"),
                        compactionId,
                        sessionId = request.SessionId,
                        workspaceId = request.WorkspaceId,
                        agentId = request.AgentId,
                        mode = request.Mode.ToString(),
                        reason = "summary_increases_tokens",
                        beforeTokens = inputTokens,
                        afterTokens = summaryTokens,
                        summaryTokens,
                        inputTokens,
                        compactedMessageCount = 0,
                        durationMs = sw.ElapsedMilliseconds,
                        summaryGenerator = ResolveSummaryGeneratorName(),
                    }, JsonOptions);
                    await File.AppendAllTextAsync(logPath, logLine + Environment.NewLine, ct);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "[ContextCompaction] Failed to write skip log session={SessionId}",
                        request.SessionId);
                }

                skipDueToTokenIncrease = true;
            }
        }

        if (skipDueToTokenIncrease)
        {
            sw.Stop();
            // 摘要不缩小 = 无收益（A2）：记录抑制，同窗口 Auto 下次直接跳过（手动压缩仍可显式重试）。
            _coordinator.RecordNoGain(request.SessionId, candidateFingerprint, compactionGeneration);
            var skipResult = new ContextCompactionResult(
                request.SessionId, string.Empty, request.Mode, request.Level,
                EstimateMessages(activeMessages), EstimateMessages(activeMessages),
                0, string.Empty, string.Empty, [], null, SkippedDueToTokenIncrease: true,
                Outcome: ContextCompactionOutcome.SkippedNoGain);
            return skipResult;
        }

                summary = AppendKeyFactsSection(summary, request.PreCompactionFacts);

        lock (_activityLock)
            _activeCompactions[request.SessionId] = active with { Stage = "applying", Merging = false };

        // ── R2：短锁重验 + 提交（与 warm-prefix 共用**同一提交原语**） ──
        // 复核 P1（锁序）：**后台**提交按规定锁序 **SessionExecutionGate → CompactionCoordinator**。
        // 门租约只覆盖这段短提交（生成阶段不持锁），且锁内会立刻重验前台需求：若有前台 Turn
        // 在等门，下面的重验④会零写入让位并释放门 ⇒ 不阻塞安全消息、也不与前台互等（无死锁）。
        await using var gateLease = request.IsBackground && _sessionExecutionGate is not null
            ? await _sessionExecutionGate.EnterAsync(request.SessionId, "background_compaction_commit", ct)
            : null;
        await using var commitLease = await _coordinator.AcquireAsync(request.SessionId, ct);

        // 重验 ① 代次：生成期间若有别的持久压缩提交，本候选已过期 ⇒ 零写入放弃。
        var commitGeneration = await TryGetCompactionGenerationAsync(db, request.SessionId, ct);
        if (commitGeneration != compactionGeneration)
        {
            _logger.LogInformation(
                "[ContextCompaction:Stale] commit rejected (generation changed) session={SessionId} compactionId={CompactionId} frozen={Frozen} current={Current}",
                request.SessionId, compactionId, compactionGeneration, commitGeneration);
            return await FinishNoOpAsync(ContextCompactionOutcome.SkippedStaleCandidate);
        }

        // 重验 ② revision：**重新读库（NoTracking）**并按同一规则重算候选窗口。
        // 正文修改、删除、追加、角色/顺序变化、保留区间变化都会让重算结果与冻结值不一致 ⇒ 零写入拒绝。
        var commitActiveMessages = await LoadActiveMessagesAsync(db, request.SessionId, ct, asNoTracking: true);
        var commitWindow = SelectCandidateWindow(commitActiveMessages);
        var commitCandidateRows = ProjectCoverageRows(commitWindow.Candidates);
        var commitCoverageRows = ProjectCoverageRows(commitWindow.ToCompact);
        if (!CoverageRowsMatch(frozenCandidateRows, commitCandidateRows))
        {
            _logger.LogInformation(
                "[ContextCompaction:Stale] commit rejected (candidate window changed on re-read) session={SessionId} compactionId={CompactionId} frozenCandidates={Frozen} currentCandidates={Current}",
                request.SessionId, compactionId, frozenCandidateRows.Length, commitCandidateRows.Length);
            return await FinishNoOpAsync(ContextCompactionOutcome.SkippedStaleCandidate);
        }

        if (!CoverageRowsMatch(frozenCoverageRows, commitCoverageRows))
        {
            _logger.LogInformation(
                "[ContextCompaction:Stale] commit rejected (covered span changed on re-read) session={SessionId} compactionId={CompactionId} frozenRows={Frozen} currentRows={Current}",
                request.SessionId, compactionId, frozenCoverageRows.Length, commitCoverageRows.Length);
            return await FinishNoOpAsync(ContextCompactionOutcome.SkippedStaleCandidate);
        }

        var commitFingerprint = ComputeCandidateFingerprint(commitGeneration, commitWindow.ToCompact);
        if (!string.Equals(commitFingerprint, candidateFingerprint, StringComparison.Ordinal))
        {
            _logger.LogInformation(
                "[ContextCompaction:Stale] commit rejected (revision changed) session={SessionId} compactionId={CompactionId}",
                request.SessionId, compactionId);
            return await FinishNoOpAsync(ContextCompactionOutcome.SkippedStaleCandidate);
        }

        // 重验 ③ 覆盖行必须仍未被覆盖（生成期间别的提交可能已经标过它们）。
        var commitSourceIds = messagesToCompact.Select(m => m.MessageId).ToArray();
        var alreadyCoveredCount = await db.Messages.CountAsync(
            m => m.SessionId == request.SessionId
                 && commitSourceIds.Contains(m.MessageId)
                 && m.CompactedBy != null,
            ct);
        if (alreadyCoveredCount > 0)
        {
            _logger.LogInformation(
                "[ContextCompaction:Stale] commit rejected (rows already covered) session={SessionId} compactionId={CompactionId} covered={Covered}",
                request.SessionId, compactionId, alreadyCoveredCount);
            return await FinishNoOpAsync(ContextCompactionOutcome.SkippedStaleCandidate);
        }

        // 重验 ④ 后台维护：提交前若已出现前台需求 ⇒ 让位给下一条消息（零写入）。
        if (request.IsBackground
            && _admission is not null
            && _admission.HasSessionForegroundDemand(request.WorkspaceId, request.SessionId))
        {
            _logger.LogInformation(
                "[ContextCompaction:Stale] commit deferred (foreground demand) session={SessionId} compactionId={CompactionId}",
                request.SessionId, compactionId);
            return await FinishNoOpAsync(ContextCompactionOutcome.SkippedForegroundDemand);
        }

        // ── P0-1 持久化覆盖清单 + 代际 ──
        // 在同一事务内写入 final summary、manifest、精确的 CompactedBy 与 generation。
        // 内存覆盖校验（EnsureCompactionCoverage）已保证 OmittedCount == 0，这里把该事实
        // 落成持久化 manifest；OmittedCount != 0 时在上游已抛异常，不会走到写库。
        var session = await db.Sessions.FirstOrDefaultAsync(s => s.SessionId == request.SessionId, ct);
        if (session is null)
        {
            session = new SessionEntity
            {
                SessionId = request.SessionId,
                WorkspaceId = request.WorkspaceId,
                AgentId = request.AgentId ?? string.Empty,
                Status = "active",
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                LastActivityAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            db.Sessions.Add(session);
        }

        var sourceGeneration = session.CompactionGeneration;
        var targetGeneration = sourceGeneration + 1;
        var summaryMessageId = Guid.NewGuid().ToString("N");
        var compactedIdSet = messagesToCompact.Select(m => m.MessageId).ToHashSet(StringComparer.Ordinal);
        var retainedMessages = activeMessages
            .Where(m => !compactedIdSet.Contains(m.MessageId))
            .ToList();
        var afterTokensEstimate = EstimateMessages(retainedMessages) + ContextUsageSnapshotStore.CountTokens(summary);
        var rawBytesAfterEstimate = EstimateUtf8Bytes(retainedMessages) + Utf8ByteCount(summary);
        var sourceMessageIds = messagesToCompact.Select(m => m.MessageId).ToArray();
        var sourceHashes = messagesToCompact
            .Select(m => CompositionSnapshot.Sha256Hex(m.Content ?? string.Empty))
            .ToArray();

        // §6.3 数据合同（定义），随后映射为持久化实体。
        var manifest = new CompactionCoverageManifest(
            CompactionId: compactionId,
            SessionId: request.SessionId,
            SourceGeneration: sourceGeneration,
            TargetGeneration: targetGeneration,
            SourceMessageIds: sourceMessageIds,
            SourceHashes: sourceHashes,
            CoveredCount: coverage.CoveredCount,
            OmittedCount: coverage.OmittedCount,
            DuplicateCount: coverage.DuplicateCount,
            RawUtf8BytesBefore: rawBytesBefore,
            RawUtf8BytesAfter: rawBytesAfterEstimate,
            TokensBefore: beforeTokens,
            TokensAfter: afterTokensEstimate,
            FinalSummaryId: summaryMessageId,
            FinalSummaryHash: CompositionSnapshot.Sha256Hex(summary),
            Generator: ResolveSummaryGeneratorName(),
            Degraded: false,
            FailureReason: null);

        var manifestEntity = new CompactionCoverageManifestEntity
        {
            CompactionId = manifest.CompactionId,
            SessionId = manifest.SessionId,
            SourceGeneration = manifest.SourceGeneration,
            TargetGeneration = manifest.TargetGeneration,
            SourceMessageIds = JsonSerializer.Serialize(manifest.SourceMessageIds, JsonOptions),
            SourceHashes = JsonSerializer.Serialize(manifest.SourceHashes, JsonOptions),
            CoveredCount = manifest.CoveredCount,
            OmittedCount = manifest.OmittedCount,
            DuplicateCount = manifest.DuplicateCount,
            RawUtf8BytesBefore = manifest.RawUtf8BytesBefore,
            RawUtf8BytesAfter = manifest.RawUtf8BytesAfter,
            TokensBefore = manifest.TokensBefore,
            TokensAfter = manifest.TokensAfter,
            FinalSummaryId = manifest.FinalSummaryId,
            FinalSummaryHash = manifest.FinalSummaryHash,
            Generator = manifest.Generator,
            Degraded = manifest.Degraded,
            FailureReason = manifest.FailureReason,
            CreatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        var summaryMessage = new MessageEntity
        {
            MessageId = summaryMessageId,
            SessionId = request.SessionId,
            Sequence = activeMessages.Max(m => m.Sequence) + 1,
            Role = "system",
            ContentType = "compact_summary",
            Content = summary,
            CanonicalContentHash = manifest.FinalSummaryHash,
            Source = "context_compaction",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Metadata = JsonSerializer.Serialize(new
            {
                compactionId,
                mode = request.Mode.ToString(),
                level = request.Level.ToString(),
                reason = request.Reason,
                compactedMessageCount = messagesToCompact.Count,
                summaryInputMessageCount = summaryInput.Messages.Count,
                summaryInputFirstSequence = summaryInput.FirstIncludedSequence,
                summaryInputLastSequence = summaryInput.LastIncludedSequence,
                supplementalBeforeSummaryInputCount = summaryInput.SupplementalBeforeCount,
                supplementalBeforeSummaryInputFirstSequence = summaryInput.FirstSupplementalSequence,
                supplementalBeforeSummaryInputLastSequence = summaryInput.LastSupplementalSequence,
                omittedBeforeSummaryInputCount = summaryInput.OmittedBeforeCount,
                omittedBeforeSummaryInputFirstSequence = summaryInput.FirstOmittedSequence,
                omittedBeforeSummaryInputLastSequence = summaryInput.LastOmittedSequence,
                coverageComplete = true,
                coverageMessageCount = messagesToCompact.Count,
                summaryMapChunkCount = summaryGeneration.MapChunkCount,
                summaryReductionPassCount = summaryGeneration.ReductionPassCount,
                summaryGenerator = ResolveSummaryGeneratorName(),
                beforeTokens,
                sourceGeneration,
                targetGeneration,
            }, JsonOptions),
        };

        // R2/R3：走**同一提交原语**（事务 + 条件代次 + 逐行条件覆盖标注）。
        // 覆盖标注由原语用原始 SQL 完成 ⇒ 先把将被覆盖的跟踪实体摘掉，
        // 否则 SaveChanges 会用陈旧值把它们写回去（记忆库实体仍是 Unchanged 也不会写，但显式摘除更稳）。
        foreach (var message in messagesToCompact)
            db.Entry(message).State = EntityState.Detached;

        var commit = await WriteCheckpointAtomicallyAsync(
            db,
            request.SessionId,
            compactionId,
            sourceGeneration,
            targetGeneration,
            summaryMessage,
            manifestEntity,
            commitWindow.ToCompact,
            ct,
            // 事务内 CAS 也带上冻结版本（顺序/角色/正文），与上面的读库重算形成两道闸门。
            expectedRows: frozenCoverageRows);
        if (commit.Status != WarmPrefixCheckpointCommitStatus.Committed)
        {
            _logger.LogWarning(
                "[ContextCompaction] Commit rejected by shared primitive session={SessionId} compactionId={CompactionId} status={Status}",
                request.SessionId,
                compactionId,
                commit.Status);
            return await FinishNoOpAsync(
                commit.Status == WarmPrefixCheckpointCommitStatus.GenerationMismatch
                    ? ContextCompactionOutcome.SkippedStaleCandidate
                    : ContextCompactionOutcome.SkippedNoGain);
        }

        // 写库成功后立即失效内存历史 + 记录冷却时间（非工具回执后），
        // 使下次访问从 DB 重建历史（已含压缩摘要与 CompactedBy 打标），解决 stale 缺口。
        _coordinator.InvalidateHistory(request.SessionId);
        _coordinator.RecordCompactionCompleted(request.SessionId);

        var afterMessages = await LoadActiveMessagesAsync(db, request.SessionId, ct);
        var afterTokens = EstimateMessages(afterMessages);
        await SaveAgentContentSummaryAsync(request, summary, ct);

        // 写入 SessionSummaryStore，让新 Session 的 HISTORICAL-CONTEXT 层可以召回本次压缩摘要
        if (_sessionSummaryStore is not null && !string.IsNullOrWhiteSpace(request.AgentId))
        {
            try
            {
                var recentForSummary = activeMessages
                    .Where(m => !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase))
                    .TakeLast(13)
                    .Select(m => $"- [{m.Role}]: {TruncateContent(m.Content ?? string.Empty, 200)}")
                    .ToList();

                _ = _sessionSummaryStore.SaveAsync(
                    request.AgentId,
                    request.SessionId,
                    summary,
                    recentForSummary,
                    ct: CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "[ContextCompaction] SessionSummaryStore save failed session={SessionId}",
                    request.SessionId);
            }
        }

                var compressionRatio = beforeTokens > 0
            ? (double)(beforeTokens - afterTokens) / beforeTokens
            : 0.0;

        _logger.LogInformation(
            "[ContextCompaction] Full compact completed compactionId={CompactionId} session={SessionId} compacted={Count} before={BeforeTokens} after={AfterTokens} ratio={CompressionRatio:P1} summaryLen={SummaryLen}",
            compactionId, request.SessionId, messagesToCompact.Count, beforeTokens, afterTokens,
            compressionRatio, summary.Length);

        var completedAtUtc = DateTimeOffset.UtcNow;
        var diagnostics = BuildDiagnostics(
            request,
            compactionId,
            startedAtUtc,
            completedAtUtc,
            sw.ElapsedMilliseconds,
            activeMessages,
            candidates,
            messagesToCompact,
            summaryInput.Messages,
            summaryMessage.MessageId,
            beforeTokens,
            afterTokens,
            summary,
            ResolveSummaryGeneratorName());

        var memoryNotes = MergeMemoryNotes(request.PreCompactionFacts, ExtractMemoryNotes(summary));
        var result = new ContextCompactionResult(
            request.SessionId,
            summaryMessage.MessageId,
            request.Mode,
            request.Level,
            beforeTokens,
            afterTokens,
            messagesToCompact.Count,
            BuildPreview(summary),
            summary,
            memoryNotes,
            diagnostics,
            Outcome: ContextCompactionOutcome.Applied);

        await PublishSessionCompressedHookAsync(request, result, ct);
        await WriteCompactionLogAsync(request, result, ct);
        return result;

        async Task<ContextCompactionResult> FinishNoOpAsync(ContextCompactionOutcome outcome)
        {
            sw.Stop();
            var noOpBeforeTokens = EstimateMessages(activeMessages);
            var noOpDiagnostics = BuildDiagnostics(
                request,
                compactionId,
                startedAtUtc,
                DateTimeOffset.UtcNow,
                sw.ElapsedMilliseconds,
                activeMessages,
                candidates,
                messagesToCompact: [],
                summaryInputMessages: [],
                summaryMessageId: string.Empty,
                beforeTokens: noOpBeforeTokens,
                afterTokens: noOpBeforeTokens,
                summary: string.Empty,
                summaryGenerator: ResolveSummaryGeneratorName());
            _logger.LogInformation(
                "[ContextCompaction:Phase] skipNoOp compactionId={CompactionId} session={SessionId} elapsedMs={ElapsedMs}",
                compactionId, request.SessionId, sw.ElapsedMilliseconds);
            var noOpResult = new ContextCompactionResult(
                request.SessionId,
                SummaryMessageId: string.Empty,
                request.Mode,
                request.Level,
                BeforeTokens: noOpBeforeTokens,
                AfterTokens: noOpBeforeTokens,
                CompactedMessageCount: 0,
                SummaryPreview: string.Empty,
                SummaryMarkdown: string.Empty,
                MemoryNotes: [],
                Diagnostics: noOpDiagnostics,
                Outcome: outcome);
            await WriteCompactionLogAsync(request, noOpResult, ct);
            return noOpResult;
        }

        async Task<ContextCompactionResult> AbortForCurrentTurnInScopeAsync(
            ContextCompactionRequest originalRequest,
            string currentCompactionId,
            IReadOnlyList<MessageEntity> guardedMessages,
            int currentTokens,
            System.Diagnostics.Stopwatch stopwatch,
            CancellationToken cancellationToken)
        {
            stopwatch.Stop();
            const string guardReason = "current_turn_in_compaction_scope";
            var guardedRequest = originalRequest with { Reason = guardReason };
            var diagnostics = BuildDiagnostics(
                guardedRequest,
                currentCompactionId,
                startedAtUtc,
                DateTimeOffset.UtcNow,
                stopwatch.ElapsedMilliseconds,
                activeMessages,
                candidates,
                messagesToCompact: [],
                summaryInputMessages: [],
                summaryMessageId: string.Empty,
                beforeTokens: currentTokens,
                afterTokens: currentTokens,
                summary: string.Empty,
                summaryGenerator: ResolveSummaryGeneratorName());
            var guardedResult = new ContextCompactionResult(
                originalRequest.SessionId,
                SummaryMessageId: string.Empty,
                originalRequest.Mode,
                originalRequest.Level,
                BeforeTokens: currentTokens,
                AfterTokens: currentTokens,
                CompactedMessageCount: 0,
                SummaryPreview: string.Empty,
                SummaryMarkdown: string.Empty,
                MemoryNotes: [],
                Diagnostics: diagnostics,
                SkippedDueToTokenIncrease: false,
                SkippedDueToCurrentTurnGuard: true,
                Outcome: ContextCompactionOutcome.SkippedCurrentTurn);

            _logger.LogWarning(
                "[ContextCompaction:Guard] Aborted compaction because current user turn is in scope compactionId={CompactionId} session={SessionId} guardedMessageCount={GuardedMessageCount}",
                currentCompactionId,
                originalRequest.SessionId,
                guardedMessages.Count);
            await WriteCompactionLogAsync(guardedRequest, guardedResult, cancellationToken);
            return guardedResult;
        }

        static bool HasRawTextInput(
            IReadOnlyList<MessageEntity> messagesToCompact,
            IReadOnlyList<MessageEntity> verbatimEvictionClones)
            => messagesToCompact
               .Concat(verbatimEvictionClones)
               .Any(m =>
                   !string.Equals(m.ContentType, ContextWindowConstants.CompactSummaryContentType, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (admitted)
            {
                lock (_activityLock) _activeCompactions.Remove(request.SessionId);
            }
        }
    }

    /// <summary>
    /// 发布 context.compaction.requested 前置事件（仅可观测性）。
    /// 在 CompactAsync 入口处 fire-and-forget 调用：不 await、不引入异步窗口、
    /// 不改变压缩的同步语义；事件写入失败仅记录 debug 日志，不影响压缩执行。
    /// </summary>
    private void EmitCompactionRequestedEvent(ContextCompactionRequest request, string compactionId)
    {
        if (_compactionEventEmitter is null)
            return;

        try
        {
            _ = _compactionEventEmitter.EmitAsync(
                request.SessionId,
                request.WorkspaceId,
                CompactionRequestedEventType,
                new
                {
                    compactionId,
                    sessionId = request.SessionId,
                    workspaceId = request.WorkspaceId,
                    mode = request.Mode.ToString(),
                    level = request.Level.ToString(),
                    reason = request.Reason,
                    agentId = request.AgentId,
                    agentTemplateId = request.AgentTemplateId,
                    requestedAtUtc = DateTimeOffset.UtcNow,
                },
                request.TraceId);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[ContextCompaction] Failed to emit requested event session={SessionId}",
                request.SessionId);
        }
    }

    private async Task PublishSessionCompressedHookAsync(
        ContextCompactionRequest request,
        ContextCompactionResult result,
        CancellationToken ct)
    {
        if (_hookPublisher is null || result.Diagnostics is null)
            return;

        var diagnostics = result.Diagnostics;
        try
        {
            await _hookPublisher.PublishAsync(
                HookEventNames.SessionCompressed,
                new SessionCompressedHookPayload
                {
                    WorkspaceId = diagnostics.WorkspaceId,
                    OriginalSessionId = diagnostics.PreviousSessionId,
                    NewSessionId = diagnostics.NewSessionId,
                    AgentId = diagnostics.AgentId,
                    AgentTemplateId = request.AgentTemplateId,
                    CompactionId = diagnostics.CompactionId,
                    Mode = request.Mode.ToString(),
                    Level = request.Level.ToString(),
                    Reason = diagnostics.Reason,
                    OriginalMessageCount = diagnostics.ActiveMessageCountBefore,
                    PreservedMessageCount = diagnostics.KeptRecentMessageCount,
                    DroppedMessageCount = diagnostics.CompactedMessageCount,
                    SummaryPreview = result.SummaryPreview,
                    MemoryNotes = result.MemoryNotes ?? [],
                },
                new HookPublishOptions
                {
                    WorkspaceId = diagnostics.WorkspaceId,
                    SessionId = diagnostics.PreviousSessionId,
                    AgentId = diagnostics.AgentId,
                    SourceId = "context_compaction",
                    IdempotencyKey = $"context_compaction:{diagnostics.CompactionId}",
                },
                ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[ContextCompaction] Failed to publish session.compressed hook compactionId={CompactionId} session={SessionId}",
                diagnostics.CompactionId,
                diagnostics.PreviousSessionId);
        }
    }

    private async Task WriteCompactionLogAsync(
        ContextCompactionRequest request,
        ContextCompactionResult result,
        CancellationToken ct)
    {
        try
        {
            var logDir = _dataPaths is not null
                ? _dataPaths.DiagnosticsLogsRoot
                : Path.Combine(Directory.GetCurrentDirectory(), "data");
            Directory.CreateDirectory(logDir);
            var logPath = Path.Combine(logDir, "compaction-log.jsonl");

            var logLine = JsonSerializer.Serialize(new
            {
                timestamp = DateTimeOffset.UtcNow.ToString("O"),
                compactionId = result.Diagnostics?.CompactionId ?? "",
                sessionId = request.SessionId,
                workspaceId = request.WorkspaceId,
                agentId = request.AgentId,
                mode = request.Mode.ToString(),
                reason = request.Reason,
                beforeTokens = result.BeforeTokens,
                afterTokens = result.AfterTokens,
                compactionRatio = result.BeforeTokens > 0
                    ? Math.Round((double)result.AfterTokens / result.BeforeTokens, 3)
                    : 0,
                compactedMessageCount = result.CompactedMessageCount,
                durationMs = result.Diagnostics?.DurationMs ?? 0,
                summaryGenerator = result.Diagnostics?.SummaryGenerator ?? "",
            }, JsonOptions);

            await File.AppendAllTextAsync(logPath, logLine + Environment.NewLine, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "[ContextCompaction] Failed to write compaction log session={SessionId}",
                request.SessionId);
        }
    }

    private string ResolveSummaryGeneratorName()
    {
        var configured = _options?.SummaryGenerator;
        return string.IsNullOrWhiteSpace(configured)
            ? _summaryGenerator.GetType().Name
            : configured.Trim();
    }

    private static ContextCompactionDiagnostics BuildDiagnostics(
        ContextCompactionRequest request,
        string compactionId,
        DateTimeOffset startedAtUtc,
        DateTimeOffset completedAtUtc,
        long durationMs,
        IReadOnlyList<MessageEntity> activeMessages,
        IReadOnlyList<MessageEntity> candidates,
        IReadOnlyList<MessageEntity> messagesToCompact,
        IReadOnlyList<MessageEntity> summaryInputMessages,
        string summaryMessageId,
        int beforeTokens,
        int afterTokens,
        string summary,
        string summaryGenerator)
    {
        var orderedActive = activeMessages.OrderBy(m => m.Sequence).ToList();
        var lastMessage = orderedActive.LastOrDefault();
        var orderedInput = summaryInputMessages.OrderBy(m => m.Sequence).ToList();
        var firstInput = orderedInput.FirstOrDefault();
        var lastInput = orderedInput.LastOrDefault();

        return new ContextCompactionDiagnostics(
            compactionId,
            request.WorkspaceId,
            request.AgentId,
            request.SessionId,
            NewSessionId: null,
            NewSessionTitle: null,
            PreviousLastMessageId: lastMessage?.MessageId,
            PreviousLastMessageSequence: lastMessage?.Sequence,
            ActiveMessageCountBefore: activeMessages.Count,
            TextCandidateMessageCount: candidates.Count,
            CompactedMessageCount: messagesToCompact.Count,
            KeptRecentMessageCount: Math.Max(0, candidates.Count - messagesToCompact.Count),
            SummaryInputMessageCount: orderedInput.Count,
            SummaryInputFirstSequence: firstInput?.Sequence,
            SummaryInputLastSequence: lastInput?.Sequence,
            SummaryInputFirstMessageId: firstInput?.MessageId,
            SummaryInputLastMessageId: lastInput?.MessageId,
            summaryMessageId,
            beforeTokens,
            afterTokens,
            SummaryCharacterCount: summary.Length,
            SummaryEstimatedTokens: ContextUsageSnapshotStore.CountTokens(summary),
            StartedAtUtc: startedAtUtc.ToString("O"),
            CompletedAtUtc: completedAtUtc.ToString("O"),
            durationMs,
            summaryGenerator,
            request.Reason);
    }

    private async Task SaveAgentContentSummaryAsync(
        ContextCompactionRequest request,
        string summary,
        CancellationToken ct)
    {
        if (_contentSummaryService is null
            || string.IsNullOrWhiteSpace(request.AgentId)
            || string.IsNullOrWhiteSpace(summary))
        {
            return;
        }

        try
        {
            await _contentSummaryService.SaveCompressedSummaryAsync(
                new AgentCompressedContentSummaryRequest(
                    request.WorkspaceId,
                    request.AgentId,
                    AgentTemplateId: null,
                    request.SessionId,
                    DateTimeOffset.Now.ToString("yyyy-MM-dd"),
                    summary,
                    request.Reason),
                ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[ContextCompaction] Save agent content summary failed session={SessionId} agent={AgentId}",
                request.SessionId,
                request.AgentId);
        }
    }

    private async Task TryImportCurrentSessionTranscriptAsync(
        MemoryDbContext memoryDb,
        ContextCompactionRequest request,
        CancellationToken ct)
    {
        if (_messageStore is null)
            return;

        var sync = await CanonicalChatTranscriptSynchronizer.SynchronizeAsync(
            memoryDb,
            _messageStore,
            request.SessionId,
            request.WorkspaceId,
            request.AgentId,
            ct);

        _logger.LogInformation(
            "[ContextCompaction] Incrementally imported current session transcript session={SessionId} rowsRead={RowsRead} imported={Imported} highWatermark={HighWatermark}",
            request.SessionId,
            sync.RowsRead,
            sync.Imported,
            sync.HighWatermark);
    }

    private static async Task<List<MessageEntity>> LoadActiveMessagesAsync(
        MemoryDbContext db,
        string sessionId,
        CancellationToken ct,
        // 提交前重算候选窗口时必须**绕过变更跟踪**：同一 DbContext 里的跟踪实体会返回冻结时的旧值，
        // 那样「读库重算」就等于读内存副本（复核探针正是打穿这一点）。
        bool asNoTracking = false)
    {
        var activeMessages = new List<MessageEntity>();
        long? lastSequence = null;

        while (true)
        {
            var query = db.Messages
                .Where(m => m.SessionId == sessionId && m.CompactedBy == null);
            if (asNoTracking)
                query = query.AsNoTracking();
            if (lastSequence is not null)
                query = query.Where(m => m.Sequence > lastSequence.Value);

            var page = await query
                .OrderBy(m => m.Sequence)
                .Take(ActiveMessageLoadPageSize)
                .ToListAsync(ct);
            if (page.Count == 0)
                break;

            activeMessages.AddRange(page);
            if (page.Count < ActiveMessageLoadPageSize)
                break;

            lastSequence = page[^1].Sequence;
        }

        return activeMessages;
    }

    /// <summary>
    /// 用 SQL 聚合估算活跃消息的 token 数，避免对大 session 做全量加载导致 OOM/超时。
    /// 先取 COUNT 和内容总长度做快速估算；如果消息数超过采样阈值则按采样比例外推。
    /// </summary>
        private static Task<int> CountActiveMessagesAsync(
        MemoryDbContext db,
        string sessionId,
        CancellationToken ct)
        => db.Messages
            .Where(m => m.SessionId == sessionId && m.CompactedBy == null)
            .CountAsync(ct);

    /// <summary>
    /// 估算活跃（未被压缩覆盖）消息的 token 占用，并**同时返回消息条数**。
    /// 条数必须回传：上下文面板用它区分「会话尚未开始」与「已开始但走了回退估算」，
    /// 早前只回 token 数，导致回退路径的 MessageCount 恒为 0。
    /// </summary>
        private async Task<(int Tokens, int MessageCount)> EstimateActiveTokensAsync(
        MemoryDbContext db,
        string sessionId,
        CancellationToken ct)
    {
        var messageCount = await CountActiveMessagesAsync(db, sessionId, ct);

        if (messageCount == 0)
            return (0, 0);

        var sampleSize = Math.Min(messageCount, MaxHealthEstimateSampleSize);
        var sampleContents = await db.Messages
            .Where(m => m.SessionId == sessionId && m.CompactedBy == null)
            .OrderBy(m => m.Sequence)
            .Select(m => m.Content)
            .Take(sampleSize)
            .ToListAsync(ct);

        var sampleTokens = sampleContents.Sum(content => ContextUsageSnapshotStore.CountTokens(content));
        var estimatedTokens = messageCount <= MaxHealthEstimateSampleSize
            ? sampleTokens
            : sampleTokens / (double)Math.Max(1, sampleSize) * messageCount;

        var result = Math.Max(1, (int)Math.Ceiling(estimatedTokens));

        if (messageCount > MaxHealthEstimateSampleSize)
        {
            _logger.LogWarning(
                "[ContextCompaction] Health estimate sampled with tokenizer session={SessionId} total={TotalMessages} sample={SampleSize} estTokens={EstTokens}",
                sessionId, messageCount, sampleSize, result);
        }

        return (result, messageCount);
    }

        private static int EstimateMessages(IReadOnlyList<MessageEntity> messages) =>
        messages.Sum(m => ContextUsageSnapshotStore.CountTokens(m.Content));

    private static long EstimateUtf8Bytes(IReadOnlyList<MessageEntity> messages) =>
        messages.Sum(message => Utf8ByteCount(message.Content));

    private static long Utf8ByteCount(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : System.Text.Encoding.UTF8.GetByteCount(text);

    /// <summary>
    /// A2 无收益抑制：计算候选窗口指纹（v1，稳定、有序、内容敏感）。
    /// 输入 = 实际选出的压缩窗口（messagesToCompact，尺寸驱逐后、送入摘要侧之前），
    /// 组成 = 指纹版本 + 压缩代际 + 按 Sequence 升序（入参已有序，不重排）逐条
    /// MessageId 与正文 SHA-256（复用 manifest sourceHashes 的同一原语）。
    /// 只用已加载内存实体，不额外扫描历史；同一窗口同一代际 ⇔ 指纹相等。
    /// </summary>
    /// <summary>
    /// 候选窗口选择（冻结与提交共用）。同一个函数在两处使用，才能保证「提交时重算」与冻结时同规则，
    /// 从而让正文修改 / 删除 / 追加 / 角色顺序变化都能被比对出来。
    /// </summary>
    private static (List<MessageEntity> Candidates, List<MessageEntity> ToCompact) SelectCandidateWindow(
        IReadOnlyList<MessageEntity> activeMessages)
    {
        var candidates = activeMessages
            .Where(m => string.Equals(m.ContentType, "text", StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.ContentType, ContextWindowConstants.CompactSummaryContentType, StringComparison.OrdinalIgnoreCase))
            .Where(m => !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.ContentType, ContextWindowConstants.CompactSummaryContentType, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.Sequence)
            .ToList();

        var toCompact = candidates
            .Take(Math.Max(0, candidates.Count - RecentMessagesToKeep))
            .ToList();

        return (candidates, toCompact);
    }

    /// <summary>
    /// 冻结的候选行**版本期望**：提交时既用于重算比对，也作为事务内条件更新的一部分
    /// （正文 hash + 顺序 + 角色），使「读库重算」与「事务内 CAS」两道闸门都拦截过期候选。
    /// </summary>
    private sealed record FrozenCoverageRow(
        string MessageId,
        long Sequence,
        string Role,
        string ContentHash);

    /// <summary>把库里的候选行投影为版本期望（用于与冻结值逐项比对）。</summary>
    private static FrozenCoverageRow[] ProjectCoverageRows(IReadOnlyList<MessageEntity> rows)
        => rows
            .Select(m => new FrozenCoverageRow(
                m.MessageId,
                m.Sequence,
                m.Role ?? string.Empty,
                CompositionSnapshot.Sha256Hex(m.Content ?? string.Empty)))
            .ToArray();

    /// <summary>两个版本期望序列必须逐项一致（顺序敏感：Sequence 变化即视为窗口已变）。</summary>
    private static bool CoverageRowsMatch(
        IReadOnlyList<FrozenCoverageRow> frozen,
        IReadOnlyList<FrozenCoverageRow> current)
    {
        if (frozen.Count != current.Count)
            return false;

        for (var i = 0; i < frozen.Count; i++)
        {
            var a = frozen[i];
            var b = current[i];
            if (!string.Equals(a.MessageId, b.MessageId, StringComparison.Ordinal)
                || a.Sequence != b.Sequence
                || !string.Equals(a.Role, b.Role, StringComparison.Ordinal)
                || !string.Equals(a.ContentHash, b.ContentHash, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string ComputeCandidateFingerprint(
        int generation,
        IReadOnlyList<MessageEntity> candidateWindow)    {
        var sb = new System.Text.StringBuilder();
        sb.Append(CompactionCandidateFingerprintVersion).Append('|').Append(generation);
        foreach (var message in candidateWindow)
        {
            sb.Append('\n').Append(message.MessageId)
                .Append('|').Append(CompositionSnapshot.Sha256Hex(message.Content ?? string.Empty));
        }

        return CompositionSnapshot.Sha256Hex(sb.ToString());
    }

    /// <summary>
    /// A2 无收益抑制：轻量读取会话压缩代际（走 SessionId 索引，不扫描历史消息）。
    /// 会话不存在时返回 0（与会话实体默认代际一致）。写库路径原有的 session 查询与
    /// sourceGeneration 语义保持不变，本查询仅用于闸门前的指纹计算。
    /// </summary>
    private static async Task<int> TryGetCompactionGenerationAsync(
        MemoryDbContext db,
        string sessionId,
        CancellationToken ct)
        => await db.Sessions
            .Where(s => s.SessionId == sessionId)
            .Select(s => (int?)s.CompactionGeneration)
            .FirstOrDefaultAsync(ct) ?? 0;

    /// <summary>
    /// 对"最近消息原样保留窗口"执行尺寸驱逐（见 <see cref="ContextCompactionOptions.MaxVerbatimMessageBytes"/>）。
    /// 保留窗口 = candidates 中未被 messagesToCompact 覆盖的尾部消息；逐条保留数量逻辑不变。
    /// 仅当单条消息（含 tool 载荷）超过阈值时：保留副本被截断为"头部摘要 + 截断标记"，
    /// 并返回携带完整原文的克隆列表，供调用方并入摘要侧输入（被截断部分照常参与摘要处理）。
    /// 阈值 ≤ 0 时不做任何驱逐（保持旧行为）。
    /// </summary>
    private List<MessageEntity> ApplyVerbatimSizeEviction(
        IReadOnlyList<MessageEntity> candidates,
        IReadOnlyList<MessageEntity> messagesToCompact)
    {
        var evictionClones = new List<MessageEntity>();
        var maxBytes = ResolveMaxVerbatimMessageBytes();
        if (maxBytes <= 0)
            return evictionClones;

        var retained = candidates
            .Skip(messagesToCompact.Count)
            .ToList();
        foreach (var message in retained)
        {
            var payloadBytes = EstimateVerbatimPayloadBytes(message);
            if (payloadBytes <= maxBytes)
                continue;

            var originalContent = message.Content ?? string.Empty;
            message.Content = BuildVerbatimTruncatedContent(message, originalContent, payloadBytes, maxBytes);
            evictionClones.Add(CloneMessageWithContent(message, originalContent));
            _logger.LogWarning(
                "[ContextCompaction:VerbatimEviction] session={SessionId} message={MessageId} seq={Sequence} role={Role} originalBytes={OriginalBytes} threshold={Threshold}",
                message.SessionId, message.MessageId, message.Sequence, message.Role, payloadBytes, maxBytes);
        }

        return evictionClones;
    }

    private int ResolveMaxVerbatimMessageBytes() =>
        _options?.MaxVerbatimMessageBytes ?? DefaultMaxVerbatimMessageBytes;

    /// <summary>
    /// 计算单条消息的"原样保留尺寸"（字节）：正文 + tool 载荷（ToolCallsJson/ToolResultJson/Metadata）。
    /// 事故中的巨型 tool_output 主要落在正文或 tool 载荷字段中，全部计入以避免漏判。
    /// </summary>
    private static int EstimateVerbatimPayloadBytes(MessageEntity message)
    {
        var total = message.Content?.Length ?? 0;
        total += message.ToolCallsJson?.Length ?? 0;
        total += message.ToolResultJson?.Length ?? 0;
        total += message.Metadata?.Length ?? 0;
        return total;
    }

    /// <summary>
    /// 构造"头部摘要 + 截断标记"的保留副本：保留开头一小段原文，随后附加截断标记；
    /// 标记注明原始大小，并提示完整内容可在会话原始事件流 conversation_events 中查证。
    /// </summary>
    private static string BuildVerbatimTruncatedContent(
        MessageEntity message,
        string originalContent,
        int originalBytes,
        int maxBytes)
    {
        var headChars = Math.Clamp(maxBytes / 4, 256, 4096);
        var head = originalContent.Length <= headChars
            ? originalContent
            : originalContent[..headChars];
        var nl = Environment.NewLine;
        var marker = $@"{nl}{nl}--- [ContextCompaction 截断标记] 该消息原始内容过大（原始大小 {originalBytes} 字节），"
            + $"未原样保留全文，完整内容仍可在会话原始事件流 conversation_events 中查证"
            + $"（session={message.SessionId}, message={message.MessageId}, sequence={message.Sequence}）。---";
        return head + marker;
    }

    /// <summary>
    /// 为摘要侧输入克隆消息：仅替换为截断前的完整原文，序列/角色等保持不变。
    /// 克隆仅用于摘要生成，不会写入数据库。
    /// </summary>
    private static MessageEntity CloneMessageWithContent(MessageEntity source, string originalContent) => new()
    {
        MessageId = source.MessageId,
        SessionId = source.SessionId,
        Sequence = source.Sequence,
        Role = source.Role,
        ContentType = source.ContentType,
        Content = originalContent,
        CreatedAt = source.CreatedAt,
    };





    /// <summary>
    /// 将压缩前冲洗提取的关键事实追加到摘要末尾，保证项目路径、用户偏好等
    /// 重要信息随压缩摘要长期存续：摘要消息始终位于压缩后的上下文中，
    /// 并经 SessionSummaryStore 进入跨会话召回，实现“保证注入”。
    /// </summary>
    private static string AppendKeyFactsSection(string summary, IReadOnlyList<string>? preCompactionFacts)
    {
        if (preCompactionFacts is null || preCompactionFacts.Count == 0)
            return summary;

        var lines = preCompactionFacts
            .Take(24)
            .Select(f => (f ?? string.Empty).Trim())
            .Where(f => f.Length > 0)
            .Select(f => "- " + f)
            .ToArray();
        if (lines.Length == 0)
            return summary;

        var nl = Environment.NewLine;
        return summary.TrimEnd()
            + nl + nl
            + "## 关键事实（自动提取，须长期保留）" + nl
            + string.Join(nl, lines);
    }

    /// <summary>
    /// 合并压缩前冲洗（Flash LLM 从原文提取）的事实与摘要派生 notes。
    /// 原文事实优先（信息保真度更高），去重并限制总量，保证下游整合提示词有界。
    /// </summary>
    private static IReadOnlyList<string> MergeMemoryNotes(
        IReadOnlyList<string>? preCompactionFacts,
        IReadOnlyList<string> summaryNotes)
    {
        if (preCompactionFacts is null || preCompactionFacts.Count == 0)
            return summaryNotes;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<string>(preCompactionFacts.Count + summaryNotes.Count);
        foreach (var note in preCompactionFacts.Concat(summaryNotes))
        {
            var trimmed = (note ?? string.Empty).Trim();
            if (trimmed.Length == 0 || !seen.Add(trimmed))
                continue;
            merged.Add(trimmed);
        }

        return merged.Count <= 24 ? merged : [.. merged.Take(24)];
    }

    private static IReadOnlyList<string> ExtractMemoryNotes(string summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
            return [];

        var lines = summary.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var notes = new List<string>();
        var inSection = false;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                inSection = line.Equals("## Memory Notes", StringComparison.OrdinalIgnoreCase)
                    || line.Equals("## 记忆线索", StringComparison.OrdinalIgnoreCase)
                    || line.Equals("## 需保存记忆", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inSection)
                continue;

            if (!line.StartsWith("- ", StringComparison.Ordinal)
                && !line.StartsWith("* ", StringComparison.Ordinal))
            {
                continue;
            }

            var note = line[2..].Trim();
            if (string.IsNullOrWhiteSpace(note)
                || note.Equals("无", StringComparison.OrdinalIgnoreCase)
                || note.Equals("none", StringComparison.OrdinalIgnoreCase)
                || note.Equals("n/a", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            notes.Add(note);
        }

        return notes;
    }

    private static string BuildPreview(string text)
    {
        var normalized = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return normalized.Length <= 160 ? normalized : normalized[..160];
    }

    private static string TruncateContent(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
            return text;
        return text[..maxLength] + "…";
    }

    private static SummaryInputWindow SelectSummaryInputWindow(MinimumInputExpansion expandedInput)
    {
        var messages = expandedInput.Messages;
        return new SummaryInputWindow(
            messages,
            expandedInput.SupplementalBeforeCount,
            expandedInput.FirstSupplementalSequence,
            expandedInput.LastSupplementalSequence,
            OmittedBeforeCount: 0,
            FirstOmittedSequence: null,
            LastOmittedSequence: null);
    }

        private static (int CoveredCount, int OmittedCount, int DuplicateCount) EnsureCompactionCoverage(
        IReadOnlyList<MessageEntity> messagesToCompact,
        IReadOnlyList<MessageEntity> summaryInputMessages)
    {
        if (messagesToCompact.Count == 0)
            return (0, 0, 0);

        var inputIds = summaryInputMessages
            .Select(message => message.MessageId)
            .ToList();
        var inputIdSet = inputIds.ToHashSet(StringComparer.Ordinal);
        var covered = messagesToCompact.Count(message => inputIdSet.Contains(message.MessageId));
        var omitted = messagesToCompact.Count - covered;
        var duplicate = inputIds.Count - inputIdSet.Count;

        if (omitted == 0)
            return (covered, omitted, duplicate);

        var missing = messagesToCompact
            .Where(message => !inputIdSet.Contains(message.MessageId))
            .Select(message => message.MessageId)
            .ToList();
        throw new InvalidOperationException(
            $"Refusing to compact {messagesToCompact.Count} messages because {omitted} messages are absent from the summary input. " +
            $"First missing message: '{missing[0]}'.");
    }

    private async Task<SummaryGenerationResult> GenerateSummaryTreeAsync(
        ContextCompactionRequest request,
        IReadOnlyList<MessageEntity> sourceMessages,
        Action<int, int, bool> progress,
        CancellationToken ct)
    {
        var source = sourceMessages
            .OrderBy(message => message.Sequence)
            .Select(message => new ContextCompactionMessage(
                message.MessageId,
                message.Sequence,
                message.Role,
                message.Content ?? string.Empty))
            .ToList();

        if (source.Count <= MaxMessagesPerSummaryChunk)
        {
            progress(0, 1, false);
            var summary = await GenerateSummaryAsync(request, source, ct);
            progress(1, 1, false);
            return new SummaryGenerationResult(summary, MapChunkCount: source.Count == 0 ? 0 : 1, ReductionPassCount: 0);
        }

        var mapChunks = source.Chunk(MaxMessagesPerSummaryChunk).ToList();
        var nodes = new ContextCompactionMessage[mapChunks.Count];
        var completed = 0;
        progress(0, nodes.Length, false);
        // Independent immutable chunks only. Keep each call scoped, preserve source order
        // for reduction and never commit if any chunk fails or is cancelled.
        await Parallel.ForEachAsync(Enumerable.Range(0, nodes.Length),
            new ParallelOptions { MaxDegreeOfParallelism = request.IsBackground ? 1 : 2, CancellationToken = ct },
            async (index, token) =>
            {
                var chunk = mapChunks[index];
                var chunkSummary = await GenerateSummaryAsync(request, chunk, token);
                nodes[index] = BuildSummaryNode($"map-{index + 1}", chunk, chunkSummary);
                progress(Interlocked.Increment(ref completed), nodes.Length, false);
            });
        progress(nodes.Length, nodes.Length, true);
        var reduced = nodes.ToList();

        var reductionPassCount = 0;
        while (reduced.Count > MaxMessagesPerSummaryChunk)
        {
            reductionPassCount++;
            var next = new List<ContextCompactionMessage>();
            foreach (var chunk in reduced.Chunk(MaxMessagesPerSummaryChunk))
            {
                var reducedSummary = await GenerateSummaryAsync(request, chunk, ct);
                next.Add(BuildSummaryNode($"reduce-{reductionPassCount}-{next.Count + 1}", chunk, reducedSummary));
            }

            reduced = next;
        }

        var finalSummary = await GenerateSummaryAsync(request, reduced, ct);
        return new SummaryGenerationResult(finalSummary, mapChunks.Count, reductionPassCount + 1);
    }

    private async Task<string> GenerateSummaryAsync(
        ContextCompactionRequest request,
        IReadOnlyList<ContextCompactionMessage> messages,
        CancellationToken ct) =>
        await _summaryGenerator.GenerateSummaryAsync(
            new ContextCompactionSummaryRequest(
                request.WorkspaceId,
                request.SessionId,
                request.AgentId,
                messages,
                request.Reason,
                AgentWorkSummary: request.AgentWorkSummary,
                AgentTemplateId: request.AgentTemplateId,
                UserId: request.UserId,
                LlmConfig: request.LlmConfig,
                CapabilityPolicy: request.CapabilityPolicy,
                ToolDefinitions: request.ToolDefinitions,
                SkillPackages: request.SkillPackages),
            ct);

    private static ContextCompactionMessage BuildSummaryNode(
        string nodeId,
        IReadOnlyList<ContextCompactionMessage> source,
        string summary) =>
        new(
            $"compaction-{nodeId}-{source[0].Sequence}-{source[^1].Sequence}",
            source[^1].Sequence,
            "system",
            $"""
            ## Compaction source range
            Sequence {source[0].Sequence}-{source[^1].Sequence}; messageCount={source.Count}

            {summary}
            """);

    private async Task<MinimumInputExpansion> ExpandToMinimumInputAsync(
        MemoryDbContext db,
        string sessionId,
        IReadOnlyList<MessageEntity> baseMessages,
        CancellationToken ct)
    {
        if (baseMessages.Count == 0 || baseMessages.Count >= MinCompactionInputMessages)
        {
            return new MinimumInputExpansion(
                baseMessages,
                SupplementalBeforeCount: 0,
                FirstSupplementalSequence: null,
                LastSupplementalSequence: null);
        }

        var firstSequence = baseMessages.Min(m => m.Sequence);
        var needed = MinCompactionInputMessages - baseMessages.Count;
        var supplemental = await db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == sessionId)
            .Where(m => m.Sequence < firstSequence)
            // 只补读 active 原文：已被压缩覆盖的消息语义已在对应摘要里（设计 §9 去重规则），
            // 回流原文会虚增摘要输入并让上一代摘要被再压缩成套娃。
            .Where(m => m.CompactedBy == null)
            .Where(m => m.ContentType == "text")
            .Where(m => m.Role != "system")
            .OrderByDescending(m => m.Sequence)
            .Take(needed)
            .ToListAsync(ct);
        supplemental.Reverse();

        if (supplemental.Count == 0)
        {
            return new MinimumInputExpansion(
                baseMessages,
                SupplementalBeforeCount: 0,
                FirstSupplementalSequence: null,
                LastSupplementalSequence: null);
        }

        return new MinimumInputExpansion(
            supplemental.Concat(baseMessages).ToList(),
            supplemental.Count,
            supplemental[0].Sequence,
            supplemental[^1].Sequence);
    }

    private static string ApplySummaryInputNotice(string summary, SummaryInputWindow input)
    {
        var notices = new List<string>();
        if (input.SupplementalBeforeCount > 0
            && input.FirstSupplementalSequence is not null
            && input.LastSupplementalSequence is not null)
        {
            notices.Add(
                $"当前可压缩窗口不足 MIN={MinCompactionInputMessages}，本次已从同一 session 更早窗口补读 Sequence {input.FirstSupplementalSequence}-{input.LastSupplementalSequence}（{input.SupplementalBeforeCount} 条）。");
        }

        if (input.OmittedBeforeCount > 0
            && input.FirstIncludedSequence is not null
            && input.LastIncludedSequence is not null
            && input.FirstOmittedSequence is not null
            && input.LastOmittedSequence is not null)
        {
            notices.Add(
                $"本次会话压缩只收录当前 session 窗口内消息 Sequence {input.FirstIncludedSequence}-{input.LastIncludedSequence}（{input.Messages.Count} 条）。更早的 Sequence {input.FirstOmittedSequence}-{input.LastOmittedSequence}（{input.OmittedBeforeCount} 条）已移出 active 上下文，但未纳入本次摘要证据。");
        }

        if (notices.Count == 0)
        {
            return summary;
        }

        var notice = $"""
> 压缩范围提示：{string.Join(" ", notices)}

""";
        return notice + summary.TrimStart();
    }

    private sealed record MinimumInputExpansion(
        IReadOnlyList<MessageEntity> Messages,
        int SupplementalBeforeCount,
        long? FirstSupplementalSequence,
        long? LastSupplementalSequence);

    private sealed record SummaryInputWindow(
        IReadOnlyList<MessageEntity> Messages,
        int SupplementalBeforeCount,
        long? FirstSupplementalSequence,
        long? LastSupplementalSequence,
        int OmittedBeforeCount,
        long? FirstOmittedSequence,
        long? LastOmittedSequence)
    {
        public long? FirstIncludedSequence => Messages.Count == 0 ? null : Messages[0].Sequence;

        public long? LastIncludedSequence => Messages.Count == 0 ? null : Messages[^1].Sequence;
    }

    private sealed record SummaryGenerationResult(
        string Summary,
        int MapChunkCount,
        int ReductionPassCount);
}

/// <summary>
/// 抽取式兜底摘要生成器：噪声过滤 + 结构化事实抽取 + 去重的可用摘要。
/// 不再 TakeLast(8) 丢弃内容，而是保留最近 3 条非噪声消息（时效），
/// 再按信息密度评分补选最多 9 条（按原顺序输出），
/// 并从消息中正则抽取 Windows 绝对路径、file:line 标记与 commit 短哈希，
/// 用于填充摘要各章节；偏好章节与 Memory Notes 使用不同批次内容，避免重复。
/// </summary>
public sealed class ExtractiveContextCompactionSummaryGenerator : IContextCompactionSummaryGenerator
{
    private const int MaxPathFacts = 15;
    private const int MaxPreferenceExcerpts = 6;
    private const int MaxRecencyMessages = 3;
    private const int MaxDenseMessages = 9;
    private const int MaxExcerptChars = 400;
    private const int MaxContentScore = 2000;
    private const int FactScorePerMatch = 300;
    private const int AgentRolePriorityBonus = 200;

    private static readonly Regex WindowsPathRegex = new(
        @"[A-Za-z]:\\[\w .-]+(?:\\[\w .-]+)*",
        RegexOptions.Compiled);

    private static readonly Regex FileLineRegex = new(
        @"\b[\w.-]+\.(?:cs|sql|json|md|ts|tsx|ps1):\d+\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CommitHashRegex = new(
        @"\b[0-9a-fA-F]{7,12}\b",
        RegexOptions.Compiled);

    private static readonly string[] ErrorKeywords =
    [
        "error", "exception", "failed", "失败", "异常", "错误",
    ];

    private static readonly string[] ToolKeywords =
    [
        "tool", "命令", "执行", "运行", "result", "输出",
    ];

    public Task<string> GenerateSummaryAsync(
        ContextCompactionSummaryRequest request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var allMessages = request.Messages
            .Where(m => !string.IsNullOrWhiteSpace(m.Content))
            .OrderBy(m => m.Sequence)
            .ToList();
        var nonNoise = allMessages
            .Where(m => !IsNoise(m.Content))
            .ToList();

        var userCount = nonNoise.Count(m => IsUserRole(m.Role));
        var agentCount = nonNoise.Count(m => IsAgentRole(m.Role));

        // 结构化事实抽取（跨所有非噪声消息）
        var facts = ExtractFacts(nonNoise);

        // 消息选择：最后 3 条非噪声（时效）+ 按信息密度评分最多 9 条，按原顺序输出
        var recency = nonNoise
            .TakeLast(Math.Min(MaxRecencyMessages, nonNoise.Count))
            .ToList();
        var scoringPool = nonNoise.Count <= recency.Count
            ? []
            : nonNoise
                .Take(nonNoise.Count - recency.Count)
                .Select(m => (Message: m, Score: ScoreMessage(m)))
                .OrderByDescending(x => x.Score)
                .Take(MaxDenseMessages)
                .Select(x => x.Message)
                .ToList();
        var selected = recency
            .Concat(scoringPool)
            .OrderBy(m => m.Sequence)
            .ToList();

        var nl = Environment.NewLine;

        // ── 涉及文件和代码位置：路径 + file:line（没有才写“未检测到”）──
        var locationItems = facts.Paths
            .Concat(facts.FileLines)
            .Select(p => $"- {p}")
            .ToList();
        var locationSection = locationItems.Count > 0
            ? string.Join(nl, locationItems)
            : "- 未检测到涉及的文件或代码位置。";

        // ── 已完成事项：检测到的 commit 列表 + 压缩规模 ──
        var completedItems = facts.Commits
            .Select(c => $"- 提交 {c}")
            .ToList();
        completedItems.Add(
            $"- 已压缩 {request.Messages.Count} 条早期消息，其中用户消息 {userCount} 条，Agent/助手消息 {agentCount} 条。");
        var completedSection = string.Join(nl, completedItems);

        // ── 保留的用户偏好和约束：只放用户消息摘录（最多 6 条）──
        var preferenceItems = nonNoise
            .Where(m => IsUserRole(m.Role))
            .TakeLast(MaxPreferenceExcerpts)
            .Select(m => $"- [user #{m.Sequence}] {TruncateBySentence(m.Content, MaxExcerptChars)}")
            .ToList();
        var preferenceSection = preferenceItems.Count > 0
            ? string.Join(nl, preferenceItems)
            : "- 未从压缩内容中检测到明确的用户偏好或约束。";

        // ── Memory Notes：结构化事实 + 偏好要点（与偏好章节不同批次，带前缀、不同截断）──
        var memoryNotes = new List<string>();
        memoryNotes.AddRange(facts.Paths.Select(p => $"- 涉及文件: {p}"));
        memoryNotes.AddRange(facts.FileLines.Select(f => $"- 代码位置: {f}"));
        memoryNotes.AddRange(facts.Commits.Select(c => $"- 提交: {c}"));
        memoryNotes.AddRange(nonNoise
            .Where(m => IsUserRole(m.Role))
            .Take(MaxPreferenceExcerpts)
            .Select(m => $"- 用户偏好: {TruncateBySentence(m.Content, 120)}"));
        var memoryNotesSection = memoryNotes.Count > 0
            ? string.Join(nl, memoryNotes)
            : "- 未检测到需保留的结构化事实。";

        // ── 用户目标：最早的用户消息摘录 ──
        var firstUser = nonNoise.FirstOrDefault(m => IsUserRole(m.Role));
        var goalSection = firstUser is null
            ? "- 根据会话早期内容继续协助用户完成当前任务。"
            : $"- {TruncateBySentence(firstUser.Content, 200)}";

        // ── 关键决策：密度评分靠前的 Agent 消息 ──
        var decisionItems = selected
            .Where(m => IsAgentRole(m.Role))
            .Take(3)
            .Select(m => $"- 基于消息 #{m.Sequence}：{TruncateBySentence(m.Content, 200)}")
            .ToList();
        var decisionSection = decisionItems.Count > 0
            ? string.Join(nl, decisionItems)
            : "- 未检测到明确的决策记录。";

        // ── 工具调用与重要输出 ──
        var toolItems = nonNoise
            .Where(m => IsAgentRole(m.Role)
                && ToolKeywords.Any(k => m.Content.Contains(k, StringComparison.OrdinalIgnoreCase)))
            .TakeLast(3)
            .Select(m => $"- [agent #{m.Sequence}] {TruncateBySentence(m.Content, 200)}")
            .ToList();
        var toolSection = toolItems.Count > 0
            ? string.Join(nl, toolItems)
            : "- 未检测到结构化工具输出。";

        // ── 错误、阻塞与修复 ──
        var errorItems = nonNoise
            .Where(m => ErrorKeywords.Any(k => m.Content.Contains(k, StringComparison.OrdinalIgnoreCase)))
            .TakeLast(3)
            .Select(m => $"- [{m.Role} #{m.Sequence}] {TruncateBySentence(m.Content, 200)}")
            .ToList();
        var errorSection = errorItems.Count > 0
            ? string.Join(nl, errorItems)
            : "- 未检测到结构化错误。";

        // ── 当前工作状态：最后一条非噪声消息 ──
        var lastMessage = nonNoise.LastOrDefault();
        var statusSection = lastMessage is null
            ? "- 后续上下文应结合最近未压缩消息继续执行。"
            : $"- 最后一条消息（[{lastMessage.Role}] #{lastMessage.Sequence}）：{TruncateBySentence(lastMessage.Content, 200)}";

        // ── 明确的下一步：最近一条用户请求 ──
        var lastUser = nonNoise.LastOrDefault(m => IsUserRole(m.Role));
        var nextSection = lastUser is null
            ? "- 继续根据用户最新请求推进。"
            : $"- 用户最近请求：{TruncateBySentence(lastUser.Content, 200)}";

        var summary = $"""
<compact_summary>
## 用户目标
{goalSection}

## 已完成事项
{completedSection}

## 关键决策
{decisionSection}

## 涉及文件和代码位置
{locationSection}

## 工具调用与重要输出
{toolSection}

## 错误、阻塞与修复
{errorSection}

## 当前工作状态
{statusSection}

## 明确的下一步
{nextSection}

## 保留的用户偏好和约束
{preferenceSection}

## Memory Notes
{memoryNotesSection}
</compact_summary>
""";

        return Task.FromResult(summary);
    }

    /// <summary>
    /// 噪声过滤：跳过 duplicate 占位、/yolo 命令与 Runtime mode 切换的系统消息。
    /// </summary>
    private static bool IsNoise(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return true;

        var trimmed = content.Trim();
        if (trimmed.Equals("/yolo", StringComparison.OrdinalIgnoreCase))
            return true;
        if (content.Contains(RuntimeDispatchMarkers.DuplicateMessagePlaceholder, StringComparison.OrdinalIgnoreCase))
            return true;
        if (content.Contains(RuntimeDispatchMarkers.DuplicateMessagePlaceholderLegacyHyphen, StringComparison.OrdinalIgnoreCase))
            return true;
        if (content.TrimStart().StartsWith("Runtime mode is now Yolo", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static bool IsUserRole(string role) =>
        string.Equals(role, "user", StringComparison.OrdinalIgnoreCase);

    private static bool IsAgentRole(string role) =>
        string.Equals(role, "agent", StringComparison.OrdinalIgnoreCase)
        || string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 结构化事实抽取：Windows 绝对路径（路径类去重最多 15 条）、file:line 标记、commit 短哈希。
    /// </summary>
    private static ExtractedFacts ExtractFacts(IEnumerable<ContextCompactionMessage> messages)
    {
        var paths = new List<string>();
        var fileLines = new List<string>();
        var commits = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFileLines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCommits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var message in messages)
        {
            var content = message.Content ?? string.Empty;

            foreach (Match match in WindowsPathRegex.Matches(content))
            {
                var path = TrimTrailingPunctuation(match.Value);
                if (path.Length >= 3 && seenPaths.Add(path))
                    paths.Add(path);
            }

            foreach (Match match in FileLineRegex.Matches(content))
            {
                if (seenFileLines.Add(match.Value))
                    fileLines.Add(match.Value);
            }

            foreach (Match match in CommitHashRegex.Matches(content))
            {
                if (!HasCommitContext(content, match))
                    continue;

                var hash = match.Value.ToLowerInvariant();
                if (seenCommits.Add(hash))
                    commits.Add(hash);
            }
        }

        return new ExtractedFacts(
            paths.Take(MaxPathFacts).ToList(),
            fileLines,
            commits);
    }

    /// <summary>判断 7-12 位十六进制串附近是否出现 commit/提交/push 等提交语境。</summary>
    private static bool HasCommitContext(string content, Match match)
    {
        var start = Math.Max(0, match.Index - 40);
        var end = Math.Min(content.Length, match.Index + match.Length + 40);
        var context = content[start..end];
        return context.Contains("commit", StringComparison.OrdinalIgnoreCase)
            || context.Contains("提交", StringComparison.Ordinal)
            || context.Contains("push", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>信息密度评分：内容长度（上限 2000）+ 每个结构化事实 300 分 + Agent/assistant 角色优先加分。</summary>
    private static int ScoreMessage(ContextCompactionMessage message)
    {
        var content = message.Content ?? string.Empty;
        var score = Math.Min(content.Length, MaxContentScore);
        score += CountStructuredFacts(content) * FactScorePerMatch;
        if (IsAgentRole(message.Role))
            score += AgentRolePriorityBonus;
        return score;
    }

    private static int CountStructuredFacts(string content)
    {
        var count = WindowsPathRegex.Matches(content).Count;
        count += FileLineRegex.Matches(content).Count;
        foreach (Match match in CommitHashRegex.Matches(content))
        {
            if (HasCommitContext(content, match))
                count++;
        }

        return count;
    }

    /// <summary>
    /// 句子/换行边界截断：在极限内找最后一个 。！？!?\n，找不到时退回最后一个空白，
    /// 每条最多 maxChars 字符，只追加一次 …，禁止词中间硬切。
    /// </summary>
    private static string TruncateBySentence(string value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var text = value
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        if (text.Length <= maxChars)
            return text;

        var window = text[..maxChars];
        var boundary = -1;
        for (var i = window.Length - 1; i >= 0; i--)
        {
            var c = window[i];
            if (c is '。' or '！' or '？' or '!' or '?' or '\n')
            {
                boundary = i;
                break;
            }
        }

        if (boundary < 0)
        {
            for (var i = window.Length - 1; i >= 0; i--)
            {
                if (char.IsWhiteSpace(window[i]))
                {
                    boundary = i;
                    break;
                }
            }
        }

        var cut = boundary > 0 ? boundary + 1 : maxChars;
        return window[..cut] + "…";
    }

    private static string TrimTrailingPunctuation(string value) =>
        value.Trim().TrimEnd('.', ',', ';', ':', ')', ']', '}', '，', '。', '；', '、');

    private sealed record ExtractedFacts(
        IReadOnlyList<string> Paths,
        IReadOnlyList<string> FileLines,
        IReadOnlyList<string> Commits);
}
