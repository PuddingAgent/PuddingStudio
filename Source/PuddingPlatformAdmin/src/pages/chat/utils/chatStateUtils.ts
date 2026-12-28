// ── 聊天状态纯函数 ──────────────────────────────────────
// 从 useChatState.ts 提取的模块级纯函数、常量和类型。
// 这些函数不依赖 React hooks，仅依赖参数和 import。
// ADR-062 P0-1
// ─────────────────────────────────────────────────────────────
import dayjs from 'dayjs';
import { TURN_TERMINAL_EVENTS } from '../rules';
import type {
  AdminChatStreamEvent,
  AgentMessageQueueItem,
  ContextCompactionResult,
  EnsureMainSessionRequest,
  SessionRecord,
  TokenUsageDto,
  WorkspaceAgentDto,
  WorkspaceWithPermDto,
} from '@/services/platform/api';
import type {
  AssistantStatus,
  ChatTurn,
  CompactionPresentation,
  CompactionSkippedRecord,
  SessionGroup,
  SessionListItem,
  SubAgentCardMap,
} from '../types';
import { assistantStatusLabel } from '../types';
import {
  ACTIVE_SESSION_REPLAY_POLL_INTERVAL_MS,
  CHAT_INTERACTION_RUNTIME_EVENT_TYPES,
  type ChatInteractionQueueItem,
  type ChatInteractionRuntimeEvent,
  type ChatRouteSelection,
  IDLE_SESSION_REPLAY_POLL_INTERVAL_MS,
  SESSION_EVENT_PAGE_SIZE,
  SSE_HEALTHY_REPLAY_SUPPRESSION_MS,
} from '../types/chatStateTypes';

// ── 内部辅助函数 ──────────────────────────────────────────

export const getStringValue = (value: unknown): string | undefined =>
  typeof value === 'string' && value.trim() ? value.trim() : undefined;

export function parseObjectJson(
  value: unknown,
): Record<string, unknown> | null {
  if (!value || typeof value !== 'string' || !value.trim()) return null;
  try {
    const parsed = JSON.parse(value) as unknown;
    return parsed && typeof parsed === 'object'
      ? (parsed as Record<string, unknown>)
      : null;
  } catch {
    return null;
  }
}

export function findMatchingRecentUserTurn(
  loadedTurns: ChatTurn[],
  currentTurn: ChatTurn,
): ChatTurn | undefined {
  const text = currentTurn.userMessage.text.trim();
  if (!text) return loadedTurns[loadedTurns.length - 1];
  const lowerBound = currentTurn.userMessage.timestamp - 60_000;
  return loadedTurns.find(
    (turn) =>
      turn.userMessage.text.trim() === text &&
      turn.userMessage.timestamp >= lowerBound,
  );
}

export function countCompletedAssistantTurns(turns: ChatTurn[]): number {
  return turns.filter((turn) => turn.assistant.answerMarkdown.trim().length > 0)
    .length;
}

export function tryExtractDelta(ev: {
  data?: string;
  delta?: string;
}): string | null {
  if (ev.delta) return ev.delta;
  if (ev.data) {
    try {
      const d = JSON.parse(ev.data);
      return d?.delta ?? null;
    } catch {
      return null;
    }
  }
  return null;
}

/** 仅用于客户端命令/乐观身份（发送中消息、交互队列、客户端实例等）。
 * TR-01/CU-02：禁止用于会话事件事实（eventId/时间戳/顺序/配对/终态），
 * 事件事实必须来自 canonical 信封（见 utils/canonicalEvents.ts）。 */
export const createId = () =>
  `msg-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`;
export const COMPACT_COMMAND = '/compact';
export const COMPACTION_TURN_PREFIX = 'compaction:';

/** Mirrors the connector ingress rule: slash-prefixed user text is a Pudding command. */
export const isSystemCommandText = (text: string): boolean =>
  text.trimStart().startsWith('/');

export function compactionTurnId(compactionId: string): string {
  return `${COMPACTION_TURN_PREFIX}${compactionId}`;
}

/** 压缩生命周期 canonical 事件（含未提交的 skipped 终态）。 */
const COMPACTION_LIFECYCLE_EVENT_TYPES = new Set([
  'context.compaction.started',
  'context.compaction.completed',
  'context.compaction.failed',
  'context.compaction.skipped',
]);

/**
 * 判定历史重放后「确实仍在运行」的压缩 id。
 * 为什么：bootstrap 的 lifecycleEvents 不区分压缩是否仍在运行（后端只回最近 500 条事件），
 * 前端必须自己判活——只有最后一个 compaction 事件是带非空 id 的 started 时才允许复活运行态；
 * 否则刷新页面会把「早已结束/丢失终态」的孤儿 started 冒充成“正在压缩上下文”。
 * payload 可能是对象或 JSON 字符串，解析必须健壮：任何异常一律返回 null（宁可不点亮，不误报运行中）。
 * @param serverRunning 服务端权威的压缩运行态（bootstrap.compactionRunning）。为 false 时，
 *   事件序列里任何 started 都是孤儿，直接返回 null。
 */
export function resolveRunningCompactionId(
  events: readonly unknown[] | null | undefined,
  serverRunning?: boolean | null,
): string | null {
  // 服务端权威优先（方案 1，2026-09-19）：它按 per-session 单飞锁的持有状态回答「现在
  // 是否有在途压缩」，且随进程重启归零。仅靠事件推断做不到——终态丢失的孤儿 started
  // 永远是「最后一个压缩事件」，每次刷新都会被重新点亮（用户：不定时弹出压缩 UI）。
  if (serverRunning === false) return null;
  if (!Array.isArray(events)) return null;
  let lastType: string | null = null;
  let lastPayload: Record<string, unknown> | null = null;
  for (const raw of events) {
    if (!raw || typeof raw !== 'object') continue;
    const event = raw as Record<string, unknown>;
    const type = String(event.type ?? event.Type ?? '').trim();
    if (!COMPACTION_LIFECYCLE_EVENT_TYPES.has(type)) continue;
    lastType = type;
    lastPayload = resolveLifecyclePayload(event);
  }
  if (lastType !== 'context.compaction.started' || !lastPayload) return null;
  const id = lastPayload.compactionId;
  return typeof id === 'string' && id.trim() ? id.trim() : null;
}

function resolveLifecyclePayload(
  event: Record<string, unknown>,
): Record<string, unknown> | null {
  const rawPayload = event.payload ?? event.Payload;
  if (rawPayload && typeof rawPayload === 'object') {
    return rawPayload as Record<string, unknown>;
  }
  if (typeof rawPayload === 'string' && rawPayload.trim()) {
    return parseObjectJson(rawPayload);
  }
  // 已被展平的事件（normalizeSessionEvent 之后）：compactionId 直接挂在事件顶层。
  return typeof event.compactionId === 'string' ? event : null;
}

