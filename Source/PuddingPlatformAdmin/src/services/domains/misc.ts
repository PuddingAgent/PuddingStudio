import { request } from '@umijs/max';

// ─── Hermes Benchmark Cases ─────────────────────────────────────

export interface BenchmarkCaseSummaryDto {
  id: string;
  title: string;
  category: string;
  coverage: string[];
  difficulty: 'easy' | 'medium' | 'hard' | 'extreme';
  estimatedRounds?: string;
  seedId?: string;
  capabilityTargets: string[];
  hasEvaluation: boolean;
  sortOrder: number;
}

export interface BenchmarkCaseDetailDto {
  id: string;
  title: string;
  prompt: string;
}

export async function listBenchmarkCases(): Promise<BenchmarkCaseSummaryDto[]> {
  return request('/api/benchmark-cases', { method: 'GET' });
}

export async function getBenchmarkCase(caseId: string): Promise<BenchmarkCaseDetailDto> {
  return request(`/api/benchmark-cases/${encodeURIComponent(caseId)}`, { method: 'GET' });
}

export interface BenchmarkPrepareResultDto {
  runId: string;
  caseId: string;
  workspaceId: string;
  sessionId?: string;
  seed: {
    seedId?: string | null;
    files: Array<{
      path: string;
      bytes: number;
    }>;
  };
}

export async function prepareBenchmarkCase(
  caseId: string,
  workspaceId: string,
  sessionId?: string | null,
): Promise<BenchmarkPrepareResultDto> {
  return request(`/api/benchmark-cases/${encodeURIComponent(caseId)}/prepare`, {
    method: 'POST',
    data: { workspaceId, sessionId },
  });
}

// ─── P2P Peer Discovery API ────────────────────────────────────

export interface PeerNodeDto {
  nodeId: string;
  displayName: string;
  host: string;
  port: number;
  lastSeen: string;
}

export async function listP2pPeers(): Promise<PeerNodeDto[]> {
  return request('/api/p2p/peers', { method: 'GET' });
}

// ─── Runtime 节点管理类型（对齐 PuddingCore.Platform.RuntimeModels）──

export type RuntimeNodeStatus = 'Online' | 'Offline' | 'Degraded';

export type NativeCapabilityCategory =
  | 'QueryState'
  | 'RunTest'
  | 'ReadResult'
  | 'ExecuteCommand'
  | 'Custom';

export interface NativeCapabilityDescriptor {
  capabilityId: string;
  name: string;
  description?: string;
  category: NativeCapabilityCategory;
  requiresApproval: boolean;
}

export interface RuntimeNodeInfo {
  nodeId: string;
  endpoint: string;
  status: RuntimeNodeStatus;
  lastHeartbeat: string;
  activeSessionCount: number;
  embeddedMode: boolean;
  hostType?: string;
  nativeCapabilities: NativeCapabilityDescriptor[];
  isFrozen: boolean;
}

// ─── Runtime Registry API（优先 /api，兼容旧部署 /ingress）───

async function requestRuntimeRegistry<T>(path: string, options: { method: string; data?: unknown }): Promise<T> {
  try {
    return await request(`/api/runtime-registry${path}`, options);
  } catch {
    // 兼容旧部署：某些网关通过 /ingress 暴露 RuntimeRegistry。
    return request(`/ingress/runtime-registry${path}`, options);
  }
}

/** 列出所有已注册的 Runtime 节点（含离线节点）。 */
export async function listRuntimeNodes(): Promise<RuntimeNodeInfo[]> {
  return requestRuntimeRegistry<RuntimeNodeInfo[]>('/nodes', { method: 'GET' });
}

/** 列出所有嵌入式宿主节点。 */
export async function listEmbeddedRuntimeNodes(): Promise<RuntimeNodeInfo[]> {
  return requestRuntimeRegistry<RuntimeNodeInfo[]>('/embedded', { method: 'GET' });
}

/** 获取指定节点的原生能力列表。 */
export async function getRuntimeNodeCapabilities(
  nodeId: string,
): Promise<NativeCapabilityDescriptor[]> {
  return requestRuntimeRegistry<NativeCapabilityDescriptor[]>(`/${encodeURIComponent(nodeId)}/capabilities`, {
    method: 'GET',
  });
}

