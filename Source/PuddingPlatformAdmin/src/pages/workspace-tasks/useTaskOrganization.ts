import { useContext, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { taskOrganization } from '@/services/platform/taskOrganizationApi';
import type { TaskDependencies, TaskDto, TaskLabel, TaskMilestone, TaskModule, TaskSavedView } from './types';
import { TaskDagContext } from './TaskDagContext';
import { needsEvaluation } from './workbench';

interface Directory {
  modules: TaskModule[];
  milestones: TaskMilestone[];
  labels: TaskLabel[];
  views: TaskSavedView[];
}
const empty: Directory = { modules: [], milestones: [], labels: [], views: [] };

// WM-1 tags and dependency evaluations are per-task. Limit fan-out and reuse unchanged
// entries across catalog polls. Never publish an old query over a newer one.
function useRows<T>(ids: string[], read: (id: string) => Promise<T>, revision: number) {
  const cache = useRef(new Map<string, T>());
  const [result, setResult] = useState({ data: cache.current, failed: false, pending: false });
  useEffect(() => {
    cache.current = new Map();
    setResult({ data: cache.current, failed: false, pending: false });
  }, [read, revision]);
  useEffect(() => {
    let cancelled = false;
    const current = cache.current;
    const wanted = new Set(ids);
    for (const id of current.keys()) if (!wanted.has(id)) current.delete(id);
    const missing = ids.filter(id => !current.has(id));
    if (!missing.length) {
      setResult(previous => previous.data.size === current.size && !previous.pending && !previous.failed
        ? previous : { data: new Map(current), pending: false, failed: false });
      return;
    }
    let failed = false;
    let index = 0;
    async function worker() {
      while (!cancelled && index < missing.length) {
        const id = missing[index++];
        try {
          const value = await read(id);
          if (!cancelled) current.set(id, value);
        } catch { failed = true; }
      }
    }
    setResult({ data: new Map(current), pending: !!missing.length, failed });
    void Promise.all(Array.from({ length: Math.min(6, missing.length) }, worker)).then(() => {
      if (!cancelled) setResult({ data: new Map(current), pending: false, failed });
    });
    return () => { cancelled = true; };
  }, [read, ids, revision]);
  return result;
}

export function useTaskOrganization(workspace: string, items: TaskDto[], enabled: boolean, revision: number) {
  const api = useMemo(() => taskOrganization(workspace), [workspace]);
  const [directory, setDirectory] = useState(empty);
  const [unavailable, setUnavailable] = useState<string[]>([]);
  const [refresh, setRefresh] = useState(0);
  const reload = useCallback(() => setRefresh(n => n + 1), []);
  useEffect(() => {
    if (!enabled) return;
    let cancelled = false;
    const names = ['模块', '标签', '里程碑', '收藏视图'];
    void Promise.allSettled([api.modules.list(), api.labels.list(), api.milestones.list(), api.views.list()])
      .then(results => {
        if (cancelled) return;
        const [modules, labels, milestones, views] = results;
        const rows = <T,>(result: PromiseSettledResult<T[]>) =>
          result.status === 'fulfilled' && Array.isArray(result.value) ? result.value : [];
        setDirectory({ modules: rows(modules), milestones: rows(milestones), labels: rows(labels), views: rows(views) });
        setUnavailable(names.filter((_, i) => results[i].status === 'rejected'));
      });
    return () => { cancelled = true; };
  }, [api, enabled, revision, refresh]);
  const labelIds = useMemo(() => enabled && directory.labels.length ? items.map(t => t.taskId) : [],
    [enabled, items, directory.labels]);
  const dag = useContext(TaskDagContext);
  const nodes = dag?.nodes;
  const evaluations = useMemo(() => {
    if (!nodes) return;
    const result = new Map<string, TaskDependencies>();
    for (const [id, { waitingOnTaskIds, brokenByTaskIds }] of nodes) {
      result.set(id, { evaluation: {
        waitingOnTaskIds, brokenByTaskIds, reasonCode: brokenByTaskIds.length
          ? 'dependency_terminal_without_completion' : waitingOnTaskIds.length ? 'waiting_dependency' : 'dependencies_satisfied',
      } });
    }
    return result;
  }, [nodes]);
  const dependencyIds = useMemo(() => enabled && !nodes ? items.filter(needsEvaluation).map(t => t.taskId) : [], [enabled, items, nodes]);
  const labels = useRows(labelIds, api.taskLabels, revision + refresh);
  const dependencies = useRows(dependencyIds, api.dependencies, revision + refresh);
  return { ...directory, api, reload, labelsByTask: labels.data, dependencies: evaluations ?? dependencies.data,
    pending: labels.pending || dependencies.pending,
    errors: [...unavailable, ...(labels.failed ? ['单据标签'] : []), ...(dependencies.failed ? ['前置单'] : [])] };
}

export type Organization = ReturnType<typeof useTaskOrganization>;
