import { TaskContent } from '../chat/studio/StudioWorkspace';
import * as React from 'react';
import { App } from 'antd';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { renderTaskView as render } from '../../../tests/renderTaskView';
import { taskPanelProps } from '@/utils/taskNavigation';
import { request } from '@umijs/max';
import { getTask, listTaskCatalog, listTasks } from '@/services/platform/api';
import { listPipelineRuns } from '@/services/platform/pipelineApi';
import { StudioProvider, useStudio } from '../chat/studio/StudioContext';
import { getAgentActivity, getTaskConflicts } from '@/services/platform/taskResourcesApi';
import { WorkspaceTasksPanel, AssignmentModal } from './index';
import { watchTasks } from '@/services/platform/taskWatch';
type TaskCatalogParams = import('./types').TaskCatalogParams;
type TaskDto = import('./types').TaskDto;

jest.mock('@/services/platform/taskResourcesApi', () => ({ getTaskConflicts: jest.fn().mockResolvedValue([]), getAgentActivity: jest.fn() }));
jest.mock('@umijs/max', () => ({
  request: jest.fn(),
  useModel: () => ({ initialState: { currentUser: { userid: 'owner' } } }),
}));
jest.mock('@/services/platform/api', () => ({
  getWorkspace: async () => ({ name: '工作区', currentUserRole: 'developer' }),
  listWorkspaceAgents: async () => [{ agentId: 'agent-a', displayName: '首选甲' }],
  listTaskCatalog: jest.fn(),
  listTasks: jest.fn(),
  getTask: jest.fn(),
}));
jest.mock('@/services/platform/pipelineApi', () => ({
  listPipelineRuns: jest.fn(),
  subscribePipelineRunStream: jest.fn(() => jest.fn()),
}));
jest.mock('@/services/platform/taskWatch', () => ({ watchTasks: jest.fn(async () => {}) }));
jest.mock('./TaskDagView', () => ({ __esModule: true, default: ({ parent }: { parent?: string }) =>
  <div>流程图范围 · {parent ?? '全景'}</div> }));
jest.mock('./TaskPipelineView', () => ({ TaskPipelineView: () => null }));
jest.mock('./SchedulerDrawer', () => ({ SchedulerDrawer: () => null }));
jest.mock('./WorkflowLaunchDrawer', () => ({ WorkflowLaunchDrawer: () => null }));
jest.mock('./WorkflowEventsHubView', () => ({ WorkflowEventsHubView: () => null }));
jest.mock('@/components/pipeline/WorkflowStudioView', () => ({ WorkflowStudioView: () => null }));
jest.mock('./TaskEditorDrawer', () => ({ TaskEditorDrawer: () => null }));
// jsdom has no layout. Render visible rows without mocking either task view.
jest.mock('@tanstack/react-virtual', () => ({
  useVirtualizer: ({ count }: { count: number }) => ({
    getTotalSize: () => count * 136,
    getVirtualItems: () => Array.from({ length: Math.min(4, count) }, (_, index) =>
      ({ index, key: index, start: index * 136 })),
  }),
}));

function Launcher() {
  const studio = useStudio()!;
  return <><button type="button" onClick={() => studio.open('tasks')}>打开任务</button><TaskContent /></>;
}

function open(entry: 'Studio' | '工作区') {
  if (entry === '工作区') return render(<App><WorkspaceTasksPanel workspaceId="ws" /></App>);
  const view = render(
    <StudioProvider workspaceId="ws" sessionId="s1" loading={false} agents={[]} onCreateWorkspace={jest.fn()}>
      <Launcher />
    </StudioProvider>,
  );
  fireEvent.click(screen.getByText('打开任务'));
  return view;
}

const time = '2026-12-20T12:30:00Z';
function card(id: string, bucket: NonNullable<TaskDto['executionView']>['boardBucket']): TaskDto {
  return {
    taskId: id, title: '周报-' + id, workspaceId: 'ws',
    // Deliberately disagree with execution facts, including a running assignment.
    status: bucket === 'Ended' ? 'Archived' : 'Backlog', boardColumn: 'Backlog',
    endOutcome: bucket === 'Ended' ? '验收通过' : undefined,
    preferredAgentId: '首选甲', allowedTransitions: [], priority: 'p1', executionWindow: 'inherit',
    taskType: 'general', workItemKind: 'task', requiredCapabilityIds: [], allowAgentFallback: true,
    autoDispatchEnabled: false, sortOrder: 0, version: 1, createdAtUtc: time, updatedAtUtc: time,
    executionView: {
      boardBucket: bucket, isComplete: true,
      activeExecutions: bucket === 'Running' ? [{ agentId: '执行乙', step: '核对数字', startedAtUtc: time }] : [],
      assignedPendingAgent: id === '预留' ? '同伴丙' : undefined,
    },
  };
}

