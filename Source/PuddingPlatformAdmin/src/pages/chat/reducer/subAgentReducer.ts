import type {
  SubAgentActivity,
  SubAgentCardMap,
  SubAgentCardStatus,
} from '../types';

export type SubAgentRunStatus =
  | 'created'
  | 'running'
  | 'completed'
  | 'budget_exhausted'
  | 'failed'
  | 'cancelled'
  | 'timed_out'
  | 'interrupted';

export interface SubAgentToolRun {
  toolCallId: string;
  toolName: string;
  status: 'running' | 'completed' | 'failed';
  round?: number;
  startedAt: number;
  completedAt?: number;
  durationMs?: number;
  outputLength?: number;
  error?: string;
}

export interface SubAgentRunView {
  runId: string;
  invocationId?: string;
  batchId?: string;
  subSessionId: string;
  parentSessionId?: string;
  parentTurnId?: string;
  parentRunId?: string;
  parentToolCallId?: string;
  originToolId?: string;
  invocationMode?: string;
  blocksParentTurn?: boolean;
  role?: string;
  /** 人读名；旧事件没有该字段，展示层兜底（与 SubAgentCard.displayName 同源）。 */
  displayName?: string | null;
  avatarKey?: string | null;
  responsibility?: string | null;
  templateId?: string;
  providerId?: string;
  profileId?: string;
  modelId?: string;
  taskSummary: string;
  status: SubAgentRunStatus;
  phase:
    | 'created'
    | 'starting'
    | 'context'
    | 'round'
    | 'llm'
    | 'tool'
    | 'completed';
  currentRound: number;
  maxRounds?: number;
  timeoutSeconds?: number;
  startedAt: number;
  completedAt?: number;
  lastActivityAt: number;
  llmDurationMs: number;
  toolDurationMs: number;
  promptTokens: number;
  completionTokens: number;
  totalTokens: number;
  cacheHitTokens: number;
  cacheMissTokens: number;
  tools: SubAgentToolRun[];
  activities: SubAgentActivity[];
  /** Conversation event ids already folded into this run. Prevents bootstrap/replay/live overlap from double-counting usage. */
  appliedEventIds: string[];
  /**
   * 该运行视图的证据来源（诊断：截图里「启动中 / 0 轮 / 0 工具 / 暂无运行事件」）。
   *
   * - `live`：视图由 canonical 事件（bootstrap 快照 / SSE / 缺口重放）折叠而来，
   *   轮次、Token、工具数都是**已观测事实**（可以真的是 0）；
   * - `awaiting`：视图只由「会话状态端点」物化的占位（`reconcileSubAgentRunStatuses`），
   *   事件通道尚未送达任何事实 —— 此时 0 是**未知**，不是测量值，UI 不得显示成 0。
   *
   * 任何一条 canonical 事件被折叠进来就会转成 `live`（见 `reduceSubAgentRunEvent`）。
   */
  eventSync: 'live' | 'awaiting';
  output?: string;
  error?: string;
}

export type SubAgentRunMap = Record<string, SubAgentRunView>;

export interface SubAgentStatusSnapshot {
  runId: string;
  parentSessionId: string;
  subSessionId: string;
  status: string;
  templateId?: string;
  modelId?: string;
  taskSummary: string;
  /** 会话状态端点已返回的人读身份（与事件 payload 同义）；旧行为空。 */
  displayName?: string | null;
  avatarKey?: string | null;
  responsibility?: string | null;
  spawnedAt: string;
  completedAt?: string;
  resultSummary?: string;
}

export interface SubAgentConversationEvent {
  type: string;
  occurredAt?: unknown;
  recordedAt?: unknown;
  timestamp?: unknown;
  payload?: unknown;
  [key: string]: unknown;
}

const terminalSnapshotStatuses = new Set<SubAgentRunStatus>([
  'completed',
  'budget_exhausted',
  'failed',
  'cancelled',
  'timed_out',
  'interrupted',
]);

