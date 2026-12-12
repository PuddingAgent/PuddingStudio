using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingCode.Platform;
using PuddingContextPruning;

namespace PuddingRuntime.Services;

public sealed record LlmRequestBudgetResult(
    IReadOnlyList<ChatMessage> Messages,
    ContextUsageSnapshot Snapshot,
    int EffectiveInputLimit,
    int RemovedMessageCount);

/// <summary>软压缩结果：携带压缩前估算，供运行事件与日志归档。</summary>
/// <param name="Snapshot">**移除后、尚未加入摘要**的保留侧测量。它不是提交后的真实值。</param>
/// <param name="InitialSnapshot">
/// 压缩前（即本次要发出的请求）的完整测量。调用方应把它发布为 session 的
/// <c>currentPreparedRequest</c>，否则请求级归因会取到「移除后」的形状
/// （诊断 2026-10-07 §5.1 的归因缺陷）。
/// </param>
public sealed record LlmSoftCompactionResult(
    IReadOnlyList<ChatMessage> Messages,
    ContextUsageSnapshot Snapshot,
    int EffectiveInputLimit,
    bool Compacted,
    int RemovedMessageCount,
    int InitialUsedTokens,
    int InitialMessageCount,
    ContextUsageSnapshot InitialSnapshot);

/// <summary>
/// 超限请求的「不可裁剪地板」分解（原始估算口径：不含 provider 校准比）。
/// 目的：把不可归因的硬悬崖变成可归因的失败——到底是 system 提示词、工具定义、
/// 受保护尾部，还是仍可裁剪的候选历史把请求撑爆的。
/// </summary>
public sealed record LlmInputBudgetBreakdown(
    int SystemMessageTokens,
    int ToolDefinitionTokens,
    int ProtectedTailTokens,
    int RemovableCandidateTokens);

/// <summary>
/// 有效输入上限的推导分量（原始口径，不含 provider 校准比）。
/// 目的：区分两种诊断含义完全相反的失败 ——
/// ①「历史真的太大」；②「模型配置装不下自己预留的输出」，此时 limit 会被夹到 1。
/// 2026-11-25 取自真实数据：<c>sub_agent_runs</c> id=1030 报
/// <c>estimated=18154, limit=1</c> —— 18k 输入在任何一个现代窗口里都算不上大，
/// 是 limit 本身坏了。旧文案把这种情形说成「请求太大」，会把运维引向裁历史这条错路。
/// </summary>
/// <param name="ContextWindow">模型登记的上下文窗口；null 表示未登记（不做窗口推导）。</param>
/// <param name="ReservedOutput">本轮真实申请的输出预留（不是模型能力上限）。</param>
/// <param name="SafetyBuffer">为估算误差预留的缓冲。</param>
/// <param name="ProviderLimit">provider 侧输入上限与 WorkUnit 容量取小后的值。</param>
/// <param name="DerivedContextLimit">窗口推导出的上限（已做 <c>max(1, …)</c> 夹取）；null 表示未做窗口推导。</param>
public sealed record LlmInputLimitDerivation(
    int? ContextWindow,
    int ReservedOutput,
    int SafetyBuffer,
    int ProviderLimit,
    int? DerivedContextLimit)
{
    /// <summary>
    /// 结构矛盾判据 —— 不是阈值猜测：窗口减去预留输出与安全缓冲后不足 1，
    /// 说明这个模型连自己的预留输出都装不下。此时该改模型配置，而不是继续裁历史。
    /// 比较表达式真源在 <see cref="LlmTokenBudgetDefaults.LeavesNoInputRoom"/>，
    /// 与配置加载期的拒绝判据共用，避免两处边界值各写一遍。
    /// </summary>
    public bool WindowCannotCoverReservedOutput =>
        ContextWindow is > 0
        && LlmTokenBudgetDefaults.LeavesNoInputRoom(ContextWindow.Value, ReservedOutput, SafetyBuffer);
}

public sealed class LlmInputBudgetExceededException : InvalidOperationException
{
    public LlmInputBudgetExceededException(int estimatedTokens, int effectiveInputLimit)
        : this(estimatedTokens, effectiveInputLimit, breakdown: null, limitDerivation: null)
    {
    }