/**
 * 压缩 started 的最大可信年龄。
 * 为什么取 30 分钟而不是活性 TTL 的 10 分钟：这是「事件自报时间 vs 浏览器当前时间」的
 * 跨机比较，必须留出时钟偏差余量；任何真实压缩都不可能跑这么久，而线上出现的
 * 误报是「8 天前」（11466m），30 分钟足以区分两者。
 */
export const COMPACTION_STARTED_MAX_AGE_MS = 30 * 60 * 1000;

/**
 * 取事件发生时刻（毫秒）。兼容 raw/Pascal/UTC 变体与字符串/数值，取不到返回 undefined。
 * 不做「取不到就当现在」的兜底——那会把未知冒充成新鲜，正是本次误报的成因。
 */
export function resolveEventOccurredAtMs(
  raw: Record<string, unknown> | null | undefined,
): number | undefined {
  if (!raw) return undefined;
  const keys = [
    'occurredAt',
    'OccurredAt',
    'occurredAtUtc',
    'OccurredAtUtc',
    'recordedAt',
    'RecordedAt',
  ];
  for (const key of keys) {
    const value = raw[key];
    if (typeof value === 'number' && Number.isFinite(value)) return value;
    if (typeof value === 'string' && value.trim()) {
      const parsed = Date.parse(value);
      if (Number.isFinite(parsed)) return parsed;
    }
  }
  return undefined;
}

/**
 * 路径无关的陈旧 started 判定：只有「刚发生」的 started 才可能是运行中的压缩。
 *
 * 为什么必需（2026-09-19 线上复现「未触发压缩却显示正在压缩上下文… 已运行 11466m」）：
 * SSE 端点在无游标时从 sequence 0 全量重放历史
 * （`SessionEventsController.EventsStream` → `after = afterSequence ?? 0` →
 * `SessionEventStreamService.FollowAsync` 无界回放），而 live 通道不带 replay 标记，
 * 按 compactionId 的判活门控只作用于 replay 路径，对它无效——于是多天前那次压缩的
 * 孤儿 started 被当成实时事件点亮，耗时按事件时间计算，就显示成「已运行 11466m」。
 *
 * 规则：started 的事件时间距今超过 COMPACTION_STARTED_MAX_AGE_MS 即判定为陈旧，
 * 一律不点亮运行态。取不到时间戳时返回 false（宁可不误杀），由服务端权威
 * （bootstrap.compactionRunning）与活性 TTL 兜底。
 */
export function isStaleCompactionStarted(
  raw: Record<string, unknown> | null | undefined,
  now: number = Date.now(),
): boolean {
  const occurredAt = resolveEventOccurredAtMs(raw);
  if (occurredAt === undefined) return false;
  return now - occurredAt > COMPACTION_STARTED_MAX_AGE_MS;
}

/**
 * 「确定新鲜」判定：有时间戳且未超过可信窗口。
 * 与 isStaleCompactionStarted 的差别在于对「无时间戳」的处理——
 * replay 帧上无法证实新鲜的事件必须当作可疑（fail-safe 不点亮），
 * 而 live 帧上无法证实陈旧的事件应当照常点亮（不误杀）。
 */
export function isFreshCompactionStarted(
  raw: Record<string, unknown> | null | undefined,
  now: number = Date.now(),
): boolean {
  const occurredAt = resolveEventOccurredAtMs(raw);
  if (occurredAt === undefined) return false;
  return now - occurredAt <= COMPACTION_STARTED_MAX_AGE_MS;
}

export const createAssistant = (
  id: string,
  renderMode: 'legacy' | 'structured',
  status: AssistantStatus,
  isStreaming: boolean,
): ChatTurn['assistant'] => ({
  id,
  status,
  timelineItems: [],
  answerMarkdown: '',
  isStreaming,
  renderMode,
});

/**
 * 「运行行」的最大可信年龄。
 *
 * 为什么必须有（与 `COMPACTION_STARTED_MAX_AGE_MS` 同一类已实测缺陷）：
 * SSE 端点在无游标时从 sequence 0 全量重放历史（见 `isStaleCompactionStarted` 注释），
 * 历史 `turn.started` 会逐条到达。若对每条都补建运行行，界面会凭空点亮一堆早已结束的
 * 空轮次，且「最新轮次」指针会被指到远古事件上，后续无主元数据全部错绑。
 * 30 分钟与压缩 started 取同一量级：跨机时钟偏差留足余量，而真实后台 Turn 极少超过它。
 */
export const TURN_STARTED_ROW_MAX_AGE_MS = 30 * 60 * 1000;

/**
 * 陈旧判定（live 口径）：只有**可证实陈旧**才拒绝点亮，取不到时间戳时不误杀。
 */
export function isStaleTurnStarted(
  raw: Record<string, unknown> | null | undefined,
  now: number = Date.now(),
): boolean {
  const occurredAt = resolveEventOccurredAtMs(raw);
  if (occurredAt === undefined) return false;
  return now - occurredAt > TURN_STARTED_ROW_MAX_AGE_MS;
}

/**
 * 新鲜判定（replay 口径）：replay 帧上无法证实新鲜的事件一律视为可疑（fail-safe 不点亮）。
 */
export function isFreshTurnStarted(
  raw: Record<string, unknown> | null | undefined,
  now: number = Date.now(),
): boolean {
  const occurredAt = resolveEventOccurredAtMs(raw);
  if (occurredAt === undefined) return false;
  return now - occurredAt <= TURN_STARTED_ROW_MAX_AGE_MS;
}

/**
 * 后台 Turn 的「运行行」：没有用户输入、也没有可挂载助手消息气泡时的运行指示承载者。
 *
 * 为什么需要：`agentRunMonitor` 挂在消息气泡内部（`AgentMessageBubble`），而子代理结果/
 * 心跳触发的后台 Turn 没有消息行 ⇒ 界面上完全没有运行指示。
 *
 * 纪律：
 *  - **不伪造用户消息**：`userMessage.text` 留空，`buildMessageBlocks` 对空正文不产用户块；
 *  - 身份用 canonical `turnId`，因此后续正文/工具/终态事件与它收敛到同一行，
 *    历史对账（按 turnId 合并）也能把真实行替换进来；
 *  - assistant 置 `thinking + isStreaming`：本仓 `AssistantStatus` 没有 `running`，
 *    这就是既有「运行中」的表达（`metadata` 恢复路径同一写法），阶段文案由 `TurnStatus` 负责。
 */
