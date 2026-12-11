export type PipelineApprovalGateMode =
  | 'auto'
  | 'approveBeforeStart'
  | 'approveBeforeHandoff'
  | 'approveBoth'
  | 0
  | 1
  | 2
  | 3;

export type PipelineNodeKind =
  | 'subAgent'
  | 'mainAgent'
  | 'humanGate'
  | 'classifier'
  | 'scorer'
  | 'judge'
  | 'checker'
  | 'codeExec'
  | 'httpRequest'
  | 'tool'
  | 'counter'
  | 'condition'
  | 'delay'
  | 'transform'
  | 'eventEmit'
  | 'hook'
  | string;

export type PipelineEdgeOutcome =
  | 'completed'
  | 'rejected'
  | 'failed'
  | 'needHuman'
  | 'deferred'
  | 'custom'
  | string;

export type PipelineNodeLifecycleStatus =
  | 'pending'
  | 'ready'
  | 'awaitingStartApproval'
  | 'claimed'
  | 'running'
  | 'paused'
  | 'verifying'
  | 'awaitingHumanInput'
  | 'deferred'
  | 'awaitingHandoffApproval'
  | 'completed'
  | 'failed'
  | 'skipped'
  | 'cancelled'
  | 'rolledBack'
  | number;

export type TaskPipelineRunStatus =
  | 'active'
  | 'paused'
  | 'awaitingApproval'
  | 'awaitingHumanInput'
  | 'completed'
  | 'failed'
  | 'cancelled'
  | number;

export type PipelineVerificationDecision =
  | 'handoff'
  | 'continue'
  | 'needHuman'
  | 'defer'
  | 'abort'
  | number;

export type WorkspaceIsolationMode =
  | 'isolatePerNode'
  | 'shareSerialWorktree'
  | 'directoryWeakIsolation'
  | number;

export type PipelineTriggerSourceKind =
  | 'webhook'
  | 'channel'
  | 'internalDomain'
  | 'message'
  | 'explicitCommand'
  | number;

export interface WorkspaceIsolationPolicy {
  mode: WorkspaceIsolationMode;
  fallbackMode?: WorkspaceIsolationMode;
  branchPrefix?: string;
  cleanupOnRunCompleted?: boolean;
}

export interface PipelineNodeHookSpec {
  hookId: string;
  lifecycleEvent:
    | 'onEnter'
    | 'onTurnSettled'
    | 'onCompleted'
    | 'onRejected'
    | 'onFailed'
    | 'onNeedHuman'
    | string;
  action: 'emitEvent' | 'notifyMainAgent' | 'webhook' | 'customHook' | string;
  eventType?: string | null;
  payloadTemplate?: string | null;
  customHookId?: string | null;
  enabled: boolean;
}

export interface PipelineL1CheckSpec {
  checkId: string;
  kind: 'commandExitZero' | 'gitDiffNonEmpty' | 'requiredArtifactsExist' | string | number;
  command?: string | null;
  requiredPaths?: string[];
  required: boolean;
}

export interface PipelineL2CheckerSpec {
  enabled: boolean;
  checkerKind?: string;
  routeKey?: string | null;
  rubric?: string | null;
}

export interface PipelineCompletionGateSpec {
  maxVerificationLoops?: number;
  noProgressThreshold?: number;
  requireL1Pass?: boolean;
  l1Checks?: PipelineL1CheckSpec[];
  l2Checker?: PipelineL2CheckerSpec;
}

export interface PipelineHandoffContractSpec {
  requireSummary?: boolean;
  includeGitSnapshot?: boolean;
  downstreamContextMode?: 'append' | 'replace' | string;
  defaultDownstreamPrompt?: string | null;
}

export interface PipelineNodeAgentProfile {
  templateId?: string;
  role?: string;
  routeKey?: string | null;
  interactive?: boolean;
  allowUserChat?: boolean;
  allowedTools?: string[];
}

export interface PipelineTriggerSpec {
  triggerId: string;
  sourceKind: PipelineTriggerSourceKind;
  sourceAdapter?: string;
  eventType: string;
  filter?: Record<string, string>;
  inputMappings?: Record<string, string>;
  enabled: boolean;
}