const active = [
  card('预留', 'Ready'), card('执行', 'Running'), card('审批', 'Waiting'),
  ...Array.from({ length: 47 }, (_, i) => card(String(i), 'Ready')),
  card('超出首屏', 'Attention'),
];
const ended = card('历史', 'Ended');
const counts = { active: 51, ended: 1, all: 52, board: { waiting: 1, attention: 1, running: 1, ready: 48 } };

beforeEach(() => {
  jest.clearAllMocks();
  localStorage.clear();
  (request as jest.Mock).mockResolvedValue({ isComplete: true, items: [] });
  (listPipelineRuns as jest.Mock).mockResolvedValue([{
    workspaceId: 'ws', taskId: '审批', runId: 'run', title: '自动检查', createdAtUtc: time,
    updatedAtUtc: time, status: 'awaitingStartApproval', nodes: [{ title: '等待复核', status: 'awaitingStartApproval' }],
  }]);
  (listTaskCatalog as jest.Mock).mockImplementation(async (_: string, params: TaskCatalogParams) => {
    if (params.boardBucket) {
      const bucket = params.boardBucket;
      const items = active.filter(t => t.executionView?.boardBucket.toLowerCase() === bucket);
      return {
        items, isComplete: true, nextCursor: null,
        counts: { active: items.length, all: items.length, ended: 0,
          board: { waiting: 0, attention: 0, running: 0, ready: 0, [bucket]: items.length } },
      };
    }
    const all = params.scope === 'ended' ? [ended] : params.scope === 'all' ? [...active, ended] : active;
    const start = params.cursor ? 50 : 0;
    return {
      items: all.slice(start, start + params.limit), counts, isComplete: true,
      nextCursor: all.length > start + params.limit ? '50|last' : null,
    };
  });
});

it.each(['pending', 'running', 'unknown'])('全屏任务工作台按入口 %s 初始化筛选', async entry => {
  const props = taskPanelProps(undefined, '?workspace=team%2Fa', { taskEntry: entry });
  render(<App><WorkspaceTasksPanel standalone {...props} /></App>);
  await screen.findByText('任务与工作流');
  await waitFor(() => expect(listTaskCatalog).toHaveBeenCalled());
  const [workspace, params] = (listTaskCatalog as jest.Mock).mock.calls[0];
  expect(workspace).toBe('team/a');
  expect(params.scope).toBe('active');
  expect(params.onlyPendingForMe).toBe(entry === 'pending' ? true : undefined);
  expect(params.boardBucket).toBe(entry === 'running' ? 'running' : undefined);
  if (entry === 'running') {
    await screen.findByText('周报-执行');
    expect(screen.queryByText('周报-审批')).toBeNull();
  }
});

it('从工作区详情进入全屏看板直接显示四列，普通链接仍打开列表', async () => {
  const props = taskPanelProps(undefined, '?workspace=team%2Fa', { taskEntry: 'board' });
  const view = render(<App><WorkspaceTasksPanel standalone {...props} /></App>);
  await screen.findByText('周报-执行');
  expect(headers()).toHaveLength(4);
  expect(listTaskCatalog).toHaveBeenCalledWith('team/a', expect.objectContaining({ scope: 'active' }));
  view.rerender(<App><WorkspaceTasksPanel standalone {...taskPanelProps('ws', '', null)} /></App>);
  await screen.findByText('周报-执行');
  expect(screen.queryByTestId('task-board')).toBeNull();
});