export function createTurnStartedRow(input: {
  turnId: string;
  occurredAtMs?: number;
  sourceId?: string;
  sourceName?: string;
  avatarEmoji?: string;
  avatarUrl?: string;
}): ChatTurn {
  const sourceId = input.sourceId?.trim() || 'agent';
  return {
    turnId: input.turnId,
    source: {
      sourceId,
      sourceType: 'agent',
      displayName: input.sourceName?.trim() || 'AI 助手',
      avatarEmoji: input.avatarEmoji || '🤖',
      avatarColor: stringToColor(sourceId),
      avatarUrl: input.avatarUrl,
    },
    userMessage: {
      id: `umsg:turn-started:${input.turnId}`,
      text: '',
      timestamp: input.occurredAtMs ?? Date.now(),
      status: 'success',
    },
    assistant: createAssistant(
      `amsg:turn-started:${input.turnId}`,
      'structured',
      'thinking',
      true,
    ),
  };
}

export const normalizeUsage = (
  usage?: TokenUsageDto,
): TokenUsageDto | undefined =>
  usage
    ? {
        promptTokens: usage.promptTokens,
        completionTokens: usage.completionTokens,
        totalTokens: usage.totalTokens,
        contextWindowTokens: usage.contextWindowTokens,
        promptCacheHitTokens: usage.promptCacheHitTokens,
        promptCacheMissTokens: usage.promptCacheMissTokens,
      }
    : undefined;

export const isReasoningStep = (status?: string) => {
  const key = (status || '').toLowerCase();
  return key.startsWith('thinking') || key.startsWith('reasoning');
};

export const getStepTone = (
  status?: string,
): 'executing' | 'success' | 'error' => {
  const key = (status || '').toLowerCase();
  if (key.includes('error') || key.includes('fail') || key.includes('cancel'))
    return 'error';
  if (
    key.includes('done') ||
    key.includes('success') ||
    key.includes('complete')
  )
    return 'success';
  if (key.includes('tool_call')) return 'executing';
  return 'executing';
};

export const getStepMessage = (payload: {
  message?: string;
  [key: string]: unknown;
}) => {
  if (typeof payload.message === 'string' && payload.message.trim())
    return payload.message;
  const fallback = Object.entries(payload)
    .filter(
      ([k, v]) =>
        k !== 'status' &&
        k !== 'type' &&
        v !== undefined &&
        v !== null &&
        v !== '',
    )
    .map(([k, v]) => `${k}: ${typeof v === 'string' ? v : JSON.stringify(v)}`)
    .join(' | ');
  return fallback || '执行步骤更新';
};

export const formatTime = (ts: number) => {
  const diff = dayjs().diff(dayjs(ts), 'minute');
  if (diff < 1) return '刚刚';
  if (diff < 60) return `${diff}分钟前`;
  return dayjs(ts).format('MM-DD HH:mm');
};

// ── 导出纯函数 ────────────────────────────────────────────

export function confirmOptimisticTurn(
  turns: ChatTurn[],
  optimisticTurnId: string,
  confirmedTurnId: string,
  confirmedMessageId: string,
): ChatTurn[] {
  return turns.map((turn) =>
    turn.turnId !== optimisticTurnId
      ? turn
      : {
          ...turn,
          turnId: confirmedTurnId,
          userMessage: {
            ...turn.userMessage,
            id: confirmedMessageId,
            status: 'success' as const,
          },
        },
  );
}

export function parseSessionEventTimestampMs(
  value: unknown,
  fallback = Date.now(),
): number {
  if (typeof value === 'number' && Number.isFinite(value)) return value;
  if (typeof value !== 'string' || !value.trim()) return fallback;
  const numeric = Number(value);
  if (Number.isFinite(numeric)) return numeric;
  const parsed = Date.parse(value);
  return Number.isFinite(parsed) ? parsed : fallback;
}

export const stringToColor = (str: string) => {
  let hash = 0;
  for (let i = 0; i < str.length; i++)
    hash = str.charCodeAt(i) + ((hash << 5) - hash);
  const colors = [
    'var(--avatar-0)',
    'var(--avatar-1)',
    'var(--avatar-2)',
    'var(--avatar-3)',
    'var(--avatar-4)',
    'var(--avatar-5)',
    'var(--avatar-6)',
    'var(--avatar-7)',
    'var(--avatar-8)',
    'var(--avatar-9)',
  ];
  return colors[Math.abs(hash) % colors.length];
};

export const getAgentName = (a: WorkspaceAgentDto) =>
  a.displayName || a.name || '智能体';

export const formatCompactSuccessMessage = (
  result: Pick<
    ContextCompactionResult,
    'beforeTokens' | 'afterTokens' | 'compactedMessageCount'
  > &
    Partial<ContextCompactionResult>,
  successor?: {
    newSessionId?: string | null;
    newSessionTitle?: string | null;
  },
) => {
  const diagnostics = result.diagnostics;
  const tokenLine =
    result.beforeTokens > 0
      ? `\n\nToken 估算：${result.beforeTokens} → ${result.afterTokens}`
      : '';
  const hasSummary =
    diagnostics === undefined ||
    Boolean(result.summaryMessageId) ||
    Boolean(result.summaryPreview?.trim()) ||
    diagnostics.summaryCharacterCount > 0;
  const headline =
    result.compactedMessageCount > 0
      ? `上下文已压缩，覆盖 ${result.compactedMessageCount} 条历史消息。`
      : hasSummary
        ? '已生成当前会话摘要。'
        : '当前没有可压缩的会话内容。';

  if (!diagnostics) return `${headline}${tokenLine}`;

  const nextSessionId =
    successor?.newSessionId ?? diagnostics.newSessionId ?? null;
  const lines = [
    `${headline}${tokenLine}`,
    '',
    '### 压缩诊断',
    `- Compaction ID：\`${diagnostics.compactionId}\``,
    `- 旧 Session：\`${diagnostics.previousSessionId}\``,
    diagnostics.previousLastMessageId
      ? `- 最后消息：\`${diagnostics.previousLastMessageId}\``
      : null,
    `- 旧 Session 大小：${diagnostics.beforeTokens} tokens / ${diagnostics.activeMessageCountBefore} messages`,
    `- 摘要大小：${diagnostics.summaryCharacterCount} chars / ${diagnostics.summaryEstimatedTokens} tokens`,
    diagnostics.summaryGenerator
      ? `- 摘要生成器：\`${diagnostics.summaryGenerator}\``
      : null,
    nextSessionId ? `- 新 Session：\`${nextSessionId}\`` : null,
    `- 完成时间：\`${diagnostics.completedAtUtc}\``,
  ].filter((line): line is string => line !== null);
  return lines.join('\n');
};

export function removeInjectedSteeringQueueItem(
  queue: ChatInteractionQueueItem[],
  steeringId: string,
): ChatInteractionQueueItem[] {
  return queue.filter(
    (item) =>
      item.steeringId !== steeringId || item.status !== 'steering_injected',
  );
}

export function resolveSubAgentTaskSummary(
  event: Record<string, unknown>,
): string {
  return (
    getStringValue(event.task_summary) ??
    getStringValue(event.task) ??
    getStringValue(event.taskSummary) ??
    getStringValue(event.template) ??
    '处理中...'
  );
}

