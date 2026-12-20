namespace PuddingRealtimeAgent;

/// <summary>
/// Classification of observed desktop input activity for target-window takeover detection (§5).
/// Explicitly distinguishes target window input, Pudding self-window input, unrelated windows,
/// and executor/injected inputs.
/// </summary>
public enum InputActivitySource
{
    Unknown = 0,
    TargetWindow,
    PuddingSelfWindow,
    UnrelatedWindow,
    ExecutorInjected,
}

/// <summary>Lightweight read-only input activity observation (reported by Desktop Shell or tests).</summary>
public sealed record InputActivityEvent(
    long WindowHandle,
    int ProcessId,
    bool IsInjected = false,
    bool IsExecutorOriginated = false,
    TimeSpan? ObservedAt = null,
    string? SourceLabel = null);

/// <summary>Decision produced by <see cref="TakeoverActivityClassifier"/> for a single input observation.</summary>
public sealed record TakeoverEvaluation(
    InputActivitySource Source,
    bool ShouldPause,
    string Reason,
    long WindowHandle,
    int ProcessId);

/// <summary>
/// Pure classifier for M3 target-window takeover (§5):
/// 1) Executor/injected input -> NEVER triggers takeover.
/// 2) Pudding self-window (clicking preview/confirm/stop) -> NEVER triggers takeover.
/// 3) Target window real user input -> triggers immediate takeover pause.
/// 4) Unrelated window input -> ignored without falsely pausing target session.
/// </summary>
public static class TakeoverActivityClassifier
{
    public static TakeoverEvaluation Evaluate(
        WindowIdentity targetWindow,
        InputActivityEvent activity,
        IReadOnlySet<long>? puddingWindowHandles = null,
        int? puddingProcessId = null)
    {
        ArgumentNullException.ThrowIfNull(targetWindow);
        ArgumentNullException.ThrowIfNull(activity);

        if (activity.IsExecutorOriginated || activity.IsInjected)
        {
            return new TakeoverEvaluation(
                InputActivitySource.ExecutorInjected,
                ShouldPause: false,
                Reason: activity.IsExecutorOriginated
                    ? "executor_originated_input_ignored"
                    : "injected_input_ignored",
                activity.WindowHandle,
                activity.ProcessId);
        }

        var isPuddingHandle = activity.WindowHandle > 0
            && puddingWindowHandles is not null
            && puddingWindowHandles.Contains(activity.WindowHandle)
            && activity.WindowHandle != targetWindow.Handle;

        var isPuddingProcess = puddingProcessId is > 0
            && activity.ProcessId == puddingProcessId.Value
            && activity.WindowHandle != targetWindow.Handle;

        if (isPuddingHandle || isPuddingProcess)
        {
            return new TakeoverEvaluation(
                InputActivitySource.PuddingSelfWindow,
                ShouldPause: false,
                Reason: "pudding_self_window_input_ignored",
                activity.WindowHandle,
                activity.ProcessId);
        }

        var matchesTargetHandle = activity.WindowHandle > 0 && activity.WindowHandle == targetWindow.Handle;
        var pidCompatible = activity.ProcessId <= 0 || activity.ProcessId == targetWindow.Pid;
        if (matchesTargetHandle && pidCompatible)
        {
            return new TakeoverEvaluation(
                InputActivitySource.TargetWindow,
                ShouldPause: true,
                Reason: "target_window_user_takeover",
                activity.WindowHandle,
                activity.ProcessId);
        }

        if (activity.WindowHandle > 0 || activity.ProcessId > 0)
        {
            return new TakeoverEvaluation(
                InputActivitySource.UnrelatedWindow,
                ShouldPause: false,
                Reason: "unrelated_window_input_ignored",
                activity.WindowHandle,
                activity.ProcessId);
        }

        return new TakeoverEvaluation(
            InputActivitySource.Unknown,
            ShouldPause: false,
            Reason: "unknown_input_source_ignored",
            activity.WindowHandle,
            activity.ProcessId);
    }
}

