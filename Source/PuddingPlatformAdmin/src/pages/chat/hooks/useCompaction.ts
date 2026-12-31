import { errorContent } from '@/components/RecoveryMessage';
import type { MessageInstance } from 'antd/es/message/interface';
import type { Dispatch, MutableRefObject, SetStateAction } from 'react';
import { useCallback, useEffect, useRef, useState } from 'react';
import {
  type AdminChatStreamEvent,
  type ContextCompactionResult,
  compactSession,
  getCompactionStatus,
} from '@/services/platform/api';
import type {
  AssistantStatus,
  ChatTurn,
  CompactionPresentation,
  CompactionSkippedRecord,
} from '../types';
import {
  COMPACTION_TURN_PREFIX,
  compactionTurnId,
  consolidateCompactionTurns,
  createId,
  formatCompactSuccessMessage,
  isStaleCompactionStarted,
  isFreshCompactionStarted,
  mergeHistoryWithLifecycleTurns,
  normalizeCompactionRecordId,
  resolveEventOccurredAtMs,
} from '../utils/chatStateUtils';
import { logChatDiag } from '../utils/chatDiagnostics';
import { compactionHttpFailure, formatCompactionFailure } from '../utils/compactionFailure';

interface CompactionIdentityPort {
  workspaceId?: string;
  agentId?: string;
  selectedSessionId: string | null;
  sessionIdRef: MutableRefObject<string | undefined>;
}

interface CompactionTurnsPort {
  turnsRef: MutableRefObject<ChatTurn[]>;
  latestTurnIdRef: MutableRefObject<string | null>;
  setTurns: Dispatch<SetStateAction<ChatTurn[]>>;
}

interface CompactionStatusPort {
  loading: boolean;
  setLoading: Dispatch<SetStateAction<boolean>>;
  setError: Dispatch<SetStateAction<string | null>>;
}

interface UseCompactionOptions {
  identity: CompactionIdentityPort;
  turns: CompactionTurnsPort;
  status: CompactionStatusPort;
  messageApi: MessageInstance;
}

interface CompactionEventFacts {
  eventId?: string;
  sourceSessionId?: string;
  occurredAtMs?: number;
  verifiedAt?: number;
  stage?: CompactionPresentation['stage'];
  background?: boolean;
  manual?: boolean;
  completedParts?: number;
  totalParts?: number;
  merging?: boolean;
  beforeTokens?: number;
  afterTokens?: number;
  durableCheckpoint?: boolean;
  summaryTokens?: number;
  summaryBudgetTokens?: number;
  summaryBytes?: number;
  summaryBudgetTextBytes?: number;
  effectiveInputLimit?: number;
  durationMs?: number;
}

type CompactedSessionSwitch = (
  sessionId: string,
  title?: string | null,
) => void;

// An absolute event time stays truthful during long unattended runs without a timer.
const formatCompactionTime = (timestamp?: number): string =>
  timestamp === undefined
    ? '时间未知'
    : new Date(timestamp).toLocaleString('zh-CN', { hour12: false });

export const COMPACTION_RUNNING_LABEL = '正在压缩上下文…';

const count = (v: unknown) =>
  typeof v === 'number' && Number.isSafeInteger(v) && v >= 0 ? v : undefined;

const describeProgress = (facts: CompactionEventFacts) => {
  if (facts.stage === 'prepared') return '摘要已就绪，等待切换';
  if (facts.stage === 'applying') return '正在保存摘要';
  if (facts.merging) return '正在合并分段摘要';
  const label = facts.stage === 'waiting' ? '正在整理，回复暂缓'
    : facts.background ? '后台整理中' : '正在整理上下文';
  return facts.totalParts && facts.totalParts > 1 && facts.completedParts !== undefined
    ? label + ' · 已完成 ' + facts.completedParts + '/' + facts.totalParts + ' 段'
    : facts.stage ? label : COMPACTION_RUNNING_LABEL;
};

export const isCompactionInProgress = (label: string) =>
  label === COMPACTION_RUNNING_LABEL || /^(正在|后台整理中|摘要已就绪|已请求压缩)/.test(label);

/**
 * 压缩请求兜底 TTL：长期没有状态确认时，收敛为「状态待确认」，不推断后端失败。
 * 为什么需要：started 事件没有任何活性保证（重放孤儿/终态丢失都会留下僵尸），
 * 禁止「duration:0 弹了就不管」。
 */
export const COMPACTION_LIVENESS_TIMEOUT_MS = 30_000;

export interface CompactionLifecycleOptions {
  allowSessionSwitch?: boolean;
  notify?: boolean;
  /** true = 事件来自历史/缺口重放而非实时 SSE：孤儿 started 不再冒充运行中。 */
  replay?: boolean;
  /** 重放判活：仅当 started 的 compactionId 与它一致时才点亮运行态。 */
  runningCompactionId?: string | null;
  verifiedAt?: number;
}

/**
 * Owns compaction lifecycle state and commands.
 *
 * The three ports are deliberately grouped by domain. The hook owns all
 * compaction indexes, while the composition layer remains the authority for
 * session identity, visible turns, and page-level status.
 */
