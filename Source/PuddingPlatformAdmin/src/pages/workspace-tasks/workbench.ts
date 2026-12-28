import type { TaskFilters } from '@/components/tasks/taskListPagination';
import type { TaskSortMode } from '@/components/tasks/taskSort';
import {
  TASK_STATUS_WIRES, TASK_PRIORITY_WIRES, TASK_WORK_ITEM_KIND_WIRES,
  type BatchUpdateTaskItem, type BatchUpdateTasksRequest, type BatchUpdateTasksResult,
  type TaskDependencies, type TaskDto, type TaskLabel, type TaskModule, type TaskScope, type TaskWorkItemKindWire,
} from './types';

export const kindNames = { requirement: '需求', defect: '缺陷', issue: '问题', task: '任务' };
export const taskTypeNames = {
  general: '通用',
  implementation: '开发',
  test: '测试',
  review: '评审',
  research: '调研',
  documentation: '文档',
  deployment: '部署',
  operations: '运维',
};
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
      outcome: ['已办结', '验收通过', '历史未核验', '讨论已结束', '已关闭', '已取消'],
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

export function subtaskCounts(task: TaskDto, children: TaskDto[]) {
  const total = Math.max(task.childCount ?? 0, children.length);
  const done = task.completedChildCount ?? children.filter(t => t.status === 'Completed').length;
  const clampedDone = Math.min(done, total);
  const percent = total > 0 ? Math.round((clampedDone / total) * 100) : 0;
  return { done: clampedDone, total, percent };
}

export function subtaskProgress(task: TaskDto, children: TaskDto[]) {
  const { done, total } = subtaskCounts(task, children);
  return done + '/' + total;
}

export const TASK_SORT_OPTIONS: Array<{ value: TaskSortMode; label: string }> = [
  { value: 'number_desc', label: '编号倒序（最新）' },
  { value: 'number_asc', label: '编号正序' },
  { value: 'created_desc', label: '创建时间倒序' },
  { value: 'updated_desc', label: '更新时间倒序' },
  { value: 'priority_asc', label: '优先级最高' },
];

const PRIORITY_RANK: Record<TaskDto['priority'], number> = { p0: 0, p1: 1, p2: 2, p3: 3 };

function compareTimestamp(left: string | undefined, right: string | undefined, dir: 'asc' | 'desc'): number {
  const a = Date.parse(left || '');
  const b = Date.parse(right || '');
  const aOk = Number.isFinite(a);
  const bOk = Number.isFinite(b);
  if (!aOk && !bOk) return 0;
  if (!aOk) return 1;
  if (!bOk) return -1;
  if (a === b) return 0;
  return dir === 'desc' ? b - a : a - b;
}

export function compareSubtasks(a: TaskDto, b: TaskDto): number {
  const aNum = typeof a.subtaskNumber === 'number' && Number.isFinite(a.subtaskNumber) && a.subtaskNumber > 0
    ? a.subtaskNumber : null;
  const bNum = typeof b.subtaskNumber === 'number' && Number.isFinite(b.subtaskNumber) && b.subtaskNumber > 0
    ? b.subtaskNumber : null;
  if (aNum !== null && bNum !== null && aNum !== bNum) return aNum - bNum;
  if (aNum !== null && bNum === null) return -1;
  if (aNum === null && bNum !== null) return 1;
  return compareTimestamp(a.createdAtUtc, b.createdAtUtc, 'asc');
}