/// <summary>
/// Serialized stop acknowledgement returned by <see cref="RealtimeSessionCoordinator.InterruptWithAckAsync"/> (§5).
/// Explicitly states whether an action had already crossed the commit gate before stop arrived
/// and NEVER claims an already-submitted input was undone.
/// </summary>
public sealed record StopAckResult(
    InterruptReason Reason,
    int NewIntentVersion,
    bool DispatchClosed,
    bool HadInFlightCommittedAction,
    IReadOnlyList<string> CommittedActionIds,
    IReadOnlyList<string> PendingVerificationActionIds,
    TimeSpan? StopToDispatchCloseLatency,
    RealtimeSessionPhase Phase,
    string Message)
{
    public bool MayAlreadyBeCommitted => HadInFlightCommittedAction || PendingVerificationActionIds.Count > 0;
}

/// <summary>
/// Deterministic model of Push-To-Talk (PTT) release interacting with the 500 ms desktop quiet window
/// and 3000 ms maximum wait enforced by DesktopInputGap (§5 按住说话释放的空闲惩罚).
/// </summary>
public sealed record PttInputGapMeasurement(
    double PttReleasedAtMs,
    double DispatchCheckAtMs,
    double ElapsedSinceReleaseMs,
    double DesktopInputGapWaitMs,
    bool BlockedByContinuousActivity,
    string ExecutionPath,
    string Note);

public static class PttDesktopInputGapAnalyzer
{
    public const int QuietWindowMs = 500;
    public const int MaxWaitTimeoutMs = 3000;

    /// <summary>
    /// Computes the exact DesktopInputGap wait penalty when a native-input action (e.g. image_click)
    /// reaches DesktopInputGap after a PTT key/button release refreshed the system last-input timestamp.
    /// </summary>
    public static PttInputGapMeasurement MeasureNativeInputPenalty(
        double pttReleasedAtMs,
        double asrDrainMs,
        double preDispatchOverheadMs,
        double? subsequentUserActivityUntilMs = null)
    {
        var nonNegativeDrain = Math.Max(0, asrDrainMs);
        var nonNegativeOverhead = Math.Max(0, preDispatchOverheadMs);
        var checkAtMs = pttReleasedAtMs + nonNegativeDrain + nonNegativeOverhead;
        var deadlineMs = checkAtMs + MaxWaitTimeoutMs;

        var lastActivityMs = subsequentUserActivityUntilMs.HasValue
            ? Math.Max(pttReleasedAtMs, subsequentUserActivityUntilMs.Value)
            : pttReleasedAtMs;

        var elapsedAtCheckMs = Math.Max(0, checkAtMs - lastActivityMs);
        var quietAtMs = lastActivityMs + QuietWindowMs;

        if (quietAtMs > deadlineMs)
        {
            return new PttInputGapMeasurement(
                PttReleasedAtMs: pttReleasedAtMs,
                DispatchCheckAtMs: checkAtMs,
                ElapsedSinceReleaseMs: elapsedAtCheckMs,
                DesktopInputGapWaitMs: MaxWaitTimeoutMs,
                BlockedByContinuousActivity: true,
                ExecutionPath: "native_image_input",
                Note: "松开 PTT 后持续存在桌面输入，超过 3000ms 空闲等待上限，DesktopInputGap 拒绝投递（user_active）。");
        }

        var waitMs = Math.Max(0, quietAtMs - checkAtMs);
        var note = waitMs > 0
            ? $"松开 PTT 刷新全局输入时间，经 {nonNegativeDrain + nonNegativeOverhead:F0}ms 排空/规划后仍撞上 DesktopInputGap，额外等待 {waitMs:F0}ms。"
            : $"松开 PTT 后排空与前置耗时（{nonNegativeDrain + nonNegativeOverhead:F0}ms）已超过 500ms 空闲窗口，DesktopInputGap 额外等待 0ms。";

        return new PttInputGapMeasurement(
            PttReleasedAtMs: pttReleasedAtMs,
            DispatchCheckAtMs: checkAtMs,
            ElapsedSinceReleaseMs: elapsedAtCheckMs,
            DesktopInputGapWaitMs: waitMs,
            BlockedByContinuousActivity: false,
            ExecutionPath: "native_image_input",
            Note: note);
    }

