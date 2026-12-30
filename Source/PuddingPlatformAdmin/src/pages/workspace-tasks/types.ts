import type {
  BoardColumnWire,
  TaskDto,
  TaskErrorCodeWire,
  TaskPriorityWire,
  TaskStatusWire,
} from '@/contracts/tasks';
import { TASK_STATUS_LABELS } from '@/services/platform/taskStatus';

export * from '@/contracts/tasks';

// ─── 看板列投影（只读文案表，不用于分派逻辑）────────────────────────────

export const BOARD_COLUMN_ORDER: readonly BoardColumnWire[] = [
  'Backlog',
  'Todo',
  'InProgress',
  'Done',
  'Failed',
];

/** boardColumn → 状态集合（权威 = TaskStateMachine.ProjectBoardColumn 反查） */
export const BOARD_COLUMN_STATUSES: Record<
  BoardColumnWire,
  readonly TaskStatusWire[]
> = {
  Backlog: ['Backlog'],
  Todo: ['Ready', 'Deferred', 'Reserved', 'Assigned', 'NeedsReview'],
  InProgress: ['InProgress', 'Blocked'],
  Done: ['Completed'],
  Failed: ['Failed'],
};

export const BOARD_COLUMN_LABELS: Record<BoardColumnWire, string> = {
  Backlog: TASK_STATUS_LABELS.Backlog,
  Todo: TASK_STATUS_LABELS.Ready,
  InProgress: TASK_STATUS_LABELS.InProgress,
  Done: TASK_STATUS_LABELS.Completed,
  Failed: TASK_STATUS_LABELS.Failed,
};

/** 状态 → 列徽标文案（用于卡片状态徽标，非分派） */
export { TASK_STATUS_LABELS };

export const TASK_PRIORITY_LABELS: Record<TaskPriorityWire, string> = {
  p0: 'P0',
  p1: 'P1',
  p2: 'P2',
  p3: 'P3',
};

export { TASK_EXECUTION_WINDOW_LABELS } from '@/services/platform/taskStatus';

// ─── 命令可用性（TB-04 §4.4，只读映射，UI 动作按钮显隐依据）────────────

export const TERMINAL_STATUSES: readonly TaskStatusWire[] = [
  'Completed',
  'Failed',
  'Cancelled',
  'Archived',
  'Closed',
];

export const NON_TERMINAL_STATUSES: readonly TaskStatusWire[] = [
  'Backlog',
  'Ready',
  'Deferred',
  'Reserved',
  'Assigned',
  'NeedsReview',
  'InProgress',
  'Blocked',
];

export function isTerminalStatus(status: TaskStatusWire): boolean {
  return (TERMINAL_STATUSES as readonly string[]).includes(status);
}


export {
  COMMAND_TABLE,
  canApplyCommand,
  availableCommandsForStatus,
  type CommandDescriptor,
} from '@/services/platform/taskCommands';

/** 编辑（Update 命令）可用性：任意非终态 */
export function canEditTask(status: TaskStatusWire): boolean {
  return !isTerminalStatus(status);
}

// ─── 错误码 → HTTP（TB-04 §5.4 / TB-03 §五）─────────────────────────────

export const TASK_ERROR_HTTP_STATUS: Record<TaskErrorCodeWire, number> = {
  'task.not_found': 404,
  'task.version_conflict': 409,
  'task.state_conflict': 409,
  'completion_requires_gate': 409,
  'task.invalid_transition': 422,
  'task.invalid_disposition': 422,
  'task.reason_required': 422,
  'task.result_required': 422,
  'task.artifact_required': 422,
  'task.not_reopenable': 422,
  'task.cannot_hard_delete': 422,
  'assignment.not_found': 404,
  'assignment.already_active': 409,
  'assignment.stale': 409,
  'agent.not_found': 404,
  'agent.unavailable': 409,
  'capability.missing': 403,
  'policy.invalid': 422,
  'policy.version_conflict': 409,
};

export { parseTaskError, type ParsedTaskError } from '@/services/platform/taskError';

// ─── 看板切片与纯 upsert/remove 工具（不实现状态机）─────────────────────

export interface ColumnSlice {
  failed?: boolean;
  items: TaskDto[];
  nextCursor: string | null;
  /** 服务端真值：该列在当前过滤条件下的总数（与已加载条数无关）。未取到时为 0。 */
  totalCount: number;
  loading: boolean;
  loadingMore: boolean;
  hasMore: boolean;
}

export type TaskColumns = Record<BoardColumnWire, ColumnSlice>;

export function emptyColumnSlice(): ColumnSlice {
  return {
    items: [],
    nextCursor: null,
    totalCount: 0,
    loading: false,
    loadingMore: false,
    hasMore: false,
  };
}

export function emptyColumns(): TaskColumns {
  return {
    Backlog: emptyColumnSlice(),
    Todo: emptyColumnSlice(),
    InProgress: emptyColumnSlice(),
    Done: emptyColumnSlice(),
    Failed: emptyColumnSlice(),
  };
}

/**
 * 将 TaskDto 放置到其 boardColumn 所属列，并从其他列移除同 taskId 的旧条目。
 * 列内按 sortOrder 升序（新任务 sortOrder=0 置顶），同值按 taskId 稳定排序。
 */
export function upsertTaskIntoColumns(
  columns: TaskColumns,
  task: TaskDto,
): TaskColumns {
  const next: TaskColumns = { ...columns };
  for (const column of BOARD_COLUMN_ORDER) {
    next[column] = {
      ...columns[column],
      items: columns[column].items.filter((item) => item.taskId !== task.taskId),
    };
  }
  const target = task.boardColumn;
  if (!(BOARD_COLUMN_ORDER as readonly string[]).includes(target)) {
    return next;
  }
  const slice = next[target];
  const items = [...slice.items, task].sort(
    (a, b) => a.sortOrder - b.sortOrder || a.taskId.localeCompare(b.taskId),
  );
  next[target] = { ...slice, items };
  return next;
}

/** 从所有列移除指定任务（Cancelled/Archived → 历史，不占五列） */
export function removeTaskFromColumns(
  columns: TaskColumns,
  taskId: string,
): TaskColumns {
  const next: TaskColumns = { ...columns };
  for (const column of BOARD_COLUMN_ORDER) {
    next[column] = {
      ...columns[column],
      items: columns[column].items.filter((item) => item.taskId !== taskId),
    };
  }
  return next;
}