export interface PipelineNodeSpec {
  outputSchemaJson?: string | null;
  nodeId: string;
  kind: PipelineNodeKind;
  title: string;
  objective: string;
  componentType: string;
  permissionMode: string;
  targetAgentId?: string | null;
  emitEventType?: string | null;
  isolation?: WorkspaceIsolationPolicy | null;
  approvalGateMode: PipelineApprovalGateMode;
  agentProfile?: PipelineNodeAgentProfile | null;
  completionGate?: PipelineCompletionGateSpec;
  handoffContract?: PipelineHandoffContractSpec;
  hooks?: PipelineNodeHookSpec[];
  timeoutSeconds?: number | null;
  positionX?: number | null;
  positionY?: number | null;
  config?: Record<string, string>;
  metadata?: Record<string, string>;
}

export interface PipelineEdgeSpec {
  edgeId: string;
  fromNodeId: string;
  toNodeId: string;
  kind: string;
  sourcePort?: string | null;
  targetPort?: string;
  isLoopback?: boolean;
  outcome?: PipelineEdgeOutcome;
  condition: string;
  predicateExpression?: string | null;
  maxRetries?: number;
  handoffMode?: string | null;
  handoffTemplate?: string | null;
}

export interface PipelineGraphDocument {
  schemaVersion: string;
  graphId: string;
  workspaceId: string;
  title: string;
  objective: string;
  maxConcurrency: number;
  defaultNodeRouteKey?: string | null;
  defaultCheckerRouteKey?: string | null;
  defaultIsolation?: WorkspaceIsolationPolicy;
  triggers?: PipelineTriggerSpec[];
  nodes: PipelineNodeSpec[];
  edges: PipelineEdgeSpec[];
  metadata?: Record<string, string>;
}

export interface TaskPipelineDefinitionRecord {
  graphId: string;
  workspaceId: string;
  title: string;
  objective: string;
  currentRevision: number;
  revisionId: string;
  definitionJson: string;
  definitionYaml?: string | null;
  document: PipelineGraphDocument;
  createdBy: string;
  createdAtUtc: string;
  updatedAtUtc: string;
}

export interface TaskPipelineNodeMessageRecord {
  messageId: string;
  runId: string;
  nodeId: string;
  role: 'user' | 'assistant' | 'system' | 'checker' | 'steering' | string;
  authorId: string;
  content: string;
  reasoning?: string | null;
  toolCallsJson?: string | null;
  createdAtUtc: string;
}

export interface PipelineL1CheckResult {
  checkId: string;
  kind: string | number;
  required: boolean;
  passed: boolean;
  exitCode?: number | null;
  summary: string;
}

export interface TaskPipelineVerificationRecord {
  verificationId: string;
  runId: string;
  nodeId: string;
  loopIndex: number;
  l1Results: PipelineL1CheckResult[];
  finalDecision: PipelineVerificationDecision;
  nextNodeStatus: PipelineNodeLifecycleStatus;
  reasonCode: string;
  summary: string;
  feedbackToSubAgent?: string | null;
  questionForHuman?: string | null;
  wasDowngraded: boolean;
  createdAtUtc: string;
}

export interface TaskPipelineHandoffRevisionRecord {
  handoffId: string;
  version: number;
  editedBy: string;
  downstreamContextMode: string;
  messageMarkdown: string;
  comment?: string | null;
  createdAtUtc: string;
}

export interface TaskPipelineHandoffRecord {
  firedPort?: string | null;
  outputJson?: string | null;
  handoffId: string;
  runId: string;
  fromNodeId: string;
  toNodeIds: string[];
  version: number;
  status: string;
  summaryMarkdown: string;
  gitBranchName?: string | null;
  baseCommitSha?: string | null;
  headCommitSha?: string | null;
  changedFiles: string[];
  diffSummary: string;
  l1Passed: boolean;
  l2Decision: PipelineVerificationDecision;
  loopCount: number;
  downstreamContextMode: 'append' | 'replace' | string;
  downstreamMessageMarkdown: string;
  editedBy?: string | null;
  updatedAtUtc: string;
  revisions: TaskPipelineHandoffRevisionRecord[];
}

