/**
 * workspace-tasks 前端类型契约（TB-04）
 *
 * wire 值唯一权威：Source/PuddingCore/Tasks/WorkspaceTaskModels.cs（TB-01 已冻结）
 * + temp/tb03-crud-api-contract-20260816.md §四。前端不得自造 wire 值；未知值
 * fail-closed 由后端返回 409/422，前端按错误协议展示。
 *
 * 本文件只声明 wire 联合、DTO 与纯映射/工具函数，不实现任何状态机分派逻辑
 * （boardColumn 供旧 API 分页，展示分区由 executionView.boardBucket 提供）。
 */

import { TASK_STATUS_LABELS } from '@/services/platform/taskStatus';
import type { TaskEventDetail } from '@/components/tasks/taskEvent';
import type { TaskDependencyFields } from '@/services/taskDagApi';

// ─── wire 枚举（string literal union，值注释对齐 PuddingCode.Tasks）─────────

/** 13 态（WorkspaceTaskStatus） */
export const TASK_STATUS_WIRES = [
  'Backlog',
  'Ready',
  'Deferred',
  'Reserved',
  'Assigned',
  'NeedsReview',
  'InProgress',
  'Blocked',
  'Completed',
  'Failed',
  'Cancelled',
  'Archived',
  'Closed',
] as const;
export type TaskStatusWire = (typeof TASK_STATUS_WIRES)[number];

/** 5 列投影（BoardColumn） */
export const BOARD_COLUMN_WIRES = [
  'Backlog',
  'Todo',
  'InProgress',
  'Done',
  'Failed',
] as const;
export type BoardColumnWire = (typeof BOARD_COLUMN_WIRES)[number];

/** 4 优先级（TaskPriority） */
export const TASK_PRIORITY_WIRES = ['p0', 'p1', 'p2', 'p3'] as const;
export type TaskPriorityWire = (typeof TASK_PRIORITY_WIRES)[number];

/** 4 工作项类型（WorkItemKind）：需求 / 缺陷 / 问题 / 任务 */
export const TASK_WORK_ITEM_KIND_WIRES = [
  'requirement',
  'defect',
  'issue',
  'task',
] as const;
export type TaskWorkItemKindWire = (typeof TASK_WORK_ITEM_KIND_WIRES)[number];

/** 6 结束结论（TaskResolution）：交付 / 转化 / 答复 / 重复 / 不处理 / 取消 */
export const TASK_RESOLUTION_WIRES = [
  'completed',
  'converted',
  'answered',
  'duplicate',
  'wont_fix',
  'cancelled',
] as const;
export type TaskResolutionWire = (typeof TASK_RESOLUTION_WIRES)[number];

/** 4 缺陷严重程度（DefectSeverity）：致命 / 严重 / 一般 / 轻微 */
export const TASK_DEFECT_SEVERITY_WIRES = [
  'blocker',
  'critical',
  'major',
  'minor',
] as const;
export type TaskDefectSeverityWire = (typeof TASK_DEFECT_SEVERITY_WIRES)[number];

/** 3 执行窗口（TaskExecutionWindow） */
export const TASK_EXECUTION_WINDOW_WIRES = [
  'inherit',
  'anytime',
  'off_peak_only',
] as const;
export type TaskExecutionWindowWire =
  (typeof TASK_EXECUTION_WINDOW_WIRES)[number];

/** 11 命令（TaskCommand） */
export const TASK_COMMAND_WIRES = [
  'Create',
  'Update',
  'Assign',
  'RunNow',
  'Cancel',
  'Archive',
  'Reopen',
  'MarkFailed',
  'Resume',
  'Requeue',
  'Close',
] as const;
export type TaskCommandWire = (typeof TASK_COMMAND_WIRES)[number];

