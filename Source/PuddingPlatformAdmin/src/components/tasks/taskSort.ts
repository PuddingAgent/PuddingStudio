import { useState } from 'react';
import type { TaskCatalogParams } from '@/pages/workspace-tasks/types';

type Order = Required<Pick<TaskCatalogParams, 'sortBy' | 'sortDir'>>;
export const TASK_SORT_PARAMS = {
  number_desc: { sortBy: 'number', sortDir: 'desc' },
  number_asc: { sortBy: 'number', sortDir: 'asc' },
  created_desc: { sortBy: 'createdAt', sortDir: 'desc' },
  updated_desc: { sortBy: 'updatedAt', sortDir: 'desc' },
  priority_asc: { sortBy: 'priority', sortDir: 'asc' },
} as const satisfies Record<string, Order>;
export type TaskSortMode = keyof typeof TASK_SORT_PARAMS;

function readSortMode(key: string): TaskSortMode {
  try {
    const value = localStorage.getItem(key);
    if (value && Object.hasOwn(TASK_SORT_PARAMS, value)) return value as TaskSortMode;
  } catch {
    /* Storage can be disabled. */
  }
  return 'number_desc';
}

export function useTaskSortPreference(workspaceId: string) {
  const key = 'pudding.taskTable.sortMode.v1.' + workspaceId;
  const [saved, setSaved] = useState(() => ({ key, mode: readSortMode(key) }));
  const mode = saved.key === key ? saved.mode : readSortMode(key);
  function setMode(next: TaskSortMode) {
    setSaved({ key, mode: next });
    try {
      localStorage.setItem(key, next);
    } catch {
      /* Storage can be disabled. */
    }
  }
  return [mode, setMode] as const;
}
