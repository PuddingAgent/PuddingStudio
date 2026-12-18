using System.Diagnostics;
using PuddingCode.Models;

namespace PuddingRuntime.Services;

/// <summary>
/// Collects the per-turn timing checkpoints the diagnostics UI needs.
/// <para>
/// Two clocks are reported deliberately and never mixed:
/// local checkpoints are relative to turn submit, while provider TTFT is relative to the
/// actual HTTP dispatch observed by the gateway. A value that was never observed stays
/// null so consumers can render "not collected" instead of a fake zero.
/// </para>
/// </summary>
internal sealed class AgentTurnTimingCollector : IDisposable
{
    internal HarnessTurnCollector? Audit { get; set; }
    public long? LlmPrepareMs { get; private set; }
    private long _compactionBeforePrepare;

    public void BeginPrepare() => _compactionBeforePrepare = CompactionMs ?? 0;

    // The prepare stopwatch encloses synchronous compaction. Charge its duration only once.
    public void EndPrepare(long elapsedMs)
    {
        var compaction = (CompactionMs ?? 0) - _compactionBeforePrepare;
        LlmPrepareMs = (LlmPrepareMs ?? 0) + Math.Max(0, elapsedMs - compaction);
    }

    public void Dispose()
    {
        EndModelCall();
        Audit?.Finish(this);
        Audit = null;
    }

    private readonly TimeProvider? _clock;
    private readonly long _turnStartedAt;
    private long _modelCallStartedAt;
    private long _modelTotalMs;
    private long _toolTotalMs;
    private bool _contentFrameObserved;

    public AgentTurnTimingCollector(TimeProvider? clock = null)
    {
        _clock = clock;
        _turnStartedAt = clock?.GetTimestamp() ?? Stopwatch.GetTimestamp();
    }

    /// <summary>Wall-clock start of this turn (used for cross-process correlation only).</summary>
    public DateTimeOffset TurnStartedAtUtc { get; } = DateTimeOffset.UtcNow;

    /// <summary>Duration of loading/persisting the session history before the loop.</summary>
    public long? HistoryLoadMs { get; set; }

    /// <summary>Duration of the Agent context pipeline assembly (static/tools/skills/memory layers).</summary>
    public long? ContextAssembleMs { get; set; }

    /// <summary>Per-stage context pipeline durations (stage → ms), when the pipeline reported them.</summary>
    public IReadOnlyDictionary<string, long>? ContextStagesMs { get; set; }

    /// <summary>Duration of resolving the effective LLM configuration.</summary>
    public long? LlmConfigResolveMs { get; set; }

    /// <summary>Duration of building the tool specification sent to the provider.</summary>
    public long? ToolBuildMs { get; set; }

    /// <summary>Elapsed ms when the first context frame was ready to be streamed.</summary>
    public long? ContextReadyMs { get; private set; }

    /// <summary>Elapsed ms when the first provider call was handed to the LLM invocation layer.</summary>
    public long? ModelDispatchMs { get; private set; }

    /// <summary>Provider-reported time from HTTP dispatch to response headers (first call with data).</summary>
    public long? ProviderHeadersMs { get; private set; }

    /// <summary>Provider TTFT: HTTP dispatch to first non-empty model delta (reasoning/content/tool).</summary>
    public long? ProviderTtftMs { get; private set; }

    /// <summary>How <see cref="ProviderTtftMs"/> was measured: provider dispatch clock or local fallback.</summary>
    public string? ProviderTtftSource { get; private set; }

    /// <summary>Provider-relative time to the first reasoning delta.</summary>
    public long? ProviderFirstReasoningMs { get; private set; }

    /// <summary>Provider-relative time to the first content delta.</summary>
    public long? ProviderFirstContentMs { get; private set; }

    /// <summary>Provider-relative time to the first tool-call delta.</summary>
    public long? ProviderFirstToolDeltaMs { get; private set; }

    /// <summary>End-to-end (turn submit) time until the first assistant content frame was emitted.</summary>
    public long? FirstContentFrameMs { get; private set; }

    /// <summary>Total time spent inside provider streams (all rounds).</summary>
    public long ModelMs => _modelTotalMs;

