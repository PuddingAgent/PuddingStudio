import type { TaskFilters } from '@/components/tasks/taskListPagination';
import {
  TASK_STATUS_WIRES, TASK_PRIORITY_WIRES, TASK_WORK_ITEM_KIND_WIRES,
  type BatchUpdateTaskItem, type BatchUpdateTasksRequest, type BatchUpdateTasksResult,
  type TaskDependencies, type TaskDto, type TaskLabel, type TaskModule, type TaskScope, type TaskWorkItemKindWire,
} from './types';

export const kindNames = { requirement: '需求', defect: '缺陷', issue: '问题', task: '任务' };
export const labelColors = { gray: 'default', red: 'red', orange: 'orange', amber: 'gold',
  green: 'green', teal: 'cyan', blue: 'blue', purple: 'purple', pink: 'magenta' };

export interface ListFilter {
  moduleId?: string | null; // null = 未归类，undefined = 不限
  milestoneId?: string | null;
  kind?: TaskWorkItemKindWire;
  labels?: string[];
  ready?: boolean;
}
export interface ViewFilter {
  list: ListFilter;
  filters: TaskFilters;
  query: string;
  scope: TaskScope;
}

// 收藏是可由其他客户端写入的 JSON。仅恢复支持的条件，禁止注入分页参数。
export function readView(json: string): ViewFilter | undefined {
  try {
    const { list, filters, query, scope } = JSON.parse(json);
    if (!['all', 'active', 'ended'].includes(scope) || typeof query !== 'string' || query.length > 300 ||
        !list || !filters || typeof list !== 'object' || typeof filters !== 'object' ||
        Array.isArray(list) || Array.isArray(filters)) return;
    const options: Record<string, readonly string[]> = {
      kind: TASK_WORK_ITEM_KIND_WIRES, priority: TASK_PRIORITY_WIRES, status: TASK_STATUS_WIRES,
      boardBucket: ['waiting', 'attention', 'running', 'ready'],
      outcome: ['验收通过', '历史未核验', '讨论已结束', '已关闭', '已取消'],
    };
    for (const [key, value] of Object.entries(list)) {
      if (key === 'kind' ? !options.kind.includes(String(value)) || typeof value !== 'string'
        : key === 'labels' ? !Array.isArray(value) || !value.every(id => typeof id === 'string')
        : key === 'ready' ? typeof value !== 'boolean'
        : !['moduleId', 'milestoneId'].includes(key) || (value !== null && typeof value !== 'string')) return;
    }
    for (const [key, value] of Object.entries(filters)) {
      if (['onlyBlocked', 'onlyPendingForMe', 'onlyAutoDispatch'].includes(key)) {
        if (typeof value !== 'boolean') return;
      } else if (typeof value !== 'string' || value.length > 300) return;
      else if (['priority', 'boardBucket', 'status', 'outcome'].includes(key)) {
        if (!options[key].includes(value)) return;
      } else if (['updatedFromUtc', 'updatedBeforeUtc'].includes(key)) {
        if (!Number.isFinite(Date.parse(value))) return;
      } else if (!['executorId', 'preferredAgentId', 'branch', 'workflow'].includes(key)) return;
    }
    return { list, filters, query, scope };
  } catch { return; }
}

export function descendants(modules: TaskModule[], id: string) {
  const ids = new Set([id]);
  for (const parent of ids) {
    for (const item of modules) if (item.parentModuleId === parent) ids.add(item.moduleId);
  }
  return ids;
}

export function needsEvaluation(task: TaskDto) {
  return ['Backlog', 'Ready', 'Deferred', 'Blocked'].includes(task.status) &&
    (!task.executionView || ['Ready', 'Attention'].includes(task.executionView.boardBucket));
}

