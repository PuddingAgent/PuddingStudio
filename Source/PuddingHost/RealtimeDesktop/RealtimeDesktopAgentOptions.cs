using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingRealtimeAgent;

namespace PuddingHost.RealtimeDesktop;

/// <summary>
/// S5/M2 单窗口实时桌面助手功能开关与预算参数（设计方案 §5、§6 M2、§7 开启与回退）。
/// <para>
/// 配置节：<c>RealtimeDesktopAgent</c>（来自 <c>appsettings.json</c> / <c>system.json</c> / 环境变量）。
/// <b>默认关闭</b>（<see cref="Enabled"/> = <c>false</c>）：关闭时入口立即拒绝且零窗口、审批或模型调用。
/// </para>
/// </summary>
public sealed class RealtimeDesktopAgentOptions
{
    public const string SectionName = "RealtimeDesktopAgent";

    /// <summary>总开关，默认 false（仅在隔离测试环境显式开启）。</summary>
    public bool Enabled { get; set; }

    /// <summary>默认先预览再执行（设计方案 §1、§6 M2）。</summary>
    public bool DefaultPreviewMode { get; set; } = true;

    /// <summary>视觉与复杂规划首选服务商（禁止静默切换他家云服务）。</summary>
    public string PreferredProviderId { get; set; } = "deepseek";

    /// <summary>视觉与复杂规划首选模型。</summary>
    public string PreferredModelId { get; set; } = "deepseek-flash";

    /// <summary>单条指令最多模型请求次数（设计方案 §5：默认 5）。</summary>
    public int MaxModelRequests { get; set; } = 5;

    /// <summary>单条指令最多外发图片数量（含编号辅助图，设计方案 §5：默认 10）。</summary>
    public int MaxOutboundImages { get; set; } = 10;

    /// <summary>单条指令最大自动处理时长秒数（不含人工审批等待，设计方案 §5：默认 60）。</summary>
    public int MaxAutoProcessingSeconds { get; set; } = 60;

    /// <summary>单条指令最大执行步数（默认 5）。</summary>
    public int MaxStepsPerInstruction { get; set; } = 5;

    /// <summary>可控快照有效期秒数（与 ComputerWindowSession 一致：45 秒）。</summary>
    public int ControlSnapshotTtlSeconds { get; set; } = 45;

    /// <summary>单次窗口授权有效期秒数（与 ComputerWindowSession 一致：180 秒）。</summary>
    public int GrantTtlSeconds { get; set; } = 180;

    /// <summary>单条指令估算费用上限（USD，默认 0.05；null 表示不额外限制金额，仍受请求/图片/时长上限保护）。</summary>
    public decimal? MaxEstimatedCostUsd { get; set; } = 0.05m;

    /// <summary>费用提示估算基准单价（仅用于 UI 估算提示与护栏，非服务商账单）。</summary>
    public decimal EstimatedCostPerModelRequest { get; set; } = 0.0010m;
    public decimal EstimatedCostPerThousandInputTokens { get; set; } = 0.0005m;
    public decimal EstimatedCostPerThousandOutputTokens { get; set; } = 0.0015m;
    public decimal EstimatedCostPerOutboundImage { get; set; } = 0.0020m;
    public decimal EstimatedCostPerSpeechMinute { get; set; } = 0.0060m;

    /// <summary>全局停止快捷键显示文案与默认组合键（M3 兜底与全局强保证停止）。</summary>
    public string GlobalStopHotkey { get; set; } = "Ctrl+Shift+S";

    /// <summary>
    /// M4 实验一开关：启用缩略图差分变化检测辅助（默认 false，保持按需观察不变）。
    /// 仅辅助决定「何时重看」与取消目标区/身份失效的旧提议，不签发控制凭据、不刷新授权。
    /// </summary>
    public bool EnableChangeDetectionExperiment { get; set; }

    /// <summary>
    /// M4 实验二开关：启用按窗口授权的独立只读采样器（默认 false，保持按需观察不变）。
    /// 只报告变化，不签发控制凭据、不调用快照接口刷新当前授权、仅按窗口授权/不跨窗/不自动切前台、异常即停。
    /// </summary>
    public bool EnableReadOnlySamplerExperiment { get; set; }

    /// <summary>M4-3 默认关闭。仅在规则未命中后尝试本机短句分类，无外部模型服务。</summary>
    public bool EnableLocalModelExperiment { get; set; }

    /// <summary>M4-4 默认关闭。单窗只读采样加本地差分，仅使用本地规则，不启动云端转写或模型。</summary>
    public bool EnableOfflineComboExperiment { get; set; }

    public LocalIntentModelOptions CreateLocalIntentModelOptions() =>
        new(Enabled: EnableLocalModelExperiment && !EnableOfflineComboExperiment);

    /// <summary>M4 实验二只读采样周期毫秒数（默认 250ms，范围 50–5000ms）。</summary>
    public int ReadOnlySamplerIntervalMs { get; set; } = 250;

    public ChangeDetectionOptions CreateChangeDetectionOptions() =>
        new(Enabled: EnableChangeDetectionExperiment || EnableOfflineComboExperiment);