/**
 * Corrects an event-derived active run with the canonical session status.
 * A bounded event bootstrap can start inside an old run and omit its terminal
 * event; the session status endpoint is the durable authority for that case.
 */
export function reconcileSubAgentRunStatuses(
  runs: SubAgentRunMap,
  snapshots: SubAgentStatusSnapshot[],
): SubAgentRunMap {
  const bySubSessionId = new Map(
    snapshots.map((snapshot) => [snapshot.subSessionId, snapshot]),
  );
  let changed = false;
  const next = { ...runs };

  // A page can connect after subagent.run.created/started was committed. In
  // that case the event-derived map is empty and the old reconciler had
  // nothing to correct, leaving both dock and inspector at zero forever.
  // Materialize the durable session snapshot first; later bootstrap/SSE events
  // enrich the same canonical runId with rounds, reasoning and tool activity.
  for (const snapshot of snapshots) {
    if (!snapshot.runId || next[snapshot.runId]) continue;
    const spawnedAt = Date.parse(snapshot.spawnedAt);
    const startedAt = Number.isFinite(spawnedAt) ? spawnedAt : Date.now();
    const status = snapshot.status as SubAgentRunStatus;
    const isTerminal = terminalSnapshotStatuses.has(status);
    const parsedCompletedAt = snapshot.completedAt
      ? Date.parse(snapshot.completedAt)
      : Number.NaN;
    const completedAt = Number.isFinite(parsedCompletedAt)
      ? parsedCompletedAt
      : undefined;
    next[snapshot.runId] = {
      runId: snapshot.runId,
      subSessionId: snapshot.subSessionId,
      parentSessionId: snapshot.parentSessionId,
      templateId: snapshot.templateId,
      modelId: snapshot.modelId,
      taskSummary: snapshot.taskSummary || '子智能体任务',
      // 会话状态端点是「刷新后名字不丢」的唯一来源：它直接读
      // session_sub_agents 的 display_name / avatar_key / responsibility。
      displayName: snapshot.displayName ?? undefined,
      avatarKey: snapshot.avatarKey ?? undefined,
      responsibility: snapshot.responsibility ?? undefined,
      status,
      phase: isTerminal ? 'completed' : 'starting',
      currentRound: 0,
      startedAt,
      completedAt,
      lastActivityAt: completedAt ?? startedAt,
      llmDurationMs: 0,
      toolDurationMs: 0,
      promptTokens: 0,
      completionTokens: 0,
      totalTokens: 0,
      cacheHitTokens: 0,
      cacheMissTokens: 0,
      tools: [],
      activities: [],
      appliedEventIds: [],
      // 会话状态端点只能证明「这个 run 存在 / 已终态」，证明不了过程与用量：
      // 先标 awaiting，事件快照或实时事件到达后转 live。
      eventSync: 'awaiting',
      output: status === 'completed' ? snapshot.resultSummary : undefined,
      error:
        isTerminal && status !== 'completed'
          ? snapshot.resultSummary
          : undefined,
    };
    changed = true;
  }

  for (const [runId, run] of Object.entries(runs)) {
    if (run.status !== 'created' && run.status !== 'running') continue;
    const snapshot = bySubSessionId.get(run.subSessionId);
    const status = snapshot?.status as SubAgentRunStatus | undefined;
    if (!snapshot || !status || !terminalSnapshotStatuses.has(status)) continue;

    const parsedCompletedAt = snapshot.completedAt
      ? Date.parse(snapshot.completedAt)
      : Number.NaN;
    const completedAt = Number.isFinite(parsedCompletedAt)
      ? parsedCompletedAt
      : run.lastActivityAt;
    next[runId] = {
      ...run,
      status,
      phase: 'completed',
      // 终态对账时顺便补齐身份：即使事件通道没带名字，快照里也有。
      displayName: snapshot.displayName ?? run.displayName,
      avatarKey: snapshot.avatarKey ?? run.avatarKey,
      responsibility: snapshot.responsibility ?? run.responsibility,
      completedAt,
      lastActivityAt: Math.max(run.lastActivityAt, completedAt),
      output:
        status === 'completed'
          ? (snapshot.resultSummary ?? run.output)
          : run.output,
      error:
        status === 'completed'
          ? run.error
          : (snapshot.resultSummary ?? run.error),
    };
    changed = true;
  }

  return changed ? next : runs;
}

