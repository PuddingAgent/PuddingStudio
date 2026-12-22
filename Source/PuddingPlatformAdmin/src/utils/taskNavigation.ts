import type { TaskFilters } from '@/components/tasks/taskListPagination';

// Use history state for the initial view only. Direct links retain the existing task list.
export const taskFilters = {
  pending: { onlyPendingForMe: true },
  running: { boardBucket: 'running' },
} as const satisfies Record<string, TaskFilters>;

export type TaskEntry = keyof typeof taskFilters | 'studio' | 'board';

function readTaskEntry(state: unknown): TaskEntry | undefined {
  const entry = (state as { taskEntry?: unknown } | null)?.taskEntry;
  return entry === 'pending' || entry === 'running' || entry === 'studio' || entry === 'board'
    ? entry
    : undefined;
}

export function taskPanelProps(
  id: string | undefined,
  search: string,
  state: unknown,
) {
  return {
    workspaceId:
      id || new URLSearchParams(search).get('workspace') || 'default',
    initialEntry: readTaskEntry(state),
  };
}

export function buildTasksPath(workspaceId: string) {
  return '/workflows?workspace=' + encodeURIComponent(workspaceId);
}
