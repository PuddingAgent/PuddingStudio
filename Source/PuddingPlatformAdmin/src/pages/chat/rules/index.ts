export * from './sessionEventCursor';
export { getThinkingRawText, sanitizeProcessText } from './sanitizeProcessText';

export type ScopedSessionKey = {
  workspaceId: string;
  agentId: string;
} & ({ scope: 'resident'; taskId?: never } | { scope: 'task'; taskId: string });

// userId only partitions local requests. The authenticated server determines ownership.
export function targetKey(userId: string, target: ScopedSessionKey): string {
  const { workspaceId, scope, taskId, agentId } = target;
  if (
    !userId.trim() ||
    !workspaceId.trim() ||
    !agentId.trim() ||
    (scope === 'task'
      ? !taskId?.trim()
      : scope !== 'resident' || taskId !== undefined)
  ) {
    throw new Error('Invalid chat target');
  }
  return JSON.stringify([userId, workspaceId, scope, taskId, agentId]);
}

export const TURN_TERMINAL_EVENTS: ReadonlySet<string> = new Set([
  'turn.completed',
  'turn.failed',
  'turn.cancelled',
]);

export const isTurnTerminal = (type: string) => TURN_TERMINAL_EVENTS.has(type);

export function classifySessionFailure(
  source: 'stream' | 'page' | 'open' | 'command',
  httpStatus?: number,
  code?: string,
) {
  if (httpStatus === 401) return 'unauthorized';
  if (httpStatus === 403) return 'forbidden';
  if (httpStatus === 404) return 'gone';
  if (httpStatus !== 410) return 'retry';
  if (source === 'stream' && code === 'snapshot_required') return 'snapshot';
  if (code === 'conversation_frozen') return 'frozen';
  return 'gone';
}