/**
 * 合并「事件折叠出的运行视图」与「快照折叠出的运行视图」。
 *
 * 诊断背景：`syncCompletedHistoryEventCursor` 会先用 `/bootstrap` 的
 * `subAgentEvents` 重建运行视图，再与会话内已有的视图合并。旧实现只比
 * `lastActivityAt`：由状态端点物化的占位（0 轮 / 0 工具 / 空时间线）只要时间戳
 * 稍新就会顶掉真正带时间线的快照，界面于是退回「暂无运行事件」。
 *
 * 现在的判据是**证据量**：`appliedEventIds` 更多的视图胜出；证据量相同才比
 * `lastActivityAt`。两条都是纯数据比较，不做时间/网络启发式猜测。
 */
export function mergeSubAgentRunSnapshots(
  current: SubAgentRunMap,
  snapshot: SubAgentRunMap,
): SubAgentRunMap {
  const merged: SubAgentRunMap = { ...snapshot };
  for (const [runId, run] of Object.entries(current)) {
    const incoming = merged[runId];
    if (!incoming) {
      merged[runId] = run;
      continue;
    }
    const runEvidence = run.appliedEventIds.length;
    const incomingEvidence = incoming.appliedEventIds.length;
    if (runEvidence > incomingEvidence) {
      merged[runId] = run;
      continue;
    }
    if (
      runEvidence === incomingEvidence &&
      run.lastActivityAt > incoming.lastActivityAt
    ) {
      merged[runId] = run;
    }
  }
  return merged;
}

const read = (event: SubAgentConversationEvent, ...keys: string[]): unknown => {
  const payload =
    event.payload &&
    typeof event.payload === 'object' &&
    !Array.isArray(event.payload)
      ? (event.payload as Record<string, unknown>)
      : undefined;
  for (const key of keys) {
    if (event[key] !== undefined) return event[key];
    if (payload?.[key] !== undefined) return payload[key];
  }
  return undefined;
};

const text = (
  event: SubAgentConversationEvent,
  ...keys: string[]
): string | undefined => {
  const value = read(event, ...keys);
  return typeof value === 'string' && value.trim() ? value : undefined;
};

const number = (
  event: SubAgentConversationEvent,
  ...keys: string[]
): number | undefined => {
  const value = read(event, ...keys);
  const parsed = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(parsed) ? parsed : undefined;
};

const boolean = (
  event: SubAgentConversationEvent,
  ...keys: string[]
): boolean | undefined => {
  const value = read(event, ...keys);
  if (typeof value === 'boolean') return value;
  if (typeof value === 'string') {
    if (value.toLowerCase() === 'true') return true;
    if (value.toLowerCase() === 'false') return false;
  }
  return undefined;
};

const timestamp = (event: SubAgentConversationEvent): number => {
  const raw =
    event.occurredAt ??
    event.recordedAt ??
    event.timestamp ??
    read(event, 'occurred_at', 'recorded_at', 'timestamp');
  if (typeof raw === 'number' && Number.isFinite(raw))
    return raw > 10_000_000_000 ? raw : raw * 1000;
  if (typeof raw === 'string') {
    const parsed = Date.parse(raw);
    if (Number.isFinite(parsed)) return parsed;
  }
  return Date.now();
};

