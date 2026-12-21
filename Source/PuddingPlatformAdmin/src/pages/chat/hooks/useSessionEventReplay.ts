import type { Dispatch, MutableRefObject, SetStateAction } from 'react';
import { useCallback, useEffect, useRef } from 'react';
import {
  type AdminChatStreamEvent,
  type ConversationBootstrapResponse,
  getConversationBootstrap,
  getSessionSubAgents,
} from '@/services/platform/api';
import { recordPerfEvent } from '@/utils/perfEventRuntime';
import {
  mergeSubAgentRunSnapshots,
  reconcileSubAgentRunStatuses,
  reduceSubAgentRunEvent,
  type SubAgentRunMap,
} from '../reducer/subAgentReducer';
import type { ChatTurn } from '../types';
import { SESSION_EVENT_PAGE_SIZE } from '../types/chatStateTypes';
import { logChatDiag } from '../utils/chatDiagnostics';
import {
  countCompletedAssistantTurns,
  getSessionEventSequenceNum,
  HISTORICAL_REPLAY_TERMINAL_EVENTS,
  resolveActiveSessionReplayFromSequence,
  shouldHydrateSessionEventReplay,
  shouldRunSessionReplayCompensation,
} from '../utils/chatStateUtils';
import {
  getMaxSessionEventSequenceNum,
  listSessionEventsPage,
  type NormalizedSessionEvent,
  normalizeSessionEvent,
} from '../utils/sessionEventReplay';
import type { CompactionLifecycleOptions } from './useCompaction';
import {
  type SessionEventCursorPreparation,
  type SessionEventCursorState,
  isSequence,
  updateSessionCursor,
} from './sessionEventCursor';

interface SessionReplayIdentityPort {
  lastSequenceNumRef: MutableRefObject<number>;
  sseSessionIdRef: MutableRefObject<string | null>;
  lastSseEventAtRef: MutableRefObject<number | null>;
  activeMessageIdsRef: MutableRefObject<Set<string>>;
  selectedSessionIdRef: MutableRefObject<string | null>;
  sessionIdRef: MutableRefObject<string | undefined>;
  hydrateSessionReplayRef: MutableRefObject<boolean>;
  /** 带会话身份的游标状态：只有成功应用过快照的会话才会被标 ready。 */
  sessionEventCursorRef: MutableRefObject<SessionEventCursorState>;
}

interface SessionReplayProjectionPort {
  /** replay=true 表示事件来自历史/缺口重放：压缩孤儿 started 不得冒充运行中。 */
  applySessionEvent: (
    event: AdminChatStreamEvent,
    options?: { replay?: boolean },
  ) => void;
  handleCompactionLifecycleEvent: (
    event: AdminChatStreamEvent,
    options?: CompactionLifecycleOptions,
  ) => void;
  setSubAgentRuns: Dispatch<SetStateAction<SubAgentRunMap>>;
  subAgentRuns: SubAgentRunMap;
  pruneTrackedActiveMessages: (reason: string) => boolean;
}

interface UseSessionEventReplayOptions {
  identity: SessionReplayIdentityPort;
  projection: SessionReplayProjectionPort;
}

const SUB_AGENT_STATUS_RECONCILE_MS = 10_000;

const pageEvents = (page: {
  events?: unknown[];
  Events?: unknown[];
}): unknown[] =>
  Array.isArray(page.events)
    ? page.events
    : Array.isArray(page.Events)
      ? page.Events
      : [];

