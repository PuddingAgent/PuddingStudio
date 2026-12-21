import {
  classifySessionFailure,
  decideSessionEventStreamStart,
  isTurnTerminal,
  targetKey,
  createSessionEventCursorState,
  updateSessionCursor,
  sanitizeProcessText,
} from './index';

it('partitions targets by all five fields and rejects malformed scopes', () => {
  const target = {
    scope: 'task',
    workspaceId: 'w',
    agentId: 'a',
    taskId: 't',
  } as const;
  expect(
    new Set([
      targetKey('u', target),
      targetKey('u2', target),
      targetKey('u', { ...target, workspaceId: 'w2' }),
      targetKey('u', { ...target, agentId: 'a2' }),
      targetKey('u', { ...target, taskId: 't2' }),
      targetKey('u', { workspaceId: 'w', agentId: 'a', scope: 'resident' }),
    ]).size,
  ).toBe(6);
  expect(() => targetKey('u', { ...target, taskId: ' ' })).toThrow();
  // @ts-expect-error a resident must not carry taskId
  expect(() => targetKey('u', { ...target, scope: 'resident' })).toThrow();
});

it.each([
  ['stream', 410, 'snapshot_required', 'snapshot'],
  ['page', 410, 'snapshot_required', 'gone'],
  ['stream', 410, 'conversation_frozen', 'frozen'],
  ['stream', 410, undefined, 'gone'],
  ['stream', 500, 'snapshot_required', 'retry'],
  ['stream', 404, 'snapshot_required', 'gone'],
  ['stream', 401, undefined, 'unauthorized'],
  ['stream', 403, undefined, 'forbidden'],
] as const)('classifies %s %s %s', (source, status, code, result) => {
  expect(classifySessionFailure(source, status, code)).toBe(result);
});

it('derives mirror from state, keeps progress monotone unless snapshot replaces it', () => {
  const state = createSessionEventCursorState();
  const mirror = { current: 0 };
  const sessionId = 'A';
  updateSessionCursor(
    state,
    { kind: 'advance', sessionId, sequence: 90 },
    mirror,
  );
  expect(decideSessionEventStreamStart({ state, sessionId }).kind).toBe(
    'refused',
  );
  updateSessionCursor(
    state,
    { kind: 'snapshot', sessionId, sequence: 83 },
    mirror,
  );
  expect(mirror.current).toBe(90);
  updateSessionCursor(
    state,
    { kind: 'snapshot', sessionId, sequence: 83, replace: true },
    mirror,
  );
  updateSessionCursor(
    state,
    { kind: 'advance', sessionId: 'B', sequence: 99 },
    mirror,
  );
  expect(mirror.current).toBe(83);
  updateSessionCursor(state, { kind: 'reset' }, mirror);
  expect(mirror.current).toBe(0);
  expect(state.phase).toBe('unknown');
});

it('distinguishes turn completion from session and compaction events', () => {
  expect(
    [
      'turn.completed',
      'turn.failed',
      'turn.cancelled',
      'session.closed',
      'context.compaction.completed',
    ].map(isTurnTerminal),
  ).toEqual([true, true, true, false, false]);
  expect(sanitizeProcessText('one null\u0000\n two')).toBe('one two');
});
