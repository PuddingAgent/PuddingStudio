import { listTaskCatalog } from '@/services/platform/api';
import type { TaskCatalogPage, TaskCatalogParams, TaskDto, TaskScope } from '@/pages/workspace-tasks/types';

export const TASK_LIST_PAGE_SIZE = 50;
export type TaskFilters = Pick<TaskCatalogParams, 'executorId' | 'priority' | 'outcome' | 'onlyBlocked' | 'onlyAutoDispatch'>;
export type TaskSearch = TaskFilters & { scope: TaskScope; q?: string };

// Missing execution facts can mean a search for an executor returned no rows at all.
export function verified(page: TaskCatalogPage, scope: TaskScope) {
  const { board, active, ended, all } = page.counts;
  const total = page.counts[scope];
  return page.isComplete &&
    [active, ended, all, board.waiting, board.attention, board.running, board.ready]
      .every(n => Number.isSafeInteger(n) && n >= 0) &&
    board.waiting + board.attention + board.running + board.ready === active &&
    active + ended === all &&
    (page.nextCursor ? page.items.length < total : page.items.length === total) &&
    page.items.every(task => task.executionView?.isComplete);
}

// A poll refreshes the browsed depth. Ordinary searches only request the first page.
export async function fetchCatalog(
  workspace: string, params: TaskSearch, previous?: TaskCatalogPage,
  more = false, cancelled = () => false,
): Promise<TaskCatalogPage> {
  const rows = new Map<string, TaskDto>();
  if (more) previous?.items.forEach(t => rows.set(t.taskId, t));
  const depth = more ? rows.size + TASK_LIST_PAGE_SIZE : Math.max(TASK_LIST_PAGE_SIZE, previous?.items.length ?? 0);
  let cursor = more ? previous?.nextCursor ?? undefined : undefined;
  const seen = new Set<string>();
  let complete = !more || !!previous?.isComplete;
  for (;;) {
    if (cancelled()) throw new Error('Cancelled');
    const page = await listTaskCatalog(workspace, { ...params, cursor, limit: Math.min(500, depth - rows.size) });
    complete &&= page.isComplete;
    for (const task of page.items) rows.set(task.taskId, task);
    if (cursor) seen.add(cursor);
    if (page.nextCursor && (!page.items.length || seen.has(page.nextCursor))) throw new Error('Duplicate cursor');
    if (more || !page.nextCursor || rows.size >= depth)
      return { ...page, isComplete: complete, items: Array.from(rows.values()) };
    cursor = page.nextCursor;
  }
}
