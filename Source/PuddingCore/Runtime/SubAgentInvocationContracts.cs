using PuddingCode.Observability;
using PuddingCode.Platform;

namespace PuddingCode.Runtime;

/// <summary>
/// 子代理权限继承模式。
/// 子代理默认继承父 Agent 的能力策略；调用方只能主动降权，不能通过工具参数越权。
/// </summary>
public static class SubAgentPermissionModes
{
        public const string Inherit = "inherit";
    public const string Low = "low";
    public const string None = "none";
}

/// <summary>
/// 子代理调用模式（571fb2fa）。
/// sync = 父 Turn 内联等待子代理返回（阻塞父 Turn，UI 显示“主代理正在等待子代理返回”）；
/// async = 后台执行，父 Turn 不等待（UI 只在托盘坞呈现，不打扰主消息）。
/// </summary>
public static class SubAgentInvocationModes
{
    public const string Sync = "sync";
    public const string Async = "async";

    /// <summary>归一化 invocation mode；未知值回退到 fallback（按调用入口的 IsAsync 语义推导）。</summary>
    public static string Normalize(string? value, bool isAsync)
        => value == Sync || value == Async ? value : (isAsync ? Async : Sync);
}

/// <summary>单个批量子代理任务的结构化输入。</summary>
public sealed record SubAgentBatchTask
{
    public required string TaskId { get; init; }
    public required string Task { get; init; }
    public string? Question { get; init; }
    public string? Scope { get; init; }
    public string? AlreadyKnown { get; init; }
    public string? Effort { get; init; }
    public string? StopCondition { get; init; }
    public string? OutputContract { get; init; }
    public string? ExpectedOutput { get; init; }
    public IReadOnlyDictionary<string, object>? Metadata { get; init; }
}

/// <summary>子代理调用请求。</summary>
public sealed record SubAgentInvocationRequest
{
    public required string ParentSessionId { get; init; }
    public required string WorkspaceId { get; init; }
    public string? WorkingDirectory { get; init; }
    public required string ParentAgentInstanceId { get; init; }
    /// <summary>子代理父 Agent ID（映射到 SubAgentSpawnRequest.ParentAgentId）。</summary>
    public string? ParentAgentId { get; init; }
    public required string TemplateId { get; init; }
    public required string Task { get; init; }
    /// <summary>
    /// Resume an existing child session with a fresh system-managed budget window.
    /// The parent selects only the session identity; Pudding owns all numeric budgets.
    /// </summary>
    public string? ResumeSubSessionId { get; init; }
    public string? DelegationProtocol { get; init; }
    public string? Question { get; init; }
    public string? Scope { get; init; }
    public string? AlreadyKnown { get; init; }
    public string? Effort { get; init; }
    public string? StopCondition { get; init; }
    public string? OutputContract { get; init; }
    /// <summary>父代理给出的人读名；为空时状态层按角色生成。</summary>
    public string? DisplayName { get; init; }
    /// <summary>预设图形键；为空时展示层确定性生成。</summary>
    public string? AvatarKey { get; init; }
    /// <summary>一句话职责；为空时展示层回退任务摘要首句。</summary>
    public string? Responsibility { get; init; }
    public bool IsAsync { get; init; }
    /// <summary>
    /// 调用模式（sync/async）。缺省按 IsAsync 推导（571fb2fa）：
    /// 该维度贯穿 spawn 请求与 subagent.run.created 事件，供前端区分
    /// “主代理等待卡片”（仅 sync）与“托盘坞后台徽标”（async 亦显示）。
    /// </summary>
    public string? InvocationMode { get; init; }
    /// <summary>是否阻塞父 Turn。缺省与调用模式一致（sync 阻塞 / async 不阻塞）。</summary>
    public bool? BlocksParentTurn { get; init; }
    /// <summary>归一化后的调用模式（未知值回退 IsAsync 推导）。</summary>
    public string EffectiveInvocationMode => SubAgentInvocationModes.Normalize(InvocationMode, IsAsync);
    /// <summary>归一化后的父 Turn 阻塞语义。</summary>
    public bool EffectiveBlocksParentTurn => BlocksParentTurn ?? EffectiveInvocationMode == SubAgentInvocationModes.Sync;
    /// <summary>调用入口解析出的不可变 LLM 配置快照。</summary>
    public required LlmConfig LlmConfig { get; init; }
    /// <summary>调用入口已解析的不可变 Provider/Profile/Model 路由身份。</summary>
        public required LlmInvocationProfile LlmProfile { get; init; }
    /// <summary>父代理上下文快照（Fork + 剪枝后）。</summary>
    public string? ParentContextSnapshot { get; init; }
    public int? MaxRounds { get; init; }
    public CapabilityPolicy? CapabilityPolicy { get; init; }
    public RuntimeTraceContext? Trace { get; init; }
    public string? TaskPlanId { get; init; }
    public string? TaskNodeId { get; init; }
    public string? ParentTaskNodeId { get; init; }
    public int? DelegationDepth { get; init; }
    public int? MaxDelegationDepth { get; init; }
    public string? RoleInPlan { get; init; }
    public bool? AllowSubDelegation { get; init; }
    public bool? AllowAgentCreation { get; init; }
    public string? AssignedObjective { get; init; }
    public string? ExpectedOutputContract { get; init; }
    public string PermissionMode { get; init; } = SubAgentPermissionModes.Inherit;
    public int? TimeoutSeconds { get; init; }
    /// <summary>父执行的绝对截止时间；子代理调度只能在其之前结束。</summary>
    public DateTimeOffset? ParentExecutionDeadlineUtc { get; init; }
    public string? InvocationId { get; init; }
    public string OriginToolId { get; init; } = "spawn_sub_agent";
    public RuntimeExecutionIdentity? ParentExecutionIdentity { get; init; }
    /// <summary>父 WorkUnit 在进入派生工具时的剩余预算。</summary>
    public ExecutionUsageBudget? UsageBudget { get; init; }

