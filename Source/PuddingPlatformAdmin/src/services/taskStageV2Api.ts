import { dependencyError } from './taskDagApi';
import { request } from '@umijs/max';
import type { TaskDto, PatchTaskRequest } from '@/pages/workspace-tasks/types';
import type {
  ModelParameters,
  ModelSourceKind,
  StageAgentAcquisitionMode,
} from './modelPoolApi';

export type StageKey =
  | 'research'
  | 'plan'
  | 'implement'
  | 'verify'
  | 'approve'
  | 'archive';

export type StageStatus =
  | 'pending'
  | 'ready'
  | 'running'
  | 'verifying'
  | 'waiting_human'
  | 'rejected'
  | 'passed'
  | 'blocked'
  | 'skipped';

// 预置能力档位对应默认池。工作区还可以覆盖这些池或使用自定义池。
export type AgentCapabilityTier =
  | 'lightweight'
  | 'reasoning'
  | 'coding_cli'
  | 'reviewer_cli';

export type StageGateMode =
  | 'auto_gate'
  | 'agent_review'
  | 'human_checkpoint'
  | 'auto_then_agent'
  | 'auto_then_human';

export interface StageChecklistItemDto {
  itemId: string;
  code: string; // 如 "research.codebase_located", "verify.no_out_of_scope_diff"
  title: string;
  source: 'builtin' | 'rule_pack' | 'custom';
  rulePackId?: string | null;
  required: boolean;
  checked: boolean;
  evidence?: string | null; // 证据摘要/链接/命令输出
  checkedBy?: string | null;
  checkedAtUtc?: string | null;
}

export interface DispatchPolicyStepConfigDto {
  stageKey: StageKey;
  title: string;
  enabled: boolean;
  requireHumanApproval: boolean;
  gateMode: StageGateMode;
  allowedPoolIds: string[];
  agentAcquisitionMode?: StageAgentAcquisitionMode;
  excludedModelPatterns: string[]; // 例如 ["*flash*"]
  preferredAgentIds: string[];
  promptTemplate: string;
  rulePackIds: string[];
  maxRounds: number; // 默认 3
  timeoutSeconds: number; // 默认 1800
  autoPush?: boolean; // 仅 archive 阶段有效，默认 false
}

export interface DispatchPolicyTemplateDto {
  templateId: string;
  workspaceId: string;
  name: string;
  description?: string | null;
  isSystem: boolean;
  isDefault: boolean;
  steps: DispatchPolicyStepConfigDto[];
  version: number;
  updatedAtUtc: string;
}

export interface VerificationRulePackDto {
  packId: string;
  workspaceId: string;
  name: string;
  description?: string | null;
  scope: 'workspace' | 'user';
  ownerUserId?: string | null;
  promptInstructions: string;
  checklistItems: Array<{ code: string; title: string; required: boolean }>;
  isEnabled: boolean;
  isSystem: boolean;
  version: number;
  updatedAtUtc: string;
}

export interface WorkspaceDispatchThrottlingDto {
  workspaceId: string;
  enabled: boolean;
  autoResearchBacklogEnabled: boolean;
  maxConcurrentResearch: number;
  maxConcurrentPlan: number;
  maxConcurrentImplement: number;
  maxConcurrentVerify: number;
  maxConcurrentPerCliAgent: number; // 恒为 1
  priorityStrategy: 'priority_then_fifo';
  activeCounts?: {
    research: number;
    plan: number;
    implement: number;
    verify: number;
  };
  revision: number;
  updatedAtUtc?: string | null;
}

export const stageEvents = [
  'task.stage.updated',
  'task.stage.checklist_updated',
  'task.stage.delivered',
  'task.stage.verdict',
  'task.stage.rolled_back',
  'task.crew.slot_changed',
  'workspace.throttling.updated',
] as const;