it('列表和表格展开子任务，展示波次、等待与断链，看板可聚焦并记住流程图偏好', async () => {
  const parent = card('主', 'Ready'), child = { ...card('子', 'Ready'), parentTaskId: '主' };
  const rows = [parent, child];
  (listTaskCatalog as jest.Mock).mockResolvedValue({
    items: rows, nextCursor: null, isComplete: true, counts: { all: 2, active: 2, ended: 0,
      board: { ready: 2, running: 0, waiting: 0, attention: 0 } },
  });
  const graph = { nodes: [
    { ...parent, isContainer: true, waveIndex: 0, predecessorIds: [], successorIds: ['子'],
      waitingOnTaskIds: [], brokenByTaskIds: [] as string[] },
    { ...child, waveIndex: 2, parallelGroup: '移动端', predecessorIds: ['前'], successorIds: ['后'],
      waitingOnTaskIds: ['前'], brokenByTaskIds: [] as string[] },
    { ...card('前', 'Ready'), displayKey: '#480_02', waveIndex: 1, predecessorIds: [], successorIds: ['子'],
      waitingOnTaskIds: [], brokenByTaskIds: [] as string[] },
  ] };
  (request as jest.Mock).mockImplementation(async (path: string) => path.endsWith('/dag')
    ? { ...graph, nodes: graph.nodes.slice() } : { items: [] });
  const view = open('工作区');
  for (const mode of ['层级列表 2', '平铺表格']) {
    fireEvent.click(await screen.findByText(mode));
    const row = (await screen.findByText('周报-主')).closest('tr')!;
    expect(screen.queryByText('周报-子')).toBeNull();
    fireEvent.click(row.querySelector('.ant-table-row-expand-icon')!);
    await screen.findByText('周报-子');
    // 展开子任务行默认直接展示前置依赖编号胶囊，噪音列（波次/依赖状态/并行组）默认隐藏
    expect(await screen.findByText('等待 #480_02')).toBeTruthy();
    expect(screen.getByText('查看子任务 DAG')).toBeTruthy();
    if (mode === '层级列表 2') {
      expect(screen.queryByText('W2')).toBeNull();
      expect(screen.queryByText('移动端')).toBeNull();
      // 在「自定义列」可按需勾回波次、依赖状态、并行组
      fireEvent.click(screen.getByRole('button', { name: '自定义列' }));
      fireEvent.click(await screen.findByRole('checkbox', { name: '波次' }));
      fireEvent.click(screen.getByRole('checkbox', { name: '依赖状态' }));
      fireEvent.click(screen.getByRole('checkbox', { name: '并行组' }));
    }
    expect(await screen.findByText('W2')).toBeTruthy();
    expect(screen.getByText('等 1 项前置')).toBeTruthy();
    expect(screen.getByText('移动端')).toBeTruthy();
  }
  fireEvent.click(screen.getByText('状态看板 2'));
  expect(await screen.findByText('子任务 0/1')).toBeTruthy();
  fireEvent.click(screen.getByText('平铺全部'));
  expect(await screen.findByText('←1 前置 · →1 后续')).toBeTruthy();
  graph.nodes[1] = { ...graph.nodes[1], brokenByTaskIds: ['前'] };
  act(() => (watchTasks as jest.Mock).mock.calls[0][0].onEvent({
    taskId: '', sequence: 0, eventType: 'task.dag.frontier_changed',
  }, '8'));
  expect(await screen.findByText('前置断链', {}, { timeout: 3000 })).toBeTruthy();
  fireEvent.click(screen.getByText('查看子任务 DAG'));
  expect(await screen.findByText('流程图范围 · 主')).toBeTruthy();
  view.unmount();
  open('工作区');
  expect(await screen.findByText('流程图范围 · 全景')).toBeTruthy();
}, 15000);

it('旧版工作流跳转后直接打开编排器，可返回任务列表', async () => {
  const props = taskPanelProps('ws', '', { taskEntry: 'studio' });
  render(<App><WorkspaceTasksPanel standalone {...props} /></App>);
  await screen.findByText('工作流编排器');
  fireEvent.click(screen.getByText('返回任务'));
  expect(screen.getByText('任务与工作流')).toBeTruthy();
});

const headers = () => screen.getAllByRole('heading', { level: 4 }).map(h => h.textContent);
const changeSearch = (value: string) => fireEvent.change(screen.getByPlaceholderText(/搜索标题、编号/),
  { target: { value } });

function mockNumberedCatalog() {
  const rows = Array.from({ length: 60 }, (_, index) => ({
    ...card(String(index + 1), 'Ready'), taskNumber: index + 1, displayKey: '#' + (index + 1),
    workItemKind: index === 0 ? 'defect' : 'task',
  }));
  (listTaskCatalog as jest.Mock).mockImplementation(async (_, params) => {
    const matches = rows.filter(t => !params.q || t.title.includes(params.q));
    if (params.sortDir !== 'asc') matches.reverse();
    const start = Number(params.cursor ?? 0);
    const end = start + Math.min(params.limit, 50);
    return {
      items: matches.slice(start, end), nextCursor: end < matches.length ? String(end) : null,
      counts: { all: matches.length, active: matches.length, ended: 0,
        board: { ready: matches.length, running: 0, waiting: 0, attention: 0 } },
      isComplete: true,
    };
  });
  localStorage.setItem('pudding.taskView.ws', '表格');
}

