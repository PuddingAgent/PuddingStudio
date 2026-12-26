import * as React from 'react';
import { App } from 'antd';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
type TaskDagNodeDto = import('@/services/taskDagApi').TaskDagNodeDto;
type TaskDagResponseDto = import('@/services/taskDagApi').TaskDagResponseDto;
import { taskDagLayout } from './taskDagLayout';
import TaskDagView from './TaskDagView';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
// jsdom has no layout engine. Drive the canvas callbacks while rendering the actual custom nodes.
jest.mock('@xyflow/react', () => ({
  Background: () => null, Controls: () => null, Handle: () => null,
  MarkerType: { ArrowClosed: 'arrow' }, Position: { Left: 'left', Right: 'right' },
  ReactFlow: (props: any) => <div>
    {props.nodes.map((node: any) => {
      const Card = props.nodeTypes.task;
      return <div key={node.id} style={node.style} data-testid={node.id}
        onMouseEnter={e => props.onNodeMouseEnter(e, node)}
        onMouseLeave={props.onNodeMouseLeave} onClick={e => props.onNodeClick(e, node)}>
        <Card data={node.data} isConnectable={node.connectable} />
      </div>;
    })}
    {props.nodesConnectable && props.onConnect &&
      <button onClick={() => props.onConnect({ source: 'A', target: 'C' })}>连线</button>}
    {props.edges.map((edge: any) => <button key={edge.id} data-testid={'edge-' + edge.id}
      onClick={e => props.onEdgeClick?.(e, edge)}>{edge.source} → {edge.target}</button>)}
  </div>,
}));

const lines = [['C', 'B'], ['B', 'A'], ['D', 'E']];
const nodes: TaskDagNodeDto[] = ['E', 'D', 'A', 'B', 'C'].map(taskId => ({
  taskId, title: taskId, priority: 'p1', status: 'Ready', taskType: 'general',
  parentTaskId: 'p', isContainer: false, isExternalAnchor: false, version: 1,
  waveIndex: taskId === 'A' ? 2 : 'BE'.includes(taskId) ? 1 : 0,
  currentStageKey: 'plan', preferredAgentId: 'worker', writeScopes: [],
  dagState: taskId === 'D' ? 'completed' : 'ready', onCriticalPath: 'ABC'.includes(taskId),
  waitingOnTaskIds: [], brokenByTaskIds: [],
  predecessorIds: lines.filter(([, t]) => t === taskId).map(([s]) => s),
  successorIds: lines.filter(([s]) => s === taskId).map(([, t]) => t),
}));

const graph: TaskDagResponseDto = {
  workspaceId: 'ws', nodes, waves: [], readyFrontier: ['C', 'E'], criticalPath: ['C', 'B', 'A'],
  edges: lines.map(([predecessorTaskId, successorTaskId]) => ({
    dependencyId: predecessorTaskId + successorTaskId, predecessorTaskId, successorTaskId,
    kind: 'finish_to_start', condition: 'on_completed', allowEarlyResearch: false, satisfied: false, broken: false,
  })),
  forkJoin: { scopeType: 'workspace', entryTaskIds: ['C', 'D'], terminalTaskIds: ['A', 'E'],
    allJoined: false, completedLeafCount: 0, totalLeafCount: 2 },
  summary: { totalNodes: 5, completedCount: 1, runningCount: 0, waitingDependencyCount: 0, readyCount: 2, brokenCount: 0 },
};
const req = request as jest.Mock;
beforeEach(() => { req.mockReset(); });
function open(readOnly = false) {
  const onOpen = jest.fn(), onRefresh = jest.fn();
  render(<App><TaskDagView workspace="ws" onParent={jest.fn()} readOnly={readOnly} revision={0}
    overview={{ graph, nodes: new Map(nodes.map(n => [n.taskId, n])), failed: false, refresh: jest.fn() }}
    names={{ worker: '研发' }} onOpen={onOpen} onRefresh={onRefresh} /></App>);
  return { onOpen, onRefresh };
}

it('C→B→A 与 D→E 同波次分列，只有两条支路的头尾连接 Fork / Join', () => {
  const layout = taskDagLayout(graph, { unfinished: false, critical: false, virtual: true });
  const x = (id: string) => layout.nodes.find(node => node.id === id)!.position.x;
  expect(x('C')).toBe(x('D'));
  expect(x('B')).toBe(x('E'));
  const order = [':start', ':fork', 'C', 'B', 'A', ':join', ':end'].map(x);
  expect(order).toEqual([...new Set(order)].sort((a, b) => a - b));
  expect(layout.edges.filter(e => !e.editable).map(e => [e.source, e.target])).toEqual(expect.arrayContaining([
    [':start', ':fork'], [':fork', 'C'], [':fork', 'D'], ['A', ':join'], ['E', ':join'], [':join', ':end'],
  ]));
  expect(layout.edges).toHaveLength(9);
});