// ADR-060：只有带稳定 runId 的 canonical 子代理事件才能进入运行视图；
// ADR-016 的旧帧没有稳定 runId 与终态语义，回放会把历史运行复活成永久 active。
// 因此这里用「旧帧黑名单」而不是「canonical 白名单」：后端每新增一族 canonical
// 事实（subagent.budget.notice / subagent.context.compacted /
// subagent.tool_discovery.stalled / subagent.output_contract.completed …，见
// PuddingCore/Platform/ConversationContracts.cs 与
// PuddingRuntime/Services/AgentExecution/AgentExecutionService.Buffered.cs）
// 都会被接纳，不再因前端前缀白名单过期而静默丢事件（SA-TRACE）。
const legacySubAgentEventTypes = new Set([
  'subagent.spawned',
  'subagent.delta',
  'subagent.thinking',
  'subagent.tool_call',
  'subagent.tool_result',
  'subagent.completed',
]);

const isCanonicalSubAgentEvent = (type: string): boolean =>
  type.startsWith('subagent.') && !legacySubAgentEventTypes.has(type);

const isTerminalType = (type: string): boolean =>
  type === 'subagent.run.completed' ||
  type === 'subagent.run.budget_exhausted' ||
  type === 'subagent.run.failed' ||
  type === 'subagent.run.cancelled' ||
  type === 'subagent.run.timed_out' ||
  type === 'subagent.run.interrupted';

const activityLabel = (
  event: SubAgentConversationEvent,
  run: Pick<SubAgentRunView, 'modelId' | 'currentRound'>,
): string => {
  const round = number(event, 'round') ?? run.currentRound;
  const toolName = text(event, 'tool_name', 'toolName') ?? '工具';
  switch (event.type) {
    case 'subagent.run.created':
      return '子智能体已登记';
    case 'subagent.run.started':
      return '运行时已启动';
    case 'subagent.run.context_assembled':
      return '上下文装配完成';
    case 'subagent.round.started':
      return `第 ${round} 轮开始`;
    case 'subagent.round.completed':
      return `第 ${round} 轮完成`;
    case 'subagent.llm.started':
      return `调用 ${run.modelId ?? '模型'}`;
    case 'subagent.llm.completed':
      return `模型返回 · ${number(event, 'total_tokens', 'totalTokens') ?? 0} tokens`;
    case 'subagent.llm.failed':
      return '模型调用失败';
    case 'subagent.tool.started':
      return `开始执行 ${toolName}`;
    case 'subagent.tool.completed':
      return `${toolName} 执行完成`;
    case 'subagent.tool.failed':
      return `${toolName} 执行失败`;
    case 'subagent.budget.notice':
      return '预算提示';
    case 'subagent.context.compacted':
      return '上下文已压缩';
    case 'subagent.tool_discovery.stalled':
      return '工具发现停滞';
    case 'subagent.output_contract.completed':
      return '输出契约已提交';
    case 'subagent.run.completed':
      return '子智能体执行完成';
    case 'subagent.run.budget_exhausted':
      return '子智能体预算已用尽，可继续运行';
    case 'subagent.run.cancelled':
      return '子智能体已取消';
    case 'subagent.run.timed_out':
      return '子智能体执行超时';
    case 'subagent.run.interrupted':
      return '子智能体运行中断';
    default:
      return '子智能体执行失败';
  }
};