/** 冻结指定 Runtime 节点（嵌入式专用）。 */
export async function freezeRuntimeNode(nodeId: string, reason: string): Promise<void> {
  return requestRuntimeRegistry<void>(`/${encodeURIComponent(nodeId)}/freeze`, {
    method: 'POST',
    data: { reason, operatorId: 'admin' },
  });
}

/** 解除指定 Runtime 节点冻结。 */
export async function unfreezeRuntimeNode(nodeId: string): Promise<void> {
  return requestRuntimeRegistry<void>(`/${encodeURIComponent(nodeId)}/unfreeze`, {
    method: 'POST',
    data: { reason: 'admin unfreeze', operatorId: 'admin' },
  });
}

export interface SessionBenchmarkReportDto {
  sessionId: string;
  hasJsonl: boolean;
  paths: SessionBenchmarkPathsDto;
  usage: SessionBenchmarkUsageDto;
  counts: SessionBenchmarkCountsDto;
  approvalStats: SessionBenchmarkApprovalStatsDto;
  toolOutputStats: SessionBenchmarkToolOutputStatsDto[];
  failures: SessionBenchmarkToolResultDto[];
  approvalTimeline: SessionBenchmarkApprovalEventDto[];
  tickets: SessionBenchmarkTicketDto[];
  timelineErrors: SessionBenchmarkTimelineErrorDto[];
  sessionLogFindings: string[];
  frictionPoints: SessionBenchmarkFrictionPointDto[];
  scores: SessionBenchmarkScoresDto;
}

export interface SessionBenchmarkPathsDto {
  jsonl?: string;
  timeline?: string;
  sessionLog?: string;
}

export interface SessionBenchmarkUsageDto {
  promptTokens?: number;
  completionTokens?: number;
  totalTokens?: number;
  contextWindowTokens?: number;
  promptCacheHitTokens?: number;
  promptCacheMissTokens?: number;
}

export interface SessionBenchmarkCountsDto {
  messages: Record<string, number>;
  events: Record<string, number>;
  toolCalls: Record<string, number>;
  toolResults: Record<string, number>;
  failedToolResults: number;
  approvalEvents: Record<string, number>;
  tickets: number;
  timeline: Record<string, number>;
}

export interface SessionBenchmarkApprovalStatsDto {
  implicitApproved: number;
  implicitDenied: number;
  implicitDecisions: number;
  implicitApprovals: number;
  explicitTickets: number;
  ticketApprovals: number;
  allowlistHits: number;
  approvalMismatches: number;
  approvalDecisionAttempts: number;
  implicitCoveragePercent: number;
  implicitLatencySamples: number;
  implicitLatencyAvgMs?: number;
  implicitLatencyP50Ms?: number;
  implicitLatencyP95Ms?: number;
  implicitLatencyMaxMs?: number;
}

export interface SessionBenchmarkToolResultDto {
  seq: number;
  name: string;
  exitCode?: number;
  error?: string;
  output?: string;
  recordedAt?: string;
  pairedCommand?: string;
  category: string;
  durationMs?: number;
  outputLineCount: number;
  outputCharCount: number;
  errorLineCount: number;
  errorCharCount: number;
  totalTextLineCount: number;
  totalTextCharCount: number;
}

export interface SessionBenchmarkToolOutputStatsDto {
  toolName: string;
  resultCount: number;
  outputLineTotal: number;
  outputCharTotal: number;
  errorLineTotal: number;
  errorCharTotal: number;
  totalTextLineTotal: number;
  totalTextCharTotal: number;
  maxTotalTextCharCount: number;
  avgTotalTextCharCount: number;
  durationSamples: number;
  durationAvgMs?: number;
  durationP50Ms?: number;
  durationP95Ms?: number;
  durationMaxMs?: number;
}

export interface SessionBenchmarkApprovalEventDto {
  eventType: string;
  toolId?: string;
  command?: string;
  ticketId?: string;
  allowlistRuleId?: string;
  decision?: string;
  reason?: string;
  createdAtUtc?: string;
}

