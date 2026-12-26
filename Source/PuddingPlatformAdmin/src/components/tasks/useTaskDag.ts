import { useCallback, useEffect, useMemo, useState } from 'react';
import { taskDagApi, type TaskDagNodeDto, type TaskDagResponseDto } from '@/services/taskDagApi';

export function useTaskDag(workspace: string, enabled: boolean, revision = 0, parentTaskId?: string) {
  const [attempt, setAttempt] = useState(0);
  const refresh = useCallback(() => setAttempt(n => n + 1), []);
  const [result, setResult] = useState<{ key: string; graph?: TaskDagResponseDto; failed?: boolean }>();
  const key = JSON.stringify([workspace, parentTaskId]);
  useEffect(() => {
    if (!enabled || !workspace) return;
    let active = true;
    async function load() {
      try {
        const graph = await taskDagApi(workspace).graph({
          parentTaskId, includeTerminal: true, includeExternalAnchors: true,
        });
        if (active) setResult({ key, graph });
      } catch {
        if (active) setResult({ key, failed: true });
      }
    }
    void load();
    return () => { active = false; };
  }, [workspace, key, enabled, revision, parentTaskId, attempt]);
  const current = enabled && result?.key === key ? result : undefined;
  const graph = current?.graph;
  const nodes = useMemo(() => new Map(graph?.nodes?.map(n => [n.taskId, n])), [graph]);
  return { graph, nodes, failed: !!current?.failed, refresh };
}

// Iterate one direction at a time. Following both at once would include sibling branches.
export function reachable(nodes: Map<string, TaskDagNodeDto>, id: string, field: 'predecessorIds' | 'successorIds') {
  const result = new Set([id]);
  for (const key of result) {
    for (const next of nodes.get(key)?.[field] ?? []) result.add(next);
  }
  return result;
}