export interface TaskPipelineNodeRunRecord {
  runId: string;
  nodeId: string;
  title: string;
  kind: PipelineNodeKind;
  status: PipelineNodeLifecycleStatus;
  approvalGateMode: PipelineApprovalGateMode;
  attempt: number;
  verificationLoopCount: number;
  consecutiveNoProgressCount: number;
  subSessionId?: string | null;
  leaseId?: string | null;
  effectiveIsolationMode?: WorkspaceIsolationMode | null;
  workingDirectoryPath?: string | null;
  gitBranchName?: string | null;
  baseCommitSha?: string | null;
  headCommitSha?: string | null;
  firedPort?: string | null;
  outputJson?: string | null;
  actualSubSessionId?: string | null;
  activeSubAgentRunId?: string | null;
  startedAtUtc?: string | null;
  finishedAtUtc?: string | null;
  lastReply?: string | null;
  lastQuestionForHuman?: string | null;
  lastVerificationDecision?: PipelineVerificationDecision | null;
  lastVerificationReason?: string | null;
  lastVerificationSummary?: string | null;
  nextEligibleAtUtc?: string | null;
  updatedAtUtc: string;
  messages: TaskPipelineNodeMessageRecord[];
  verifications: TaskPipelineVerificationRecord[];
}

export interface TaskPipelineEventRecord {
  eventId: string;
  runId: string;
  sequence: number;
  eventType: string;
  nodeId?: string | null;
  actor: string;
  summary: string;
  occurredAtUtc: string;
}

export interface TaskPipelineRunRecord {
  runId: string;
  graphId: string;
  revisionId: string;
  workspaceId: string;
  taskId?: string | null;
  rootSessionId: string;
  title: string;
  status: TaskPipelineRunStatus;
  createdBy: string;
  triggerEventId?: string | null;
  defaultNodeRouteKey?: string | null;
  defaultCheckerRouteKey?: string | null;
  inputPayloadJson?: string | null;
  createdAtUtc: string;
  updatedAtUtc: string;
  completedAtUtc?: string | null;
  definition?: PipelineGraphDocument | null;
  nodes: TaskPipelineNodeRunRecord[];
  handoffs: TaskPipelineHandoffRecord[];
  edgeDecisions?: { edgeId: string; fromNodeId: string; attempt: number; decision: 'Taken' | 'Pruned' | 'Retry' | 'Exhausted' }[];
  events: TaskPipelineEventRecord[];
}

export interface TaskPipelineTriggerRecord {
  triggerId: string;
  workspaceId: string;
  graphId: string;
  sourceKind: PipelineTriggerSourceKind;
  sourceAdapter: string;
  eventType: string;
  filter: Record<string, string>;
  enabled: boolean;
  updatedAtUtc: string;
}

export interface PipelineTriggerDispatchResult {
  eventId: string;
  deduplicated: boolean;
  triggeredRunIds: string[];
}

export interface TaskPipelineTriggerDeliveryRecord {
  workspaceId: string;
  idempotencyKey: string;
  eventId: string;
  eventType: string;
  sourceKind: PipelineTriggerSourceKind;
  sourceAdapter: string;
  triggeredRunIds: string[];
  payloadJson?: string | null;
  occurredAtUtc: string;
}

export interface TaskPipelineCustomEventRecord {
  workspaceId: string;
  eventType: string;
  displayName: string;
  description: string;
  samplePayloadJson: string;
  updatedAtUtc?: string;
}

export interface TaskPipelineCustomHookRecord {
  workspaceId: string;
  hookId: string;
  name: string;
  lifecycleEvent: string;
  action: string;
  targetEventType?: string | null;
  payloadTemplate?: string | null;
  description: string;
  enabled: boolean;
  updatedAtUtc?: string;
}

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

const GATE_MODE_NAMES = [
  'auto',
  'approveBeforeStart',
  'approveBeforeHandoff',
  'approveBoth',
] as const;

const DECISION_NAMES = [
  'handoff',
  'continue',
  'needHuman',
  'defer',
  'abort',
] as const;

const ISOLATION_NAMES = [
  'isolatePerNode',
  'shareSerialWorktree',
  'directoryWeakIsolation',
] as const;

const SOURCE_KIND_NAMES = [
  'webhook',
  'channel',
  'internalDomain',
  'message',
  'explicitCommand',
] as const;

export function normalizeNodeStatus(status: PipelineNodeLifecycleStatus): string {
  if (typeof status === 'number') return NODE_STATUS_NAMES[status] ?? 'pending';
  return status.charAt(0).toLowerCase() + status.slice(1);
}

