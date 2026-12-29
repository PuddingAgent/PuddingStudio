import React from 'react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react';
import { App } from 'antd';
import { request } from '@umijs/max';
import { createTask } from '@/services/platform/api';
import type { TaskDagNodeDto, TaskDagResponseDto } from '@/services/taskDagApi';
import { useTaskFamilies } from './useTaskFamilies';
import { TaskList } from './TaskList';
import { TaskDagContext } from './TaskDagContext';
import { TaskBoard, type TaskBoardProps } from './TaskBoard';
import { Subtasks } from './Subtasks';
import { taskDagLayout } from './taskDagLayout';
import TaskDagView from './TaskDagView';
import type { TaskDto } from './types';

vi.mock('@umijs/max', () => ({ request: vi.fn() }));
vi.mock('@/services/platform/api', () => ({ createTask: vi.fn() }));
vi.mock('@/components', async () => ({
  PuddingDataTable: (await import('@/components/PuddingDataTable')).PuddingDataTable,
  PuddingStatusBadge: ({ children }: React.PropsWithChildren) => <span>{children}</span>,
}));
vi.mock('./TaskNavigator', () => ({ TaskNavigator: () => null, dragType: 'task' }));
vi.mock('./useTaskOrganization', () => ({ useTaskOrganization: () => ({
  modules: [], milestones: [], labelsByTask: new Map(), dependencies: new Map(), errors: [],
}) }));
vi.mock('@tanstack/react-virtual', () => ({
  useVirtualizer: ({ count }: { count: number }) => ({
    getTotalSize: () => count * 150,
    getVirtualItems: () => Array.from({ length: count }, (_, index) => ({ index, key: index, start: index * 150 })),
  }),
}));
vi.mock('@xyflow/react', () => ({
  Background: () => null, Controls: () => null, ControlButton: () => null, Handle: () => null,
  MarkerType: { ArrowClosed: 'arrow' }, Position: { Left: 'left', Right: 'right' },
  ReactFlow: (props: any) => props.nodes.map((node: any) => {
    const Card = props.nodeTypes.task;
    return <div key={node.id} onDoubleClick={e => props.onNodeDoubleClick(e, node)}
      onClick={e => props.onNodeClick(e, node)}><Card data={node.data} /></div>;
  }),
}));

const parent = { workspaceId: 'ws', taskId: 'p', title: '整理文档', status: 'Ready', priority: 'p1',
  workItemKind: 'task', moduleId: 'docs', milestoneId: 'release', dispatchPolicyTemplateId: 'review',
  version: 4, childCount: 2, completedChildCount: 1 } as TaskDto;
const child = { ...parent, title: '校对文字', taskId: 'a', parentTaskId: 'p', childCount: 0,
  executionView: { activeExecutions: [], assignedPendingAgent: 'agent', isComplete: true, boardBucket: 'Ready' } } as TaskDto;