export function compareTopLevelTasks(
  a: TaskDto,
  b: TaskDto,
  mode: TaskSortMode = 'number_desc',
  readyScore?: (task: TaskDto) => number,
): number {
  const aNum = typeof a.taskNumber === 'number' && Number.isFinite(a.taskNumber) && a.taskNumber > 0 ? a.taskNumber : 0;
  const bNum = typeof b.taskNumber === 'number' && Number.isFinite(b.taskNumber) && b.taskNumber > 0 ? b.taskNumber : 0;

  if (mode === 'number_asc') {
    if (aNum > 0 && bNum > 0 && aNum !== bNum) return aNum - bNum;
    if (aNum > 0 && bNum === 0) return -1;
    if (aNum === 0 && bNum > 0) return 1;
    const created = compareTimestamp(a.createdAtUtc, b.createdAtUtc, 'asc');
    if (created !== 0) return created;
    return readyScore ? readyScore(b) - readyScore(a) : 0;
  }

  if (mode === 'created_desc') {
    const created = compareTimestamp(a.createdAtUtc, b.createdAtUtc, 'desc');
    if (created !== 0) return created;
    if (aNum !== bNum) return bNum - aNum;
    return readyScore ? readyScore(b) - readyScore(a) : 0;
  }

  if (mode === 'updated_desc') {
    const updated = compareTimestamp(a.updatedAtUtc, b.updatedAtUtc, 'desc');
    if (updated !== 0) return updated;
    if (aNum !== bNum) return bNum - aNum;
    return readyScore ? readyScore(b) - readyScore(a) : 0;
  }

  if (mode === 'priority_asc') {
    const prio = (PRIORITY_RANK[a.priority] ?? 9) - (PRIORITY_RANK[b.priority] ?? 9);
    if (prio !== 0) return prio;
    if (aNum !== bNum) return bNum - aNum;
    const created = compareTimestamp(a.createdAtUtc, b.createdAtUtc, 'desc');
    if (created !== 0) return created;
    return readyScore ? readyScore(b) - readyScore(a) : 0;
  }

  // 默认 number_desc：按 (taskNumber ?? 0, createdAtUtc) 倒序，最新在前
  if (aNum !== bNum) return bNum - aNum;
  const created = compareTimestamp(a.createdAtUtc, b.createdAtUtc, 'desc');
  if (created !== 0) return created;
  return readyScore ? readyScore(b) - readyScore(a) : 0;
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
export function taskTree(
  items: TaskDto[],
  deps: Map<string, TaskDependencies>,
  sortMode: TaskSortMode | 'catalog' = 'number_desc',
) {
  const rows = new Map<string, TaskRow>(items.map(task => [task.taskId, { ...task }]));
  const roots: TaskRow[] = [];
  const ready = (row: TaskDto) => Number(readiness(row, deps.get(row.taskId))?.color === 'green');
  for (const row of rows.values()) {
    const parent = row.parentTaskId ? rows.get(row.parentTaskId) : undefined;
    // 只允许两级。上级任务缺失、跨页或畸形环都不能吞掉子任务。
    if (parent && !parent.parentTaskId) {
      parent.children ??= [];
      parent.children.push(row);
    } else roots.push(row);
  }
  // 展开后的子任务始终按 subtaskNumber 升序（无编号按 createdAtUtc 升序）排列
  for (const row of roots) row.children?.sort(compareSubtasks);
  // Keep server tie-breakers stable as later pages arrive.
  return sortMode === 'catalog' ? roots : roots.sort((a, b) => compareTopLevelTasks(a, b, sortMode, ready));
}

export type FieldChange = Omit<BatchUpdateTasksRequest, 'taskIds' | 'expectedVersions'>;
export async function updateBatches(tasks: TaskDto[], patch: FieldChange,
  submit: (request: BatchUpdateTasksRequest) => Promise<BatchUpdateTasksResult>) {
  const results: BatchUpdateTaskItem[] = [];
  const versions = new Map<string, number>();
  for (const task of tasks) {
    if (!versions.has(task.taskId)) versions.set(task.taskId, task.version);
  }
  const ids = [...versions.keys()];
  for (let start = 0; start < ids.length; start += 200) {
    const taskIds = ids.slice(start, start + 200);
    try {
      const expectedVersions = Object.fromEntries(taskIds.map(id => [id, versions.get(id)!]));
      const response = await submit({ ...patch, taskIds, expectedVersions });
      const byId = new Map(response.items.map(item => [item.taskId, item]));
      for (const taskId of taskIds) results.push(byId.get(taskId) ?? { taskId, succeeded: false });
    } catch {
      for (const taskId of taskIds) results.push({ taskId, succeeded: false });
    }
  }
  return results;
}
