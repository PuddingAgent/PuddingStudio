import { App } from 'antd';
import { NodeConversation } from './NodeConversation';
import { EditorView } from '@codemirror/view';
import { TaskContent, TaskEditorTabs } from './StudioWorkspace';
import * as React from 'react';
import { act, configure, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { renderTaskView as render } from '../../../../tests/renderTaskView';
import { layoutFlow } from './flowLayout';
import { mergeRun, needsApproval, needsUser } from './runState';
import TimelineFlow, { FlowCard } from './FlowCard';
import WorkflowDock from './WorkflowDock';
import { TaskDetailsButton } from './WorkflowPending';
import { StudioProvider, useStudio } from './StudioContext';
import UserMessageBubble from '../components/UserMessageBubble';
import { StudioWorkspace } from './StudioWorkspace';
type Run = import('@/services/platform/pipelineTypes').TaskPipelineRunRecord;
import {
  listPipelineRuns,
  subscribePipelineRunStream,
  approvePipelineNode,
  cancelPipelineRun,
  getPipelineRun,
  rejectPipelineNode,
  sendPipelineNodeMessage,
  startPipelineRun,
  listPipelineDefinitions,
} from '@/services/platform/pipelineApi';
import {
  listTaskCatalog,
  getTask,
  decideSessionApproval,
  createTask,
  closeTask,
  taskConclusionAction,
  reopenTask,
  updateTask,
} from '@/services/platform/api';
import { request } from '@umijs/max';
import { progress } from './taskProgress';
type TaskDto = import('../../workspace-tasks/types').TaskDto;
jest.mock('@umijs/max', () => ({
  request: jest.fn(),
  useModel: () => ({ initialState: { currentUser: { userid: 'owner' } } }),
}));
jest.mock('./NodeConversation', () => ({
  ...jest.requireActual('./NodeConversation'),
  Body: ({ text }: { text: string }) => <div>{text}</div>,
}));
jest.mock('../components/MarkdownBlock', () => ({
  __esModule: true,
  default: ({ markdownText }: { markdownText: string }) => (
    <div>{markdownText}</div>
  ),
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
  getTask: jest.fn(),
  decideSessionApproval: jest.fn(),
  createTask: jest.fn(),
  closeTask: jest.fn(),
  taskConclusionAction: jest.fn(),
  reopenTask: jest.fn(),
  updateTask: jest.fn(),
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
configure({ asyncUtilTimeout: 5000 });
const run = {
  workspaceId: 'ws',
  runId: 'r1',
  rootSessionId: 's1',
  title: '修复',
  graphId: 'g1',
  createdAtUtc: '2026-12-12T01:00:00Z',
  updatedAtUtc: '2026-12-12T01:01:00Z',
  status: 2,
  nodes: ['定位原因', '复现问题', '确认方案', '修复代码', '回归验证'].map(
    (title, index) => ({
      title,
      nodeId: String(index),
      status: [10, 10, 9, 0, 0][index],
      kind: 'subAgent',
    }),
  ),
  definition: {
    title: '并行排查',
    nodes: [],
    edges: [
      [0, 2],
      [1, 2],
      [2, 3],
      [3, 4],
      [4, 0],
      [0, 7],
    ].map(([a, b], i) => ({
      edgeId: String(i),
      fromNodeId: String(a),
      toNodeId: String(b),
      isLoopback: i === 4,
    })),
  },
} as unknown as Run;
function Controls() {
  const state = useStudio()!;
  return (
    <>
      <button type="button" onClick={() => state.open('new')}>新任务</button>
      <span data-testid="active">{state.active?.title}</span>
      <button type="button" onClick={() => state.open('tasks')}>
        管理
      </button>
      <button
        type="button"
        onClick={() => state.tabs.activate(state.tabs.chat)}
      >
        主对话
      </button>
      <button
        type="button"
        onClick={() => state.open('details', undefined, '2')}
      >
        审阅
      </button>
      <button type="button" onClick={() => state.open('launch')}>
        发起
      </button>
    </>
  );
}
const catalogPage = (rows: Array<{ status: string; taskId: string; title: string }>, waiting = 0, total = rows.length) => {
  const items = rows.map((t, i) => ({
    ...t,
    executionView: {
      boardBucket: t.status === 'Archived' ? 'Ended' : i < waiting ? 'Waiting' : 'Ready',
      isComplete: true, activeExecutions: [],
    },
  }));
  const ended = items.filter(t => t.executionView.boardBucket === 'Ended').length;
  return {
    items, nextCursor: total > items.length ? '50' : null, isComplete: true,
    counts: { active: total - ended, ended, all: total,
      board: { waiting, attention: 0, running: 0, ready: total - ended - waiting } },
  };
};

const delivery = (taskId: string, taskVersion: number, extra = {}) => ({
  taskId, taskVersion, snapshotAtUtc: run.createdAtUtc, isComplete: true,
  participants: 0, checks: [], requests: [], posts: [], canAccept: false, ...extra,
});

const receipt = {
  deliveryVersion: 4, verificationId: 'receipt-4', canAccept: true,
  checks: [{ id: 'A', requirement: '存在周报', passed: true, source: '受控检查',
    conclusion: '检查通过', evidenceRefs: ['file:report-v4.md'] }],
};

const tree = (session = 's1') => (
  <App><StudioProvider
    workspaceId="ws"
    sessionId={session}
    loading={false}
    agents={[]}
    onCreateWorkspace={jest.fn()}
  >
    <Controls />
    <TaskContent />
    <TaskEditorTabs />
  </StudioProvider></App>
);

function ChatFlows({ visible }: { visible: boolean }) {
  const studio = useStudio()!;
  return (
    <>
      <span data-testid="page">{studio.tabs.current.page.kind}</span>
      <TaskDetailsButton studio={studio} />
      {visible && studio.runs.map((r) => (
        <TimelineFlow key={r.runId} studio={studio} run={r} compact={false} />
      ))}
      <WorkflowDock studio={studio} />
    </>
  );
}
const chat = (visible = true, sessionId = 's1') => (
  <StudioProvider workspaceId="ws" sessionId={sessionId} loading={false}
    agents={[]} onCreateWorkspace={jest.fn()}>
    <ChatFlows visible={visible} />
  </StudioProvider>
);

// Workspace setup, polling and the room fetch share request(). Match the inbox by URL
// so another GET cannot consume its response or a poll erase the pending row.
function mockInbox(items: unknown[]) {
  const fallback = (request as jest.Mock).getMockImplementation()!;
  (request as jest.Mock).mockImplementation(async (url: string, options: unknown) =>
    url.endsWith('/inbox') ? { isComplete: true, items } : fallback(url, options));
}

describe('Chat 工作流', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    localStorage.clear();
    (request as jest.Mock).mockImplementation(
      async (url: string, opts?: { method: string }) => {
        if (url.endsWith('/inbox')) return { isComplete: true, items: [] };
        if (url.endsWith('/history')) return { events: [], assignments: [] };
        if (opts?.method === 'POST')
          return {
            sequence: 1,
            commentId: 'c1',
            authorKind: 'user',
            authorId: '处理人',
            content: '一条公开留言',
            createdAtUtc: run.createdAtUtc,
          };
        return { items: [] };
      },
    );
    (listTaskCatalog as jest.Mock).mockResolvedValue(catalogPage([]));
    (listPipelineRuns as jest.Mock).mockResolvedValue([
      run,
      { ...run, runId: 'other', rootSessionId: 'else', title: '另一对话' },
    ]);
  });
  it('将并行节点放在同列，确认节点居中，忽略回环和缺失目标', () => {
    const graph = layoutFlow(run);
    expect(graph.count).toBe(4);
    expect(graph.rows).toBe(2);
    expect(graph.positions.get('2')).toEqual({ x: 1, y: 0.5 });
    expect(graph.edges).toHaveLength(4);
  });
  it.each([
    { outcome: 'rejected' as const },
    { targetPort: 'feedback' },
  ])('审查退回保留在图下方，不改变研发流程的先后顺序 %j', (port) => {
    const nodes = ['收集', '修复', '测试', '审查', '提交', '接管'].map(
      (title, i) => ({ ...run.nodes[0], nodeId: String(i), title }),
    );
    const definition = run.definition!;
    const edges = [
      [0, 1],
      [1, 2],
      [1, 5],
      [2, 3],
      [3, 4],
      [3, 1],
    ].map(([a, b], i) => ({
      ...definition.edges[0],
      edgeId: String(i),
      fromNodeId: String(a),
      toNodeId: String(b),
      ...(i === 5 ? port : {}),
    }));
    const example = { ...run, nodes, definition: { ...definition, edges } };
    const plan = layoutFlow(example);
    expect(plan.count).toBe(5);
    expect(plan.rows).toBe(2);
    expect(plan.edges).toHaveLength(5);
    expect(plan.positions.get('4')?.x).toBe(4);
    render(
      <FlowCard
        studio={{ agents: [] } as unknown as import('./StudioContext').Studio}
        run={example}
        inspect={jest.fn()}
      />,
    );
    expect(screen.getByText(/审查 → 修复/)).toBeTruthy();
  });
  it('切换任务时保留对话草稿，隐藏中的输入框不可交互', async () => {
    render(
      <StudioProvider workspaceId="ws" sessionId="s1" loading={false} agents={[]} onCreateWorkspace={jest.fn()}>
        <Controls />
        <StudioWorkspace><textarea aria-label="测试草稿" /></StudioWorkspace>
      </StudioProvider>,
    );
    const input = screen.getByLabelText('测试草稿') as HTMLTextAreaElement;
    const pane = input.closest('.ps-chat')!;
    fireEvent.change(input, { target: { value: '保留这条草稿' } });
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    await waitFor(() => expect(pane.hasAttribute('hidden')).toBe(true));
    expect(pane.hasAttribute('inert')).toBe(true);
    fireEvent.click(screen.getByText('主对话'));
    await waitFor(() => expect(pane.hasAttribute('hidden')).toBe(false));
    expect(pane.hasAttribute('inert')).toBe(false);
    expect(screen.getByLabelText('测试草稿')).toBe(input);
    expect(input.value).toBe('保留这条草稿');
  });
  it('旧推送不会回退已确认的进度', () => {
    const newer = { ...run, updatedAtUtc: '2026-12-12T01:02:00Z', status: 4 };
    expect(mergeRun([newer], run)).toEqual([newer]);
    expect(mergeRun([run], newer)).toEqual([newer]);
  });
  it('卡片离屏后保留一行待办，详情在右侧打开，明确确认后提醒消失', async () => {
    const review = {
      ...run,
      nodes: run.nodes.map((n) => ({ ...n, lastVerificationSummary: '仅在详情中显示的检查记录' })),
    };
    (listPipelineRuns as jest.Mock).mockResolvedValue([review]);
    (approvePipelineNode as jest.Mock).mockResolvedValue({
      ...run, status: 4, nodes: run.nodes.map((n) => ({ ...n, status: 10 })),
    });
    const view = render(chat());
    await screen.findByText('确认方案 等你确认');
    expect(screen.queryByText('仅在详情中显示的检查记录')).toBeNull();
    fireEvent.click(screen.getByLabelText('收起待办提醒'));
    expect(screen.queryByText('查看并决定')).toBeNull();
    fireEvent.click(screen.getByText('1 项待办'));
    view.rerender(chat(false));
    expect(subscribePipelineRunStream).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByText('查看并决定'));
    const panel = await screen.findByRole('dialog');
    expect(panel.closest('.ant-drawer-right')).toBeTruthy();
    expect(screen.getByTestId('page').textContent).toBe('chat');
    expect(within(panel).getByText('仅在详情中显示的检查记录').closest('details')?.open).toBe(true);
    expect(approvePipelineNode).not.toHaveBeenCalled();
    fireEvent.click(within(panel).getByText('确认交接'));
    await waitFor(() => expect(screen.queryByLabelText('工作流待办')).toBeNull());
    expect(approvePipelineNode).toHaveBeenCalledWith('ws', 'r1', '2', { note: undefined });
  });
  it('隐藏只影响本地提示，刷新后从任务详情找回原审批，结束后清掉角标', async () => {
    const view = render(chat(false));
    fireEvent.click(await screen.findByLabelText('暂时隐藏'));
    expect(screen.queryByLabelText('工作流待办')).toBeNull();
    expect(subscribePipelineRunStream).toHaveBeenCalledTimes(1);
    view.unmount();
    render(chat(false));
    const details = await screen.findByLabelText('任务详情，1 项待办');
    expect(screen.queryByLabelText('工作流待办')).toBeNull();
    fireEvent.click(details);
    const panel = await screen.findByRole('dialog');
    expect(within(panel).getByText('确认交接')).toBeTruthy();
    expect(approvePipelineNode).not.toHaveBeenCalled();
    expect(rejectPipelineNode).not.toHaveBeenCalled();
    expect(cancelPipelineRun).not.toHaveBeenCalled();
    const receive = (subscribePipelineRunStream as jest.Mock).mock.calls[1][2];
    act(() => receive({ ...run, status: 4 }));
    expect(screen.getByLabelText('任务详情')).toBeTruthy();
    expect(screen.queryByText('终止工作流')).toBeNull();
  });
  it('隐藏一项仍提示其余待办，全部隐藏后可从角标选择较早的运行', async () => {
    const old = {
      ...run, runId: 'old', title: '旧任务', createdAtUtc: '2026-12-11T01:00:00Z',
      nodes: [{ ...run.nodes[2], title: '核对范围', status: 'awaitingHumanInput' }],
    };
    (listPipelineRuns as jest.Mock).mockResolvedValue([run, old]);
    render(chat(false));
    fireEvent.click(await screen.findByLabelText('暂时隐藏'));
    expect(screen.getByText('核对范围 等你回复')).toBeTruthy();
    fireEvent.click(screen.getByLabelText('暂时隐藏'));
    expect(screen.queryByLabelText('工作流待办')).toBeNull();
    fireEvent.click(screen.getByLabelText('任务详情，2 项待办'));
    fireEvent.click(await screen.findByText('旧任务 · 核对范围'));
    expect(await screen.findByText('回复并继续')).toBeTruthy();
    expect(sendPipelineNodeMessage).not.toHaveBeenCalled();
  });
  it('运行快照刷新不会打扰，节点再次请求、重试和改为待回复都会新提示', async () => {
    render(chat(false));
    fireEvent.click(await screen.findByLabelText('暂时隐藏'));
    const receive = (subscribePipelineRunStream as jest.Mock).mock.calls[0][2];
    const later = { ...run, updatedAtUtc: '2026-12-12T01:02:00Z' };
    act(() => receive(later));
    expect(screen.queryByLabelText('工作流待办')).toBeNull();
    const node = { ...run.nodes[2], updatedAtUtc: later.updatedAtUtc };
    act(() => receive({ ...later, nodes: [node] }));
    fireEvent.click(screen.getByLabelText('暂时隐藏'));
    act(() => receive({ ...later, nodes: [{ ...node, attempt: 2 }] }));
    fireEvent.click(screen.getByLabelText('暂时隐藏'));
    act(() => receive({ ...later, nodes: [{ ...node, attempt: 2, status: 7 }] }));
    expect(screen.getByText('去回复')).toBeTruthy();
  });
  it('终止须二次确认，返回不发送请求，确认后只取消本次运行', async () => {
    (cancelPipelineRun as jest.Mock).mockResolvedValue({ ...run, status: 6 });
    render(chat(false));
    fireEvent.click(await screen.findByText('查看并决定'));
    fireEvent.click(await screen.findByText('终止工作流'));
    fireEvent.click(await screen.findByRole('button', { name: /返\s*回/ }));
    expect(cancelPipelineRun).not.toHaveBeenCalled();
    expect(screen.getByText('确认交接')).toBeTruthy();
    fireEvent.click(screen.getByText('终止工作流'));
    fireEvent.click(await screen.findByText('确认终止'));
    await waitFor(() => expect(screen.queryByLabelText('工作流待办')).toBeNull());
    expect(cancelPipelineRun).toHaveBeenCalledTimes(1);
    expect(cancelPipelineRun).toHaveBeenCalledWith('ws', 'r1');
    expect(screen.queryByText('终止工作流')).toBeNull();
    expect(screen.queryByText('确认交接')).toBeNull();
    expect(screen.getByLabelText('任务详情')).toBeTruthy();
    expect(closeTask).not.toHaveBeenCalled();
  });
  it('终止失败保留待办，允许刷新核实最新进度', async () => {
    (cancelPipelineRun as jest.Mock).mockRejectedValueOnce(new Error());
    (getPipelineRun as jest.Mock).mockResolvedValue({ ...run, status: 6 });
    render(chat(false));
    fireEvent.click(await screen.findByText('查看并决定'));
    fireEvent.click(await screen.findByText('终止工作流'));
    fireEvent.click(await screen.findByText('确认终止'));
    const alert = await screen.findByRole('alert');
    expect(screen.getByLabelText('工作流待办')).toBeTruthy();
    fireEvent.click(within(alert).getByRole('button', { name: /刷\s*新/ }));
    await waitFor(() => expect(screen.queryByLabelText('工作流待办')).toBeNull());
    expect(getPipelineRun).toHaveBeenCalledWith('ws', 'r1');
  });
  it('较早卡片打开自己的运行，切换会话时清除面板及待办', async () => {
    const older = { ...run, runId: 'old', title: '旧任务', definition: undefined,
      createdAtUtc: '2026-12-11T01:00:00Z' };
    (listPipelineRuns as jest.Mock).mockResolvedValue([run, older]);
    const view = render(chat());
    fireEvent.click(await screen.findByLabelText('查看工作流详情 · 旧任务'));
    expect(within(await screen.findByRole('dialog')).getByText('旧任务', { selector: '.ant-drawer-title' })).toBeTruthy();
    expect(screen.getByText('2 项待办')).toBeTruthy();
    view.rerender(chat(true, 's2'));
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.queryByLabelText('工作流待办')).toBeNull();
  });
  it('后台推送切换为待回复时重新提示，终态清除过期待办', async () => {
    render(chat(false));
    fireEvent.click(await screen.findByLabelText('收起待办提醒'));
    const receive = (subscribePipelineRunStream as jest.Mock).mock.calls[0][2];
    act(() => receive({ ...run, nodes: [{ ...run.nodes[2], status: 'awaitingHumanInput' }] }));
    expect(screen.getByText('去回复')).toBeTruthy();
    act(() => receive({ ...run, status: 4 }));
    expect(screen.queryByLabelText('工作流待办')).toBeNull();
  });
  it('区分等待回复和两种确认', () => {
    expect(needsApproval('awaitingStartApproval')).toBe(true);
    expect(needsApproval('awaitingHandoffApproval')).toBe(true);
    expect(needsApproval('awaitingHumanInput')).toBe(false);
    expect(needsUser('awaitingHumanInput')).toBe(true);
    expect(needsUser('completed')).toBe(false);
  });
  it('点击节点只查看，折叠后仍保留进度', () => {
    const inspect = jest.fn();
    render(
      <FlowCard
        studio={{ agents: [] } as unknown as import('./StudioContext').Studio}
        run={run}
        inspect={inspect}
      />,
    );
    expect(screen.getByText('2 / 5 已完成')).toBeTruthy();
    fireEvent.click(screen.getByText('等你决定'));
    expect(inspect).toHaveBeenCalledWith('2');
    expect(approvePipelineNode).not.toHaveBeenCalled();
    fireEvent.click(screen.getByText('并行排查'));
    expect(screen.queryByText('等你决定')).toBeNull();
    expect(screen.getByText('2 / 5 已完成')).toBeTruthy();
  });
  it('按真实会话查找并隔离其他运行，切换会话时清空卡片', async () => {
    const view = render(tree());
    await waitFor(() =>
      expect(screen.getByTestId('active').textContent).toBe('修复'),
    );
    expect(listPipelineRuns).toHaveBeenCalledWith('ws', undefined, 8, 's1');
    view.rerender(tree('s2'));
    expect(screen.getByTestId('active').textContent).toBe('');
    await waitFor(() =>
      expect(listPipelineRuns).toHaveBeenCalledWith('ws', undefined, 8, 's2'),
    );
    expect(screen.getByTestId('active').textContent).toBe('');
  });
  it('审阅后显式确认交接，进度来自服务端回包', async () => {
    (approvePipelineNode as jest.Mock).mockResolvedValue({
      ...run,
      status: 4,
      nodes: run.nodes.map((n) => ({ ...n, status: 10 })),
    });
    render(tree());
    await waitFor(() =>
      expect(screen.getByTestId('active').textContent).toBe('修复'),
    );
    fireEvent.click(screen.getByText('审阅'));
    const confirm = await screen.findByText('确认交接');
    expect(approvePipelineNode).not.toHaveBeenCalled();
    fireEvent.click(confirm);
    await screen.findByText('5 / 5 已完成');
    expect(approvePipelineNode).toHaveBeenCalledWith('ws', 'r1', '2', {
      note: undefined,
    });
  });
  it.each([
    ['running', 'active', '发送补充', false],
    ['awaitingHumanInput', 'awaitingHumanInput', '回复并继续', true],
  ] as const)('按具体运行与节点隔离草稿，%s 只提交对应的恢复选项', async (status, phase, button, resume) => {
    const snapshot = {
      ...run,
      status: phase,
      nodes: run.nodes.map((n, i) => (i === 2 ? { ...n, status } : n)),
    };
    (listPipelineRuns as jest.Mock).mockResolvedValue([snapshot]);
    (sendPipelineNodeMessage as jest.Mock).mockResolvedValue(snapshot);
    render(tree());
    await waitFor(() =>
      expect(screen.getByTestId('active').textContent).toBe('修复'),
    );
    fireEvent.click(screen.getByText('审阅'));
    fireEvent.change(await screen.findByRole('textbox'), {
      target: { value: '核对结果' },
    });
    fireEvent.click(screen.getByRole('button', { name: /定位原因，/ }));
    expect(screen.queryByRole('textbox')).toBeNull();
    fireEvent.click(screen.getByText('主对话'));
    fireEvent.click(screen.getByText('审阅'));
    expect(
      ((await screen.findByRole('textbox')) as HTMLTextAreaElement).value,
    ).toBe('核对结果');
    fireEvent.click(screen.getByText(button));
    await waitFor(() =>
      expect(sendPipelineNodeMessage).toHaveBeenCalledWith(
        'ws',
        'r1',
        '2',
        '核对结果',
        resume,
      ),
    );
    expect(approvePipelineNode).not.toHaveBeenCalled();
  });
  it('任务管理搜索覆盖后续页面与归档，工作流等待优先于待办', async () => {
    (listPipelineRuns as jest.Mock).mockResolvedValue([
      { ...run, taskId: 't1' },
    ]);
    (listTaskCatalog as jest.Mock).mockImplementation(async (_, { q }) =>
      q ? catalogPage([{ taskId: 't2', title: '旧任务', status: 'Archived' }])
        : catalogPage([{ taskId: 't1', title: '新需求', status: 'Backlog' }], 1));
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText(/状态看板 [12]/));
    await screen.findByText('待交接审批');
    expect(screen.queryByText('旧任务')).toBeNull();
    fireEvent.change(screen.getByLabelText('按标题、编号、执行者或结果搜索'), {
      target: { value: '旧任务' },
    });
    await screen.findByText('旧任务');
    expect(screen.queryByText('新需求')).toBeNull();
  });
  it('仅可编辑的主对话能把消息转为草稿，取消不会建单或启动流程', async () => {
    const message = '请修复首页闪退\n返回时触发';
    const view = (readOnly: boolean) => (
      <App><StudioProvider workspaceId="ws" sessionId="s1" loading={false}
        readOnly={readOnly} agents={[]} onCreateWorkspace={jest.fn()}>
        <TaskEditorTabs />
        <UserMessageBubble content={message} createdAt={1000} status="success" formatTime={() => '10:24'} />
      </StudioProvider></App>
    );
    const { rerender } = render(view(true));
    fireEvent.mouseEnter(screen.getByText(/请修复首页闪退/));
    expect(screen.queryByRole('button', { name: '转为任务' })).toBeNull();
    rerender(view(false));
    fireEvent.click(await screen.findByRole('button', { name: '转为任务' }));
    expect((await screen.findByLabelText('标题') as HTMLInputElement).value).toBe('请修复首页闪退');
    expect(EditorView.findFromDOM(await screen.findByRole('textbox', { name: '描述' }))?.state.doc.toString()).toBe(message);
    fireEvent.click(screen.getByText('分类与排期'));
    expect(screen.getByLabelText('缺陷严重度')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: /取\s*消/ }));
    fireEvent.click(await screen.findByRole('button', { name: '放弃修改' }));
    expect(screen.queryByLabelText('标题')).toBeNull();
    expect(createTask).not.toHaveBeenCalled();
    expect(startPipelineRun).not.toHaveBeenCalled();
    expect((request as jest.Mock).mock.calls.some(([url]) => url.endsWith('/launch'))).toBe(false);
  });
  it('只填标题就能创建独立任务，不加载模板、不指定当前对话的智能体', async () => {
    (listPipelineRuns as jest.Mock).mockResolvedValue([]);
    (createTask as jest.Mock).mockResolvedValue({
      workspaceId: 'ws',
      taskId: 'a',
      status: 'Backlog',
      title: '计费口径',
    });
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText('新任务'));
    expect(await screen.findByRole('button', { name: '保存待办' })).toBeTruthy();
    fireEvent.change(await screen.findByLabelText('标题'), {
      target: { value: '计费口径' },
    });
    fireEvent.click(screen.getByRole('button', { name: '保存待办' }));
    await screen.findByRole('button', { name: '概述' });
    fireEvent.click(screen.getByRole('button', { name: '讨论' }));
    await screen.findByRole('textbox', { name: '讨论正文' });
    expect(createTask).toHaveBeenCalledWith('ws', expect.objectContaining({
      title: '计费口径',
      workItemKind: 'requirement',
      description: undefined,
      autoDispatchEnabled: false, preferredAgentId: undefined,
    }));
    expect(listPipelineDefinitions).not.toHaveBeenCalled();
    expect(startPipelineRun).not.toHaveBeenCalled();
  });
  it('工作流完成和取消都不能将未结案任务移入历史', () => {
    const task = { status: 'Backlog' } as TaskDto;
    expect(progress(task, { ...run, status: 4 }).tone).toBe('idle');
    expect(progress(task, { ...run, status: 6 }).tone).toBe('idle');
    expect(progress({ ...task, status: 'Completed' }, run).tone).toBe('done');
    expect(progress(undefined, { ...run, status: 4 }).tone).toBe('done');
  });
  it('从列表和看板进入讨论，跨任务保留草稿，普通留言不触发工作流或邀请', async () => {
    (listPipelineRuns as jest.Mock).mockResolvedValue([]);
    const items = ['费用核对', '工作流重连'].map((title, i) => ({
      workspaceId: 'ws',
      taskId: 'id' + i,
      status: 'Backlog',
      title,
      updatedAtUtc: run.createdAtUtc,
    }));
    (listTaskCatalog as jest.Mock).mockResolvedValue(catalogPage(items));
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText(/状态看板 2/));
    fireEvent.click(await screen.findByText('费用核对'));
    fireEvent.click(await screen.findByRole('button', { name: '讨论' }));
    const field = await screen.findByRole('textbox', { name: '讨论正文' });
    const view = EditorView.findFromDOM(field)!;
    act(() => view.dispatch({ changes: { from: 0, insert: '一条公开留言' } }));
    const composer = field.closest('.ps-write')!;
    fireEvent.click(within(composer as HTMLElement).getByRole('button', { name: '展开大编辑器' }));
    expect(field.closest('.pudding-md-editor')?.getAttribute('data-mode')).toBe('split');
    fireEvent.click(screen.getByRole('button', { name: '退出全屏' }));
    expect(EditorView.findFromDOM(field)).toBe(view);
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText(/层级列表 2/));
    fireEvent.click(await screen.findByLabelText('在标签页打开 工作流重连'));
    fireEvent.click(await screen.findByRole('button', { name: '讨论' }));
    expect(
      EditorView.findFromDOM(await screen.findByRole('textbox', { name: '讨论正文' }))?.state.doc.toString(),
    ).toBe('');
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByLabelText('在标签页打开 费用核对'));
    fireEvent.click(await screen.findByRole('button', { name: '讨论' }));
    expect(
      EditorView.findFromDOM(await screen.findByRole('textbox', { name: '讨论正文' }))?.state.doc.toString(),
    ).toBe('一条公开留言');
    fireEvent.click(screen.getByRole('button', { name: /发\s*表/ }));
    await screen.findByText('处理人');
    const calls = (request as jest.Mock).mock.calls.filter(
      ([, opts]) => opts?.method === 'POST',
    );
    expect(calls).toHaveLength(1);
    expect(calls[0][0]).toBe('/api/workspaces/ws/tasks/id0/discussion');
    expect(calls[0][1].data.get('content')).toBe('一条公开留言');
    expect(calls[0][1].data.has('mention')).toBe(false);
    expect(startPipelineRun).not.toHaveBeenCalled();
    expect(sendPipelineNodeMessage).not.toHaveBeenCalled();
  });
  it('场景 4：详情验收保留服务端缺口提示，编辑状态没有已完成', async () => {
    const task = { taskId: 't4', title: '真机验收', status: 'Ready', version: 3, priority: 'p1',
      allowedTransitions: ['Completed', 'Deferred'], updatedAtUtc: run.createdAtUtc };
    (listPipelineRuns as jest.Mock).mockResolvedValue([]);
    (listTaskCatalog as jest.Mock).mockResolvedValue(catalogPage([task]));
    const message = '还差 1 项未达标，缺少可追溯的真机实测记录。';
    (getTask as jest.Mock).mockResolvedValue(task);
    let rejected = false;
    (request as jest.Mock).mockImplementation(async (url: string) =>
      url.endsWith('/deliverables') ? delivery('t4', 3, rejected ? { gap: message } : { ...receipt, deliveryVersion: 3 }) :
        url.endsWith('/inbox') ? { isComplete: true, items: [] } : { items: [] });
    (taskConclusionAction as jest.Mock).mockRejectedValueOnce({
      response: { status: 409, data: { code: 'completion_requires_gate', message } },
    });
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText(/层级列表 1/));
    fireEvent.click(await screen.findByLabelText('在标签页打开 ' + task.title));
    fireEvent.click(await screen.findByRole('button', { name: '验收完成' }));
    rejected = true;
    fireEvent.click(await screen.findByText('确认验收'));
    await screen.findByText(message);
    expect(taskConclusionAction).toHaveBeenCalledWith('ws', 't4', 'accept', 3, 'receipt-4');
    expect(updateTask).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: '查看缺口' }));
    expect((await screen.findByRole('region', { name: '验收缺口' })).textContent).toContain('真机实测');
    expect(screen.getByRole('button', { name: '交付与验收', pressed: true })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '编辑任务' }));
    const status = await screen.findByRole('combobox', { name: '任务状态' });
    fireEvent.mouseDown(status.closest('.ant-select')!.querySelector('.ant-select-selector')!);
    await waitFor(() => expect(document.querySelectorAll('.ant-select-item-option').length).toBeGreaterThan(0));
    expect(Array.from(document.querySelectorAll('.ant-select-item-option')).map(e => e.textContent)).not.toContain('已完成');
  });

  it('默认展示任务概述，切换讨论与标题回到概述，关闭保留记录，重开回到待办', async () => {
    const task = {
      taskId: 't1',
      title: '结案核对',
      status: 'Backlog',
      description: '关闭说明',
      version: 7,
      updatedAtUtc: run.createdAtUtc,
    };
    const closed = { ...task, status: 'Closed', version: 8 };
    expect(progress(closed as TaskDto, run as Run)).toEqual({
      tone: 'done',
      label: '已关闭',
    });
    (listPipelineRuns as jest.Mock).mockResolvedValue([]);
    (listTaskCatalog as jest.Mock).mockResolvedValue(catalogPage([task]));
    (closeTask as jest.Mock).mockResolvedValue(closed);
    (reopenTask as jest.Mock).mockResolvedValue({ ...task, version: 9 });
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText(/层级列表 1/));
    fireEvent.click(await screen.findByLabelText('在标签页打开 ' + task.title));
    await screen.findByText(task.description);
    fireEvent.click(screen.getByRole('button', { name: '讨论' }));
    expect(screen.queryByText(task.description)).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: task.title }));
    await screen.findByText(task.description);
    (updateTask as jest.Mock).mockResolvedValue({
      ...task,
      title: '结案核对（已更新）',
      description: '新的 Markdown 描述',
      version: 8,
    });
    fireEvent.click(screen.getByRole('button', { name: /编辑概述/ }));
    fireEvent.change(await screen.findByLabelText('标题'), {
      target: { value: '结案核对（已更新）' },
    });
    const body = EditorView.findFromDOM(await screen.findByRole('textbox', { name: '描述' }))!;
    act(() => body.dispatch({ changes: { from: 0, to: body.state.doc.length, insert: '新的 Markdown 描述' } }));
    fireEvent.click(screen.getByRole('button', { name: '保存修改' }));
    await screen.findByText('新的 Markdown 描述');
    expect(updateTask).toHaveBeenCalledWith('ws', 't1', expect.objectContaining({
      expectedVersion: 7, title: '结案核对（已更新）', description: '新的 Markdown 描述',
    }));
    fireEvent.click(screen.getByRole('button', { name: '更多任务操作' }));
    fireEvent.click(await screen.findByText('关闭任务'));
    expect(closeTask).not.toHaveBeenCalled();
    fireEvent.click(await screen.findByText('确认关闭'));
    await screen.findByText('请填写关闭原因。');
    expect(closeTask).not.toHaveBeenCalled();
    fireEvent.change(screen.getByLabelText('关闭原因'), { target: { value: '计划取消' } });
    fireEvent.click(screen.getByText('确认关闭'));
    await screen.findByText('已关闭');
    expect(closeTask).toHaveBeenCalledWith('ws', 't1', { expectedVersion: 8, reason: '计划取消' });
    expect(screen.queryByRole('button', { name: '启动工作流' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '更多任务操作' }));
    fireEvent.click(await screen.findByText('重新打开'));
    await screen.findByText('待办');
    expect(reopenTask).toHaveBeenCalledWith('ws', 't1', { expectedVersion: 8 });
    expect(startPipelineRun).not.toHaveBeenCalled();
  });

  it('待我确认直接定位审批，切回讨论不会审批或继续', async () => {
    const t = {
      workspaceId: 'ws',
      taskId: 't1',
      title: '独立审阅',
      status: 'Backlog',
      updatedAtUtc: run.createdAtUtc,
    };
    (listTaskCatalog as jest.Mock).mockResolvedValue(catalogPage([t]));
    (listPipelineRuns as jest.Mock).mockResolvedValue([
      { ...run, taskId: 't1' },
    ]);
    (getTask as jest.Mock).mockResolvedValue(t);
    (getPipelineRun as jest.Mock).mockResolvedValue({ ...run, taskId: 't1' });
    mockInbox([{
      ...t, priority: 'p1', requests: [{ kind: 'handoff', reason: '确认方案', sinceUtc: run.createdAtUtc,
        runId: 'r1', nodeId: '2' }],
    }]);
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText(/待我确认 [1-9]/));
    fireEvent.click(await screen.findByText('去审批 ›'));
    await screen.findByText('确认交接');
    fireEvent.click(screen.getByText('讨论'));
    await screen.findByRole('textbox', { name: '讨论正文' });
    expect(approvePipelineNode).not.toHaveBeenCalled();
    expect(sendPipelineNodeMessage).not.toHaveBeenCalled();
  });
  const inboxRow = (id: string, kind: string, reason: string, extra = {}) => ({
    taskId: id, title: '审批任务' + id, priority: 'p1', version: 4,
    requests: [{ kind, reason, sinceUtc: run.createdAtUtc, ...extra }],
  });

  it('场景 3：不加载更多即可打开第 51 张卡和 50 次运行之外的两个指定节点', async () => {
    const rows = [
      inboxRow('51', 'start', '批准启动', { runId: 'new', nodeId: '3', attempt: 1 }),
      inboxRow('1', 'handoff', '批准交接', { runId: 'old', nodeId: '2', attempt: 1 }),
    ];
    (request as jest.Mock).mockImplementation(async (url: string) =>
      url.endsWith('/inbox') ? { isComplete: true, items: rows } :
        url.endsWith('/history') ? { events: [], assignments: [] } : { items: [] });
    const card = (taskId: string) => ({ taskId, workspaceId: 'ws', title: '任务' + taskId,
      version: 4, status: 'Backlog', updatedAtUtc: run.createdAtUtc });
    (getTask as jest.Mock).mockImplementation(async (_, id) => card(id));
    // 列表首屏只取 50 张，独立的缺陷统计会以更大的页长请求同一目录。
    const cards = Array.from({ length: 51 }, (__, i) => card(String(i + 1)));
    (listTaskCatalog as jest.Mock).mockImplementation(async (_, { limit }) =>
      catalogPage(cards.slice(0, limit), 0, cards.length));
    (listPipelineRuns as jest.Mock).mockResolvedValue(
      Array.from({ length: 50 }, (_, i) => ({ ...run, runId: 'recent' + i, taskId: '1' })));
    (getPipelineRun as jest.Mock).mockImplementation(async (_, id) => ({
      ...run, runId: id, taskId: id === 'new' ? '51' : '1',
      nodes: run.nodes.map((n, i) => ({ ...n, status: i === 3 ? 2 : n.status, attempt: 1 })),
    }));
    render(tree());
    for (const [i, label] of ['确认启动', '确认交接'].entries()) {
      await act(async () => { fireEvent.click(screen.getByText('管理')); });
      fireEvent.click(await screen.findByText('待我确认 2'));
      expect(listTaskCatalog).toHaveBeenCalledWith('ws', expect.objectContaining({ limit: 50 }));
      expect((listTaskCatalog as jest.Mock).mock.calls.some(([, p]) => p.cursor)).toBe(false);
      const requestCard = (await screen.findAllByRole('article', { name: '待我确认' }))[i];
      fireEvent.click(within(requestCard).getByText(rows[i].title));
      await screen.findByText(label);
      expect(getPipelineRun).toHaveBeenCalledWith('ws', i ? 'old' : 'new');
    }
    expect((listTaskCatalog as jest.Mock).mock.calls.some(([, p]) => p.cursor)).toBe(false);
    expect(approvePipelineNode).not.toHaveBeenCalled();
  });

  it.each(['当前版', '旧提醒'])('阶段待审从收件箱定位交付物，概述沿用同一份审阅凭据（%s）', async kind => {
    const proof = { stageId: 's1', stageKey: 'plan', stageVersion: 8, round: 2, deliveryId: 'd2' };
    const row = inboxRow('review', 'stage', '请审阅规划', {
      ...proof, runId: 'unrelated', nodeId: 'n', deliveryId: kind === '旧提醒' ? 'old' : 'd2',
    });
    const task = { ...row, workspaceId: 'ws', status: 'Waiting', dispatchPolicyTemplateId: 'standard_dev_6' };
    mockInbox([row]);
    (getTask as jest.Mock).mockResolvedValue(task);
    const fallback = (request as jest.Mock).getMockImplementation()!;
    (request as jest.Mock).mockImplementation(async (url: string, options: unknown) =>
      url.endsWith('/review/room') ? {
        task, checklistsByStageId: {}, recentTimeline: [], stages: [
          { stageId: 's0', stageKey: 'research', status: 'passed', version: 3, round: 1 },
          { ...proof, status: 'waiting_human', version: 8, delivery: { summary: '第 2 轮规划内容' } },
        ],
      } : url.endsWith('/review/deliverables') ? delivery('review', 4) : fallback(url, options));
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText('待我确认 1'));
    fireEvent.click(await screen.findByText('审阅阶段交付 ›'));
    await screen.findByRole('button', { name: '交付与验收', pressed: true });
    await screen.findByText('第 2 轮规划内容');
    expect(screen.getByRole('button', { name: /规划/, pressed: true })).toBeTruthy();
    expect(screen.queryByRole('region', { name: '待处理请求' })).toBeNull();
    expect(getPipelineRun).not.toHaveBeenCalledWith('ws', 'unrelated');
    if (kind === '旧提醒') {
      expect(screen.queryAllByText(/同意，进入下一步|否决 \/ 打回/)).toHaveLength(0);
      fireEvent.click(screen.getByRole('button', { name: '概述' }));
      await screen.findByText('查看最新交付');
      expect(screen.queryByText(/同意，进入下一步/)).toBeNull();
      fireEvent.click(screen.getByRole('button', { name: '交付与验收' }));
      fireEvent.click(await screen.findByText('查看最新交付'));
    }
    const pass = await screen.findByText(/同意，进入下一步/);
    expect((request as jest.Mock).mock.calls.some(([url]) => /\/(decide|rollback|confirm)\b/.test(url))).toBe(false);
    await act(async () => { fireEvent.click(pass); });
    expect(request).toHaveBeenCalledWith('/api/workspaces/ws/tasks/review/stages/s1/decide',
      expect.objectContaining({ data: { decision: 'passed', expectedTaskVersion: 4, expectedVersion: 8, deliveryId: 'd2' } }));
  });

  it('回复问题在概述展示原步骤的决策区，同卡次要请求合并计数', async () => {
    const row = inboxRow('a', 'reply', '周报发给谁？', { runId: 'r1', nodeId: '3', attempt: 1 });
    row.requests.push(inboxRow('a', 'start', '审批另一节点').requests[0]);
    mockInbox([row]);
    (getTask as jest.Mock).mockResolvedValue({ ...row, workspaceId: 'ws', status: 'Backlog' });
    (getPipelineRun as jest.Mock).mockResolvedValue({ ...run, taskId: 'a',
      nodes: run.nodes.map((n, i) => i === 3 ? { ...n, status: 7, attempt: 1, lastQuestionForHuman: '周报发给谁？' } : n) });
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText('待我确认 1'));
    expect(screen.getByText('另有 1 项')).toBeTruthy();
    fireEvent.click(screen.getByText('回复问题 ›'));
    const panel = within(await screen.findByRole('region', { name: '待处理请求' }));
    expect(screen.getByRole('button', { name: '概述', pressed: true })).toBeTruthy();
    expect(panel.getByText('回复并继续')).toBeTruthy();
    expect(panel.getByText('周报发给谁？')).toBeTruthy();
    expect(panel.getByRole('textbox', { name: '补充信息' })).toBeTruthy();
    expect(screen.queryByText('终止工作流')).toBeNull();
    expect(sendPipelineNodeMessage).not.toHaveBeenCalled();
  });

  it('同一节点已重试，禁止把旧审批链接套到新请求', async () => {
    const row = inboxRow('v', 'handoff', '确认交接', { runId: 'changed', nodeId: '2', attempt: 1 });
    mockInbox([row]);
    (getTask as jest.Mock).mockResolvedValue({ ...row, workspaceId: 'ws', status: 'Backlog' });
    (getPipelineRun as jest.Mock).mockResolvedValue({ ...run, taskId: 'v', runId: 'changed',
      nodes: run.nodes.map((n) => ({ ...n, attempt: 2 })) });
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText(/待我确认 [1-9]/));
    fireEvent.click(await screen.findByText(row.title));
    await screen.findByText(/这项请求已变化/);
    expect(screen.queryByText('确认交接')).toBeNull();
    expect(approvePipelineNode).not.toHaveBeenCalled();
  });

  it('同一步骤同一轮出现新问题，旧的恢复提醒不能继续执行', async () => {
    const row = inboxRow('stale', 'reply', '执行期间服务重启，请核对已产生的结果后恢复。',
      { runId: 'paused', nodeId: '3', attempt: 2, completedSteps: 2 });
    mockInbox([row]);
    (getTask as jest.Mock).mockResolvedValue({ ...row, workspaceId: 'ws', status: 'InProgress' });
    (getPipelineRun as jest.Mock).mockResolvedValue({ ...run, taskId: 'stale', runId: 'paused',
      nodes: [{ ...run.nodes[3], attempt: 2, status: 7, updatedAtUtc: run.updatedAtUtc }] });
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText('待我确认 1'));
    fireEvent.click(await screen.findByText('查看恢复选项'));
    await screen.findByText(/这项请求已变化/);
    expect(screen.queryByText('已核对，继续执行')).toBeNull();
    expect((request as jest.Mock).mock.calls.some(([url]) => url.includes('/confirm/'))).toBe(false);
  });

  it.each(['accept', 'gap'])('直达本次交付或缺失材料和补交人 %s', async (kind) => {
    const row = inboxRow('d', kind, kind === 'accept' ? '请签收' : '缺少真机实测记录',
      { requestId: kind === 'accept' ? 'receipt-4' : undefined, evidenceRefs: ['file:stale.md'], agentId: '小林' });
    (request as jest.Mock).mockImplementation(async (url: string) =>
      url.endsWith('/inbox') ? { isComplete: true, items: [row] } :
      url.endsWith('/deliverables') ? delivery('d', 4, kind === 'accept' ? receipt : { gap: '缺少真机实测记录' }) :
        { items: [] });
    (getTask as jest.Mock).mockResolvedValue({ ...row, workspaceId: 'ws', status: 'NeedsReview' });
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText(/待我确认 [1-9]/));
    fireEvent.click(await screen.findByText(row.title));
    await screen.findByRole('button', { name: '交付与验收', pressed: true });
    const panel = within(await screen.findByRole('region', { name: '本次交付' }));
    expect(screen.queryByText('stale.md')).toBeNull();
    if (kind === 'accept') {
      expect(panel.getByRole('button', { name: 'report-v4.md' })).toBeTruthy();
      expect(screen.getByRole('button', { name: '验收完成' })).toBeTruthy();
    } else {
      expect(panel.getByText('缺少真机实测记录')).toBeTruthy();
      expect(screen.getByText(/请由 小林 补交/)).toBeTruthy();
    }
  });

  const openCard = async (extra: object, snapshot: object, history: object = { assignments: [], events: [] }) => {
    const task = { taskId: 'd', workspaceId: 'ws', priority: 'p1', version: 4, title: '交付核对',
      preferredAgentId: '首选甲', status: 'NeedsReview', updatedAtUtc: run.createdAtUtc,
      executionView: { boardBucket: 'Waiting', isComplete: true, activeExecutions: [] }, ...extra };
    (listTaskCatalog as jest.Mock).mockResolvedValue({ ...catalogPage([task]), items: [task] });
    (getTask as jest.Mock).mockResolvedValue(task);
    (request as jest.Mock).mockImplementation(async (url: string, opts) => {
      if (url.endsWith('/inbox')) return { isComplete: true, items: [] };
      if (url.endsWith('/history')) return history;
      if (url.endsWith('/deliverables')) {
        const full = delivery('d', 4, snapshot);
        return opts.params.includePosts ? full : { ...full, posts: undefined };
      }
      return { items: [{ commentId: 'recent', content: '仅讨论页可见', sequence: 60, authorKind: 'user' }], before: 60 };
    });
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText('层级列表 1'));
    fireEvent.click(await screen.findByLabelText('在标签页打开 ' + task.title));
    await screen.findByRole('region', { name: '任务概述' });
    return within(screen.getByRole('banner'));
  };

  it('普通待办只保留一个完成主按钮，未执行时不显示停止执行', async () => {
    const header = await openCard({ status: 'Backlog',
      executionView: { boardBucket: 'Ready', isComplete: true, activeExecutions: [] } },
      { canCompleteTodo: true, canStopExecution: false });
    expect(await header.findByRole('button', { name: '✓ 标记完成' })).toBeTruthy();
    expect(screen.getByRole('banner').querySelectorAll('.ant-btn-primary')).toHaveLength(1);
    expect(header.getByText('待办')).toBeTruthy();
    fireEvent.click(header.getByRole('button', { name: '更多任务操作' }));
    await screen.findByRole('menuitem', { name: '关闭任务' });
    expect(screen.queryByRole('menuitem', { name: '停止执行' })).toBeNull();
  });

  it('详情分清首选与待接手，发言人数取全量且低频操作仅在更多菜单', async () => {
    const header = await openCard({ status: 'Assigned', activeAssignmentId: 'a',
      executionView: { boardBucket: 'Ready', isComplete: true, assignedPendingAgent: '乙', activeExecutions: [] } },
      { participants: 7 });
    expect(header.getByText('已派给 乙 · 待接手')).toBeTruthy();
    expect(header.queryByText(/首选甲/)).toBeNull();
    expect(header.getByRole('button', { name: '编辑任务' })).toBeTruthy();
    expect(header.queryByText('关闭任务')).toBeNull();
    expect((await header.findByRole('button', { name: '讨论' })).textContent).toContain('7 人');
    fireEvent.click(header.getByText(/展开技术信息/));
    expect(header.getByText(/首选甲/)).toBeTruthy();
    fireEvent.click(header.getByRole('button', { name: '讨论' }));
    await screen.findByText(/普通留言不会自动派单或审批/);
  });

  it('全量交付独立于讨论切片，已核验、候选和普通附件分组，直接进入本版', async () => {
    const header = await openCard({}, { ...receipt, posts: [
      { commentId: 'old1', content: '第 1 条候选', deliverable: true, authorKind: 'agent', authorId: '乙' },
      { commentId: 'old2', content: '第 2 条附件', deliverable: false, fileName: '数据.txt', fileSize: 100 },
    ] });
    fireEvent.click(await header.findByRole('button', { name: /查看交付 v4/ }));
    const panel = await screen.findByRole('region', { name: '本次交付' });
    expect(screen.queryByRole('region', { name: '任务概述' })).toBeNull();
    expect(panel.textContent).toMatch(/已核验交付.*report-v4.md.*待核验候选.*第 1 条候选.*普通附件.*数据.txt/);
    expect(panel.textContent).not.toContain('仅讨论页可见');
    expect(request).toHaveBeenCalledWith('/api/workspaces/ws/tasks/d/deliverables',
      expect.objectContaining({ params: { includePosts: true } }));
    expect(screen.queryByText('加载更早的讨论')).toBeNull();
    expect(screen.getByRole('banner').querySelectorAll('.ant-btn-primary')).toHaveLength(1);
  });

  it.each(['NeedsReview', 'Blocked'])('负责人回复与验收分开显示，旧指派不会再误报等待开工 %s', async (status) => {
    const ownerReply = { assignmentId: 'a', agentId: 'crew.a', startedAtUtc: run.createdAtUtc, completedAtUtc: run.createdAtUtc };
    const header = await openCard({
      status, preferredAgentId: 'crew.a',
      executionView: { boardBucket: status === 'Blocked' ? 'Attention' : 'Waiting', isComplete: true, activeExecutions: [], ownerReply },
    }, { gap: '缺少报告', unclaimedAgentId: 'crew.a' }, {
      assignments: [{ attemptId: 'a', attemptNumber: 1, agentId: 'crew.a', createdAtUtc: run.createdAtUtc,
        status: status === 'Blocked' ? 'Failed' : 'Completed' }],
      events: [], rounds: [{ assignmentId: 'a', boundAtUtc: run.createdAtUtc }],
    });
    expect(await header.findByRole('button', { name: '查看负责人回复' })).toBeTruthy();
    expect(header.getByText(status === 'Blocked' ? '指派异常' : '待复核')).toBeTruthy();
    expect(header.queryByText(/待接手/)).toBeNull();
    expect(header.queryByRole('button', { name: '查看缺口' })).toBeNull();
    fireEvent.click(header.getByText('执行进展'));
    expect(await screen.findByText(/第 1 次 · 负责人已回复/)).toBeTruthy();
    expect(screen.queryByText(/等待开工/)).toBeNull();
    expect(screen.getByText(/本次由负责人直接处理/)).toBeTruthy();
    expect(taskConclusionAction).not.toHaveBeenCalled();
  });

  it('未接手的旧指派可以单独撤回，不能停止其他执行或直接签收', async () => {
    const header = await openCard({ acceptanceCriteria: '批量启用', activeAssignmentId: 'a' },
      { gap: '指派尚未认领', unclaimedAgentId: '乙', withdrawableAssignmentId: 'a',
        posts: [{ commentId: 'p', deliverable: true, content: '已交付', authorKind: 'agent', authorId: '乙' }] });
    expect(await header.findByText('已派给 乙 · 待接手')).toBeTruthy();
    fireEvent.click(header.getByRole('button', { name: '查看缺口' }));
    const gap = within(await screen.findByRole('region', { name: '验收缺口' }));
    expect(header.queryByRole('button', { name: '查看缺口' })).toBeNull();
    expect(gap.queryByText('补充验收标准')).toBeNull();
    expect(gap.queryByText('提交最新交付验收')).toBeNull();
    fireEvent.click(gap.getByRole('button', { name: '撤回未认领指派' }));
    (request as jest.Mock).mockRejectedValueOnce(new Error('conflict'));
    fireEvent.click(await screen.findByRole('button', { name: '确认撤回' }));
    await screen.findByText('未确认操作结果，任务或交付物可能已变化。');
    expect(request).toHaveBeenCalledWith('/api/workspaces/ws/tasks/d/withdraw-assignment',
      expect.objectContaining({ method: 'POST', data: { expectedVersion: 4, expectedAssignmentId: 'a' } }));
    expect(taskConclusionAction).not.toHaveBeenCalled();
  });

  it('只提交后台指定的本版交付，提前说明未配置的检查', async () => {
    const header = await openCard({ acceptanceCriteria: '批量启用' },
      { gap: '缺少报告', submittableDeliverableId: 'p', automaticChecksConfigured: false,
        posts: [{ commentId: 'p', deliverable: true, content: '已交付', authorKind: 'agent', authorId: '乙' }] });
    fireEvent.click(await header.findByRole('button', { name: '查看缺口' }));
    fireEvent.click(await screen.findByRole('button', { name: '提交最新交付验收' }));
    expect(await screen.findByText(/本任务尚未配置自动验收规则/)).toBeTruthy();
    (request as jest.Mock).mockResolvedValueOnce({ gateRunId: 'gate' });
    fireEvent.click(await screen.findByRole('button', { name: '确认提交' }));
    await waitFor(() => expect(request).toHaveBeenCalledWith('/api/workspaces/ws/tasks/d/submit-verification',
      expect.objectContaining({ method: 'POST', data: { expectedVersion: 4, deliverableId: 'p' } })));
    expect(header.queryByText('验收完成')).toBeNull();
    expect(taskConclusionAction).not.toHaveBeenCalled();
  });

  it('服务重启后详情与交付页指向同一决定，查看记录或前往停止都不会提交回复', async () => {
    const reply = { kind: 'reply', runId: 'paused', nodeId: '3', attempt: 2, sinceUtc: run.createdAtUtc,
      stepTitle: '修复代码', completedSteps: 2, reason: '执行期间服务重启，请核对已产生的结果后恢复。' };
    const paused = { ...run, taskId: 'd', runId: 'paused', status: 'awaitingHumanInput',
      nodes: run.nodes.map(n => n.nodeId === '3' ? { ...n, status: 7, attempt: 2, updatedAtUtc: run.createdAtUtc } : n) };
    (listPipelineRuns as jest.Mock).mockResolvedValue([paused]);
    (getPipelineRun as jest.Mock).mockResolvedValue(paused);
    const header = await openCard({ status: 'InProgress', executionView: {
      boardBucket: 'Waiting', hasWaitingRequest: true, isComplete: true, activeExecutions: [],
    } }, { requests: [reply], gap: '还差 3 项未达标，仍有执行在运行，请先停止执行。' });
    const direct = await screen.findByRole('region', { name: '待处理请求' });
    expect(direct.textContent).toContain('本次运行已完成 2 个步骤');
    fireEvent.click(header.getByRole('button', { name: '交付与验收' }));
    const panel = within(await screen.findByRole('region', { name: '本次交付' }));
    expect(panel.getByText(/等待人工确认/)).toBeTruthy();
    expect(panel.getByText(/查看已有交付材料/).closest('details')?.open).toBe(false);
    expect(document.body.textContent).not.toMatch(/暂无本版检查报告|还差 3 项|请先停止执行|暂无待核验材料|暂无普通附件/);
    fireEvent.click(panel.getByText('前往确认'));
    const summary = within(await screen.findByRole('region', { name: '待处理请求' }));
    expect(summary.getByText('已核对，继续执行')).toBeTruthy();
    expect(summary.getByText(/如需停止本次运行/)).toBeTruthy();
    fireEvent.click(summary.getByText('查看执行记录'));
    await screen.findByText('终止工作流');
    expect(cancelPipelineRun).not.toHaveBeenCalled();
    expect((request as jest.Mock).mock.calls.some(([url]) => url.includes('/confirm/'))).toBe(false);
  });

  it('执行中不催验收，已交材料和普通附件仍可核对', async () => {
    const post = { authorKind: 'user', createdAtUtc: run.createdAtUtc, fileSize: 0 };
    const header = await openCard({ status: 'InProgress', executionView: { isComplete: true, boardBucket: 'Running',
      activeExecutions: [{ runId: 'active', nodeId: '3' }] } }, {
      gap: '还差 2 项未达标', posts: [
        { ...post, commentId: 'a', deliverable: true, content: '第一版周报' },
        { ...post, commentId: 'b', deliverable: false, content: '附录内容' },
      ],
    });
    fireEvent.click(header.getByRole('button', { name: '交付与验收' }));
    const panel = within(await screen.findByRole('region', { name: '本次交付' }));
    expect(panel.getByText(/任务正在执行/)).toBeTruthy();
    expect(panel.queryByText(/未达标/)).toBeNull();
    expect(panel.getByText('第一版周报')).toBeTruthy();
    expect(panel.getByText('附录内容')).toBeTruthy();
  });

  it('已有标准但缺实测时展示缺口，不提示重复填写或签收', async () => {
    const header = await openCard({ acceptanceCriteria: '实测' },
      { gap: '缺少可追溯的真机实测记录，合成模拟不能替代' });
    fireEvent.click(await header.findByRole('button', { name: '查看缺口' }));
    const gap = await screen.findByRole('region', { name: '验收缺口' });
    expect(gap.textContent).toContain('真机实测');
    expect(screen.queryByRole('button', { name: '验收完成' })).toBeNull();
    expect(within(gap).queryByRole('button', { name: '补充验收标准' })).toBeNull();
    expect(within(gap).getByRole('button', { name: '查看执行记录' })).toBeTruthy();
    expect(taskConclusionAction).not.toHaveBeenCalled();
  });

  it('缺少验收标准时可以直接补充', async () => {
    const header = await openCard({ acceptanceCriteria: '  ' }, { gap: '缺少标准' });
    fireEvent.click(await header.findByRole('button', { name: '查看缺口' }));
    fireEvent.click(await screen.findByRole('button', { name: '补充验收标准' }));
    await screen.findByRole('textbox', { name: '验收标准' });
    expect(taskConclusionAction).not.toHaveBeenCalled();
  });

  it('绑定目标机检直达本版检查，等待期间无法签收', async () => {
    const header = await openCard({ status: 'InProgress', activeAssignmentId: 'a' },
      { checking: true, gap: '等待本版检查完成', deliveryVersion: 4 });
    fireEvent.click(await header.findByRole('button', { name: '等待机检完成' }));
    const deliveryPanel = await screen.findByRole('region', { name: '本次交付' });
    expect(deliveryPanel.textContent).toContain('等待本版检查完成');
    expect(header.queryByText('验收完成')).toBeNull();
  });

  it('机检直达在飞节点，整卡实际执行者与首选分离', async () => {
    const current = { ...run, taskId: 'd', runId: 'checking', status: 0,
      nodes: run.nodes.map((n, i) => ({ ...n, status: i === 4 ? 6 : 10 })) };
    (listPipelineRuns as jest.Mock).mockResolvedValue([{ ...run, taskId: 'd' }, current]);
    (getPipelineRun as jest.Mock).mockResolvedValue(current);
    const header = await openCard({ executionView: { isComplete: true, boardBucket: 'Running',
      activeExecutions: [{ agentId: '执行乙', runId: 'checking', nodeId: '4', verifying: true, step: '回归验证' }] } },
      { gap: '仍有执行在运行' });
    expect(header.getByText(/实际执行 · 执行乙/)).toBeTruthy();
    expect(header.queryByText(/首选甲/)).toBeNull();
    fireEvent.click(header.getByRole('button', { name: '等待机检完成' }));
    await screen.findByRole('button', { name: '执行进展', pressed: true });
    await waitFor(() => expect(document.querySelector('.ps-row .ps-hint')?.textContent).toBe('验证中'));
    expect(header.getByText('执行中')).toBeTruthy();
    expect(header.queryByText('验收完成')).toBeNull();
    expect(approvePipelineNode).not.toHaveBeenCalled();
  });

  it('同版本凭据被替换时不签收旧提醒，不展示缓存的证据', async () => {
    const row = inboxRow('d', 'accept', '签收旧报告', { requestId: 'old', evidenceRefs: ['file:old.md'] });
    (request as jest.Mock).mockImplementation(async (url: string) =>
      url.endsWith('/inbox') ? { isComplete: true, items: [row] } :
        url.endsWith('/deliverables') ? delivery('d', 4, receipt) : { items: [] });
    (getTask as jest.Mock).mockResolvedValue({ ...row, workspaceId: 'ws', status: 'NeedsReview' });
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText(/待我确认 [1-9]/));
    const reminder = await screen.findByText('查看交付 ›');
    await act(async () => { fireEvent.click(reminder); });
    await screen.findByText(/本次交付已变化/);
    expect(screen.queryByText('old.md')).toBeNull();
    expect(screen.queryByRole('button', { name: '验收完成' })).toBeNull();
  });

  it('交付同步不完整时提供重试，不显示假空或验收入口', async () => {
    const header = await openCard({}, { ...receipt, isComplete: false });
    await header.findByText(/展开技术信息/);
    await screen.findByRole('button', { name: '重新核对' });
    expect(header.queryByText('验收完成')).toBeNull();
    expect(screen.queryByText(/暂无交付物/)).toBeNull();
  });

  it('活动按来源筛选，工作流与验收事件保留时间和原因', async () => {
    const header = await openCard({}, {}, {
      assignments: [],
      events: [{ eventId: 'closed', kind: 'task.closed', decisionCode: 'closed: 计划调整', createdAtUtc: run.createdAtUtc }],
      workflow: [{ eventId: '1', actor: '乙', title: '流程', summary: '已确认交接', occurred: Date.parse(run.createdAtUtc) }],
      checks: [{ checkRecordId: 'c', criterionId: '产物', iterationNo: 3, status: 'finished', updatedAtUtc: run.createdAtUtc }],
    });
    fireEvent.click(header.getByRole('button', { name: '活动记录' }));
    const activity = within(await screen.findByRole('region', { name: '活动记录' }));
    await activity.findByText(/已确认交接/);
    expect(activity.getByText(/计划调整/)).toBeTruthy();
    fireEvent.mouseDown(activity.getByRole('combobox', { name: '活动来源' }).closest('.ant-select')!.querySelector('.ant-select-selector')!);
    await waitFor(() => expect(document.querySelectorAll('.ant-select-item-option')).toHaveLength(5));
    fireEvent.click(document.querySelectorAll('.ant-select-item-option')[4]);
    expect(activity.queryByText(/已确认交接/)).toBeNull();
    expect(activity.getByText(/第 3 轮 · 产物 · 检查结束/)).toBeTruthy();
  });

  it('交付空态可到执行记录，执行空态可启动工作流', async () => {
    (listPipelineRuns as jest.Mock).mockResolvedValue([]);
    const header = await openCard({ status: 'Backlog' }, {});
    fireEvent.click(header.getByRole('button', { name: '交付与验收' }));
    fireEvent.click(await screen.findByText('暂无交付物，可前往执行记录查看进展'));
    await screen.findByRole('button', { name: '执行进展', pressed: true });
    expect(await screen.findByText('启动工作流')).toBeTruthy();
    expect(startPipelineRun).not.toHaveBeenCalled();
  });

  it('看板提醒绕过概述，直接到本次验收缺口', async () => {
    const row = inboxRow('d', 'gap', '补齐实测', { agentId: '乙' });
    (request as jest.Mock).mockImplementation(async (url: string) =>
      url.endsWith('/inbox') ? { isComplete: true, items: [row] } :
        url.endsWith('/deliverables') ? delivery('d', 4, { gap: '缺少现场实测' }) : { items: [] });
    const task = { ...row, workspaceId: 'ws', updatedAtUtc: run.createdAtUtc, status: 'NeedsReview' };
    (listTaskCatalog as jest.Mock).mockResolvedValue(catalogPage([task], 1));
    (getTask as jest.Mock).mockResolvedValue(task);
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText('状态看板 1'));
    fireEvent.click(await screen.findByText(/待我确认 [1-9]/));
    const reminder = await screen.findByText('查看验收缺口 ›');
    await act(async () => { fireEvent.click(reminder); });
    expect(screen.getByRole('button', { name: '交付与验收', pressed: true })).toBeTruthy();
    const gap = await screen.findByRole('region', { name: '验收缺口' });
    expect(gap.textContent).toContain('缺少现场实测');
    expect(gap.textContent).toContain('请由 乙 补交');
  });

  it('工具审批只在明确选择后提交绑定请求', async () => {
    const row = inboxRow('tool', 'tool', '是否发布？', { sessionId: 'bound', requestId: 'a3' });
    mockInbox([row]);
    (getTask as jest.Mock).mockResolvedValue({ ...row, workspaceId: 'ws', status: 'InProgress' });
    render(tree());
    await act(async () => { fireEvent.click(screen.getByText('管理')); });
    fireEvent.click(await screen.findByText(/待我确认 [1-9]/));
    fireEvent.click(await screen.findByText(row.title));
    await screen.findByText('仅允许这一次');
    expect(decideSessionApproval).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: /拒\s*绝/ }));
    expect(decideSessionApproval).toHaveBeenCalledWith('bound', { approvalId: 'a3', decision: 'deny' });
  });

  it('交接卡展示产物与实测记录，保留下一棒指令', () => {
    const record = { ...run, handoffs: [{ runId: run.runId, fromNodeId: '0', status: 'committed',
      summaryMarkdown: '完成范围核对', changedFiles: ['file.cs'], headCommitSha: 'ab12345',
      downstreamMessageMarkdown: '请复测边界条件' }] } as unknown as Run;
    render(<NodeConversation run={record} node={{ ...run.nodes[0], lastVerificationSummary: '结果已复核' }}
      studio={{ agents: [] } as unknown as import('./useStudioState').Studio} />);
    const card = within(screen.getByLabelText('交接卡'));
    for (const label of ['目标完成度', '关键产物', '验证实录', '风险与下一步',
      '完成范围核对', 'ab12345', '结果已复核', '请复测边界条件'])
      expect(card.getByText(label)).toBeTruthy();
  });

  it('从可视化剧本预览直接发起所选工作流', async () => {
    (listPipelineDefinitions as jest.Mock).mockResolvedValue(['direct', 'review', 'parallel'].map(id => ({
      graphId: 'pudding-playbook-' + id, title: '内置-' + id, objective: '交接并确认',
      document: { nodes: [{ nodeId: 'work', title: '实施', objective: '完成修改' }], edges: [] },
    })));
    (createTask as jest.Mock).mockResolvedValue({ taskId: 't1', title: '核对清单' });
    (startPipelineRun as jest.Mock).mockResolvedValue(run);
    render(tree());
    fireEvent.click(screen.getByText('发起'));
    fireEvent.change(await screen.findByLabelText('任务名称'), { target: { value: '核对清单' } });
    expect(within(await screen.findByLabelText('内置协作剧本')).getAllByRole('button')).toHaveLength(3);
    fireEvent.click(screen.getByText('内置-parallel'));
    expect(listPipelineDefinitions).toHaveBeenCalledWith('ws', true);
    fireEvent.click(screen.getByText('启动工作流'));
    await waitFor(() => expect(startPipelineRun).toHaveBeenCalledWith('ws',
      expect.objectContaining({ graphId: 'pudding-playbook-parallel', taskId: 't1' })));
  });

  it('启动失败保留已建任务，重试不重复创建', async () => {
    (listPipelineDefinitions as jest.Mock).mockResolvedValue([
      {
        graphId: 'g1',
        title: '审查模板',
        document: {
          nodes: [{ nodeId: 'first', title: '复核', objective: '核对记录' }],
          edges: [],
        },
      },
    ]);
    (createTask as jest.Mock).mockResolvedValue({
      taskId: 't1',
      title: '核对清单',
    });
    (startPipelineRun as jest.Mock)
      .mockRejectedValueOnce(new Error('network'))
      .mockResolvedValue(run);
    render(tree());
    fireEvent.click(screen.getByText('发起'));
    fireEvent.change(await screen.findByLabelText('任务名称'), {
      target: { value: '核对清单' },
    });
    fireEvent.mouseDown(screen.getByRole('combobox', { name: '工作流' }));
    fireEvent.click(await screen.findByText('审查模板'));
    fireEvent.click(await screen.findByText('复核'));
    expect(screen.getByText('核对记录')).toBeTruthy();
    expect(startPipelineRun).not.toHaveBeenCalled();
    fireEvent.click(screen.getByText('启动工作流'));
    await screen.findByText(/任务已保留/);
    fireEvent.click(screen.getByText('启动工作流'));
    await waitFor(() => expect(startPipelineRun).toHaveBeenCalledTimes(2));
    expect(createTask).toHaveBeenCalledTimes(1);
    expect(startPipelineRun).toHaveBeenCalledWith(
      'ws',
      expect.objectContaining({
        taskId: 't1',
        rootSessionId: 's1',
        graphId: 'g1',
      }),
    );
  });
});