    public LlmInputBudgetExceededException(
        int estimatedTokens,
        int effectiveInputLimit,
        LlmInputBudgetBreakdown? breakdown,
        LlmInputLimitDerivation? limitDerivation = null)
        : base(BuildMessage(estimatedTokens, effectiveInputLimit, breakdown, limitDerivation))
    {
        EstimatedTokens = estimatedTokens;
        EffectiveInputLimit = effectiveInputLimit;
        Breakdown = breakdown;
        LimitDerivation = limitDerivation;
    }

    public int EstimatedTokens { get; }
    public int EffectiveInputLimit { get; }

    /// <summary>不可裁剪地板分解；null 表示调用方未提供分解（两参构造保持既有文案不变）。</summary>
    public LlmInputBudgetBreakdown? Breakdown { get; }

    /// <summary>有效上限的推导分量；null 表示调用方未提供。</summary>
    public LlmInputLimitDerivation? LimitDerivation { get; }

    private static string BuildMessage(
        int estimatedTokens,
        int effectiveInputLimit,
        LlmInputBudgetBreakdown? breakdown,
        LlmInputLimitDerivation? limitDerivation)
    {
        // 既有前缀保持不变（现有日志/告警文案依赖它），只在其后追加分解信息。
        var message = $"LLM request input is too large after history trimming: estimated={estimatedTokens}, limit={effectiveInputLimit}.";
        if (breakdown is not null)
        {
            message = message
                + " breakdown(rawEstimate):"
                + $" systemMessages={breakdown.SystemMessageTokens},"
                + $" toolDefinitions={breakdown.ToolDefinitionTokens},"
                + $" protectedTail={breakdown.ProtectedTailTokens},"
                + $" removableCandidates={breakdown.RemovableCandidateTokens}"
                + " (protectedTail = messages history trimming may never remove).";
        }

        if (limitDerivation is not null)
        {
            message = message
                + " limitDerivation:"
                + $" contextWindow={FormatOptional(limitDerivation.ContextWindow)},"
                + $" reservedOutput={limitDerivation.ReservedOutput},"
                + $" safetyBuffer={limitDerivation.SafetyBuffer},"
                + $" providerLimit={limitDerivation.ProviderLimit},"
                + $" derivedContextLimit={FormatOptional(limitDerivation.DerivedContextLimit)}.";

            // 只在结构矛盾确实成立时才下结论，不猜。
            if (limitDerivation.WindowCannotCoverReservedOutput)
            {
                message = message
                    + " The model context window cannot accommodate its own reserved output plus the safety buffer;"
                    + " fix the model configuration (context window / max output tokens) instead of trimming history.";
            }
        }

        return message;
    }

    private static string FormatOptional(int? value) => value?.ToString() ?? "<unset>";
}

/// <summary>
/// Applies the provider/model input budget to the final message and tool payload
/// immediately before an LLM request is sent.
/// </summary>
public static partial class LlmRequestBudgetGuard
{
    /// <summary>
    /// 为 token 估算误差预留的缓冲。数字真源在
    /// <see cref="LlmTokenBudgetDefaults.SafetyBufferTokens"/>（PuddingCore），
    /// 与配置加载期校验共用。
    /// </summary>
    public const int DefaultSafetyBufferTokens = LlmTokenBudgetDefaults.SafetyBufferTokens;
    private const int ProtectedTailMessages = 8;

    [GeneratedRegex(@"Range\s+of\s+input\s+length\s+should\s+be\s+\[\s*1\s*,\s*(?<max>[0-9_]+)\s*\]", RegexOptions.IgnoreCase)]
    private static partial Regex InputLengthRangeRegex();

    /// <summary>
    /// DeepSeek（及同文案的 OpenAI-compatible provider）在请求超过窗口时返回：
    /// <c>This model's maximum context length is 1048576 tokens. However, you requested ...</c>。
    /// 该文案不含 "Range of input length" 形态；不解析它会让 provider 输入上限恢复逻辑永远不触发
    /// （2026-10-17 事故：两次 1.68M token 请求均未被识别为 provider 输入拒绝）。
    /// </summary>
    [GeneratedRegex(@"(?:maximum|max)\s+context\s+length\s+is\s+(?<max>[0-9][0-9,_]*)\s*tokens", RegexOptions.IgnoreCase)]
    private static partial Regex ContextLengthMessageRegex();

