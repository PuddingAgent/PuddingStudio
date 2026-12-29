import * as React from 'react';
import { App } from 'antd';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
type TaskDagNodeDto = import('@/services/taskDagApi').TaskDagNodeDto;
type TaskDagResponseDto = import('@/services/taskDagApi').TaskDagResponseDto;
import { cardHeight, cardWidth, taskDagLayout } from './taskDagLayout';
import TaskDagView from './TaskDagView';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const mockFlow = jest.fn();
const mockSetViewport = jest.fn();
// jsdom has no layout engine. Drive the canvas callbacks while rendering the actual custom nodes.
jest.mock('@xyflow/react', () => ({
  ...jest.requireActual('@xyflow/react'),
  Background: () => null, Handle: () => null,
  Controls: ({ children }: import('react').PropsWithChildren) => <div>{children}</div>,
  ReactFlow: (props: any) => <div ref={element => {
    if (!element) return;
    mockFlow(props);
    props.onInit({ setViewport: mockSetViewport });
  }}>
    {props.children}
    {props.nodes.map((node: any) => {
      // Keep the 600-row fixture bounded in jsdom, using the real computed viewport.
      const { y, zoom } = props.defaultViewport;
      const top = y + node.position.y * zoom;
      if (props.onlyRenderVisibleElements && (top > 712 || top + node.height * zoom < 0)) return null;
      const Card = props.nodeTypes.task;
      return <div key={node.id} style={node.style} data-testid={node.id}
        onMouseEnter={e => props.onNodeMouseEnter(e, node)}
        onMouseLeave={props.onNodeMouseLeave} onClick={e => props.onNodeClick(e, node)}>
        <Card data={node.data} isConnectable={node.connectable} />
      </div>;
    })}
    {props.nodesConnectable && props.onConnect &&
      <button type="button" onClick={() => props.onConnect({ source: 'A', target: 'C' })}>连线</button>}
    {props.edges.map((edge: any) => <button type="button" key={edge.id} data-testid={`edge-${edge.id}`}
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
beforeEach(() => {
  req.mockReset();
  mockFlow.mockClear();
  mockSetViewport.mockClear();
  jest.spyOn(Element.prototype, 'clientWidth', 'get').mockReturnValue(1280);
  jest.spyOn(Element.prototype, 'clientHeight', 'get').mockReturnValue(712);
});
afterEach(() => { jest.restoreAllMocks(); });
function currentFlow() {
  const last = mockFlow.mock.lastCall;
  if (!last) throw new Error('流程图尚未加载');
  return last[0];
}
function open(readOnly = false, data = graph) {
  const onOpen = jest.fn(), onRefresh = jest.fn();
  render(<App><TaskDagView workspace="ws" onParent={jest.fn()} readOnly={readOnly} revision={0}
    overview={{ graph: data, nodes: new Map(data.nodes.map(n => [n.taskId, n])), failed: false, refresh: jest.fn() }}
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

it('默认仅看未完成，可取消后恢复，过滤的任务及连线一起切换', () => {
  open();
  const unfinished = screen.getByRole('checkbox', { name: '仅看未完成' }) as HTMLInputElement;
  expect(unfinished.checked).toBe(true);
  expect(screen.queryByTestId('D')).toBeNull();
  expect(screen.queryByTestId('edge-DE')).toBeNull();
  fireEvent.click(unfinished);
  expect(unfinished.checked).toBe(false);
  expect(screen.getByTestId('D')).toBeTruthy();
  expect(screen.getByTestId('edge-DE')).toBeTruthy();
  fireEvent.click(unfinished);
  expect(unfinished.checked).toBe(true);
  expect(screen.queryByTestId('D')).toBeNull();
});

it('全部已完成时可从空状态查看全部任务，单节点按整图缩放', () => {
  open(false, { ...graph, nodes: nodes.filter(n => n.taskId === 'D'), edges: [] });
  expect(screen.getByText('当前范围没有匹配的任务')).toBeTruthy();
  expect(mockFlow).not.toHaveBeenCalled();
  fireEvent.click(screen.getByText('查看全部任务'));
  expect(screen.getByTestId('D')).toBeTruthy();
  fireEvent.click(screen.getByText('显示 Fork-Join 虚拟节点'));
  const { defaultViewport, maxZoom } = currentFlow();
  expect(defaultViewport.zoom).toBe(maxZoom);
  expect(defaultViewport.x + cardWidth * maxZoom / 2).toBeCloseTo(640);
  expect(defaultViewport.y + cardHeight * maxZoom / 2).toBeCloseTo(356);
});

function column(count: number, running?: number): TaskDagResponseDto {
  return {
    ...graph, edges: [],
    nodes: Array.from({ length: count }, (_, i) => ({
      ...nodes[0], taskId: String(i), waveIndex: 0, title: String(i).padStart(3, '0'),
      dagState: i === running ? 'running' : 'ready',
    })),
  };
}

it('图为空时不挂载画布，可直接刷新', () => {
  const { onRefresh } = open(false, column(0));
  expect(mockFlow).not.toHaveBeenCalled();
  fireEvent.click(screen.getByText('刷新流程图'));
  expect(onRefresh).toHaveBeenCalledTimes(1);
});

it('600 个任务初始聚焦运行中，手动缩放可更小，两个适应入口均优先选中项', () => {
  open(false, column(600, 420));
  const { nodes: cards, defaultViewport, minZoom, onlyRenderVisibleElements } = currentFlow();
  expect(onlyRenderVisibleElements).toBe(true);
  expect(cards).toHaveLength(604);
  expect(cards[0].handles).toHaveLength(2);
  expect(defaultViewport.zoom).toBeGreaterThanOrEqual(0.5);
  expect(screen.getByTestId('420')).toBeTruthy();
  expect(screen.queryByTestId('0')).toBeNull();
  expect(minZoom).toBeLessThan(defaultViewport.zoom);
  const centerY = (index: number) => 356 - (cards[index].position.y + cardHeight / 2) * defaultViewport.zoom;
  expect(defaultViewport.y).toBeCloseTo(centerY(420));
  const buttons = [screen.getByText('自适应缩放'), screen.getByLabelText('自适应缩放')];
  fireEvent.click(buttons[0]);
  expect(mockSetViewport).toHaveBeenLastCalledWith(defaultViewport);
  fireEvent.click(screen.getByTestId('421'));
  for (const button of buttons) {
    fireEvent.click(button);
    expect(mockSetViewport).toHaveBeenLastCalledWith({ ...defaultViewport, y: centerY(421) });
  }
  expect(mockSetViewport).toHaveBeenCalledTimes(3);
});

it('超出画布且没有运行中任务时居中首行任务', () => {
  open(false, column(20));
  const { nodes: cards, defaultViewport } = currentFlow();
  expect(defaultViewport.zoom).toBeGreaterThanOrEqual(0.5);
  expect(defaultViewport.y + (cards[0].position.y + cardHeight / 2) * defaultViewport.zoom).toBeCloseTo(356);
});

it('悬停只突出上下游，点击打开详情，关键链和虚拟节点可独立筛选', () => {
  const { onOpen } = open();
  expect(screen.getByText(/Join · 汇合 0\/2/)).toBeTruthy();
  fireEvent.mouseEnter(screen.getByTestId('B'));
  expect(screen.getByTestId('C').style.opacity).toBe('1');
  expect(screen.getByTestId('A').style.opacity).toBe('1');
  expect(screen.getByTestId('E').style.opacity).not.toBe('1');
  fireEvent.click(screen.getByTestId('B'));
  expect(onOpen).toHaveBeenCalledWith('B');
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

it('按任务聚焦后重新查图，外部前置为只读锚点', async () => {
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