export const projectSubAgentActivity = (
  event: SubAgentConversationEvent,
  run: Pick<SubAgentRunView, 'modelId' | 'currentRound'>,
  at: number,
): SubAgentActivity => {
  const details: NonNullable<SubAgentActivity['details']> = [];
  const messagePreview = text(event, 'message_preview', 'messagePreview');
  if (messagePreview) {
    details.push({
      kind: 'model_message',
      label: '模型消息输出',
      content: messagePreview,
      truncated: boolean(event, 'message_truncated', 'messageTruncated'),
    });
  }

  const reasoningPreview = text(event, 'reasoning_preview', 'reasoningPreview');
  if (reasoningPreview) {
    details.push({
      kind: 'reasoning',
      label: '模型推理',
      content: reasoningPreview,
      truncated: boolean(event, 'reasoning_truncated', 'reasoningTruncated'),
    });
  }

  const argumentsPreview = text(event, 'arguments_preview', 'argumentsPreview');
  if (argumentsPreview) {
    details.push({
      kind: 'tool_input',
      label: '工具输入',
      content: argumentsPreview,
      truncated: boolean(event, 'arguments_truncated', 'argumentsTruncated'),
    });
  }

  const outputPreview = text(event, 'output_preview', 'outputPreview');
  if (outputPreview) {
    details.push({
      kind: 'tool_output',
      label: '工具输出',
      content: outputPreview,
      truncated: boolean(event, 'output_truncated', 'outputTruncated'),
    });
  }

  return {
    eventId: text(event, 'event_id', 'eventId'),
    type: event.type,
    label: activityLabel(event, run),
    occurredAt: at,
    round: number(event, 'round'),
    toolName: text(event, 'tool_name', 'toolName'),
    durationMs: number(event, 'duration_ms', 'durationMs'),
    totalTokens: number(event, 'total_tokens', 'totalTokens'),
    error: text(event, 'error', 'error_message', 'errorMessage'),
    toolCallId: text(event, 'tool_call_id', 'toolCallId'),
    details: details.length ? details : undefined,
  };
};

const terminalStatus = (
  event: SubAgentConversationEvent,
): SubAgentRunStatus => {
  switch (event.type) {
    case 'subagent.run.completed':
      return 'completed';
    case 'subagent.run.budget_exhausted':
      return 'budget_exhausted';
    case 'subagent.run.cancelled':
      return 'cancelled';
    case 'subagent.run.timed_out':
      return 'timed_out';
    case 'subagent.run.interrupted':
      return 'interrupted';
    default:
      return 'failed';
  }
};

const createRun = (
  event: SubAgentConversationEvent,
  runId: string,
  at: number,
): SubAgentRunView => ({
  runId,
  invocationId: text(event, 'invocation_id', 'invocationId'),
  batchId: text(event, 'batch_id', 'batchId'),
  subSessionId: text(event, 'sub_agent_id', 'subAgentId') ?? runId,
  parentSessionId: text(event, 'parent_session_id', 'parentSessionId'),
  parentTurnId: text(event, 'parent_turn_id', 'parentTurnId', 'turnId'),
  parentRunId: text(event, 'parent_run_id', 'parentRunId'),
  parentToolCallId: text(event, 'parent_tool_call_id', 'parentToolCallId'),
  originToolId: text(event, 'origin_tool_id', 'originToolId'),
  invocationMode: text(event, 'invocation_mode', 'invocationMode'),
  blocksParentTurn: boolean(event, 'blocks_parent_turn', 'blocksParentTurn'),
  role: text(event, 'role'),
  // 人读身份：旧事件（功能上线前写入的 1638 行历史）完全没有这三个字段，
  // 这里必须给 `undefined` 而不是拿 sub_agent_id 冒充名字——展示层才能区分
  // 「父代理给了名」与「没给」，并按 displayName → task → <template>-<id> 兜底。
  displayName: text(event, 'display_name', 'displayName'),
  avatarKey: text(event, 'avatar_key', 'avatarKey'),
  responsibility: text(event, 'responsibility'),
  templateId: text(event, 'template', 'template_id', 'templateId'),
  providerId: text(event, 'provider_id', 'providerId'),
  profileId: text(event, 'profile_id', 'profileId'),
  modelId: text(event, 'model_id', 'modelId', 'model'),
  taskSummary:
    text(event, 'task_summary', 'taskSummary', 'task') ?? '子智能体任务',
  status: event.type === 'subagent.run.created' ? 'created' : 'running',
  phase: event.type === 'subagent.run.created' ? 'created' : 'starting',
  currentRound: number(event, 'round') ?? 0,
  maxRounds: number(event, 'max_rounds', 'maxRounds'),
  timeoutSeconds: number(event, 'timeout_seconds', 'timeoutSeconds'),
  startedAt: at,
  lastActivityAt: at,
  llmDurationMs: 0,
  toolDurationMs: 0,
  promptTokens: 0,
  completionTokens: 0,
  totalTokens: 0,
  cacheHitTokens: 0,
  cacheMissTokens: 0,
  tools: [],
  activities: [],
  appliedEventIds: [],
  // canonical 事件本身就是事实来源：从这里建出来的视图一律 live。
  eventSync: 'live',
});