/** 18 错误码（TaskErrorCode） */
export const TASK_ERROR_CODE_WIRES = [
  'task.not_found',
  'task.version_conflict',
  'task.state_conflict',
  'completion_requires_gate',
  'task.invalid_transition',
  'task.invalid_disposition',
  'task.reason_required',
  'task.result_required',
  'task.artifact_required',
  'task.not_reopenable',
  'task.cannot_hard_delete',
  'assignment.not_found',
  'assignment.already_active',
  'assignment.stale',
  'agent.not_found',
  'agent.unavailable',
  'capability.missing',
  'policy.invalid',
  'policy.version_conflict',
] as const;
export type TaskErrorCodeWire = (typeof TASK_ERROR_CODE_WIRES)[number];

/** 18 事件类型（TaskEventType，task.* 子集） */
export const TASK_EVENT_TYPE_WIRES = [
  'task.created',
  'task.updated',
  'task.ready',
  'task.deferred',
  'task.reserved',
  'task.assigned',
  'task.accepted',
  'task.progressed',
  'task.blocked',
  'task.assignment_rejected',
  'task.completed',
  'task.failed',
  'task.reopened',
  'task.cancelled',
  'task.archived',
  'task.closed',
  'task.dispatch.requested',
  'task.dispatch.deferred',
] as const;
export type TaskEventTypeWire = (typeof TASK_EVENT_TYPE_WIRES)[number];

/** 15 高峰决策码（DecisionCode） */
export const WINDOW_DECISION_WIRES = [
  'allowed_user_direct',
  'allowed_off_peak',
  'allowed_priority_bypass',
  'allowed_explicit_override',
  'deferred_peak_window',
  'deferred_not_before',
  'deferred_agent_busy',
  'deferred_agent_offline',
  'deferred_agent_cooldown',
  'deferred_user_message_pending',
  'denied_policy_invalid',
  'denied_task_state_changed',
  'denied_stale_assignment',
  'denied_workspace_frozen',
  'denied_agent_frozen',
] as const;
export type WindowDecisionWire = (typeof WINDOW_DECISION_WIRES)[number];

// ─── DTO（与 TB-03 §四 TaskDto 逐字段对齐）───────────────────────────────

export interface TaskWriteFields {
  repositoryId?: string;
  writeScopes?: string[];
  worktree?: string;
  branch?: string;
}

export interface TaskLaunch {
  task: TaskDto;
  agentId: string;
  assignmentId: string;
  sessionId: string;
  dispatchStatus: 'sent' | 'pending' | 'failed' | 'dead';
}

export interface TaskOwnerProfile {
  agentId: string;
  displayName: string;
  lifecycle: 'Resident' | 'TaskBound';
  sourceTemplateId: string;
  sourceTemplateName: string;
  sourceTemplateDescription?: string | null;
  providerId?: string | null;
  modelId?: string | null;
  capabilities: string[];
  isReclaimed: boolean;
  isFrozen?: boolean;
}