    // ── §6.2 浏览器委派意图（**标量过桥**，与 SubAgentSpawnRequest 同形）────────────────
    // 由**可信父执行上下文**填充（绝不接受模型参数自报）；PuddingCore 不引用 Pudding.Contracts
    // ⇒ 用线名/标识字符串，强类型解析与校验在引用 Contracts 的 Runtime 侧完成（未知线名明确拒绝）。
    /// <summary>父任务声明的浏览器委派目标 context；为空表示不委派浏览器权限。</summary>
    public string? BrowserDelegationContextId { get; init; }

    /// <summary>父任务声明的浏览器委派目标页（与 context 成对）。</summary>
    public string? BrowserDelegationPageId { get; init; }

    /// <summary>允许子运行使用的最小范围线名；未知线名由 Runtime 明确拒绝。</summary>
    public string? BrowserDelegationScopeName { get; init; }
}

/// <summary>子代理调用结果。</summary>
public sealed record SubAgentInvocationResult
{
    public required string SubSessionId { get; init; }
    public string? TaskId { get; init; }
    public string? RunId { get; init; }
    public required string Status { get; init; }
    public string? Reply { get; init; }
    public string? Error { get; init; }
    /// <summary>同步子代理本次运行累计消耗；异步启动时为空。</summary>
    public PuddingCode.Models.TokenUsageDto? Usage { get; init; }
}