    /// <summary>
    /// UIA control actions (e.g. scroll_down / set_value / expand) do not invoke native input DesktopInputGap.
    /// </summary>
    public static PttInputGapMeasurement MeasureUiaPath(
        double pttReleasedAtMs,
        double asrDrainMs,
        double preDispatchOverheadMs)
    {
        var elapsed = Math.Max(0, asrDrainMs) + Math.Max(0, preDispatchOverheadMs);
        return new PttInputGapMeasurement(
            PttReleasedAtMs: pttReleasedAtMs,
            DispatchCheckAtMs: pttReleasedAtMs + elapsed,
            ElapsedSinceReleaseMs: elapsed,
            DesktopInputGapWaitMs: 0,
            BlockedByContinuousActivity: false,
            ExecutionPath: "uia_control",
            Note: "UIA 控件路径不走原生键鼠 DesktopInputGap，空闲等待为 0ms（真机麦克风与真实应用响应耗时标为待测）。");
    }
}

/// <summary>
/// Configurable reference unit prices for realtime cost hints (§5 &amp; §7).
/// Values are transparent estimates for UI display and budget guardrails, not provider invoices.
/// </summary>
public sealed record CostPricingRates(
    decimal PerModelRequestBase = 0.0010m,
    decimal PerThousandInputTokens = 0.0005m,
    decimal PerThousandOutputTokens = 0.0015m,
    decimal PerOutboundImage = 0.0020m,
    decimal PerSpeechMinute = 0.0060m,
    string Currency = "USD")
{
    public static CostPricingRates Default { get; } = new();
}

/// <summary>Live cost &amp; budget summary displayed in UI and enforced by the coordinator (§5).</summary>
public sealed record CostEstimateSummary(
    int ModelRequests,
    int MaxModelRequests,
    int OutboundImages,
    int MaxOutboundImages,
    long OutboundImageBytes,
    double SpeechSeconds,
    int InputTokens,
    int OutputTokens,
    decimal EstimatedModelCost,
    decimal EstimatedImageCost,
    decimal EstimatedSpeechCost,
    decimal TotalEstimatedCost,
    decimal? MaxEstimatedCost,
    string Currency,
    bool IsEstimate,
    bool LimitReached,
    string? LimitReason,
    int CompletedActionCount,
    IReadOnlyList<string> CompletedActionsSummary)
{
    public int LocalModelRequests { get; init; }
    public int CloudModelRequests => Math.Max(0, ModelRequests - LocalModelRequests);
}