export interface TaskDto extends TaskWriteFields {
  /** 指定的远程工作节点。空值表示沿用智能体的工作节点。 */
  nodeOverride?: string | null;
  currentGateRunId?: string | null;
  deliveryRevision?: number;
  parallelGroup?: string | null;
  dispatchPolicyTemplateId?: string | null;
  verificationRulePackIds?: string[];
  ownerProfile?: TaskOwnerProfile | null;
  /** Only present on the launch receipt. On reopen resolve the task-scoped session from its assignment. */
  ownerChat?: Pick<TaskLaunch, 'agentId' | 'assignmentId' | 'sessionId'>;
  closeDecision?: string | null;
  endOutcome?: string | null;
  executionView?: import('@/services/platform/taskExecution').TaskExecutionView;
  taskId: string;
  /** 人类可读顶层单据编号（按工作区单调递增，如 256） */
  taskNumber?: number;
  /** 子任务在父任务下的顺序编号（如 1 对应 #256_01） */
  subtaskNumber?: number | null;
  /** 人类可读展示编号（顶层 #256、子任务 #256_01；后端未返回时前端降级为短 ID） */
  displayKey?: string;
  workspaceId: string;
  title: string;
  description?: string;
  acceptanceCriteria?: string;
  /** wire: "Backlog"/"Ready"/.../"Archived" */
  status: TaskStatusWire;
  /** wire: "Backlog"/"Todo"/"InProgress"/"Done"/"Failed" */
  boardColumn: BoardColumnWire;
  /** 当前状态可迁移到的目标状态 wire 列表（后端派生，前端只消费不实现状态机） */
  allowedTransitions: TaskStatusWire[];
  /** wire: "p0"/"p1"/"p2"/"p3" */
  priority: TaskPriorityWire;
  /** wire: "inherit"/"anytime"/"off_peak_only" */
  executionWindow: TaskExecutionWindowWire;
  preferredAgentId?: string;
  /** 结构化任务类型；调度器按类型路由，不从标题猜测。 */
  taskType: string;
  /** 工作项类型（四类标准研发单据，与 taskType 正交）：requirement / defect / issue / task */
  workItemKind: TaskWorkItemKindWire;
  parentTaskId?: string | null;
  childCount?: number;
  completedChildCount?: number;
  /** 所属模块目录 ID（单归属，可空 = 未归类） */
  moduleId?: string;
  /** 所属排期 / 里程碑 ID（可空 = 未排期） */
  milestoneId?: string;
  /** 结束结论（可空 = 尚未进入结束态） */
  resolution?: TaskResolutionWire;
  /** 问题单转化后的目标单 ID（跳转链接，可空） */
  convertedToTaskId?: string;
  /** 缺陷严重程度（仅 defect 单据有意义） */
  defectSeverity?: TaskDefectSeverityWire;
  /** 执行 Agent 必须具备的 Capability ID。 */
  requiredCapabilityIds: string[];
  requiredProviderId?: string;
  requiredModelId?: string;
  /** 首选 Agent 不可用时是否允许选择兼容 Agent。 */
  allowAgentFallback: boolean;
  /** 任务是否显式进入后台自动派发候选集；默认关闭。 */
  autoDispatchEnabled: boolean;
  activeAssignmentId?: string;
  /** ISO8601 UTC */
  notBeforeUtc?: string;
  dueAtUtc?: string;
  nextEligibleAtUtc?: string;
  sortOrder: number;
  progressPercent?: number;
  progressSummary?: string;
  blockerKind?: string;
  blockerReason?: string;
  failureCode?: string;
  failureReason?: string;
  /** CAS 乐观锁 */
  version: number;
  createdBy?: string;
  updatedBy?: string;
  createdAtUtc: string;
  updatedAtUtc: string;
  completedAtUtc?: string;
  failedAtUtc?: string;
  archivedAtUtc?: string;
}

export interface TaskModule {
  moduleId: string;
  name: string;
  parentModuleId?: string | null;
  defaultWriteScopes: string[];
  sortOrder: number;
}

export const LABEL_COLORS = ['gray', 'red', 'orange', 'amber', 'green', 'teal', 'blue', 'purple', 'pink'] as const;
export interface TaskLabel {
  labelId: string;
  name: string;
  colorToken: typeof LABEL_COLORS[number];
}

export interface TaskMilestone {
  milestoneId: string;
  title: string;
  description?: string | null;
  targetDateUtc?: string | null;
  status: 'active' | 'completed' | 'archived';
}

export interface MilestoneProgress {
  totalTasks: number;
  completedTasks: number;
  openTasks: number;
  otherTerminalTasks: number;
  percentComplete: number;
}

export interface TaskSavedView {
  viewId: string;
  name: string;
  filterJson: string;
}

export interface TaskCheck {
  itemId: string;
  title: string;
  checkKind: 'auto_test' | 'file_exists' | 'command_exit_zero' | 'independent_review' | 'manual';
  status: 'pending' | 'passed' | 'failed';
  evidenceRef?: string | null;
  verifiedBy?: string | null;
}

