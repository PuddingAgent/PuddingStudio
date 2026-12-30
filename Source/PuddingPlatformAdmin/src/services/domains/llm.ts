import { request } from '@umijs/max';

// ─── LLM Resource Pool Types ─────────────────────────────────────

export type LlmProviderNetworkScope = 'public' | 'private' | 'local';

export interface LlmProviderDto {
  id: number;
  providerId: string;
  name: string;
  baseUrl: string;
  hasApiKey: boolean;
  description?: string;
  isEnabled: boolean;
  maxConcurrentRequests?: number;
  tokensPerMinute?: number;
  requestsPerMinute?: number;
  createdAt: string;
  updatedAt: string;
  networkScope?: LlmProviderNetworkScope;
}

export interface LlmProviderDetailDto extends LlmProviderDto {
  quota?: LlmProviderQuotaDto;
  models: LlmModelDto[];
}

export interface LlmProviderQuotaDto {
  dailyTokenLimit?: number;
  monthlyTokenLimit?: number;
  dailyTokensUsed: number;
  monthlyTokensUsed: number;
  isSuspended: boolean;
  dailyResetAt?: string;
  monthlyResetAt?: string;
  updatedAt: string;
}

export interface LlmModelDto {
  id: number;
  providerId: number;
  modelId: string;
  name: string;
  protocol: string;
  description?: string;
  maxContextTokens: number;
  maxInputTokens?: number;
  maxOutputTokens: number;
  inputPricePer1MTokens: number;
  outputPricePer1MTokens: number;
  cacheHitPricePer1MTokens: number;
  capabilityTags: string[];
  isDeprecated: boolean;
  isDefault: boolean;
  isEmbedding: boolean;
  sortOrder: number;
  maxConcurrentRequests?: number;
  createdAt: string;
  updatedAt: string;
}

export interface UpsertLlmProviderRequest {
  providerId: string;
  name: string;
  baseUrl: string;
  apiKey?: string;
  description?: string;
  isEnabled: boolean;
  maxConcurrentRequests?: number;
  tokensPerMinute?: number;
  requestsPerMinute?: number;
  networkScope?: LlmProviderNetworkScope;
}

// ─── LLM Provider Balance 余额查询 ────────────────────────────────

/** 单个币种余额项（对应后端 LlmBalanceInfoDto）。 */
export interface LlmBalanceInfoDto {
  currency: string;
  totalBalance: number;
  grantedBalance: number;
  toppedUpBalance: number;
}

/** 余额查询结果（对应后端 LlmProviderBalanceDto）；isAvailable=false 或 error 非空表示查询失败。 */
export interface LlmProviderBalanceDto {
  providerId: string;
  endpoint: string;
  isAvailable: boolean;
  balanceInfos: LlmBalanceInfoDto[];
  error?: string | null;
  queriedAt: string;
}

export interface UpsertLlmModelRequest {
  modelId: string;
  name: string;
  protocol: string;
  description?: string;
  maxContextTokens: number;
  maxInputTokens?: number;
  maxOutputTokens: number;
  inputPricePer1MTokens: number;
  outputPricePer1MTokens: number;
  cacheHitPricePer1MTokens?: number;
  capabilityTags?: string[];
  isDeprecated: boolean;
  isDefault: boolean;
  isEmbedding?: boolean;
  sortOrder: number;
  maxConcurrentRequests?: number;
}

export interface UpdateQuotaRequest {
  dailyTokenLimit?: number;
  monthlyTokenLimit?: number;
}

// ─── LLM Provider API ────────────────────────────────────────────

export async function listLlmProviders(): Promise<LlmProviderDto[]> {
  return request('/api/llm/providers', { method: 'GET' });
}

export async function getLlmProvider(providerId: string): Promise<LlmProviderDetailDto> {
  return request(`/api/llm/providers/${encodeURIComponent(providerId)}`, { method: 'GET' });
}

/** 查询服务商账户余额（多服务商计费适配器分发；不支持的厂商返回 isAvailable=false + error）。 */
export async function getLlmProviderBalance(
  providerId: string,
): Promise<LlmProviderBalanceDto> {
  return request(`/api/llm/providers/${encodeURIComponent(providerId)}/balance`, {
    method: 'GET',
  });
}

/** 查询所有受支持 CLI 工具（或指定 tool）的额度快照（本期支持 agy）。 */
export async function listCliQuotas(params?: {
  tool?: string;
  refresh?: boolean;
}): Promise<CliQuotaDto[]> {
  const query = new URLSearchParams();
  if (params?.tool) query.set('tool', params.tool);
  if (params?.refresh) query.set('refresh', 'true');
  const qs = query.toString();
  return request(`/api/cli-quotas${qs ? `?${qs}` : ''}`, {
    method: 'GET',
  });
}

