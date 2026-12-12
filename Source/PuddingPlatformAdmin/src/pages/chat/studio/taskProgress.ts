import {
  normalizeNodeStatus,
  normalizeRunStatus,
  NODE_STATUS_LABELS,
  RUN_STATUS_LABELS,
  TASK_STATUS_LABELS,
} from '@/services/platform/taskStatus';
import type { TaskDto } from '../../workspace-tasks/types';
import type { TaskPipelineRunRecord as Run } from '../../workspace-tasks/pipelineTypes';

export const groups = {
  waiting: '等待处理',
  failed: '需要关注',
  running: '进行中',
  idle: '未开始',
  done: '已结束',
};
export type Tone = keyof typeof groups;
export const endedTask = (status: TaskDto['status']) =>
  ['Completed', 'Closed', 'Archived', 'Cancelled'].includes(status);

export function progress(
  task?: TaskDto,
  run?: Run,
): { tone: Tone; label: string; node?: string } {
  const status = task?.status;
  if (status && endedTask(status))
    return { tone: 'done', label: TASK_STATUS_LABELS[status] };
  const phase = run && normalizeRunStatus(run.status);
  const step =
    run?.nodes.find((n) =>
      normalizeNodeStatus(n.status).startsWith('awaiting'),
    ) ||
    run?.nodes.find((n) =>
      ['running', 'verifying', 'failed', 'paused'].includes(
        normalizeNodeStatus(n.status),
      ),
    );
  const state = step && normalizeNodeStatus(step.status);
  if (phase && !['completed', 'cancelled', 'failed'].includes(phase)) {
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
          ? '已暂停'
          : state
            ? NODE_STATUS_LABELS[state]
            : RUN_STATUS_LABELS[phase],
    };
  }
  if (phase && (!status || phase === 'failed'))
    return {
      tone: phase === 'failed' ? 'failed' : 'done',
      label: RUN_STATUS_LABELS[phase],
      node: phase === 'failed' ? step?.title : undefined,
    };
  if (!status) return { tone: 'idle', label: '查看进度' };
  const tone: Tone =
    status === 'Failed' || status === 'Blocked'
      ? 'failed'
      : status === 'NeedsReview'
        ? 'waiting'
        : ['InProgress', 'Assigned', 'Reserved'].includes(status)
          ? 'running'
          : 'idle';
  return { tone, label: TASK_STATUS_LABELS[status] };
}
