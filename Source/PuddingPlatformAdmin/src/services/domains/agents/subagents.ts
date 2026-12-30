import { request } from '@umijs/max';

// ─── Sub-Agent API (ADR-016) ──────────────────────────────────────

export interface SubAgentStatusDto {
  runId: string;
  parentSessionId: string;
  subSessionId: string;
  status: string;       // 'running' | 'completed' | 'failed'
  templateId?: string;
  modelId?: string;
  taskSummary: string;
  /**
   * 人读身份三字段（2026-11-21）。会话状态端点一直返回它们
   * （PuddingCore/Abstractions/ISessionStateManager.cs 的 SubAgentStatus），
   * 之前只是 DTO 没声明、前端没映射 ⇒ 刷新后名字丢。旧行为 null。
   */
  displayName?: string | null;
  avatarKey?: string | null;
  responsibility?: string | null;
  spawnedAt: string;
  completedAt?: string;
  resultSummary?: string;
  success?: boolean;
}

export interface SubAgentStatsDto {
  total: number;
  running: number;
  completed: number;
  failed: number;
  lastCompletedId?: string;
  lastFailedId?: string;
}

/** 获取会话的所有子代理状态 */
export async function getSessionSubAgents(sessionId: string): Promise<SubAgentStatusDto[]> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/sub-agents`, { method: 'GET' });
}

export interface SubAgentRunOutputResponse {
  output?: string | null;
}

export interface SubAgentRunSummaryResponse {
  runId: string;
  parentSessionId: string;
  subSessionId: string;
  workspaceId: string;
  agentInstanceId: string;
  templateId: string;
  status: string;
  startedAt: string;
  completedAt?: string | null;
  totalDurationMs: number;
  totalRounds: number;
  totalToolCalls: number;
  errorMessage?: string | null;
}

export interface SubAgentArchiveDegradedInfo {
  firstFailureAt: string;
  lastFailureAt: string;
  droppedEventCount: number;
  lastEventType?: string | null;
  lastError?: string | null;
}

export interface SubAgentRunDetailResponse {
  summary: SubAgentRunSummaryResponse;
  task?: string | null;
  output?: string | null;
  eventCount: number;
  toolCallCount: number;
  /** 非空表示归档曾丢弃事件（archive-degraded），时间线不完整。 */
  archiveDegraded?: SubAgentArchiveDegradedInfo | null;
}

export interface SubAgentRunEventResponse {
  eventId: string;
  eventType: string;
  timestamp: string;
  payloadSize: number;
  payloadPreview?: string | null;
  payload?: Record<string, unknown> | null;
}

export interface SubAgentRunEventPageResponse {
  items: SubAgentRunEventResponse[];
  total: number;
  offset: number;
  limit: number;
}

/**
 * 读取子代理运行归档中的最终原始输出（output.md）。
 * Conversation Event 只承载有界摘要，不能替代这里的完整终态结果。
 */
export async function getSubAgentRunOutput(
  runId: string,
): Promise<SubAgentRunOutputResponse> {
  return request(
    `/api/sub-agents/runs/${encodeURIComponent(runId)}/output`,
    { method: 'GET' },
  );
}

/** 读取归档详情，用于修复实时投影窗口之外的统计。 */
export async function getSubAgentRunDetail(
  runId: string,
): Promise<SubAgentRunDetailResponse> {
  return request(`/api/sub-agents/runs/${encodeURIComponent(runId)}`, {
    method: 'GET',
  });
}

/** 分页读取 canonical 运行事件，供检查器回放完整时间线。 */
export async function getSubAgentRunEvents(
  runId: string,
  offset = 0,
  limit = 500,
): Promise<SubAgentRunEventPageResponse> {
  return request(
    `/api/sub-agents/runs/${encodeURIComponent(runId)}/events`,
    { method: 'GET', params: { offset, limit } },
  );
}

// ─── 子代理委派配置（需求 3「配置界面」）─────────────────────────
//
// 后端：Source/PuddingHost/Controllers/SubAgentDelegationAdminController.cs
// 四个键由 SubAgentTool 每次派发实时读取，而 system.json 以 reloadOnChange:true
// 接入配置链 ⇒ 保存后**下一次派发即生效，不需要重启 Core**。
// 但重载是异步的：PUT 的响应体是「已落盘的目标值」，紧接着 GET 可能仍是旧快照，
// 因此界面一律以 PUT 响应更新本地状态，不在保存后立刻回读。

export interface SubAgentDelegationSnapshotDto {
  /** 委派深度上限；0 = 不限制。默认 1（仅主 Agent 可创建子代理）。 */
  maxDepth: number;
  /** 同一主 Agent 下所有层级存活子代理上限；0 = 不限制。 */
  maxConcurrentSubAgents: number;
  /** 是否允许 Agent 为子代理选择模型。 */
  allowModelSelection: boolean;
  /** 模型选择关闭时使用的路由（providerId/modelId）；未设置为 null。 */
  defaultModelRoute?: string | null;
  /** 配置文件绝对路径（告诉用户改到哪去了）。 */
  configFile: string;
  /** 该值是否来自配置文件；false = 取的是代码默认值。 */
  maxDepthFromConfigFile: boolean;
  maxConcurrentSubAgentsFromConfigFile: boolean;
  allowModelSelectionFromConfigFile: boolean;
  defaultModelRouteFromConfigFile: boolean;
  /** 可写但当前不生效 / 有副作用的组合提示。 */
  warnings: string[];
}

/** 部分更新：未提供的字段保持原值；defaultModelRoute 传空串表示清除。 */
export interface SubAgentDelegationUpdateRequest {
  maxDepth?: number;
  maxConcurrentSubAgents?: number;
  allowModelSelection?: boolean;
  defaultModelRoute?: string;
}

export async function getSubAgentDelegation(): Promise<SubAgentDelegationSnapshotDto> {
  return request('/api/admin/sub-agent-delegation', { method: 'GET' });
}

export async function updateSubAgentDelegation(
  req: SubAgentDelegationUpdateRequest,
): Promise<SubAgentDelegationSnapshotDto> {
  return request('/api/admin/sub-agent-delegation', { method: 'PUT', data: req });
}