it('跨页编号排序从工作区首条开始，切换后重新请求第一页', async () => {
  mockNumberedCatalog();
  open('工作区');
  const first = () => document.querySelector('[data-task-display-key]')?.textContent;
  await waitFor(() => expect(first()).toBe('#60'));
  fireEvent.click(screen.getByLabelText('切换编号正倒序'));
  await waitFor(() => expect(first()).toBe('#1'));
  expect(listTaskCatalog).toHaveBeenCalledWith('ws', expect.objectContaining({
    scope: 'active', sortBy: 'number', sortDir: 'asc', limit: 50, cursor: undefined,
  }));
  fireEvent.click(screen.getByText('加载更多'));
  await screen.findByText('#60');
  expect(listTaskCatalog).toHaveBeenCalledWith('ws', expect.objectContaining({
    sortBy: 'number', sortDir: 'asc', cursor: '50',
  }));
  fireEvent.click(screen.getByLabelText('切换编号正倒序'));
  await waitFor(() => expect(first()).toBe('#60'));
  expect(screen.queryByText('#1')).toBeNull();
}, 20000);

it.each(['工作区', 'Studio'] as const)('%s 工作栏可分诊首屏之外的反馈，已放行单不再计入', async entry => {
  const items: TaskDto[] = active.map((task, index) => ({
    ...task, workItemKind: 'issue', triageState: index === 50 ? 'pending_triage' : 'accepted',
  }));
  (listTaskCatalog as jest.Mock).mockImplementation(async (_: string, params: TaskCatalogParams) => {
    const rows = params.scope === 'all' ? [...items, ended] : items;
    const start = Number(params.cursor ?? 0);
    const end = start + Math.min(params.limit, 50);
    return {
      items: rows.slice(start, end), counts, isComplete: true,
      nextCursor: rows.length > end ? String(end) : null,
    };
  });
  open(entry);
  await screen.findByLabelText('待分诊 1 个');
  fireEvent.click(screen.getByTestId('workflows-top-tab-triage'));
  expect(await screen.findByText('周报-超出首屏')).toBeTruthy();
  expect(screen.queryByText('周报-预留')).toBeNull();
  expect(screen.getByText('确认立项')).toBeTruthy();
  expect(screen.getByText(/追\s*问/)).toBeTruthy();
  expect(screen.getByText('暂不处理')).toBeTruthy();
});

it('跨页缺陷计数涵盖首屏之外的未分级缺陷', async () => {
  mockNumberedCatalog();
  open('工作区');
  await screen.findByText('#60');
  await waitFor(() => expect(screen.queryByTestId('defect-open-count-badge')?.textContent ?? '0').toBe('1'));
  expect(screen.queryByText('#1')).toBeNull();
});

it('跨页缺陷工作台独立于普通搜索，返回任务后保留搜索条件', async () => {
  mockNumberedCatalog();
  open('工作区');
  await screen.findByText('#60');
  changeSearch('周报-59');
  await screen.findByText('共命中 1 条（未结束 1 / 已结束 0）');
  fireEvent.click(screen.getByTestId('workflows-top-tab-defects'));
  const defects = within(await screen.findByTestId('defect-workbench'));
  await waitFor(() => expect(defects.queryByText('未闭环 1')).toBeTruthy());
  expect(defects.getByText('#1')).toBeTruthy();
  expect(screen.getByTestId('defect-open-count-badge').textContent).toBe('1');
  fireEvent.click(screen.getByTestId('workflows-top-tab-runs'));
  expect(await screen.findByDisplayValue('周报-59')).toBeTruthy();
  expect(await screen.findByText('共命中 1 条（未结束 1 / 已结束 0）')).toBeTruthy();
}, 15000);

