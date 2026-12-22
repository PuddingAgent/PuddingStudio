import { descendants, matchesList, readView, readiness, taskTree, updateBatches } from './workbench';
import type { TaskDependencies, TaskDto, TaskModule, TaskLabel } from './types';

const row = (taskId: string, parentTaskId?: string) =>
  ({ taskId, parentTaskId, status: 'Ready', workItemKind: 'task', moduleId: 'child' }) as TaskDto;
const evaluated = (reasonCode: TaskDependencies['evaluation']['reasonCode']) =>
  ({ evaluation: { reasonCode, waitingOnTaskIds: ['x'], brokenByTaskIds: [] } });
const ready = evaluated('dependencies_satisfied');
const modules = [{ moduleId: 'root' }, { moduleId: 'child', parentModuleId: 'root' }] as TaskModule[];

it('父子顺序无关，筛选缺父单仍保留子单，就绪同级置顶', () => {
  const child = row('b', 'a');
  const rows = taskTree([child, row('a'), row('c')], new Map([['c', ready]]));
  expect(rows.map(t => t.taskId)).toEqual(['c', 'a']);
  expect(rows[1].children).toEqual([child]);
  expect(taskTree([child], new Map())).toEqual([child]);
  expect(taskTree([row('a', 'b'), child], new Map())).toHaveLength(2);
  expect(child).not.toHaveProperty('children');
});

it('依赖未核实、等待、异常、未进入 Ready 均不会误报可启动', () => {
  expect(readiness(row('a'))).toBeUndefined();
  expect(readiness(row('a'), ready)?.name).toBe('就绪可启动');
  expect(readiness({ ...row('a'), status: 'Backlog' }, ready)).toBeUndefined();
  expect(readiness(row('a'), evaluated('waiting_dependency'))?.name).toBe('等待前置单');
  expect(readiness(row('a'), evaluated('dependency_terminal_without_completion'))?.color).toBe('red');
});

it('目录包含子目录，多个标签必须同时命中，未归类与不限不同', () => {
  expect([...descendants(modules, 'root')]).toEqual(['root', 'child']);
  const rows = [row('a'), row('b'), { ...row('c'), moduleId: undefined }];
  const tags = new Map([['a', [{ labelId: '1' }, { labelId: '2' }]], ['b', [{ labelId: '2' }]]]) as Map<string, TaskLabel[]>;
  expect(matchesList(rows, { moduleId: 'root', labels: ['1', '2'] }, modules, tags, new Map())).toEqual([rows[0]]);
  expect(matchesList(rows, { moduleId: null }, modules, tags, new Map())).toEqual([rows[2]]);
  expect(matchesList(rows, { ready: true }, modules, tags, new Map([['b', ready]]))).toEqual([rows[1]]);
});

it('收藏恢复只接受工作台支持的筛选字段', () => {
  const view = { list: { kind: 'task', labels: ['l'] }, query: '设计', scope: 'active', filters: { priority: 'p2' } };
  expect(readView(JSON.stringify(view))).toEqual(view);
  expect(readView('{')).toBeUndefined();
  expect(readView(JSON.stringify({ ...view, filters: { cursor: 'abc' } }))).toBeUndefined();
  expect(readView(JSON.stringify({ ...view, list: { labels: [1] } }))).toBeUndefined();
});

it('按 200 条分片，逐单保留返回码，缺项和整片失败均不可报成功', async () => {
  const rows = Array.from({ length: 201 }, (_, i) => row(String(i)));
  const submit = jest.fn().mockResolvedValueOnce({ items: [
    { taskId: '1', succeeded: false, code: 'task.version_conflict' }, { taskId: '0', succeeded: true },
  ] }).mockRejectedValueOnce(new Error());
  const result = await updateBatches([...rows, rows[0]], { clearMilestone: true }, submit);
  expect(submit.mock.calls[0][0].taskIds).toHaveLength(200);
  expect(submit.mock.calls[1][0]).toEqual({ taskIds: ['200'], clearMilestone: true });
  expect(result[1].code).toBe('task.version_conflict');
  expect(result.filter(x => !x.succeeded)).toHaveLength(200);
});
