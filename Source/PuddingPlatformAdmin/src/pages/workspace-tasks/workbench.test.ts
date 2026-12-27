import { descendants, matchesList, readView, readiness, taskTree, updateBatches } from './workbench';
import type { TaskDependencies, TaskDto, TaskModule, TaskLabel } from './types';

const row = (taskId: string, parentTaskId?: string) =>
  ({ taskId, parentTaskId, version: 2, status: 'Ready', workItemKind: 'task', moduleId: 'child' }) as TaskDto;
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

it('32 张卡一次提交状态和各自的版本，保留首次选中的版本及原顺序', async () => {
  const rows = Array.from({ length: 32 }, (_, i) => ({ ...row(String(i)), version: i + 1 }));
  const items = rows.map(({ taskId }) => ({ taskId, succeeded: true }));
  const submit = jest.fn().mockResolvedValue({ items: [...items].reverse() });
  const results = await updateBatches([...rows, { ...rows[0], version: 100 }], { status: 'Ready' }, submit);
  expect(submit).toHaveBeenCalledTimes(1);
  expect(submit).toHaveBeenCalledWith({
    status: 'Ready', taskIds: rows.map(t => t.taskId),
    expectedVersions: Object.fromEntries(rows.map(t => [t.taskId, t.version])),
  });
  expect(results).toEqual(items);
});

it('按 200 条分片，逐单保留返回码，缺项和整片失败均不可报成功', async () => {
  const rows = Array.from({ length: 201 }, (_, i) => row(String(i)));
  const submit = jest.fn().mockResolvedValueOnce({ items: [
    { taskId: '1', succeeded: false, code: 'task.version_conflict' }, { taskId: '0', succeeded: true },
  ] }).mockRejectedValueOnce(new Error());
  const result = await updateBatches([...rows, rows[0]], { clearMilestone: true }, submit);
  expect(submit.mock.calls[0][0].taskIds).toHaveLength(200);
  expect(submit.mock.calls[1][0]).toEqual({ taskIds: ['200'], expectedVersions: { '200': 2 }, clearMilestone: true });
  expect(result[1].code).toBe('task.version_conflict');
  expect(result.filter(x => !x.succeeded)).toHaveLength(200);
});

it('顶层默认按编号与创建时间倒序，可切正序与优先级，子任务始终按子编号正序', () => {
  const p100 = { ...row('p100'), taskNumber: 100, priority: 'p2', createdAtUtc: '2026-12-01T00:00:00Z', updatedAtUtc: '2026-12-03T00:00:00Z' } as TaskDto;
  const p256 = { ...row('p256'), taskNumber: 256, priority: 'p3', createdAtUtc: '2026-12-02T00:00:00Z', updatedAtUtc: '2026-12-02T00:00:00Z' } as TaskDto;
  const p50 = { ...row('p50'), taskNumber: 50, priority: 'p0', createdAtUtc: '2026-12-05T00:00:00Z', updatedAtUtc: '2026-12-06T00:00:00Z' } as TaskDto;
  const c2 = { ...row('c2', 'p256'), taskNumber: 256, subtaskNumber: 2, createdAtUtc: '2026-12-02T02:00:00Z' } as TaskDto;
  const c1 = { ...row('c1', 'p256'), taskNumber: 256, subtaskNumber: 1, createdAtUtc: '2026-12-02T03:00:00Z' } as TaskDto;
  const c3 = { ...row('c3', 'p256'), createdAtUtc: '2026-12-02T01:00:00Z' } as TaskDto;

  const desc = taskTree([p100, c2, p50, c3, p256, c1], new Map(), 'number_desc');
  expect(desc.map(t => t.taskId)).toEqual(['p256', 'p100', 'p50']);
  expect(desc[0].children?.map(t => t.taskId)).toEqual(['c1', 'c2', 'c3']);

  const asc = taskTree([p100, c2, p50, p256, c1], new Map(), 'number_asc');
  expect(asc.map(t => t.taskId)).toEqual(['p50', 'p100', 'p256']);
  expect(asc[2].children?.map(t => t.taskId)).toEqual(['c1', 'c2']);

  const byCreated = taskTree([p100, p50, p256], new Map(), 'created_desc');
  expect(byCreated.map(t => t.taskId)).toEqual(['p50', 'p256', 'p100']);

  const byUpdated = taskTree([p100, p50, p256], new Map(), 'updated_desc');
  expect(byUpdated.map(t => t.taskId)).toEqual(['p50', 'p100', 'p256']);

  const byPriority = taskTree([p100, p50, p256], new Map(), 'priority_asc');
  expect(byPriority.map(t => t.taskId)).toEqual(['p50', 'p100', 'p256']);
});