public static class CostEstimator
{
    public static CostEstimateSummary Evaluate(
        BudgetUsage usage,
        SessionBudget budget,
        CostPricingRates? rates = null,
        IReadOnlyList<CommittedActionRecord>? completedActions = null)
    {
        ArgumentNullException.ThrowIfNull(usage);
        ArgumentNullException.ThrowIfNull(budget);

        var pricing = rates ?? budget.PricingRates ?? CostPricingRates.Default;

        var tokenCost = (usage.InputTokens / 1000m) * pricing.PerThousandInputTokens
                        + (usage.OutputTokens / 1000m) * pricing.PerThousandOutputTokens;
        var modelCost = usage.InputTokens > 0 || usage.OutputTokens > 0
            ? decimal.Round(tokenCost, 6)
            : decimal.Round(usage.CloudModelRequests * pricing.PerModelRequestBase, 6);
        var imageCost = decimal.Round(usage.OutboundImages * pricing.PerOutboundImage, 6);
        var speechCost = decimal.Round(((decimal)Math.Max(0, usage.SpeechSeconds) / 60m) * pricing.PerSpeechMinute, 6);
        var total = decimal.Round(modelCost + imageCost + speechCost, 6);

        string? limitReason = null;
        if (usage.ModelRequests >= budget.MaxModelRequests)
            limitReason = $"模型请求次数已达上限（{usage.ModelRequests}/{budget.MaxModelRequests}）";
        else if (budget.MaxOutboundImages > 0 && usage.OutboundImages >= budget.MaxOutboundImages)
            limitReason = $"外发图片数已达上限（{usage.OutboundImages}/{budget.MaxOutboundImages}）";
        else if (usage.AutoProcessingDuration > budget.EffectiveAutoProcessingLimit)
            limitReason = $"自动处理时长已达上限（{usage.AutoProcessingDuration.TotalSeconds:F1}s/{budget.EffectiveAutoProcessingLimit.TotalSeconds:F0}s）";
        else if (budget.MaxEstimatedCost.HasValue && total >= budget.MaxEstimatedCost.Value)
            limitReason = $"估算费用已达上限（{total:F4}/{budget.MaxEstimatedCost.Value:F4} {pricing.Currency}）";

        var completedList = completedActions?
            .Select(a => $"{a.Action}({a.ElementRef ?? "visual"}) -> {a.Receipt.Completion}")
            .ToArray() ?? [];

        return new CostEstimateSummary(
            ModelRequests: usage.ModelRequests,
            MaxModelRequests: budget.MaxModelRequests,
            OutboundImages: usage.OutboundImages,
            MaxOutboundImages: budget.MaxOutboundImages,
            OutboundImageBytes: usage.OutboundImageBytes,
            SpeechSeconds: usage.SpeechSeconds,
            InputTokens: usage.InputTokens,
            OutputTokens: usage.OutputTokens,
            EstimatedModelCost: modelCost,
            EstimatedImageCost: imageCost,
            EstimatedSpeechCost: speechCost,
            TotalEstimatedCost: total,
            MaxEstimatedCost: budget.MaxEstimatedCost,
            Currency: pricing.Currency,
            IsEstimate: true,
            LimitReached: limitReason is not null,
            LimitReason: limitReason,
            CompletedActionCount: completedList.Length,
            CompletedActionsSummary: completedList) { LocalModelRequests = usage.LocalModelRequests };
    }
}

/// <summary>Per-channel data egress disclosure required by §5 before enabling a realtime session.</summary>
public sealed record DataFlowChannelDisclosure(
    string DataCategory,
    string Destination,
    bool Enabled,
    string FallbackWhenDenied,
    string RetentionPolicy);