    /// <summary>
    /// 同步（硬保护）压缩累计耗时。ADR-095 §6.3：压缩是串行阶段，必须能解释「受理→首增量」，
    /// 但它**不是**主模型耗时，因此不计入 <see cref="ModelMs"/>。
    /// 从未观察到任何同步压缩时为 null（不用 0 掩盖）。
    /// </summary>
    public long? CompactionMs { get; private set; }

    /// <summary>本 Turn 内 warm-prefix 压缩尝试次数（含延期、失败与无收益）。</summary>
    public int CompactionAttempts { get; private set; }

    /// <summary>被移出发送关键路径的软维护次数（延期，不是失败，也不是"已压缩"）。</summary>
    public int DeferredSoftCompactions { get; private set; }

    /// <summary>真正替换历史（applied）的同步压缩次数。</summary>
    public int AppliedCompactions { get; private set; }

    /// <summary>
    /// 本轮 dispatch 内因**出站硬预算**裁剪请求副本的轮数（0 = 从未裁剪）。
    /// 这是**请求副本**裁剪，不是持久摘要压缩：完整会话记录仍然保留。
    /// </summary>
    public int RequestTrimmedRounds { get; private set; }

    /// <summary>被裁剪的消息总数（各轮累加）；同样只是本次出站副本的裁剪量。</summary>
    public int RequestTrimmedMessages { get; private set; }

    /// <summary>首次裁剪发生的时刻（相对提交）；从未裁剪时为 null（不用 0 掩盖）。</summary>
    public long? FirstRequestTrimMs { get; private set; }

    /// <summary>
    /// 记录一次出站请求副本裁剪（硬预算保护）。与 <see cref="RegisterCompactionAttempt"/> 分开：
    /// 前者是「这一次请求少带了旧上下文」，后者是「会话历史真的被摘要替换了」。
    /// </summary>
    public void RegisterRequestTrim(int removedMessages)
    {
        if (removedMessages <= 0)
            return;

        RequestTrimmedRounds++;
        Audit?.Change("pruning");
        RequestTrimmedMessages += removedMessages;
        FirstRequestTrimMs ??= ElapsedMs;
    }

    /// <summary>
    /// 记录一次 warm-prefix 压缩尝试的归因事实。
    /// </summary>
    /// <param name="durationMs">
    /// 同步摘要实际耗时；延期/未发生摘要调用时传 null（阶段未观察），不传 0 冒充已测量。
    /// </param>
    /// <param name="applied">是否真正替换了历史。</param>
    /// <param name="deferredSoft">是否为「软维护延期」。</param>
    public void RegisterCompactionAttempt(long? durationMs, bool applied, bool deferredSoft)
    {
        CompactionAttempts++;
        if (deferredSoft)
            DeferredSoftCompactions++;
        if (applied)
        {
            AppliedCompactions++;
            Audit?.Change("compaction");
        }
        if (durationMs is { } measured)
            CompactionMs = (CompactionMs ?? 0) + measured;
    }

    /// <summary>Total time spent executing tools (all calls).</summary>
    public long ToolMs => _toolTotalMs;

    /// <summary>Provider stream invocations in this turn.</summary>
    public int ModelCalls { get; private set; }

    /// <summary>Tool invocations counted by the caller.</summary>
    public int ToolCalls { get; private set; }

    /// <summary>Elapsed ms when the turn reached its terminal state.</summary>
    public long? CompletedMs { get; private set; }

    /// <summary>Current elapsed ms since turn submit.</summary>
    public long ElapsedMs => _clock is not null
        ? (long)_clock.GetElapsedTime(_turnStartedAt).TotalMilliseconds
        : Elapsed(_turnStartedAt, Stopwatch.GetTimestamp());

    public void MarkContextReady() => ContextReadyMs ??= ElapsedMs;

    /// <summary>Start a provider stream call and remember the local dispatch instant.</summary>
    public void BeginModelCall()
    {
        _modelCallStartedAt = Stopwatch.GetTimestamp();
        ModelCalls++;
        ModelDispatchMs ??= ElapsedMs;
    }

    /// <summary>Finish the current provider stream call and accumulate its wall duration.</summary>
    public void EndModelCall()
    {
        if (_modelCallStartedAt == 0)
            return;

        _modelTotalMs += Elapsed(_modelCallStartedAt, Stopwatch.GetTimestamp());
        _modelCallStartedAt = 0;
    }