export type StageHistory = {
  snapshot?: {
    stage?: Pick<TaskStageDto, 'stageId' | 'stageKey'>;
    rejected?: Pick<TaskStageDto, 'stageId' | 'stageKey'>;
    reason?: string;
    decision?: string;
    targetStageKey?: StageKey;
    round?: number;
  };
  stageId?: string;
  stageKey?: StageKey;
  round?: number;
  decision?: string;
  reason?: string;
  targetStageKey?: StageKey;
  event?: string;
  eventType?: string;
  summary?: string;
  createdAtUtc?: string;
  occurredAtUtc?: string;
  poolId?: string | null;
  fromSourceKind?: ModelSourceKind | null;
  fromProviderId?: string | null;
  fromModelId?: string | null;
  reasonCode?: string | null;
  toSourceKind?: ModelSourceKind | null;
  toProviderId?: string | null;
  toModelId?: string | null;
};
export interface TaskStageDto extends Partial<DispatchPolicyStepConfigDto> {
  stageId: string;
  stageKey: StageKey;
  status: StageStatus;
  version: number;
  round: number;
  goal?: string;
  deliveryId?: string | null;
  delivery?: StageDelivery | null;
  waitingReason?: string | null;
  agentId?: string | null;
  modelId?: string | null;
  assignedAgentId?: string;
  executorAgentId?: string;
  reviewerAgentId?: string;
  poolId?: string | null;
  sourceKind?: ModelSourceKind | null;
  providerId?: string | null;
  modelParameters?: ModelParameters | null;
  lastRollbackReason?: string;
  outOfScopeFiles?: string[];
  verdicts?: StageHistory[];
}
export interface CrewSlotDto {
  slotId: string;
  agentId: string;
  role: string;
  stageKey?: StageKey;
}
export interface TaskRoomDto {
  task: TaskDto;
  policyTemplate?: DispatchPolicyTemplateDto | null;
  stages: TaskStageDto[];
  checklistsByStageId: Record<string, StageChecklistItemDto[]>;
  crewSlots: CrewSlotDto[];
  fleetSummary: unknown;
  pendingHumanStage?: TaskStageDto | null;
  recentTimeline: StageHistory[];
}
export type BatchPolicy = Pick<
  PatchTaskRequest,
  | 'dispatchPolicyTemplateId'
  | 'verificationRulePackIds'
  | 'priority'
  | 'autoDispatchEnabled'
  | 'executionWindow'
> & { taskIds: string[]; initializeStages?: boolean };
export interface BatchPolicyResult {
  updatedCount: number;
  skippedCount: number;
  results: Array<{
    taskId: string;
    updated?: boolean;
    skipped?: boolean;
    code?: string;
    reason?: string;
  }>;
}
export type TemplateInput = Pick<
  DispatchPolicyTemplateDto,
  'name' | 'description' | 'steps' | 'isDefault'
>;
export type PackInput = Pick<
  VerificationRulePackDto,
  | 'name'
  | 'description'
  | 'scope'
  | 'isEnabled'
  | 'promptInstructions'
  | 'checklistItems'
>;
export type ThrottleInput = Omit<
  WorkspaceDispatchThrottlingDto,
  'revision' | 'activeCounts' | 'updatedAtUtc' | 'workspaceId'
>;
export type StageUpdate = Partial<DispatchPolicyStepConfigDto> & {
  goal?: string;
  expectedVersion: number;
};
export type StageDelivery = {
  worktree?: string;
  branch?: string;
  headCommit?: string;
  changedFilesSummary?: string;
  executedChecks?: string[];
  summary?: string;
  evidence?: string;
  expectedVersion?: number;
};
export const stageErrors: Record<string, string> = {
  'stage.invalid_template': '模板设置不完整，请检查阶段顺序、模型池和人工确认设置。',
  'stage.invalid_pack': '规则包无法保存，请检查可用范围和检查项编号。',
  'stage.policy_protected': '内置或正在使用的配置受保护，请先克隆模板或解除关联。',
  'stage.policy_not_found': '找不到模板或规则包，请刷新后重新选择。',
  'stage.rule_pack_unavailable': '规则包已停用或无法访问，请更换规则包后再试。',
  'stage.task_unavailable': '任务已经结束或正在验收，请刷新后查看最新状态。',
  'stage.task_not_found': '找不到该任务，请刷新任务列表。',
  'stage.invalid_limit': '并发上限应为 0 到 16 之间的整数，请重新设置。',
  'stage.predecessor_not_passed': '上一步尚未通过，请先完成并验收上一步。',
  'stage.agent_busy': '智能体正在处理其他任务，请稍后重试或更换智能体。',
  'stage.model_tier_forbidden':
    '该模型不符合阶段要求。禁止将 flash 模型派给编码、复杂规划或验收，请改选合适的模型池。',
  'stage.model_pool_empty':
    '所选模型池暂无可用候选模型，请先在工作区模型池或全局模型池中配置可用成员。',
  'stage.code_write_forbidden':
    '当前模型池未开启代码写入权限，不能用于实施阶段，请改选已开启代码写入的模型池。',
  'stage.write_scope_conflict':
    '计划修改的文件与其他任务冲突，请先核对修改范围。',
  'stage.write_scope_required': '请刷新阶段，补充允许修改的文件或目录后再确认。',
  'stage.self_review_forbidden': '执行者不能验收自己的交付，请更换验收智能体。',
  'stage.checklist_incomplete': '必选检查项尚未完成，请逐项勾选并补充证据。',
  'stage.evidence_incomplete': '交付证据不完整，请补齐证据后重新提交。',
  'stage.rollback_invalid_target':
    '请退回已启用的前序阶段，并填写打回原因。',
  'stage.version_conflict': '其他人已更新内容，请刷新后重新确认。',
};
export function stageError(error: unknown) {
  const e = error as {
    code?: string;
    data?: { code?: string };
    response?: { data?: { code?: string }; status?: number };
  };
  const code = e?.response?.data?.code ?? e?.data?.code ?? e?.code;
  return (
    dependencyError(error) || (code && stageErrors[code]) ||
    (e?.response?.status === 403
      ? '你没有修改权限，请联系工作区管理员。'
      : '暂时无法完成操作，请刷新后重试。')
  );
}

