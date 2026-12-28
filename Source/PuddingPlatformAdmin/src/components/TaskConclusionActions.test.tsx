import * as React from 'react';
import { App } from 'antd';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { taskConclusionAction } from '@/services/platform/api';
import { TaskConclusionActions } from './TaskConclusionActions';

jest.mock('@/services/platform/api', () => ({ taskConclusionAction: jest.fn(), closeTask: jest.fn() }));

type TaskDto = import('@/pages/workspace-tasks/types').TaskDto;
const task = { taskId: 'one', version: 7, status: 'Backlog' } as TaskDto;
const change = jest.fn();
const reload = jest.fn();
const command = taskConclusionAction as jest.Mock;
function mount(overrides: Partial<TaskDto>, flags: {
  canCompleteTodo?: boolean; canStopExecution?: boolean; canResolveDiscussion?: boolean;
}) {
  render(<App>
    <TaskConclusionActions workspaceId="ws" task={{ ...task, ...overrides }} onChanged={change}
      detail={{ more: [], showGaps: jest.fn(), reload, ...flags }} />
  </App>);
}

beforeEach(() => { jest.clearAllMocks(); });

it.each<[string, Partial<TaskDto>, boolean, boolean]>([
  ['纯讨论', { taskType: 'discussion' }, false, true],
  ['有验收标准', { acceptanceCriteria: '说明验证结果' }, false, false],
  ['开启自动推进', { autoDispatchEnabled: true }, false, false],
  ['已就绪', { status: 'Ready' }, false, false],
  ['有子任务', { childCount: 1 }, false, false],
  ['开发任务', { taskType: 'implementation' }, false, false],
  ['有执行历史', { executionView: { boardBucket: 'Ready', isComplete: true, activeExecutions: [],
    lastExecution: { startedAtUtc: 'yesterday' } } }, false, false],
  ['等待人工回复', {}, true, false],
])('%s有发言时按任务条件显示结案操作', async (_, extra, active, visible) => {
  mount({ taskType: 'general', ...extra }, { canResolveDiscussion: true, canStopExecution: active });
  fireEvent.click(screen.getByRole('button', { name: '更多任务操作' }));
  await screen.findByRole('menuitem', { name: '关闭任务' });
  expect(!!screen.queryByRole('menuitem', { name: '结束讨论' })).toBe(visible);
  expect(!!screen.queryByRole('menuitem', { name: '停止执行' })).toBe(active);
});

it('一次点击完成普通待办，撤销只使用服务端返回的完成版本', async () => {
  const done = { ...task, status: 'Completed', closeDecision: 'todo_completed', version: 8 };
  const undone = { ...task, version: 9 };
  command.mockResolvedValueOnce(done).mockResolvedValueOnce(undone);
  mount({}, { canCompleteTodo: true, canStopExecution: false });
  fireEvent.click(screen.getByRole('button', { name: '✓ 标记完成' }));
  expect(command).toHaveBeenCalledWith('ws', 'one', 'complete-todo', 7);
  fireEvent.click(await screen.findByRole('button', { name: /撤\s*销/ }));
  expect(command).toHaveBeenLastCalledWith('ws', 'one', 'undo-complete-todo', 8);
  await waitFor(() => expect(change).toHaveBeenLastCalledWith(undone));
  expect(change).toHaveBeenNthCalledWith(1, done);
});

it('服务端拒绝时保留原卡，可直接刷新', async () => {
  command.mockRejectedValueOnce({ response: { status: 409, data: {
    code: 'todo.downstream_dependency', message: '有其他任务依赖此项。',
  } } });
  mount({ status: 'Ready' }, { canCompleteTodo: true });
  fireEvent.click(screen.getByRole('button', { name: '✓ 标记完成' }));
  fireEvent.click(await screen.findByRole('button', { name: '刷新任务' }));
  expect(reload).toHaveBeenCalledTimes(1);
  expect(change).not.toHaveBeenCalled();
});

it.each<[string, Partial<TaskDto>, boolean | undefined, boolean]>([
  ['未执行', {}, false, false],
  ['仅设置首选', { preferredAgentId: 'a' }, undefined, false],
  ['曾经执行', { status: 'Ready', executionView: { boardBucket: 'Ready', isComplete: true,
    activeExecutions: [], lastExecution: { startedAtUtc: 'yesterday' } } }, false, false],
  ['活跃指派', { activeAssignmentId: 'a' }, undefined, true],
  ['已预留', { status: 'Reserved' }, undefined, true],
  ['已指派', { status: 'Assigned' }, undefined, true],
  ['执行中', { status: 'InProgress' }, undefined, true],
  ['等待中的工作流', {}, true, true],
  ['正在执行的节点', { executionView: { boardBucket: 'Running', isComplete: true,
    activeExecutions: [{ startedAtUtc: 'today' }] } }, undefined, true],
])('%s时按实际执行事实决定能否停止', async (_, extra, canStopExecution, visible) => {
  mount(extra, { canCompleteTodo: false, canStopExecution });
  expect(screen.queryByText('✓ 标记完成')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: '更多任务操作' }));
  await screen.findByRole('menuitem', { name: '关闭任务' });
  expect(!!screen.queryByRole('menuitem', { name: '停止执行' })).toBe(visible);
});