/// <summary>
/// 批量子代理调用请求。
/// 批量调用必须使用结构化 JSON 数组，避免 Agent 通过分隔符文本造成任务边界歧义。
/// </summary>
public sealed record SubAgentBatchInvocationRequest
{
    public required string ParentSessionId { get; init; }
    public required string WorkspaceId { get; init; }
    public string? WorkingDirectory { get; init; }
    public required string ParentAgentInstanceId { get; init; }
    public string? ParentAgentId { get; init; }
    public required string TemplateId { get; init; }
    public required IReadOnlyList<SubAgentBatchTask> Tasks { get; init; }
    public bool IsAsync { get; init; }
    /// <summary>调用模式（sync/async）；缺省按 IsAsync 推导（571fb2fa，与单任务语义一致）。</summary>
    public string? InvocationMode { get; init; }
    /// <summary>是否阻塞父 Turn；缺省与调用模式一致。</summary>
    public bool? BlocksParentTurn { get; init; }
    /// <summary>归一化后的调用模式（未知值回退 IsAsync 推导）。</summary>
    public string EffectiveInvocationMode => SubAgentInvocationModes.Normalize(InvocationMode, IsAsync);
    /// <summary>归一化后的父 Turn 阻塞语义。</summary>
    public bool EffectiveBlocksParentTurn => BlocksParentTurn ?? EffectiveInvocationMode == SubAgentInvocationModes.Sync;
    /// <summary>调用入口解析出的不可变 LLM 配置快照。</summary>
    public required LlmConfig LlmConfig { get; init; }
    /// <summary>批次内所有任务共用的不可变 Provider/Profile/Model 路由身份。</summary>
        public required LlmInvocationProfile LlmProfile { get; init; }
    /// <summary>父代理上下文快照（Fork + 剪枝后）。</summary>
    public string? ParentContextSnapshot { get; init; }
    public int? MaxRounds { get; init; }
    public CapabilityPolicy? CapabilityPolicy { get; init; }
    public RuntimeTraceContext? Trace { get; init; }
    public string? ParentTaskId { get; init; }
    public string? TaskPlanId { get; init; }
    public string? ParentTaskNodeId { get; init; }
    public int? DelegationDepth { get; init; }
    public int? MaxDelegationDepth { get; init; }
    public string? RoleInPlan { get; init; }
    public bool? AllowSubDelegation { get; init; }
    public bool? AllowAgentCreation { get; init; }
    public string PermissionMode { get; init; } = SubAgentPermissionModes.Inherit;
    public int? TimeoutSeconds { get; init; }
    /// <summary>父执行的绝对截止时间；批次内每个子代理都必须服从。</summary>
    public DateTimeOffset? ParentExecutionDeadlineUtc { get; init; }
    public string? BatchId { get; init; }
    public string OriginToolId { get; init; } = "spawn_sub_agent";
    public RuntimeExecutionIdentity? ParentExecutionIdentity { get; init; }
    /// <summary>批次共享的剩余预算；运行时按子任务数量确定性切分。</summary>
    public ExecutionUsageBudget? UsageBudget { get; init; }

    // ── §6.2 浏览器委派意图（**标量过桥**，与 SubAgentSpawnRequest / SubAgentInvocationRequest 同形）──
    // 批量路径必须与单任务路径**同形**：否则"批量派子代理"会成为绕过委派校验的旁路。
    /// <summary>父任务声明的浏览器委派目标 context；为空表示不委派浏览器权限。</summary>
    public string? BrowserDelegationContextId { get; init; }

    /// <summary>父任务声明的浏览器委派目标页（与 context 成对）。</summary>
    public string? BrowserDelegationPageId { get; init; }

    /// <summary>允许子运行使用的最小范围线名；未知线名由 Runtime 明确拒绝。</summary>
    public string? BrowserDelegationScopeName { get; init; }
}