const enc = encodeURIComponent;
export function taskStageV2Api(workspaceId: string) {
  const root = '/api/workspaces/' + enc(workspaceId);
  const send = <T>(path: string, method = 'GET', data?: unknown): Promise<T> =>
    request<T>(root + path, {
      method,
      skipErrorHandler: true,
      ...(data === undefined ? {} : { data }),
    });
  function collection<T, Input>(path: string) {
    return {
      list: () => send<{ items: T[] }>(path),
      create: (data: Input) => send<T>(path, 'POST', data),
      update: (id: string, data: Input & { expectedVersion: number }) =>
        send<T>(path + '/' + enc(id), 'PUT', data),
      remove: (id: string) => send<void>(path + '/' + enc(id), 'DELETE'),
    };
  }
  const task = (id: string) => '/tasks/' + enc(id);
  const stage = (id: string, sid: string) => task(id) + '/stages/' + enc(sid);
  return {
    templates: collection<DispatchPolicyTemplateDto, TemplateInput>(
      '/dispatch-policy-templates',
    ),
    packs: collection<VerificationRulePackDto, PackInput>(
      '/verification-rule-packs',
    ),
    throttling: () =>
      send<WorkspaceDispatchThrottlingDto>('/dispatch-throttling'),
    saveThrottling: (data: ThrottleInput & { expectedRevision: number }) =>
      send<WorkspaceDispatchThrottlingDto>('/dispatch-throttling', 'PUT', data),
    room: (id: string) => send<TaskRoomDto>(task(id) + '/room'),
    applyTemplate: (
      id: string,
      data: {
        templateId: string;
        expectedTaskVersion: number;
        autoStart?: boolean;
      },
    ) => send(task(id) + '/stages/apply-template', 'POST', data),
    updateStage: (id: string, sid: string, data: StageUpdate) =>
      send(stage(id, sid), 'PUT', data),
    dispatch: (
      id: string,
      sid: string,
      data: { agentId?: string; expectedVersion?: number } = {},
    ) => send(stage(id, sid) + '/dispatch', 'POST', data),
    checklist: (
      id: string,
      sid: string,
      items: Pick<StageChecklistItemDto, 'itemId' | 'checked' | 'evidence'>[],
      expectedVersion?: number,
    ) => send(stage(id, sid) + '/checklist', 'POST', { items, expectedVersion }),
    deliver: (id: string, sid: string, data: StageDelivery) =>
      send(stage(id, sid) + '/deliver', 'POST', data),
    decide: (
      id: string,
      sid: string,
      data: {
        decision: 'passed' | 'rejected';
        expectedTaskVersion: number;
        reason?: string;
        deliveryId?: string;
        expectedVersion: number;
      },
    ) => send(stage(id, sid) + '/decide', 'POST', data),
    rollback: (
      id: string,
      sid: string,
      data: {
        targetStageKey: StageKey;
        reason: string;
        expectedTaskVersion: number;
        expectedVersion: number;
      },
    ) => send(stage(id, sid) + '/rollback', 'POST', data),
    addSlot: (id: string, data: Omit<CrewSlotDto, 'slotId'>) =>
      send(task(id) + '/crew/slots', 'POST', data),
    removeSlot: (id: string, slotId: string) =>
      send(task(id) + '/crew/slots/' + enc(slotId), 'DELETE'),
    patchTask: (id: string, data: PatchTaskRequest) =>
      send<TaskDto>(task(id), 'PATCH', data),
    batchPolicy: (data: BatchPolicy) =>
      send<BatchPolicyResult>('/tasks/batch-dispatch-policy', 'POST', data),
  };
}