const mergeIdentity = (
  current: SubAgentRunView,
  event: SubAgentConversationEvent,
): SubAgentRunView => ({
  ...current,
  invocationId:
    text(event, 'invocation_id', 'invocationId') ?? current.invocationId,
  batchId: text(event, 'batch_id', 'batchId') ?? current.batchId,
  subSessionId:
    text(event, 'sub_agent_id', 'subAgentId') ?? current.subSessionId,
  parentSessionId:
    text(event, 'parent_session_id', 'parentSessionId') ??
    current.parentSessionId,
  parentTurnId:
    text(event, 'parent_turn_id', 'parentTurnId', 'turnId') ??
    current.parentTurnId,
  parentRunId:
    text(event, 'parent_run_id', 'parentRunId') ?? current.parentRunId,
  parentToolCallId:
    text(event, 'parent_tool_call_id', 'parentToolCallId') ??
    current.parentToolCallId,
  originToolId:
    text(event, 'origin_tool_id', 'originToolId') ?? current.originToolId,
  invocationMode:
    text(event, 'invocation_mode', 'invocationMode') ?? current.invocationMode,
  blocksParentTurn:
    boolean(event, 'blocks_parent_turn', 'blocksParentTurn') ??
    current.blocksParentTurn,
  role: text(event, 'role') ?? current.role,
  // 同一份身份也会随任意后续事件到达（例如 started 带了 display_name）；
  // 空值一律不覆盖已解析的值，否则一次没带身份的事件会抹掉刚拿到的名字。
  displayName: text(event, 'display_name', 'displayName') ?? current.displayName,
  avatarKey: text(event, 'avatar_key', 'avatarKey') ?? current.avatarKey,
  responsibility: text(event, 'responsibility') ?? current.responsibility,
  templateId:
    text(event, 'template', 'template_id', 'templateId') ?? current.templateId,
  providerId: text(event, 'provider_id', 'providerId') ?? current.providerId,
  profileId: text(event, 'profile_id', 'profileId') ?? current.profileId,
  modelId: text(event, 'model_id', 'modelId', 'model') ?? current.modelId,
  taskSummary:
    text(event, 'task_summary', 'taskSummary', 'task') ?? current.taskSummary,
  maxRounds: number(event, 'max_rounds', 'maxRounds') ?? current.maxRounds,
  timeoutSeconds:
    number(event, 'timeout_seconds', 'timeoutSeconds') ??
    current.timeoutSeconds,
});