it.each(['Studio', '工作区'] as const)('%s 同一筛选下四列、三种范围、进展和执行者一致，跨页只取目录计数', async entry => {
  open(entry);
  expect(await screen.findByTestId('tasks-panel-column')).toBeTruthy();
  expect(await screen.findByTestId('tasks-table-scroll-host')).toBeTruthy();
  fireEvent.click(await screen.findByText('状态看板 51'));
  changeSearch(' 周报 ');
  await screen.findByText('共命中 52 条（未结束 51 / 已结束 1）');
  expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', expect.objectContaining({ q: '周报', scope: 'all', limit: 50 }));
  fireEvent.click(screen.getByText('状态看板 51'));
  await screen.findByText('共命中 52 条（未结束 51 / 已结束 1）');
  expect(headers()).toEqual(['等待处理 1', '需要关注 1', '执行中 1', '待办 48']);
  const columns = screen.getAllByRole('heading', { level: 4 }).map(h => h.closest('section'));
  expect(columns[0]?.textContent).toContain('周报-审批');
  expect(columns[2]?.textContent).toContain('周报-执行');
  expect(columns[3]?.textContent).toContain('周报-预留');
  expect(screen.queryByText('周报-超出首屏')).toBeNull();
  for (const text of ['已加载 0 / 1', '已派给 同伴丙 · 待接手', '执行乙', '核对数字', '等待复核', '待启动审批'])
    expect(screen.getByText(text)).toBeTruthy();
  expect(screen.queryByText('首选甲')).toBeNull();
  fireEvent.click(screen.getByText('加载更多'));
  await screen.findByText('周报-超出首屏');
  expect(columns[1]?.textContent).toContain('周报-超出首屏');
  expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', expect.objectContaining({ scope: 'active', q: '周报', cursor: '50|last' }));
  expect(headers()).toEqual(['等待处理 1', '需要关注 1', '执行中 1', '待办 48']);
  fireEvent.click(screen.getByText('层级列表 52'));
  await screen.findByText('全部 52', {}, { timeout: 5000 });
  expect(screen.getByText('全部 52').closest('.ant-segmented-item-selected')).toBeTruthy();
  expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', expect.objectContaining({ scope: 'all', q: '周报' }));
  for (const text of ['未结束 51', '已结束 1', '全部 52', '执行乙', '已派给 同伴丙 · 待接手'])
    expect(screen.getByText(text)).toBeTruthy();
  fireEvent.click(screen.getByText('已结束 1'));
  await screen.findByText('已归档 · 验收通过');
  expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', expect.objectContaining({ scope: 'ended', q: '周报' }));
  expect(listTasks).not.toHaveBeenCalled();
}, 30000);

it.each(['Studio', '工作区'] as const)('%s 运行概览不完整时所有统计同步中，不显示假零', async entry => {
  (listPipelineRuns as jest.Mock).mockRejectedValue(new Error('offline'));
  open(entry);
  fireEvent.click(await screen.findByText(/状态看板 (同步中|51)/));
  await screen.findByText('部分任务的执行进度暂时不可用');
  expect(headers()).toEqual(['等待处理 同步中', '需要关注 同步中', '执行中 同步中', '待办 同步中']);
  expect(screen.getByText('层级列表 同步中')).toBeTruthy();
});

