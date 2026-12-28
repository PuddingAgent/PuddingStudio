import * as React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import type { TaskDto } from '../../workspace-tasks/types';
import { hasTaskOwner, TaskOwnerCard } from './TaskOwnerCard';

const id = 'crew.1234567890123456789012345678901234567890.0';
const task = {
  taskId: 'a', workspaceId: 'ws', status: 'Closed',
  ownerProfile: {
    agentId: id, displayName: '任务专员', lifecycle: 'TaskBound', sourceTemplateId: 'dev',
    sourceTemplateName: '开发助手', sourceTemplateDescription: '检查并修改代码',
    providerId: 'api', modelId: 'v3', capabilities: ['读取文件', '编辑文件'], isReclaimed: true,
  },
  executionView: { activeExecutions: [{ agentId: 'other', branch: 'wrong' }],
    lastExecution: { agentId: id, branch: 'fix', worktree: 'D:\\work\\feature' } },
} as TaskDto;
const reload = jest.fn();
const ui = (value: TaskDto) => <TaskOwnerCard task={value} busy={false} execution={jest.fn()} delivery={jest.fn()} reload={reload} />;

it('负责人资料不借用其他执行者的分支，长编号和能力只在详情展示', async () => {
  expect(hasTaskOwner(task)).toBe(true);
  render(ui(task));
  for (const text of ['任务负责人 · 开发助手', '已回收', 'api / v3', '分支 · fix', '工作树 · feature'])
    expect(screen.getByText(text)).toBeTruthy();
  expect(screen.queryByText(/wrong/)).toBeNull();
  expect(screen.queryByText(id)).toBeNull();
  expect(screen.queryByText('读取文件')).toBeNull();
  fireEvent.click(screen.getByText('查看详情'));
  await screen.findByText(id);
  expect(screen.getByText('读取文件')).toBeTruthy();
  expect(screen.getByText(/资料只读/)).toBeTruthy();
  expect(screen.getByText('检查并修改代码')).toBeTruthy();
  expect(screen.queryByText('编辑智能体')).toBeNull();
});

it('活跃临时负责人没有模板名时展示通用助手，隐藏长编号', () => {
  render(ui({ ...task, ownerProfile: { ...task.ownerProfile!, sourceTemplateName: '', isReclaimed: false } }));
  expect(screen.getByText('任务负责人 · 通用助手')).toBeTruthy();
  expect(screen.getByText('活跃')).toBeTruthy();
  expect(screen.queryByText(id)).toBeNull();
});

it('冻结与回收分开显示，已回收优先', () => {
  const view = render(ui({ ...task, ownerProfile: { ...task.ownerProfile!, isFrozen: true, isReclaimed: false } }));
  expect(screen.getByText('冻结')).toBeTruthy();
  expect(screen.queryByText('活跃')).toBeNull();
  view.rerender(ui({ ...task, ownerProfile: { ...task.ownerProfile!, isFrozen: true } }));
  expect(screen.getByText('已回收')).toBeTruthy();
});

it('资料缺失时提供重试，切换后不显示旧负责人的编号', () => {
  const view = render(ui(task));
  view.rerender(ui({ ...task, taskId: 'b', ownerProfile: undefined, executionView: undefined }));
  expect(screen.queryByText('已回收')).toBeNull();
  expect(screen.queryByText(/开发助手/)).toBeNull();
  fireEvent.click(screen.getByText('刷新状态'));
  expect(reload).toHaveBeenCalledTimes(1);
});
