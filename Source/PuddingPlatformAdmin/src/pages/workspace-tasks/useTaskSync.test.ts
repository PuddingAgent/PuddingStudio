import { act, renderHook } from '@testing-library/react';
import { getTask } from '@/services/platform/api';
import { watchWorkbench } from './api';
import { useTaskSync } from './useTaskSync';

type TaskDto = import('./types').TaskDto;
type TaskEventWatchEvent = import('./types').TaskEventWatchEvent;

jest.mock('@/services/platform/api', () => ({ getTask: jest.fn() }));
jest.mock('./api', () => ({ watchWorkbench: jest.fn(async () => {}) }));

const cursorKey = 'pudding:taskWatchId:ws';
const time = '2026-12-27T00:00:00Z';

function task(taskId: string, version = 1): TaskDto {
  return {
    workspaceId: 'ws', taskId, title: taskId, version, status: 'Backlog', boardColumn: 'Backlog',
    allowedTransitions: [], priority: 'p1', executionWindow: 'inherit', taskType: 'general',
    workItemKind: 'task', requiredCapabilityIds: [], allowAgentFallback: true,
    autoDispatchEnabled: false, sortOrder: 0, createdAtUtc: time, updatedAtUtc: time,
  };
}

function event(taskId: string, sequence: number): TaskEventWatchEvent {
  return { workspaceId: 'ws', taskId, sequence, eventType: 'task.updated', createdAtUtc: time };
}

function mount() {
  const state = {
    catalog: { key: 'ws', page: undefined, loadingMore: false, complete: false },
    invalidate: jest.fn(),
    reloadTasks: jest.fn(),
  };
  const hook = renderHook(() => useTaskSync('ws', state));
  const [stream] = jest.mocked(watchWorkbench).mock.calls[0];
  return { ...hook, ...state, stream };
}

beforeEach(() => {
  jest.clearAllMocks();
  jest.useFakeTimers();
});

afterEach(() => {
  jest.useRealTimers();
  localStorage.removeItem(cursorKey);
});

it('切换任务复用工作区订阅，合并刷新且只更新当前详情', async () => {
  localStorage.setItem(cursorKey, '9007199254740993');
  const { result, stream, invalidate } = mount();
  expect(stream.afterId).toBe('9007199254740993');
  act(() => result.current.setSelectedTask(task('a')));
  act(() => stream.onEvent(event('a', 9), '9007199254740994'));
  act(() => result.current.setSelectedTask(task('b')));
  jest.mocked(getTask).mockResolvedValueOnce(task('b', 2));
  act(() => {
    stream.onEvent(event('b', 2), '9007199254740995');
    stream.onEvent(event('b', 1), '9007199254740996');
    stream.onCursor('9007199254740996');
  });
  expect(watchWorkbench).toHaveBeenCalledTimes(1);
  expect(localStorage.getItem(cursorKey)).toBe('9007199254740996');
  expect(result.current.selectedEvents.map(e => e.sequence)).toEqual([1, 2]);
  expect(invalidate).not.toHaveBeenCalled();
  await act(async () => { jest.advanceTimersByTime(500); });
  expect(invalidate).toHaveBeenCalledTimes(1);
  expect(getTask).toHaveBeenCalledTimes(1);
  expect(getTask).toHaveBeenCalledWith('ws', 'b');
  expect(result.current.selectedTask).toEqual(task('b', 2));
});

it('同卡刷新保留所点请求，切卡和普通打开不沿用旧提醒', async () => {
  const { result } = mount();
  const review = { kind: 'stage' as const, workspace: 'ws', version: 1, reason: '请审阅', sinceUtc: time,
    stageKey: 'plan', stageId: 's1', stageVersion: 5, round: 2, deliveryId: 'd2', evidenceRefs: ['e2'] };
  act(() => result.current.setSelectedTask(task('a'), review));
  const clearFirst = result.current.clearReview;
  jest.mocked(getTask).mockResolvedValueOnce(task('a', 2));
  await act(async () => result.current.refreshList());
  expect(result.current.selectedTask?.version).toBe(2);
  expect(result.current.review).toEqual(review);
  act(() => result.current.setSelectedTask(task('b')));
  expect(result.current.review).toBeUndefined();
  const newer = { ...review, version: 2, round: 3, deliveryId: 'd3' };
  act(() => result.current.setSelectedTask(task('a', 2), newer));
  act(clearFirst);
  expect(result.current.review).toEqual(newer);
  act(() => result.current.setSelectedTask(task('a', 2)));
  expect(result.current.review).toBeUndefined();
});

it('卸载时中止任务订阅并取消尚未触发的刷新', () => {
  const { stream, invalidate, unmount } = mount();
  act(() => stream.onEvent(event('a', 1), '1'));
  unmount();
  expect(stream.signal.aborted).toBe(true);
  act(() => { jest.advanceTimersByTime(500); });
  expect(invalidate).not.toHaveBeenCalled();
  expect(getTask).not.toHaveBeenCalled();
});

it('批量更新遇到冲突会重查，迟到的详情响应不能覆盖新选中的任务', async () => {
  const { result, reloadTasks } = mount();
  act(() => result.current.setSelectedTask(task('a')));
  let resolve!: (value: TaskDto) => void;
  jest.mocked(getTask).mockReturnValueOnce(new Promise(done => { resolve = done; }));
  act(() => result.current.afterBatchStatus([
    { taskId: 'a', succeeded: false, code: 'task.version_conflict' },
  ]));
  expect(reloadTasks).toHaveBeenCalledTimes(1);
  expect(result.current.dagRevision).toBe(1);
  expect(getTask).toHaveBeenCalledWith('ws', 'a');
  act(() => result.current.setSelectedTask(task('b')));
  await act(async () => { resolve(task('a', 2)); });
  expect(result.current.selectedTask).toEqual(task('b'));
});