const done = { ...child, taskId: 'b', title: '整理图片', status: 'Completed' } as TaskDto;
const other = { ...parent, taskId: 'o', displayKey: '#478', title: '单独任务', childCount: 0 };
const items = [parent, child, done, other];
const open = vi.fn();
const changed = vi.fn();
const req = vi.mocked(request);
beforeEach(() => {
  vi.clearAllMocks();
  localStorage.clear();
  const style = window.getComputedStyle.bind(window);
  vi.spyOn(window, 'getComputedStyle').mockImplementation(el => style(el));
  window.matchMedia = vi.fn().mockReturnValue({ matches: false, addListener() {}, removeListener() {},
    addEventListener() {}, removeEventListener() {} });
  req.mockResolvedValue(items.slice(0, 3));
  vi.mocked(createTask).mockResolvedValue(child);
});
afterEach(() => { cleanup(); vi.restoreAllMocks(); });
function list(mode: '列表' | '表格', rows = items, query = '', workspace = 'ws') {
  const state = { taskView: mode, catalog: { key: query, complete: true }, filters: {}, query, scope: 'active' };
  return render(<App><TaskList workspace={workspace} items={rows} state={state as any}
    onRefresh={vi.fn()} agents={[]} revision={0} list={{}} onFilter={vi.fn()} onOpen={open}
    onChanged={changed} onBatchRemove={vi.fn()} onBatchStatus={vi.fn()} /></App>);
}
it.each(['列表', '表格'] as const)('%s 折叠跳过子任务，展开持久化且视图和工作区隔离', mode => {
  const view = list(mode);
  expect(screen.getByText('1/2')).toBeTruthy();
  expect(screen.queryByText(child.title)).toBeNull();
  const first = screen.getByText(parent.title);
  fireEvent.keyDown(first, { key: 'ArrowDown' });
  expect(open.mock.lastCall?.[0].taskId).toBe('o');
  fireEvent.click(screen.getByText('全部展开'));
  expect(screen.getByText(child.title)).toBeTruthy();
  view.unmount();
  const restored = list(mode);
  expect(screen.getByText(child.title)).toBeTruthy();
  restored.unmount();
  const isolated = list(mode, items, '', 'other');
  expect(screen.queryByText(child.title)).toBeNull();
  isolated.unmount();
  list(mode === '列表' ? '表格' : '列表');
  expect(screen.queryByText(child.title)).toBeNull();
});
it.each(['列表', '表格'] as const)('%s 仅命中子任务时补回上级，高亮并自动展开，不记入偏好', async mode => {
  const view = list(mode, [child], '校对');
  await screen.findByText(parent.title);
  expect(screen.getByText(child.title).closest('tr')?.className).toContain('subtask-hit');
  expect(screen.queryByText(done.title)).toBeNull();
  expect(req).toHaveBeenCalledTimes(1);
  fireEvent.click(screen.getByText('全部折叠'));
  expect(screen.queryByText(child.title)).toBeNull();
  view.unmount();
  list(mode);
  expect(screen.queryByText(child.title)).toBeNull();
});
it('工作区尚未解析时保留当前行，不读取其他工作区的层级', () => {
  const { result } = renderHook(() => useTaskFamilies(undefined, [child], true));
  expect(result.current.visible).toEqual([child]);
  expect(req).not.toHaveBeenCalled();
});
it('批量连选包含筛选外的所有子任务', async () => {
  list('表格', [parent], '整理文档');
  await screen.findByText('1/2');
  fireEvent.click(screen.getByText(parent.title).closest('tr')!.querySelector('input')!);
  fireEvent.click(screen.getByText('同时选中其全部子任务'));
  expect(screen.getByText('已选 3 项')).toBeTruthy();
});
it('行内快捷创建继承模块、里程碑和调度模板', async () => {
  list('列表');
  fireEvent.click(screen.getByLabelText('为整理文档添加子任务'));
  const input = screen.getByLabelText('子任务标题');
  fireEvent.change(input, { target: { value: '  校对  ' } });
  fireEvent.keyDown(input, { key: 'Enter', keyCode: 13 });
  await waitFor(() => expect(changed).toHaveBeenCalledWith(child));
  expect(createTask).toHaveBeenCalledWith('ws', expect.objectContaining({
    title: '校对', parentTaskId: 'p', moduleId: 'docs', milestoneId: 'release', dispatchPolicyTemplateId: 'review',
  }));
});
function board() {
  const props = { items, workspace: 'ws', latest: new Map(), actions: { onOpen: open },
    onShowList: vi.fn(), onChanged: changed, agentNameMap: { agent: '小陈' },
    summary: { boardCount: () => 3 } } as unknown as TaskBoardProps;
  return render(<App><TaskBoard {...props} /></App>);
}
it('看板默认折叠并支持内嵌查看、添加、平铺和偏好恢复', () => {
  const view = board();
  expect(screen.queryByText(child.title)).toBeNull();
  fireEvent.click(screen.getByText('子任务 1/2'));
  expect(screen.getAllByText(/小陈/)).toHaveLength(2);
  fireEvent.click(screen.getByText(child.title));
  expect(open).toHaveBeenCalledTimes(1);
  expect(open).toHaveBeenCalledWith(child);
  fireEvent.click(screen.getByText('+ 子任务'));
  expect(screen.getByLabelText('子任务标题')).toBeTruthy();
  fireEvent.click(screen.getByText('平铺全部'));
  view.unmount();
  board();
  expect(screen.getByText(child.title)).toBeTruthy();
  expect(screen.queryByText('子任务 1/2')).toBeNull();
});
const nodes = items.map(t => ({ ...t, isContainer: t.taskId === 'p', waveIndex: 1,
  dagState: t === done ? 'completed' : 'ready', predecessorIds: [], successorIds: [],
  waitingOnTaskIds: t === child ? ['o'] : [], brokenByTaskIds: [] })) as unknown as TaskDagNodeDto[];
