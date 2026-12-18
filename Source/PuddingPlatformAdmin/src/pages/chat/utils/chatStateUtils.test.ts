import type { ChatTurn } from '../types';
import {
  confirmOptimisticTurn,
  consolidateCompactionTurns,
  getChatRouteSelectionFromSearch,
  isFreshCompactionStarted,
  isStaleCompactionStarted,
  mergeHistoryWithLifecycleTurns,
  resolveRunningCompactionId,
  resolveTerminalAssistantMarkdown,
  resolveSessionAgentId,
  toSessionListItem,
} from './chatStateUtils';

const createTurn = (): ChatTurn => ({
  turnId: 'optimistic-turn',
  userMessage: {
    id: 'optimistic-message',
    text: 'hello',
    timestamp: 1,
    status: 'sending',
  },
  assistant: {
    id: 'assistant-message',
    status: 'thinking',
    timelineItems: [],
    answerMarkdown: '',
    isStreaming: true,
    renderMode: 'structured',
  },
});

describe('chatStateUtils module boundary', () => {
  it('keeps the channel route separate from its executing agent', () => {
    const channel = toSessionListItem({ sessionId: 's', principalKind: 'channel', principalId: 'T/C/1.0', agentInstanceId: 'whale' } as any);
    expect(resolveSessionAgentId(channel, 'other')).toBe('whale');
    expect(resolveSessionAgentId({ ...channel, agentInstanceId: undefined }, 'other')).toBe('other');
    expect(resolveSessionAgentId({ ...channel, agentInstanceId: undefined, principalKind: 'agent', principalId: 'legacy' }, 'other')).toBe('legacy');
  });
  it('confirms an optimistic turn without mutating the original turn', () => {
    const original = createTurn();

    const [confirmed] = confirmOptimisticTurn(
      [original],
      'optimistic-turn',
      'confirmed-turn',
      'confirmed-message',
    );

    expect(confirmed.turnId).toBe('confirmed-turn');
    expect(confirmed.userMessage).toMatchObject({
      id: 'confirmed-message',
      status: 'success',
    });
    expect(original.turnId).toBe('optimistic-turn');
    expect(original.userMessage.status).toBe('sending');
  });

  it('normalizes route selection and ignores blank query values', () => {
    expect(
      getChatRouteSelectionFromSearch(
        '?workspaceId=default&agentId=%20&sessionId=session-1',
      ),
    ).toEqual({ workspaceId: 'default', sessionId: 'session-1' });
  });

  it('merges a terminal reply with the streamed prefix exactly once', () => {
    expect(resolveTerminalAssistantMarkdown('hello', 'hello world')).toBe(
      'hello world',
    );
    expect(resolveTerminalAssistantMarkdown('hello world', 'hello world')).toBe(
      'hello world',
    );
  });

  it('diverged stream text falls back to the server reply (never duplicates)', () => {
    // 流内任何一次偏差（重叠修剪误删/快照替换）导致 current 与 reply 分叉时，
    // 以服务端 reply 为准；旧实现把 reply 整段拼在 current 之后会让正文显示两遍。
    expect(resolveTerminalAssistantMarkdown('hello wor', 'HELLO WORLD')).toBe(
      'HELLO WORLD',
    );
    expect(
      resolveTerminalAssistantMarkdown('前文流式', '服务端终稿全文'),
    ).toBe('服务端终稿全文');
  });
});

describe('resolveRunningCompactionId', () => {
  it('returns the id when the last lifecycle event is a started with an object payload', () => {
    expect(
      resolveRunningCompactionId([
        {
          type: 'context.compaction.started',
          payload: { compactionId: 'a-1' },
        },
        {
          type: 'context.compaction.completed',
          payload: { compactionId: 'a-1' },
        },
        {
          type: 'context.compaction.started',
          payload: { compactionId: 'b-2' },
        },
      ]),
    ).toBe('b-2');
  });

  it('parses a JSON-string payload and ignores non-lifecycle events', () => {
    expect(
      resolveRunningCompactionId([
        { type: 'turn.completed', payload: '{}' },
        {
          type: 'context.compaction.started',
          payload: JSON.stringify({ compactionId: 'c-3' }),
        },
      ]),
    ).toBe('c-3');
  });

  it('returns null when the last lifecycle event is terminal', () => {
    expect(
      resolveRunningCompactionId([
        {
          type: 'context.compaction.started',
          payload: { compactionId: 'a-1' },
        },
        {
          type: 'context.compaction.failed',
          payload: { compactionId: 'a-1' },
        },
      ]),
    ).toBeNull();
  });

  it.each([
    ['malformed json payload', [{ type: 'context.compaction.started', payload: '{oops' }]],
    ['missing compactionId', [{ type: 'context.compaction.started', payload: {} }]],
    ['blank compactionId', [{ type: 'context.compaction.started', payload: { compactionId: '  ' } }]],
    ['empty event list', []],
    ['null input', null],
  ])('returns null for %s', (_name, events) => {
    expect(resolveRunningCompactionId(events as never)).toBeNull();
  });

  it('reads a flattened payload after normalization', () => {
    expect(
      resolveRunningCompactionId([
        { type: 'context.compaction.started', compactionId: 'd-4' },
      ]),
    ).toBe('d-4');
  });
});

