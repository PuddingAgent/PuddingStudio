import {
  normalizeNodeStatus,
  normalizeRunStatus,
} from '@/services/platform/taskStatus';
import type { TaskPipelineRunRecord as Run } from '../../workspace-tasks/pipelineTypes';

export const needsApproval = (state: string) =>
  ['awaitingStartApproval', 'awaitingHandoffApproval'].includes(state);
export const needsUser = (state: string) =>
  needsApproval(state) || state === 'awaitingHumanInput';
export const finished = (run: Run) =>
  ['completed', 'failed', 'cancelled'].includes(normalizeRunStatus(run.status));

export function pendingNodes(runs: Run[]) {
  return runs.flatMap((run) => {
    if (finished(run)) return [];
    return run.nodes.flatMap((node) => {
      const state = normalizeNodeStatus(node.status);
      if (!needsUser(state)) return [];
      const approval = needsApproval(state);
      return [
        {
          // A node can ask again in the same attempt. Updates to other nodes
          // must not resurface a dismissed request.
          key: JSON.stringify([
            run.workspaceId,
            run.rootSessionId,
            run.runId,
            node.nodeId,
            node.attempt,
            state,
            node.updatedAtUtc,
          ]),
          runId: run.runId,
          nodeId: node.nodeId,
          label: run.title + ' · ' + node.title,
          prompt: node.title + (approval ? ' 等你确认' : ' 等你回复'),
          action: approval ? '查看并决定' : '去回复',
        },
      ];
    });
  });
}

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