export function toChatInteractionQueueItem(
  item: AgentMessageQueueItem,
): ChatInteractionQueueItem {
  return {
    id: item.deliveryId,
    text: item.content,
    createdAt: item.createdAt,
    status: item.status,
    source: 'backend_message_queue',
    error: item.lastError,
    // Phase 2：后端投影字段直接透传（substate/deferCount/executionState/position）。
    substate: item.substate,
    deferCount: item.deferCount,
    executionState: item.executionState,
    position: item.position,
    // Phase 2：substate 优先驱动 waitReason —— waiting → 'busy-wait'，其他 → null；
    // 旧后端（无 substate）回落 P1#10 isBusyWaitRetry 嗅探作过渡兜底。
    waitReason:
      item.substate != null
        ? item.substate === 'waiting'
          ? 'busy-wait'
          : null
        : isBusyWaitRetry(item.status, item.lastError)
          ? 'busy-wait'
          : null,
    metadata: {
      deliveryId: item.deliveryId,
      queueKind: item.queueKind,
      messageId: item.messageId,
      priority: String(item.priority),
      attemptCount: String(item.attemptCount),
      roomId: item.roomId ?? '',
      ...(item.deferCount != null
        ? { deferCount: String(item.deferCount) }
        : {}),
      ...(item.executionState != null
        ? { executionState: item.executionState }
        : {}),
      ...(item.position != null ? { position: String(item.position) } : {}),
    },
  };
}

/**
 * P1#10 过渡防御：识别 busy-wait 假 retrying —— status=retrying 且 lastError
 * JSON 含 "executionState":"Busy" 时视为 busy-wait（计数归排队、不渲染错误）。
 * try/catch 解析 lastError，解析失败（纯文本错误）不抛，回落子串匹配。
 * 后端部署后此类项将直接以 queued 到达，此函数可移除。
 */
function isBusyWaitRetry(status: string, lastError?: string): boolean {
  if (status !== 'retrying' || !lastError) return false;
  try {
    const parsed = JSON.parse(lastError) as { executionState?: unknown };
    if (
      parsed &&
      typeof parsed === 'object' &&
      parsed.executionState === 'Busy'
    ) {
      return true;
    }
  } catch {
    // lastError 非 JSON（纯文本）→ 回落子串匹配，仍不抛
  }
  return lastError.includes('"executionState":"Busy"');
}

export function resolveSubAgentTerminalOutput(
  event: Record<string, unknown>,
): string {
  return (
    getStringValue(event.result_summary) ??
    getStringValue(event.resultSummary) ??
    getStringValue(event.reply) ??
    getStringValue(event.error) ??
    ''
  );
}

export function toChatInteractionRuntimeEvent(
  event: AdminChatStreamEvent,
  agentId?: string,
): ChatInteractionRuntimeEvent | null {
  if (!agentId || !CHAT_INTERACTION_RUNTIME_EVENT_TYPES.has(event.type))
    return null;
  const anyEvent = event as Record<string, unknown>;
  const status = getStringValue(anyEvent.status)?.toLowerCase();
  if (!status) return null;

  const now = Date.now();
  if (event.type === 'voice_capture_status') {
    return {
      type: event.type,
      agentId,
      status,
      sessionId:
        getStringValue(anyEvent.voiceSessionId) ??
        getStringValue(anyEvent.sessionId),
      now,
    };
  }
  if (event.type === 'voice_playback_status') {
    return {
      type: event.type,
      agentId,
      status,
      deliveryId:
        getStringValue(anyEvent.deliveryId) ??
        getStringValue(anyEvent.voiceSessionId) ??
        getStringValue(anyEvent.sessionId),
      now,
    };
  }
  if (event.type === 'camera_capture_status') {
    return {
      type: event.type,
      agentId,
      status,
      sessionId:
        getStringValue(anyEvent.cameraSessionId) ??
        getStringValue(anyEvent.sessionId),
      artifactId:
        getStringValue(anyEvent.artifactId) ??
        getStringValue(anyEvent.visionArtifactId),
      now,
    };
  }
  if (event.type === 'visual_reasoning_status') {
    return {
      type: event.type,
      agentId,
      status,
      sessionId:
        getStringValue(anyEvent.visionSessionId) ??
        getStringValue(anyEvent.sessionId),
      now,
    };
  }
  return null;
}

export function getChatRouteSelectionFromSearch(
  search: string,
): ChatRouteSelection {
  const params = new URLSearchParams(search);
  const workspaceId = params.get('workspaceId')?.trim() || params.get('workspace')?.trim() || undefined;
  const agentId = params.get('agentId')?.trim() || undefined;
  const sessionId = params.get('sessionId')?.trim() || undefined;
  return {
    ...(workspaceId ? { workspaceId } : {}),
    ...(agentId ? { agentId } : {}),
    ...(sessionId ? { sessionId } : {}),
  };
}

export function resolveInitialWorkspaceId(
  workspaces: WorkspaceWithPermDto[],
  requestedWorkspaceId?: string,
): string | undefined {
  if (
    requestedWorkspaceId &&
    workspaces.some(
      (workspace) => workspace.workspaceId === requestedWorkspaceId,
    )
  ) {
    return requestedWorkspaceId;
  }
  return (
    workspaces.find(
      (workspace) =>
        workspace.workspaceId === 'default' &&
        workspace.isEnabled &&
        !workspace.isFrozen,
    )?.workspaceId ??
    workspaces.find((workspace) => workspace.workspaceId === 'default')
      ?.workspaceId ??
    workspaces.find((workspace) => workspace.isEnabled && !workspace.isFrozen)
      ?.workspaceId ??
    workspaces[0]?.workspaceId
  );
}

export function resolveInitialAgentId(
  agents: WorkspaceAgentDto[],
  requestedAgentId?: string,
): string | undefined {
  if (
    requestedAgentId &&
    agents.some((agent) => agent.agentId === requestedAgentId)
  )
    return requestedAgentId;
  return (
    agents.find((agent) => agent.isEnabled && !agent.isFrozen)?.agentId ??
    agents.find((agent) => agent.isEnabled)?.agentId ??
    agents[0]?.agentId
  );
}

export function buildAgentMainSessionRequest(
  workspaceId: string | undefined,
  agent: WorkspaceAgentDto | undefined,
): EnsureMainSessionRequest | null {
  if (!workspaceId || !agent?.agentId) return null;
  return {
    workspaceId,
    principalKind: 'agent',
    principalId: agent.agentId,
    agentTemplateId: agent.sourceTemplateId || `global:${agent.agentId}`,
    title: getAgentName(agent),
  };
}