/** 查询单个 CLI 工具（如 agy / antigravity）的额度快照；refresh=true 强制刷新。 */
export async function getCliQuota(
  tool = 'agy',
  refresh = false,
): Promise<CliQuotaDto> {
  return request(
    `/api/cli-quotas/${encodeURIComponent(tool)}${refresh ? '?refresh=true' : ''}`,
    {
      method: 'GET',
    },
  );
}

export async function createLlmProvider(req: UpsertLlmProviderRequest): Promise<LlmProviderDto> {
  return request('/api/llm/providers', { method: 'POST', data: req });
}

export async function updateLlmProvider(
  providerId: string, req: UpsertLlmProviderRequest,
): Promise<LlmProviderDto> {
  return request(`/api/llm/providers/${encodeURIComponent(providerId)}`, {
    method: 'PUT', data: req,
  });
}

export async function deleteLlmProvider(providerId: string): Promise<void> {
  return request(`/api/llm/providers/${encodeURIComponent(providerId)}`, { method: 'DELETE' });
}

export async function updateLlmProviderQuota(
  providerId: string, req: UpdateQuotaRequest,
): Promise<LlmProviderQuotaDto> {
  return request(`/api/llm/providers/${encodeURIComponent(providerId)}/quota`, {
    method: 'PUT', data: req,
  });
}

export async function resetDailyQuota(providerId: string): Promise<void> {
  return request(`/api/llm/providers/${encodeURIComponent(providerId)}/quota/reset-daily`, {
    method: 'POST',
  });
}

// ─── LLM Model API ───────────────────────────────────────────────

export async function listLlmModels(providerId: string): Promise<LlmModelDto[]> {
  return request(`/api/llm/providers/${encodeURIComponent(providerId)}/models`, { method: 'GET' });
}

export async function createLlmModel(
  providerId: string, req: UpsertLlmModelRequest,
): Promise<LlmModelDto> {
  return request(`/api/llm/providers/${encodeURIComponent(providerId)}/models`, {
    method: 'POST', data: req,
  });
}

export async function updateLlmModel(
  providerId: string, modelId: string, req: UpsertLlmModelRequest,
): Promise<LlmModelDto> {
  return request(
    `/api/llm/providers/${encodeURIComponent(providerId)}/models/${encodeURIComponent(modelId)}`,
    { method: 'PUT', data: req },
  );
}

export async function deleteLlmModel(providerId: string, modelId: string): Promise<void> {
  return request(
    `/api/llm/providers/${encodeURIComponent(providerId)}/models/${encodeURIComponent(modelId)}`,
    { method: 'DELETE' },
  );
}

export interface CliQuotaLimitDto {
  window: string;
  windowKind: 'weekly' | 'five_hour' | 'other' | string;
  remainingPercent?: number | null;
  isDisabled: boolean;
  resetAtUtc?: string | null;
}

export interface CliQuotaGroupDto {
  groupName: string;
  limits: CliQuotaLimitDto[];
}

export interface CliQuotaDto {
  tool: string;
  driver: string;
  isAvailable: boolean;
  groups: CliQuotaGroupDto[];
  queriedAtUtc: string;
  cacheExpiresAtUtc?: string | null;
  fromCache: boolean;
  error?: string | null;
  errorCode?: string | null;
}

// ─── Token Stats API (ADR-018) ───────────────────────────────────

export interface MonthlyTokenStatsResponse {
  inputCost: number;
  cacheHitCost: number;
  outputCost: number;
  yearMonth: string;
  totalPromptTokens: number;
  totalCompletionTokens: number;
  totalCacheHitTokens: number;
  totalCacheMissTokens: number;
  cacheHitRate: number;
  totalCost: number;
  totalRequests: number;
  dataSource: 'local_gateway' | 'legacy_projection';
  byProvider: MonthlyProviderStats[];
}

export interface MonthlyProviderStats {
  inputCost: number;
  cacheHitCost: number;
  outputCost: number;
  providerId: string;
  promptTokens: number;
  completionTokens: number;
  cacheHitTokens: number;
  cacheMissTokens: number;
  cacheHitRate: number;
  totalCost: number;
  requestCount: number;
  models: MonthlyModelStats[];
}

export interface MonthlyModelStats {
  inputCost: number;
  cacheHitCost: number;
  outputCost: number;
  modelId: string;
  promptTokens: number;
  completionTokens: number;
  cacheHitTokens: number;
  cacheMissTokens: number;
  cacheHitRate: number;
  totalCost: number;
  requestCount: number;
}

export interface TokenSeriesPoint {
  period: string;
  cacheMissTokens: number;
  cacheHitTokens: number;
  completionTokens: number;
  requestCount: number;
  totalCost: number;
}

export interface TokenStatsSeriesResponse {
  yearMonth: string;
  year: number;
  monthly: TokenSeriesPoint[];
  daily: TokenSeriesPoint[];
}

