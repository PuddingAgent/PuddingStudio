import { useEffect, useRef } from 'react';
import { attentionCenter } from '@/utils/attentionCenter';
import type { ChatTurn } from '../types';

/**
 * 收编后的提示音与焦点通知钩子：
 * - 不再硬编码满音量全响，统一遵循 attentionCenter 的 4 档提醒策略（默认 muted 静音）；
 * - 仅在 verbose 档位且 turn 从 streaming 变为 success 时触发 P2 级回复完成提醒；
 * - 具备冷启动静默基线、前台同会话静默、15s 冷却、多标签去重与 0.45 柔和音量。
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
      const existingIds = turns.map((t) => `turn:${t.turnId}`);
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
          workspaceId: context?.workspaceId,
          sessionId: context?.sessionId ?? undefined,
          title: 'PuddingStudio · 回复已完成',
          body: turn.assistant.answerMarkdown.trim().slice(0, 80),
        });
      }
    }
  }, [turns, enabled, context?.workspaceId, context?.sessionId]);
}
