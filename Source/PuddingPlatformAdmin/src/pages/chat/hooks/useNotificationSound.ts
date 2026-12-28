import { useEffect, useRef } from 'react';
import { attentionCenter } from '@/utils/attentionCenter';
import type { ChatTurn } from '../types';

/**
 * 仅详细提醒会播报从生成中变为成功的回复。历史回复只用于建立基线。
 */
export function useNotificationSound(
  turns: ChatTurn[],
  enabled: boolean,
  context?: { workspaceId?: string; sessionId?: string | null },
) {
  const completedTurnIdsRef = useRef<Set<string>>(new Set());
  const streamingTurnIdsRef = useRef<Set<string>>(new Set());
  const baselineInitRef = useRef(false);

  useEffect(() => {
    if (!baselineInitRef.current && turns.length > 0) {
      baselineInitRef.current = true;
      const existingIds = turns
        .filter((turn) => !turn.assistant.isStreaming)
        .map((t) => `turn:${t.turnId}`);
      attentionCenter.markBaselineKeys(existingIds);
      for (const turn of turns) {
        if (!turn.assistant.isStreaming) {
          completedTurnIdsRef.current.add(turn.turnId);
        }
      }
    }
  }, [turns]);

  useEffect(() => {
    if (!enabled) return;

    for (const turn of turns) {
      const turnId = turn.turnId;
      if (completedTurnIdsRef.current.has(turnId)) continue;

      if (turn.assistant.isStreaming) {
        streamingTurnIdsRef.current.add(turnId);
        continue;
      }

      if (
        turn.assistant.status === 'success' &&
        streamingTurnIdsRef.current.has(turnId) &&
        turn.assistant.answerMarkdown.trim().length > 0
      ) {
        completedTurnIdsRef.current.add(turnId);
        streamingTurnIdsRef.current.delete(turnId);

        attentionCenter.notify({
          eventKey: `turn:${turnId}`,
          priority: 'p2',
          completion: 'reply',
          workspaceId: context?.workspaceId,
          sessionId: context?.sessionId ?? undefined,
          title: 'PuddingStudio · 回复已完成',
          body: turn.assistant.answerMarkdown.trim().slice(0, 80),
        });
      }
    }
  }, [turns, enabled, context?.workspaceId, context?.sessionId]);
}
