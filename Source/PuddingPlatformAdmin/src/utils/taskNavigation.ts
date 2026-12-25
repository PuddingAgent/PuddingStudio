import type { TaskFilters } from '@/components/tasks/taskListPagination';

// Use history state for the initial view only. Direct links retain the existing task list.
export const taskFilters = {
  pending: { onlyPendingForMe: true },
  running: { boardBucket: 'running' },
} as const satisfies Record<string, TaskFilters>;

export type TaskEntry = keyof typeof taskFilters | 'studio' | 'board' | 'schedules';

function readTaskEntry(state: unknown): TaskEntry | undefined {
  const entry = (state as { taskEntry?: unknown } | null)?.taskEntry;
  return entry === 'pending' ||
    entry === 'running' ||
    entry === 'studio' ||
    entry === 'board' ||
    entry === 'schedules'
    ? entry
    : undefined;
}

export function extractRequestedTaskWorkspaceId(
  id: string | undefined,
  search: string,
): string | undefined {
  const params = new URLSearchParams(search);
  return (
    id?.trim() ||
    params.get('workspace')?.trim() ||
    params.get('workspaceId')?.trim() ||
    undefined
  );
}

export function taskPanelProps(
  id: string | undefined,
  search: string,
  state: unknown,
) {
  return {
    workspaceId: extractRequestedTaskWorkspaceId(id, search) || 'default',
    initialEntry: readTaskEntry(state),
  };
}

export function buildTasksPath(workspaceId: string) {
  return '/workflows?workspace=' + encodeURIComponent(workspaceId);
}
