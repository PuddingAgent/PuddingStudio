import { act, renderHook, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import { useTaskInbox } from './useTaskInbox';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));

it('临时故障保留可核对的提醒，工作区返回 404 后立即清空，恢复访问后重新加载', async () => {
  const row = { taskId: 't', title: '待审交付', requests: [{ kind: 'stage' }] };
  (request as jest.Mock)
    .mockResolvedValueOnce({ items: [row], isComplete: true })
    .mockRejectedValueOnce({ response: { status: 503 } })
    .mockRejectedValueOnce({ response: { status: 404 } })
    .mockResolvedValueOnce({ items: [], isComplete: true });
  const { result } = renderHook(() => useTaskInbox('ws'));
  await waitFor(() => expect(result.current.count).toBe(1));
  await act(async () => result.current.retry());
  expect(result.current).toMatchObject({ failed: true, complete: false, rows: [row] });
  await act(async () => result.current.retry());
  expect(result.current).toMatchObject({ failed: true, complete: false, rows: [] });
  await act(async () => result.current.retry());
  expect(result.current).toMatchObject({ failed: false, complete: true, count: 0 });
});
