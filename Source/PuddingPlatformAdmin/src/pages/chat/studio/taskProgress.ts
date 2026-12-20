import {
  normalizeNodeStatus,
  normalizeRunStatus,
  NODE_STATUS_LABELS,
  RUN_STATUS_LABELS,
  TASK_STATUS_LABELS,
} from '@/services/platform/taskStatus';
import { executionStatus } from '@/services/platform/taskExecution';
import type { TaskDto } from '../../workspace-tasks/types';
import type { TaskPipelineRunRecord as Run } from '@/services/platform/pipelineTypes';

export const groups = {
  waiting: '等待处理',
  failed: '需要关注',
  running: '进行中',
  idle: '待启动',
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
  if (task?.endOutcome) {
    const outcome = task.status === 'Archived' && task.endOutcome !== '已归档'
      ? '已归档 · ' + task.endOutcome : task.endOutcome;
    return { tone: 'done', label: task.executionView?.activeExecutions.length ? '结案后仍在执行 · ' + outcome : outcome };
  }
  if (status && endedTask(status))
    return { tone: 'done', label: task ? executionStatus(task) : TASK_STATUS_LABELS[status] };
  const waitingNode = run?.nodes.find((n) => normalizeNodeStatus(n.status).startsWith('awaiting'));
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
  const phase = run && normalizeRunStatus(run.status);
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
          ? '已暂停'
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
  if (!status) return { tone: 'idle', label: '查看进度' };
  const tone: Tone =
    status === 'Failed' || status === 'Blocked'
      ? 'failed'
      : status === 'NeedsReview'
        ? 'waiting'
        : status === 'InProgress'
          ? 'failed'
          : 'idle';
  return { tone, label: status === 'InProgress' ? '待核实' : TASK_STATUS_LABELS[status] };
}