it('工作区快捷筛选与事件刷新沿用相同服务端查询，事件不能插入不匹配的卡', async () => {
  open('工作区');
  fireEvent.click(await screen.findByText('状态看板 51'));
  fireEvent.click(screen.getByText('仅看阻塞'));
  fireEvent.click(screen.getByText('自动调度'));
  const filter = expect.objectContaining({ onlyBlocked: true, onlyAutoDispatch: true, scope: 'active' });
  await waitFor(() => expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', filter));
  (listTaskCatalog as jest.Mock).mockClear();
  const watch = (watchTasks as jest.Mock).mock.calls[0][0];
  act(() => watch.onEvent({ taskId: 'outside', sequence: 1 }, '102'));
  await waitFor(() => expect(listTaskCatalog).toHaveBeenCalledWith('ws', filter));
  expect(getTask).not.toHaveBeenCalled();
  expect(listTasks).not.toHaveBeenCalled();
});

it.each(['首次加载', '实时更新'])('独立工作台%s时发现新轮次，需主动查看最新交付才能决定', async timing => {
  const task = card('review', 'Waiting');
  const review = { kind: 'stage', reason: '请审阅调研结果', sinceUtc: time,
    stageId: 's0', stageKey: 'research', stageVersion: 7, round: 1, deliveryId: 'd1' };
  const row = { ...task, requests: [{ kind: 'reply', reason: '请回复', sinceUtc: time }, review] };
  let round = timing === '首次加载' ? 2 : 1;
  (getTask as jest.Mock).mockResolvedValue(task);
  (request as jest.Mock).mockImplementation(async (url: string) => {
    if (url.endsWith('/inbox')) return { isComplete: true, items: [row] };
    if (url.endsWith('/review/room')) return {
      task, checklistsByStageId: {}, stages: [{
        ...review, status: 'waiting_human', version: 7, round, deliveryId: 'd' + round,
        delivery: { summary: '调研结果第' + round + '版' },
      }],
    };
    return { items: [] };
  });
  open('工作区');
  fireEvent.click(await screen.findByText('待我确认 1'));
  fireEvent.click(await screen.findByText('另有 1 项'));
  fireEvent.click(await screen.findByText('审阅本次交付'));
  if (round === 1) {
    expect(await screen.findByText(/同意，进入下一步/)).toBeTruthy();
    expect(screen.getByText('调研结果第1版')).toBeTruthy();
    round = 2;
    // 工作台与阶段详情分别订阅同一工作区的事件流，两者都应收到本次交付。
    act(() => {
      for (const [watch] of jest.mocked(watchTasks).mock.calls) {
        if (watch.signal.aborted || watch.workspaceId !== task.workspaceId) continue;
        watch.onEvent({
          workspaceId: task.workspaceId, taskId: task.taskId, sequence: 2,
          eventType: 'task.stage.delivered', createdAtUtc: time,
        }, '2');
      }
    });
  }
  await screen.findByText('调研结果第2版');
  expect(screen.queryAllByText(/同意，进入下一步|否决 \/ 打回/)).toHaveLength(0);
  fireEvent.click(screen.getByText('查看最新交付'));
  expect(await screen.findByText(/同意，进入下一步/)).toBeTruthy();
  expect((request as jest.Mock).mock.calls.some(([url]) => url.endsWith('/decide'))).toBe(false);
}, 20000);

it.each(['Studio', '工作区'] as const)('%s 待我确认按卡计数，与目录筛选和运行数量无关', async entry => {
  (request as jest.Mock).mockResolvedValue({ isComplete: true, items: [{
    taskId: 'outside', version: 1, title: '签收申请', priority: 'p1',
    requests: [{ kind: 'accept', reason: '等待签收', sinceUtc: time }, { kind: 'reply', reason: '请回复', sinceUtc: time }],
  }] });
  open(entry);
  fireEvent.click(await screen.findByText('状态看板 51'));
  changeSearch('周报');
  await screen.findByText('共命中 52 条（未结束 51 / 已结束 1）');
  expect(request).toHaveBeenCalledWith('/api/workspaces/ws/tasks/inbox', expect.objectContaining({ method: 'GET' }));
  fireEvent.click(screen.getByText('待我确认 1'));
  const confirmation = await screen.findByRole('article', { name: '待我确认' });
  expect(confirmation.textContent).toContain('等待签收');
  expect(within(confirmation).getByText('签收申请')).toBeTruthy();
  expect(within(confirmation).getByText('另有 1 项')).toBeTruthy();
}, 15000);

it.each([
  ['等待处理', 'waiting', '审批'], ['需要关注', 'attention', '超出首屏'],
  ['执行中', 'running', '执行'], ['待办', 'ready', '预留'],
])('工作区从%s列头下钻，保留查询条件并重置游标', async (label, boardBucket, id) => {
  open('工作区');
  fireEvent.click(await screen.findByText('状态看板 51'));
  changeSearch('周报');
  await screen.findByText('共命中 52 条（未结束 51 / 已结束 1）');
  fireEvent.click(screen.getByText('状态看板 51'));
  fireEvent.click(screen.getByText('自动调度'));
  await screen.findByText('已加载 0 / 1');
  expect(screen.queryByText('周报-超出首屏')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: `在列表中查看${label}的任务` }));
  const table = await screen.findByTestId('tasks-table-scroll-host');
  await within(table).findByText('周报-' + id);
  expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', expect.objectContaining({
    scope: 'active', q: '周报', boardBucket, onlyAutoDispatch: true, limit: 50, cursor: undefined,
  }));
  expect(screen.getByText(boardBucket === 'ready' ? '未结束 48' : '未结束 1')).toBeTruthy();
  fireEvent.click(screen.getByText(boardBucket === 'ready' ? '状态看板 48' : '状态看板 1'));
  await screen.findByText('已加载 0 / 1');
  const params = (listTaskCatalog as jest.Mock).mock.calls.at(-1)[1];
  expect(params.boardBucket).toBeUndefined();
  expect(params.onlyAutoDispatch).toBe(true);
}, 15000);