export function toSessionListItem(
  session: SessionRecord,
  fallbackTitle = '对话',
): SessionListItem {
  return {
    sessionId: session.sessionId,
    title:
      session.title?.trim() ||
      session.agentTemplateId?.replace('global:', '') ||
      fallbackTitle,
    timestamp:
      new Date(session.lastActiveAt || session.createdAt).getTime() ||
      Date.now(),
    agentTemplateId: session.agentTemplateId,
    agentInstanceId: session.agentInstanceId,
    channelId: session.channelId,
    sessionRole: session.sessionRole,
    principalKind: session.principalKind,
    principalId: session.principalId,
  };
}

export function resolveSessionAgentId(session: SessionListItem | undefined, fallback?: string): string | undefined {
  return session?.agentInstanceId || (session?.principalKind === 'agent' ? session.principalId : undefined) || fallback;
}

export const groupSessions = (raw: SessionListItem[]): SessionGroup[] => {
  const now = dayjs();
  const groups: Record<string, SessionListItem[]> = {};
  for (const s of raw) {
    const d = dayjs(s.timestamp);
    let key: string;
    if (d.isSame(now, 'day')) key = '今天';
    else if (d.isSame(now.subtract(1, 'day'), 'day')) key = '昨天';
    else if (d.isAfter(now.subtract(7, 'day'))) key = '本周';
    else key = '更早';
    const items = groups[key] ?? [];
    items.push(s);
    groups[key] = items;
  }
  return ['今天', '昨天', '本周', '更早']
    .filter((k) => groups[k]?.length)
    .map((label) => ({
      label,
      items: (groups[label] ?? []).sort((a, b) => b.timestamp - a.timestamp),
    }));
};

export function shouldAdvanceSequenceForSessionEvent(
  type: string,
  hasTargetTurn: boolean,
): boolean {
  if (CHAT_INTERACTION_RUNTIME_EVENT_TYPES.has(type)) return true;
  if (type === 'steering.created' || type === 'steering.injected') return true;
  return hasTargetTurn;
}

export function shouldReplayEventsAfterHistory(turns: ChatTurn[]): boolean {
  const latest = turns[turns.length - 1];
  if (!latest) return true;
  const assistant = latest.assistant;
  return (
    assistant.isStreaming ||
    assistant.status === 'thinking' ||
    assistant.status === 'executing' ||
    assistant.status === 'streaming' ||
    assistant.answerMarkdown.trim().length === 0
  );
}

export function isActiveAssistantTurn(turn: ChatTurn): boolean {
  if (turn.turnId.startsWith(COMPACTION_TURN_PREFIX)) return false;
  return (
    turn.assistant.isStreaming ||
    turn.assistant.status === 'thinking' ||
    turn.assistant.status === 'executing' ||
    turn.assistant.status === 'streaming'
  );
}

export function hasBlockingActiveTurn(
  turns: ChatTurn[],
  activeMessageIds: Iterable<string>,
  messageIdToTurnId: ReadonlyMap<string, string>,
): boolean {
  return (
    turns.some(isActiveAssistantTurn) ||
    hasTrackedActiveSessionMessages(activeMessageIds, messageIdToTurnId, turns)
  );
}

export function getTrackedActiveMessageIds(
  activeMessageIds: Iterable<string>,
  messageIdToTurnId: ReadonlyMap<string, string>,
  turns: ChatTurn[],
): string[] {
  const activeTurnIds = new Set(
    turns.filter(isActiveAssistantTurn).map((turn) => turn.turnId),
  );
  const tracked: string[] = [];
  for (const messageId of activeMessageIds) {
    const turnId = messageIdToTurnId.get(messageId);
    if (turnId && activeTurnIds.has(turnId)) {
      tracked.push(messageId);
    }
  }
  return tracked;
}

export function hasTrackedActiveSessionMessages(
  activeMessageIds: Iterable<string>,
  messageIdToTurnId: ReadonlyMap<string, string>,
  turns: ChatTurn[],
): boolean {
  return (
    getTrackedActiveMessageIds(activeMessageIds, messageIdToTurnId, turns)
      .length > 0
  );
}

export function removeTrackedActiveMessageIdsForTurn(
  activeMessageIds: Set<string>,
  messageIdToTurnId: ReadonlyMap<string, string>,
  turnId: string,
  terminalMessageId?: string | null,
): number {
  let removed = 0;
  for (const [trackedMessageId, trackedTurnId] of messageIdToTurnId) {
    if (trackedTurnId !== turnId) continue;
    if (activeMessageIds.delete(trackedMessageId)) removed++;
  }
  if (terminalMessageId && activeMessageIds.delete(terminalMessageId))
    removed++;
  return removed;
}

export function getHistoryReconcileBlockReason(
  currentTurns: ChatTurn[],
  loadedTurns: ChatTurn[],
): string | null {
  const currentLatest = currentTurns[currentTurns.length - 1];
  if (!currentLatest) return null;

  const currentHasActiveTurn = currentTurns.some(isActiveAssistantTurn);
  const loadedCurrentLatest = findMatchingRecentUserTurn(
    loadedTurns,
    currentLatest,
  );
  const loadedHasCurrentLatest = loadedCurrentLatest != null;

  if (currentHasActiveTurn && !loadedHasCurrentLatest) {
    return 'active-turn-not-materialized';
  }

  const currentAnswer = currentLatest.assistant.answerMarkdown?.trim() ?? '';
  const loadedAnswer =
    loadedCurrentLatest?.assistant.answerMarkdown?.trim() ?? '';
  if (
    currentLatest.assistant.status === 'success' &&
    currentAnswer.length > 0 &&
    loadedAnswer !== currentAnswer
  ) {
    return 'completed-turn-not-materialized';
  }

  if (currentTurns.length > loadedTurns.length && !loadedHasCurrentLatest) {
    return 'history-older-than-visible-turns';
  }

  if (currentTurns.length > loadedTurns.length && loadedHasCurrentLatest) {
    return 'frontend-ahead-of-server';
  }

  return null;
}

export const HISTORICAL_REPLAY_TERMINAL_EVENTS = new Set([
  ...TURN_TERMINAL_EVENTS,
  'session.closed',
  'context.compaction.completed',
  'context.compaction.failed',
  'context.compaction.skipped',
]);

export function shouldHydrateSessionEventReplay(
  events: Array<{ type: string }>,
): boolean {
  return events.some((event) =>
    HISTORICAL_REPLAY_TERMINAL_EVENTS.has(event.type),
  );
}

/** 子代理运行事实只进入独立运行投影，不得回退绑定到主消息 Turn。 */
export function isSubAgentConversationEvent(type: unknown): boolean {
  return typeof type === 'string' && type.startsWith('subagent.');
}

