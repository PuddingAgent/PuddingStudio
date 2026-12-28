import { App } from 'antd';
import { request } from '@umijs/max';
import { TaskContent } from './StudioWorkspace';
import * as React from 'react';
import {
  act,
  fireEvent,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { renderTaskView as render } from '../../../../tests/renderTaskView';
import { StudioProvider, useStudio } from './StudioContext';
import {
  archiveTask,
  deleteTask,
  listTaskCatalog,
  updateTask,
} from '@/services/platform/api';
import { listPipelineRuns } from '@/services/platform/pipelineApi';
import { fetchCatalog, verified } from './taskListPagination';
type TaskCatalogPage = import('../../workspace-tasks/types').TaskCatalogPage;
type TaskCatalogParams = import('../../workspace-tasks/types').TaskCatalogParams;
type TaskDto = import('../../workspace-tasks/types').TaskDto;
type TaskStatusWire = import('../../workspace-tasks/types').TaskStatusWire;

jest.mock('@umijs/max', () => ({
  request: jest.fn(),
  useModel: () => ({ initialState: { currentUser: { userid: 'owner' } } }),
}));

jest.mock('@/services/platform/taskWatch', () => ({ watchTasks: jest.fn(async () => {}) }));
jest.mock('../../workspace-tasks/TaskPipelineView', () => ({ TaskPipelineView: () => null }));
jest.mock('../../workspace-tasks/SchedulerDrawer', () => ({ SchedulerDrawer: () => null }));
jest.mock('../../workspace-tasks/WorkflowEventsHubView', () => ({ WorkflowEventsHubView: () => null }));
jest.mock('../../workspace-tasks/WorkflowLaunchDrawer', () => ({ WorkflowLaunchDrawer: () => null }));
jest.mock('@/components/pipeline/WorkflowStudioView', () => ({ WorkflowStudioView: () => null }));
jest.mock('@tanstack/react-virtual', () => ({
  useVirtualizer: ({ count }: { count: number }) => ({
    getTotalSize: () => count * 136,
    getVirtualItems: () => Array.from({ length: Math.min(4, count) }, (_, index) =>
      ({ index, key: index, start: index * 136 })),
  }),
}));
jest.mock('@/services/platform/api', () => ({
  getWorkspace: async () => ({ name: '工作区' }),
  listWorkspaceAgents: async () => [],
  listTaskCatalog: jest.fn(),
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
    workItemKind: 'task',
    requiredCapabilityIds: [],
    allowAgentFallback: false,
    autoDispatchEnabled: false,
    sortOrder: index,
    version: 3,
    createdAtUtc: '2026-12-18T01:00:00Z',
    updatedAtUtc: new Date(
      Date.parse('2026-12-18T01:00:00Z') + index * 1000,
    ).toISOString(),
    executionView: {
      isComplete: true,
      boardBucket: ['Archived', 'Cancelled', 'Closed', 'Completed'].includes(status) ? 'Ended' : 'Ready',
      activeExecutions: [],
    },
    ...overrides,
  };
}

function createMockTaskBackend(dataset: TaskDto[]) {
  return async (_workspaceId: string, params: TaskCatalogParams): Promise<TaskCatalogPage> => {
    const matched = dataset.filter(t =>
      (!params.q || t.title.includes(params.q)) &&
      (!params.priority || t.priority === params.priority) &&
      (!params.outcome || t.endOutcome === params.outcome));
    const count = (bucket: string) => matched.filter(t => t.executionView?.boardBucket === bucket).length;
    const ended = count('Ended');
    const items = matched.filter(t => params.scope === 'all' ||
      (t.executionView?.boardBucket === 'Ended') === (params.scope === 'ended'));
    const start = Number(params.cursor || 0);
    const end = start + params.limit;
    return {
      items: items.slice(start, end),
      nextCursor: items.length > end ? String(end) : null,
      counts: {
        active: matched.length - ended, ended, all: matched.length,
        board: { waiting: count('Waiting'), attention: count('Attention'), running: count('Running'), ready: count('Ready') },
      },
      isComplete: matched.every(t => t.executionView?.isComplete),
    };
  };
}

function Launcher() {
  const studio = useStudio();
  return (
    <>
      <button type="button" onClick={() => studio?.open('tasks')}>打开任务管理</button>
      <span data-testid="workspace-active">{studio?.workspaceActiveCount}</span>
      <span data-testid="filtered-all">{studio?.filteredCounts?.all}</span>
    </>
  );
}

function Pane() {
  const studio = useStudio()!;
  return <div key={studio.tabs.current.key} className="ps-task-pane"><TaskContent /></div>;
}

function renderTasksStudio() {
  return render(
    <App><StudioProvider
      workspaceId="ws"
      sessionId="s1"
      loading={false}
      agents={[]}
      onCreateWorkspace={jest.fn()}
    >
      <Launcher />
      <Pane />
    </StudioProvider></App>,
  );
}

describe('taskListPagination', () => {
  it('按全量计数校验分区，未查全或四列不守恒时不展示数字', async () => {
    const page = await createMockTaskBackend([makeTask('a1', 'Ready'), makeTask('a2', 'Closed')])(
      'ws', { scope: 'all', limit: 1 });
    expect(verified(page, 'all')).toBe(true);
    expect(verified({ ...page, nextCursor: null }, 'all')).toBe(false);
    expect(verified({ ...page, isComplete: false }, 'all')).toBe(false);
    page.counts.board.ready = 0;
    expect(verified(page, 'all')).toBe(false);
  });

  it('重复 cursor 抛错防死循环，刷新超过 500 条时保留浏览深度', async () => {
    const tasks = Array.from({ length: 580 }, (_, i) => makeTask('t' + i, 'Ready'));
    const params = { scope: 'active' as const };
    const backend = createMockTaskBackend(tasks);
    const previous = await backend('ws', { ...params, limit: 550 });
    (listTaskCatalog as jest.Mock).mockImplementation(backend);
    const refreshed = await fetchCatalog('ws', params, previous);
    expect(refreshed.items).toHaveLength(550);
    expect(refreshed.nextCursor).toBe('550');
    (listTaskCatalog as jest.Mock).mockResolvedValue(previous);
    await expect(fetchCatalog('ws', params, previous, true)).rejects.toThrow('Duplicate cursor');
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
    (listTaskCatalog as jest.Mock).mockImplementation(createMockTaskBackend(tasks));
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByText('状态看板 17'));
    expect(screen.getAllByRole('heading', { level: 4 }).map((h) => h.textContent))
      .toEqual(['等待处理 1', '需要关注 0', '进行中 2', '待派发或待接手 14']);
    expect(screen.getByText('执行乙')).toBeTruthy();
    expect(screen.getByText('节点2')).toBeTruthy();
    expect(screen.getByText('已派给 丁 · 待接手')).toBeTruthy();
    expect(screen.queryByText('首选甲')).toBeNull();
    fireEvent.click(screen.getByText('层级列表 17'));
    expect(screen.getAllByText('执行者').length).toBeGreaterThan(0);
    expect(screen.getByText('执行丙')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '待我确认 0' }));
    expect(await screen.findByText('当前无需你处理，查看任务看板')).toBeTruthy();
    expect(screen.getByText('执行乙')).toBeTruthy(); // Inbox floats above the list.
  });

  it('收件箱失败不报假空，重试成功可从空态进看板', async () => {
    (listTaskCatalog as jest.Mock).mockImplementation(createMockTaskBackend([]));
    (request as jest.Mock).mockRejectedValueOnce(new Error('offline'));
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByText(/待我确认 /));
    await screen.findByText('待处理事项未能完整同步，请刷新核对。');
    expect(screen.queryByText('待我确认 0')).toBeNull();
    expect(screen.queryByText(/当前无需你处理/)).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
    fireEvent.click(await screen.findByText(/当前无需你处理/));
    await screen.findByRole('radio', { name: '状态看板 0', checked: true });
  });

  it('执行事实未查全时，列头不报确定的零', async () => {
    (listTaskCatalog as jest.Mock).mockImplementation(createMockTaskBackend([makeTask('t1', 'Assigned', {
      executionView: { boardBucket: 'Ready', isComplete: false, activeExecutions: [] },
    })]));
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByText('状态看板 同步中'));
    await screen.findByRole('heading', { name: '进行中 同步中' });
    expect(screen.queryByText('暂无任务 · 查看列表')).toBeNull();
  });

  it('列表「当前」「已结束」分别分页 50/页，统计数用全量摘要，不一次性拉完 126 条已结束任务', async () => {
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
    (listTaskCatalog as jest.Mock).mockImplementation(createMockTaskBackend(dataset));

    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));

    // 顶部视图统计数直接来自服务端 totalCount：状态看板 10、层级列表 136
    await screen.findByText('状态看板 10');
    expect(screen.getByText('层级列表 136')).toBeTruthy();

    // 一次请求同时得到三个总数和当前页，未打开历史时不请求历史正文。
    expect(listTaskCatalog).toHaveBeenCalledTimes(1);
    expect(listTaskCatalog).toHaveBeenCalledWith('ws', expect.objectContaining({ scope: 'active', limit: 50 }));

    // 切到「列表」，默认显示「未结束 10」与「已结束 126」
    fireEvent.click(screen.getByText('层级列表 136'));
    expect(screen.getByText('未结束 10')).toBeTruthy();
    expect(screen.getByText('已结束 126')).toBeTruthy();
    expect(screen.getByText('全部 136')).toBeTruthy();
    expect(screen.getByText('当前任务 1')).toBeTruthy();

    // 切到「已结束」：按已结束范围游标分页加载第 1 页（50 条）
    fireEvent.click(screen.getByText('已结束 126'));
    await screen.findByText('已完成任务 1');
    expect(screen.getByText('已完成任务 50')).toBeTruthy();
    expect(screen.queryByText('已完成任务 51')).toBeNull();
    expect(screen.getByText('已加载 50 / 126')).toBeTruthy();

    // 点击「加载更多」：拉取第 2 页（51-100）
    fireEvent.click(screen.getByText('加载更多'));
    await screen.findByText('已完成任务 100');
    expect(screen.queryByText('已完成任务 101')).toBeNull();
    expect(screen.getByText('已加载 100 / 126')).toBeTruthy();

    // 再次点击「加载更多」：拉完剩余 20 条 Completed + 6 条 Closed
    fireEvent.click(screen.getByText('加载更多'));
    await screen.findByText('已关闭任务 6');
    expect(screen.queryByText('加载更多')).toBeNull();
  });

  it('滚动触底时通过 IntersectionObserver 自动加载下一页，且不影响跨视图搜索全量命中', async () => {
    const activeItems = [makeTask('a1', 'Backlog', { title: '当前待规划' })];
    const endedItems = [
      ...Array.from({ length: 60 }, (_, i) =>
        makeTask(`e${i + 1}`, 'Completed', { title: `历史完成 ${i + 1}` }),
      ),
      makeTask('arc99', 'Archived', { title: '深层归档线索' }),
    ];
    (listTaskCatalog as jest.Mock).mockImplementation(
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
      fireEvent.click(await screen.findByText('层级列表 62'));
      fireEvent.click(screen.getByText('已结束 61'));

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
      fireEvent.change(screen.getByLabelText('按标题、编号、执行者或结果搜索'), {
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
    const data = [tDone, tClosed, tArchived];
    (listTaskCatalog as jest.Mock).mockImplementation(createMockTaskBackend(data));
    (archiveTask as jest.Mock).mockImplementation(async () => {
      data[0] = { ...tDone, status: 'Archived', version: 6 };
      return data[0];
    });
    (deleteTask as jest.Mock).mockImplementation(async () => {
      data.splice(1, 1);
      return { action: 'deleted' };
    });

    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByText('层级列表 3'));
    fireEvent.click(screen.getByText('已结束 3'));
    await screen.findByText('待归档任务');

    // 已归档任务的「归档」按钮应为禁用状态
    const archivedBtn = screen.getByRole('button', {
      name: '归档 早已归档任务',
    }) as HTMLButtonElement;
    expect(archivedBtn.disabled).toBe(true);

    // 单行归档 Completed 任务
    fireEvent.click(screen.getByRole('button', { name: '归档 待归档任务' }));
    await screen.findByText('已更新 1 张单据');
    expect(archiveTask).toHaveBeenCalledWith('ws', 't1', { expectedVersion: 5 });
    await waitFor(() => expect((screen.getByRole('button', {
      name: '归档 待归档任务',
    }) as HTMLButtonElement).disabled).toBe(true));

    // 单行删除：弹出二次确认，点取消不发 deleteTask
    fireEvent.click(screen.getByRole('button', { name: '删除 待删除任务' }));
    const cancelModal = await screen.findByRole('dialog');
    expect(cancelModal.textContent).toContain('删除任务「待删除任务」？');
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
    expect(screen.getByText('已结束 2')).toBeTruthy();
    expect(screen.getByText('层级列表 2')).toBeTruthy();
  });

  it('已结束任务支持批量勾选归档（跳过已归档）与批量删除（二次确认 + 部分失败容错）', async () => {
    const t1 = makeTask('b1', 'Completed', { title: '批量任务A', version: 1 });
    const t2 = makeTask('b2', 'Closed', { title: '批量任务B', version: 2 });
    const t3 = makeTask('b3', 'Archived', { title: '批量任务C', version: 3 });
    const data = [t1, t2, t3];
    (listTaskCatalog as jest.Mock).mockImplementation(createMockTaskBackend(data));
    (archiveTask as jest.Mock).mockImplementation(async (_ws, id, body) => {
      const task = data.find(t => t.taskId === id)!;
      task.status = 'Archived';
      task.version = body.expectedVersion + 1;
      return task;
    });
    (deleteTask as jest.Mock).mockImplementation(async (_ws, id) => {
      if (id === 'b2') throw new Error('network');
      data.splice(data.findIndex(t => t.taskId === id), 1);
      return { action: 'deleted' };
    });

    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByText('层级列表 3'));
    fireEvent.click(screen.getByText('已结束 3'));
    await screen.findByText('批量任务A');

    // 全选 3 条，批量归档仅对可归档的 b1、b2 调用 archiveTask（跳过已归档的 b3）
    fireEvent.click(screen.getByText(/全选匹配项/));
    await screen.findByText('已选 3 项');
    fireEvent.click(screen.getByRole('button', { name: /^归\s*档$/ }));
    const archive = await screen.findByRole('dialog');
    fireEvent.click(within(archive).getByRole('button', { name: /^归\s*档$/ }));
    await screen.findAllByText('已更新 2 张，1 张未更新');
    fireEvent.click(screen.getByText('知道了'));
    expect(archiveTask).toHaveBeenCalledTimes(2);
    expect(archiveTask).toHaveBeenCalledWith('ws', 'b1', { expectedVersion: 1 });
    expect(archiveTask).toHaveBeenCalledWith('ws', 'b2', { expectedVersion: 2 });

    // 重新全选 3 条执行批量删除：b1/b3 成功移除，b2 失败保留并给出明确提示
    fireEvent.click(screen.getByText(/全选匹配项/));
    await screen.findByText('已选 3 项');
    fireEvent.click(screen.getByText('移除所选'));
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('移除所选 3 个任务？');
    fireEvent.click(within(dialog).getByRole('button', { name: /移\s*除/ }));

    await screen.findByText('2 个已移除，1 个失败');
    expect(deleteTask).toHaveBeenCalledTimes(3);
    await waitFor(() => expect(screen.queryByText('批量任务A')).toBeNull());
    expect(screen.queryByText('批量任务C')).toBeNull();
    expect(screen.getByText('批量任务B')).toBeTruthy();
    expect(screen.getByText('已结束 1')).toBeTruthy();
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
    (listTaskCatalog as jest.Mock).mockImplementation(
      createMockTaskBackend([...activeItems, ...endedItems]),
    );

    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByText('层级列表 63'));

    expect(screen.getByText('未结束 62')).toBeTruthy();
    expect(screen.getByText('已结束 1')).toBeTruthy();
    expect(screen.getByText('已加载 50 / 62')).toBeTruthy();
    expect(screen.queryByLabelText('全选已结束任务')).toBeNull();
    expect(screen.queryByText('待规划任务 62')).toBeNull();

    fireEvent.click(screen.getByText('加载更多'));
    await screen.findByText('待规划任务 62');
    expect(screen.queryByText('加载更多')).toBeNull();
  });
  it('服务端将有历史的删除转为归档时保留原结论，不递减已结束数量', async () => {
    const data = [makeTask('history', 'Closed', { endOutcome: '已关闭' })];
    (listTaskCatalog as jest.Mock).mockImplementation(createMockTaskBackend(data));
    (deleteTask as jest.Mock).mockImplementation(async () => {
      data[0] = { ...data[0], status: 'Archived', version: 4 };
      return { action: 'archived', task: data[0] };
    });
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByText('层级列表 1'));
    fireEvent.click(screen.getByText('已结束 1'));
    const historyRow = (await screen.findByText('任务-history')).closest('tr')!;
    fireEvent.click(within(historyRow).getByRole('button', { name: '删除 任务-history' }));
    fireEvent.click(await screen.findByRole('button', { name: '确认删除' }));
    await screen.findByText('已归档 · 已关闭');
    expect(screen.getByText('已结束 1')).toBeTruthy();
    expect(screen.getByText(/已归档并保留/)).toBeTruthy();
  });

  it.each(['层级列表 1', '平铺表格'])('看板搜索只命中已结束任务，切到%s后保留全部范围，空态可直达已结束', async view => {
    const tasks = [
      makeTask('current', 'Ready'), makeTask('current2', 'Ready'),
      makeTask('history', 'Completed', { title: 'UX1228 已完成' }),
    ];
    (listTaskCatalog as jest.Mock).mockImplementation(createMockTaskBackend(tasks));
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.click(await screen.findByText('状态看板 2'));
    expect(screen.getByText('依赖关系图')).toBeTruthy();
    fireEvent.change(screen.getByLabelText(/按标题/), { target: { value: ' UX1228 ' } });
    await screen.findByText('UX1228 已完成');
    fireEvent.click(screen.getByText('状态看板 0'));
    await screen.findByText('共命中 1 条（未结束 0 / 已结束 1）');
    fireEvent.click(screen.getByText(view));
    await screen.findByText('UX1228 已完成');
    expect(localStorage.getItem('pudding.taskView.ws')).toBe(view === '平铺表格' ? '表格' : '列表');
    // Ant 在测试环境给各组单选项分配相同的 test-id，按实际高亮及目录请求核对。
    expect(screen.getByText('全部 1').closest('.ant-segmented-item-selected')).toBeTruthy();
    expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', expect.objectContaining({ scope: 'all', q: 'UX1228' }));
    expect(screen.getByTestId('workspace-active').textContent).toBe('2');
    expect(screen.getByTestId('filtered-all').textContent).toBe('1');
    fireEvent.click(screen.getByText('未结束 0'));
    fireEvent.click(await screen.findByRole('button', { name: '查看已结束 1 条' }, { timeout: 4000 }));
    await screen.findByText('UX1228 已完成');
    expect(screen.getByText('已结束 1').closest('.ant-segmented-item-selected')).toBeTruthy();
    expect(screen.getByTestId('workspace-active').textContent).toBe('2');
    expect(listTaskCatalog).toHaveBeenCalledWith('ws', expect.objectContaining({ q: 'UX1228', scope: 'ended' }));
  }, 15000);

  it('打开任务页前显示未结束总数，切换工作区后忽略旧请求', async () => {
    const oldPage = await createMockTaskBackend([makeTask('old', 'Ready')])(
      'old', { scope: 'active', limit: 1 },
    );
    let finish!: (page: TaskCatalogPage) => void;
    (listTaskCatalog as jest.Mock)
      .mockImplementationOnce(() => new Promise<TaskCatalogPage>(resolve => { finish = resolve; }))
      .mockImplementation(createMockTaskBackend([makeTask('new', 'Closed')]));
    const chat = (workspaceId: string) => (
      <StudioProvider workspaceId={workspaceId} sessionId="s1" loading={false}
        agents={[]} onCreateWorkspace={jest.fn()}>
        <Launcher />
      </StudioProvider>
    );
    const view = render(chat('old'));
    await waitFor(() => expect(listTaskCatalog).toHaveBeenCalledWith('old', { scope: 'active', limit: 1 }));
    view.rerender(chat('new'));
    await waitFor(() => expect(screen.getByTestId('workspace-active').textContent).toBe('0'));
    await act(async () => finish(oldPage));
    expect(screen.getByTestId('workspace-active').textContent).toBe('0');
  });

  it('筛选时任务刷新独立核对未结束总数，搜索结果保持原有条件', async () => {
    const tasks = [makeTask('a', 'Ready'), makeTask('b', 'Ready')];
    (listTaskCatalog as jest.Mock).mockImplementation(createMockTaskBackend(tasks));
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    await screen.findByText('层级列表 2');
    fireEvent.change(screen.getByLabelText(/按标题/), { target: { value: '任务-a' } });
    await screen.findByText('共命中 1 条（未结束 1 / 已结束 0）');
    expect(screen.getByTestId('workspace-active').textContent).toBe('2');
    tasks.push(makeTask('c', 'Ready'));
    fireEvent.click(screen.getByText('刷新'));
    await waitFor(() => expect(screen.getByTestId('workspace-active').textContent).toBe('3'));
    expect(listTaskCatalog).toHaveBeenCalledWith('ws', { scope: 'active', limit: 1 });
    expect(screen.getByTestId('filtered-all').textContent).toBe('1');
  });

  it('同一搜索条件下，看板四列按全量统计，与当前及全部一致', async () => {
    const dataset = [
      ...Array.from({ length: 55 }, (_, i) => makeTask('hit' + i, 'Ready')),
      makeTask('hit-w', 'NeedsReview', {
        executionView: { boardBucket: 'Waiting', isComplete: true, activeExecutions: [] },
      }),
      makeTask('hit-end', 'Archived', { endOutcome: '验收通过' }),
      makeTask('outside', 'Ready'),
    ];
    (listTaskCatalog as jest.Mock).mockImplementation(createMockTaskBackend(dataset));
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    await screen.findByText('层级列表 58');
    fireEvent.change(screen.getByLabelText('按标题、编号、执行者或结果搜索'), { target: { value: 'hit' } });
    await screen.findByText('共命中 57 条（未结束 56 / 已结束 1）');
    expect(screen.getByText('全部 57').closest('.ant-segmented-item')?.classList.contains('ant-segmented-item-selected')).toBe(true);
    expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', expect.objectContaining({ scope: 'all', q: 'hit', limit: 50 }));
    expect(screen.getByText('已加载 50 / 57')).toBeTruthy();
    fireEvent.click(screen.getByText('状态看板 56'));
    await screen.findByText('共命中 57 条（未结束 56 / 已结束 1）');
    expect(screen.getAllByRole('heading', { level: 4 }).map(h => h.textContent))
      .toEqual(['等待处理 1', '需要关注 0', '进行中 0', '待派发或待接手 55']);
    expect(screen.queryByText('任务-hit-w')).toBeNull();
    fireEvent.click(screen.getByText('层级列表 57'));
    expect((await screen.findByText('全部 57')).closest('.ant-segmented-item')?.classList.contains('ant-segmented-item-selected')).toBe(true);
    expect(screen.getByText('已结束 1')).toBeTruthy();
    fireEvent.click(screen.getByText('已结束 1'));
    await screen.findByText('已归档 · 验收通过');
    fireEvent.click(screen.getByText('清除筛选'));
    await screen.findByText('全部 58');
  });

  it('详情返回保留全部范围、搜索词、第二页与实际滚动容器位置', async () => {
    const data = Array.from({ length: 65 }, (_, i) => makeTask('item' + i, 'Closed'));
    (listTaskCatalog as jest.Mock).mockImplementation(createMockTaskBackend(data));
    (request as jest.Mock).mockImplementation(async (url: string) =>
      url.endsWith('/history') ? { events: [], assignments: [] } : { isComplete: true, items: [] });
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.change(await screen.findByLabelText('按标题、编号、执行者或结果搜索'), { target: { value: 'item' } });
    fireEvent.click(await screen.findByText('加载更多'));
    const target = await screen.findByText('任务-item62');
    const pane = screen.getByTestId('tasks-table-scroll-host');
    pane.scrollTop = 1740;
    fireEvent.click(screen.getByLabelText('在标签页打开 ' + target.textContent));
    await screen.findByRole('region', { name: '任务概述' });
    fireEvent.click(screen.getByText('打开任务管理'));
    await screen.findByText('任务-item62');
    const restored = screen.getByTestId('tasks-table-scroll-host');
    expect(restored).not.toBe(pane);
    expect(restored.scrollTop).toBe(1740);
    expect(screen.getByDisplayValue('item')).toBeTruthy();
    expect(screen.getByText('全部 65').closest('.ant-segmented-item')?.classList.contains('ant-segmented-item-selected')).toBe(true);
    await waitFor(() => expect(listTaskCatalog).toHaveBeenLastCalledWith('ws',
      expect.objectContaining({ q: 'item', scope: 'all', limit: 65 })));
    expect(screen.getByText('任务-item62')).toBeTruthy();
  });

  it('空命中且执行信息不完整时显示同步中，重试后才报告零条', async () => {
    const empty = await createMockTaskBackend([])('ws', { scope: 'all', limit: 50 });
    (listTaskCatalog as jest.Mock).mockResolvedValue({ ...empty, isComplete: false });
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    fireEvent.change(await screen.findByLabelText('按标题、编号、执行者或结果搜索'), { target: { value: '小林' } });
    await screen.findByText('部分任务的执行进度暂时不可用');
    for (const label of ['未结束', '已结束', '全部', '状态看板', '层级列表']) {
      expect(screen.getByText(label + ' 同步中')).toBeTruthy();
    }
    expect(screen.queryByText(/没有匹配项/)).toBeNull();
    (listTaskCatalog as jest.Mock).mockResolvedValue(empty);
    fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
    await screen.findByText('共命中 0 条（未结束 0 / 已结束 0）');
  });

  it('后发查询先完成时，迟到的结果不能覆盖新范围或计数', async () => {
    let finish: (value: TaskCatalogPage) => void = () => {};
    const slow = new Promise<TaskCatalogPage>(resolve => { finish = resolve; });
    const backend = createMockTaskBackend([makeTask('old', 'Closed'), makeTask('new', 'Ready')]);
    (listTaskCatalog as jest.Mock).mockImplementation((ws, p) => p.q === 'old' ? slow : backend(ws, p));
    renderTasksStudio();
    fireEvent.click(screen.getByText('打开任务管理'));
    const box = await screen.findByLabelText('按标题、编号、执行者或结果搜索');
    fireEvent.change(box, { target: { value: 'old' } });
    await waitFor(() => expect(listTaskCatalog).toHaveBeenCalledWith('ws', expect.objectContaining({ q: 'old' })));
    fireEvent.change(box, { target: { value: 'new' } });
    await screen.findByText('任务-new');
    await act(async () => finish(await backend('ws', { scope: 'all', q: 'old', limit: 50 })));
    expect(screen.queryByText('任务-old')).toBeNull();
    expect(screen.getByText('未结束 1')).toBeTruthy();
    expect(screen.getByText('已结束 0')).toBeTruthy();
  });
});
