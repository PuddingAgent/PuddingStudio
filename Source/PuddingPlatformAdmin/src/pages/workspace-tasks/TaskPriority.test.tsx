import { eventChanges } from '@/components/tasks/taskEvent';
import { fireEvent, render, screen } from '@testing-library/react';
import { App } from 'antd';
import * as React from 'react';
import { EditTask } from '../chat/studio/EditTask';
import { TaskEditorDrawer } from './TaskEditorDrawer';
type Studio = import('../chat/studio/StudioContext').Studio;
type TaskDto = import('./types').TaskDto;

jest.mock('@umijs/max', () => ({ request: jest.fn(async () => ({ items: [] })) }));
jest.mock('../chat/studio/TaskMarkdownEditor', () => ({ TaskMarkdownEditor: () => null }));
jest.mock('../chat/utils/chatStateUtils', () => ({ getAgentName: jest.fn() }));

const priorities = [
  ['p0', '紧急'],
  ['p1', '高'],
  ['p2', '中'],
  ['p3', '普通'],
] as const;

it('新建任务保留默认的普通 P3，并为每档优先级显示名称和编号', async () => {
  render(<App><TaskEditorDrawer open workspaceId="w" task={null}
    agents={[]} onClose={jest.fn()} onSaved={jest.fn()} /></App>);
  const field = await screen.findByLabelText('优先级');
  expect(field.closest('.ant-select')?.textContent).toContain('普通 P3');
  fireEvent.mouseDown(field);
  const options = await screen.findAllByText(/P[0-3]$/, { selector: '.ant-select-item-option-content' });
  expect(options.map(option => option.textContent)).toEqual(['紧急 P0', '高 P1', '中 P2', '普通 P3']);
});

it.each(priorities)('Studio、独立编辑和活动记录一致显示 %s 为%s', async (priority, name) => {
  const task = { taskId: 'id', title: '任务', priority, status: 'Backlog', executionWindow: 'inherit' } as TaskDto;
  const studio = { workspaceId: 'w', tasks: [], tabs: { current: { key: 'key' }, editorChanged: jest.fn(), finishEditor: jest.fn() }, agents: [] } as unknown as Studio;
  const label = `${name} ${priority.toUpperCase()}`;
  const modal = render(<App><EditTask studio={studio} tabKey="key"
    page={{ kind: 'task-editor', mode: 'edit', workspaceId: 'w', task, taskId: task.taskId, draftId: task.taskId }} /></App>);
  expect((await screen.findByLabelText('优先级')).closest('.ant-select')?.textContent).toContain(label);
  modal.unmount();
  render(<App><TaskEditorDrawer open workspaceId="w" task={task}
    agents={[]} onClose={jest.fn()} onSaved={jest.fn()} /></App>);
  expect((await screen.findByLabelText('优先级')).closest('.ant-select')?.textContent).toContain(label);
  expect(eventChanges({
    changes: [{ field: 'priority', before: null, after: priority.toUpperCase() }],
  }, id => id)).toBe(`将优先级设置为「${name}」`);
});
