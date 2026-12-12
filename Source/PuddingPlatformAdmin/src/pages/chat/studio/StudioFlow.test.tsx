import * as React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { layoutFlow } from './flowLayout';
import { mergeRun } from './runState';
import { FlowCard, needsApproval, needsUser } from './FlowCard';
import { StudioProvider, useStudio } from './StudioContext';
type Run = import('../../workspace-tasks/pipelineTypes').TaskPipelineRunRecord;
import {
  listPipelineRuns,
  approvePipelineNode,
  startPipelineRun,
  listPipelineDefinitions,
} from '../../workspace-tasks/pipelineApi';
import { listTasks, createTask } from '@/services/platform/api';

jest.mock('@/services/platform/api', () => ({
  listTasks: jest.fn(),
  createTask: jest.fn(),
}));
jest.mock('../../workspace-tasks/pipelineApi', () => ({
  subscribePipelineRunStream: jest.fn(() => jest.fn()),
  listPipelineRuns: jest.fn(),
  approvePipelineNode: jest.fn(),
  startPipelineRun: jest.fn(),
  listPipelineDefinitions: jest.fn(),
}));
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
      <span data-testid="active">{state.active?.title}</span>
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
const tree = (session = 's1') => (
  <StudioProvider
    workspaceId="ws"
    sessionId={session}
    loading={false}
    agents={[]}
    onCreateWorkspace={jest.fn()}
  >
    <Controls />
  </StudioProvider>
);

describe('Chat 工作流', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    (listTasks as jest.Mock).mockResolvedValue({ items: [], totalCount: 0 });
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
  it.each([{ outcome: 'rejected' as const }, { targetPort: 'feedback' }])(
    '审查退回保留在图下方，不改变研发流程的先后顺序 %j',
    (port) => {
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
      ].map(
        ([a, b], i) => ({
          ...definition.edges[0],
          edgeId: String(i),
          fromNodeId: String(a),
          toNodeId: String(b),
          ...(i === 5 ? port : {}),
        }),
      );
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
    },
  );
  it('旧推送不会回退已确认的进度', () => {
    const newer = { ...run, updatedAtUtc: '2026-12-12T01:02:00Z', status: 4 };
    expect(mergeRun([newer], run)).toEqual([newer]);
    expect(mergeRun([run], newer)).toEqual([newer]);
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
