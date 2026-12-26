import { request } from '@umijs/max';
import { taskDagApi, dependencyError } from './taskDagApi';
import { stageError } from './taskStageV2Api';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));

it('编码工作区和任务路径，透传聚焦、空数组替换、候选预检及单边方向', async () => {
  const api = taskDagApi('team/a');
  const root = '/api/workspaces/team%2Fa';
  const params = { parentTaskId: 'p', includeTerminal: false, includeExternalAnchors: true };
  const patch = { dependsOnTaskIds: [], expectedVersion: 3, allowEarlyResearch: false };
  const edge = { predecessorTaskId: 'B', successorTaskId: 'A', allowEarlyResearch: true };
  await api.graph(params);
  await api.replace('a/b', patch);
  await api.validate('a/b', ['B']);
  await api.add(edge);
  await api.remove('e/1');
  expect((request as jest.Mock).mock.calls).toEqual([
    [root + '/tasks/dag', expect.objectContaining({ method: 'GET', params })],
    [root + '/tasks/a%2Fb/dependencies', expect.objectContaining({ method: 'PUT', data: patch })],
    [root + '/tasks/a%2Fb/dependencies/validate', expect.objectContaining({
      method: 'POST', data: { candidatePredecessorIds: ['B'] },
    })],
    [root + '/dependencies', expect.objectContaining({ method: 'POST', data: edge })],
    [root + '/dependencies/e%2F1', expect.objectContaining({ method: 'DELETE' })],
  ]);
});

it('保留完整闭环路径和阶段修复建议', () => {
  expect(dependencyError({ response: { data: { code: 'task.dependency_cycle',
    cyclePath: ['A', 'B', 'C', 'A'] } } })).toContain('A → B → C → A');
  expect(dependencyError({ code: 'task.dependency_self_reference' })).toContain('自身');
  expect(dependencyError({ data: { code: 'task.dependency_task_not_found' } })).toContain('重新选择');
  expect(stageError({ code: 'stage.waiting_dependency' })).toContain('先完成');
  expect(stageError({ code: 'stage.dependency_broken' })).toContain('修改依赖');
});