export function resolveTerminalAssistantMarkdown(
  currentMarkdown: string,
  terminalReply?: string | null,
): string {
  const current = currentMarkdown ?? '';
  const reply = terminalReply ?? '';
  if (!current) return reply || '(无回复)';
  if (!reply) return current;
  if (current.includes(reply)) return current;
  if (reply.includes(current)) return reply;
  if (reply.startsWith(current)) return reply;
  const maxOverlap = Math.min(current.length, reply.length);
  for (let n = maxOverlap; n > 0; n--) {
    if (current.endsWith(reply.slice(0, n))) {
      return current + reply.slice(n);
    }
  }
  // 分叉且无后缀衔接：以服务端 reply 为准（canonical 事实，与刷新后的持久化
  // 投影一致）。旧实现把 reply 整段拼在 current 之后——流内任何一次偏差
  // （重叠修剪误删、快照替换、replay 竞态）都会让整段正文显示两遍。
  return reply;
}

/**
 * 应用缓冲的回答增量。
 * `baseLength` 是增量入队时 answerMarkdown 的基准长度：
 *  - 长度未变 → 正常追加；
 *  - 长度漂移（activeRun 快照/投影刷新已把 answerMarkdown 推进或替换，缓冲内容
 *    已包含于新基准或已被服务端文本覆盖）→ 丢弃缓冲。盲目追加会造成同一段正文
 *    在直播期间重复两遍（BUG：轨迹/输出分裂的姊妹缺陷，刷新后消失）。
 *  - 不传 baseLength（恢复/终态回填等无基准场景）→ 保持原直追语义。
 */
export function applyBufferedDeltaToTurn(
  turn: ChatTurn,
  delta: string,
  baseLength?: number,
): ChatTurn {
  if (!delta) return turn;
  const current = turn.assistant.answerMarkdown;
  if (typeof baseLength === 'number' && current.length !== baseLength) {
    return turn;
  }
  return {
    ...turn,
    assistant: {
      ...turn.assistant,
      renderMode: 'structured' as const,
      answerMarkdown: current + delta,
    },
  };
}

export function shouldResetSequenceForSessionChange(
  previousSessionId?: string | null,
  nextSessionId?: string | null,
): boolean {
  return Boolean(
    previousSessionId && nextSessionId && previousSessionId !== nextSessionId,
  );
}

export function buildSessionEventReplayUrl(
  sessionId: string,
  from: number,
  limit: number,
): string {
  const afterExclusive = Math.max(0, from - 1);
  return `/api/sessions/${encodeURIComponent(sessionId)}/events?from=${encodeURIComponent(String(afterExclusive))}&limit=${encodeURIComponent(String(limit))}`;
}

export function getSessionEventSequenceNum(item: unknown): number | null {
  if (!item || typeof item !== 'object') return null;
  const obj = item as Record<string, unknown>;
  const direct = Number(
    obj.sequence ?? obj.Sequence ?? obj.sequenceNum ?? obj.SequenceNum,
  );
  if (Number.isFinite(direct)) return direct;

  const payload =
    typeof obj.payload === 'object' && obj.payload
      ? (obj.payload as Record<string, unknown>)
      : typeof obj.Payload === 'object' && obj.Payload
        ? (obj.Payload as Record<string, unknown>)
        : parseObjectJson(obj.payload ?? obj.Payload);
  const payloadSeq = Number(payload?.sequenceNum ?? payload?.SequenceNum);
  return Number.isFinite(payloadSeq) ? payloadSeq : null;
}

export function resolveSessionReplayCursorSequence(page: {
  events?: unknown[];
  Events?: unknown[];
  maxSequence?: unknown;
  MaxSequence?: unknown;
  totalEventCount?: unknown;
  TotalEventCount?: unknown;
}): number | null {
  const rawMax = page.maxSequence ?? page.MaxSequence;
  const max = Number(rawMax);
  if (Number.isFinite(max) && max >= 0) return max;

  const rawTotal = page.totalEventCount ?? page.TotalEventCount;
  const total = Number(rawTotal);
  if (Number.isFinite(total) && total >= 0) return total;

  const events = Array.isArray(page.events)
    ? page.events
    : Array.isArray(page.Events)
      ? page.Events
      : [];
  const maxSeq = events
    .map(getSessionEventSequenceNum)
    .filter((seq): seq is number => seq !== null)
    .reduce((max, seq) => Math.max(max, seq), -Infinity);
  return Number.isFinite(maxSeq) ? maxSeq : null;
}

export function resolveActiveSessionReplayFromSequence(
  lastSequenceNum: number,
  pageSize: number,
): number {
  const cursor = Number.isFinite(lastSequenceNum)
    ? Math.max(0, Math.floor(lastSequenceNum))
    : 0;
  const size = Number.isFinite(pageSize)
    ? Math.max(1, Math.floor(pageSize))
    : SESSION_EVENT_PAGE_SIZE;
  return Math.max(1, cursor - size + 1);
}

export function resolveSessionReplayPollInterval(
  hasActiveMessages: boolean,
): number {
  return hasActiveMessages
    ? ACTIVE_SESSION_REPLAY_POLL_INTERVAL_MS
    : IDLE_SESSION_REPLAY_POLL_INTERVAL_MS;
}

export function shouldRunSessionReplayCompensation(input: {
  hasActiveMessages: boolean;
  lastSseEventAt: number | null | undefined;
  now: number;
  healthyWindowMs?: number;
}): boolean {
  if (!input.hasActiveMessages) return false;
  if (input.lastSseEventAt === null || input.lastSseEventAt === undefined)
    return true;
  const healthyWindowMs =
    input.healthyWindowMs ?? SSE_HEALTHY_REPLAY_SUPPRESSION_MS;
  return input.now - input.lastSseEventAt >= healthyWindowMs;
}

export function resolveTurnIdForEvent(
  event: {
    type?: unknown;
    turnId?: unknown;
    messageId?: unknown;
    fanout_index?: unknown;
  },
  messageIdToTurnId: ReadonlyMap<string, string>,
  latestTurnId: string | null,
  latestTurnCanReceiveUnknownMetadata = true,
): string | null {
  const directTurnId = typeof event.turnId === 'string' ? event.turnId : null;
  if (directTurnId) return directTurnId;

  const messageId =
    typeof event.messageId === 'string' ? event.messageId : null;
  if (messageId) {
    const mapped = messageIdToTurnId.get(messageId);
    if (mapped) return mapped;
    const fanoutIndex = Number(event.fanout_index ?? 0);
    if (
      event.type === 'metadata' &&
      Number.isFinite(fanoutIndex) &&
      fanoutIndex > 0
    )
      return null;
    return event.type === 'metadata' && latestTurnCanReceiveUnknownMetadata
      ? latestTurnId
      : null;
  }

  return latestTurnId;
}

export function canBindUnknownMetadataToTurn(
  turn: ChatTurn | undefined,
): boolean {
  if (!turn) return false;
  return (
    turn.assistant.answerMarkdown.trim().length === 0 ||
    turn.assistant.isStreaming ||
    turn.assistant.status === 'thinking' ||
    turn.assistant.status === 'executing' ||
    turn.assistant.status === 'streaming'
  );
}

