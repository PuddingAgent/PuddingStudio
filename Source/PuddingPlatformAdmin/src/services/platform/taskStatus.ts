// Shared presentation contracts. Keep imports type-only so Chat does not
// load the workflow editor, its board or the scheduling UI.
import type {
  PipelineNodeLifecycleStatus,
  TaskExecutionWindowWire,
  TaskPipelineRunStatus,
  TaskPriorityWire,
  TaskStatusWire,
} from '@/contracts/tasks';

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

// 指派记录与任务共用状态词。未接手仅属于指派尝试，不能当作任务失败。
export function assignmentStatusLabel(status: string) {
  if (status === 'Rejected') return '未接手';
  return Object.hasOwn(TASK_STATUS_LABELS, status)
    ? TASK_STATUS_LABELS[status as TaskStatusWire]
    : '已记录';
}

const executionLabels = {
  paused: '已暂停',
  awaitingHumanInput: '待人工回复',
  completed: TASK_STATUS_LABELS.Completed,
  failed: TASK_STATUS_LABELS.Failed,
  cancelled: TASK_STATUS_LABELS.Cancelled,
};

export const NODE_STATUS_LABELS: Record<string, string> = {
  ...executionLabels,
  pending: '等待上游',
  ready: '就绪',
  awaitingStartApproval: '待启动审批',
  claimed: '已认领',
  running: TASK_STATUS_LABELS.InProgress,
  verifying: '验证中',
  deferred: TASK_STATUS_LABELS.Deferred,
  awaitingHandoffApproval: '待交接审批',
  skipped: '已跳过',
  rolledBack: '已撤回',
};

export const RUN_STATUS_LABELS: Record<string, string> = {
  ...executionLabels,
  active: TASK_STATUS_LABELS.InProgress,
  awaitingApproval: '待审批',
};