export interface TaskDependencies {
  evaluation: {
    reasonCode: 'dependencies_satisfied' | 'waiting_dependency' | 'dependency_terminal_without_completion';
    waitingOnTaskIds: string[];
    brokenByTaskIds: string[];
  };
}

export type TaskScope = 'active' | 'ended' | 'all';
export type TaskBoardBucket = 'waiting' | 'attention' | 'running' | 'ready';
export interface TaskCatalogParams {
  scope: TaskScope;
  sortBy?: 'number' | 'createdAt' | 'updatedAt' | 'priority';
  sortDir?: 'asc' | 'desc';
  onlyBlocked?: boolean;
  onlyAutoDispatch?: boolean;
  onlyPendingForMe?: boolean;
  preferredAgentId?: string;
  boardBucket?: TaskBoardBucket;
  status?: TaskStatusWire;
  branch?: string;
  workflow?: string;
  updatedFromUtc?: string;
  updatedBeforeUtc?: string;
  q?: string;
  executorId?: string;
  outcome?: string;
  priority?: TaskPriorityWire;
  limit: number;
  cursor?: string;
}

export interface TaskCatalogPage {
  items: TaskDto[];
  nextCursor: string | null;
  isComplete: boolean;
  counts: Record<TaskScope, number> & {
    board: Record<TaskBoardBucket, number>;
  };
}

export interface TaskPageDto {
  items: TaskDto[];
  /** keyset 游标 "{sort_order}|{task_id}"，无更多为 null */
  nextCursor: string | null;
  /**
   * 服务端返回的「该过滤条件下的总数」（与 cursor **无关**：第 2 页与第 1 页同值）。
   * 列头徽标显示它，而不是已加载条数 items.length。
   */
  totalCount: number;
}

/** DELETE 智能删除响应：action = "deleted"（硬删，task 为 null）| "archived"（归档软删，task 为归档后任务） */
export interface TaskDeleteResult {
  action: 'deleted' | 'archived';
  task?: TaskDto;
}

// ─── Scheduler Control Plane ────────────────────────────────────────────

export interface TaskSchedulerPolicyDto {
  revision: number;
  enabled: boolean;
  paused: boolean;
  mode: 'shadow' | 'authoritative';
  scanIntervalSeconds: number;
  minimumIdleSeconds: number;
  candidateLimit: number;
  maxStartsPerScan: number;
  trackerStallSeconds: number;
  eventDrivenEnabled: boolean;
}

export interface TaskSchedulerPrerequisitesDto {
  taskBoundGoalsEnabled: boolean;
  goalRunsEnabled: boolean;
  goalContinuationEnabled: boolean;
  authoritativeReady: boolean;
}

export interface TaskAutoDispatchScanSummaryDto {
  workspaceId: string;
  mode: string;
  trigger: string;
  startedAtUtc: string;
  completedAtUtc: string;
  durationMs: number;
  availabilityRefreshed: number;
  idleAgents: number;
  busyAgents: number;
  unknownAgents: number;
  backlog: number;
  refinementReady: number;
  needsRefinement: number;
  promoted: number;
  candidates: number;
  eligible: number;
  deferred: number;
  denied: number;
  started: number;
  tracked: number;
  healthy: number;
  waiting: number;
  stalled: number;
  inconsistent: number;
  cleanupRequired: number;
  repaired: number;
  decisionCodes: Record<string, number>;
  repairCodes: Record<string, number>;
}

export interface TaskSchedulerStatusDto {
  workspaceId: string;
  state:
    | 'disabled'
    | 'paused'
    | 'shadow'
    | 'authoritative'
    | 'scanning'
    | 'faulted';
  policy: TaskSchedulerPolicyDto;
  prerequisites: TaskSchedulerPrerequisitesDto;
  lastScan?: TaskAutoDispatchScanSummaryDto;
  nextScanEstimateUtc?: string;
  lastError?: string;
  lastFailedAtUtc?: string;
}

