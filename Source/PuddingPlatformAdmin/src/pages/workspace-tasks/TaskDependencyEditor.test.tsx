import * as React from 'react';
import { App } from 'antd';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import { createTask, updateTask } from '@/services/platform/api';
import { EditTask } from '../chat/studio/EditTask';
type Studio = import('../chat/studio/StudioContext').Studio;
import { TaskEditorDrawer } from './TaskEditorDrawer';
type TaskDto = import('./types').TaskDto;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('@/services/platform/api', () => ({ createTask: jest.fn(), updateTask: jest.fn() }));
jest.mock('../chat/studio/TaskMarkdownEditor', () => ({ TaskMarkdownEditor: () => null }));
jest.mock('../chat/utils/chatStateUtils', () => ({ getAgentName: jest.fn() }));

const task = {
  taskId: 'b', title: '实施', taskType: 'general', priority: 'p1', version: 4,
  status: 'Ready', executionWindow: 'inherit', allowAgentFallback: true, sortOrder: 0,
} as TaskDto;
const graph = {
  nodes: [
    { taskId: 'b', title: '实施', predecessorIds: ['c'], successorIds: ['a'], parallelGroup: '交互' },
    { taskId: 'a', title: '验收', successorIds: ['z'] },
    { taskId: 'z', title: '归档', successorIds: [] },
    { taskId: 'c', title: '调研', successorIds: ['b'] },
    { taskId: 'design-id', displayKey: '#478_03', taskNumber: 1, title: '设计', successorIds: [] },
  ],
  edges: [{ predecessorTaskId: 'c', successorTaskId: 'b', allowEarlyResearch: true }],
};
const req = request as jest.Mock;
beforeEach(() => {
  jest.clearAllMocks();
  req.mockImplementation(async (url: string) => {
    if (url.endsWith('/dag')) return graph;
    if (url.endsWith('/validate')) return { valid: true, invalidItems: [] };
    return { items: [] };
  });
  (createTask as jest.Mock).mockResolvedValue(task);
  (updateTask as jest.Mock).mockResolvedValue(task);
});
const open = (existing: boolean) => render(<App>
  <TaskEditorDrawer workspaceId="w" open task={existing ? task : null}
    onClose={jest.fn()} onSaved={jest.fn()} agents={[]} />
</App>);
const picker = () => screen.getByRole('combobox', { name: '前置依赖（须先完成）' });
const group = () => screen.getByLabelText('并行组（可选）');
const save = () => fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));

it('新建按编号搜前置，使用普通创建并带上分组和提前调研开关', async () => {
  open(false);
  fireEvent.click(screen.getByText('研发与调度高级设置'));
  fireEvent.change(await screen.findByLabelText('标题'), { target: { value: '开发' } });
  fireEvent.mouseDown(picker().closest('.ant-select-selector')!);
  fireEvent.change(picker(), { target: { value: '#478_03' } });
  fireEvent.click(await screen.findByText('#478_03 设计'));
  fireEvent.change(group(), { target: { value: ' 接口 ' } });
  fireEvent.click(screen.getByLabelText('允许前置未完先做只读调研'));
  expect(await screen.findByText('前置：#478_03 设计 → 本任务：开发 → 后续：无')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: '保存待办' }));
  await waitFor(() => expect(createTask).toHaveBeenCalledWith('w', expect.objectContaining({
    autoDispatchEnabled: false, dependsOnTaskIds: ['design-id'], parallelGroup: '接口', allowEarlyResearch: true,
  })));
  expect(req.mock.calls.some(([url]) => url.endsWith('/launch'))).toBe(false);
});

it('存量回填前置和后续，禁选自身及多级后继，清空发送整体替换', async () => {
  open(true);
  await screen.findByText('前置：调研 → 本任务：实施 → 后续：验收');
  expect((group() as HTMLInputElement).value).toBe('交互');
  expect(screen.getByLabelText('允许前置未完先做只读调研').getAttribute('aria-checked')).toBe('true');
  fireEvent.mouseDown(picker().closest('.ant-select-selector')!);
  const disabled = [await screen.findByTitle('任务不能依赖自身'), ...screen.getAllByTitle('选择该项将构成循环依赖')];
  expect(disabled).toHaveLength(3);
  for (const option of disabled) expect(option.closest('.ant-select-item-option-disabled')).toBeTruthy();
  fireEvent.click(screen.getByText('清空前置'));
  fireEvent.change(group(), { target: { value: '' } });
  save();
  await waitFor(() => expect(updateTask).toHaveBeenCalledWith('w', 'b', expect.objectContaining({
    expectedVersion: 4, replaceDependencies: true, dependsOnTaskIds: [], parallelGroup: null,
  })));
});

it('Studio 修改已有依赖时先预检再按卡版本保存', async () => {
  const remember = jest.fn();
  const studio = { workspaceId: 'w', tasks: [], tabs: { current: { key: 'key' }, editorChanged: jest.fn(), finishEditor: jest.fn() }, readOnly: false, agents: [], remember } as unknown as Studio;
  render(<App><EditTask studio={studio} tabKey="key"
    page={{ kind: 'task-editor', mode: 'edit', workspaceId: 'w', task, taskId: task.taskId, draftId: task.taskId }} /></App>);
  await screen.findByText('前置：调研 → 本任务：实施 → 后续：验收');
  fireEvent.mouseDown(picker().closest('.ant-select-selector')!);
  fireEvent.click(await screen.findByText('#478_03 设计'));
  save();
  await waitFor(() => expect(remember).toHaveBeenCalledWith(task));
  expect(req).toHaveBeenCalledWith('/api/workspaces/w/tasks/b/dependencies/validate',
    expect.objectContaining({ data: { candidatePredecessorIds: ['c', 'design-id'] } }));
  expect(updateTask).toHaveBeenCalledWith('w', 'b', expect.objectContaining({
    expectedVersion: 4, replaceDependencies: true, dependsOnTaskIds: ['c', 'design-id'], allowEarlyResearch: true,
  }));
});

it('读取依赖失败后保存标题不会意外清边', async () => {
  req.mockImplementation(async (url: string) => {
    if (url.endsWith('/dag')) throw new Error('offline');
    return { items: [] };
  });
  open(true);
  await screen.findByText(/未能读取依赖/);
  save();
  await waitFor(() => expect(updateTask).toHaveBeenCalled());
  const body = (updateTask as jest.Mock).mock.calls[0][2];
  expect(body).not.toHaveProperty('replaceDependencies');
  expect(body).not.toHaveProperty('dependsOnTaskIds');
});