    public static int ResolveEffectiveInputLimit(
        LlmConfig? config,
        int safetyBufferTokens = DefaultSafetyBufferTokens,
        long? workUnitInputCapacity = null)
        => ResolveEffectiveInputLimitWithDerivation(config, safetyBufferTokens, workUnitInputCapacity).Limit;

    /// <summary>
    /// 与 <see cref="ResolveEffectiveInputLimit"/> **同一算法**，额外带出推导分量。
    /// 拆成两个入口是为了保持单一实现：若失败路径自己重算一遍，报出的数字就可能
    /// 与真正生效的那个不一致，而那正是要诊断的东西。
    /// 成功路径仍只用轻量的 int 入口（不需要这些数字）。
    /// </summary>
    public static (int Limit, LlmInputLimitDerivation Derivation) ResolveEffectiveInputLimitWithDerivation(
        LlmConfig? config,
        int safetyBufferTokens = DefaultSafetyBufferTokens,
        long? workUnitInputCapacity = null)
    {
        var providerLimit = config?.MaxInputTokens is > 0
            ? config.MaxInputTokens.Value
            : int.MaxValue;
        if (workUnitInputCapacity is > 0)
            providerLimit = Math.Min(providerLimit, (int)Math.Min(int.MaxValue, workUnitInputCapacity.Value));

        var safetyBuffer = Math.Max(0, safetyBufferTokens);
        var requestedOutput = LlmReplyBudget.ResolveReservedTokens(config?.MaxOutputTokens);

        if (config?.MaxContextTokens is not > 0)
        {
            return (providerLimit, new LlmInputLimitDerivation(
                ContextWindow: null,
                ReservedOutput: requestedOutput,
                SafetyBuffer: safetyBuffer,
                ProviderLimit: providerLimit,
                DerivedContextLimit: null));
        }

        var contextWindow = config.MaxContextTokens.Value;
        // 预留 = 本轮真实申请的输出上限（min(登记值, 单轮上限)），不是模型登记的最大输出能力：
        // 资源池登记的是能力上限（deepseek-flash 393,216），拿它当预留会白锁 39% 窗口。
        var contextDerivedLimit = Math.Max(1, contextWindow - requestedOutput - safetyBuffer);
        var limit = Math.Max(1, Math.Min(contextDerivedLimit, providerLimit));
        return (limit, new LlmInputLimitDerivation(
            ContextWindow: contextWindow,
            ReservedOutput: requestedOutput,
            SafetyBuffer: safetyBuffer,
            ProviderLimit: providerLimit,
            DerivedContextLimit: contextDerivedLimit));
    }

