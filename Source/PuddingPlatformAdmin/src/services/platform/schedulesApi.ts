import { request } from '@umijs/max';
import { errorText } from '@/taskPresentation';
import type {
  TaskExecutionWindowWire,
  TaskPriorityWire,
} from '@/pages/workspace-tasks/types';

// ─── 冻结契约枚举（与后端 WorkspaceSchedulesController 严格对齐）──────────

export const SCHEDULE_HANDLER_WIRES = [
  'workspace_task',
  'workspace_workflow',
  'inspect_house',
] as const;
export type ScheduleHandlerWire = (typeof SCHEDULE_HANDLER_WIRES)[number];

export const SCHEDULE_CATCH_UP_POLICY_WIRES = ['skip', 'run_once'] as const;
export type ScheduleCatchUpPolicyWire =
  (typeof SCHEDULE_CATCH_UP_POLICY_WIRES)[number];

export const SCHEDULE_CONCURRENCY_POLICY_WIRES = ['forbid', 'allow'] as const;
export type ScheduleConcurrencyPolicyWire =
  (typeof SCHEDULE_CONCURRENCY_POLICY_WIRES)[number];

export const SCHEDULE_RUN_STATUS_WIRES = [
  'dispatched',
  'skipped_concurrent',
  'skipped_workspace_unavailable',
  'failed',
] as const;
export type ScheduleRunStatusWire = (typeof SCHEDULE_RUN_STATUS_WIRES)[number];

export const SCHEDULE_TRIGGER_MODE_WIRES = ['scheduled', 'manual'] as const;
export type ScheduleTriggerModeWire =
  (typeof SCHEDULE_TRIGGER_MODE_WIRES)[number];

export const SCHEDULE_ERROR_CODE_WIRES = [
  'schedule.invalid_cron',
  'schedule.invalid_timezone',
  'schedule.interval_too_short',
  'schedule.quota_exceeded',
  'schedule.invalid_target',
  'schedule.version_conflict',
] as const;
export type ScheduleErrorCodeWire = (typeof SCHEDULE_ERROR_CODE_WIRES)[number];

// ─── Payload 与 DTO ────────────────────────────────────────────────────────

export interface WorkspaceTaskSchedulePayload {
  title: string;
  description?: string;
  acceptanceCriteria?: string;
  priority?: TaskPriorityWire;
  taskType?: string;
  preferredAgentId?: string;
  executionWindow?: TaskExecutionWindowWire;
  autoDispatchEnabled?: boolean;
  allowAgentFallback?: boolean;
}

export interface WorkspaceWorkflowSchedulePayload {
  graphId: string;
  inputJson?: string;
  titleTemplate?: string;
}

export type WorkspaceSchedulePayload =
  | WorkspaceTaskSchedulePayload
  | WorkspaceWorkflowSchedulePayload
  | Record<string, unknown>;

export interface WorkspaceScheduleDto {
  scheduleId: string;
  workspaceId: string;
  name: string;
  description?: string;
  cronExpression: string;
  timeZoneId: string;
  handler: ScheduleHandlerWire;
  payload: WorkspaceSchedulePayload;
  catchUpPolicy: ScheduleCatchUpPolicyWire;
  concurrencyPolicy: ScheduleConcurrencyPolicyWire;
  isEnabled: boolean;
  nextRunAtUtc?: string;
  lastRunAtUtc?: string;
  lastFireTimeUtc?: string;
  lastRunStatus?: ScheduleRunStatusWire;
  lastTaskId?: string;
  lastWorkflowRunId?: string;
  lastError?: string;
  revision: number;
  createdBy?: string;
  updatedBy?: string;
  createdAtUtc?: string;
  updatedAtUtc?: string;
}

export interface WorkspaceScheduleRunDto {
  runId: string;
  scheduleId: string;
  scheduledFireTimeUtc: string;
  startedAtUtc: string;
  triggerMode: ScheduleTriggerModeWire;
  status: ScheduleRunStatusWire;
  taskId?: string;
  workflowRunId?: string;
  error?: string;
}

export interface WorkspaceScheduleListResponse {
  items: WorkspaceScheduleDto[];
}

export interface WorkspaceScheduleRunListResponse {
  items: WorkspaceScheduleRunDto[];
  total: number;
}

