import { act, renderHook } from '@testing-library/react';
import { request } from '@umijs/max';
import { useTurnMetrics } from './useTurnMetrics';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const fetchRows = request as jest.Mock;
const flush = () => act(async () => { jest.advanceTimersByTime(110); });

describe('useTurnMetrics', () => {
  beforeEach(() => { jest.useFakeTimers(); fetchRows.mockReset(); });
  afterEach(() => { jest.useRealTimers(); });

  it('按页请求可见轮次，去重，滚动回来时复用，切换会话后不串账', async () => {
    const ids = Array.from({ length: 41 }, (_, i) => String(i));
    fetchRows.mockImplementation(async (url: string) =>
      new URL(url, 'http://localhost').searchParams.getAll('turnIds')
        .map(turnId => ({ turnId, totalTokens: url.includes('/first/') ? 10 : 20 })));
    const { result, rerender } = renderHook(
      ({ session, visible }) => useTurnMetrics(session, visible),
      { initialProps: { session: 'first', visible: [...ids, '1'] } },
    );
    await flush();
    expect(fetchRows).toHaveBeenCalledTimes(2);
    expect(result.current?.size).toBe(41);
    expect(result.current?.get('1')?.totalTokens).toBe(10);
    rerender({ session: 'first', visible: ['1'] });
    await flush();
    expect(fetchRows).toHaveBeenCalledTimes(2);
    rerender({ session: 'second', visible: ['1'] });
    expect(result.current?.has('1')).toBeFalsy();
    await flush();
    expect(result.current?.get('1')?.totalTokens).toBe(20);
  });

  it('旧请求返回时用户已经切换会话，丢弃迟到的响应', async () => {
    let resolve!: (rows: unknown[]) => void;
    fetchRows.mockImplementationOnce(() => new Promise(done => { resolve = done; }));
    const { result, rerender } = renderHook((id: string) => useTurnMetrics(id, ['a']),
      { initialProps: 'old' });
    await flush();
    rerender('new');
    expect(fetchRows.mock.calls[0][1].signal.aborted).toBe(true);
    await act(async () => { resolve([{ turnId: 'a', totalTokens: 100 }]); });
    expect(result.current?.size).toBe(0);
  });
});
