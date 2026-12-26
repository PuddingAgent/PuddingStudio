import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { TaskDto } from '../../workspace-tasks/types';
import { preferredTaskView, useTaskCatalog as useCatalog } from '@/components/tasks/useTaskCatalog';

export function useTaskCatalog(workspace: string | undefined, managing: boolean) {
  const state = useCatalog(workspace, managing, preferredTaskView(workspace));
  const { catalog, reloadTasks } = state;
  const { page } = catalog;
  const position = useRef({ key: '', top: 0 });
  const [remembered, setRemembered] = useState<TaskDto[]>([]);
  useEffect(() => {
    setRemembered([]);
    position.current = { key: '', top: 0 };
  }, [workspace]);

  const applyTaskChanges = useCallback((changed: TaskDto[], removed: string[]) => {
    if (!changed.length && !removed.length) return;
    const ids = new Set([...removed, ...changed.map(t => t.taskId)]);
    setRemembered(old => [...changed, ...old.filter(t => !ids.has(t.taskId))]);
    reloadTasks();
  }, [reloadTasks]);
  const remember = useCallback((task: TaskDto) => applyTaskChanges([task], []), [applyTaskChanges]);

  // Detail tabs can outlive the search that opened them.
  const tasks = useMemo(() => {
    const byId = new Map(remembered.map(t => [t.taskId, t]));
    for (const task of page?.items ?? []) {
      const saved = byId.get(task.taskId);
      if (!saved || saved.version < task.version) byId.set(task.taskId, task);
    }
    return Array.from(byId.values());
  }, [page, remembered]);

  return { ...state, catalog: { ...catalog, position }, tasks, remember, applyTaskChanges };
}