    public ReadOnlySamplerOptions CreateReadOnlySamplerOptions() =>
        new(
            Enabled: EnableReadOnlySamplerExperiment || EnableOfflineComboExperiment,
            SampleIntervalMs: Math.Clamp(ReadOnlySamplerIntervalMs, 50, 5000));

    public CostPricingRates CreatePricingRates() => new(
        PerModelRequestBase: Math.Max(0m, EstimatedCostPerModelRequest),
        PerThousandInputTokens: Math.Max(0m, EstimatedCostPerThousandInputTokens),
        PerThousandOutputTokens: Math.Max(0m, EstimatedCostPerThousandOutputTokens),
        PerOutboundImage: Math.Max(0m, EstimatedCostPerOutboundImage),
        PerSpeechMinute: Math.Max(0m, EstimatedCostPerSpeechMinute),
        Currency: "USD");

    public SessionBudget CreateSessionBudget() => new(
        MaxModelRequests: Math.Max(1, MaxModelRequests),
        MaxOutboundImages: Math.Max(0, MaxOutboundImages),
        MaxAutoProcessingDuration: TimeSpan.FromSeconds(Math.Max(1, MaxAutoProcessingSeconds)),
        ControlSnapshotTtl: TimeSpan.FromSeconds(Math.Max(1, ControlSnapshotTtlSeconds)),
        GrantTtl: TimeSpan.FromSeconds(Math.Max(1, GrantTtlSeconds)),
        MaxStepsPerInstruction: Math.Max(1, MaxStepsPerInstruction),
        MaxEstimatedCost: MaxEstimatedCostUsd is > 0m ? MaxEstimatedCostUsd : null,
        PricingRates: CreatePricingRates());
}

/// <summary>单窗口文字原型执行请求（M2）。</summary>
public sealed record RealtimeTextTurnRequest
{
    public required SessionBinding Binding { get; init; }
    public required string UserId { get; init; }
    public required string Instruction { get; init; }
    public required CapabilityGrant Grant { get; init; }

    /// <summary>null 时沿用 <see cref="RealtimeDesktopAgentOptions.DefaultPreviewMode"/>（默认 true）。</summary>
    public bool? PreviewOnly { get; init; }

    /// <summary>本轮冻结的 LLM 路由快照；视觉与规划只消费此快照，不热读或静默切换他家服务商。</summary>
    public LlmRouteSnapshot? FrozenLlmRoute { get; init; }

    /// <summary>可选确定性目标预期（用于复核判分）。</summary>
    public GoalExpectation? ExplicitGoal { get; init; }

    /// <summary>若 ToolApproval 检查尚无有效票据，是否自动提交一次结构化审批票据（默认 true；NeedHuman/Denied 仍严格拦截）。</summary>
    public bool AutoSubmitApprovalTicket { get; init; } = true;

    /// <summary>可选调用方工具能力策略；为空时按单窗口所需工具最小集合构造。</summary>
    public CapabilityPolicy? CapabilityPolicy { get; init; }
}

/// <summary>审批阶段留痕，便于原型向调用方说明放行、拒绝或待人工原因。</summary>
public sealed record RealtimeApprovalRecord(
    string ActionId,
    bool PreviewMode,
    ApprovalOutcome Outcome,
    ToolApprovalDecision? Decision,
    string? TicketId,
    string? AllowlistRuleId,
    string? ReasonCode,
    string Message);

/// <summary>单窗口文字原型执行结果（M2）。</summary>
public sealed record RealtimeTextTurnResult
{
    public bool FeatureDisabled { get; init; }
    public bool PreviewBlocked { get; init; }
    public RealtimeTurnOutcome? Outcome { get; init; }
    public ActionProposal? PreviewedProposal { get; init; }
    public RealtimeApprovalRecord? LastApproval { get; init; }
    public bool VisionImageAttached { get; init; }
    public bool VisionCanPoint { get; init; }
    public string Message { get; init; } = string.Empty;

    public static RealtimeTextTurnResult Disabled() => new()
    {
        FeatureDisabled = true,
        Message = "实时桌面助手当前处于默认关闭状态（RealtimeDesktopAgent:Enabled=false），未执行任何窗口观察、审批或模型调用。",
    };
}

/// <summary>DeepSeek Flash 视觉能力与工具图像回传检查结果（设计方案 §2）。</summary>
public sealed record RealtimeVisionCapabilityProbeResult
{
    public bool FeatureDisabled { get; init; }
    public bool Passed { get; init; }
    public bool SupportsVision { get; init; }
    public bool IsResponsesProtocol { get; init; }
    public bool ImageAttached { get; init; }
    public bool CanPoint { get; init; }
    public bool PostActionVerified { get; init; }
    public string? ProviderId { get; init; }
    public string? ModelId { get; init; }
    public string? FailureReason { get; init; }
    public RealtimeTurnOutcome? TurnOutcome { get; init; }

    public static RealtimeVisionCapabilityProbeResult Disabled() => new()
    {
        FeatureDisabled = true,
        Passed = false,
        FailureReason = "feature_disabled",
    };
}