it('悬停只突出上下游，点击打开详情，关键链、未完成和虚拟节点可独立筛选', () => {
  const { onOpen } = open();
  expect(screen.getByText(/Join · 汇合 0\/2/)).toBeTruthy();
  fireEvent.mouseEnter(screen.getByTestId('B'));
  expect(screen.getByTestId('C').style.opacity).toBe('1');
  expect(screen.getByTestId('A').style.opacity).toBe('1');
  expect(screen.getByTestId('E').style.opacity).not.toBe('1');
  fireEvent.click(screen.getByTestId('B'));
  expect(onOpen).toHaveBeenCalledWith('B');
  fireEvent.click(screen.getByText('仅看未完成'));
  expect(screen.queryByTestId('D')).toBeNull();
  fireEvent.click(screen.getByText('仅看关键路径'));
  expect(screen.queryByTestId('E')).toBeNull();
  fireEvent.click(screen.getByText('显示 Fork-Join 虚拟节点'));
  expect(screen.queryByTestId(':fork')).toBeNull();
});

it.each(['validate', 'write'])('成环时显示后端完整路径并不留假边 (%s)', async phase => {
  const issue = { code: 'task.dependency_cycle', cyclePath: ['A', 'C', 'B', 'A'] };
  req.mockResolvedValueOnce({ valid: phase === 'write', invalidItems: [issue] })
    .mockRejectedValueOnce({ response: { data: issue } });
  const { onRefresh } = open();
  fireEvent.click(screen.getByText('连线'));
  expect(await screen.findByText(/A → C → B → A/)).toBeTruthy();
  expect(req).toHaveBeenCalledTimes(phase === 'write' ? 2 : 1);
  expect(screen.queryByText('A → C')).toBeNull();
  expect(onRefresh).not.toHaveBeenCalled();
});

it('选中真实边后可断开，虚拟边不可删', async () => {
  req.mockResolvedValue(undefined);
  const { onRefresh } = open();
  fireEvent.click(screen.getByText(':fork → C'));
  expect(screen.queryByText('断开依赖')).toBeNull();
  fireEvent.click(screen.getByText('C → B'));
  fireEvent.click(screen.getByText('断开依赖'));
  await waitFor(() => expect(onRefresh).toHaveBeenCalled());
  expect(req).toHaveBeenCalledWith('/api/workspaces/ws/dependencies/CB', expect.objectContaining({ method: 'DELETE' }));
});

it('聚焦母卡按范围重新查图，跨母卡前置为只读锚点', async () => {
  const scoped = { ...graph, parentTaskId: 'p',
    nodes: nodes.map(n => n.taskId === 'C' ? { ...n, isExternalAnchor: true } : n) };
  req.mockResolvedValueOnce(scoped);
  render(<App><TaskDagView workspace="ws" parent="p" onParent={jest.fn()} readOnly={false} revision={1}
    overview={{ graph, nodes: new Map(), failed: false, refresh: jest.fn() }}
    names={{}} onOpen={jest.fn()} onRefresh={jest.fn()} /></App>);
  expect(await screen.findByText(/外部前置/)).toBeTruthy();
  expect(req).toHaveBeenCalledWith('/api/workspaces/ws/tasks/dag', expect.objectContaining({
    params: { parentTaskId: 'p', includeExternalAnchors: true, includeTerminal: true },
  }));
  fireEvent.click(screen.getByText('C → B'));
  expect(screen.queryByText('断开依赖')).toBeNull();
  fireEvent.click(screen.getByText('连线'));
  expect(req).toHaveBeenCalledTimes(1);
});

it('只读可查详情，不允许连线或拆边', () => {
  const { onOpen } = open(true);
  expect(screen.getByText(/只读模式/)).toBeTruthy();
  expect(screen.queryByText('连线')).toBeNull();
  fireEvent.click(screen.getByText('C → B'));
  expect(screen.queryByText('断开依赖')).toBeNull();
  fireEvent.click(screen.getByTestId('A'));
  expect(onOpen).toHaveBeenCalledWith('A');
  expect(req).not.toHaveBeenCalled();
});
