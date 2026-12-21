import * as React from 'react';
import { App } from 'antd';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import { getTask, listTaskCatalog, listTasks } from '@/services/platform/api';
import { listPipelineRuns } from '@/services/platform/pipelineApi';
import { StudioProvider, TaskContent, useStudio } from '../chat/studio/StudioContext';
import { WorkspaceTasksPanel } from './index';
import { watchTasks } from './api';
type TaskCatalogParams = import('./types').TaskCatalogParams;
type TaskDto = import('./types').TaskDto;

jest.mock('@umijs/max', () => ({
  request: jest.fn(),
  useModel: () => ({ initialState: { currentUser: { userid: 'owner' } } }),
}));
jest.mock('@/services/platform/api', () => ({
  getWorkspace: async () => ({ name: '工作区' }),
  listWorkspaceAgents: async () => [],
  listTaskCatalog: jest.fn(),
  listTasks: jest.fn(),
  getTask: jest.fn(),
}));
jest.mock('@/services/platform/pipelineApi', () => ({
  listPipelineRuns: jest.fn(),
  subscribePipelineRunStream: jest.fn(() => jest.fn()),
}));
jest.mock('./api', () => ({ watchTasks: jest.fn(async () => {}) }));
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
    taskType: 'general', requiredCapabilityIds: [], allowAgentFallback: true,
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
    const all = params.scope === 'ended' ? [ended] : params.scope === 'all' ? [...active, ended] : active;
    const start = params.cursor ? 50 : 0;
    return {
      items: all.slice(start, start + params.limit), counts, isComplete: true,
      nextCursor: all.length > start + params.limit ? '50|last' : null,
    };
  });
});

const headers = () => screen.getAllByRole('heading', { level: 4 }).map(h => h.textContent);
const changeSearch = (value: string) => fireEvent.change(screen.getByPlaceholderText('搜索全部任务，含已结束'),
  { target: { value } });

it.each(['Studio', '工作区'] as const)('%s 同一筛选下四列、三种范围、进展和执行者一致，跨页只取目录计数', async entry => {
  open(entry);
  fireEvent.click(await screen.findByText('任务看板 51'));
  changeSearch(' 周报 ');
  await screen.findByText('全部 · 命中 52 条');
  expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', expect.objectContaining({ q: '周报', scope: 'all', limit: 50 }));
  fireEvent.click(screen.getByText('任务看板 51'));
  await screen.findByText('当前 · 命中 51 条');
  expect(headers()).toEqual(['等待处理 1', '需要关注 1', '进行中 1', '待启动 48']);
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
  expect(headers()).toEqual(['等待处理 1', '需要关注 1', '进行中 1', '待启动 48']);
  fireEvent.click(screen.getByText('列表 52'));
  for (const text of ['当前 51', '已结束 1', '全部 52', '执行乙', '已派给 同伴丙 · 待接手'])
    expect(screen.getByText(text)).toBeTruthy();
  fireEvent.click(screen.getByText('已结束 1'));
  await screen.findByText('已归档 · 验收通过');
  expect(listTaskCatalog).toHaveBeenLastCalledWith('ws', expect.objectContaining({ scope: 'ended', q: '周报' }));
  expect(listTasks).not.toHaveBeenCalled();
}, 30000);

it.each(['Studio', '工作区'] as const)('%s 运行概览不完整时所有统计同步中，不显示假零', async entry => {
  (listPipelineRuns as jest.Mock).mockRejectedValue(new Error('offline'));
  open(entry);
  fireEvent.click(await screen.findByText(/任务看板 (同步中|51)/));
  await screen.findByText('部分任务的执行进度暂时不可用');
  expect(headers()).toEqual(['等待处理 同步中', '需要关注 同步中', '进行中 同步中', '待启动 同步中']);
  expect(screen.getByText('列表 同步中')).toBeTruthy();
});

it('工作区快捷筛选与事件刷新沿用相同服务端查询，事件不能插入不匹配的卡', async () => {
  open('工作区');
  fireEvent.click(await screen.findByText('任务看板 51'));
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

it.each(['Studio', '工作区'] as const)('%s 待我处理按卡计数，与目录筛选和运行数量无关', async entry => {
  (request as jest.Mock).mockResolvedValue({ isComplete: true, items: [{
    taskId: 'outside', version: 1, title: '签收申请', priority: 'p1',
    requests: [{ kind: 'accept', reason: '等待签收', sinceUtc: time }, { kind: 'reply', reason: '请回复', sinceUtc: time }],
  }] });
  open(entry);
  fireEvent.click(await screen.findByText('任务看板 51'));
  changeSearch('周报');
  await screen.findByText('全部 · 命中 52 条');
  expect(request).toHaveBeenCalledWith('/api/workspaces/ws/tasks/inbox', expect.objectContaining({ method: 'GET' }));
  fireEvent.click(screen.getByText('待我处理 1'));
  expect(await screen.findByText('等待签收')).toBeTruthy();
}, 15000);

it('同一页加载期间收到事件，续页完成后按原深度重新核对', async () => {
  open('工作区');
  fireEvent.click(await screen.findByText('任务看板 51'));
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