/** Owns persisted-event normalization, cursor sync, and gap replay. */
export function useSessionEventReplay({
  identity,
  projection,
}: UseSessionEventReplayOptions) {
  const {
    lastSequenceNumRef,
    sseSessionIdRef,
    lastSseEventAtRef,
    activeMessageIdsRef,
    selectedSessionIdRef,
    sessionIdRef,
    hydrateSessionReplayRef,
    sessionEventCursorRef,
  } = identity;
  const {
    applySessionEvent,
    handleCompactionLifecycleEvent,
    setSubAgentRuns,
    pruneTrackedActiveMessages,
  } = projection;

  const isReplayingRef = useRef(false);
  const pendingEventsQueueRef = useRef<AdminChatStreamEvent[]>([]);

  const selectedSessionId =
    selectedSessionIdRef.current ?? sessionIdRef.current ?? null;
  useEffect(() => {
    if (!selectedSessionId) return undefined;

    let disposed = false;
    let timer: number | undefined;
    const reconcileStatuses = async () => {
      try {
        const statuses = await getSessionSubAgents(selectedSessionId);
        if (disposed) return;
        setSubAgentRuns((current) =>
          reconcileSubAgentRunStatuses(current, statuses),
        );
      } catch (error) {
        if (!disposed) {
          logChatDiag('subagents.statusReconcile.failed', {
            sessionId: selectedSessionId,
            error: error instanceof Error ? error.message : String(error),
          });
        }
      } finally {
        if (!disposed) {
          timer = window.setTimeout(
            reconcileStatuses,
            SUB_AGENT_STATUS_RECONCILE_MS,
          );
        }
      }
    };

    void reconcileStatuses();
    return () => {
      disposed = true;
      if (timer !== undefined) window.clearTimeout(timer);
    };
  }, [selectedSessionId, setSubAgentRuns]);

  const syncCompletedHistoryEventCursor = useCallback(
    async (
      sessionId: string,
      signal?: AbortSignal,
      options?: { resetCursor?: boolean; isCurrent?: () => boolean },
    ): Promise<SessionEventCursorPreparation> => {
      try {
        const [bootstrap, statuses] = await Promise.all([
          getConversationBootstrap(sessionId, 1),
          getSessionSubAgents(sessionId).catch(() => []),
        ]);
        // 取消/过期不是成功：迟到的 A 快照不得回写 B 的游标。
        if (signal?.aborted) return { ok: false, reason: 'aborted' };
        if (options?.isCurrent && !options.isCurrent())
          return { ok: false, reason: 'stale-session' };
        // 重放判活：只有「最后一个未终态的 started」才是真在跑的压缩；
        // 其余历史 started 不得在刷新后复活成「正在压缩上下文」。
        // 重放判活：服务端 compactionRunning 为权威；为 false 时任何历史 started 都是孤儿
        //（终态丢失 / 进程已重启），不得在刷新后复活成「正在压缩上下文」。
        const runningCompactionId = bootstrap.activeCompaction?.compactionId ?? null;
        for (const rawEvent of bootstrap.lifecycleEvents ?? []) {
          const event = normalizeSessionEvent(rawEvent);
          if (!event) continue;
          const current = event.type === 'context.compaction.started' &&
            event.compactionId === runningCompactionId ? bootstrap.activeCompaction : null;
          handleCompactionLifecycleEvent(current
            ? { ...event, ...current, occurredAt: current.startedAt }
            : event, {
            allowSessionSwitch: false,
            notify: false,
            replay: true,
            runningCompactionId,
            verifiedAt: current ? Date.now() : undefined,
          });
        }
        let snapshotRuns: SubAgentRunMap = {};
        for (const rawEvent of bootstrap.subAgentEvents ?? []) {
          if (!rawEvent || typeof rawEvent !== 'object') continue;
          const event = rawEvent as Record<string, unknown>;
          if (typeof event.type !== 'string') continue;
          snapshotRuns = reduceSubAgentRunEvent(snapshotRuns, {
            ...event,
            type: event.type,
          });
        }
        setSubAgentRuns((current) =>
          // 证据量优先的合并：会话状态端点物化的占位（0 轮 / 0 工具 / 空时间线）
          // 不得因为时间戳稍新就顶掉带真实时间线的事件快照（2026-10-06 诊断）。
          reconcileSubAgentRunStatuses(
            mergeSubAgentRunSnapshots(current, snapshotRuns),
            statuses,
          ),
        );
        const cursor = bootstrap.snapshotCursor;
        if (!isSequence(cursor)) {
          updateSessionCursor(
            sessionEventCursorRef.current,
            { kind: 'failed', sessionId },
            lastSequenceNumRef,
          );
          return { ok: false, reason: 'invalid-cursor' };
        }
        // 默认取较大值（游标只能前进）；`resetCursor` 用于 410 snapshot_required：
        // 此时本地游标之后的事件已不可读，快照才是新的权威起点——
        // 用 Math.max 保留陈旧游标只会让重连再次 410。
        updateSessionCursor(sessionEventCursorRef.current, {
          kind: 'snapshot', sessionId, sequence: cursor, replace: options?.resetCursor,
        }, lastSequenceNumRef);
        const nextCursor = sessionEventCursorRef.current.sequence;
        recordPerfEvent('chat.replay.cursorSynced', {
          sessionId,
          lastSequenceNum: nextCursor,
        });
        return { ok: true, cursor: nextCursor, turns: bootstrap.turns ?? [] };
      } catch (error) {
        if (signal?.aborted) return { ok: false, reason: 'aborted' };
        if (options?.isCurrent && !options.isCurrent()) return { ok: false, reason: 'stale-session' };
        updateSessionCursor(
          sessionEventCursorRef.current,
          { kind: 'failed', sessionId },
          lastSequenceNumRef,
        );
        recordPerfEvent(
          'chat.replay.cursorSyncFailed',
          {
            sessionId,
            aborted: signal?.aborted === true,
            error: error instanceof Error ? error.message : String(error),
          },
          { throttleMs: 1_000 },
        );
        return { ok: false, reason: 'failed' };
      }
    },
    [
      handleCompactionLifecycleEvent,
      lastSequenceNumRef,
      sessionEventCursorRef,
      setSubAgentRuns,
    ],
  );

  const replayMissedSessionEvents = useCallback(
    async (
      sessionId: string,
      signal?: AbortSignal,
      options?: { backfillActiveTerminalEvents?: boolean },
    ) => {
      const backfillActiveTerminalEvents =
        options?.backfillActiveTerminalEvents === true;
      // Snapshot lastSequenceNumRef to prevent SSE updates during replay
      // from causing event-skip (RC-7).
      const snapshotSequence = lastSequenceNumRef.current;
      let from = backfillActiveTerminalEvents
        ? resolveActiveSessionReplayFromSequence(
            snapshotSequence,
            SESSION_EVENT_PAGE_SIZE,
          )
        : Math.max(0, snapshotSequence + 1);
      const startedAt = performance.now();
      const initialFrom = from;
      let pageCount = 0;
      let eventCount = 0;
      let appliedCount = 0;
      let hasMore = true;
      if (isReplayingRef.current) {
        return;
      }
      isReplayingRef.current = true;
      try {
        if (lastSequenceNumRef.current === 0) {
          let offset = 1;
          const maxPages = 20;
          for (let pageIndex = 0; pageIndex < maxPages; pageIndex += 1) {
            const page = await listSessionEventsPage(
              sessionId,
              offset,
              SESSION_EVENT_PAGE_SIZE,
              signal,
            );
            const list = pageEvents(page);
            if (list.length === 0) break;
            const maxSequence = list
              .map(getSessionEventSequenceNum)
              .filter((value): value is number => value !== null)
              .reduce((maximum, value) => Math.max(maximum, value), 0);
            if (maxSequence > 0) {
              updateSessionCursor(
                sessionEventCursorRef.current,
                { kind: 'advance', sessionId, sequence: maxSequence },
                lastSequenceNumRef,
              );
              offset = maxSequence + 1;
            }
            if (!(page.hasMore ?? page.HasMore)) break;
          }
          from =
            lastSequenceNumRef.current > 0 ? lastSequenceNumRef.current + 1 : 1;
        }

        while (hasMore) {
          const pageStartedAt = performance.now();
          const page = await listSessionEventsPage(
            sessionId,
            from,
            SESSION_EVENT_PAGE_SIZE,
            signal,
          );
          pageCount += 1;
          const list = pageEvents(page);
          eventCount += list.length;
          recordPerfEvent('chat.replay.page', {
            sessionId,
            from,
            limit: SESSION_EVENT_PAGE_SIZE,
            events: list.length,
            hasMore: Boolean(page.hasMore ?? page.HasMore),
            elapsedMs: Math.round(performance.now() - pageStartedAt),
          });
          if (list.length === 0) break;

          for (const item of list) {
            const event = normalizeSessionEvent(item);
            if (!event) continue;
            const sequence = event.sequenceNum;
            if (
              typeof sequence === 'number' &&
              Number.isFinite(sequence) &&
              sequence <= snapshotSequence &&
              (!backfillActiveTerminalEvents ||
                !HISTORICAL_REPLAY_TERMINAL_EVENTS.has(event.type))
            ) {
              continue;
            }
            // 缺口重放一律按历史语义投影：started 会被忽略，
            // 真正仍在跑的压缩由 live SSE 补发 started 点亮。
            applySessionEvent(event, { replay: true });
            appliedCount += 1;
          }

          const maxSequence = getMaxSessionEventSequenceNum(list);
          if (maxSequence !== null) {
            from = Math.max(from, maxSequence + 1);
          } else {
            hasMore = false;
          }
          hasMore = hasMore && Boolean(page.hasMore ?? page.HasMore);
        }

        const completePayload = {
          sessionId,
          from: initialFrom,
          nextFrom: from,
          pages: pageCount,
          events: eventCount,
          applied: appliedCount,
          lastSequenceNum: lastSequenceNumRef.current,
          elapsedMs: Math.round(performance.now() - startedAt),
        };
        recordPerfEvent('chat.replay.complete', completePayload);
        logChatDiag('events.replay.complete', completePayload);
      } catch (error) {
        const errorPayload = {
          sessionId,
          from: initialFrom,
          pages: pageCount,
          events: eventCount,
          applied: appliedCount,
          aborted: signal?.aborted === true,
          error: error instanceof Error ? error.message : String(error),
          elapsedMs: Math.round(performance.now() - startedAt),
        };
        recordPerfEvent('chat.replay.error', errorPayload);
        logChatDiag('events.replay.error', { ...errorPayload, error });
        throw error;
      } finally {
        isReplayingRef.current = false;
        const pending = pendingEventsQueueRef.current;
        pendingEventsQueueRef.current = [];
        for (const event of pending) {
          applySessionEvent(event);
        }
      }
    },
    [applySessionEvent, lastSequenceNumRef],
  );

  const replayMissedSessionEventsIfNeeded = useCallback(
    async (
      sessionId: string,
      options: {
        signal?: AbortSignal;
        reason: string;
        hasActiveMessages?: boolean;
      },
    ) => {
      const hasActiveMessages =
        options.hasActiveMessages ??
        pruneTrackedActiveMessages(`replay-${options.reason}`);
      const lastSseEventAt =
        sseSessionIdRef.current === sessionId
          ? lastSseEventAtRef.current
          : null;
      const now = performance.now();
      if (
        !shouldRunSessionReplayCompensation({
          hasActiveMessages,
          lastSseEventAt,
          now,
        })
      ) {
        const skippedPayload = {
          sessionId,
          reason: options.reason,
          hasActiveMessages,
          activeMessageCount: activeMessageIdsRef.current.size,
          sinceLastSseEventMs:
            lastSseEventAt == null ? null : Math.round(now - lastSseEventAt),
        };
        recordPerfEvent('chat.replay.skipped', skippedPayload, {
          throttleMs: 2_000,
        });
        logChatDiag('events.replay.skipped', {
          ...skippedPayload,
          selectedSessionId: selectedSessionIdRef.current,
          sessionIdRef: sessionIdRef.current,
        });
        return false;
      }

      await replayMissedSessionEvents(sessionId, options.signal, {
        backfillActiveTerminalEvents: hasActiveMessages,
      });
      return true;
    },
    [
      activeMessageIdsRef,
      lastSseEventAtRef,
      pruneTrackedActiveMessages,
      replayMissedSessionEvents,
      selectedSessionIdRef,
      sessionIdRef,
      sseSessionIdRef,
    ],
  );

  const replayLatestTurnSessionEvents = useCallback(
    async (
      sessionId: string,
      loadedTurns: ChatTurn[],
      signal?: AbortSignal,
    ) => {
      const completedAssistantTurns = countCompletedAssistantTurns(loadedTurns);
      const normalizedEvents: NormalizedSessionEvent[] = [];
      let from = 1;
      let hasMore = true;

      while (hasMore) {
        const page = await listSessionEventsPage(
          sessionId,
          from,
          SESSION_EVENT_PAGE_SIZE,
          signal,
        );
        const list = pageEvents(page);
        if (list.length === 0) break;
        let maxSequence: number | null = null;
        for (const item of list) {
          const event = normalizeSessionEvent(item);
          if (!event) continue;
          normalizedEvents.push(event);
          if (
            typeof event.sequenceNum === 'number' &&
            Number.isFinite(event.sequenceNum)
          ) {
            maxSequence =
              maxSequence === null
                ? event.sequenceNum
                : Math.max(maxSequence, event.sequenceNum);
          }
        }
        if (maxSequence !== null) {
          from = maxSequence + 1;
        } else {
          hasMore = false;
        }
        hasMore = hasMore && Boolean(page.hasMore ?? page.HasMore);
      }

      let doneCount = 0;
      let tailStart = 0;
      for (let index = 0; index < normalizedEvents.length; index += 1) {
        // TR-01/CU-02：canonical 终态事件名。
        if (normalizedEvents[index].type === 'turn.completed') {
          doneCount += 1;
          if (doneCount <= completedAssistantTurns) tailStart = index + 1;
        }
      }

      const previous = normalizedEvents[tailStart - 1];
      if (
        previous &&
        typeof previous.sequenceNum === 'number' &&
        Number.isFinite(previous.sequenceNum)
      ) {
        updateSessionCursor(
          sessionEventCursorRef.current,
          { kind: 'advance', sessionId, sequence: previous.sequenceNum },
          lastSequenceNumRef,
        );
      }

      const replayTail = normalizedEvents.slice(tailStart);
      const previousHydrateMode = hydrateSessionReplayRef.current;
      hydrateSessionReplayRef.current =
        shouldHydrateSessionEventReplay(replayTail);
      try {
        for (const event of replayTail) {
          if (
            typeof event.sequenceNum === 'number' &&
            Number.isFinite(event.sequenceNum) &&
            event.sequenceNum <= lastSequenceNumRef.current
          ) {
            continue;
          }
          // 历史尾部重放同样按 replay 语义：孤儿 started 不冒充运行中。
          applySessionEvent(event, { replay: true });
        }
      } finally {
        hydrateSessionReplayRef.current = previousHydrateMode;
      }
    },
    [applySessionEvent, hydrateSessionReplayRef, lastSequenceNumRef],
  );

  return {
    syncCompletedHistoryEventCursor,
    replayMissedSessionEvents,
    replayMissedSessionEventsIfNeeded,
    replayLatestTurnSessionEvents,
    isReplayingRef,
  };
}
