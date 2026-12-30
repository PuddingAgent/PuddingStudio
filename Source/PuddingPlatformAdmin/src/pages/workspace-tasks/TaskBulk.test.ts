import { applyAction } from './TaskBulk';
import { assignTask } from '@/services/platform/api';

jest.mock('@/services/platform/api', () => ({
  ...jest.requireActual('@/services/platform/api'),
  assignTask: jest.fn(),
}));

type TaskDto = import('./types').TaskDto;
function makeTask(input: Partial<TaskDto>): TaskDto {
  return { ...input, version: 1 } as TaskDto;
}

it('批量指派跳过问题和未放行单，只提交已放行的任务', async () => {
  const results = await applyAction('default', [
    makeTask({ taskId: 'issue', status: 'Ready', workItemKind: 'issue' }),
    makeTask({ taskId: 'pending', status: 'Ready', workItemKind: 'defect', triageState: 'need_info' }),
    makeTask({ taskId: 'pass', status: 'Ready', workItemKind: 'defect', triageState: 'accepted' }),
  ], { agentId: 'a' }, {} as import('./useTaskOrganization').Organization);
  expect(assignTask).toHaveBeenCalledTimes(1);
  expect(assignTask).toHaveBeenCalledWith('default', 'pass', { agentId: 'a', expectedVersion: 1 });
  expect(results.map(item => item.succeeded)).toEqual([false, false, true]);
});
