import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { useTaskCatalog } from '@/components/tasks/useTaskCatalog';
import { listTaskCatalog } from '@/services/platform/api';
import type { TaskCatalogPage, TaskDto } from './types';
import { useWorkbenchDefects } from './useWorkbenchDefects';

vi.mock('@umijs/max', () => ({ request: async () => [] }));
vi.mock('@/services/platform/api', () => ({ listTaskCatalog: vi.fn() }));

const list = vi.mocked(listTaskCatalog);
afterEach(() => {
  cleanup();
  list.mockReset();
  localStorage.clear();
});

function page(ids: string[], nextCursor: string | null = null, total = ids.length): TaskCatalogPage {
  return {
    items: ids.map((taskId): TaskDto => ({
      taskId, title: taskId, workspaceId: 'ws', workItemKind: 'defect', taskType: 'general',
      status: taskId === 'failed' ? 'Failed' : 'Ready', boardColumn: taskId === 'failed' ? 'Failed' : 'Todo',
      allowedTransitions: [], priority: 'p1', executionWindow: 'inherit', requiredCapabilityIds: [],
      allowAgentFallback: true, autoDispatchEnabled: false, sortOrder: 0, version: 1,
      createdAtUtc: '2026-12-28T00:00:00Z', updatedAtUtc: '2026-12-28T00:00:00Z',
      executionView: { isComplete: true, boardBucket: 'Ready', activeExecutions: [] },
    })),
    counts: { all: total, active: total, ended: 0, board: { ready: total, attention: 0, running: 0, waiting: 0 } },
    nextCursor, isComplete: true,
  };
}

it.each([
  ['created_desc', 'createdAt', 'desc'],
  ['updated_desc', 'updatedAt', 'desc'],
  ['priority_asc', 'priority', 'asc'],
])('列表按工作区偏好 %s 请求首页，排序不进入筛选', async (mode, sortBy, sortDir) => {
  localStorage.setItem('pudding.taskTable.sortMode.v1.ws', mode);
  list.mockResolvedValue(page([]));
  const { result } = renderHook(() => useTaskCatalog('ws', true, '列表', false));
  await waitFor(() => expect(result.current.catalog.complete).toBe(true));
  expect(list).toHaveBeenCalledWith('ws', { scope: 'active', sortBy, sortDir, limit: 50, cursor: undefined });
  expect(result.current.filters).toEqual({});
});

it('翻页期间更换排序，新请求不带旧游标，迟到的旧页不能覆盖新数据', async () => {
  let finish!: (value: TaskCatalogPage) => void;
  list.mockResolvedValueOnce(page(Array.from({ length: 50 }, (_, i) => String(60 - i)), 'old', 60))
    .mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }))
    .mockResolvedValueOnce(page(['1']));
  const { result } = renderHook(() => useTaskCatalog('ws', true, '表格', false));
  await waitFor(() => expect(result.current.catalog.page?.nextCursor).toBe('old'));
  const before = result.current.catalog.key;
  act(() => { void result.current.loadMoreTasks(); });
  expect(list).toHaveBeenLastCalledWith('ws', expect.objectContaining({ cursor: 'old', sortDir: 'desc' }));
  act(() => result.current.sort[1]('number_asc'));
  expect(result.current.catalog.key).not.toBe(before);
  await waitFor(() => expect(result.current.catalog.page?.items[0]?.taskId).toBe('1'));
  expect(list).toHaveBeenLastCalledWith('ws', expect.objectContaining({
    cursor: undefined, sortBy: 'number', sortDir: 'asc', limit: 50,
  }));
  await act(async () => finish(page(Array.from({ length: 10 }, (_, i) => String(10 - i)), null, 60)));
  expect(result.current.catalog.page?.items.map(t => t.taskId)).toEqual(['1']);
});

it('普通列表仅看已结束时独立统计工作区未闭环缺陷，刷新后更新计数', async () => {
  list.mockResolvedValueOnce(page(['failed', 'open'])).mockResolvedValueOnce(page(['failed']));
  const ordinary = { page: page([]), complete: true, key: 'filtered', loadingMore: false };
  const { result } = renderHook(() => {
    const catalog = useTaskCatalog('ws', false, '列表', false);
    const defects = useWorkbenchDefects('ws', {
      ...catalog, catalog: ordinary, query: '普通', filters: { onlyPendingForMe: true }, scope: 'ended',
    }, 'runs', false);
    return { ...defects, reload: catalog.reloadTasks };
  });
  await waitFor(() => expect(result.current.openDefectCount).toBe(1));
  expect(result.current.defectItems).toBeUndefined();
  act(() => result.current.reload());
  await waitFor(() => expect(result.current.openDefectCount).toBe(0));
  expect(list.mock.calls).toEqual([
    ['ws', { scope: 'active', limit: 500 }], ['ws', { scope: 'active', limit: 500 }],
  ]);
});

it('从带筛选的工作区进入缺陷页，独立补页失败后可重试，排除已失败缺陷', async () => {
  list.mockResolvedValueOnce(page(['failed'], 'next', 2))
    .mockRejectedValueOnce(new Error('offline'))
    .mockResolvedValueOnce(page(['failed'], 'next', 2))
    .mockResolvedValueOnce(page(['open'], null, 2));
  const { result } = renderHook(() => {
    const catalog = useTaskCatalog('ws', false, '列表', false);
    return useWorkbenchDefects('ws', { ...catalog, query: '普通', filters: { onlyBlocked: true }, scope: 'ended' },
      'defects', false);
  });
  await waitFor(() => expect(result.current.defectsFailed).toBe(true));
  expect(result.current.defectItems).toBeUndefined();
  act(() => result.current.retryDefects());
  await waitFor(() => expect(result.current.openDefectCount).toBe(1));
  expect(result.current.defectItems?.map(t => t.taskId)).toEqual(['failed', 'open']);
  expect(list.mock.calls.map(([, params]) => params)).toEqual([
    { scope: 'all', limit: 500 }, { scope: 'all', limit: 500, cursor: 'next' },
    { scope: 'all', limit: 500 }, { scope: 'all', limit: 500, cursor: 'next' },
  ]);
});