export function inferParentSessionIdFromSubSessionId(
  subSessionId?: string | null,
): string | null {
  if (!subSessionId) return null;
  const markerIndex = subSessionId.lastIndexOf('-sub-');
  if (markerIndex <= 0) return null;
  return subSessionId.slice(0, markerIndex);
}

export function filterSubAgentCardsForSession(
  cards: SubAgentCardMap,
  sessionId: string | null | undefined,
): SubAgentCardMap {
  if (!sessionId) return {};
  return Object.fromEntries(
    Object.entries(cards).filter(([, card]) => {
      const parentSessionId =
        card.parentSessionId ??
        inferParentSessionIdFromSubSessionId(card.subSessionId);
      return parentSessionId === sessionId;
    }),
  );
}

/** Agent-first 路由尚未选中侧栏会话时，托盘坞仍应绑定已解析出的主会话。 */
export function resolveSubAgentDockSessionId(
  selectedSessionId?: string | null,
  mainSessionId?: string | null,
): string | null {
  return selectedSessionId ?? mainSessionId ?? null;
}

const COMPACTION_STATE_PRECEDENCE: Record<
  CompactionPresentation['state'],
  number
> = {
  unknown: 0,
  checking: 1,
  running: 2,
  skipped: 3,
  failed: 4,
  completed: 5,
};

export function normalizeCompactionRecordId(rawId?: string | null): string {
  const trimmed = (rawId ?? '').trim();
  if (!trimmed) return 'unidentified-compaction';
  return trimmed.startsWith(COMPACTION_TURN_PREFIX)
    ? trimmed.slice(COMPACTION_TURN_PREFIX.length) || 'unidentified-compaction'
    : trimmed;
}

function getCompactionItem(turn: ChatTurn) {
  return turn.assistant.timelineItems?.find(
    (item) => item.compaction || item.type === 'subconscious_step',
  );
}

function getCompactionState(turn: ChatTurn): CompactionPresentation['state'] {
  const item = getCompactionItem(turn);
  if (item?.compaction?.state) return item.compaction.state;
  if (turn.assistant.status === 'error') return 'failed';
  if (turn.assistant.status === 'cancelled') return 'unknown';
  if (
    turn.assistant.status === 'executing' ||
    turn.assistant.status === 'thinking'
  ) {
    return 'checking';
  }
  return 'completed';
}

function getCompactionTimestamp(turn: ChatTurn): number {
  const item = getCompactionItem(turn);
  const candidate =
    item?.compaction?.endedAt ??
    item?.timestamp ??
    turn.userMessage.timestamp;
  return typeof candidate === 'number' && Number.isFinite(candidate)
    ? candidate
    : 0;
}

function mergeSkippedRecordLists(
  ...lists: ReadonlyArray<readonly CompactionSkippedRecord[] | undefined>
): CompactionSkippedRecord[] {
  const byId = new Map<string, CompactionSkippedRecord>();
  for (const list of lists) {
    if (!list) continue;
    for (const record of list) {
      const id = normalizeCompactionRecordId(record.id);
      const prev = byId.get(id);
      if (!prev) {
        byId.set(id, { ...record, id });
        continue;
      }
      const prevTime = prev.endedAt ?? prev.startedAt ?? 0;
      const nextTime = record.endedAt ?? record.startedAt ?? 0;
      const newer = nextTime >= prevTime ? record : prev;
      const older = newer === record ? prev : record;
      byId.set(id, {
        id,
        reason: newer.reason || older.reason,
        startedAt: older.startedAt ?? newer.startedAt,
        endedAt: newer.endedAt ?? older.endedAt,
      });
    }
  }
  return Array.from(byId.values()).sort(
    (a, b) => (b.endedAt ?? b.startedAt ?? 0) - (a.endedAt ?? a.startedAt ?? 0),
  );
}

function attachCompactionMetadata(
  turn: ChatTurn,
  patch: {
    startedAt?: number;
    endedAt?: number;
    skippedRecords?: CompactionSkippedRecord[];
    previousFailures?: CompactionSkippedRecord[];
    relatedRequests?: CompactionPresentation['relatedRequests'];
  },
): ChatTurn {
  const items = turn.assistant.timelineItems ?? [];
  const targetIndex = items.findIndex(
    (item) => item.compaction || item.type === 'subconscious_step',
  );
  if (targetIndex < 0) return turn;
  const currentItem = items[targetIndex];
  const currentCompaction = currentItem.compaction ?? {
    id: turn.turnId,
    state: getCompactionState(turn),
  };
  const nextSkipped =
    patch.skippedRecords && patch.skippedRecords.length > 0
      ? mergeSkippedRecordLists(
          currentCompaction.skippedRecords,
          patch.skippedRecords,
        )
      : currentCompaction.skippedRecords;
  const nextCompaction: CompactionPresentation = {
    ...currentCompaction,
    ...(patch.previousFailures ? { previousFailures: patch.previousFailures } : {}),
    ...(patch.relatedRequests ? { relatedRequests: patch.relatedRequests } : {}),
    startedAt: currentCompaction.startedAt ?? patch.startedAt,
    endedAt: currentCompaction.endedAt ?? patch.endedAt,
    ...(nextSkipped && nextSkipped.length > 0
      ? { skippedRecords: nextSkipped }
      : {}),
  };
  return {
    ...turn,
    assistant: {
      ...turn.assistant,
      timelineItems: items.map((item, idx) =>
        idx === targetIndex ? { ...item, compaction: nextCompaction } : item,
      ),
    },
  };
}

/**
 * 规整聊天流中的 `compaction:*` 伪 turn（噪声收敛）：
 * 1. 按规范化 `compactionId` 去重（避免 bootstrap/SSE/历史合并产生重复卡，并保留更早的 startedAt 以维持耗时）；
 * 2. `skipped` 记录不单独成卡（收进 `skippedRecords`，有 `completed` 卡时折叠进其「详情」）；
 * 3. `completed` 终态最多保留最新 1 张（且保留记录 ID、结束时间、耗时等「详情」字段）；
 * 4. `running`/`checking`/`failed`/`unknown` 保持可见（同样按 `compactionId` 去重）。
 */