export interface CreateWorkspaceScheduleRequest {
  name: string;
  description?: string;
  cronExpression: string;
  timeZoneId: string;
  handler: ScheduleHandlerWire;
  payload: WorkspaceSchedulePayload;
  catchUpPolicy?: ScheduleCatchUpPolicyWire;
  concurrencyPolicy?: ScheduleConcurrencyPolicyWire;
  isEnabled?: boolean;
}

export interface UpdateWorkspaceScheduleRequest {
  expectedRevision: number;
  name: string;
  description?: string;
  cronExpression: string;
  timeZoneId: string;
  handler: ScheduleHandlerWire;
  payload: WorkspaceSchedulePayload;
  catchUpPolicy?: ScheduleCatchUpPolicyWire;
  concurrencyPolicy?: ScheduleConcurrencyPolicyWire;
  isEnabled?: boolean;
}

export interface ToggleWorkspaceScheduleRequest {
  isEnabled: boolean;
  expectedRevision?: number;
}

export interface TriggerWorkspaceScheduleRequest {
  ignoreConcurrency?: boolean;
}

export interface PreviewWorkspaceScheduleRequest {
  cronExpression: string;
  timeZoneId?: string;
  count?: number;
}

export interface PreviewWorkspaceScheduleResponse {
  valid: boolean;
  errorCode?: string;
  errorMessage?: string;
  normalizedCron?: string;
  timeZoneId: string;
  minIntervalMinutes?: number;
  nextOccurrencesUtc: string[];
}

// ─── 展示文案与错误码映射 ──────────────────────────────────────────────────

export const SCHEDULE_HANDLER_LABELS: Record<ScheduleHandlerWire, string> = {
  workspace_task: '任务卡',
  workspace_workflow: '工作流',
  inspect_house: '系统巡检',
};

export const SCHEDULE_HANDLER_COLORS: Record<ScheduleHandlerWire, string> = {
  workspace_task: 'blue',
  workspace_workflow: 'purple',
  inspect_house: 'cyan',
};

export const SCHEDULE_TRIGGER_MODE_LABELS: Record<
  ScheduleTriggerModeWire,
  string
> = {
  scheduled: '定时触发',
  manual: '手动试跑',
};

export const SCHEDULE_RUN_STATUS_META: Record<
  ScheduleRunStatusWire,
  { text: string; color: string }
> = {
  dispatched: { text: '已派发', color: 'green' },
  skipped_concurrent: { text: '并发跳过', color: 'orange' },
  skipped_workspace_unavailable: { text: '工作区不可用', color: 'default' },
  failed: { text: '执行失败', color: 'red' },
};

export const SCHEDULE_ERROR_MESSAGES: Record<ScheduleErrorCodeWire, string> = {
  'schedule.invalid_cron':
    'Cron 表达式格式不合法，请输入标准的 5 段表达式（分 时 日 月 周）。',
  'schedule.invalid_timezone':
    '所选时区不受支持，请选择有效的标准时区。',
  'schedule.interval_too_short':
    '相邻触发间隔不得短于 5 分钟，请调低触发频率。',
  'schedule.quota_exceeded':
    '当前工作区启用的定时计划已达上限（最多 50 条），请停用或删除部分计划后重试。',
  'schedule.invalid_target':
    '触发目标不可用（目标智能体或工作流不属于当前工作区或已不存在），请重新选择。',
  'schedule.version_conflict':
    '定时计划已被其他操作修改，请刷新列表后重试。',
};

export function isTaskSchedulePayload(
  handler: ScheduleHandlerWire,
  payload: WorkspaceSchedulePayload,
): payload is WorkspaceTaskSchedulePayload {
  return handler === 'workspace_task' && Boolean(payload && typeof payload === 'object');
}

export function isWorkflowSchedulePayload(
  handler: ScheduleHandlerWire,
  payload: WorkspaceSchedulePayload,
): payload is WorkspaceWorkflowSchedulePayload {
  return (
    handler === 'workspace_workflow' && Boolean(payload && typeof payload === 'object')
  );
}

