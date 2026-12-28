import { TASK_STATUS_LABELS } from '@/services/platform/taskStatus';
import type { TaskDto } from '@/pages/workspace-tasks/types';

export interface TaskExecution {
  agentId?: string | null;
  startedAtUtc: string;
  worktree?: string | null;
  branch?: string | null;
  runId?: string | null;
  nodeId?: string | null;
  step?: string | null;
  verifying?: boolean;
}

export const bucketLabels = {
  Waiting: '等待处理',
  Attention: '需要关注',
  Running: TASK_STATUS_LABELS.InProgress,
  Ready: TASK_STATUS_LABELS.Ready,
  Ended: '已结束',
};

export interface TaskExecutionView {
  boardBucket: keyof typeof bucketLabels;
  isComplete: boolean;
  assignedPendingAgent?: string | null;
  activeExecutions: TaskExecution[];
  lastExecution?: TaskExecution | null;
  ownerReply?: {
    assignmentId: string;
    agentId: string;
    startedAtUtc: string;
    completedAtUtc: string;
  } | null;
  hasWaitingRequest?: boolean;
}

export function executor(task: TaskDto, name: (id: string) => string, surface: 'catalog' | 'detail' = 'catalog') {
  const view = task.executionView;
  const ids = [...new Set(view?.activeExecutions.flatMap((e) => e.agentId ? [e.agentId] : []))];
  if (ids.length) return {
    id: ids[0],
    label: name(ids[0]) + (ids.length > 1 ? ` 等 ${ids.length} 人` : ''),
  };
  if (view?.activeExecutions.length) return { label: '执行者待确认' };
  if (view?.ownerReply) {
    const id = view.ownerReply.agentId;
    return { id, label: name(id) + ' · 已回复' };
  }
  if (view?.assignedPendingAgent) return {
    id: view.assignedPendingAgent,
    label: `已派给 ${name(view.assignedPendingAgent)} · 待接手`,
  };
  if (view?.lastExecution?.agentId && view.boardBucket !== 'Ready') {
    const id = view.lastExecution.agentId;
    return { id, label: '上次执行：' + name(id) };
  }
  if (!view?.isComplete || task.activeAssignmentId) return { label: '执行者待确认' };
  if (surface === 'detail' && view.boardBucket === 'Ready' &&
    (task.status === 'Backlog' || task.status === 'Ready') &&
    task.autoDispatchEnabled === false && task.preferredAgentId) {
    return { label: `${name(task.preferredAgentId)} · 等待手动启动` };
  }
  return { label: '未指派' };
}

export function executionStatus(task: TaskDto) {
  const view = task.executionView;
  if (task.closeDecision === 'todo_completed' && !view?.activeExecutions.length)
    return task.status === 'Archived' ? '已归档 · 已办结' : '已办结';
  if (task.closeDecision === 'discussion_resolved' && !view?.activeExecutions.length)
    return task.status === 'Archived' ? '已归档 · 讨论已结束' : '讨论已结束';
  if (view?.boardBucket === 'Ended')
    return view.activeExecutions.length ? '结案后仍在执行' : TASK_STATUS_LABELS[task.status];
  if (!view?.activeExecutions.length && !['Completed', 'Closed', 'Archived', 'Cancelled'].includes(task.status)) {
    if (task.ownerProfile?.isReclaimed) return '已回收';
    if (task.ownerProfile?.isFrozen || ['denied_agent_frozen', 'denied_workspace_frozen'].includes(task.failureCode ?? ''))
      return '冻结';
    if (task.blockerKind === 'execution_stopped') return '暂停';
  }
  if (!view) return task.status === 'InProgress' ? '待核实' : TASK_STATUS_LABELS[task.status];
  if (!view.isComplete && !view.activeExecutions.length) return '待核实';
  if (view.ownerReply && !view.activeExecutions.length)
    return task.status === 'NeedsReview' ? '待复核' : '指派异常';
  if (view.boardBucket === 'Running') return bucketLabels.Running;
  if (view.boardBucket === 'Ready')
    return view.assignedPendingAgent || task.status === 'Assigned' ? TASK_STATUS_LABELS.Assigned : bucketLabels.Ready;
  return bucketLabels[view.boardBucket];
}