/// <summary>Structured §5 disclosure explaining microphone audio, transcript text, UIA controls, and window images.</summary>
public sealed record DataFlowDisclosure(
    IReadOnlyList<DataFlowChannelDisclosure> Channels,
    string Summary)
{
    public static DataFlowDisclosure Build(
        CapabilityGrant grant,
        string? cloudModelLabel = "deepseek/deepseek-flash",
        string? cloudSpeechLabel = "已配置的流式语音转写服务（复用 /api/voice/asr）",
        bool offlineSampling = false)
    {
        ArgumentNullException.ThrowIfNull(grant);

        var speechEnabled = grant.HasRequired(RealtimeCapabilities.CloudSpeechToText);
        var textCloudEnabled = grant.HasRequired(RealtimeCapabilities.SendTextToCloud);
        var imageCaptureEnabled = grant.HasRequired(RealtimeCapabilities.CaptureWindowImage);
        var imageCloudEnabled = grant.HasRequired(RealtimeCapabilities.CaptureWindowImage | RealtimeCapabilities.SendImageToCloud);
        var readControlsEnabled = grant.HasRequired(RealtimeCapabilities.ReadControls);
        var localSampling = offlineSampling && imageCaptureEnabled && !imageCloudEnabled;

        var modelDest = string.IsNullOrWhiteSpace(cloudModelLabel) ? "已冻结云端规划模型" : cloudModelLabel;
        var speechDest = string.IsNullOrWhiteSpace(cloudSpeechLabel) ? "已配置的流式语音转写服务" : cloudSpeechLabel;

        var channels = new[]
        {
            new DataFlowChannelDisclosure(
                DataCategory: "麦克风音频",
                Destination: speechEnabled ? speechDest : "未启用云端转写（本机不外发音频）",
                Enabled: speechEnabled,
                FallbackWhenDenied: "拒绝云端转写时保留文字指令输入，普通聊天语音行为不变。",
                RetentionPolicy: "音频帧仅流式传输并短暂驻留内存，不写入性能日志。"),
            new DataFlowChannelDisclosure(
                DataCategory: "转写文本",
                Destination: textCloudEnabled ? $"本地规则优先；复杂规划时发往 {modelDest}" : "仅本机规则匹配（不发往云端模型）",
                Enabled: true,
                FallbackWhenDenied: "拒绝云端规划时仅执行明确短指令的本地控件匹配。",
                RetentionPolicy: "取消时丢弃全部转写；识别失败仅保留已确认文本为草稿，不自动执行。"),
            new DataFlowChannelDisclosure(
                DataCategory: "窗口控件内容",
                Destination: readControlsEnabled ? "本机单窗口 UIA 控件树读取（仅已选窗口）" : "未授权读取控件",
                Enabled: readControlsEnabled,
                FallbackWhenDenied: "未授权读取控件时停止操作，不自动扩大权限。",
                RetentionPolicy: "受保护/密码控件禁止自动写入；控件原文不写入性能日志。"),
            new DataFlowChannelDisclosure(
                DataCategory: "窗口图像",
                Destination: localSampling ? "仅在本机对已选窗口的缩略图做差分，不外发。"
                    : imageCloudEnabled ? $"控件不足时截取已选单窗口并发送至 {modelDest}" : (imageCaptureEnabled ? "仅本机窗口预览（不外发云端）" : "未授权窗口截图与外发"),
                Enabled: imageCloudEnabled,
                FallbackWhenDenied: "拒绝发送窗口图像时保留本地控件操作，不采集排除窗口、不回退整屏。",
                RetentionPolicy: localSampling ? "采样帧仅短暂驻留内存，停止时清除，不保存为视觉制品。"
                    : "经窗口工具保存为工作区视觉制品并沿用工作区访问与清理策略；无法确认敏感区域安全时阻断外发。"),
        };

        var summary = $"麦克风音频={(speechEnabled ? "已允许流式转写" : "仅文字")}；" +
                      $"转写文本={(textCloudEnabled ? $"本地优先/按需发往 {modelDest}" : "仅本机规则")}；" +
                      $"窗口控件={(readControlsEnabled ? "已选单窗口只读" : "未授权")}；" +
                      $"窗口图像={(imageCloudEnabled ? $"按需单窗口发往 {modelDest}" : "禁止云端外发")}。";

        if (localSampling)
            summary += "只读采样仅在本机处理，停止时清除缩略图。";
        return new DataFlowDisclosure(channels, summary);
    }
}

public enum RealtimeSessionEventKind
{
    PhaseChanged = 0,
    SpeechUpdated,
    IntentSuperseded,
    ProposalPreviewed,
    CostUpdated,
    TakeoverEvaluated,
    StopAcknowledged,
    TurnCompleted,
    ChangeDetectionEvaluated,
    ReadOnlySamplerChangeReported,
    ReadOnlySamplerStopped,
}

/// <summary>Event emitted by <see cref="RealtimeSessionCoordinator"/> for bidirectional session streaming.</summary>
public sealed record RealtimeSessionEvent(
    RealtimeSessionEventKind Kind,
    int IntentVersion,
    RealtimeSessionPhase Phase,
    TimeSpan Timestamp,
    string Message,
    SpeechUpdateResult? Speech = null,
    ActionProposal? Proposal = null,
    CostEstimateSummary? Cost = null,
    TakeoverEvaluation? Takeover = null,
    StopAckResult? StopAck = null,
    ChangeDetectionDecision? ChangeDetection = null,
    ReadOnlySampleChangeReport? SamplerChangeReport = null);