it('工作区组合筛选交给目录，保留续页、详情返回位置与刷新参数，清除后重置', async () => {
  open('工作区');
  fireEvent.click(await screen.findByText('层级列表 52'));
  fireEvent.click(screen.getByText('仅看待我确认'));
  fireEvent.click(screen.getByText('更多筛选'));
  fireEvent.mouseDown(await screen.findByRole('combobox', { name: '筛选首选智能体' }));
  fireEvent.click(await screen.findByText('首选甲', { selector: '.ant-select-item-option-content' }));
  fireEvent.mouseDown(screen.getByRole('combobox', { name: '筛选原始状态' }));
  fireEvent.click(await screen.findByText('已阻塞', { selector: '.ant-select-item-option-content' }));
  const fill = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });
  fill('分支', ' feat/catalog ');
  fill('工作流', '验收');
  fill('更新起始日', '2026-12-20');
  fill('更新截止日', '2026-12-19');
  expect(screen.getByRole('alert').textContent).toContain('截止日不能早于起始日');
  fill('更新截止日', '2026-12-21');
  fireEvent.click(screen.getByText('应用筛选'));
  const filters = {
    scope: 'active', preferredAgentId: 'agent-a', status: 'Blocked', onlyPendingForMe: true,
    branch: 'feat/catalog', workflow: '验收', updatedFromUtc: new Date(2026, 11, 20).toISOString(),
    updatedBeforeUtc: new Date(2026, 11, 22).toISOString(),
  };
  await waitFor(() => expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', expect.objectContaining(filters)));
  fireEvent.click(await screen.findByText('加载更多'));
  // The mock rows deliberately disagree with the requested raw status. The server owns membership.
  const target = await screen.findByText('周报-超出首屏');
  expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', expect.objectContaining({ ...filters, cursor: '50|last' }));
  const host = screen.getByTestId('tasks-table-scroll-host');
  host.scrollTop = 1200;
  fireEvent.click(target);
  const drawer = await screen.findByRole('dialog');
  host.scrollTop = 0;
  fireEvent.click(within(drawer).getByRole('button', { name: /close|关闭/i }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(screen.getByTestId('tasks-table-scroll-host').scrollTop).toBe(1200);
  fireEvent.click(screen.getByText('刷新'));
  await waitFor(() => expect(listTaskCatalog).toHaveBeenLastCalledWith('ws',
    expect.objectContaining({ ...filters, limit: 51, cursor: undefined })));
  expect(await screen.findByText('周报-超出首屏')).toBeTruthy();
  fireEvent.click(screen.getByText('清除筛选'));
  await waitFor(() => expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', {
    scope: 'active', limit: 50, sortBy: 'number', sortDir: 'desc',
  }));
  expect(screen.getByTestId('tasks-table-scroll-host').scrollTop).toBe(0);
}, 20000);

it('同一页加载期间收到事件，续页完成后按原深度重新核对', async () => {
  open('工作区');
  fireEvent.click(await screen.findByText('状态看板 51'));
  await screen.findByText('已加载 50 / 51');
  let finish!: () => void;
  (listTaskCatalog as jest.Mock).mockImplementationOnce(() => new Promise(resolve => {
    finish = () => resolve({ items: active.slice(50), counts, nextCursor: null, isComplete: true });
  }));
  fireEvent.click(screen.getByText('加载更多'));
  const watch = (watchTasks as jest.Mock).mock.calls[0][0];
  await act(async () => {
    watch.onEvent({ taskId: '预留', sequence: 1 }, '103');
    await new Promise(resolve => setTimeout(resolve, 550));
  });
  await act(async () => finish());
  await waitFor(() => expect(listTaskCatalog).toHaveBeenLastCalledWith('ws',
    expect.objectContaining({ scope: 'active', limit: 51, cursor: undefined })));
  expect(screen.getByText('周报-超出首屏')).toBeTruthy();
});

const hit = { taskId: '0123456789', title: '整理项目', paths: ['App.slnx'], worktree: 'D:/wt', branch: 'feat/a' };

it('智能体侧栏展示实时占用，按卡号直接打开当前页以外的详情', async () => {
  (getAgentActivity as jest.Mock).mockResolvedValueOnce([{
    agentId: 'agent-a', activeTaskId: 'live', activeTaskTitle: '开发中', worktree: 'D:/work', branch: 'feat/a', startedAtUtc: time,
  }]);
  (request as jest.Mock).mockImplementation(async (url: string) => url.endsWith('/dag') ? {
    nodes: [
      { ...card('live', 'Running'), displayKey: '#478_01', taskNumber: 8 },
      { ...card(hit.taskId, 'Ready'), taskNumber: 479 },
    ].map(node => ({ ...node, predecessorIds: [], successorIds: [], waitingOnTaskIds: [], brokenByTaskIds: [] })),
  } : { isComplete: true, items: [] });
  (getTask as jest.Mock).mockResolvedValueOnce(card('live', 'Running'));
  (getTaskConflicts as jest.Mock).mockResolvedValueOnce([hit]);
  open('工作区');
  fireEvent.click(await screen.findByText('智能体任务'));
  expect(await screen.findByText('工作树 · work')).toBeTruthy();
  expect(document.body.innerHTML).not.toContain('D:/work');
  expect(screen.getByText('分支 · feat/a')).toBeTruthy();
  fireEvent.click(await screen.findByText('#478_01 开发中'));
  expect(await screen.findByText('任务详情')).toBeTruthy();
  expect(getTask).toHaveBeenCalledWith('ws', 'live');
  expect(await screen.findByText('#479 整理项目')).toBeTruthy();
  expect(document.body.textContent).not.toContain('01234567');
  expect(screen.getByText('重叠路径 · App.slnx')).toBeTruthy();
  expect(screen.getByText('同一工作树 · wt')).toBeTruthy();
  expect(document.body.innerHTML).not.toContain('D:/wt');
  expect(screen.getByText('同一分支 · feat/a')).toBeTruthy();
});