export interface SessionBenchmarkTicketDto {
  ticketId: string;
  toolId: string;
  status: string;
  scope: string;
  remainingUses?: number;
  command?: string;
}

export interface SessionBenchmarkTimelineErrorDto {
  recordedAtUtc?: string;
  component?: string;
  operation?: string;
  status?: string;
  errorMessage?: string;
}

export interface SessionBenchmarkFrictionPointDto {
  severity: string;
  category: string;
  evidence: string;
  impact: string;
  recommendation: string;
}

export interface SessionBenchmarkScoresDto {
  completion: number;
  toolExecution: number;
  approvalFlow: number;
  diagnosability: number;
  governance: number;
  overall: number;
  grade: string;
}

export async function getSessionBenchmarkDiagnostics(
  sessionId: string,
  maxFindings = 20,
): Promise<SessionBenchmarkReportDto> {
  return request(`/api/diagnostics/sessions/${encodeURIComponent(sessionId)}/benchmark`, {
    method: 'GET',
    params: { maxFindings },
  });
}

// ─── PA-08 A：执行评审只读投影（后端 GET /api/v1/execution-reviews/{reviewId}）───
export interface ExecutionReviewBudgetAmountDto {
  amount: number | null;
  unit: string;
  known: boolean;
}
export interface ExecutionReviewBudgetDto {
  maxOutputTokens: number | null;
  maxCost: number | null;
  actual: ExecutionReviewBudgetAmountDto;
  reserved: ExecutionReviewBudgetAmountDto;
  unknown: ExecutionReviewBudgetAmountDto;
}
export interface ExecutionReviewEvidenceRefDto {
  evidenceId: string;
  kind: string;
  label: string;
  reference: string;
  contentHash: string;
  availability: string;
}
export interface ExecutionReviewCriterionDto {
  criterionId: string;
  text: string;
  outcome: string;
  evidenceRefs: ExecutionReviewEvidenceRefDto[];
}
export interface ExecutionReviewFailedCheckDto {
  checkId: string;
  exitCode: number;
  summary: string;
}
export interface ExecutionReviewSnapshotDto {
  workId: string;
  goalId: string;
  turnId: string;
  reviewId: string | null;
  runState: string;
  reviewState: string;
  stopReasonCode: string | null;
  stopReasonSummary: string | null;
  continueReasonCode: string | null;
  continueReasonSummary: string | null;
  unmetCriteria: ExecutionReviewCriterionDto[];
  budget: ExecutionReviewBudgetDto;
  modelPolicy: {
    modelId: string;
    modelRevision: string;
    policyVersion: string;
    promptVersion: string;
    inheritedFromPrimary: boolean;
  };
  cancel: {
    requested: boolean;
    requestedAt: string | null;
    draining: boolean;
    pendingCalls: number;
    reasonCode: string | null;
  };
  freshness: {
    stale: boolean;
    dataAsOf: string;
    lastSequence: number;
    snapshotRevision: number;
    gapDetected: boolean;
  };
  modelSuggestionFinding: string | null;
  modelSuggestionLevel: string | null;
  failedChecks: ExecutionReviewFailedCheckDto[];
  snapshotRevision: number;
  lastSequence: number;
}

/** 只读：不轮询、不重试；缺失/不可用会由调用方显示明确错误。 */
export async function getExecutionReview(
  reviewId: string,
  options?: { stale?: boolean; signal?: AbortSignal },
): Promise<{ review: ExecutionReviewSnapshotDto | null }> {
  const query = options?.stale ? '?stale=true' : '';
  return request(
    `/api/v1/execution-reviews/${encodeURIComponent(reviewId)}${query}`,
    { method: 'GET', signal: options?.signal },
  );
}
/** 只读：按 Goal 取最新评审投影；不轮询、不重试。 */
export async function getExecutionReviewByGoal(
  goalId: string,
  options?: { stale?: boolean; signal?: AbortSignal },
): Promise<{ review: ExecutionReviewSnapshotDto | null }> {
  const query = options?.stale ? '?stale=true' : '';
  return request(
    `/api/v1/goals/${encodeURIComponent(goalId)}/execution-review${query}`,
    { method: 'GET', signal: options?.signal },
  );
}