export function readiness(task: TaskDto, deps?: TaskDependencies) {
  if (!needsEvaluation(task)) return;
  const evaluation = deps?.evaluation;
  if (evaluation?.reasonCode === 'dependency_terminal_without_completion')
    return { name: '前置单未完成就结束', ids: evaluation.brokenByTaskIds, color: 'red' };
  if (evaluation?.reasonCode === 'waiting_dependency')
    return { name: '等待前置单', ids: evaluation.waitingOnTaskIds, color: 'gold' };
  if (evaluation?.reasonCode === 'dependencies_satisfied' && task.status === 'Ready' &&
      (!task.executionView || (task.executionView.isComplete && task.executionView.boardBucket === 'Ready')))
    return { name: '就绪可启动', ids: [], color: 'green' };
  return;
}

export function matchesList(items: TaskDto[], filter: ListFilter, modules: TaskModule[],
  labels: Map<string, TaskLabel[]>, deps: Map<string, TaskDependencies>) {
  const ids = filter.moduleId ? descendants(modules, filter.moduleId) : undefined;
  return items.filter(task =>
    (!filter.kind || task.workItemKind === filter.kind) &&
    (filter.moduleId === undefined || (ids ? ids.has(task.moduleId ?? '') : !task.moduleId)) &&
    (filter.milestoneId === undefined || (task.milestoneId ?? null) === filter.milestoneId) &&
    (!filter.ready || readiness(task, deps.get(task.taskId))?.color === 'green') &&
    (!filter.labels?.length || filter.labels.every(id => labels.get(task.taskId)?.some(label => label.labelId === id))));
}

export function subtaskProgress(task: TaskDto, children: TaskDto[]) {
  const total = task.childCount ?? children.length;
  const done = task.completedChildCount ?? children.filter(t => t.status === 'Completed').length;
  return done + '/' + total;
}

// Keep context out of catalog counts and "select all matches". Only show matched siblings when filtering.
export function projectFamilies(matches: TaskDto[], available: TaskDto[], filtered: boolean) {
  const hits = new Set(matches.map(t => t.taskId));
  const parents = new Set(matches.map(t => t.parentTaskId).filter(Boolean));
  const all = available.filter(t => hits.has(t.taskId) || parents.has(t.taskId) ||
    (t.parentTaskId && (parents.has(t.parentTaskId) || hits.has(t.parentTaskId))));
  const visible = filtered ? all.filter(t => !t.parentTaskId || hits.has(t.taskId) ||
    (hits.has(t.parentTaskId) && !parents.has(t.parentTaskId))) : all;
  return { all, visible, hits };
}

export type TaskRow = TaskDto & { children?: TaskRow[] };
export function taskTree(items: TaskDto[], deps: Map<string, TaskDependencies>) {
  const rows = new Map<string, TaskRow>(items.map(task => [task.taskId, { ...task }]));
  const roots: TaskRow[] = [];
  const ready = (row: TaskRow) => Number(readiness(row, deps.get(row.taskId))?.color === 'green');
  const compare = (a: TaskRow, b: TaskRow) => ready(b) - ready(a);
  for (const row of rows.values()) {
    const parent = row.parentTaskId ? rows.get(row.parentTaskId) : undefined;
    // 只允许两级。上级任务缺失、跨页或畸形环都不能吞掉子任务。
    if (parent && !parent.parentTaskId) (parent.children ??= []).push(row);
    else roots.push(row);
  }
  for (const row of roots) row.children?.sort(compare);
  return roots.sort(compare);
}

export type FieldChange = Omit<BatchUpdateTasksRequest, 'taskIds'>;
export async function updateBatches(tasks: TaskDto[], patch: FieldChange,
  submit: (request: BatchUpdateTasksRequest) => Promise<BatchUpdateTasksResult>) {
  const results: BatchUpdateTaskItem[] = [];
  const ids = [...new Set(tasks.map(t => t.taskId))];
  for (let start = 0; start < ids.length; start += 200) {
    const taskIds = ids.slice(start, start + 200);
    try {
      const response = await submit({ ...patch, taskIds });
      const byId = new Map(response.items.map(item => [item.taskId, item]));
      for (const taskId of taskIds) results.push(byId.get(taskId) ?? { taskId, succeeded: false });
    } catch {
      for (const taskId of taskIds) results.push({ taskId, succeeded: false });
    }
  }
  return results;
}
