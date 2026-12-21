import { useEffect, useState, type Dispatch, type SetStateAction } from 'react';
import type { TaskPipelineRunRecord as Run } from '@/services/platform/pipelineTypes';

export function mergeRun(list: Run[], next: Run) {
  const previous = list.find((r) => r.runId === next.runId);
  if (
    previous &&
    Date.parse(previous.updatedAtUtc) > Date.parse(next.updatedAtUtc)
  )
    return list;
  return [next, ...list.filter((r) => r.runId !== next.runId)].sort(
    (a, b) => Date.parse(b.createdAtUtc) - Date.parse(a.createdAtUtc),
  );
}

export const loadPipelines = (): Promise<
  typeof import('@/services/platform/pipelineApi')
> =>
  process.env.NODE_ENV === 'test'
    ? Promise.resolve(require('@/services/platform/pipelineApi'))
    : import('@/services/platform/pipelineApi');

export function useTaskOverview(
  workspaceId: string | undefined, watching: boolean, revision: number, setRuns: Dispatch<SetStateAction<Run[]>>,
) {
  const [overviewError, setOverviewError] = useState(false);
  useEffect(() => {
    if (!watching || !workspaceId) return;
    let alive = true;
    let timer: number;
    const poll = async () => {
      try {
        if (document.hidden) return;
        const api = await loadPipelines();
        const latest = await api.listPipelineRuns(workspaceId, undefined, 50);
        if (alive) {
          setOverviewError(false);
          setRuns((old) =>
            latest
              .filter((r) => r.workspaceId === workspaceId)
              .reduce(mergeRun, old),
          );
        }
      } catch {
        if (alive) setOverviewError(true);
      } finally {
        if (alive) timer = window.setTimeout(poll, 30000);
      }
    };
    void poll();
    return () => {
      alive = false;
      window.clearTimeout(timer);
    };
  }, [watching, workspaceId, revision, setRuns]);

  return overviewError;
}