it('刷新后清除已释放的卡和路径，查询失败不保留旧占用', async () => {
  (getAgentActivity as jest.Mock).mockResolvedValueOnce([{
    agentId: 'agent-a', activeTaskId: 'live', activeTaskTitle: '开发中', worktree: 'D:/work', startedAtUtc: time,
  }]).mockResolvedValueOnce([]).mockRejectedValueOnce(new Error());
  open('工作区');
  fireEvent.click(await screen.findByText('智能体任务'));
  await screen.findByText('开发中');
  expect(document.body.textContent).not.toContain('#live');
  const refresh = () => fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: /刷\s*新/ }));
  refresh();
  await screen.findByText(/暂无在办任务/);
  expect(screen.queryByText(/开发中|工作树 · work/)).toBeNull();
  refresh();
  await screen.findByText(/无法获取当前任务/);
  expect(screen.queryByText(/开发中|工作树 · work/)).toBeNull();
});

it.each(['assign', 'runNow'] as const)('%s 派发前复查，新增冲突必须再次确认', async mode => {
  const changed = { ...hit, paths: ['Changed.csproj'] };
  (getTaskConflicts as jest.Mock).mockResolvedValueOnce([hit]).mockResolvedValueOnce([changed]).mockResolvedValueOnce([changed]);
  const submit = jest.fn();
  render(<App><AssignmentModal open workspaceId="ws" mode={mode} task={card('new', 'Ready')}
    agents={[{ agentId: 'a', displayName: '小林' } as any]} onCancel={jest.fn()} onSubmit={submit} /></App>);
  await screen.findByText('重叠路径 · App.slnx');
  fireEvent.mouseDown(screen.getByRole('combobox').closest('.ant-select-selector')!);
  fireEvent.click(await screen.findByText('小林', { selector: '.ant-select-item-option-content' }));
  const button = screen.getByRole('button', { name: mode === 'assign' ? /指\s*派$/ : /执\s*行$/ }) as HTMLButtonElement;
  expect(button.disabled).toBe(true);
  fireEvent.click(screen.getByRole('checkbox'));
  fireEvent.click(button);
  await screen.findByText('重叠路径 · Changed.csproj');
  expect(submit).not.toHaveBeenCalled();
  expect(button.disabled).toBe(true);
  fireEvent.click(screen.getByRole('checkbox'));
  fireEvent.click(button);
  await waitFor(() => expect(submit).toHaveBeenCalledTimes(1));
  expect(getTaskConflicts).toHaveBeenCalledWith('ws', 'new');
});

it('顶栏显示缺陷管理入口与未闭环红点计数，切入后展示 Bug 专属工作台与快速提 Bug 按钮', async () => {
  const bug = {
    ...card('bug-1', 'Ready'),
    taskNumber: 256,
    displayKey: '#256',
    workItemKind: 'defect' as const,
    defectSeverity: 'blocker' as const,
    title: '任务表格列宽溢出',
  };
  const normal = {
    ...card('task-1', 'Ready'),
    taskNumber: 255,
    displayKey: '#255',
    title: '普通研发任务',
  };
  (listTaskCatalog as jest.Mock).mockResolvedValue({
    items: [bug, normal],
    nextCursor: null,
    isComplete: true,
    counts: { all: 2, active: 2, ended: 0, board: { ready: 2, running: 0, waiting: 0, attention: 0 } },
  });
  open('工作区');
  expect((await screen.findByTestId('defect-open-count-badge')).textContent).toBe('1');
  expect(screen.getByTestId('quick-bug-trigger')).toBeTruthy();
  fireEvent.click(screen.getByTestId('workflows-top-tab-defects'));
  expect(await screen.findByTestId('defect-workbench')).toBeTruthy();
  expect(await screen.findByText('#256')).toBeTruthy();
  expect(screen.getByText('任务表格列宽溢出')).toBeTruthy();
  expect(screen.queryByText('普通研发任务')).toBeNull();
});