export function extractScheduleErrorCode(error: unknown): string | undefined {
  if (!error || typeof error !== 'object') return undefined;
  const candidate = error as {
    code?: unknown;
    errorCode?: unknown;
    data?: { code?: unknown; errorCode?: unknown };
    response?: { data?: { code?: unknown; errorCode?: unknown } };
  };
  const code =
    candidate.response?.data?.code ??
    candidate.response?.data?.errorCode ??
    candidate.data?.code ??
    candidate.data?.errorCode ??
    candidate.code ??
    candidate.errorCode;
  return typeof code === 'string' && code.trim() ? code.trim() : undefined;
}

export function mapScheduleErrorCode(code?: string): string | undefined {
  if (!code) return undefined;
  return SCHEDULE_ERROR_MESSAGES[code as ScheduleErrorCodeWire];
}

export function formatScheduleError(
  error: unknown,
  fallback = '定时计划操作失败，请稍后重试。',
): string {
  const code = extractScheduleErrorCode(error);
  const mapped = mapScheduleErrorCode(code);
  if (mapped) return mapped;
  const status = (error as { response?: { status?: number } } | undefined)
    ?.response?.status;
  if (status === 403) {
    return '当前账号仅拥有只读权限，无法修改定时计划。';
  }
  if (status === 404) {
    return '未找到该定时计划，可能已被删除，请刷新列表。';
  }
  return errorText(error, fallback, status);
}

// ─── REST API 客户端 ───────────────────────────────────────────────────────

function baseUrl(workspaceId: string): string {
  return `/api/workspaces/${encodeURIComponent(workspaceId)}/schedules`;
}

export async function listWorkspaceSchedules(
  workspaceId: string,
): Promise<WorkspaceScheduleListResponse> {
  return request(baseUrl(workspaceId), { method: 'GET' });
}

export async function getWorkspaceSchedule(
  workspaceId: string,
  scheduleId: string,
): Promise<WorkspaceScheduleDto> {
  return request(`${baseUrl(workspaceId)}/${encodeURIComponent(scheduleId)}`, {
    method: 'GET',
  });
}

export async function createWorkspaceSchedule(
  workspaceId: string,
  body: CreateWorkspaceScheduleRequest,
): Promise<WorkspaceScheduleDto> {
  return request(baseUrl(workspaceId), {
    method: 'POST',
    data: body,
  });
}

export async function updateWorkspaceSchedule(
  workspaceId: string,
  scheduleId: string,
  body: UpdateWorkspaceScheduleRequest,
): Promise<WorkspaceScheduleDto> {
  return request(`${baseUrl(workspaceId)}/${encodeURIComponent(scheduleId)}`, {
    method: 'PUT',
    data: body,
  });
}

export async function toggleWorkspaceSchedule(
  workspaceId: string,
  scheduleId: string,
  body: ToggleWorkspaceScheduleRequest,
): Promise<WorkspaceScheduleDto> {
  return request(
    `${baseUrl(workspaceId)}/${encodeURIComponent(scheduleId)}/toggle`,
    {
      method: 'POST',
      data: body,
    },
  );
}

export async function triggerWorkspaceScheduleNow(
  workspaceId: string,
  scheduleId: string,
  body?: TriggerWorkspaceScheduleRequest,
): Promise<WorkspaceScheduleRunDto> {
  return request(
    `${baseUrl(workspaceId)}/${encodeURIComponent(scheduleId)}/trigger-now`,
    {
      method: 'POST',
      data: body ?? {},
    },
  );
}

export async function deleteWorkspaceSchedule(
  workspaceId: string,
  scheduleId: string,
): Promise<void> {
  await request(`${baseUrl(workspaceId)}/${encodeURIComponent(scheduleId)}`, {
    method: 'DELETE',
  });
}

export async function listWorkspaceScheduleRuns(
  workspaceId: string,
  scheduleId: string,
  limit = 20,
  offset = 0,
): Promise<WorkspaceScheduleRunListResponse> {
  const params: { limit: number; offset?: number } =
    offset > 0 ? { limit, offset } : { limit };
  return request(
    `${baseUrl(workspaceId)}/${encodeURIComponent(scheduleId)}/runs`,
    {
      method: 'GET',
      params,
    },
  );
}

export async function previewWorkspaceSchedule(
  workspaceId: string,
  body: PreviewWorkspaceScheduleRequest,
): Promise<PreviewWorkspaceScheduleResponse> {
  return request(`${baseUrl(workspaceId)}/preview`, {
    method: 'POST',
    data: body,
  });
}