    /// <param name="evictOversizedToolPayloads">
    /// 超限时是否先做一次有界「载荷驱逐」（默认开启）：只截断 <see cref="ChatRole.Tool"/> 的超大载荷，
    /// 不动 System / User 消息、也不删除任何消息。关闭时行为回到旧的硬悬崖（直接抛错）。
    /// </param>
    /// <param name="logger">可选：驱逐真正发生时写一条 Warning 日志（条数 + 回收 token 估算）。</param>
    /// <param name="deterministicPruneEnabled">
    /// 输入**已超限**时是否先跑一次零 LLM 的确定性载荷剪枝（默认开启）：只动受保护尾部之外的
    /// Tool 结果与工具参数，回收量低于组件地板（2000 tokens / 5%）时整份回退。
    /// 未超限时一律不跑 —— 改写历史会让 warm prefix 失效，而省下的量远不足以回本
    /// （经济账见方法体内注释）。传 <c>false</c> 即逐字回到接入前的行为。
    /// </param>
    public static LlmRequestBudgetResult Prepare(
        ContextUsageSnapshotStore usageStore,
        string sessionId,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools,
        LlmConfig? config,
        int safetyBufferTokens = DefaultSafetyBufferTokens,
        long? workUnitInputCapacity = null,
        bool evictOversizedToolPayloads = true,
        ILogger? logger = null,
        // R1：准备即发布，因此必须带上这次请求的身份（invocation/attempt），
        // 否则它的 Provider usage 配不到自己那条冻结记录，只能进未配对账本。
        string purpose = LlmCallPurposes.Agent,
        string? invocationId = null,
        string? attemptId = null,
        bool deterministicPruneEnabled = true)
    {
        ArgumentNullException.ThrowIfNull(usageStore);

        var working = messages.ToList();
        var initialCount = working.Count;
        var (effectiveInputLimit, limitDerivation) =
            ResolveEffectiveInputLimitWithDerivation(config, safetyBufferTokens, workUnitInputCapacity);

        var snapshot = usageStore.CaptureLlmRequest(
            sessionId,
            working,
            tools,
            config?.ModelId,
            purpose,
            invocationId,
            attemptId,
            config?.Protocol);

        // S5：零 LLM 确定性剪枝 —— 只在「已经超限」时做，且必须在删消息 / 驱逐载荷之前。
        //
        // 经济账（真实计量 2026-10-23，本会话近 200 条请求）：
        //   prompt ≈ 87,159 tokens，cacheHit ≈ 86%，反推 miss/hit 单价 ≈ 0.1076 / 0.0400 元/M。
        //   改写历史会让整段 warm prefix 失效一次，成本 = prompt × (miss − hit)；
        //   而每省 1 token 只赚 hit 价 ⇒ 需省 R* = prompt × (miss − hit)/hit ≈ 147,000 tokens 才回本，
        //   而剪枝单条 bounded 预览最多省 ~1,515 tokens。⇒ 未超限时剪枝是净亏。
        // 超限轮次本来就要删历史 / 驱逐载荷（前缀必然作废），此时剪枝成本为零、收益为正，
        // 因此放在「首次测量之后、删消息之前」：先用无损手段救，再动有损手段。
        if (deterministicPruneEnabled && snapshot.UsedTokens > effectiveInputLimit)
        {
            var pruned = DeterministicPayloadCompaction.TryApply(working);
            if (pruned.Changed)
            {
                working = pruned.Messages as List<ChatMessage> ?? pruned.Messages.ToList();
                snapshot = usageStore.CaptureLlmRequest(
                    sessionId,
                    working,
                    tools,
                    config?.ModelId,
                    purpose,
                    invocationId,
                    attemptId,
                    config?.Protocol);
                logger?.LogInformation(
                    "[LlmRequestBudgetGuard:DeterministicPrune] session={SessionId} deduplicated={Deduplicated} summarized={Summarized} truncatedArguments={TruncatedArguments} reclaimedTokens={Reclaimed} before={Before} after={After} limit={Limit}",
                    sessionId,
                    pruned.Stats.DeduplicatedToolResults,
                    pruned.Stats.SummarizedToolResults,
                    pruned.Stats.TruncatedToolArguments,
                    pruned.Stats.ReclaimedTokens,
                    pruned.Stats.BeforeTokens,
                    pruned.Stats.AfterTokens,
                    effectiveInputLimit);
            }
        }

        while (snapshot.UsedTokens > effectiveInputLimit && RemoveOldestConversationUnit(working))
        {
            working = LlmMessageSequenceNormalizer.Normalize(working).Messages.ToList();
            snapshot = usageStore.CaptureLlmRequest(
                sessionId,
                working,
                tools,
                config?.ModelId,
                purpose,
                invocationId,
                attemptId,
                config?.Protocol);
        }

        // 超限时不立刻抛错：先做一次（仅一次）有界「载荷驱逐」——
        // 把 Role=Tool 的超大载荷换成「头部摘要 + 截断标记」，给本次请求一次可挽救的机会。
        // 只动载荷、不动角色、不删消息，因此 RemovedMessageCount 语义不受影响。
        if (snapshot.UsedTokens > effectiveInputLimit && evictOversizedToolPayloads)
        {
            var evictedPayloadCount = EvictOversizedToolPayloads(working, sessionId);
            if (evictedPayloadCount > 0)
            {
                // 刻意不调用 LlmMessageSequenceNormalizer：载荷驱逐不增不删消息，
                // 规范化反而会把「没有配对 assistant tool-call 的 Tool 消息」当孤儿丢弃。
                var reMeasured = usageStore.CaptureLlmRequest(
                    sessionId,
                    working,
                    tools,
                    config?.ModelId,
                    purpose,
                    invocationId,
                    attemptId,
                    config?.Protocol);
                logger?.LogWarning(
                    "[LlmRequestBudgetGuard:PayloadEviction] session={SessionId} evictedToolPayloads={Evicted} reclaimedTokens={Reclaimed} estimatedBefore={EstimatedBefore} estimatedAfter={EstimatedAfter} limit={Limit}",
                    sessionId,
                    evictedPayloadCount,
                    Math.Max(0, snapshot.UsedTokens - reMeasured.UsedTokens),
                    snapshot.UsedTokens,
                    reMeasured.UsedTokens,
                    effectiveInputLimit);
                snapshot = reMeasured;
            }
        }

        // 驱逐后仍超限 ⇒ fail-closed 保持不变，但异常自带「不可裁剪地板」分解
        // 与上限推导分量（后者用来区分「历史太大」与「模型配置装不下自己的预留输出」）。
        if (snapshot.UsedTokens > effectiveInputLimit)
            throw new LlmInputBudgetExceededException(
                snapshot.UsedTokens,
                effectiveInputLimit,
                BuildBreakdown(working, sessionId, snapshot, config?.ModelId),
                limitDerivation);

        return new LlmRequestBudgetResult(
            working,
            snapshot,
            effectiveInputLimit,
            Math.Max(0, initialCount - working.Count));
    }