/// <summary>批量子代理调用聚合结果。</summary>
public sealed record SubAgentBatchInvocationResult
{
    public required string BatchId { get; init; }
    public required string Status { get; init; }
    public required IReadOnlyList<SubAgentInvocationResult> Results { get; init; }
    public string? Summary { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// 子代理运行调度配置。
/// 这些值属于运行时基础设施契约，不能散落为工具或 Controller 中的硬编码常量。
/// </summary>
public sealed record SubAgentExecutionOptions
{
    /// <summary>
    /// 单一权威长程预算（N00）：未显式请求预算的子代理/WorkUnit 一律使用
    /// 600 正常轮 / 2400 工具调用 / 24h 总硬时限；显式更小预算被忠实尊重，
    /// 显式更大预算由配置护栏拒绝。不存在把 600 压回 32/40/120 的隐式截断。
    /// </summary>
    public const int LargeTaskMaxRounds = 600;
    public const int LargeTaskMaxToolCallsTotal = 2400;
    public const int LargeTaskMaxTimeoutSeconds = 24 * 60 * 60;
    /// <summary>
    /// Grace 是加法：正常轮（或时间/工具预算）耗尽后追加的收尾轮，
    /// 绝不从 600 正常轮中预扣（轮数维度 normal + grace）。
    /// </summary>
    public const int DefaultBudgetGraceRounds = 20;
    public const int DefaultBudgetGraceTimeoutSeconds = 30 * 60;
    public const double DefaultContextSoftCompactionTriggerRatio = ContextCompactionDefaults.TriggerRatio;
    public const double DefaultContextSoftCompactionTargetRatio = 0.5;

    public int MaxConcurrentPerTemplate { get; init; } = 3;
    public int MaxConcurrentPerWorkspace { get; init; } = 6;
    /// <summary>
    /// 系统 profile 默认轮次兼校验上限：子代理请求未显式携带 MaxRounds 时以此默认（600）生效；
    /// 显式携带且不超过上限时忠实采纳，超过时由 SubAgentManager.NormalizeExecutionBudget
    /// 显式拒绝（InvalidOperationException），不做静默截断。
    /// </summary>
    public int MaxRounds { get; init; } = LargeTaskMaxRounds;
    /// <summary>
    /// 系统 profile 默认工具调用总预算兼校验上限：请求未显式携带工具预算时以此默认（2400）生效；
    /// 显式携带且不超过上限时忠实采纳，超过时显式拒绝（不做静默截断）。
    /// </summary>
    public int MaxToolCallsTotal { get; init; } = LargeTaskMaxToolCallsTotal;
    /// <summary>
    /// 系统 profile 默认硬超时兼校验上限：请求未显式携带 TimeoutSeconds 时以此默认（24h）生效；
    /// 显式携带且不超过上限时忠实采纳，超过时显式拒绝（不做静默截断）。
    /// </summary>
    public int MaxTimeoutSeconds { get; init; } = LargeTaskMaxTimeoutSeconds;
    /// <summary>
    /// 子代理轮内软压缩触发比例：估算输入达到有效输入上限的该比例即压缩历史，
    /// 而不是等 LlmRequestBudgetGuard 在硬上限悬崖一次性裁剪。
    /// 2026-08-22 能耗评估：无软压缩的 run 把上下文养到 61 万才触发一次悬崖，
    /// 每轮重放 30-60 万 tokens，占抽样计费等价 token 的主要部分。
    /// </summary>
    public double ContextSoftCompactionTriggerRatio { get; init; } = DefaultContextSoftCompactionTriggerRatio;
    /// <summary>软压缩目标比例：压缩后估算输入应降到的水平（必须低于触发比例）。</summary>
    public double ContextSoftCompactionTargetRatio { get; init; } = DefaultContextSoftCompactionTargetRatio;
    /// <summary>
    /// Cleanup rounds granted after the normal round or time budget is exhausted.
    /// Additive on top of the normal-round budget — never deducted from it.
    /// Runtime clamps this system setting to 10-50 rounds.
    /// </summary>
    public int BudgetGraceRounds { get; init; } = DefaultBudgetGraceRounds;
    /// <summary>
    /// Portion of the hard timeout reserved for cleanup. It never extends the hard deadline.
    /// </summary>
    public int BudgetGraceTimeoutSeconds { get; init; } = DefaultBudgetGraceTimeoutSeconds;
    /// <summary>
    /// 同步子代理必须在父 Turn 截止时间前释放的收尾窗口。
    /// 用于让父 Agent 消化结果、生成最终回复并提交唯一终态。
    /// </summary>
    public int ParentFinalizationReserveSeconds { get; init; } = 120;

    /// <summary>
    /// 派生剩余预算的最小可执行输入 Token 下限：父级剩余低于该值时委派在边界显式拒绝
    /// （sub_agent_parent_budget_infeasible），而不是派发一个首轮即死的子代理。
    /// 典型对照：子代理仅系统提示就超过 2 万 Token（实测 sub-feca2176 首轮 24473）。
    /// 0 表示关闭该轴下限判定（耗尽轴仍拒绝）。
    /// </summary>
    public const long DefaultMinViableInputTokens = 20_000;
    /// <summary>派生剩余预算的最小可执行输出 Token 下限，语义同 MinViableInputTokens。</summary>
    public const long DefaultMinViableOutputTokens = 1_000;
    /// <summary>派生剩余预算的最小可执行成本下限，语义同 MinViableInputTokens。</summary>
    public const decimal DefaultMinViableCost = 0.01m;

    public long MinViableInputTokens { get; init; } = DefaultMinViableInputTokens;
    public long MinViableOutputTokens { get; init; } = DefaultMinViableOutputTokens;
    public decimal MinViableCost { get; init; } = DefaultMinViableCost;

    public string DefaultPermissionMode { get; init; } = SubAgentPermissionModes.Inherit;
    public SubAgentTransientDirectoryRetentionOptions TransientDirectoryRetention { get; init; } = new();

    /// <summary>
    /// 委派预算可执行性统一判据。输入是单请求容量；输出/成本按各自启用标志
    /// 区分未限制与剩余耗尽。返回 null 表示放行，否则包含数值和不可执行原因。
    /// SubAgentTool 委派边界与 SubAgentInvocationService 批量除法共用本判据，禁止各自复制一套。
    /// </summary>
    public string? DescribeBudgetInfeasibility(
        ExecutionUsageBudget? budget,
        string errorPrefix = "sub_agent_parent_budget_infeasible:",
        string advice = "请检查单次输入容量与累计输出/成本份额；减少批量任务数不会改变输入容量。")
    {
        if (budget is null)
            return null;

        var failures = new List<string>(3);
        if (budget.MaxInputTokens > 0 && MinViableInputTokens > 0 && budget.MaxInputTokens < MinViableInputTokens)
            failures.Add($"input 单次容量 {budget.MaxInputTokens} < 最小可执行 {MinViableInputTokens}");

        if (budget.HasOutputLimit && budget.MaxOutputTokens <= 0)
            failures.Add("output 已耗尽（剩余 0）");
        else if (budget.HasOutputLimit && MinViableOutputTokens > 0 && budget.MaxOutputTokens < MinViableOutputTokens)
            failures.Add($"output 剩余 {budget.MaxOutputTokens} < 最小可执行 {MinViableOutputTokens}");

        if (budget.HasCostLimit && budget.MaxCost <= 0m)
            failures.Add("cost 已耗尽（剩余 0）");
        else if (budget.HasCostLimit && MinViableCost > 0m && budget.MaxCost < MinViableCost)
            failures.Add($"cost 剩余 {budget.MaxCost} < 最小可执行 {MinViableCost}");

        if (failures.Count == 0)
            return null;

        var peak = budget.PeakRoundInputTokens > 0
            ? $"；父级单轮峰值 {budget.PeakRoundInputTokens}"
            : string.Empty;
        return $"{errorPrefix} 父级剩余预算不足以支撑一次可执行子运行（{string.Join("；", failures)}{peak}）。{advice}";
    }
}

/// <summary>
/// Retention policy for legacy transient directories accidentally materialized under
/// data/agents/{subSessionId}. Only empty generated SKILL scaffolds are auto-quarantined;
/// stateful or unknown directories always require explicit review.
/// </summary>
public sealed record SubAgentTransientDirectoryRetentionOptions
{
    public bool Enabled { get; init; } = true;
    public int ScanIntervalMinutes { get; init; } = 6 * 60;
    public int ScaffoldRetentionHours { get; init; } = 24;
    public int OrphanRetentionHours { get; init; } = 7 * 24;
    public int QuarantineRetentionDays { get; init; } = 7;
    public int MaxItemsPerSweep { get; init; } = 200;
}

/// <summary>
/// Conversation Turn 的执行预算。Hard timeout 是不可续期的最终保险丝；
/// no-progress timeout 由有效运行进度形成滑动窗口。
/// </summary>
public sealed record TurnExecutionOptions
{
    public int DefaultHardTimeoutSeconds { get; init; } = 24 * 60 * 60;
    public int MaxHardTimeoutSeconds { get; init; } = 24 * 60 * 60;
    public int NoProgressTimeoutSeconds { get; init; } = 60 * 60;
    public int WatchdogPollIntervalSeconds { get; init; } = 5;
    public int LlmFirstChunkTimeoutSeconds { get; init; } = 5 * 60;
    public int LlmStreamIdleTimeoutSeconds { get; init; } = 2 * 60;
}

public sealed record RuntimeExecutionOptions
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PtcExecutionOptions? Ptc { get; init; }
    public TurnExecutionOptions Turns { get; init; } = new();
    public SubAgentExecutionOptions SubAgents { get; init; } = new();
    public ContextMaintenanceOptions ContextCompaction { get; init; } = new();
    public ToolExposureOptions ToolExposure { get; init; } = new();
}

/// <summary>
/// 工具曝光预算：限制每次 LLM 请求随附的 function schema 数量/字节。
/// <para>
/// 动机：长会话的"已发现工具面"会随 search_tools 单调增长；若全量随每次请求发送，
/// 工具定义 JSON 会长期占据上传预算的固定前缀（实测 121 个工具 ≈ 25,165 tokens / 72,600 B）。
/// 本预算把可见集收敛为「核心工具 + 最近使用/加载的非核心工具」；被淘汰的工具仍可被
/// <c>search_tools</c> 重新加载，因此不改变授权语义，只改变本轮的 schema 投递面。
/// </para>
/// <para>
/// 0 表示该轴不限制；两个轴都配置时取先到者。核心工具（<c>ToolExposurePlanner.CoreToolIds</c>）
/// 永不淘汰；无 <c>search_tools</c> 恢复路径时不启用淘汰（避免工具永久不可达）。
/// </para>
/// </summary>
public sealed record ToolExposureOptions
{
    /// <summary>默认可见工具上限（含核心工具）。121 → 48 约可减少 60% 工具定义字节。</summary>
    public const int DefaultMaxVisibleTools = 48;