export function reduceSubAgentRunEvent(
  state: SubAgentRunMap,
  event: SubAgentConversationEvent,
): SubAgentRunMap {
  // ADR-060 events are the only UI authority. Older subagent.spawned/delta/
  // completed frames did not carry a stable runId or a reliable terminal
  // state, so replaying them can resurrect historical runs as permanently
  // active after a reconnect.
  if (!isCanonicalSubAgentEvent(event.type)) return state;
  const explicitRunId = text(event, 'run_id', 'runId');
  if (!explicitRunId) return state;
  const eventId = text(event, 'event_id', 'eventId');
  const subSessionId = text(event, 'sub_agent_id', 'subAgentId', 'id');
  const existingEntry = subSessionId
    ? Object.entries(state).find(([, run]) => run.subSessionId === subSessionId)
    : undefined;
  const runId = explicitRunId;
  const current = state[runId] ?? existingEntry?.[1];
  if (eventId && current?.appliedEventIds.includes(eventId)) return state;
  if (
    current &&
    terminalSnapshotStatuses.has(current.status) &&
    !isTerminalType(event.type)
  ) {
    return state;
  }

  const at = timestamp(event);
  let next = mergeIdentity(current ?? createRun(event, runId, at), event);
  if (next.runId !== runId) next = { ...next, runId };
  // 占位（awaiting）一旦折进真实事件就转 live：此后 0 才是测量值。
  next = { ...next, lastActivityAt: at, eventSync: 'live' };

  switch (event.type) {
    case 'subagent.run.started':
      next = { ...next, status: 'running', phase: 'starting' };
      break;
    case 'subagent.run.context_assembled':
      next = { ...next, status: 'running', phase: 'context' };
      break;
    case 'subagent.round.started':
    case 'subagent.round.completed':
      next = {
        ...next,
        status: 'running',
        phase: 'round',
        currentRound: number(event, 'round') ?? next.currentRound,
      };
      break;
    case 'subagent.llm.started':
      next = {
        ...next,
        status: 'running',
        phase: 'llm',
        currentRound: number(event, 'round') ?? next.currentRound,
      };
      break;
    case 'subagent.llm.completed':
      next = {
        ...next,
        status: 'running',
        phase: 'round',
        currentRound: number(event, 'round') ?? next.currentRound,
        llmDurationMs:
          next.llmDurationMs +
          (number(event, 'duration_ms', 'durationMs') ?? 0),
        promptTokens:
          next.promptTokens +
          (number(event, 'prompt_tokens', 'promptTokens') ?? 0),
        completionTokens:
          next.completionTokens +
          (number(event, 'completion_tokens', 'completionTokens') ?? 0),
        totalTokens:
          next.totalTokens +
          (number(event, 'total_tokens', 'totalTokens') ?? 0),
        cacheHitTokens:
          next.cacheHitTokens +
          (number(event, 'cache_hit_tokens', 'cacheHitTokens') ?? 0),
        cacheMissTokens:
          next.cacheMissTokens +
          (number(event, 'cache_miss_tokens', 'cacheMissTokens') ?? 0),
      };
      break;
    case 'subagent.llm.failed':
      next = {
        ...next,
        status: 'running',
        phase: 'llm',
        error: text(event, 'error', 'error_message', 'errorMessage'),
        llmDurationMs:
          next.llmDurationMs +
          (number(event, 'duration_ms', 'durationMs') ?? 0),
      };
      break;
    case 'subagent.tool.started': {
      const toolCallId =
        text(event, 'tool_call_id', 'toolCallId') ??
        `${runId}:tool:${next.tools.length + 1}`;
      const toolName = text(event, 'tool_name', 'toolName') ?? 'unknown';
      const runningTool: SubAgentToolRun = {
        toolCallId,
        toolName,
        status: 'running',
        round: number(event, 'round'),
        startedAt: at,
      };
      next = {
        ...next,
        status: 'running',
        phase: 'tool',
        currentRound: number(event, 'round') ?? next.currentRound,
        tools: [
          ...next.tools.filter((tool) => tool.toolCallId !== toolCallId),
          runningTool,
        ].slice(-50),
      };
      break;
    }
    case 'subagent.tool.completed':
    case 'subagent.tool.failed': {
      const toolCallId =
        text(event, 'tool_call_id', 'toolCallId') ??
        `${runId}:tool:${next.tools.length + 1}`;
      const existing = next.tools.find(
        (tool) => tool.toolCallId === toolCallId,
      );
      const durationMs = number(event, 'duration_ms', 'durationMs') ?? 0;
      const failed = event.type === 'subagent.tool.failed';
      const tool: SubAgentToolRun = {
        toolCallId,
        toolName:
          text(event, 'tool_name', 'toolName') ??
          existing?.toolName ??
          'unknown',
        status: failed ? 'failed' : 'completed',
        round: number(event, 'round') ?? existing?.round,
        startedAt: existing?.startedAt ?? Math.max(0, at - durationMs),
        completedAt: at,
        durationMs,
        outputLength: number(event, 'output_length', 'outputLength'),
        error: text(event, 'error', 'error_message', 'errorMessage'),
      };
      next = {
        ...next,
        status: 'running',
        phase: 'round',
        toolDurationMs: next.toolDurationMs + durationMs,
        // 缺陷 A（2026-11-21）：工具失败只写进 tool.error，**不得**升级为 run 级 error。
        // 旧实现 `error: failed ? (tool.error ?? next.error) : next.error` 把一次
        // `exit code 1` 的工具失败写成了「这次运行失败了」，检查器顶部于是同时出现
        // 「运行中」徽标与红色错误横幅。run.error 只接受 run 级事件
        // （subagent.run.failed / budget_exhausted / cancelled / timed_out / interrupted）。
        tools: [
          ...next.tools.filter((item) => item.toolCallId !== toolCallId),
          tool,
        ].slice(-50),
      };
      break;
    }
    default:
      if (isTerminalType(event.type)) {
        const status = terminalStatus(event);
        next = {
          ...next,
          status,
          phase: 'completed',
          completedAt: at,
          output:
            text(event, 'reply', 'output', 'result_summary') ?? next.output,
          error:
            text(event, 'error', 'error_message', 'errorMessage') ?? next.error,
          currentRound:
            number(event, 'total_rounds', 'totalRounds') ?? next.currentRound,
        };
      }
      break;
  }

  if (eventId) {
    next = {
      ...next,
      appliedEventIds: [...next.appliedEventIds, eventId].slice(-5000),
    };
  }
  next = {
    ...next,
    activities: [
      ...next.activities,
      projectSubAgentActivity(event, next, at),
    ].slice(-100),
  };

  const output = { ...state, [runId]: next };
  if (existingEntry && existingEntry[0] !== runId)
    delete output[existingEntry[0]];
  return output;
}