    /// <summary>
    /// 轮内软压缩：估算输入达到 triggerRatio × 有效上限即按会话单元驱逐最旧历史，
    /// 压到 targetRatio × 有效上限为止。与 <see cref="Prepare"/> 的硬悬崖不同，
    /// 本方法从不抛异常——压缩不动（如只剩受保护尾部）时原样返回。
    /// 2026-08-22 能耗修复：此前子代理路径只有硬悬崖（约 61 万 tokens），
    /// 上下文被养满才一次性裁剪，每轮重放 30-60 万 tokens。
    /// </summary>
    /// <param name="workUnitInputCapacity">
    /// 可选：WorkUnit 的输入容量上限。必须与出站 <see cref="Prepare"/> 使用同一参数，
    /// 否则软阈值分母宽于真实硬边界。null/非正数表示无该约束。
    /// </param>
    public static LlmSoftCompactionResult PrepareSoftCompaction(
        ContextUsageSnapshotStore usageStore,
        string sessionId,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools,
        LlmConfig? config,
        double triggerRatio = ContextCompactionDefaults.TriggerRatio,
        double targetRatio = 0.5,
        int safetyBufferTokens = DefaultSafetyBufferTokens,
        long? workUnitInputCapacity = null,
        int maxRequestTextBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(usageStore);

        // Historical API returns a candidate without a summary, not a committed context.
        // Selection belongs exclusively to ContextCandidateSelector through the Runtime adapter.
        var effectiveConfig = config;
        if (safetyBufferTokens != DefaultSafetyBufferTokens)
            effectiveConfig = (config ?? new LlmConfig()) with
            {
                MaxInputTokens = ResolveEffectiveInputLimit(config, safetyBufferTokens, workUnitInputCapacity),
            };
        if (WarmPrefixCompaction.TryCreatePlan(usageStore, sessionId, messages, messages, tools,
            effectiveConfig, triggerRatio, targetRatio, out var plan, workUnitInputCapacity,
            maxRequestTextBytes: maxRequestTextBytes) && plan is not null)
            return new(plan.RetainedMessages, plan.EstimatedRetainedSnapshot, plan.EffectiveInputLimit,
                true, plan.RemovedMessageCount, plan.InitialUsedTokens, messages.Count, plan.InitialSnapshot);
        var snapshot = usageStore.MeasureLlmRequest(sessionId, messages, tools, config?.ModelId, config?.Protocol);
        return new(messages, snapshot, ResolveEffectiveInputLimit(effectiveConfig, safetyBufferTokens, workUnitInputCapacity),
            false, 0, snapshot.UsedTokens, messages.Count, snapshot);
    }

    public static bool TryGetProviderMaxInputTokens(Exception exception, out int maxInputTokens)
        => TryGetProviderMaxInputTokens(exception.Message, out maxInputTokens);