export interface ContextLayerTokenStatsLayer {
  layerName: string;
  layerOrder: number;
  layerRole?: string;
  calls: number;
  tokenCount: number;
  tokenShare?: number;
  avgTokens?: number;
  medianTokens?: number;
  p95Tokens?: number;
  estimatedHitTokens: number;
  estimatedMissTokens: number;
  avgCacheHitRate?: number;
  medianCacheHitRate?: number;
  changeCount: number;
  changeRate?: number;
  distinctHashes: number;
  changeReasons: Array<{ reason: string; count: number }> | Record<string, number>;
}

export interface ContextLayerTokenStatsResponse {
  from?: string;
  to?: string;
  providerId?: string;
  modelId?: string;
  sessionId?: string;
  totalEvents: number;
  totalLayerTokens: number;
  layers: ContextLayerTokenStatsLayer[];
}

/** 获取月度 Token 统计（ADR-018 StatsApiController） */
export async function getMonthlyTokenStats(
  yearMonth: string,
  providerId?: string,
  modelId?: string,
): Promise<MonthlyTokenStatsResponse> {
  const params = new URLSearchParams({ yearMonth });
  if (providerId) params.set('providerId', providerId);
  if (modelId) params.set('modelId', modelId);
  return request(`/api/stats/tokens/monthly?${params.toString()}`, { method: 'GET' });
}

/** 获取 Token 用量图表序列（按月 + 按日） */
export async function getTokenStatsSeries(
  yearMonth: string,
  providerId?: string,
  modelId?: string,
): Promise<TokenStatsSeriesResponse> {
  const params = new URLSearchParams({ yearMonth });
  if (providerId) params.set('providerId', providerId);
  if (modelId) params.set('modelId', modelId);
  return request(`/api/stats/tokens/series?${params.toString()}`, { method: 'GET' });
}

/** 获取上下文分层 Token 与缓存命中统计 */
export async function getContextLayerTokenStats(
  params: {
    from?: string;
    to?: string;
    providerId?: string;
    modelId?: string;
    sessionId?: string;
  },
): Promise<ContextLayerTokenStatsResponse> {
  const searchParams = new URLSearchParams();
  if (params.from) searchParams.set('from', params.from);
  if (params.to) searchParams.set('to', params.to);
  if (params.providerId) searchParams.set('providerId', params.providerId);
  if (params.modelId) searchParams.set('modelId', params.modelId);
  if (params.sessionId) searchParams.set('sessionId', params.sessionId);
  return request(`/api/stats/tokens/context-layers?${searchParams.toString()}`, { method: 'GET' });
}

/** 获取会话 Token 使用明细（ADR-018 MessageApiController token-stats） */
export async function getSessionTokenStats(
  sessionId: string,
): Promise<{ sessionId: string; messages: any[]; aggregates: any }> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/token-stats`, { method: 'GET' });
}

// ─── Token Events API (ADR-043 缓存统计闭环) ─────────────────────

export interface TokenUsageEventResponse {
  id: number;
  sourceType: string;
  sourceId: string;
  workspaceId?: string;
  sessionId?: string;
  providerId?: string;
  modelId?: string;
  occurredAtUtc: string;
  yearMonth: string;
  promptTokens: number;
  completionTokens: number;
  totalTokens: number;
  cacheHitTokens: number;
  cacheMissTokens: number;
  cacheEligibleTokens: number;
  cacheHitRate?: number;
  inputCost: number;
  outputCost: number;
  cacheHitCost: number;
  totalCost: number;
}

export interface TokenEventsPageResponse {
  total: number;
  page: number;
  pageSize: number;
  events: TokenUsageEventResponse[];
}

/** 查询 Token 使用事件明细（ADR-043） */
export async function getTokenEvents(
  params: {
    from?: string;
    to?: string;
    providerId?: string;
    modelId?: string;
    sessionId?: string;
    page?: number;
    pageSize?: number;
  },
): Promise<TokenEventsPageResponse> {
  const searchParams = new URLSearchParams();
  if (params.from) searchParams.set('from', params.from);
  if (params.to) searchParams.set('to', params.to);
  if (params.providerId) searchParams.set('providerId', params.providerId);
  if (params.modelId) searchParams.set('modelId', params.modelId);
  if (params.sessionId) searchParams.set('sessionId', params.sessionId);
  if (params.page) searchParams.set('page', String(params.page));
  if (params.pageSize) searchParams.set('pageSize', String(params.pageSize));
  return request(`/api/stats/tokens/events?${searchParams.toString()}`, { method: 'GET' });
}

/** 触发 Token 统计重建（仅管理员，ADR-043） */
export async function rebuildTokenEvents(
  yearMonth?: string,
): Promise<{
  eventsCreated: number;
  eventsDeleted?: number;
  usageEventsScanned: number;
  unattributedEventsSkipped: number;
  statsRowsRebuilt?: number;
  errors: number;
  errorDetails: string[];
}> {
  const params = yearMonth ? `?yearMonth=${yearMonth}` : '';
  return request(`/api/stats/tokens/rebuild${params}`, { method: 'POST' });
}