export function consolidateCompactionTurns(
  turns: readonly ChatTurn[],
  extraSkippedRecords?: readonly CompactionSkippedRecord[],
): ChatTurn[] {
  const dedupedByCompactionId = new Map<
    string,
    {
      turn: ChatTurn;
      index: number;
      state: CompactionPresentation['state'];
      timestamp: number;
    }
  >();

  turns.forEach((turn, index) => {
    if (!turn.turnId.startsWith(COMPACTION_TURN_PREFIX)) return;
    const item = getCompactionItem(turn);
    const id = normalizeCompactionRecordId(item?.compaction?.id ?? turn.turnId);
    const state = getCompactionState(turn);
    const timestamp = getCompactionTimestamp(turn);
    const existing = dedupedByCompactionId.get(id);
    if (!existing) {
      dedupedByCompactionId.set(id, { turn, index, state, timestamp });
      return;
    }
    const existingRank = COMPACTION_STATE_PRECEDENCE[existing.state];
    const nextRank = COMPACTION_STATE_PRECEDENCE[state];
    const nextWins =
      nextRank > existingRank ||
      (nextRank === existingRank && timestamp >= existing.timestamp);
    const winner = nextWins ? { turn, index, state, timestamp } : existing;
    const loser = nextWins ? existing : { turn, index, state, timestamp };
    const loserItem = getCompactionItem(loser.turn);
    const mergedTurn = attachCompactionMetadata(winner.turn, {
      startedAt: loserItem?.compaction?.startedAt,
      endedAt: loserItem?.compaction?.endedAt,
      skippedRecords: loserItem?.compaction?.skippedRecords,
    });
    dedupedByCompactionId.set(id, { ...winner, turn: mergedTurn });
  });

  const collectedSkipped: CompactionSkippedRecord[] = [];
  let latestCompletedKey: string | null = null;
  let latestCompletedEntry: {
    turn: ChatTurn;
    index: number;
    timestamp: number;
  } | null = null;

  for (const [id, entry] of dedupedByCompactionId.entries()) {
    const item = getCompactionItem(entry.turn);
    if (item?.compaction?.skippedRecords?.length) {
      collectedSkipped.push(...item.compaction.skippedRecords);
    }
    if (entry.state === 'skipped') {
      collectedSkipped.push({
        id,
        reason: item?.message?.trim() || undefined,
        startedAt: item?.compaction?.startedAt,
        endedAt:
          item?.compaction?.endedAt ??
          (entry.timestamp > 0 ? entry.timestamp : undefined),
      });
      continue;
    }
    if (entry.state === 'completed') {
      if (
        !latestCompletedEntry ||
        entry.timestamp > latestCompletedEntry.timestamp ||
        (entry.timestamp === latestCompletedEntry.timestamp &&
          entry.index > latestCompletedEntry.index)
      ) {
        latestCompletedKey = id;
        latestCompletedEntry = entry;
      }
    }
  }

  const mergedSkipped = mergeSkippedRecordLists(
    collectedSkipped,
    extraSkippedRecords,
  );

  const survivingByIndex = new Map<number, ChatTurn>();
  for (const [id, entry] of dedupedByCompactionId.entries()) {
    if (entry.state === 'skipped') continue;
    if (entry.state === 'completed' && id !== latestCompletedKey) continue;
    const finalTurn =
      entry.state === 'completed' && mergedSkipped.length > 0
        ? attachCompactionMetadata(entry.turn, {
            skippedRecords: mergedSkipped,
          })
        : entry.turn;
    survivingByIndex.set(entry.index, finalTurn);
  }

  const result: ChatTurn[] = [];
  turns.forEach((turn, index) => {
    if (!turn.turnId.startsWith(COMPACTION_TURN_PREFIX)) {
      result.push(turn);
      return;
    }
    const kept = survivingByIndex.get(index);
    if (kept) result.push(kept);
  });
  return result;
}

/** Fold progress only at render time. Each request still owns its late terminal event. */
export function foldCompactionProgress(turns: ChatTurn[]): ChatTurn[] {
  const candidates = turns.filter(turn => turn.turnId.startsWith(COMPACTION_TURN_PREFIX));
  if (candidates.length < 2) return turns;
  const progress = candidates.flatMap(turn => {
    const item = getCompactionItem(turn);
    const compact = item?.compaction;
    if (!compact || !item) return [];
    const state = compact.state;
    if (state !== 'running' && state !== 'checking' && state !== 'unknown') return [];
    return [{ turn, state, timestamp: item.timestamp, id: compact.id, message: item.message }];
  });
  if (progress.length < 2) return turns;

  // A verified run takes precedence even if a pending request arrived later.
  progress.sort((a, b) =>
    COMPACTION_STATE_PRECEDENCE[b.state] - COMPACTION_STATE_PRECEDENCE[a.state] ||
    b.timestamp - a.timestamp);
  const [current, ...others] = progress;
  const folded = new Set(others.map(record => record.turn));
  const relatedRequests = others
    .map(({ id, state, timestamp, message }) => ({ id, state, timestamp, message }))
    .sort((a, b) => a.timestamp - b.timestamp);
  const previousFailures = progress.flatMap(({ turn }) =>
    getCompactionItem(turn)?.compaction?.previousFailures ?? []);
  const row = attachCompactionMetadata(current.turn, { relatedRequests, previousFailures });
  return turns.filter(turn => !folded.has(turn)).map(turn => turn === current.turn ? row : turn);
}

export function mergeHistoryWithLifecycleTurns(
  historyTurns: ChatTurn[],
  currentTurns: ChatTurn[],
  extraSkippedRecords?: readonly CompactionSkippedRecord[],
): ChatTurn[] {
  const lifecycleTurns = currentTurns.filter((turn) =>
    turn.turnId.startsWith(COMPACTION_TURN_PREFIX),
  );
  if (
    lifecycleTurns.length === 0 &&
    !historyTurns.some((turn) => turn.turnId.startsWith(COMPACTION_TURN_PREFIX))
  ) {
    return historyTurns;
  }

  const merged = consolidateCompactionTurns(
    [...lifecycleTurns, ...historyTurns],
    extraSkippedRecords,
  );
  // Fold earlier failures only for display. Keep the original lifecycle records
  // intact so late events, session changes and skipped retries remain reversible.
  const records = merged.filter(t => t.turnId.startsWith(COMPACTION_TURN_PREFIX));
  const current = records.find(t => ['running', 'checking'].includes(getCompactionState(t))) ??
    records.reduce<ChatTurn | undefined>((latest, t) =>
      !latest || getCompactionTimestamp(t) > getCompactionTimestamp(latest) ? t : latest, undefined);
  if (!current) return merged;
  const previous = records.filter(t => t !== current && getCompactionState(t) === 'failed');
  if (!previous.length) return merged;
  const previousFailures = previous.map(turn => {
    const item = getCompactionItem(turn);
    return {
      id: turn.turnId, reason: item?.message, startedAt: item?.compaction?.startedAt,
      endedAt: item?.compaction?.endedAt,
    };
  }).sort((a, b) => (b.endedAt ?? 0) - (a.endedAt ?? 0));
  const folded = new Set(previous);
  return merged.filter(t => !folded.has(t)).map(t =>
    t === current ? attachCompactionMetadata(t, { previousFailures }) : t);
}

export { assistantStatusLabel };