    public static bool TryGetProviderMaxInputTokens(string? error, out int maxInputTokens)
    {
        maxInputTokens = 0;
        if (string.IsNullOrWhiteSpace(error))
            return false;

        var match = InputLengthRangeRegex().Match(error);
        if (!match.Success)
            match = ContextLengthMessageRegex().Match(error);

        return match.Success
            && TryParseProviderTokenLimit(match.Groups["max"].Value, out maxInputTokens);
    }

    private static bool TryParseProviderTokenLimit(string value, out int maxInputTokens)
    {
        maxInputTokens = 0;
        var normalized = value
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace(",", string.Empty, StringComparison.Ordinal)
            .Trim();
        return int.TryParse(normalized, out maxInputTokens) && maxInputTokens > 0;
    }

    private static bool RemoveOldestConversationUnit(List<ChatMessage> messages, int protectedTailMessages = ProtectedTailMessages)
    {
        var firstRemovable = messages.FindIndex(message => message.Role != ChatRole.System);
        if (firstRemovable < 0)
            return false;

        var protectedTailStart = ComputeProtectedTailStart(messages, firstRemovable, protectedTailMessages);
        if (firstRemovable >= protectedTailStart)
            return false;

        var removeEnd = firstRemovable + 1;
        while (removeEnd < messages.Count
            && messages[removeEnd].Role is not (ChatRole.User or ChatRole.System))
            removeEnd++;

        // Remove whole conversation units only. A tail boundary inside a tool
        // exchange cannot license deleting its call while retaining its result.
        if (removeEnd > protectedTailStart)
            return false;

        messages.RemoveRange(firstRemovable, Math.Max(1, removeEnd - firstRemovable));
        return true;
    }

    /// <summary>
    /// 受保护尾部起点：最后 <see cref="ProtectedTailMessages"/> 条消息，以及当前轮最后一条 User 消息
    /// 及其之后的内容，都不得被裁剪。与 <see cref="RemoveOldestConversationUnit"/> 的边界判定同源，
    /// 也用于超限异常的「不可裁剪地板」分解。
    /// </summary>
    private static int ComputeProtectedTailStart(List<ChatMessage> messages, int firstRemovable,
        int protectedTailMessages = ProtectedTailMessages)
    {
        // Direct trimming keeps eight messages. Semantic summarization can cover older
        // complete turns when that fixed tail itself exceeds the upload budget.
        // The current user turn and all its tool exchanges always remain protected.
        var protectedTailStart = Math.Max(firstRemovable, messages.Count - protectedTailMessages);
        var currentUser = messages.FindLastIndex(message => message.Role == ChatRole.User);
        if (currentUser >= 0)
            protectedTailStart = Math.Min(protectedTailStart, currentUser);
        return protectedTailStart;
    }

    /// <summary>
    /// 有界「载荷驱逐」：只截断 <see cref="ChatRole.Tool"/> 消息中超过 <see cref="MaxVerbatimToolPayloadBytes"/> 的正文，
    /// 替换为「头部摘要 + 截断标记」。
    /// 硬约束：绝不改写 System 消息、绝不改写任何 User 消息（含当前轮最后一条 User）、绝不删除消息；
    /// 被驱逐的只是载荷正文，消息本身（含 ToolCallId/ToolName 配对标识）仍在原位。
    /// </summary>
    /// <returns>被驱逐载荷的消息条数（不是被移除的消息条数）。</returns>
    private static int EvictOversizedToolPayloads(List<ChatMessage> messages, string sessionId)
    {
        var maxBytes = MaxVerbatimToolPayloadBytes;
        if (maxBytes <= 0)
            return 0;

        var evicted = 0;
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.Role != ChatRole.Tool)
                continue;

            var originalBytes = EstimateToolPayloadBytes(message);
            if (originalBytes <= maxBytes)
                continue;