export interface TaskSchedulerPolicyUpdateRequest {
  expectedRevision: number;
  enabled: boolean;
  paused: boolean;
  mode: 'shadow' | 'authoritative';
  scanIntervalSeconds: number;
  candidateLimit: number;
  maxStartsPerScan: number;
  eventDrivenEnabled: boolean;
}

export interface TaskAutoDispatchCandidateDecisionDto {
  workspaceId: string;
  taskId: string;
  taskVersion?: number;
  agentId?: string;
  taskType?: string;
  verdict: 'Eligible' | 'Deferred' | 'Denied' | number;
  code: string;
  evaluatedAtUtc: string;
  nextEligibleAtUtc?: string;
  availabilityReason?: string;
  dependencyState?: string;
  windowCode?: string;
}

export interface TaskSchedulerActionResultDto {
  summary: TaskAutoDispatchScanSummaryDto;
  status: TaskSchedulerStatusDto;
}

// ─── 评论/备注（TB-12 F-1，对齐 TB-11 B-5 DTO）─────────────────────────

export type TaskCommentAuthorKindWire = 'user' | 'agent' | 'system';

export interface TaskCommentDto {
  commentId: string;
  taskId: string;
  workspaceId: string;
  authorKind: TaskCommentAuthorKindWire;
  authorId?: string;
  content: string;
  createdAtUtc: string;
}

export interface CreateTaskCommentRequest {
  content: string;
  authorKind?: TaskCommentAuthorKindWire;
}

// ─── 请求 DTO（TB-03 §四）───────────────────────────────────────────────

export interface CreateTaskRequest extends TaskWriteFields, TaskDependencyFields {
  clientRequestId?: string;
  parentTaskId?: string;
  dispatchPolicyTemplateId?: string | null;
  verificationRulePackIds?: string[];
  title: string;
  description?: string;
  acceptanceCriteria?: string;
  /** 默认 "p3" */
  priority?: TaskPriorityWire;
  /** 默认 "inherit" */
  executionWindow?: TaskExecutionWindowWire;
  preferredAgentId?: string;
  taskType?: string;
  workItemKind?: TaskWorkItemKindWire;
  moduleId?: string;
  milestoneId?: string;
  defectSeverity?: TaskDefectSeverityWire;
  requiredCapabilityIds?: string[];
  requiredProviderId?: string;
  requiredModelId?: string;
  allowAgentFallback?: boolean;
  autoDispatchEnabled?: boolean;
  notBeforeUtc?: string;
  dueAtUtc?: string;
  /** 默认 0 */
  sortOrder?: number;
}

export interface PatchTaskRequest extends TaskWriteFields, TaskDependencyFields {
  dispatchPolicyTemplateId?: string | null;
  verificationRulePackIds?: string[];
  /** 必填（CAS） */
  expectedVersion: number;
  title?: string;
  description?: string;
  acceptanceCriteria?: string;
  /** 状态流转（TB-12 F-3，后端 PATCH 已支持，前端只透传目标状态） */
  status?: TaskStatusWire;
  priority?: TaskPriorityWire;
  executionWindow?: TaskExecutionWindowWire;
  preferredAgentId?: string;
  taskType?: string;
  workItemKind?: TaskWorkItemKindWire;
  moduleId?: string;
  /** 显式清除模块归属；与 moduleId 互斥 */
  clearModule?: boolean;
  milestoneId?: string;
  /** 显式清除排期 / 里程碑归属；与 milestoneId 互斥 */
  clearMilestone?: boolean;
  defectSeverity?: TaskDefectSeverityWire;
  /** 显式清除缺陷严重程度；与 defectSeverity 互斥 */
  clearDefectSeverity?: boolean;
  requiredCapabilityIds?: string[];
  requiredProviderId?: string;
  requiredModelId?: string;
  allowAgentFallback?: boolean;
  autoDispatchEnabled?: boolean;
  notBeforeUtc?: string;
  dueAtUtc?: string;
  sortOrder?: number;
}