const toCardStatus = (status: SubAgentRunStatus): SubAgentCardStatus =>
  status === 'created' ? 'spawning' : status;

export function projectSubAgentRunsToCards(
  runs: SubAgentRunMap,
): SubAgentCardMap {
  const cards: SubAgentCardMap = {};
  for (const run of Object.values(runs)) {
    const activeTool = [...run.tools]
      .reverse()
      .find((tool) => tool.status === 'running');
    const lastTool = run.tools[run.tools.length - 1];
    cards[`sa-${run.runId}`] = {
      turnId: `sa-${run.runId}`,
      runId: run.runId,
      invocationId: run.invocationId,
      batchId: run.batchId,
      subSessionId: run.subSessionId,
      parentSessionId: run.parentSessionId,
      parentTurnId: run.parentTurnId,
      parentRunId: run.parentRunId,
      parentToolCallId: run.parentToolCallId,
      templateId: run.templateId,
      modelId: run.modelId,
      providerId: run.providerId,
      profileId: run.profileId,
      originToolId: run.originToolId,
      invocationMode: run.invocationMode,
      blocksParentTurn: run.blocksParentTurn,
      role: run.role,
      displayName: run.displayName,
      avatarKey: run.avatarKey,
      responsibility: run.responsibility,
      taskSummary: run.taskSummary,
      status: toCardStatus(run.status),
      phase: run.phase,
      currentRound: run.currentRound,
      maxRounds: run.maxRounds,
      timeoutSeconds: run.timeoutSeconds,
      spawnedAt: run.startedAt,
      completedAt: run.completedAt,
      lastActivityAt: run.lastActivityAt,
      promptTokens: run.promptTokens,
      completionTokens: run.completionTokens,
      totalTokens: run.totalTokens,
      llmDurationMs: run.llmDurationMs,
      toolDurationMs: run.toolDurationMs,
      toolCount: run.tools.length,
      failedToolCount: run.tools.filter((tool) => tool.status === 'failed')
        .length,
      activeToolName: activeTool?.toolName,
      lastToolName: lastTool?.toolName,
      output: run.output,
      success: run.status === 'completed',
      error: run.error,
      activities: run.activities,
      eventSync: run.eventSync,
    };
  }
  return cards;
}
