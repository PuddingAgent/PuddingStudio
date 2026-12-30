import {
  normalizeNodeStatus,
  normalizeRunStatus,
  NODE_STATUS_LABELS,
  RUN_STATUS_LABELS,
  TASK_STATUS_LABELS,
} from '@/services/platform/taskStatus';
import { bucketLabels, executionStatus } from '@/services/platform/taskExecution';
import type { TaskDto } from '@/contracts/tasks';
import type { TaskPipelineRunRecord as Run } from '@/services/platform/pipelineTypes';

export const scopes = { active: '未结束', ended: bucketLabels.Ended, all: '全部' } as const;
export const scopeDescriptions = {
  active: '包含待办、待接手、执行中、等待处理与需要关注的未结束任务',
  ended: '包含已完成、已关闭、已归档与已取消的任务',
  all: '包含未结束与已结束的全部任务',
} as const;
export const boardKeys = { waiting: 'waiting', failed: 'attention', running: 'running', idle: 'ready' } as const;

export const boardTones = Object.keys(boardKeys) as Array<keyof typeof boardKeys>;
export const groups = {
  waiting: bucketLabels.Waiting,
  failed: bucketLabels.Attention,
  running: bucketLabels.Running,
  idle: bucketLabels.Ready,
  done: bucketLabels.Ended,
};
export type Tone = keyof typeof groups;
export const endedTask = (status: TaskDto['status']) =>
  ['Completed', 'Closed', 'Archived', 'Cancelled'].includes(status);

export function progress(
  task?: TaskDto,
  run?: Run,
): { tone: Tone; label: string; node?: string } {
  const status = task?.status;
  if (task?.endOutcome) {
    const outcome = task.status === 'Archived' && task.endOutcome !== '已归档'
      ? '已归档 · ' + task.endOutcome : task.endOutcome;
    return { tone: 'done', label: task.executionView?.activeExecutions.length ? '结案后仍在执行 · ' + outcome : outcome };
  }
  if (status && endedTask(status))
    return { tone: 'done', label: task ? executionStatus(task) : TASK_STATUS_LABELS[status] };
  const waitingNode = run?.nodes.find((n) => normalizeNodeStatus(n.status).startsWith('awaiting'));
  const phase = run && normalizeRunStatus(run.status);
  if (phase === 'paused' && task && !task.executionView?.activeExecutions.length)
    return { tone: 'failed', label: RUN_STATUS_LABELS.paused };
  if (task?.executionView) {
    const view = task.executionView;
    const tone = ({ Waiting: 'waiting', Attention: 'failed', Running: 'running', Ready: 'idle', Ended: 'done' } as const)[view.boardBucket];
    if (tone === 'waiting' && waitingNode && view.isComplete)
      return { tone, label: NODE_STATUS_LABELS[normalizeNodeStatus(waitingNode.status)], node: waitingNode.title };
    return {
      tone,
      label: executionStatus(task),
      node: view.activeExecutions[0]?.step || (tone === 'running' ? task.progressSummary : undefined),
    };
  }
  const step =
    waitingNode ||
    run?.nodes.find((n) =>
      ['running', 'verifying', 'failed', 'paused'].includes(
        normalizeNodeStatus(n.status),
      ),
    );
  const state = step && normalizeNodeStatus(step.status);
  if (task && phase?.startsWith('awaiting'))
    return { tone: 'waiting', label: state ? NODE_STATUS_LABELS[state] : RUN_STATUS_LABELS[phase], node: step?.title };
  if (!task && phase && !['completed', 'cancelled', 'failed'].includes(phase)) {
    return {
      tone:
        phase.startsWith('awaiting') || state?.startsWith('awaiting')
          ? 'waiting'
          : phase === 'paused'
            ? 'failed'
            : 'running',
      node: step?.title,
      label:
        phase === 'paused'
          ? RUN_STATUS_LABELS.paused
          : state
            ? NODE_STATUS_LABELS[state]
            : RUN_STATUS_LABELS[phase],
    };
  }
  if (phase && !task)
    return {
      tone: phase === 'failed' ? 'failed' : 'done',
      label: RUN_STATUS_LABELS[phase],
      node: phase === 'failed' ? step?.title : undefined,
    };
  if (!task || !status) return { tone: 'idle', label: '查看进度' };
  const tone: Tone =
    status === 'Failed' || status === 'Blocked'
      ? 'failed'
      : status === 'NeedsReview'
        ? 'waiting'
        : status === 'InProgress'
          ? 'failed'
          : 'idle';
  return { tone, label: executionStatus(task) };
}

// Snapshots arrive newest first. Keep an older unresolved approval reachable after a retry.
export function latestTaskRuns(snapshots: Run[]) {
  const map = new Map<string, Run>();
  for (const run of snapshots) {
    if (!run.taskId) continue;
    const previous = map.get(run.taskId);
    if (
      !previous ||
      (progress(undefined, run).tone === 'waiting' &&
        progress(undefined, previous).tone !== 'waiting')
    )
      map.set(run.taskId, run);
  }
  return map;
}
