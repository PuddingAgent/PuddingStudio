import { request } from '@umijs/max';
import { useEffect, useMemo, useState } from 'react';
import type { TaskDto } from './types';
import { projectFamilies } from './workbench';

const base = (workspace: string) => '/api/workspaces/' + encodeURIComponent(workspace) + '/tasks';

export function setTaskParent(workspace: string, task: Pick<TaskDto, 'taskId' | 'version'>, parentTaskId: string | null) {
  return request<TaskDto>(base(workspace) + '/' + encodeURIComponent(task.taskId) + '/parent', {
    method: 'PUT', data: { expectedVersion: task.version, parentTaskId }, skipErrorHandler: true,
  });
}

async function fetchFamilies(workspace: string, ids: string[]) {
  const tasks: TaskDto[] = [];
  for (let i = 0; i < ids.length; i += 100) {
    const page = await request<TaskDto[]>(base(workspace) + '/hierarchy', {
      method: 'GET', params: { ids: ids.slice(i, i + 100).join(',') }, skipErrorHandler: true,
    });
    tasks.push(...page);
  }
  return tasks;
}

// Only hydrate incomplete groups. A search, a cursor or the active scope can split a family.
export function useTaskFamilies(workspace: string | undefined, matches: TaskDto[], filtered: boolean, source = matches, detail = false) {
  const [attempt, retry] = useState(0);
  const requestKey = useMemo(() => {
    const known = new Map(source.map(t => [t.taskId, t]));
    const loaded = new Map<string, number>();
    for (const { parentTaskId: id } of source) if (id) loaded.set(id, (loaded.get(id) ?? 0) + 1);
    const missing = new Set<string>();
    for (const t of matches) {
      const id = t.parentTaskId || t.taskId;
      const parent = known.get(id);
      if (detail || !parent || (parent.childCount ?? 0) > (loaded.get(id) ?? 0)) missing.add(id);
    }
    return JSON.stringify([...missing].sort());
  }, [matches, source, detail]);
  // Label and dependency lookups may recompute matches without changing the requested groups.
  const ids = useMemo<string[]>(() => JSON.parse(requestKey), [requestKey]);
  const [result, setResult] = useState<{ workspace: string; ids: string[]; tasks: TaskDto[]; failed?: boolean }>();
  useEffect(() => {
    if (!workspace || !ids.length) return;
    let active = true;
    fetchFamilies(workspace, ids).then(tasks => {
      if (active) setResult({ workspace, ids, tasks });
    }).catch(() => {
      if (active) setResult({ workspace, ids, tasks: [], failed: true });
    });
    return () => { active = false; };
  }, [workspace, ids, attempt, source]);
  const current = result && result.workspace === workspace && result.ids === ids ? result : undefined;
  const projection = useMemo(() => {
    const rows = new Map(source.map(t => [t.taskId, t]));
    for (const task of current?.tasks ?? []) {
      if (task.workspaceId === workspace && (rows.get(task.taskId)?.version ?? 0) <= task.version)
        rows.set(task.taskId, task);
    }
    return projectFamilies(matches, [...rows.values()], filtered);
  }, [workspace, matches, source, current, filtered]);
  return { ...projection, failed: current?.failed, pending: !!workspace && !!ids.length && !current,
    reload: () => retry(n => n + 1) };
}

export function useFoldPreference(workspace: string, view: string) {
  const key = 'pudding.taskFold.' + JSON.stringify([workspace, view]);
  const [saved, setSaved] = useState(() => ({ key, ids: read(key) }));
  function read(name: string): string[] {
    try {
      const value: unknown = JSON.parse(localStorage.getItem(name) || '[]');
      if (Array.isArray(value)) return value.filter(id => typeof id === 'string');
    } catch { /* Private browsing or damaged preference. */ }
    return [];
  }
  function save(ids: string[]) {
    setSaved({ key, ids });
    try { localStorage.setItem(key, JSON.stringify(ids)); } catch { /* In-memory only. */ }
  }
  return [saved.key === key ? saved.ids : read(key), save] as const;
}
