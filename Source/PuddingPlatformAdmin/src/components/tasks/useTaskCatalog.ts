import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { TaskCatalogPage, TaskScope } from '@/pages/workspace-tasks/types';
import { fetchCatalog, verified, type TaskFilters } from './taskListPagination';
import { TASK_SORT_PARAMS, useTaskSortPreference } from './taskSort';

type View = '待我确认' | '任务看板' | '列表' | '表格' | 'DAG 流程图';

export function preferredTaskView(workspace: string | undefined): View {
  try {
    const value = localStorage.getItem('pudding.taskView.' + workspace);
    if (value === '任务看板' || value === '表格' || value === 'DAG 流程图') return value;
  } catch { /* storage unavailable */ }
  return '列表';
}

export function rememberTaskView(workspace: string, view: View) {
  try { localStorage.setItem('pudding.taskView.' + workspace, view); } catch { /* private browsing */ }
}
type Result = { key: string; page?: TaskCatalogPage; failed?: boolean; loadingMore?: boolean };

const emptyFilters: TaskFilters = {};

export function useTaskCatalog(
  workspace: string | undefined,
  managing: boolean,
  initialView: View = '待我确认',
  poll = true,
  initialFilters: TaskFilters = emptyFilters,
) {
  const [taskView, setTaskView] = useState<View>(initialView);
  const [query, setQuery] = useState('');
  const [filters, setFilters] = useState<TaskFilters>(initialFilters);
  const [listScope, setScope] = useState<TaskScope>('active');
  const sort = useTaskSortPreference(workspace ?? '');
  const tabular = taskView === '列表' || taskView === '表格';
  const scope = tabular ? listScope : 'active';
  const order = TASK_SORT_PARAMS[tabular ? sort[0] : 'number_desc'];
  const q = query.trim() || undefined;
  // A cursor belongs to one server order. Changing the key also discards in-flight pages.
  const params = useMemo(() => ({ ...filters, q, scope, ...order }), [filters, q, scope, order]);
  const key = JSON.stringify([workspace, params]);
  const [result, setResult] = useState<Result>();
  const latest = useRef<Result | undefined>(undefined);
  const generation = useRef(0);
  const pending = useRef(false);
  const stale = useRef(false);
  const [revision, setRevision] = useState(0);
  const reloadTasks = useCallback(() => setRevision(n => n + 1), []);
  const invalidate = useCallback(() => {
    if (pending.current) stale.current = true;
    else reloadTasks();
  }, [reloadTasks]);
  const publish = useCallback((value?: Result) => {
    latest.current = value;
    setResult(value);
  }, []);

  useEffect(() => {
    publish(undefined);
    setQuery('');
    setFilters(initialFilters);
    setScope('active');
  }, [workspace, publish, initialFilters]);

  useEffect(() => {
    // Even A → B → A before B resolves must start over, without restoring A's old depth.
    if (latest.current && latest.current.key !== key) publish(undefined);
  }, [key, publish]);

  const load = useCallback(async (more = false, all = false) => {
    if (!workspace || pending.current) return;
    const previous = latest.current?.key === key ? latest.current.page : undefined;
    if (more && !previous?.nextCursor) return;
    const ticket = ++generation.current;
    pending.current = true;
    if (more) publish({ key, page: previous, loadingMore: true });
    try {
      const page = await fetchCatalog(workspace, params, previous, more, () => ticket !== generation.current, all);
      if (ticket === generation.current) publish({ key, page });
    } catch {
      if (ticket === generation.current) publish({ key, failed: true, page: previous });
    } finally {
      if (ticket === generation.current) {
        pending.current = false;
        if (stale.current) reloadTasks();
      }
    }
  }, [workspace, key, params, publish, reloadTasks]);

  useEffect(() => {
    if (!managing || !workspace) return;
    // Retain the loaded window in the provider while details are open.
    const delay = q && latest.current?.key !== key ? 220 : 0;
    const start = window.setTimeout(() => void load(), delay);
    const timer = window.setInterval(() => {
      if (poll && !document.hidden) void load();
    }, 15000);
    return () => {
      generation.current++;
      stale.current = false;
      pending.current = false;
      window.clearTimeout(start);
      window.clearInterval(timer);
    };
  }, [managing, workspace, key, q, load, revision, poll]);

  const current = result?.key === key ? result : undefined;
  const page = current?.page;
  const failed = !!current?.failed;
  const complete = !failed && !!page && verified(page, scope);
  return {
    taskView, setTaskView, query, setQuery, scope, setScope, filters, setFilters, sort, revision,
    catalog: { page, key, complete, loadingMore: !!current?.loadingMore },
    total: complete ? page?.counts.all : undefined,
    failed, busy: !page && !failed, reloadTasks, invalidate,
    loadAllTasks: useCallback(() => load(true, true), [load]),
    loadMoreTasks: useCallback(() => load(true), [load]),
  };
}
