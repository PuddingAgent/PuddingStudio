import { request } from '@umijs/max';

export interface TokenUsageDto {
  promptTokens?: number;
  completionTokens?: number;
  totalTokens?: number;
  contextWindowTokens?: number;
  promptCacheHitTokens?: number;
  promptCacheMissTokens?: number;
}

/**
 * 单个 Turn 的耗时明细（手写冻结契约，**没有 codegen**）。
 *
 * 真源：`Source/PuddingRuntime/Services/AgentExecution/AgentTurnTimingCollector.cs`
 * 的 `ToPayload()`，随终端 `done` 帧（前端规范化为 `turn.completed`）下发并把该帧持久化/回放。
 * 键名逐字对齐后端；**全部是毫秒数**。
 *
 * 三态纪律：**没观测到的字段是 `null`（或整键缺席），不是 0**。
 * 渲染层必须把它显示成「未采集」，只有真实采到的 0 才渲染 `0 ms`。
 */
export interface TurnTimings {
  /** Turn 提交的墙钟时刻（UTC）：只用于跨进程对表，不是时长。 */
  turnStartedAtUtc?: string | null;
  /** 进入 loop 前加载/持久化会话历史的耗时。 */
  historyLoadMs?: number | null;
  /** Agent 上下文管线装配耗时（静态/工具/技能/记忆各层）。 */
  contextAssembleMs?: number | null;
  /** 上下文管线**逐阶段**耗时（阶段名 → 毫秒）。 */
  contextStagesMs?: Record<string, number> | null;
  /** 解析生效 LLM 配置的耗时。 */
  llmConfigResolveMs?: number | null;
  /** 构建发给 provider 的工具规格耗时。 */
  toolBuildMs?: number | null;
  /** 首个上下文帧就绪、可开始流式输出的时刻（相对提交）。 */
  contextReadyMs?: number | null;
  /** 首个 provider 调用交到 LLM 调用层的时刻（相对提交）。 */
  modelDispatchMs?: number | null;
  /** provider 侧：HTTP 发出 → 收到响应头的耗时。 */
  providerHeadersMs?: number | null;
  /** Provider TTFT：HTTP 发出 → 首个非空模型增量（推理/内容/工具）。 */
  providerTtftMs?: number | null;
  /** `providerTtftMs` 的计时基准：provider 派发时钟 / 本地调用时钟 / 不可用。 */
  providerTtftSource?: 'provider_dispatch' | 'local_model_call' | 'unavailable';
  /** provider 相对时刻：首个推理增量。 */
  providerFirstReasoningMs?: number | null;
  /** provider 相对时刻：首个正文增量。 */
  providerFirstContentMs?: number | null;
  /** provider 相对时刻：首个工具调用增量。 */
  providerFirstToolDeltaMs?: number | null;
  /** 端到端（相对提交）：首个助手正文帧发出的时刻。 */
  firstContentFrameMs?: number | null;
  /** provider 流内总耗时（所有轮次）。 */
  modelMs?: number | null;
  /** 工具执行总耗时（所有调用）。 */
  toolMs?: number | null;
  /** 本 Turn 的 provider 流调用次数。 */
  modelCalls?: number | null;
  /** 本 Turn 的工具调用次数。 */
  toolCalls?: number | null;
  /**
   * 同步（硬保护）压缩累计耗时；**未观察到为 null**（不用 0 掩盖）。
   * 压缩是串行阶段、能解释「受理→首增量」，但不是主模型耗时（不计入 `modelMs`）。
   */
  compactionMs?: number | null;
  /** 本 Turn 内 warm-prefix 压缩尝试次数（含延期、失败与无收益）。 */
  compactionAttempts?: number | null;
  /** 被移出发送关键路径的软维护次数（延期，不是失败，也不是「已压缩」）。 */
  deferredSoftCompactions?: number | null;
  /** 真正替换会话历史（applied）的同步压缩次数。 */
  appliedCompactions?: number | null;
  /**
   * **本次请求副本**被出站硬预算裁剪的消息条数 / 轮数（F4/F5 接缝）。
   * 它与压缩不同：完整会话记录仍然保留，只影响这一次出站副本；
   * 采到 0 表示确实没有裁剪（不许折叠成「未采集」）。
   */
  requestTrimmedMessages?: number | null;
  requestTrimmedRounds?: number | null;
  /** 首次裁剪发生的时刻（相对提交）；从未裁剪为 null。 */
  firstRequestTrimMs?: number | null;
  /** Turn 进入终态的时刻（相对提交）。 */
  completedMs?: number | null;
}

export type ContextHealthState = 'Healthy' | 'Warning' | 'Unhealthy' | 'Critical' | 'Blocking';
export type ContextCompactionLevel = 'Micro' | 'SessionMemory' | 'Full';
export type ContextCompactionMode = 'Manual' | 'Auto';