/** POST /tasks/{taskId}/convert：问题单转缺陷 / 需求 */
export interface ConvertTaskRequest {
  /** 目标单据类型（仅 defect / requirement） */
  targetKind: TaskWorkItemKindWire;
  title?: string;
  description?: string;
  priority?: TaskPriorityWire;
  expectedVersion?: number;
}

export interface ConvertTaskResult {
  source: TaskDto;
  target: TaskDto;
}

/** POST /tasks/batch：批量字段变更（逐单 CAS，失败记入 items） */
export interface BatchUpdateTasksRequest {
  taskIds: string[];
  expectedVersions: Record<string, number>;
  status?: TaskStatusWire;
  priority?: TaskPriorityWire;
  moduleId?: string;
  clearModule?: boolean;
  milestoneId?: string;
  clearMilestone?: boolean;
}

export interface BatchUpdateTaskItem {
  taskId: string;
  succeeded: boolean;
  version?: number;
  code?: string;
  message?: string;
}

export interface BatchUpdateTasksResult {
  succeededCount: number;
  skippedCount: number;
  items: BatchUpdateTaskItem[];
}

export interface AssignTaskRequest {
  agentId: string;
  expectedVersion: number;
}

export interface RunNowTaskRequest {
  agentId: string;
  expectedVersion: number;
  /** 记录用，TB-03 不判定（TB-05/TB-07 接 Fence） */
  windowDecision?: WindowDecisionWire;
}

export interface CommandTaskRequest {
  expectedVersion: number;
  reason?: string;
}

// ─── 错误协议（TB-03 §五）───────────────────────────────────────────────

export interface TaskErrorResponse {
  /** 稳定 code，如 "task.version_conflict" */
  code: TaskErrorCodeWire | 'task.dependency_cycle' | 'task.dependency_self_reference' |
    'task.dependency_task_not_found' | 'stage.waiting_dependency' | 'stage.dependency_broken';
  cyclePath?: string[];
  /** 面向操作者 */
  message: string;
  traceId: string;
  /** CAS 冲突时当前 version */
  version?: number;
  expectedVersion?: number;
  actualVersion?: number;
}

// ─── Watch 事件（TB-04 §5.3，SSE task.event 的 data）─────────────────────

export interface TaskEventWatchEvent extends TaskEventDetail {
  taskId: string;
  workspaceId: string;
  /** 单卡事件序号，仅用于卡内排序 */
  sequence: number;
  /** task.created / task.updated / task.completed ... */
  eventType: TaskEventTypeWire | 'task.dependencies.updated' | 'task.dag.frontier_changed' | (typeof import('@/services/taskStageV2Api').stageEvents)[number];
  assignmentId?: string;
  deliveryId?: string;
  executionId?: string;
  sessionId?: string;
  /** 事件发生时任务版本（用于 CAS 提示） */
  version?: number;
  createdAtUtc: string;
  /**
   * 最新看板列/状态（TB-04 §6 “以 event 携带的最新 boardColumn 为准”）。
   * 可选：若缺失，前端回退为 getTask 拉取权威 TaskDto.boardColumn。
   */
  boardColumn?: BoardColumnWire;
  status?: TaskStatusWire;
}

// ─── 列表查询参数（TB-04 §5.2）──────────────────────────────────────────

export interface ListTasksParams {
  status?: TaskStatusWire;
  boardColumn?: BoardColumnWire;
  agentId?: string;
  priority?: TaskPriorityWire;
  /** 默认 100，1-500 */
  limit?: number;
  /** "{sort_order}|{task_id}" */
  cursor?: string;
}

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