describe('isStaleCompactionStarted', () => {
  const now = Date.parse('2026-09-19T22:00:00.000Z');

  it('flags a started replayed days later (live channel full-log replay)', () => {
    // 线上现场：09-11 的 started 在 09-19 被当成实时事件点亮，显示「已运行 11466m」。
    expect(
      isStaleCompactionStarted({ occurredAt: '2026-09-11T14:16:16.000Z' }, now),
    ).toBe(true);
  });

  it('keeps a freshly started compaction', () => {
    expect(
      isStaleCompactionStarted({ occurredAt: '2026-09-19T21:59:30.000Z' }, now),
    ).toBe(false);
  });

  it('tolerates clock skew without losing a long-running start', () => {
    // 30 分钟窗口：真实压缩远不会跑这么久，同时给跨机时钟偏差留余量。
    expect(
      isStaleCompactionStarted({ occurredAt: '2026-09-19T21:45:00.000Z' }, now),
    ).toBe(false);
  });

  it('never guesses freshness when the event carries no timestamp', () => {
    expect(isStaleCompactionStarted({ compactionId: 'x' }, now)).toBe(false);
    expect(isStaleCompactionStarted(null, now)).toBe(false);
    expect(isStaleCompactionStarted({ occurredAt: '   ' }, now)).toBe(false);
    expect(isStaleCompactionStarted({ occurredAt: 'not-a-date' }, now)).toBe(
      false,
    );
  });

  it('reads numeric and PascalCase/UTC variants', () => {
    const staleMs = Date.parse('2026-09-01T00:00:00.000Z');
    expect(isStaleCompactionStarted({ occurredAt: staleMs }, now)).toBe(true);
    expect(
      isStaleCompactionStarted({ OccurredAt: '2026-09-01T00:00:00Z' }, now),
    ).toBe(true);
    expect(
      isStaleCompactionStarted({ occurredAtUtc: '2026-09-01T00:00:00Z' }, now),
    ).toBe(true);
  });

  it('isFreshCompactionStarted 要求「确定新鲜」（无时间戳一律不可信）', () => {
    // replay 帧的 fail-safe 口彄：证不了新鲜就不点亮（而 live 帧相反）。
    expect(
      isFreshCompactionStarted({ occurredAt: '2026-09-19T21:59:30.000Z' }, now),
    ).toBe(true);
    expect(
      isFreshCompactionStarted({ occurredAt: '2026-09-11T14:16:16.000Z' }, now),
    ).toBe(false);
    expect(isFreshCompactionStarted({ compactionId: 'x' }, now)).toBe(false);
    expect(isFreshCompactionStarted(null, now)).toBe(false);
    expect(isFreshCompactionStarted({ occurredAt: 'oops' }, now)).toBe(false);
  });
});

describe('consolidateCompactionTurns', () => {
  const makeCompactionTurn = (
    id: string,
    state: 'completed' | 'skipped' | 'failed' | 'running' | 'checking' | 'unknown',
    timestamp: number,
    options?: { startedAt?: number; endedAt?: number; message?: string },
  ): ChatTurn => ({
    turnId: `compaction:${id}`,
    userMessage: { id: `u:${id}:${timestamp}`, text: '', timestamp, status: 'success' },
    assistant: {
      id: `a:${id}:${timestamp}`,
      status: state === 'failed' ? 'error' : state === 'running' || state === 'checking' ? 'executing' : 'success',
      timelineItems: [
        {
          id: `item:${id}:${timestamp}`,
          type: 'subconscious_step',
          status: state === 'failed' ? 'error' : state === 'running' || state === 'checking' ? 'compacting' : 'success',
          message: options?.message ?? (state === 'skipped' ? 'candidate_owner_disposed' : '上下文整理完成'),
          timestamp,
          collapsed: false,
          compaction: {
            id: `compaction:${id}`,
            state,
            startedAt: options?.startedAt,
            endedAt: options?.endedAt ?? timestamp,
          },
        },
      ],
      answerMarkdown: '',
      isStreaming: state === 'running' || state === 'checking',
      renderMode: 'structured',
    },
  });

  it('suppresses a single skipped turn instead of emitting a standalone card', () => {
    const normal = createTurn();
    const skipped = makeCompactionTurn('skip-1', 'skipped', 2000);
    expect(consolidateCompactionTurns([normal, skipped])).toEqual([normal]);
  });

  it('deduplicates same compaction id while preserving earlier startedAt and caps completed cards to 1 latest', () => {
    const normal = createTurn();
    const started = makeCompactionTurn('c-latest', 'running', 4000, { startedAt: 4000, endedAt: undefined });
    const completedOld = makeCompactionTurn('c-old', 'completed', 3000, { startedAt: 2900, endedAt: 3000 });
    const completedLatest = makeCompactionTurn('c-latest', 'completed', 4010, { endedAt: 4010 });
    const skipped1 = makeCompactionTurn('s-1', 'skipped', 2000, { message: 'reason-1' });
    const skipped1Dup = makeCompactionTurn('s-1', 'skipped', 2050, { message: 'reason-1-dup' });
    const skipped2 = makeCompactionTurn('s-2', 'skipped', 2500, { message: 'reason-2' });

    const out = mergeHistoryWithLifecycleTurns(
      [normal, completedOld],
      [skipped1, skipped1Dup, skipped2, started, completedLatest],
    );
    const compactionTurns = out.filter((t) => t.turnId.startsWith('compaction:'));
    expect(compactionTurns).toHaveLength(1);
    expect(compactionTurns[0].turnId).toBe('compaction:c-latest');
    const compaction = compactionTurns[0].assistant.timelineItems[0].compaction;
    expect(compaction?.state).toBe('completed');
    expect(compaction?.startedAt).toBe(4000);
    expect(compaction?.endedAt).toBe(4010);
    expect(compaction?.skippedRecords).toEqual([
      expect.objectContaining({ id: 's-2', reason: 'reason-2' }),
      expect.objectContaining({ id: 's-1', reason: 'reason-1-dup' }),
    ]);
  });
});
