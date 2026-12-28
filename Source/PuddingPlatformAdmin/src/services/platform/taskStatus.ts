// Shared presentation contracts. Keep imports type-only so Chat does not
// load the workflow editor, its board or the scheduling UI.
import type { PipelineNodeLifecycleStatus, TaskPipelineRunStatus } from '@/services/platform/pipelineTypes';
import type { TaskStatusWire, TaskExecutionWindowWire, TaskPriorityWire } from '@/pages/workspace-tasks/types';

export const TASK_PRIORITY_NAMES: Record<TaskPriorityWire, string> = {
  p0: '紧急',
  p1: '高',
  p2: '中',
  p3: '普通',
};

export const TASK_PRIORITY_OPTIONS = Object.entries(TASK_PRIORITY_NAMES).map(
  ([value, name]) => ({ value, label: `${name} ${value.toUpperCase()}` }),
);

export const TASK_EXECUTION_WINDOW_LABELS: Record<TaskExecutionWindowWire, string> = {
  inherit: '继承策略',
  anytime: '任意时间',
  off_peak_only: '仅低峰',
};

const NODE_STATUS_NAMES = [
  'pending',
  'ready',
  'awaitingStartApproval',
  'claimed',
  'running',
  'paused',
  'verifying',
  'awaitingHumanInput',
  'deferred',
  'awaitingHandoffApproval',
  'completed',
  'failed',
  'skipped',
  'cancelled',
  'rolledBack',
] as const;

const RUN_STATUS_NAMES = [
  'active',
  'paused',
  'awaitingApproval',
  'awaitingHumanInput',
  'completed',
  'failed',
  'cancelled',
] as const;

export function normalizeNodeStatus(status: PipelineNodeLifecycleStatus): string {
  if (typeof status === 'number') return NODE_STATUS_NAMES[status] ?? 'pending';
  return status.charAt(0).toLowerCase() + status.slice(1);
}

export function normalizeRunStatus(status: TaskPipelineRunStatus): string {
  if (typeof status === 'number') return RUN_STATUS_NAMES[status] ?? 'active';
  return status.charAt(0).toLowerCase() + status.slice(1);
}

export const NODE_STATUS_LABELS: Record<string, string> = {
  pending: '等待上游',
  ready: '就绪',
  awaitingStartApproval: '待启动审批',
  claimed: '已认领',
  running: '执行中',
  paused: '已暂停',
  verifying: '验证中',
  awaitingHumanInput: '待人工回复',
  deferred: '已延迟',
  awaitingHandoffApproval: '待交接审批',
  completed: '已完成',
  failed: '已失败',
  skipped: '已跳过',
  cancelled: '已取消',
  rolledBack: '已撤回',
};

export const RUN_STATUS_LABELS: Record<string, string> = {
  active: '运行中',
  paused: '已暂停',
  awaitingApproval: '待审批',
  awaitingHumanInput: '待人工介入',
  completed: '已完成',
  failed: '已失败',
  cancelled: '已取消',
};

const todo = '待办';

export const TASK_STATUS_LABELS: Record<TaskStatusWire, string> = {
  Backlog: todo,
  Ready: todo,
  Deferred: '已推迟',
  Reserved: '已预留',
  Assigned: '已派发·待接手',
  NeedsReview: '需复盘',
  InProgress: '执行中',
  Blocked: '已阻塞',
  Completed: '已完成',
  Failed: '已失败',
  Closed: '已关闭',
  Cancelled: '已取消',
  Archived: '已归档',
};

// Raw-state selectors can offer both values. Keep the primary label the same.
export function taskStatusOption(value: TaskStatusWire) {
  const label = TASK_STATUS_LABELS[value];
  if (value === 'Backlog') return `${label}（未就绪）`;
  if (value === 'Ready') return `${label}（已就绪）`;
  return label;
}