const byId = new Map(nodes.map(n => [n.taskId, n]));
function panel(task = parent, readOnly = false) {
  return render(<App><TaskDagContext.Provider value={{ nodes: byId, focus: vi.fn() }}>
    <Subtasks task={task} onOpen={open} onChanged={changed} readOnly={readOnly} />
  </TaskDagContext.Provider></App>);
}
it('详情回车新建子任务，输入法组词时不重复提交', async () => {
  panel();
  await screen.findByText(child.title);
  const input = screen.getByLabelText('子任务标题');
  fireEvent.change(input, { target: { value: '新标题' } });
  fireEvent.keyDown(input, { key: 'Enter', keyCode: 13, isComposing: true });
  fireEvent.keyUp(input, { key: 'Enter', keyCode: 13 });
  expect(createTask).not.toHaveBeenCalled();
  fireEvent.keyDown(input, { key: 'Enter', keyCode: 13 });
  await waitFor(() => expect(changed).toHaveBeenCalledWith(child));
  expect(createTask).toHaveBeenCalledWith('ws', expect.objectContaining({ title: '新标题', parentTaskId: 'p' }));
});
it('详情展示依赖、完成进度、跳转并带版本解除关联', async () => {
  panel();
  await screen.findByText('等 1 项前置');
  expect(screen.getByText('已完成 1/2')).toBeTruthy();
  fireEvent.click(screen.getByText(child.title));
  expect(open).toHaveBeenCalledWith(child);
  req.mockResolvedValueOnce({ ...child, parentTaskId: null });
  fireEvent.click(screen.getAllByText('提升为顶层任务')[0]);
  await waitFor(() => expect(req).toHaveBeenCalledWith('/api/workspaces/ws/tasks/a/parent',
    expect.objectContaining({ data: { expectedVersion: 4, parentTaskId: null } })));
});
it('详情可关联其他顶层任务，排除自身和已有子任务的任务', async () => {
  panel();
  await screen.findByText(child.title);
  fireEvent.mouseDown(screen.getByRole('combobox', { name: '关联已有任务' }));
  const option = await screen.findByText('#478 单独任务');
  expect(screen.queryByText(/整理文档/, { selector: '.ant-select-item-option-content' })).toBeNull();
  req.mockResolvedValueOnce({ ...other, parentTaskId: 'p' });
  fireEvent.click(option);
  expect(req).toHaveBeenCalledWith('/api/workspaces/ws/tasks/o/parent',
    expect.objectContaining({ data: { expectedVersion: 4, parentTaskId: 'p' } }));
  await waitFor(() => expect(changed).toHaveBeenCalled());
});
it('子任务和只读视图不提供创建或挂载入口', async () => {
  const view = panel(child);
  await screen.findByText(parent.title);
  expect(screen.queryByLabelText('子任务标题')).toBeNull();
  expect(screen.queryByLabelText('关联已有任务')).toBeNull();
  view.unmount();
  panel(parent, true);
  await screen.findByText(child.title);
  expect(screen.queryByText('提升为顶层任务')).toBeNull();
  expect(screen.queryByLabelText('子任务标题')).toBeNull();
});
const graph = {
  nodes: [...nodes, { ...nodes[3], taskId: 'end', title: '发布' }], criticalPath: ['a'],
  edges: [['o', 'a'], ['o', 'b'], ['a', 'b'], ['b', 'end']].map(([from, to], i) => ({
    predecessorTaskId: from, successorTaskId: to, dependencyId: String(i), broken: i === 1,
  })),
  forkJoin: { scopeType: 'workspace', entryTaskIds: ['p', 'a'], terminalTaskIds: ['p', 'b'] },
} as TaskDagResponseDto;
it('聚合出入边去重、保留断链并重定向虚拟起止边，展开还原真实边', () => {
  const filters = { virtual: true, critical: false, unfinished: false };
  const layout = taskDagLayout(graph, filters, new Set(['p']));
  expect(layout.nodes.find(n => n.id === 'p')?.group).toEqual({ done: 1, total: 2, collapsed: true });
  expect(layout.edges.filter(e => e.target === 'p' || e.source === 'p')).toHaveLength(4);
  expect(layout.edges.find(e => e.source === 'o')).toMatchObject({ target: 'p', editable: false, broken: true });
  expect(layout.edges.some(e => e.source === 'p' && e.target === 'end')).toBe(true);
  expect(layout.edges.some(e => e.source === e.target)).toBe(false);
  expect(taskDagLayout(graph, filters).edges.filter(e => e.editable)).toHaveLength(4);
  const critical = taskDagLayout(graph, { ...filters, critical: true }, new Set(['p']));
  expect(critical.nodes.some(n => n.id === 'p')).toBe(true);
});
it('流程图点击聚合按钮和双击节点均可展开，保持当前视图', () => {
  render(<App><TaskDagView workspace="ws" revision={0} readOnly names={{}} onOpen={open}
    onParent={vi.fn()} onRefresh={vi.fn()} overview={{ graph, nodes: byId, failed: false, refresh: vi.fn() }} /></App>);
  expect(screen.getByRole('combobox', { name: '按任务聚焦' })).toBeTruthy();
  fireEvent.click(screen.getByText(/折叠子任务 1\/2/));
  expect(screen.queryByText(child.title)).toBeNull();
  fireEvent.doubleClick(screen.getByText(parent.title));
  expect(screen.getByText(child.title)).toBeTruthy();
  fireEvent.click(screen.getByText(/折叠子任务 1\/2/));
  fireEvent.click(screen.getByText(/展开子任务 1\/2/));
  expect(screen.getByText(child.title)).toBeTruthy();
  expect(open).not.toHaveBeenCalled();
});
