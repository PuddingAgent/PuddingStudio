import { useEffect, useRef, useState } from 'react';
import type { AssistantStatus, ChatTurn } from '../types';

const ACTIVE_STATUSES = new Set<AssistantStatus>(['thinking', 'executing', 'streaming']);
const TERMINAL_STATUSES = new Set<AssistantStatus>(['success', 'error', 'cancelled']);

type TurnLike = Pick<ChatTurn, 'turnId'> & {
  assistant: Pick<ChatTurn['assistant'], 'status'>;
};

/**
 * 监听当前会话中 Agent 是否刚跑完一轮任务（loading 从 true→false 或最新 Turn 从进行态落定终态）。
 * - 切换 agentId / sessionId 时重置状态，不触发误刷新；
 * - 同一 turnId 去重，避免 loading 与 status 分两帧落定时重复刷新。
 */
export function useTurnCompletionSignal(
  agentId: string | undefined,
  sessionId: string | null | undefined,
  loading: boolean,
  turns: TurnLike[],
): number {
  const [signal, setSignal] = useState(0);
  const prevRef = useRef<{
    agentId?: string;
    sessionId?: string | null;
    loading: boolean;
    lastTurnId?: string;
    lastStatus?: AssistantStatus;
  }>({
    agentId,
    sessionId,
    loading,
    lastTurnId: turns[turns.length - 1]?.turnId,
    lastStatus: turns[turns.length - 1]?.assistant.status,
  });
  const lastSignaledTurnIdRef = useRef<string | undefined>(undefined);

  useEffect(() => {
    const lastTurn = turns[turns.length - 1];
    const lastTurnId = lastTurn?.turnId;
    const lastStatus = lastTurn?.assistant.status;
    const prev = prevRef.current;

    const sameContext =
      prev.agentId === agentId && prev.sessionId === sessionId;

    if (!sameContext) {
      lastSignaledTurnIdRef.current = undefined;
      prevRef.current = { agentId, sessionId, loading, lastTurnId, lastStatus };
      return;
    }

    const finishedByLoading = prev.loading && !loading && Boolean(lastTurnId);
    const finishedByStatus =
      Boolean(lastTurnId) &&
      prev.lastTurnId === lastTurnId &&
      prev.lastStatus !== undefined &&
      ACTIVE_STATUSES.has(prev.lastStatus) &&
      lastStatus !== undefined &&
      TERMINAL_STATUSES.has(lastStatus);

    if (
      (finishedByLoading || finishedByStatus) &&
      lastTurnId &&
      lastSignaledTurnIdRef.current !== lastTurnId
    ) {
      lastSignaledTurnIdRef.current = lastTurnId;
      setSignal((n) => n + 1);
    }

    prevRef.current = { agentId, sessionId, loading, lastTurnId, lastStatus };
  }, [agentId, sessionId, loading, turns]);

  return signal;
}
