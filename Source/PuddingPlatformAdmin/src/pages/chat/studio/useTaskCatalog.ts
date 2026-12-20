import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { TaskCatalogPage, TaskDto, TaskScope } from '../../workspace-tasks/types';
import { fetchCatalog, verified, type TaskFilters } from './taskListPagination';

type View = '待我处理' | '任务看板' | '列表';
type Result = { key: string; page?: TaskCatalogPage; failed?: boolean; loadingMore?: boolean };

export function useTaskCatalog(workspace: string | undefined, managing: boolean) {
  const [taskView, setTaskView] = useState<View>('待我处理');
  const [query, setQuery] = useState('');
  const [filters, setFilters] = useState<TaskFilters>({});
  const [listScope, setScope] = useState<TaskScope>('active');
  const scope = taskView === '列表' ? listScope : 'active';
  const q = query.trim() || undefined;
  const params = useMemo(() => ({ ...filters, q, scope }), [filters, q, scope]);
  const key = JSON.stringify([workspace, params]);
  const position = useRef({ key: '', top: 0 });
  const [result, setResult] = useState<Result>();
  const latest = useRef<Result | undefined>(undefined);
  const generation = useRef(0);
  const pending = useRef(false);
  const [remembered, setRemembered] = useState<TaskDto[]>([]);
  const [revision, setRevision] = useState(0);
  const reloadTasks = useCallback(() => setRevision(n => n + 1), []);
  const publish = useCallback((value?: Result) => {
    latest.current = value;
    setResult(value);
  }, []);

  useEffect(() => {
    publish(undefined);
    setRemembered([]);
    setQuery('');
    setFilters({});
    setScope('active');
    position.current = { key: '', top: 0 };
  }, [workspace, publish]);

  const load = useCallback(async (more = false) => {
    if (!workspace || pending.current) return;
    const previous = latest.current?.key === key ? latest.current.page : undefined;
    if (more && !previous?.nextCursor) return;
    const ticket = ++generation.current;
    pending.current = true;
    if (more) publish({ key, page: previous, loadingMore: true });
    try {
      const page = await fetchCatalog(workspace, params, previous, more, () => ticket !== generation.current);
      if (ticket === generation.current) publish({ key, page });
    } catch {
      if (ticket === generation.current) publish({ key, failed: true, page: previous });
    } finally {
      if (ticket === generation.current) pending.current = false;
    }
  }, [workspace, key, params, publish]);

  useEffect(() => {
    if (!managing || !workspace) return;
    // Retain the loaded window in the provider while details are open.
    const delay = q && latest.current?.key !== key ? 220 : 0;
    const start = window.setTimeout(() => void load(), delay);
    const timer = window.setInterval(() => {
      if (!document.hidden) void load();
    }, 15000);
    return () => {
      generation.current++;
      pending.current = false;
      window.clearTimeout(start);
      window.clearInterval(timer);
    };
  }, [managing, workspace, key, q, load, revision]);

  const current = result?.key === key ? result : undefined;
  const page = current?.page;
  const failed = !!current?.failed;
  const complete = !failed && !!page && verified(page, scope);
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

  return {
    taskView, setTaskView, query, setQuery, scope, setScope, filters, setFilters,
    catalog: { page, key, complete, position, loadingMore: !!current?.loadingMore },
    tasks, total: complete ? page?.counts.all : undefined,
    failed, busy: !page && !failed, reloadTasks, remember, applyTaskChanges,
    loadMoreTasks: useCallback(() => load(true), [load]),
  };
}