export function useCompaction({
  identity,
  turns,
  status,
  messageApi,
}: UseCompactionOptions) {
  const { workspaceId, agentId, selectedSessionId, sessionIdRef } = identity;
  const { turnsRef, setTurns } = turns;
  const { loading, setError } = status;
  const manualRequestRef = useRef<string | null>(null);
  const compactionTurnIdsRef = useRef<Map<string, string>>(new Map());
  const compactionLifecycleTurnsRef = useRef<Map<string, ChatTurn>>(new Map());
  const compactionTerminalStatesRef = useRef<
    Map<string, 'completed' | 'failed' | 'skipped'>
  >(new Map());
  const skippedCompactionRecordsRef = useRef<
    Map<string, CompactionSkippedRecord>
  >(new Map());
  const expectedCompactionSuccessorSessionRef = useRef<string | null>(null);
  const previousIdentityRef = useRef<{
    agentId?: string;
    sessionId: string | null;
  }>({
    agentId,
    sessionId: selectedSessionId,
  });
  const activeCompactionTurnIdRef = useRef<string | null>(null);
  /** 已点亮压缩的活性 TTL 定时器（见 COMPACTION_LIVENESS_TIMEOUT_MS）。 */
  const compactionLivenessTimerRef = useRef<ReturnType<
    typeof setTimeout
  > | null>(null);
  const compactedSessionSwitchRef = useRef<CompactedSessionSwitch>(() => {});
  const lifecycleEpochRef = useRef(0);
  const [checkVersion, setCheckVersion] = useState(0);
  const lastManualSwitchAtRef = useRef<number>(0);
  /** P0#3：供 ComposerContextBar 展示的压缩状态文案 */
  const [compactionStatus, setCompactionStatus] = useState<string | null>(null);

  /** Called by handleSelectSession to prevent compaction from overriding manual selection (RC-6). */
  const markManualSessionSwitch = useCallback(() => {
    lastManualSwitchAtRef.current = performance.now();
  }, []);

  const formatCompactAnswer = useCallback(
    (result: ContextCompactionResult) => formatCompactSuccessMessage(result),
    [],
  );

  const appendCompactTurn = useCallback(
    (
      text: string,
      assistantStatus: AssistantStatus,
      result?: ContextCompactionResult,
      stableTurnId?: string,
      placeAtStart = false,
      facts?: CompactionEventFacts,
    ) => {
      // 事件驱动路径使用 canonical 事实；手动压缩命令为客户端乐观身份（无服务端事实）。
      const now = facts?.occurredAtMs ?? Date.now();
      const eventId = facts?.eventId;
      const turnId = stableTurnId ?? createId();
      const existing = turnsRef.current.find((turn) => turn.turnId === turnId);
      if (existing) {
        if (existing.turnId.startsWith(COMPACTION_TURN_PREFIX)) {
          compactionLifecycleTurnsRef.current.set(existing.turnId, existing);
        }
        return existing.turnId;
      }

      const compactTurn: ChatTurn = {
        turnId,
        userMessage: {
          id: eventId ? `umsg:${eventId}` : createId(),
          text: '',
          timestamp: now,
          status: 'success',
        },
        assistant: {
          id: eventId ? `amsg:${eventId}` : createId(),
          status: assistantStatus,
          timelineItems: [
            {
              id: eventId ? `item:${eventId}` : createId(),
              eventId,
              compaction: { id: turnId, state: assistantStatus === 'executing' ? 'checking' : assistantStatus === 'error' ? 'failed' : 'completed', startedAt: undefined },
              type: 'subconscious_step',
              status:
                assistantStatus === 'error'
                  ? 'error'
                  : assistantStatus === 'success'
                    ? 'success'
                    : 'compacting',
              message: text,
              timestamp: now,
              collapsed: false,
            },
          ],
          // 运行中不把「正在压缩上下文…」塞进 answerMarkdown：正文区是给用户看的答案，
          // 压缩进度应由状态行/进度项表达，否则会在卡片里多出一行带流式光标的花答。
          // （用户反馈 2026-09-19：压缩卡片显示效果乱。）
          answerMarkdown: result ? formatCompactAnswer(result) : '',
          isStreaming:
            assistantStatus === 'executing' || assistantStatus === 'thinking',
          renderMode: 'structured',
        },
      };
      const nextTurns = placeAtStart
        ? [compactTurn, ...turnsRef.current]
        : [...turnsRef.current, compactTurn];
      if (compactTurn.turnId.startsWith(COMPACTION_TURN_PREFIX)) {
        compactionLifecycleTurnsRef.current.set(
          compactTurn.turnId,
          compactTurn,
        );
      }
      turnsRef.current = nextTurns;
      setTurns(nextTurns);
      return turnId;
    },
    [formatCompactAnswer, setTurns, turnsRef],
  );

  const updateCompactTurn = useCallback(
    (
      turnId: string,
      assistantStatus: AssistantStatus,
      message: string,
      result?: ContextCompactionResult,
      facts?: CompactionEventFacts,
    ) => {
      const nextTurns = turnsRef.current.map((turn) => {
        if (turn.turnId !== turnId) return turn;
        const items = turn.assistant.timelineItems ?? [];
        const itemStatus =
          assistantStatus === 'error'
            ? 'error'
            : assistantStatus === 'success'
              ? 'success'
              : 'compacting';
        const compactItemIndex = items.findIndex(
          (item) => item.type === 'subconscious_step',
        );
        const previous = items[compactItemIndex]?.compaction;
        const nextItem = {
          id:
            compactItemIndex >= 0
              ? items[compactItemIndex].id
              : facts?.eventId
                ? `item:${facts.eventId}`
                : createId(),
          eventId:
            facts?.eventId ??
            (compactItemIndex >= 0
              ? items[compactItemIndex].eventId
              : undefined),
          compaction: {
            id: turnId,
            sourceSessionId: facts?.sourceSessionId ?? result?.diagnostics?.previousSessionId ?? previous?.sourceSessionId,
            state: (assistantStatus === 'cancelled' ? 'unknown' : assistantStatus === 'error' ? 'failed' : assistantStatus === 'success' ? (result?.outcome && result.outcome !== 'Applied' ? 'skipped' : 'completed') : facts?.verifiedAt ? 'running' : 'checking') as import('../types').CompactionPresentation['state'],
            startedAt: assistantStatus === 'executing'
              ? (facts?.verifiedAt ? facts.occurredAtMs : undefined) ?? previous?.startedAt ?? facts?.occurredAtMs
              : previous?.startedAt ?? (facts?.occurredAtMs && facts.durationMs !== undefined
                ? facts.occurredAtMs - facts.durationMs : undefined),
            verifiedAt: facts?.verifiedAt,
            endedAt: assistantStatus === 'success' || assistantStatus === 'error' ? facts?.occurredAtMs : undefined,
            stage: facts?.stage ?? previous?.stage,
            background: facts?.background ?? previous?.background,
            manual: facts?.manual ?? previous?.manual,
            completedParts: facts?.completedParts ?? previous?.completedParts,
            totalParts: facts?.totalParts ?? previous?.totalParts,
            merging: facts?.merging ?? previous?.merging,
            beforeTokens: count(result?.beforeTokens) ?? facts?.beforeTokens ?? previous?.beforeTokens,
            afterTokens: count(result?.afterTokens) ?? facts?.afterTokens ?? previous?.afterTokens,
            durableCheckpoint: facts?.durableCheckpoint ?? previous?.durableCheckpoint,
            summaryMarkdown: result?.summaryMarkdown?.trim() || previous?.summaryMarkdown,
            summaryTokens: facts?.summaryTokens ?? previous?.summaryTokens,
            summaryBudgetTokens: facts?.summaryBudgetTokens ?? previous?.summaryBudgetTokens,
            summaryBytes: facts?.summaryBytes ?? previous?.summaryBytes,
            summaryBudgetTextBytes: facts?.summaryBudgetTextBytes ?? previous?.summaryBudgetTextBytes,
            effectiveInputLimit: facts?.effectiveInputLimit ?? previous?.effectiveInputLimit,
          },
          type: 'subconscious_step' as const,
          status: itemStatus,
          message,
          timestamp: facts?.occurredAtMs ?? Date.now(),
          collapsed: false,
        };
        const nextItems =
          compactItemIndex >= 0
            ? items.map((item, index) =>
                index === compactItemIndex ? nextItem : item,
              )
            : [...items, nextItem];
        return {
          ...turn,
          assistant: {
            ...turn.assistant,
            status: assistantStatus,
            isStreaming:
              assistantStatus === 'executing' || assistantStatus === 'thinking',
            renderMode: 'structured' as const,
            answerMarkdown: '',
            timelineItems: nextItems,
          },
        };
      });
      const consolidatedTurns = consolidateCompactionTurns(
        nextTurns,
        Array.from(skippedCompactionRecordsRef.current.values()),
      );
      const updatedLifecycleTurn = consolidatedTurns.find(
        (turn) =>
          turn.turnId === turnId &&
          turn.turnId.startsWith(COMPACTION_TURN_PREFIX),
      );
      if (updatedLifecycleTurn) {
        compactionLifecycleTurnsRef.current.set(turnId, updatedLifecycleTurn);
      }
      const consolidatedLifecycle = consolidateCompactionTurns(
        Array.from(compactionLifecycleTurnsRef.current.values()),
        Array.from(skippedCompactionRecordsRef.current.values()),
      );
      compactionLifecycleTurnsRef.current = new Map(
        consolidatedLifecycle.map((turn) => [turn.turnId, turn]),
      );
      turnsRef.current = consolidatedTurns;
      setTurns(consolidatedTurns);
    },
    [formatCompactAnswer, setTurns, turnsRef],
  );

  const recordSkippedCompaction = useCallback(
    (
      compactionId: string,
      compactTurnId: string,
      reason: string,
      facts?: CompactionEventFacts,
    ) => {
      const normalizedId = normalizeCompactionRecordId(compactionId);
      const existingTurn =
        compactionLifecycleTurnsRef.current.get(compactTurnId) ??
        turnsRef.current.find((turn) => turn.turnId === compactTurnId);
      const existingStartedAt = existingTurn?.assistant.timelineItems?.find(
        (item) => item.compaction || item.type === 'subconscious_step',
      )?.compaction?.startedAt;

      compactionTurnIdsRef.current.set(normalizedId, compactTurnId);
      compactionTerminalStatesRef.current.set(normalizedId, 'skipped');
      skippedCompactionRecordsRef.current.set(normalizedId, {
        id: normalizedId,
        reason: reason.trim() || '本次未替换上下文',
        startedAt: existingStartedAt,
        endedAt: facts?.occurredAtMs,
      });

      compactionLifecycleTurnsRef.current.delete(compactTurnId);
      const skippedList = Array.from(
        skippedCompactionRecordsRef.current.values(),
      );
      const consolidatedLifecycle = consolidateCompactionTurns(
        Array.from(compactionLifecycleTurnsRef.current.values()),
        skippedList,
      );
      compactionLifecycleTurnsRef.current = new Map(
        consolidatedLifecycle.map((turn) => [turn.turnId, turn]),
      );

      const nextTurns = consolidateCompactionTurns(
        turnsRef.current.filter((turn) => turn.turnId !== compactTurnId),
        skippedList,
      );
      turnsRef.current = nextTurns;
      setTurns(nextTurns);
    },
    [setTurns, turnsRef],
  );

  const clearCompactionLivenessTimer = useCallback(() => {
    if (compactionLivenessTimerRef.current !== null) {
      clearTimeout(compactionLivenessTimerRef.current);
      compactionLivenessTimerRef.current = null;
    }
  }, []);

  /**
   * 活性兜底：把未经确认的执行投影收敛为 unknown，不制造后端终态。
   * 为什么需要：started 没有活性保证——重放孤儿 started 或终态事件丢失都会留下
   * 「永远在压缩」的僵尸 turn 和永不消失的 loading toast，这里是唯一能保证
   * UI 最终一致性的收口（TTL 超时触发）。
   */
  const convergeStaleCompactions = useCallback(
    (reason: string) => {
      clearCompactionLivenessTimer();
      const staleTurnIds = Array.from(
        compactionLifecycleTurnsRef.current.entries(),
      )
        .filter(([, turn]) => turn.assistant.status === 'executing')
        .map(([turnId]) => turnId);
      if (staleTurnIds.length === 0) return;
      for (const turnId of staleTurnIds) {
        updateCompactTurn(turnId, 'cancelled', '未收到结束记录，当前状态待确认');
        // updateCompactTurn 只修 turnsRef 里的 turn；lifecycle map 副本也必须同步收敛，
        // 否则 mergeCompactionLifecycleTurns 下次合并时僵尸状态会复活。
        const mapped = compactionLifecycleTurnsRef.current.get(turnId);
        if (mapped && mapped.assistant.status === 'executing') {
          compactionLifecycleTurnsRef.current.set(turnId, {
            ...mapped,
            assistant: {
              ...mapped.assistant,
              status: 'cancelled',
              isStreaming: false,
              answerMarkdown: '',
            },
          });
        }
      }
      activeCompactionTurnIdRef.current = null;
      setCompactionStatus('压缩状态待确认');
      messageApi.destroy('compaction-status');
      logChatDiag('compaction.staleConverged', {
        reason,
        count: staleTurnIds.length,
      });
    },
    [clearCompactionLivenessTimer, messageApi, updateCompactTurn],
  );

  /** 只有真正点亮的压缩才挂活性 TTL；终态/重置/卸载时必须清除。 */
  const armCompactionLivenessTimer = useCallback(() => {
    clearCompactionLivenessTimer();
    compactionLivenessTimerRef.current = setTimeout(() => {
      compactionLivenessTimerRef.current = null;
      convergeStaleCompactions('compaction-liveness-timeout');
    }, COMPACTION_LIVENESS_TIMEOUT_MS);
  }, [clearCompactionLivenessTimer, convergeStaleCompactions]);

  // 组件卸载时清除活性定时器，防止卸载后 converge 触碰已卸载的状态。
  useEffect(() => clearCompactionLivenessTimer, [clearCompactionLivenessTimer]);

  // The status endpoint selects the current work for this session. Remove superseded
  // placeholders from both projections without inventing a terminal outcome. A later
  // completed/failed event still gets its own record.
  const keepCurrentProgress = useCallback((currentId: string) => {
    const obsolete = (turn: ChatTurn) =>
      turn.turnId !== currentId && turn.turnId.startsWith(COMPACTION_TURN_PREFIX) &&
      (turn.assistant.status === 'executing' || turn.assistant.status === 'cancelled');
    for (const [id, turn] of compactionLifecycleTurnsRef.current) {
      if (obsolete(turn)) compactionLifecycleTurnsRef.current.delete(id);
    }
    if (turnsRef.current.some(obsolete)) {
      turnsRef.current = turnsRef.current.filter(turn => !obsolete(turn));
      setTurns(turnsRef.current);
    }
  }, [setTurns, turnsRef]);

  const handleCompactionLifecycleEvent = useCallback(
    (event: AdminChatStreamEvent, options?: CompactionLifecycleOptions) => {
      const raw = event as Record<string, unknown>;
      const rawCompactionId =
        typeof raw.compactionId === 'string' && raw.compactionId.trim()
          ? raw.compactionId.trim()
          : 'unidentified-compaction';
      const compactionId = normalizeCompactionRecordId(rawCompactionId);

      // 会话硬隔离：带 conversationId / sessionId 的事件只能落入当前活跃会话，
      // 防止切换智能体/会话期间迟到的异步事件或跨会话重放把旧会话的整理卡串台到当前会话。
      const eventConversationId =
        typeof raw.conversationId === 'string' && raw.conversationId.trim()
          ? raw.conversationId.trim()
          : null;
      const eventSessionId =
        typeof raw.sessionId === 'string' && raw.sessionId.trim()
          ? raw.sessionId.trim()
          : null;
      const eventNewSessionId =
        typeof raw.newSessionId === 'string' && raw.newSessionId.trim()
          ? raw.newSessionId.trim()
          : null;
      const activeSessionId = selectedSessionId ?? sessionIdRef.current ?? null;
      const eventScopeId = eventConversationId ?? eventSessionId;
      if (
        activeSessionId &&
        eventScopeId &&
        eventScopeId !== activeSessionId &&
        eventSessionId !== activeSessionId &&
        eventNewSessionId !== activeSessionId
      ) {
        logChatDiag('compaction.eventIgnoredForeignSession', {
          compactionId,
          eventType: event.type,
          eventConversationId,
          eventSessionId,
          activeSessionId,
        });
        return;
      }

      let compactTurnId =
        compactionTurnIdsRef.current.get(compactionId) ??
        compactionTurnId(compactionId);
      const previous = compactionLifecycleTurnsRef.current.get(compactTurnId);
      const terminalState = compactionTerminalStatesRef.current.get(compactionId);
      if (
        event.type === 'context.compaction.started' &&
        (terminalState !== undefined ||
          (compactionTurnIdsRef.current.has(compactionId) &&
            (previous?.assistant.status === 'success' ||
              previous?.assistant.status === 'error')))
      ) {
        // Bootstrap and SSE can overlap. A late/replayed start must not revive a
        // terminal compaction or show its loading notification again.
        return;
      }
      // 重放路径判活门控：只有 started 的 compactionId 与 runningCompactionId 一致
      // （确实是最后一个未终态的 started）才允许点亮运行态；孤儿 started 必须整条忽略
      // ——不建 turn、不 setLoading、不弹 toast，否则刷新页面会把历史压缩
      // 复活成「正在压缩上下文」。历史完成/失败由紧随其后的终态事件按事实渲染。
      if (
        options?.replay === true &&
        event.type === 'context.compaction.started'
      ) {
        // 有权限来源（bootstrap 带 compactionRunning）：按 id 精确判活；
        // 无来源（缺口重放 / 帧标记为 replay 的历史追赶）：要求「确定新鲜」才点亮——
        // 否则短暂断线期间真的启动了压缩会被误杀，直到终态才可见。
        const hasAuthority = options.runningCompactionId !== undefined;
        const drop = hasAuthority
          ? compactionId !== (options.runningCompactionId ?? null)
          : !isFreshCompactionStarted(raw);
        if (drop) {
          logChatDiag('compaction.startedIgnoredReplay', {
            compactionId,
            hasAuthority,
          });
          return;
        }
      }
      // 路径无关的陈旧 started 门控（2026-09-19）：live 通道不带 replay 标记，
      // SSE 无游标全量重放历史时会把多天前的孤儿 started 当实时事件送来，
      // 按 id 的判活门控拦不住——见 chatStateUtils.isStaleCompactionStarted。
      if (
        event.type === 'context.compaction.started' &&
        options?.verifiedAt === undefined &&
        isStaleCompactionStarted(raw)
      ) {
        logChatDiag('compaction.startedIgnoredStale', {
          compactionId,
          replay: options?.replay === true,
        });
        return;
      }
      const sourceSessionId =
        typeof raw.sourceSessionId === 'string' && raw.sourceSessionId.trim()
          ? raw.sourceSessionId.trim()
          : null;
      const placeAtStart =
        event.type === 'context.compaction.completed' &&
        eventConversationId !== null &&
        sourceSessionId !== null &&
        eventConversationId !== sourceSessionId;

      if (event.type === 'context.compaction.started') {
        if (options?.verifiedAt === undefined) {
          setCheckVersion(value => value + 1);
          // Replayed stage notifications cannot demote a verified card or open
          // another pending card while the status request is in flight.
          const current = activeCompactionTurnIdRef.current;
          if (current && (current !== compactTurnId ||
            previous?.assistant.timelineItems?.some(item => item.compaction?.state === 'running'))) return;
        }
        keepCurrentProgress(compactTurnId);
      }
      const eventFacts: CompactionEventFacts = {
        sourceSessionId: sourceSessionId ?? undefined,
        eventId:
          typeof raw.eventId === 'string' && raw.eventId
            ? raw.eventId
            : undefined,
        occurredAtMs: resolveEventOccurredAtMs(raw),
        verifiedAt: options?.verifiedAt,
        stage: typeof raw.stage === 'string' && ['preparing', 'prepared', 'waiting', 'applying'].includes(raw.stage)
          ? raw.stage as CompactionPresentation['stage'] : undefined,
        background: typeof raw.background === 'boolean' ? raw.background : undefined,
        manual: typeof raw.manual === 'boolean' ? raw.manual : undefined,
        totalParts: count(raw.totalParts),
        completedParts: count(raw.completedParts),
        merging: typeof raw.merging === 'boolean' ? raw.merging : undefined,
        durationMs: count(raw.durationMs),
        beforeTokens: count(raw.beforeTokens),
        afterTokens: count(raw.afterTokens),
        summaryTokens: count(raw.summaryTokens) ?? (Array.isArray(raw.summaryAttempts)
          ? count(raw.summaryAttempts[raw.summaryAttempts.length - 1]?.summaryTokens) : undefined),
        summaryBudgetTokens: count(raw.summaryBudgetTokens),
        summaryBytes: count(raw.summaryBytes),
        summaryBudgetTextBytes: count(raw.summaryBudgetTextBytes),
        effectiveInputLimit: count(raw.effectiveInputLimit),
        durableCheckpoint: typeof raw.durableCheckpoint === 'boolean' ? raw.durableCheckpoint : undefined,
      };

      const isSkippedEvent = event.type === 'context.compaction.skipped';
      const compactedPayload = isSkippedEvent
        ? ({ outcome: 'Skipped' } as ContextCompactionResult)
        : raw.compaction && typeof raw.compaction === 'object'
          ? (raw.compaction as ContextCompactionResult)
          : typeof raw.outcome === 'string'
            ? ({ outcome: raw.outcome } as ContextCompactionResult)
            : undefined;
      const isSkippedOutcome =
        isSkippedEvent ||
        (event.type === 'context.compaction.completed' &&
          Boolean(
            compactedPayload?.outcome &&
              compactedPayload.outcome !== 'Applied',
          ));

      if (isSkippedOutcome) {
        const closesActive = activeCompactionTurnIdRef.current === compactTurnId;
        if (closesActive) clearCompactionLivenessTimer();
        if (options?.notify !== false) messageApi.destroy('compaction-status');
        const reason = String(
          raw.reason || compactedPayload?.outcome || '本次未替换上下文',
        );
        recordSkippedCompaction(compactionId, compactTurnId, reason, eventFacts);
        // 「本轮没有新的压缩成效」不等于「从未压缩」：保留已验证的「上次压缩：…」。
        if (!activeCompactionTurnIdRef.current || closesActive) {
          setCompactionStatus((previousStatus) =>
            previousStatus?.startsWith('上次压缩：')
              ? previousStatus
              : '未压缩：原上下文已保留',
          );
        }
        if (closesActive) activeCompactionTurnIdRef.current = null;
        return;
      }

      if (!turnsRef.current.some((turn) => turn.turnId === compactTurnId)) {
        compactTurnId = appendCompactTurn(
          event.type === 'context.compaction.failed'
            ? String(raw.error || '上下文压缩失败')
            : '正在压缩上下文…',
          event.type === 'context.compaction.failed' ? 'error' : 'executing',
          undefined,
          compactTurnId,
          placeAtStart,
          eventFacts,
        );
      }
      compactionTurnIdsRef.current.set(compactionId, compactTurnId);
      if (event.type === 'context.compaction.started') {
        // 真在跑的压缩（实时 SSE 或重放判活放行）：点亮运行态并挂活性 TTL，
        // 终态缺失时由 TTL 收敛，不允许「duration:0 弹了就不管」。
        activeCompactionTurnIdRef.current = compactTurnId;
        armCompactionLivenessTimer();
        setCompactionStatus(options?.verifiedAt ? describeProgress(eventFacts) : '正在确认压缩状态');
        updateCompactTurn(
          compactTurnId,
          'executing',
          '正在压缩上下文…',
          undefined,
          eventFacts,
        );
        return;
      }

      const closesActive = activeCompactionTurnIdRef.current === compactTurnId;
      if (closesActive) clearCompactionLivenessTimer();
      if (options?.notify !== false) messageApi.destroy('compaction-status');
      if (event.type === 'context.compaction.failed') {
        compactionTerminalStatesRef.current.set(compactionId, 'failed');
        const errorMessage = formatCompactionFailure(raw) ?? '上下文压缩失败';
        updateCompactTurn(
          compactTurnId,
          'error',
          errorMessage,
          undefined,
          eventFacts,
        );
        if (!activeCompactionTurnIdRef.current || closesActive) {
          setCompactionStatus('压缩失败：' + errorMessage.split('\n')[0]);
          activeCompactionTurnIdRef.current = null;
        }
        if (options?.notify !== false && options?.replay !== true && raw.mode !== 'WarmPrefix')
          messageApi.error(errorContent(errorMessage.split('\n')[0]), 4);
        return;
      }

      compactionTerminalStatesRef.current.set(compactionId, 'completed');
      const compacted = compactedPayload;
      const removed = count(compacted?.compactedMessageCount) ?? count(raw.removedMessages);
      updateCompactTurn(
        compactTurnId,
        'success',
        removed ? `已整理 ${removed} 条历史消息` : '上下文整理完成',
        compacted,
        eventFacts,
      );
      if (!activeCompactionTurnIdRef.current || closesActive) setCompactionStatus(
        `上次压缩：${formatCompactionTime(
          eventFacts.occurredAtMs ??
            (options?.notify === false ? undefined : Date.now()),
        )}`,
      );
      if (closesActive) activeCompactionTurnIdRef.current = null;

      const newSessionId = eventNewSessionId;
      const newSessionTitle =
        typeof raw.newSessionTitle === 'string'
          ? raw.newSessionTitle
          : '新会话';
      if (
        options?.replay !== true &&
        options?.allowSessionSwitch !== false &&
        newSessionId &&
        sessionIdRef.current !== newSessionId
      ) {
        // RC-6: Don't override a recent manual session switch
        const msSinceManualSwitch =
          performance.now() - lastManualSwitchAtRef.current;
        if (msSinceManualSwitch < 2000) {
          messageApi.info(
            `上下文压缩完成，新会话「${newSessionTitle}」已就绪（未自动切换）`,
            4,
          );
        } else {
          messageApi.success(
            `上下文压缩完成，已切换到「${newSessionTitle}」`,
            4,
          );
          expectedCompactionSuccessorSessionRef.current = newSessionId;
          compactedSessionSwitchRef.current(newSessionId, newSessionTitle);
        }
      }
    },
    [
      appendCompactTurn,
      armCompactionLivenessTimer,
      clearCompactionLivenessTimer,
      messageApi,
      recordSkippedCompaction,
      keepCurrentProgress,
      selectedSessionId,
      sessionIdRef,
      turnsRef,
      updateCompactTurn,
    ],
  );

  useEffect(() => {
    const session = selectedSessionId ?? sessionIdRef.current;
    if (!session) return;
    let disposed = false;
    let timer: ReturnType<typeof setTimeout>;
    const reconcile = async () => {
      const epoch = lifecycleEpochRef.current;
      const activeAtRequest = activeCompactionTurnIdRef.current;
      const outdated = () => disposed || epoch !== lifecycleEpochRef.current ||
        activeAtRequest !== activeCompactionTurnIdRef.current;
      try {
        const snapshot = await getCompactionStatus(session);
        if (outdated()) return;
        const active = snapshot.activeCompaction;
        if (active) {
          handleCompactionLifecycleEvent({
            type: 'context.compaction.started', compactionId: active.compactionId,
            sessionId: session,
            occurredAt: active.startedAt,
            stage: active.stage, background: active.background, manual: active.manual,
            totalParts: active.totalParts, completedParts: active.completedParts, merging: active.merging,
          }, { notify: false, verifiedAt: Date.now() });
        } else if (activeAtRequest === activeCompactionTurnIdRef.current) {
          convergeStaleCompactions('server-not-running');
        }
      } catch {
        if (!outdated()) convergeStaleCompactions('status-unavailable');
        // Connectivity failure is not a failed compaction. The presentation's
        // short verification lease expires to "status unknown" without a spinner.
      } finally {
        if (!disposed) timer = setTimeout(reconcile, 10_000);
      }
    };
    void reconcile();
    return () => { disposed = true; clearTimeout(timer); };
  }, [selectedSessionId, sessionIdRef, handleCompactionLifecycleEvent, convergeStaleCompactions, checkVersion]);

  const handleCompactCommand = useCallback(async () => {
    const currentSessionId = sessionIdRef.current ?? selectedSessionId;
    if (!currentSessionId || !workspaceId) {
      messageApi.info('当前没有可压缩的会话');
      return;
    }
    if (loading) {
      messageApi.info('当前会话正在执行，请稍后再压缩');
      return;
    }

    const active = compactionLifecycleTurnsRef.current.get(activeCompactionTurnIdRef.current ?? '');
    if (manualRequestRef.current ||
        (active && !active.assistant.timelineItems?.some(item => item.compaction?.stage === 'prepared'))) {
      messageApi.info('本会话正在整理上下文，无需重复提交。');
      return;
    }
    const epoch = lifecycleEpochRef.current;
    setError(null);
    setCompactionStatus('已请求压缩，等待执行');
    const compactionId = createId();
    manualRequestRef.current = compactionId;
    keepCurrentProgress(compactionTurnId(compactionId));
    const compactTurnId = appendCompactTurn(
      '正在压缩上下文…',
      'executing',
      undefined,
      compactionTurnId(compactionId),
    );
    compactionTurnIdsRef.current.set(compactionId, compactTurnId);
    activeCompactionTurnIdRef.current = compactTurnId;
    armCompactionLivenessTimer();
    try {
      const response = await compactSession(currentSessionId, {
        workspaceId,
        agentId,
        level: 'Full',
        reason: 'manual slash command',
        compactionId,
      });
      if (epoch !== lifecycleEpochRef.current) return;
      const ownsProgress = activeCompactionTurnIdRef.current === compactTurnId;
      if (ownsProgress) clearCompactionLivenessTimer();
      const responseCompactionId = normalizeCompactionRecordId(
        response.compactionId || compactionId,
      );
      const responseTurnId =
        compactionTurnIdsRef.current.get(responseCompactionId) ??
        compactTurnId;
      const skipped = response.compaction.outcome && response.compaction.outcome !== 'Applied';
      if (skipped) {
        recordSkippedCompaction(
          responseCompactionId,
          responseTurnId,
          String(response.compaction.outcome || '本次未替换上下文'),
          { occurredAtMs: Date.now() },
        );
        compactionTerminalStatesRef.current.set(compactionId, 'skipped');
        if (response.compaction.outcome === 'SkippedInProgress') {
          messageApi.info('本会话已有整理任务，正在同步进度。');
          setCheckVersion(value => value + 1);
        } else if (response.compaction.outcome === 'SkippedStaleCandidate') {
          messageApi.info('整理期间会话已更新，已保留新消息。可在本轮结束后重新整理。');
        }
        if (ownsProgress || !activeCompactionTurnIdRef.current) setCompactionStatus((previousStatus) =>
          previousStatus?.startsWith('上次压缩：')
            ? previousStatus
            : '未压缩：原上下文已保留',
        );
      } else {
        compactionTerminalStatesRef.current.set(responseCompactionId, 'completed');
        updateCompactTurn(
          responseTurnId,
          'success',
          '上下文压缩完成',
          response.compaction,
          { occurredAtMs: Date.now(), sourceSessionId: currentSessionId },
        );
        if (ownsProgress || !activeCompactionTurnIdRef.current) setCompactionStatus(`上次压缩：${formatCompactionTime(Date.now())}`);
      }
      if (ownsProgress) activeCompactionTurnIdRef.current = null;

      if (
        !skipped &&
        response.newSessionId &&
        expectedCompactionSuccessorSessionRef.current !== response.newSessionId &&
        sessionIdRef.current !== response.newSessionId
      ) {
        expectedCompactionSuccessorSessionRef.current = response.newSessionId;
        compactedSessionSwitchRef.current(
          response.newSessionId,
          response.newSessionTitle,
        );
      }
    } catch (error: unknown) {
      if (epoch !== lifecycleEpochRef.current) return;
      const ownsProgress = activeCompactionTurnIdRef.current === compactTurnId;
      if (ownsProgress) clearCompactionLivenessTimer();
      const recorded = compactionLifecycleTurnsRef.current.get(compactTurnId);
      // A lost HTTP response must not undo a durable success, or replace a
      // detailed SSE failure with Axios's generic "status code 500" message.
      if (recorded?.assistant.status === 'success' ||
          compactionTerminalStatesRef.current.get(compactionId) === 'skipped') return;
      if (recorded?.assistant.status === 'executing' && !compactionHttpFailure(error) &&
          !(error as { response?: unknown })?.response) {
        // A transport failure cannot cancel a server-side request. Recheck before
        // reporting a failure or allowing a second manual submission.
        if (ownsProgress) armCompactionLivenessTimer();
        setCheckVersion(value => value + 1);
        return;
      }
      const recordedFailure = recorded?.assistant.status === 'error'
        ? recorded.assistant.timelineItems?.find(item => item.type === 'subconscious_step')?.message
        : undefined;
      const message = compactionHttpFailure(error) ?? recordedFailure
        ?? (error instanceof Error ? error.message : '上下文压缩失败');
      setError(message);
      if (ownsProgress || !activeCompactionTurnIdRef.current)
        setCompactionStatus('压缩失败：' + message.split('\n')[0]);
      updateCompactTurn(compactTurnId, 'error', message);
      if (ownsProgress) activeCompactionTurnIdRef.current = null;
      messageApi.error(errorContent(message.split('\n')[0]));
    } finally {
      if (manualRequestRef.current === compactionId) manualRequestRef.current = null;
    }
  }, [
    agentId,
    armCompactionLivenessTimer,
    clearCompactionLivenessTimer,
    appendCompactTurn,
    loading,
    messageApi,
    recordSkippedCompaction,
    selectedSessionId,
    sessionIdRef,
    setError,
    keepCurrentProgress,
    updateCompactTurn,
    workspaceId,
  ]);

  const resetCompaction = useCallback(() => {
    lifecycleEpochRef.current += 1;
    manualRequestRef.current = null;
    compactionTurnIdsRef.current.clear();
    compactionLifecycleTurnsRef.current.clear();
    compactionTerminalStatesRef.current.clear();
    skippedCompactionRecordsRef.current.clear();
    expectedCompactionSuccessorSessionRef.current = null;
    activeCompactionTurnIdRef.current = null;
    clearCompactionLivenessTimer();
    setCompactionStatus(null);
    messageApi.destroy('compaction-status');
  }, [clearCompactionLivenessTimer, messageApi]);

  // 会话/智能体切换兜底隔离：无论上层是否显式调用 resetCompaction()
  // （例如 Agent-first 路径 ensureAgentMainSession(selectSession:false)），
  // 切到其他智能体或其他非压缩后继会话时都必须清空上一会话的整理状态与伪 turn，
  // 彻底杜绝 A 会话的 CompactionCard 串台到 B 智能体消息流中。
  useEffect(() => {
    const prev = previousIdentityRef.current;
    previousIdentityRef.current = { agentId, sessionId: selectedSessionId };
    const agentChanged = Boolean(prev.agentId && agentId && prev.agentId !== agentId);
    const sessionChanged = Boolean(
      prev.sessionId && selectedSessionId && prev.sessionId !== selectedSessionId,
    );
    if (!agentChanged && !sessionChanged) return;
    if (
      !agentChanged &&
      sessionChanged &&
      expectedCompactionSuccessorSessionRef.current === selectedSessionId
    ) {
      expectedCompactionSuccessorSessionRef.current = null;
      return;
    }
    resetCompaction();
    if (turnsRef.current.some((turn) => turn.turnId.startsWith(COMPACTION_TURN_PREFIX))) {
      const pruned = turnsRef.current.filter(
        (turn) => !turn.turnId.startsWith(COMPACTION_TURN_PREFIX),
      );
      turnsRef.current = pruned;
      setTurns(pruned);
    }
  }, [agentId, selectedSessionId, resetCompaction, setTurns, turnsRef]);

  const mergeCompactionLifecycleTurns = useCallback(
    (baseTurns: ChatTurn[]) =>
      mergeHistoryWithLifecycleTurns(
        baseTurns,
        Array.from(compactionLifecycleTurnsRef.current.values()),
        Array.from(skippedCompactionRecordsRef.current.values()),
      ),
    [],
  );

  const bindCompactedSessionSwitch = useCallback(
    (handler: CompactedSessionSwitch) => {
      compactedSessionSwitchRef.current = handler;
    },
    [],
  );

  return {
    handleCompactionLifecycleEvent,
    handleCompactCommand,
    resetCompaction,
    mergeCompactionLifecycleTurns,
    bindCompactedSessionSwitch,
    markManualSessionSwitch,
    compactionStatus,
  };
}