export function normalizeRunStatus(status: TaskPipelineRunStatus): string {
  if (typeof status === 'number') return RUN_STATUS_NAMES[status] ?? 'active';
  return status.charAt(0).toLowerCase() + status.slice(1);
}

export function normalizeGateMode(
  mode: PipelineApprovalGateMode,
): 'auto' | 'approveBeforeStart' | 'approveBeforeHandoff' | 'approveBoth' {
  if (typeof mode === 'number') return GATE_MODE_NAMES[mode] ?? 'auto';
  const norm = mode.charAt(0).toLowerCase() + mode.slice(1);
  return (GATE_MODE_NAMES as readonly string[]).includes(norm)
    ? (norm as 'auto' | 'approveBeforeStart' | 'approveBeforeHandoff' | 'approveBoth')
    : 'auto';
}

export function normalizeDecision(dec?: PipelineVerificationDecision | null): string {
  if (dec === null || dec === undefined) return '';
  if (typeof dec === 'number') return DECISION_NAMES[dec] ?? '';
  return dec.charAt(0).toLowerCase() + dec.slice(1);
}

export function normalizeIsolationMode(mode?: WorkspaceIsolationMode | null): string {
  if (mode === null || mode === undefined) return '';
  if (typeof mode === 'number') return ISOLATION_NAMES[mode] ?? '';
  return mode.charAt(0).toLowerCase() + mode.slice(1);
}

export function normalizeSourceKind(kind?: PipelineTriggerSourceKind | null): string {
  if (kind === null || kind === undefined) return 'internalDomain';
  if (typeof kind === 'number') return SOURCE_KIND_NAMES[kind] ?? 'internalDomain';
  return kind.charAt(0).toLowerCase() + kind.slice(1);
}

export const NODE_KIND_LABELS: Record<string, string> = {
  subAgent: '子代理组件',
  mainAgent: '主代理路由',
  humanGate: '人工关卡',
  classifier: 'Jev 分类器',
  scorer: 'Jev 打分器',
  judge: 'Jev 判断器',
  checker: '独立检查器',
  codeExec: 'Python / C# 执行',
  httpRequest: 'WEB 请求',
  tool: '工具组件',
  counter: '计数器',
  condition: '条件分支',
  delay: '延迟等待',
  transform: '数据变换',
  eventEmit: '事件发射',
  hook: '自定义 Hook',
};

export const EDGE_OUTCOME_META: Record<
  string,
  { label: string; color: string; dashed?: boolean }
> = {
  completed: { label: '完成交接', color: '#16a34a' },
  rejected: { label: '打回重做', color: '#ea580c', dashed: true },
  needHuman: { label: '需人工介入', color: '#ca8a04', dashed: true },
  failed: { label: '失败接管', color: '#dc2626', dashed: true },
  deferred: { label: '延迟重试', color: '#64748b', dashed: true },
  custom: { label: '自定义分支', color: '#7c3aed' },
};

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

export const GATE_MODE_LABELS: Record<string, string> = {
  auto: '自动放行',
  approveBeforeStart: '启动前审批',
  approveBeforeHandoff: '交接前审批',
  approveBoth: '双重审批',
};

export const DECISION_LABELS: Record<string, string> = {
  handoff: '通过交接',
  continue: '继续循环',
  needHuman: '需人工介入',
  defer: '延迟重试',
  abort: '终止失败',
};

export const ISOLATION_LABELS: Record<string, string> = {
  isolatePerNode: 'Git Worktree 独立分支',
  shareSerialWorktree: 'Git Worktree 串行共享',
  directoryWeakIsolation: '目录弱隔离',
};

export const SOURCE_KIND_LABELS: Record<string, string> = {
  internalDomain: '内部领域事件',
  webhook: 'HTTP / GitHub Webhook',
  channel: '渠道消息 / 邮箱 / MQTT',
  message: 'Agent 消息事件',
  explicitCommand: '人工 / 主代理命令',
};

export interface PipelineCatalogPort { id: string; label: string; tone: string }
export interface PipelineCatalogComponent {
  kind: string;
  displayName: string;
  category: string;
  inputPorts: string[];
  outputPorts: PipelineCatalogPort[];
  dynamicPortRules: string[];
  outputFields: { name: string; type: string; description: string }[];
}
export interface PipelineCatalogNode {
  nodeId: string; kind: string; config?: Record<string, string>; legacyRejected: boolean;
}
