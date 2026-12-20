import { request } from '@umijs/max';
import * as React from 'react';
import {
  act,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { StudioProvider, TaskContent, useStudio } from './StudioContext';
import {
  archiveTask,
  deleteTask,
  listTasks,
  updateTask,
} from '@/services/platform/api';
import { listPipelineRuns } from '@/services/platform/pipelineApi';
import {
  ACTIVE_TASK_BUCKETS,
  ENDED_TASK_BUCKETS,
  TASK_LIST_PAGE_SIZE,
  createEmptySlice,
  fetchSlicePage,
  probeSliceCounts,
  removeTasksFromSlices,
  upsertTaskIntoSlices,
} from './taskListPagination';
import { BOARD_COLUMN_STATUSES } from '../../workspace-tasks/types';
type ListTasksParams = import('../../workspace-tasks/types').ListTasksParams;
type TaskDto = import('../../workspace-tasks/types').TaskDto;
type TaskPageDto = import('../../workspace-tasks/types').TaskPageDto;
type TaskStatusWire = import('../../workspace-tasks/types').TaskStatusWire;

jest.mock('@umijs/max', () => ({
  request: jest.fn(),
  useModel: () => ({ initialState: { currentUser: { userid: 'owner' } } }),
}));

jest.mock('@/services/platform/api', () => ({
  listTasks: jest.fn(),
  archiveTask: jest.fn(),
  deleteTask: jest.fn(),
  updateTask: jest.fn(),
  createTask: jest.fn(),
  closeTask: jest.fn(),
  reopenTask: jest.fn(),
}));

jest.mock('@/services/platform/pipelineApi', () => ({
  subscribePipelineRunStream: jest.fn(() => jest.fn()),
  listPipelineRuns: jest.fn(),
  approvePipelineNode: jest.fn(),
  cancelPipelineRun: jest.fn(),
  getPipelineRun: jest.fn(),
  rejectPipelineNode: jest.fn(),
  sendPipelineNodeMessage: jest.fn(),
  startPipelineRun: jest.fn(),
  listPipelineDefinitions: jest.fn(),
}));

function makeTask(
  id: string,
  status: TaskStatusWire,
  overrides: Partial<TaskDto> = {},
): TaskDto {
  const index = Number(id.replace(/\D/g, '')) || 0;
  return {
    taskId: id,
    workspaceId: 'ws',
    title: `任务-${id}`,
    status,
    boardColumn:
      status === 'Completed'
        ? 'Done'
        : status === 'Failed'
          ? 'Failed'
          : status === 'InProgress' || status === 'Blocked'
            ? 'InProgress'
            : status === 'Backlog'
              ? 'Backlog'
              : 'Todo',
    allowedTransitions: [],
    priority: 'p2',
    executionWindow: 'inherit',
    taskType: 'general',
    requiredCapabilityIds: [],
    allowAgentFallback: false,
    autoDispatchEnabled: false,
    sortOrder: index,
    version: 3,
    createdAtUtc: '2026-12-18T01:00:00Z',
    updatedAtUtc: new Date(
      Date.parse('2026-12-18T01:00:00Z') + index * 1000,
    ).toISOString(),
    ...overrides,
  };
}

/** 模拟后端 GET /api/workspaces/{ws}/tasks 的 status / boardColumn / cursor / limit / totalCount 契约。 */
function createMockTaskBackend(dataset: TaskDto[]) {
  return async (_workspaceId: string, params: ListTasksParams): Promise<TaskPageDto> => {
    let matched = dataset.slice();
    if (params.status) {
      matched = matched.filter((t) => t.status === params.status);
    }
    if (params.boardColumn) {
      const allowed = BOARD_COLUMN_STATUSES[params.boardColumn] || [];
      matched = matched.filter((t) => allowed.includes(t.status));
    }
    const totalCount = matched.length;
    let startIndex = 0;
    if (params.cursor) {
      const [, cursorId] = params.cursor.split('|');
      const idx = matched.findIndex((t) => t.taskId === cursorId);
      startIndex = idx >= 0 ? idx + 1 : matched.length;
    }
    const limit = params.limit ?? 100;
    const slice = matched.slice(startIndex, startIndex + limit);
    const hasMore = startIndex + slice.length < matched.length;
    const last = slice[slice.length - 1];
    return {
      items: slice,
      totalCount,
      nextCursor: hasMore && last ? `${last.sortOrder}|${last.taskId}` : null,
    };
  };
}

function Launcher() {
  const studio = useStudio();
  return (
    <button type="button" onClick={() => studio?.open('tasks')}>
      打开任务管理
    </button>
  );
}

function renderTasksStudio() {
  return render(
    <StudioProvider
      workspaceId="ws"
      sessionId="s1"
      loading={false}
      agents={[]}
      onCreateWorkspace={jest.fn()}
    >
      <Launcher />
      <TaskContent />
    </StudioProvider>,
  );
}

describe('taskListPagination 纯逻辑契约', () => {
  it('首页按 50 条限额跨桶分页，剩余桶仅用 limit:1 取精确 totalCount，加载更多跨桶无缝衔接', async () => {
    const dataset: TaskDto[] = [
      ...Array.from({ length: 65 }, (_, i) =>
        makeTask(`c${String(i + 1).padStart(3, '0')}`, 'Completed'),
      ),
      ...Array.from({ length: 12 }, (_, i) =>
        makeTask(`cl${String(i + 1).padStart(2, '0')}`, 'Closed'),
      ),
      makeTask('cn01', 'Cancelled'),
      ...Array.from({ length: 4 }, (_, i) =>
        makeTask(`ar${String(i + 1).padStart(2, '0')}`, 'Archived'),
      ),
    ];
    const calls: ListTasksParams[] = [];
    const backend = createMockTaskBackend(dataset);
    const fetcher = async (params: ListTasksParams) => {
      calls.push(params);
      return backend('ws', params);
    };

    const probed = await probeSliceCounts('ended', fetcher);
    expect(probed.totalCount).toBe(82);
    expect(probed.items).toHaveLength(0);
    expect(probed.loaded).toBe(false);
    expect(probed.hasMore).toBe(true);
    expect(calls).toHaveLength(ENDED_TASK_BUCKETS.length);
    expect(calls.every((c) => c.limit === 1)).toBe(true);

    calls.length = 0;
    const page1 = await fetchSlicePage('ended', probed, fetcher, {
      mode: 'reset',
      pageSize: TASK_LIST_PAGE_SIZE,
    });
    expect(page1.items).toHaveLength(50);
    expect(page1.totalCount).toBe(82);
    expect(page1.hasMore).toBe(true);
    expect(calls[0]).toEqual({
      status: 'Completed',
      limit: 50,
      cursor: undefined,
    });
    // 首页已满 50 条，其余 3 桶只需 limit:1 补齐 totalCount
    expect(calls.slice(1).map((c) => [c.status, c.limit])).toEqual([
      ['Closed', 1],
      ['Cancelled', 1],
      ['Archived', 1],
    ]);

    calls.length = 0;
    const page2 = await fetchSlicePage('ended', page1, fetcher, {
      mode: 'more',
      pageSize: TASK_LIST_PAGE_SIZE,
    });
    expect(page2.items).toHaveLength(82);
    expect(page2.totalCount).toBe(82);
    expect(page2.hasMore).toBe(false);
    expect(calls[0]).toEqual({
      status: 'Completed',
      limit: 50,
      cursor: '50|c050',
    });
    // Completed 剩 15 条后，自动按剩余预算 35 续拉 Closed / Cancelled / Archived
    expect(calls.slice(1).map((c) => [c.status, c.limit])).toEqual([
      ['Closed', 35],
      ['Cancelled', 23],
      ['Archived', 22],
    ]);
  });

  it('重复 cursor 抛错防死循环，upsert/remove 精确同步分片与 totalCount', async () => {
    const first = createEmptySlice('ended');
    const stuckFetcher = async (params: ListTasksParams): Promise<TaskPageDto> => {
      if (params.status === 'Completed') {
        return {
          items: [makeTask('c1', 'Completed')],
          nextCursor: 'dup-cursor',
          totalCount: 10,
        };
      }
      return { items: [], nextCursor: null, totalCount: 0 };
    };
    const p1 = await fetchSlicePage('ended', first, stuckFetcher, {
      mode: 'reset',
      pageSize: 1,
    });
    await expect(
      fetchSlicePage('ended', p1, stuckFetcher, { mode: 'more', pageSize: 1 }),
    ).rejects.toThrow('Duplicate cursor');

    const active = {
      ...createEmptySlice('active'),
      items: [makeTask('a1', 'Backlog')],
      totalCount: 1,
      loaded: true,
    };
    const ended = {
      ...createEmptySlice('ended'),
      items: [makeTask('e1', 'Completed'), makeTask('e2', 'Closed')],
      totalCount: 20,
      loaded: true,
    };
    // 归档已结束任务：原地更新且 totalCount 不变
    const afterArchive = upsertTaskIntoSlices(
      { active, ended },
      makeTask('e1', 'Archived', { version: 4 }),
    );
    expect(afterArchive.ended.totalCount).toBe(20);
    expect(afterArchive.ended.items[0].status).toBe('Archived');

    // 删除两条已结束任务：本地移除且 totalCount 精准减 2
    const afterDelete = removeTasksFromSlices(afterArchive, ['e1', 'e2']);
    expect(afterDelete.ended.items).toHaveLength(0);
    expect(afterDelete.ended.totalCount).toBe(18);
    expect(ACTIVE_TASK_BUCKETS).toHaveLength(4);
  });
});

describe('TaskTable 分页加载与已结束归档/删除', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    localStorage.clear();
    (request as jest.Mock).mockResolvedValue({ isComplete: true, items: [] });
    (listPipelineRuns as jest.Mock).mockResolvedValue([]);
    (updateTask as jest.Mock).mockResolvedValue(undefined);
  });

  it('按执行摘要展示 17 张卡，首选和未接手任务不计入进行中', async () => {
    const tasks = Array.from({ length: 17 }, (_, i) => makeTask('t' + i,
      i === 0 ? 'NeedsReview' : i < 4 ? 'Assigned' : 'Backlog', {
        preferredAgentId: '首选甲',
        executionView: {
          boardBucket: i === 0 ? 'Waiting' : i < 3 ? 'Running' : 'Ready',
          isComplete: true,
          hasWaitingRequest: i === 1,
          assignedPendingAgent: i === 3 ? '丁' : undefined,
          activeExecutions: i === 1 || i === 2
            ? [{ agentId: i === 1 ? '执行乙' : '执行丙', step: '节点' + i, startedAtUtc: '2026-12-20T12:30:00Z' }]
            : [],
        },
      }));
    (listTasks as jest.Mock).mockImplementation(createMockTaskBackend(tasks));
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByRole('button', { name: '任务看板 17' }));
    expect(screen.getAllByRole('heading', { level: 4 }).map((h) => h.textContent))
      .toEqual(['等待处理 1', '需要关注 0', '进行中 2', '待启动 14']);
    expect(screen.getByText('执行乙')).toBeTruthy();
    expect(screen.getByText('节点2')).toBeTruthy();
    expect(screen.getByText('已派给 丁 · 待接手')).toBeTruthy();
    expect(screen.queryByText('首选甲')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '列表 17' }));
    expect(screen.getByText('执行者')).toBeTruthy();
    expect(screen.getByText('执行丙')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '待我处理 0' }));
    expect(screen.getByText('当前无需你处理，查看任务看板')).toBeTruthy();
    expect(screen.queryByText('执行乙')).toBeNull();
  });

  it('收件箱失败不报假空，重试成功可从空态进看板', async () => {
    (listTasks as jest.Mock).mockImplementation(createMockTaskBackend([]));
    (request as jest.Mock).mockRejectedValueOnce(new Error('offline'));
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    await screen.findByText('待处理事项未能完整同步，请刷新核对。');
    expect(screen.queryByText('待我处理 0')).toBeNull();
    expect(screen.queryByText(/当前无需你处理/)).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
    fireEvent.click(await screen.findByText(/当前无需你处理/));
    await screen.findByRole('button', { name: '任务看板 0', pressed: true });
  });

  it('执行事实未查全时，列头不报确定的零', async () => {
    (listTasks as jest.Mock).mockImplementation(createMockTaskBackend([makeTask('t1', 'Assigned', {
      executionView: { boardBucket: 'Ready', isComplete: false, activeExecutions: [] },
    })]));
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByRole('button', { name: '任务看板 1' }));
    expect(screen.getByRole('heading', { name: '进行中 同步中' })).toBeTruthy();
    expect(screen.queryByText('暂无任务 · 查看列表')).toBeNull();
  });

  it('列表「当前」「已结束」分别分页 50/页，统计数用 totalCount，不一次性拉完 326 条已结束任务', async () => {
    const activeItems = Array.from({ length: 10 }, (_, i) =>
      makeTask(`act${i + 1}`, i < 2 ? 'InProgress' : 'Backlog', {
        title: `当前任务 ${i + 1}`,
      }),
    );
    const endedItems = [
      ...Array.from({ length: 120 }, (_, i) =>
        makeTask(`end${i + 1}`, 'Completed', { title: `已完成任务 ${i + 1}` }),
      ),
      ...Array.from({ length: 6 }, (_, i) =>
        makeTask(`cls${i + 1}`, 'Closed', { title: `已关闭任务 ${i + 1}` }),
      ),
    ];
    const dataset = [...activeItems, ...endedItems];
    (listTasks as jest.Mock).mockImplementation(createMockTaskBackend(dataset));

    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));

    // 顶部视图统计数直接来自服务端 totalCount：任务看板 10、列表 136
    await screen.findByRole('button', { name: '任务看板 10' });
    expect(screen.getByRole('button', { name: '列表 136' })).toBeTruthy();

    // 未切到「已结束」前，对已结束 status 的调用仅限 limit: 1 探针，未全量拉取
    const endedCallsBeforeSwitch = (listTasks as jest.Mock).mock.calls
      .map(([, params]: [string, ListTasksParams]) => params)
      .filter((p) =>
        ['Completed', 'Closed', 'Cancelled', 'Archived'].includes(p.status || ''),
      );
    expect(endedCallsBeforeSwitch.length).toBeGreaterThan(0);
    expect(endedCallsBeforeSwitch.every((p) => p.limit === 1)).toBe(true);
    expect(
      (listTasks as jest.Mock).mock.calls.some(
        ([, params]: [string, ListTasksParams]) =>
          !params.status && !params.boardColumn && params.limit === 300,
      ),
    ).toBe(false);

    // 切到「列表」，默认显示「当前 10」与「已结束 126」
    fireEvent.click(screen.getByRole('button', { name: '列表 136' }));
    expect(screen.getByRole('button', { name: '当前 10' })).toBeTruthy();
    expect(screen.getByRole('button', { name: '已结束 126' })).toBeTruthy();
    expect(screen.getByText('当前任务 1')).toBeTruthy();

    // 切到「已结束」：按 status 游标分页加载第 1 页（50 条）
    fireEvent.click(screen.getByRole('button', { name: '已结束 126' }));
    await screen.findByText('已完成任务 1');
    expect(screen.getByText('已完成任务 50')).toBeTruthy();
    expect(screen.queryByText('已完成任务 51')).toBeNull();
    expect(screen.getByText('已加载 50 / 126')).toBeTruthy();

    // 点击「加载更多」：拉取第 2 页（51-100）
    fireEvent.click(screen.getByRole('button', { name: '加载更多' }));
    await screen.findByText('已完成任务 100');
    expect(screen.queryByText('已完成任务 101')).toBeNull();
    expect(screen.getByText('已加载 100 / 126')).toBeTruthy();

    // 再次点击「加载更多」：拉完剩余 20 条 Completed + 6 条 Closed
    fireEvent.click(screen.getByRole('button', { name: '加载更多' }));
    await screen.findByText('已关闭任务 6');
    expect(screen.queryByRole('button', { name: '加载更多' })).toBeNull();
  });

  it('滚动触底时通过 IntersectionObserver 自动加载下一页，且不影响跨视图搜索全量命中', async () => {
    const activeItems = [makeTask('a1', 'Backlog', { title: '当前待规划' })];
    const endedItems = [
      ...Array.from({ length: 60 }, (_, i) =>
        makeTask(`e${i + 1}`, 'Completed', { title: `历史完成 ${i + 1}` }),
      ),
      makeTask('arc99', 'Archived', { title: '深层归档线索' }),
    ];
    (listTasks as jest.Mock).mockImplementation(
      createMockTaskBackend([...activeItems, ...endedItems]),
    );

    let observerCallback: IntersectionObserverCallback | null = null;
    const disconnect = jest.fn();
    const observe = jest.fn();
    const originalIO = global.IntersectionObserver;
    (global as unknown as { IntersectionObserver: unknown }).IntersectionObserver =
      jest.fn((cb: IntersectionObserverCallback) => {
        observerCallback = cb;
        return { observe, disconnect, unobserve: jest.fn() };
      });

    try {
      renderTasksStudio();
      fireEvent.click(screen.getByText('打开任务管理'));
      fireEvent.click(await screen.findByRole('button', { name: '列表 62' }));
      fireEvent.click(screen.getByRole('button', { name: '已结束 61' }));

      await screen.findByText('历史完成 50');
      expect(screen.queryByText('历史完成 51')).toBeNull();
      expect(observe).toHaveBeenCalled();

      // 模拟滚到底部哨兵相交，自动触发第 2 页加载
      await act(async () => {
        observerCallback?.(
          [{ isIntersecting: true } as IntersectionObserverEntry],
          {} as IntersectionObserver,
        );
      });
      await screen.findByText('历史完成 60');
      expect(screen.getByText('深层归档线索')).toBeTruthy();

      // 跨视图搜索仍能检索全部任务（含当前与已归档）
      fireEvent.change(screen.getByPlaceholderText('搜索全部任务，含已结束'), {
        target: { value: '当前待规划' },
      });
      await screen.findByText('当前待规划');
      expect(screen.queryByText('历史完成 1')).toBeNull();
    } finally {
      (global as unknown as { IntersectionObserver: unknown }).IntersectionObserver =
        originalIO;
    }
  });

  it('已结束任务行支持单行归档、单行删除（二次确认取消不发请求）及已归档禁用', async () => {
    const tDone = makeTask('t1', 'Completed', { title: '待归档任务', version: 5 });
    const tClosed = makeTask('t2', 'Closed', { title: '待删除任务', version: 2 });
    const tArchived = makeTask('t3', 'Archived', { title: '早已归档任务', version: 9 });
    (listTasks as jest.Mock).mockImplementation(
      createMockTaskBackend([tDone, tClosed, tArchived]),
    );
    (archiveTask as jest.Mock).mockResolvedValue({
      ...tDone,
      status: 'Archived',
      version: 6,
    });
    (deleteTask as jest.Mock).mockResolvedValue({ action: 'archived' });

    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByRole('button', { name: '列表 3' }));
    fireEvent.click(screen.getByRole('button', { name: '已结束 3' }));
    await screen.findByText('待归档任务');

    // 已归档任务的「归档」按钮应为禁用状态
    const archivedBtn = screen.getByRole('button', {
      name: '归档 早已归档任务',
    }) as HTMLButtonElement;
    expect(archivedBtn.disabled).toBe(true);

    // 单行归档 Completed 任务
    fireEvent.click(screen.getByRole('button', { name: '归档 待归档任务' }));
    await screen.findByText('任务「待归档任务」已归档');
    expect(archiveTask).toHaveBeenCalledWith('ws', 't1', { expectedVersion: 5 });
    expect(
      (
        screen.getByRole('button', {
          name: '归档 待归档任务',
        }) as HTMLButtonElement
      ).disabled,
    ).toBe(true);

    // 单行删除：弹出二次确认，点取消不发 deleteTask
    fireEvent.click(screen.getByRole('button', { name: '删除 待删除任务' }));
    const cancelModal = await screen.findByRole('dialog');
    expect(within(cancelModal).getByText('删除任务「待删除任务」？')).toBeTruthy();
    expect(deleteTask).not.toHaveBeenCalled();
    fireEvent.click(within(cancelModal).getByRole('button', { name: /取\s*消/ }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(deleteTask).not.toHaveBeenCalled();
    expect(screen.getByText('待删除任务')).toBeTruthy();

    // 再次点击删除并确认：调用 deleteTask，本地移除并同步递减 totalCount
    fireEvent.click(screen.getByRole('button', { name: '删除 待删除任务' }));
    const confirmModal = await screen.findByRole('dialog');
    fireEvent.click(within(confirmModal).getByRole('button', { name: '确认删除' }));
    await waitFor(() => expect(screen.queryByText('待删除任务')).toBeNull());
    expect(deleteTask).toHaveBeenCalledTimes(1);
    expect(deleteTask).toHaveBeenCalledWith('ws', 't2');
    expect(screen.getByRole('button', { name: '已结束 2' })).toBeTruthy();
    expect(screen.getByRole('button', { name: '列表 2' })).toBeTruthy();
  });

  it('已结束任务支持批量勾选归档（跳过已归档）与批量删除（二次确认 + 部分失败容错）', async () => {
    const t1 = makeTask('b1', 'Completed', { title: '批量任务A', version: 1 });
    const t2 = makeTask('b2', 'Closed', { title: '批量任务B', version: 2 });
    const t3 = makeTask('b3', 'Archived', { title: '批量任务C', version: 3 });
    (listTasks as jest.Mock).mockImplementation(
      createMockTaskBackend([t1, t2, t3]),
    );
    (archiveTask as jest.Mock).mockImplementation(async (_ws, id, body) => ({
      ...(id === 'b1' ? t1 : t2),
      status: 'Archived',
      version: body.expectedVersion + 1,
    }));
    (deleteTask as jest.Mock).mockImplementation(async (_ws, id) => {
      if (id === 'b2') throw new Error('network');
      return { action: 'archived' };
    });

    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByRole('button', { name: '列表 3' }));
    fireEvent.click(screen.getByRole('button', { name: '已结束 3' }));
    await screen.findByText('批量任务A');

    // 全选 3 条，批量归档仅对可归档的 b1、b2 调用 archiveTask（跳过已归档的 b3）
    fireEvent.click(screen.getByLabelText('全选已结束任务'));
    const batchBar = screen.getByRole('region', { name: '批量操作' });
    expect(within(batchBar).getByText('已选 3 项')).toBeTruthy();
    fireEvent.click(within(batchBar).getByRole('button', { name: /归档所选/ }));
    await screen.findByText('已归档 2 个任务');
    expect(archiveTask).toHaveBeenCalledTimes(2);
    expect(archiveTask).toHaveBeenCalledWith('ws', 'b1', { expectedVersion: 1 });
    expect(archiveTask).toHaveBeenCalledWith('ws', 'b2', { expectedVersion: 2 });

    // 重新全选 3 条执行批量删除：b1/b3 成功移除，b2 失败保留并给出明确提示
    fireEvent.click(screen.getByLabelText('全选已结束任务'));
    fireEvent.click(screen.getByRole('button', { name: /删除所选/ }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText('删除所选 3 个任务？')).toBeTruthy();
    fireEvent.click(within(dialog).getByRole('button', { name: '确认删除' }));

    await screen.findByText('2 个已删除，1 个失败');
    expect(deleteTask).toHaveBeenCalledTimes(3);
    expect(screen.queryByText('批量任务A')).toBeNull();
    expect(screen.queryByText('批量任务C')).toBeNull();
    expect(screen.getByText('批量任务B')).toBeTruthy();
    expect(screen.getByRole('button', { name: '已结束 1' })).toBeTruthy();
  });

  it('列表「当前」超过 50 条同样支持游标分页加载更多，且不显示已结束批量操作条', async () => {
    const activeItems = Array.from({ length: 62 }, (_, i) =>
      makeTask(`cur${String(i + 1).padStart(2, '0')}`, 'Backlog', {
        title: `待规划任务 ${i + 1}`,
      }),
    );
    const endedItems = [
      makeTask('done1', 'Completed', { title: '已完成单条' }),
    ];
    (listTasks as jest.Mock).mockImplementation(
      createMockTaskBackend([...activeItems, ...endedItems]),
    );

    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByRole('button', { name: '列表 63' }));

    expect(screen.getByRole('button', { name: '当前 62' })).toBeTruthy();
    expect(screen.getByRole('button', { name: '已结束 1' })).toBeTruthy();
    expect(screen.getByText('已加载 50 / 62')).toBeTruthy();
    expect(screen.queryByLabelText('全选已结束任务')).toBeNull();
    expect(screen.queryByText('待规划任务 62')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: '加载更多' }));
    await screen.findByText('待规划任务 62');
    expect(screen.queryByRole('button', { name: '加载更多' })).toBeNull();
  });
});