    /// <summary>
    /// Observe a provider delta. Provider-relative fields come from the gateway; when a
    /// gateway does not report them, the local model-call clock is used as a clearly
    /// attributable fallback (it then includes request build and transport).
    /// Returns true exactly once: when provider TTFT became known.
    /// </summary>
    public bool ObserveProviderDelta(StreamDelta delta)
    {
        if (ProviderHeadersMs is null && delta.ProviderHeadersMs is { } headersMs)
            ProviderHeadersMs = headersMs;

        var providerRelative = delta.ProviderDispatchElapsedMs
            ?? (_modelCallStartedAt == 0 ? null : Elapsed(_modelCallStartedAt, Stopwatch.GetTimestamp()));
        var hasReasoning = !string.IsNullOrEmpty(delta.ReasoningDelta);
        var hasContent = !string.IsNullOrEmpty(delta.ContentDelta);
        var hasToolDelta = delta.ToolCallIndex.HasValue;

        if (hasReasoning && ProviderFirstReasoningMs is null)
            ProviderFirstReasoningMs = providerRelative;
        if (hasContent && ProviderFirstContentMs is null)
            ProviderFirstContentMs = providerRelative;
        if (hasToolDelta && ProviderFirstToolDeltaMs is null)
            ProviderFirstToolDeltaMs = providerRelative;

        if (ProviderTtftMs is not null
            || providerRelative is null
            || (!hasReasoning && !hasContent && !hasToolDelta))
        {
            return false;
        }

        ProviderTtftMs = providerRelative;
        ProviderTtftSource = delta.ProviderDispatchElapsedMs is not null
            ? "provider_dispatch"
            : "local_model_call";
        return true;
    }

    /// <summary>Record the moment the first assistant content frame is emitted.</summary>
    public void MarkFirstContentFrame()
    {
        if (_contentFrameObserved)
            return;

        _contentFrameObserved = true;
        FirstContentFrameMs = ElapsedMs;
    }

    /// <summary>Register one executed tool call with its measured duration.</summary>
    public void RegisterToolCall(long durationMs)
    {
        ToolCalls++;
        if (durationMs > 0)
            _toolTotalMs += durationMs;
    }

    public void MarkCompleted() => CompletedMs ??= ElapsedMs;

    /// <summary>Build the JSON payload emitted with the terminal <c>done</c> frame.</summary>
    public IReadOnlyDictionary<string, object?> ToPayload() => new Dictionary<string, object?>
    {
        ["turnStartedAtUtc"] = TurnStartedAtUtc,
        ["historyLoadMs"] = HistoryLoadMs,
        ["contextAssembleMs"] = ContextAssembleMs,
        ["contextStagesMs"] = ContextStagesMs,
        ["llmConfigResolveMs"] = LlmConfigResolveMs,
        ["llmPrepareMs"] = LlmPrepareMs,
        ["toolBuildMs"] = ToolBuildMs,
        ["contextReadyMs"] = ContextReadyMs,
        ["modelDispatchMs"] = ModelDispatchMs,
        ["providerHeadersMs"] = ProviderHeadersMs,
        ["providerTtftMs"] = ProviderTtftMs,
        ["providerTtftSource"] = ProviderTtftSource ?? "unavailable",
        ["providerFirstReasoningMs"] = ProviderFirstReasoningMs,
        ["providerFirstContentMs"] = ProviderFirstContentMs,
        ["providerFirstToolDeltaMs"] = ProviderFirstToolDeltaMs,
        ["firstContentFrameMs"] = FirstContentFrameMs,
        ["modelMs"] = ModelMs,
        ["compactionMs"] = CompactionMs,
        ["compactionAttempts"] = CompactionAttempts,
        ["deferredSoftCompactions"] = DeferredSoftCompactions,
        ["appliedCompactions"] = AppliedCompactions,
        ["requestTrimmedRounds"] = RequestTrimmedRounds,
        ["requestTrimmedMessages"] = RequestTrimmedMessages,
        ["firstRequestTrimMs"] = FirstRequestTrimMs,
        ["toolMs"] = ToolMs,
        ["modelCalls"] = ModelCalls,
        ["toolCalls"] = ToolCalls,
        ["completedMs"] = CompletedMs,
    };

    private static long Elapsed(long startedAt, long endedAt)
        => (long)((endedAt - startedAt) * 1000.0 / Stopwatch.Frequency);
}
