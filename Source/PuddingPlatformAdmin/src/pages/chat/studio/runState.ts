import type { TaskPipelineRunRecord as Run } from '../../workspace-tasks/pipelineTypes';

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