            messages[i] = message with
            {
                Content = BuildPayloadTruncatedContent(message, sessionId, originalBytes, maxBytes),
            };
            evicted++;
        }

        return evicted;
    }

    /// <summary>
    /// 单条 Tool 消息的载荷尺寸（UTF-8 字节）：正文（tool_result/tool_output 的落点）+ 工具名/调用 id 元数据。
    /// </summary>
    private static int EstimateToolPayloadBytes(ChatMessage message)
        => Encoding.UTF8.GetByteCount(message.Content ?? string.Empty)
            + Encoding.UTF8.GetByteCount(message.ToolName ?? string.Empty)
            + Encoding.UTF8.GetByteCount(message.ToolCallId ?? string.Empty);

    /// <summary>
    /// 构造「头部摘要 + 截断标记」。文案与既有约定一致（见
    /// ContextCompactionService.BuildVerbatimTruncatedContent：标记注明原始大小，并提示完整内容
    /// 可在会话原始事件流 conversation_events 中查证）。那里的实现是 private 且作用于 MessageEntity，
    /// 本静态工具类无法复用，故此做最小本地等价实现。
    /// </summary>
    private static string BuildPayloadTruncatedContent(
        ChatMessage message,
        string sessionId,
        int originalBytes,
        int maxBytes)
    {
        var original = message.Content ?? string.Empty;
        var headChars = Math.Clamp(maxBytes / 4, 256, 4096);
        var head = original.Length <= headChars ? original : original[..headChars];
        var nl = Environment.NewLine;
        return head
            + $"{nl}{nl}--- [ContextCompaction 截断标记] 该消息原始内容过大（原始大小 {originalBytes} 字节），"
            + "未原样保留全文，完整内容仍可在会话原始事件流 conversation_events 中查证"
            + $"（session={sessionId}, tool={message.ToolName ?? "unknown"}, toolCallId={message.ToolCallId ?? "unknown"}）。---";
    }

    /// <summary>
    /// 计算超限请求的「不可裁剪地板」分解：system 消息 / 工具定义 / 受保护尾部 / 其余仍可裁剪候选。
    /// 工具定义 token 直接取最终快照的 <see cref="ContextUsageSnapshot.ToolDefinitionTokens"/>（快照已有该字段，
    /// 无需降级为「system/尾部/其余」三项）。
    /// 受保护尾部用一个**临时**快照 store 探针测量：CaptureLlmRequest 会把结果写回自身缓存，
    /// 用独立实例测量可避免污染真实会话的 outbound 快照。探针口径为未校准的原始估算。
    /// </summary>
    private static LlmInputBudgetBreakdown BuildBreakdown(
        List<ChatMessage> messages,
        string sessionId,
        ContextUsageSnapshot snapshot,
        string? modelId)
    {
        var protectedTailTokens = 0;
        var firstRemovable = messages.FindIndex(message => message.Role != ChatRole.System);
        if (firstRemovable >= 0)
        {
            var protectedTailStart = ComputeProtectedTailStart(messages, firstRemovable);
            var tail = messages
                .Skip(protectedTailStart)
                .Where(message => message.Role != ChatRole.System)
                .ToList();
            if (tail.Count > 0)
            {
                var probe = new ContextUsageSnapshotStore();
                protectedTailTokens = probe.CaptureLlmRequest(sessionId, tail, tools: null, modelId).UsedTokens;
            }
        }

        var systemTokens = snapshot.SystemMessageTokens;
        var toolDefinitionTokens = snapshot.ToolDefinitionTokens;
        var removableCandidateTokens = Math.Max(
            0,
            snapshot.RawEstimatedTokens - systemTokens - toolDefinitionTokens - protectedTailTokens);

        return new LlmInputBudgetBreakdown(
            systemTokens,
            toolDefinitionTokens,
            protectedTailTokens,
            removableCandidateTokens);
    }

    /// <summary>
    /// 单条 Tool 载荷的「原样保留」上限（字节）。直接引用仓内既有约定
    /// <see cref="ContextCompactionOptions.MaxVerbatimMessageBytes"/> 的默认值（16*1024），
    /// 保证与压缩侧 ApplyVerbatimSizeEviction 使用同一阈值口径；本静态工具类拿不到 Options 实例，
    /// 故在类型初始化时读取默认值（0/负数 ⇒ 禁用驱逐，与压缩侧语义一致）。
    /// </summary>
    private static readonly int MaxVerbatimToolPayloadBytes =
        new ContextCompactionOptions().MaxVerbatimMessageBytes;
}