    /// <summary>默认可见工具 schema 字节上限（按 <c>LlmRequestTextBudget.MeasureTools</c> 同口径）。</summary>
    public const long DefaultMaxVisibleToolBytes = 40 * 1024;

    public bool Enabled { get; init; } = true;
    public int MaxVisibleTools { get; init; } = DefaultMaxVisibleTools;
    public long MaxVisibleToolBytes { get; init; } = DefaultMaxVisibleToolBytes;

    /// <summary>
    /// 只在会话起点（首个曝光计划）收缩可见集，会话内不淘汰（S2，2026-10-27）。
    /// <para>
    /// 默认 false = 保持既有行为（每轮按预算淘汰）。置 true 后，一旦有了上一轮可见集就跳过淘汰：
    /// 淘汰会从列表中间删掉元素，使其后所有 token 错位，前缀缓存从该点起全部失效；
    /// 把这笔收缩推迟到会话边界，前缀就变成单调增长。
    /// </para>
    /// <para>
    /// 代价：长会话内可见 schema 可能超过本预算。超限不会静默——计划里的
    /// <c>BudgetDeferred</c> 与 <c>VisibleToolBytes</c> 会如实上报。
    /// </para>
    /// </summary>
    public bool EvictOnlyAtSessionStart { get; init; }
}

/// <summary>Ratios are applied to the registered model window; absolute input/upload limits remain independent.</summary>
public sealed record ContextMaintenanceOptions
{
    public double PrepareRatio { get; init; } = .60;
    public double CommitRatio { get; init; } = .65;
    public double BlockingRatio { get; init; } = .70;
    public double TargetRatio { get; init; } = .45;
    public int MinimumEpochRounds { get; init; } = 4;
    public double UploadBlockingRatio { get; init; } = .95;
    /// <summary>Maximum time without an accepted summary segment, not the entire map/reduce duration.</summary>
    public int PreparationIdleTimeoutSeconds { get; init; } = 300;
}

/// <summary>读取并补齐运行时执行配置。</summary>
public interface IRuntimeExecutionConfigService
{
    RuntimeExecutionOptions GetOptions();
}

/// <summary>子代理调用服务，隔离父执行循环与子代理生命周期。</summary>
public interface ISubAgentInvocationService
{
    Task<SubAgentInvocationResult> InvokeAsync(SubAgentInvocationRequest request, CancellationToken ct = default);
    Task<SubAgentBatchInvocationResult> InvokeBatchAsync(SubAgentBatchInvocationRequest request, CancellationToken ct = default);
}
