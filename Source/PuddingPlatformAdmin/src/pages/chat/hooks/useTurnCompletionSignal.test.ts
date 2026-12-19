import { renderHook } from '@testing-library/react';
import type { AssistantStatus } from '../types';
import { useTurnCompletionSignal } from './useTurnCompletionSignal';

function makeTurn(turnId: string, status: AssistantStatus) {
  return { turnId, assistant: { status } };
}

describe('useTurnCompletionSignal', () => {
  it('increments once when a turn finishes and deduplicates loading + status transitions on the same turn', () => {
    const { result, rerender } = renderHook(
      ({ agentId, sessionId, loading, turns }) =>
        useTurnCompletionSignal(agentId, sessionId, loading, turns),
      {
        initialProps: {
          agentId: 'agy-1',
          sessionId: 'sess-1',
          loading: true,
          turns: [makeTurn('t1', 'streaming')],
        },
      },
    );

    expect(result.current).toBe(0);

    // 1. status 落定 success（loading 尚未关闭）→ 触发一次
    rerender({
      agentId: 'agy-1',
      sessionId: 'sess-1',
      loading: true,
      turns: [makeTurn('t1', 'success')],
    });
    expect(result.current).toBe(1);

    // 2. 紧接着 loading 变为 false，同一 turnId 去重不重复触发
    rerender({
      agentId: 'agy-1',
      sessionId: 'sess-1',
      loading: false,
      turns: [makeTurn('t1', 'success')],
    });
    expect(result.current).toBe(1);

    // 3. 下一轮 t2 结束 → 再次递增
    rerender({
      agentId: 'agy-1',
      sessionId: 'sess-1',
      loading: true,
      turns: [makeTurn('t1', 'success'), makeTurn('t2', 'executing')],
    });
    rerender({
      agentId: 'agy-1',
      sessionId: 'sess-1',
      loading: false,
      turns: [makeTurn('t1', 'success'), makeTurn('t2', 'success')],
    });
    expect(result.current).toBe(2);
  });

  it('does not trigger when switching agentId or sessionId while loading', () => {
    const { result, rerender } = renderHook(
      ({ agentId, sessionId, loading, turns }) =>
        useTurnCompletionSignal(agentId, sessionId, loading, turns),
      {
        initialProps: {
          agentId: 'agy-1',
          sessionId: 'sess-1',
          loading: true,
          turns: [makeTurn('t1', 'streaming')],
        },
      },
    );

    rerender({
      agentId: 'agy-2',
      sessionId: 'sess-2',
      loading: false,
      turns: [makeTurn('t-other', 'success')],
    });
    expect(result.current).toBe(0);
  });
});
