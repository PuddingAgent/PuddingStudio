// 任务命令可用性表（TB-04 §4.4，只读映射；UI 动作按钮显隐依据）。
//
// 从 pages/workspace-tasks/types.ts 抽出：chat/studio/TaskTable.tsx 需要运行时函数
// canApplyCommand；若直接从 pages/workspace-tasks/types 导入，会把它整份拖进
// common-async chunk，触发 scripts/check-chat-bundle-budget.cjs 的
// forbiddenCommonSources 检查（2026-12-19 22:08 bootstrap_reboot 的 frontend build
// 因它失败：deferred feature leaked into common chunk: src/pages/workspace-tasks/types.ts）。
import type { TaskCommandWire, TaskStatusWire } from '@/pages/workspace-tasks/types';

export interface CommandDescriptor {
  command: TaskCommandWire;
  fromStatuses: readonly TaskStatusWire[];
  targetStatus: TaskStatusWire;
  label: string;
  destructive?: boolean;
}

/** 命令 → 可用性表（权威 = TaskStateMachine.TryApplyCommand，TB-01 §4.3） */
export const COMMAND_TABLE: readonly CommandDescriptor[] = [
  {
    command: 'Assign',
    fromStatuses: ['Ready'],
    targetStatus: 'Reserved',
    label: '指派',
  },
  {
    command: 'RunNow',
    fromStatuses: ['Ready', 'Deferred'],
    targetStatus: 'Reserved',
    label: '执行',
  },
  {
    command: 'Close',
    fromStatuses: [
      'Backlog',
      'Ready',
      'Deferred',
      'Reserved',
      'Assigned',
      'NeedsReview',
      'InProgress',
      'Blocked',
      'Failed',
    ],
    targetStatus: 'Closed',
    label: '关闭任务',
  },
  {
    command: 'Cancel',
    fromStatuses: ['Ready', 'Assigned', 'InProgress', 'Blocked'],
    targetStatus: 'Cancelled',
    label: '取消',
    destructive: true,
  },
  {
    command: 'Archive',
    fromStatuses: ['Completed', 'Cancelled', 'Failed', 'Closed'],
    targetStatus: 'Archived',
    label: '归档',
    destructive: true,
  },
  {
    command: 'Reopen',
    fromStatuses: ['Failed'],
    targetStatus: 'Ready',
    label: '重新打开',
  },
  {
    command: 'Reopen',
    fromStatuses: ['Closed'],
    targetStatus: 'Backlog',
    label: '重新打开',
  },
  {
    command: 'MarkFailed',
    fromStatuses: ['Assigned', 'InProgress', 'Blocked'],
    targetStatus: 'Failed',
    label: '标记失败',
    destructive: true,
  },
  {
    command: 'Resume',
    fromStatuses: ['Blocked', 'NeedsReview'],
    targetStatus: 'Ready',
    label: '恢复',
  },
  {
    command: 'Requeue',
    fromStatuses: ['Deferred', 'Ready'],
    targetStatus: 'Ready',
    label: '重新排队',
  },
];

export function canApplyCommand(
  status: TaskStatusWire,
  command: TaskCommandWire,
): boolean {
  return COMMAND_TABLE.some(
    (item) => item.command === command && item.fromStatuses.includes(status),
  );
}

/** 返回某状态可用的命令列表（前端动作按钮显隐依据） */
export function availableCommandsForStatus(
  status: TaskStatusWire,
): TaskCommandWire[] {
  return COMMAND_TABLE.filter((item) =>
    (item.fromStatuses as readonly string[]).includes(status),
  ).map((item) => item.command);
}