export interface ContextHealthSnapshot {
  sessionId: string;
  usedTokens: number;
  contextWindowTokens: number;
  effectiveWindowTokens: number;
  remainingTokens: number;
  usageRatio: number;
  state: ContextHealthState;
  shouldSuggestCompact: boolean;
  shouldAutoCompact: boolean;
  shouldBlockSend: boolean;
  /** 请求组装时的分层归因（上下文用量进度条分色段用）。
   *  五个桶互斥且穷尽，合计 = messageTokens；旧后端不返回时为 undefined。 */
  messageTokens?: number;
  toolDefinitionTokens?: number;
  systemMessageTokens?: number;
  historyMessageTokens?: number;
  systemPromptTokens?: number;
  compactionSummaryTokens?: number;
  conversationTokens?: number;
  toolResultTokens?: number;
  reasoningTokens?: number;
  messageCount?: number;
  toolCount?: number;
  providerPromptTokens?: number;
  providerCompletionTokens?: number;
  providerTotalTokens?: number;
  /** 用量来源（provider_usage / provider_usage_db / active_session_messages …）。
   *  与 usageConfidence 一起决定这个百分比可不可信：DB 回退用 TotalTokens（含
   *  completion），本地估算走字典，都可能明显偏离 Provider 报数。 */
  usageSource?: string;
  /** provider_reported = 可直接采信；estimated = 估算值。 */
  usageConfidence?: string;
  /**
   * F1：**上一次主请求**的 Provider 实测输入（prompt tokens，只取主调用槽位）。
   * 与 `usedTokens` 是**两个口径**：后者可能是「当前已准备好、尚未发出」请求的预算估算。
   * 两者必须并排展示、各自标注来源，不得互相覆盖（诊断 2026-10-07 §4.1 的跳变）。
   * 未采集 ⇒ undefined/null（按「未采集」处理，不用 0 冒充）。
   */
  lastMeasuredPromptTokens?: number | null;
  /** 上述实测所对应请求的原始（校准前）估算，用于解释校准系数。 */
  lastMeasuredRawEstimatedTokens?: number | null;
  /** 上述实测所属调用的身份（与日志/事件对表用）。 */
  lastMeasuredInvocationId?: string | null;
  /** 上述实测的记录时刻（ISO-8601）。 */
  lastMeasuredAtUtc?: string | null;
  usageRecordedAtUtc?: string | null;
  /** Provider 输入 token 上限；undefined = 未配置/未知（该约束不参与取小）。 */
  providerInputLimitTokens?: number | null;
  /** 容量侧给出的**实际请求输出预算**；null = 容量没给（门禁用内置回退值，见 effectiveWindowSource 的 fallback_output_reserve）。 */
  requestedOutputBudgetTokens?: number | null;
  /** 参与门禁计算的安全余量（与出站硬预算同一冻结参数）。 */
  safetyBufferTokens?: number | null;
  /**
   * 有效输入上限（effectiveWindowTokens）**为什么**比 contextWindowTokens 小。
   * 取值：output_reserve / provider_input_limit / safety_margin /
   * output_reserve_and_safety_margin / fallback_output_reserve / model_window / unknown。
   * UI 据此为「不可用于输入」的那段命名，**不得**用窗口差值反推「预留输出」。
   */
  effectiveWindowSource?: string;
  /**
   * 面板显示的**唯一**口径（后端 `ContextHealthSnapshot.Display` 投影，用户裁定 2026-10-24）。
   *
   * 主指标 = `usedTokens ÷ effectiveWindowTokens`，与压缩门禁**同一分子、同一分母**；
   * `measuredPercent` 只是次级参考（评估真实节省），不参与门禁。
   * 前端**不得**再用其它字段自行做除法——两套除法正是「面板显示 20% 而已在压缩」的来源。
   * 缺失 = 后端尚未提供（老版本），此时前端才回退到本地算式。
   */
  display?: ContextUsageDisplay | null;
}

/** 上下文用量的一层构成（键与图例一一对应，段宽 = percent）。 */
export interface ContextUsageSegment {
  key:
    | 'systemPrompt'
    | 'toolDefinitions'
    | 'compactionSummary'
    | 'conversation'
    | 'reasoning'
    | 'toolResults';
  tokens: number;
  percent: number;
}

export interface ContextUsageDisplay {
  /** 主指标分子（= usedTokens，与压缩判定同一分子）。 */
  numeratorTokens: number;
  /** 主指标分母（= effectiveWindowTokens，与压缩判定同一分母）。 */
  denominatorTokens: number;
  /** 主指标百分比（0–100，已截断）。 */
  percent: number;
  /** 与主指标同分母的可用余量（100 − percent）。 */
  remainingPercent: number;
  inputUnavailableTokens: number;
  /** 不可用于输入的部分占**模型窗口**的百分比（与主指标不同分母，不可相加）。 */
  inputUnavailablePercent: number;
  measuredNumeratorTokens?: number | null;
  measuredPercent?: number | null;
  segments: ContextUsageSegment[];
}

export interface CompactSessionRequest {
  workspaceId?: string;
  agentId?: string;
  level?: ContextCompactionLevel;
  reason?: string;
  compactionId?: string;
}

export interface ContextCompactionResult {
  outcome?: string;
  sessionId: string;
  summaryMessageId: string;
  mode: ContextCompactionMode;
  level: ContextCompactionLevel;
  beforeTokens: number;
  afterTokens: number;
  compactedMessageCount: number;
  summaryPreview: string;
  summaryMarkdown?: string;
  diagnostics?: ContextCompactionDiagnostics;
}

export interface ContextCompactionDiagnostics {
  compactionId: string;
  previousSessionId: string;
  newSessionId?: string | null;
  newSessionTitle?: string | null;
  previousLastMessageId?: string | null;
  previousLastMessageSequence?: number | null;
  activeMessageCountBefore: number;
  compactedMessageCount: number;
  keptRecentMessageCount: number;
  beforeTokens: number;
  afterTokens: number;
  summaryMessageId: string;
  summaryCharacterCount: number;
  summaryEstimatedTokens: number;
  summaryGenerator?: string;
  completedAtUtc: string;
  durationMs: number;
}

/// 压缩会话的完整响应，包含压缩结果和可选的新会话。
export interface CompactSessionResponse {
  compactionId: string;
  compaction: ContextCompactionResult;
  newSessionId: string;
  newSessionTitle: string | null;
}

/** 单轮工具调用步骤摘要（对应后端 TurnStepDto）。 */

export interface CliSessionUsage {
  driver: string;
  modelId?: string | null;
  recordedAt: string;
  inputTokens?: number | null;
  outputTokens?: number | null;
  cacheReadTokens?: number | null;
  cacheHitRatio?: number | null;
  contextUsedTokens?: number | null;
  contextWindowTokens?: number | null;
  contextSource?: 'cli' | 'request' | 'text' | null;
  windowEstimated: boolean;
}

export async function getCliSessionUsage(workspaceId: string, sessionId: string): Promise<CliSessionUsage | null> {
  const result = await request<{ usage?: CliSessionUsage | null }>(
    `/api/sessions/${encodeURIComponent(sessionId)}/cli-usage`,
    { method: 'GET', params: { workspaceId }, skipErrorHandler: true },
  );
  return result.usage ?? null;
}

export async function getContextHealth(sessionId: string): Promise<ContextHealthSnapshot> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/context-health`, {
    method: 'GET',
    // 409 `context_window_unresolved` 是**已知的暂时不可用**（早期会话未绑定 Agent 实例），
    // 不是故障：全局 request 错误处理若照常弹 toast，会在每次打开这类会话时产生错误噪音。
    // 调用方（IntentConsole）已经按服务态纪律把它降级为 unknown/未配置，这里只关掉全局 toast。
    skipErrorHandler: true,
  });
}

export interface CacheDiagnosticsReport {
  sessionId: string;
  analyzedEventCount: number;
  distinctPrefixHashCount: number;
  status: string;
  averageCacheHitRate?: number | null;
  cacheHitTokens: number;
  cacheMissTokens: number;
  cacheEligibleTokens: number;
  firstChurnAtUtc?: string | null;
  firstChurnReason?: string | null;
  firstChurnSource?: string | null;
}

export async function getCacheDiagnostics(
  sessionId: string,
  limit = 50,
): Promise<CacheDiagnosticsReport> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/cache-diagnostics`, {
    method: 'GET',
    params: { limit },
  });
}

/** 潜意识运行时快照（`GET /api/debug/subconscious/debug`，SubconsciousDebugApiController）。
 *  `state` 的已知取值只有 `running` / `paused`（后端 `SubconsciousRuntimeStates`）；
 *  该端点受 `Subconscious:DebugApiEnabled` 门控，**关闭时返回 404**（≠「未启用潜意识」）。 */
export interface SubconsciousRuntimeControlSnapshotDto {
  state: string;
  isPaused?: boolean;
  lastCommand?: string | null;
  reason?: string | null;
  requestedBy?: string | null;
  updatedAtUtc?: string;
}

export async function getSubconsciousDebugState(): Promise<SubconsciousRuntimeControlSnapshotDto> {
  return request('/api/debug/subconscious/debug', { method: 'GET' });
}

export async function compactSession(
  sessionId: string,
  req: CompactSessionRequest,
): Promise<CompactSessionResponse> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/compact`, {
    method: 'POST',
    data: req,
  });
}

export interface ActiveCompactionSnapshot {
  compactionId: string;
  startedAt: string;
  stage?: 'preparing' | 'prepared' | 'waiting' | 'applying';
  background?: boolean;
  manual?: boolean;
  completedParts?: number;
  totalParts?: number;
  merging?: boolean;
}
export async function getCompactionStatus(sessionId: string): Promise<{ activeCompaction: ActiveCompactionSnapshot | null }> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/compaction-status`, { method: 'GET', timeout: 10_000 });
}
