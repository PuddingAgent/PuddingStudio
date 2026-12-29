import { request } from '@umijs/max';
import { reviewTaskResources } from './taskResourcesApi';
import { recordPerfEvent } from '@/utils/perfEventRuntime';
import type {
  AssignTaskRequest,
  BatchUpdateTasksRequest,
  BatchUpdateTasksResult,
  CommandTaskRequest,
  ConvertTaskRequest,
  ConvertTaskResult,
  CreateTaskCommentRequest,
  CreateTaskRequest,
  ListTasksParams,
  TaskCatalogParams,
  TaskCatalogPage,
  PatchTaskRequest,
  RunNowTaskRequest,
  TaskCommentDto,
  TaskDeleteResult,
  TaskDto,
  TaskPageDto,
  TaskAutoDispatchCandidateDecisionDto,
  TaskSchedulerActionResultDto,
  TaskSchedulerPolicyUpdateRequest,
  TaskSchedulerStatusDto,
} from '@/pages/workspace-tasks/types';

// ─── 类型定义（与 C# 模型对齐）───────────────────────────────────

export type SessionStatus = 'Active' | 'Idle' | 'Completed' | 'Failed' | 'Frozen';
export type SessionType = 'ServiceSession' | 'TaskSession' | 'AuditSession';
export type SessionRole = 'Main' | 'Task' | 'Branch' | 'Audit';
export interface ChannelBinding {
  channelId: string;
  channelType: string;
  defaultAgentTemplateId?: string;
  allowedAgentTemplateIds: string[];
}

export interface WorkspaceDefinition {
  workspaceId: string;
  name: string;
  description?: string;
  isEnabled: boolean;
  isFrozen: boolean;
  channelBindings: ChannelBinding[];
  agentTemplateIds: string[];
  auditAgentTemplateIds: string[];
}

export interface SessionRecord {
  sessionId: string;
  workspaceId: string;
  agentTemplateId: string;
  channelId: string;
  ownerUserId: string;
  sessionType: SessionType;
  sessionRole?: SessionRole;
  status: SessionStatus;
  runtimeNodeId?: string;
  agentInstanceId?: string;
  parentSessionId?: string;
  rootSessionId?: string;
  principalKind?: 'agent' | 'group' | 'channel';
  principalId?: string;
  title?: string;
  createdAt: string;
  lastActiveAt: string;
}

// ─── Workspace API ────────────────────────────────────────────────

export async function listWorkspaces(options?: { skipErrorHandler?: boolean }): Promise<WorkspaceWithPermDto[]> {
  return request('/api/workspaces', { method: 'GET', ...options });
}

export async function getWorkspace(id: string): Promise<WorkspaceWithPermDto> {
  return request(`/api/workspaces/${encodeURIComponent(id)}`, { method: 'GET' });
}

export async function createWorkspace(req: CreateWorkspaceRequest): Promise<WorkspaceWithPermDto> {
  return request('/api/workspaces', { method: 'POST', data: req });
}

export async function updateWorkspace(
  id: string,
  req: UpdateWorkspaceRequest,
): Promise<WorkspaceWithPermDto> {
  return request(`/api/workspaces/${encodeURIComponent(id)}`, {
    method: 'PUT',
    data: req,
  });
}

export async function deleteWorkspace(id: string): Promise<void> {
  return request(`/api/workspaces/${encodeURIComponent(id)}`, { method: 'DELETE' });
}

export async function freezeWorkspace(id: string): Promise<void> {
  return request(`/api/workspaces/${encodeURIComponent(id)}/freeze`, { method: 'POST' });
}

export async function unfreezeWorkspace(id: string): Promise<void> {
  return request(`/api/workspaces/${encodeURIComponent(id)}/unfreeze`, { method: 'POST' });
}

// ─── Session API ─────────────────────────────────────────────────

export async function listSessions(workspaceId?: string, options?: { channelOnly?: boolean; signal?: AbortSignal; skipErrorHandler?: boolean }): Promise<SessionRecord[]> {
  const url = workspaceId
    ? `/api/sessions?workspaceId=${encodeURIComponent(workspaceId)}`
    : '/api/sessions';
  const endpoint = options?.channelOnly ? `${url}${url.includes('?') ? '&' : '?'}channelOnly=true` : url;
  return request(endpoint, { method: 'GET', signal: options?.signal, skipErrorHandler: options?.skipErrorHandler });
}

export async function getSession(sessionId: string): Promise<SessionRecord> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}`, { method: 'GET' });
}

export async function createSession(
  workspaceId: string,
  agentTemplateId: string,
  title?: string,
  defaultTitleBase?: string,
): Promise<SessionRecord> {
  return request('/api/sessions', {
    method: 'POST',
    data: { workspaceId, agentTemplateId, title, defaultTitleBase },
  });
}

export interface EnsureMainSessionRequest {
  workspaceId: string;
  principalKind: 'agent' | 'group';
  principalId: string;
  agentTemplateId: string;
  title?: string;
}

export async function ensureMainSession(req: EnsureMainSessionRequest): Promise<SessionRecord> {
  return request('/api/sessions/main', { method: 'POST', data: req });
}

export interface AgentGroupContactDto {
  groupId: string;
  name: string;
  description?: string;
  avatarUrl?: string;
  memberAgentIds: string[];
  mainSessionId?: string;
  status?: 'idle' | 'working' | 'waiting' | 'blocked' | 'offline';
}

export async function deleteSession(sessionId: string): Promise<void> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}`, { method: 'DELETE' });
}

export async function renameSession(sessionId: string, title: string): Promise<SessionRecord> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/title`, {
    method: 'PUT',
    data: { title },
  });
}

export async function archiveSession(sessionId: string): Promise<SessionRecord> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/archive`, {
    method: 'POST',
  });
}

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

// ─── Chat Message (history) API ────────────────────────────────

export interface ChatMessageDto {
  id: number;
  role: 'user' | 'agent';
  content: string;
  thinking?: ThinkingChunkDto[];
  usage?: TokenUsageDto;
  createdAt: number;
  messageId?: string | null;
  turnId?: string | null;
  commandId?: string | null;
  sourceType?: string | null;
  sourceId?: string | null;
  sourceName?: string | null;
  metadata?: Record<string, string> | null;
  /** ADR-077：服务端 authoritative 内容部件安全摘要（回放图片用）。 */
  contentParts?: ConversationContentPartView[] | null;
}

export interface ThinkingChunkDto {
  text: string;
  timestamp: number;
}

export interface MessageListResponse {
  items: ChatMessageDto[];
  hasMore: boolean;
  oldestCreatedAt: number | null;
}

export async function listSessionMessages(
  sessionId: string,
  before?: number,
  limit?: number,
): Promise<MessageListResponse> {
  const params = new URLSearchParams();
  if (before) params.set('before', String(before));
  if (limit) params.set('limit', String(limit));
  const qs = params.toString();
  return request(
    `/api/sessions/${encodeURIComponent(sessionId)}/messages${qs ? `?${qs}` : ''}`,
    { method: 'GET' },
  );
}

// ─── Message Search API (历史消息搜索) ──────────────────────────

export interface MessageSearchMatch {
  sessionId: string;
  workspaceId: string;
  day: string;
  sequenceNum: number;
  eventType: string;
  recordedAt: string;
  snippet: string;
  evidenceRef: string;
  fullContent?: string;
  kind: 'message';
}

export interface TopicSearchMatch {
  messageId: number;
  topicTitle: string;
  sessionId: string;
  workspaceId: string;
  createdAt: string;
  kind: 'topic';
}

export interface MessageSearchResponse {
  matches: MessageSearchMatch[];
  topics: TopicSearchMatch[];
  hasMore: boolean;
}

export async function searchMessages(
  workspaceId: string,
  query: string,
  options?: { limit?: number; fromDay?: string; toDay?: string; searchTopics?: boolean; signal?: AbortSignal },
): Promise<MessageSearchResponse> {
  return request('/api/messages/search', {
    method: 'POST',
    signal: options?.signal,
    skipErrorHandler: true,
    data: {
      workspaceId,
      query,
      limit: options?.limit ?? 20,
      searchTopics: options?.searchTopics ?? false,
      fromDay: options?.fromDay ?? null,
      toDay: options?.toDay ?? null,
    },
  });
}

export interface NoteSearchHit {
  chapterId: string;
  title: string;
  snippet: string;
  updatedAt: number;
  important: boolean;
}

export function searchMemoryNotes(workspaceId: string, agentId: string, query: string, signal: AbortSignal): Promise<NoteSearchHit[]> {
  return request(`/api/admin/memory-notes/${encodeURIComponent(workspaceId)}/${encodeURIComponent(agentId)}/search`, {
    method: 'POST',
    signal,
    skipErrorHandler: true,
    data: { query },
  });
}

/** 仅搜索话题标题（不搜消息内容） */
export interface TopicSearchOnlyResponse {
  topics: TopicSearchMatch[];
}

export async function searchTopicsOnly(
  workspaceId: string,
  query: string,
  limit: number = 20,
): Promise<TopicSearchOnlyResponse> {
  const params = new URLSearchParams({ workspaceId, q: query, limit: String(limit) });
  return request(`/api/topics/search?${params}`, { method: 'GET' });
}

export interface MessageByIdResponse {
  messageId: string;
  sessionId: string;
  workspaceId: string;
  role: string;
  content: string;
  createdAt: string;
  evidenceRef: string;
}

export async function getMessageById(
  sessionId: string,
  messageId: number,
): Promise<MessageByIdResponse> {
  return request(
    `/api/sessions/${encodeURIComponent(sessionId)}/messages/by-id/${messageId}`,
    { method: 'GET' },
  );
}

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

export interface CapabilityDto {
  id: number;
  capabilityId: string;
  name: string;
  description?: string;
  toolName: string;
  toolDescription?: string;
  toolParametersJson?: string;
  requiresShellExecution: boolean;
  requiresFileWrite: boolean;
  requiresNetworkAccess: boolean;
  isEnabled: boolean;
  sortOrder: number;
  sourceKind: string;
  sourceId?: string;
  runtimeStatus: string;
  createdAt: string;
  updatedAt: string;
}

export interface UpsertCapabilityRequest {
  capabilityId: string;
  name: string;
  description?: string;
  toolName: string;
  toolDescription?: string;
  toolParametersJson?: string;
  requiresShellExecution: boolean;
  requiresFileWrite: boolean;
  requiresNetworkAccess: boolean;
  isEnabled: boolean;
  sortOrder: number;
}

export interface PluginToolItemDto {
  toolId: string;
  name: string;
  description: string;
  category: string;
  permissionLevel: string;
  safety: string;
  runtimeStatus: string;
  isEnabledByDefault: boolean;
  sortOrder: number;
  parameters: unknown;
}

export interface PluginCatalogItemDto {
  pluginId: string;
  name: string;
  version: string;
  status: string;
  statusReason: string;
  toolCount: number;
  tools: PluginToolItemDto[];
}

export interface PluginReloadResultDto {
  pluginId: string;
  requiresRestart: boolean;
  message: string;
}

export interface PluginCatalogReloadResultDto {
  pluginCount: number;
  message: string;
}

export interface PluginPackageInstallResultDto {
  pluginId: string;
  name: string;
  version: string;
  requiresRestart: boolean;
  message: string;
}

export interface PluginDiagnosticEventDto {
  eventId: string;
  occurredAtUtc: string;
  eventType: string;
  pluginId?: string;
  pluginVersion?: string;
  status?: string;
  message?: string;
  durationMs?: number;
  details: Record<string, string>;
}

export interface UpdateQuotaRequest {
  dailyTokenLimit?: number;
  monthlyTokenLimit?: number;
}

// ─── Skill Package Types ──────────────────────────────────────────

export interface SkillPackageDto {
  id: number;
  skillPackageId: string;
  name: string;
  description?: string;
  version: string;
  fileName: string;
  fileSizeBytes: number;
  contentType: string;
  isEnabled: boolean;
  sortOrder: number;
  createdAt: string;
  updatedAt: string;
}

export interface UpdateSkillPackageRequest {
  name: string;
  description?: string;
  isEnabled: boolean;
  sortOrder: number;
}

// ─── KeyVault Types ──────────────────────────────────────────────

export interface KeyVaultSecretDto {
  id: number;
  keyVaultId: string;
  name: string;
  description?: string;
  category: string;
  tags: string[];
  createdAt: string;
  updatedAt?: string;
}

export interface KeyVaultSecretDetailDto extends KeyVaultSecretDto {
  value?: string;
}

/** 单条密钥的使用情况。没有密钥值，也没有它的哈希。 */
export interface KeyVaultUsageEntryDto {
  name: string;
  referenceCount: number;
  referencedBy: string[];
  duplicateGroupId?: string | null;
}

export interface KeyVaultUsageReportDto {
  totalEntries: number;
  orphanCount: number;
  duplicateGroupCount: number;
  entries: KeyVaultUsageEntryDto[];
}

export interface CreateKeyVaultSecretRequest {
  name: string;
  value: string;
  description?: string;
  category: string;
  tags?: string[];
}

export interface UpdateKeyVaultSecretRequest {
  name: string;
  value?: string;
  description?: string;
  category: string;
  tags?: string[];
}

export interface KeyVaultTextTransformRequest {
  text: string;
}

export interface KeyVaultTextTransformResponse {
  text: string;
}

// ─── Agent Avatar Types (ADR-034) ──────────────────────────────

export interface AgentAvatarDto {
  avatarId: string;
  name: string;
  url: string;
  personality?: string;
  hairColor?: string;
  expression?: string;
  visualTraits: string[];
  recommendedUse?: string;
  isBuiltIn: boolean;
  isEnabled: boolean;
  sortOrder: number;
}

export async function listAgentAvatars(enabledOnly = true): Promise<AgentAvatarDto[]> {
  return request('/api/agent-avatars', { method: 'GET', params: { enabledOnly } });
}

// ─── Global Agent Template Types ────────────────────────────────

export interface GlobalAgentTemplateDto {
  id: number;
  templateId: string;
  name: string;
  description?: string;
  avatarEmoji?: string;
  avatarId?: string;
  avatarUrl?: string;
  avatarName?: string;
  role: string;
  systemPrompt?: string;
  userPromptTemplate?: string;
  personaPrompt?: string;
  toolsDescription?: string;
  bootstrapTemplate?: string;
  preferredProviderId?: string;
  preferredModelId?: string;
  memoryLlmProviderId?: string;
  memoryLlmModelId?: string;
  embeddingProviderId?: string;
  embeddingModelId?: string;
  memorySearchMode?: string;
  reasoningEffort?: string;
  consciousProfileId?: string;
  subconsciousProfileId?: string;
  maxRounds?: number;
  maxElapsedSeconds?: number;
  maxToolCallsTotal?: number;
  maxContextTokens: number;
  containerImage?: string;
  selectedCapabilityIds: string[];
  selectedSkillPackageIds: string[];
  agentsPrompt?: string;
  memoryPrompt?: string;
  isBuiltIn: boolean;
  isEnabled: boolean;
  sortOrder: number;
  createdAt: string;
  updatedAt: string;
}

export interface UpsertGlobalAgentTemplateRequest {
  templateId: string;
  name: string;
  description?: string;
  avatarEmoji?: string;
  avatarId?: string;
  role: string;
  systemPrompt?: string;
  userPromptTemplate?: string;
  personaPrompt?: string;
  toolsDescription?: string;
  bootstrapTemplate?: string;
  preferredProviderId?: string;
  preferredModelId?: string;
  memoryLlmProviderId?: string;
  memoryLlmModelId?: string;
  embeddingProviderId?: string;
  embeddingModelId?: string;
  memorySearchMode?: string;
  reasoningEffort?: string;
  consciousProfileId?: string;
  subconsciousProfileId?: string;
  maxRounds?: number;
  maxElapsedSeconds?: number;
  maxToolCallsTotal?: number;
  maxContextTokens: number;
  containerImage?: string;
  selectedCapabilityIds?: string[];
  selectedSkillPackageIds?: string[];
  agentsPrompt?: string;
  memoryPrompt?: string;
  isEnabled: boolean;
  sortOrder: number;
}

// ─── Workspace Agent Template Types ─────────────────────────────

export interface WorkspaceAgentTemplateDto {
  id: number;
  workspaceId: string;
  templateId: string;
  name: string;
  description?: string;
  avatarEmoji?: string;
  avatarId?: string;
  avatarUrl?: string;
  avatarName?: string;
  role: string;
  systemPrompt?: string;
  userPromptTemplate?: string;
  personaPrompt?: string;
  toolsDescription?: string;
  bootstrapTemplate?: string;
  preferredProviderId?: string;
  preferredModelId?: string;
  memoryLlmProviderId?: string;
  memoryLlmModelId?: string;
  embeddingProviderId?: string;
  embeddingModelId?: string;
  memorySearchMode?: string;
  reasoningEffort?: string;
  maxContextTokens: number;
  containerImage?: string;
  baseGlobalTemplateId?: string;
  selectedCapabilityIds: string[];
  isEnabled: boolean;
  sortOrder: number;
  createdAt: string;
  updatedAt: string;
}

export interface UpsertWorkspaceAgentTemplateRequest {
  workspaceId: string;
  templateId: string;
  name: string;
  description?: string;
  avatarEmoji?: string;
  avatarId?: string;
  role: string;
  systemPrompt?: string;
  userPromptTemplate?: string;
  personaPrompt?: string;
  toolsDescription?: string;
  bootstrapTemplate?: string;
  preferredProviderId?: string;
  preferredModelId?: string;
  memoryLlmProviderId?: string;
  memoryLlmModelId?: string;
  embeddingProviderId?: string;
  embeddingModelId?: string;
  memorySearchMode?: string;
  reasoningEffort?: string;
  maxContextTokens: number;
  containerImage?: string;
  baseGlobalTemplateId?: string;
  selectedCapabilityIds?: string[];
  isEnabled: boolean;
  sortOrder: number;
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

// ─── TTS/ASR Voice Provider API ──────────────────────────────────

export interface VoiceProviderDto {
  providerId: string;
  name: string;
  endpoint: string;
  hasApiKey: boolean;
  description?: string;
  isEnabled: boolean;
  ttsModelCount: number;
  asrModelCount: number;
  createdAt: string;
  updatedAt: string;
}

export interface VoiceProviderDetailDto {
  providerId: string;
  name: string;
  endpoint: string;
  hasApiKey: boolean;
  description?: string;
  isEnabled: boolean;
  ttsModels: TtsModelDto[];
  asrModels: AsrModelDto[];
  createdAt: string;
  updatedAt: string;
}

export interface UpsertVoiceProviderRequest {
  providerId: string;
  name: string;
  endpoint: string;
  apiKey?: string;
  description?: string;
  isEnabled: boolean;
}

export interface TtsModelDto {
  modelId: string;
  name: string;
  path?: string;
  voices: string[];
  audioFormats: string[];
  sampleRates: number[];
  supportsStreaming: boolean;
  supportsInstructions: boolean;
  supportsVoiceCloning: boolean;
  supportsVoiceDesign: boolean;
  isDeprecated: boolean;
  isDefault: boolean;
  sortOrder: number;
}

export interface UpsertTtsModelRequest {
  modelId: string;
  name: string;
  path?: string;
  voices?: string[];
  audioFormats?: string[];
  sampleRates?: number[];
  supportsStreaming: boolean;
  supportsInstructions: boolean;
  supportsVoiceCloning: boolean;
  supportsVoiceDesign: boolean;
  isDeprecated: boolean;
  isDefault: boolean;
  sortOrder: number;
}

export interface AsrModelDto {
  modelId: string;
  name: string;
  path?: string;
  languages: string[];
  sampleRates: number[];
  supportsEmotion: boolean;
  supportsTimestamps: boolean;
  supportsHotWords: boolean;
  isDeprecated: boolean;
  isDefault: boolean;
  sortOrder: number;
}

export interface UpsertAsrModelRequest {
  modelId: string;
  name: string;
  path?: string;
  languages?: string[];
  sampleRates?: number[];
  supportsEmotion: boolean;
  supportsTimestamps: boolean;
  supportsHotWords: boolean;
  isDeprecated: boolean;
  isDefault: boolean;
  sortOrder: number;
}

export async function listVoiceProviders(): Promise<VoiceProviderDto[]> {
  return request('/api/voice-providers', { method: 'GET' });
}

export async function getVoiceProvider(providerId: string): Promise<VoiceProviderDetailDto> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}`, { method: 'GET' });
}

export async function createVoiceProvider(req: UpsertVoiceProviderRequest): Promise<VoiceProviderDto> {
  return request('/api/voice-providers', { method: 'POST', data: req });
}

export async function updateVoiceProvider(
  providerId: string, req: UpsertVoiceProviderRequest,
): Promise<VoiceProviderDto> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}`, {
    method: 'PUT', data: req,
  });
}

export async function deleteVoiceProvider(providerId: string): Promise<void> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}`, { method: 'DELETE' });
}

// ─── TTS Model API ───────────────────────────────────────────────

export async function listTtsModels(providerId: string): Promise<TtsModelDto[]> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}/tts-models`, {
    method: 'GET',
  });
}

export async function createTtsModel(
  providerId: string, req: UpsertTtsModelRequest,
): Promise<TtsModelDto> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}/tts-models`, {
    method: 'POST', data: req,
  });
}

export async function updateTtsModel(
  providerId: string, modelId: string, req: UpsertTtsModelRequest,
): Promise<TtsModelDto> {
  return request(
    `/api/voice-providers/${encodeURIComponent(providerId)}/tts-models/${encodeURIComponent(modelId)}`,
    { method: 'PUT', data: req },
  );
}

export async function deleteTtsModel(providerId: string, modelId: string): Promise<void> {
  return request(
    `/api/voice-providers/${encodeURIComponent(providerId)}/tts-models/${encodeURIComponent(modelId)}`,
    { method: 'DELETE' },
  );
}

// ─── ASR Model API ───────────────────────────────────────────────

export async function listAsrModels(providerId: string): Promise<AsrModelDto[]> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}/asr-models`, {
    method: 'GET',
  });
}

export async function createAsrModel(
  providerId: string, req: UpsertAsrModelRequest,
): Promise<AsrModelDto> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}/asr-models`, {
    method: 'POST', data: req,
  });
}

export async function updateAsrModel(
  providerId: string, modelId: string, req: UpsertAsrModelRequest,
): Promise<AsrModelDto> {
  return request(
    `/api/voice-providers/${encodeURIComponent(providerId)}/asr-models/${encodeURIComponent(modelId)}`,
    { method: 'PUT', data: req },
  );
}

export async function deleteAsrModel(providerId: string, modelId: string): Promise<void> {
  return request(
    `/api/voice-providers/${encodeURIComponent(providerId)}/asr-models/${encodeURIComponent(modelId)}`,
    { method: 'DELETE' },
  );
}

// ─── TTS Voice Synthesis API ─────────────────────────────────────

export async function synthesizeTts(params: {
  text: string;
  voice?: string;
  format?: string;
}, signal?: AbortSignal): Promise<Blob> {
  return (await requestVoice('/api/voice/tts/synthesize', JSON.stringify(params), signal)).blob();
}

// ─── ASR Voice Recognition API ────────────────────────────────────

export async function requestAsrTicket(signal?: AbortSignal): Promise<{ ticket: string }> {
  return (await requestVoice('/api/voice/asr/ticket', '{}', signal)).json();
}

export async function recognizeAsr(audioBlob: Blob, signal?: AbortSignal): Promise<{ text: string; emotion?: string }> {
  const form = new FormData();
  form.append('audio', audioBlob, 'recording.wav');
  return (await requestVoice('/api/voice/asr/recognize', form, signal)).json();
}

async function requestVoice(url: string, body: string | FormData, signal?: AbortSignal): Promise<Response> {
  const token = localStorage.getItem('pudding_token');
  const response = await fetch(url, { method: 'POST', body, signal,
    headers: { ...(typeof body === 'string' ? { 'Content-Type': 'application/json' } : {}), ...(token ? { Authorization: `Bearer ${token}` } : {}) },
  });
  if (!response.ok) {
    const failure = await response.json().catch(() => ({}));
    throw new Error(failure.message || failure.Message || '语音服务请求失败，请检查语音设置。');
  }
  return response;
}

export async function* streamSpeech(text: string, signal: AbortSignal): AsyncGenerator<{ data: string; sampleRate: number }> {
  const token = localStorage.getItem('pudding_token');
  const response = await fetch('/api/voice/tts/stream', {
    method: 'POST', signal,
    headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: `Bearer ${token}` } : {}) },
    body: JSON.stringify({ text }),
  });
  if (!response.ok || !response.body) {
    const error = await response.json().catch(() => ({}));
    throw new Error(error.message || '语音服务无法连接，请检查语音设置。');
  }
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let buffer = '';
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done) throw new Error('语音连接提前中断，请重试。');
      buffer += decoder.decode(value, { stream: true });
      let end: number;
      while ((end = buffer.indexOf('\n\n')) >= 0) {
        const block = buffer.slice(0, end); buffer = buffer.slice(end + 2);
        const payload = block.split('\n').filter((line) => line.startsWith('data:')).map((line) => line.slice(5).trim()).join('\n');
        if (!payload) continue;
        const event = JSON.parse(payload);
        if (event.type === 'failed') throw new Error(event.message || '语音生成失败。');
        if (event.type === 'completed') return;
        if (event.type === 'audio') yield { data: event.data, sampleRate: event.sampleRate };
      }
      if (buffer.length > 2 * 1024 * 1024) throw new Error('语音响应过大，请重试。');
    }
  } finally { await reader.cancel().catch(() => {}); reader.releaseLock(); }
}

// ─── Skill Package API ────────────────────────────────────────────

export async function listSkillPackages(enabledOnly?: boolean): Promise<SkillPackageDto[]> {
  const url = enabledOnly ? '/api/skill-packages?enabledOnly=true' : '/api/skill-packages';
  return request(url, { method: 'GET' });
}

export async function getSkillPackage(skillPackageId: string): Promise<SkillPackageDto> {
  return request(`/api/skill-packages/${encodeURIComponent(skillPackageId)}`, { method: 'GET' });
}

export async function createSkillPackage(formData: FormData): Promise<SkillPackageDto> {
  return request('/api/skill-packages', { method: 'POST', data: formData, requestType: 'form' });
}

export async function updateSkillPackage(
  skillPackageId: string,
  req: UpdateSkillPackageRequest,
): Promise<SkillPackageDto> {
  return request(`/api/skill-packages/${encodeURIComponent(skillPackageId)}`, {
    method: 'PUT',
    data: req,
  });
}

export async function updateSkillPackageFile(
  skillPackageId: string,
  formData: FormData,
): Promise<SkillPackageDto> {
  return request(`/api/skill-packages/${encodeURIComponent(skillPackageId)}/file`, {
    method: 'PUT',
    data: formData,
    requestType: 'form',
  });
}

export async function deleteSkillPackage(skillPackageId: string): Promise<void> {
  return request(`/api/skill-packages/${encodeURIComponent(skillPackageId)}`, { method: 'DELETE' });
}

export async function getSkillPackageDownloadUrl(skillPackageId: string): Promise<{ url: string }> {
  return request(`/api/skill-packages/${encodeURIComponent(skillPackageId)}/download-url`, { method: 'GET' });
}

// ─── KeyVault API ────────────────────────────────────────────────

export async function listKeyVaultSecrets(): Promise<KeyVaultSecretDto[]> {
  return request('/api/keyvault/secrets', { method: 'GET' });
}

/** 每条密钥被哪些配置引用、是不是孤儿、有没有同值重复。不含密钥值。 */
export async function getKeyVaultUsage(): Promise<KeyVaultUsageReportDto> {
  return request('/api/keyvault/usage', { method: 'GET' });
}

export async function createKeyVaultSecret(
  req: CreateKeyVaultSecretRequest,
): Promise<KeyVaultSecretDto> {
  return request('/api/keyvault/secrets', { method: 'POST', data: req });
}

export async function updateKeyVaultSecret(
  keyVaultId: string,
  req: UpdateKeyVaultSecretRequest,
): Promise<KeyVaultSecretDto> {
  return request(`/api/keyvault/secrets/${encodeURIComponent(keyVaultId)}`, {
    method: 'PUT',
    data: req,
  });
}

export async function getKeyVaultSecret(
  keyVaultId: string,
  confirm = true,
): Promise<KeyVaultSecretDetailDto> {
  const qs = `?confirm=${confirm ? 'true' : 'false'}`;
  return request(`/api/keyvault/secrets/${encodeURIComponent(keyVaultId)}${qs}`, { method: 'GET' });
}

export async function deleteKeyVaultSecret(keyVaultId: string): Promise<void> {
  return request(`/api/keyvault/secrets/${encodeURIComponent(keyVaultId)}`, { method: 'DELETE' });
}

export async function injectKeyVaultText(
  req: KeyVaultTextTransformRequest,
): Promise<KeyVaultTextTransformResponse> {
  return request('/api/keyvault/inject', { method: 'POST', data: req });
}

export async function stripKeyVaultText(
  req: KeyVaultTextTransformRequest,
): Promise<KeyVaultTextTransformResponse> {
  return request('/api/keyvault/strip', { method: 'POST', data: req });
}

// ─── Capability API ─────────────────────────────────────────────

export async function listCapabilities(enabledOnly?: boolean): Promise<CapabilityDto[]> {
  const url = enabledOnly ? '/api/capabilities?enabledOnly=true' : '/api/capabilities';
  return request(url, { method: 'GET' });
}

export async function getCapability(capabilityId: string): Promise<CapabilityDto> {
  return request(`/api/capabilities/${encodeURIComponent(capabilityId)}`, { method: 'GET' });
}

export async function createCapability(req: UpsertCapabilityRequest): Promise<CapabilityDto> {
  return request('/api/capabilities', { method: 'POST', data: req });
}

export async function updateCapability(
  capabilityId: string,
  req: UpsertCapabilityRequest,
): Promise<CapabilityDto> {
  return request(`/api/capabilities/${encodeURIComponent(capabilityId)}`, {
    method: 'PUT',
    data: req,
  });
}

export async function deleteCapability(capabilityId: string): Promise<void> {
  return request(`/api/capabilities/${encodeURIComponent(capabilityId)}`, { method: 'DELETE' });
}

// ─── Plugin Catalog API ─────────────────────────────────────────

export async function listPlugins(): Promise<PluginCatalogItemDto[]> {
  return request('/api/plugins', { method: 'GET' });
}

export async function listPluginDiagnostics(params?: {
  pluginId?: string;
  limit?: number;
}): Promise<PluginDiagnosticEventDto[]> {
  return request('/api/plugins/diagnostics', { method: 'GET', params });
}

export async function getPlugin(pluginId: string): Promise<PluginCatalogItemDto> {
  return request(`/api/plugins/${encodeURIComponent(pluginId)}`, { method: 'GET' });
}

export async function reloadPlugin(pluginId: string): Promise<PluginReloadResultDto> {
  return request(`/api/plugins/${encodeURIComponent(pluginId)}/reload`, { method: 'POST' });
}

export async function reloadPluginCatalog(): Promise<PluginCatalogReloadResultDto> {
  return request('/api/plugins/reload', { method: 'POST' });
}

export async function uploadPluginPackage(formData: FormData): Promise<PluginPackageInstallResultDto> {
  return request('/api/plugins/upload', {
    method: 'POST',
    data: formData,
    requestType: 'form',
  });
}

// ─── Global Agent Template API ───────────────────────────────────

export async function listGlobalAgentTemplates(enabledOnly?: boolean): Promise<GlobalAgentTemplateDto[]> {
  const url = enabledOnly ? '/api/global-agent-templates?enabledOnly=true' : '/api/global-agent-templates';
  return request(url, { method: 'GET' });
}

export async function getGlobalAgentTemplate(templateId: string): Promise<GlobalAgentTemplateDto> {
  return request(`/api/global-agent-templates/${encodeURIComponent(templateId)}`, { method: 'GET' });
}

export async function listGlobalAgentTemplatePresets(): Promise<GlobalAgentTemplateDto[]> {
  return request('/api/global-agent-templates/presets', { method: 'GET' });
}

export async function importGlobalAgentTemplatePreset(templateId: string): Promise<GlobalAgentTemplateDto> {
  return request(`/api/global-agent-templates/presets/${encodeURIComponent(templateId)}/import`, { method: 'POST' });
}

export async function createGlobalAgentTemplate(
  req: UpsertGlobalAgentTemplateRequest,
): Promise<GlobalAgentTemplateDto> {
  return request('/api/global-agent-templates', { method: 'POST', data: req });
}

export async function updateGlobalAgentTemplate(
  templateId: string, req: UpsertGlobalAgentTemplateRequest,
): Promise<GlobalAgentTemplateDto> {
  return request(`/api/global-agent-templates/${encodeURIComponent(templateId)}`, {
    method: 'PUT', data: req,
  });
}

export async function deleteGlobalAgentTemplate(templateId: string): Promise<void> {
  return request(`/api/global-agent-templates/${encodeURIComponent(templateId)}`, { method: 'DELETE' });
}

// ─── Workspace Agent Template API ────────────────────────────────

export async function listWorkspaceAgentTemplates(
  workspaceId?: string,
): Promise<WorkspaceAgentTemplateDto[]> {
  const url = workspaceId
    ? `/api/workspace-agent-templates?workspaceId=${encodeURIComponent(workspaceId)}`
    : '/api/workspace-agent-templates';
  return request(url, { method: 'GET' });
}

export async function createWorkspaceAgentTemplate(
  req: UpsertWorkspaceAgentTemplateRequest,
): Promise<WorkspaceAgentTemplateDto> {
  return request('/api/workspace-agent-templates', { method: 'POST', data: req });
}

export async function updateWorkspaceAgentTemplate(
  id: number, req: UpsertWorkspaceAgentTemplateRequest,
): Promise<WorkspaceAgentTemplateDto> {
  return request(`/api/workspace-agent-templates/${id}`, { method: 'PUT', data: req });
}

export async function deleteWorkspaceAgentTemplate(id: number): Promise<void> {
  return request(`/api/workspace-agent-templates/${id}`, { method: 'DELETE' });
}

// ─── User & Org Types ────────────────────────────────────────────

export type UserType = 'Admin' | 'SimpleUser';
export type TeamMemberRole = 'Member' | 'Admin';
export type WorkspaceAccessPolicy = 'None' | 'ReadOnly' | 'Write' | 'Manage';

export interface AppUserDto {
  id: number;
  userId: string;
  username: string;
  email: string;
  displayName?: string;
  userType: UserType;
  isEnabled: boolean;
  roleIds: string[];
  createdAt: string;
  avatar?: string;
}

export interface CreateUserRequest {
  userId: string;
  username: string;
  email: string;
  password: string;
  displayName?: string;
  userType: UserType;
}

export interface UpdateUserRequest {
  username: string;
  email: string;
  displayName?: string;
  userType: UserType;
  isEnabled: boolean;
}

export interface AppRoleDto {
  id: number;
  roleId: string;
  name: string;
  description?: string;
  permissions: string[];
  isSystemRole: boolean;
  createdAt: string;
}

export interface UpsertRoleRequest {
  roleId: string;
  name: string;
  description?: string;
  permissions: string[];
}

export interface TeamDto {
  id: number;
  teamId: string;
  name: string;
  description?: string;
  isEnabled: boolean;
  memberCount: number;
  workspaceCount: number;
  createdAt: string;
}

export interface TeamDetailDto extends TeamDto {
  members: TeamMemberDto[];
  workspaces: WorkspaceWithPermDto[];
}

export interface UpsertTeamRequest {
  teamId: string;
  name: string;
  description?: string;
  isEnabled: boolean;
}

export interface TeamMemberDto {
  userId: string;
  username: string;
  displayName?: string;
  role: TeamMemberRole;
}

export interface AddTeamMemberRequest {
  userId: string;
  role: TeamMemberRole;
}

export type WorkspaceUserAccessLevel = 'ReadOnly' | 'Write' | 'Manage' | 'Admin';

export interface WorkspaceWithPermDto {
  id: number;
  workspaceId: string;
  slug: string;
  teamId: string;
  teamName: string;
  name: string;
  description?: string;
  userProfile?: string;
  /** 项目基路径（服务端规范化后的绝对路径）；null/缺省表示使用系统默认工作区目录 */
  projectBasePath?: string | null;
  /** 执行层实际使用的工作区根目录（配置了基路径时等于基路径，否则为系统默认目录） */
  effectiveWorkspaceRoot?: string | null;
  teamAccessPolicy: WorkspaceAccessPolicy;
  companyAccessPolicy: WorkspaceAccessPolicy;
  companySharingEnabled?: boolean;
  /** 当前登录用户对该工作区的有效访问级别 */
  currentUserAccessLevel?: WorkspaceUserAccessLevel;
  isEnabled: boolean;
  isFrozen: boolean;
  memberCount: number;
  createdAt: string;
}

export interface CreateWorkspaceRequest {
  companySharingEnabled?: boolean;
  workspaceId: string;
  teamId: string;
  name: string;
  description?: string;
  userProfile?: string;
  teamAccessPolicy: WorkspaceAccessPolicy;
  companyAccessPolicy: WorkspaceAccessPolicy;
  /** 项目基路径；留空 = 使用系统默认工作区目录 */
  projectBasePath?: string | null;
  /** 目录不存在时由服务端安全创建（仅父目录存在且不在黑名单内） */
  createDirectoryIfMissing?: boolean;
}

export interface UpdateWorkspaceRequest {
  companySharingEnabled?: boolean;
  name: string;
  description?: string;
  userProfile?: string;
  teamAccessPolicy: WorkspaceAccessPolicy;
  companyAccessPolicy: WorkspaceAccessPolicy;
  isEnabled: boolean;
  /**
   * 项目基路径。注意：服务端 PUT 为整体覆盖语义，缺省/null 会清空已有值，
   * 所以编辑表单必须回填当前值（见 WorkspacePathPicker/pathValidation.ts）。
   */
  projectBasePath?: string | null;
  createDirectoryIfMissing?: boolean;
}

// ─── FileSystem 目录浏览 / 校验（Admin 专用，与 FileSystemBrowseApiController 对齐）───

export interface DirectoryEntryDto {
  name: string;
  fullPath: string;
  isGitRepo: boolean;
  hasChildren: boolean;
}

export interface DirectoryShortcutDto {
  name: string;
  fullPath: string;
  /** 'drive' | 'shortcut' */
  kind: string;
}

export interface BrowseDirectoriesResponse {
  currentPath?: string | null;
  parentPath?: string | null;
  shortcuts: DirectoryShortcutDto[];
  directories: DirectoryEntryDto[];
}

export interface ValidateDirectoryRequest {
  path?: string | null;
  createDirectoryIfMissing?: boolean;
  /** 编辑工作区时排除自身，避免把自己算作「已被占用」 */
  excludeWorkspaceId?: string | null;
}

export interface ValidateDirectoryResponse {
  isValid: boolean;
  normalizedPath?: string | null;
  exists: boolean;
  created: boolean;
  canCreate: boolean;
  isGitRepo: boolean;
  isWritable: boolean;
  errorCode?: string | null;
  message?: string | null;
  boundWorkspaceIds: string[];
}

/** GET /api/filesystem/directories —— path 为空时仅返回盘符/快捷入口。skipErrorHandler：由调用方自行降级。 */
export async function browseDirectories(
  path?: string | null,
  options?: { signal?: AbortSignal },
): Promise<BrowseDirectoriesResponse> {
  return request('/api/filesystem/directories', {
    method: 'GET',
    params: path ? { path } : undefined,
    signal: options?.signal,
    skipErrorHandler: true,
  });
}

/** POST /api/filesystem/validate-directory —— 即时校验请勿传 createDirectoryIfMissing=true（会真的建目录）。 */
export async function validateDirectory(
  req: ValidateDirectoryRequest,
  options?: { signal?: AbortSignal },
): Promise<ValidateDirectoryResponse> {
  return request('/api/filesystem/validate-directory', {
    method: 'POST',
    data: req,
    signal: options?.signal,
    skipErrorHandler: true,
  });
}

export interface WorkspaceMemberDto {
  id: number;
  userId: string;
  username: string;
  displayName?: string;
  accessLevel: WorkspaceAccessPolicy;
}

export interface AddWorkspaceMemberRequest {
  userId: string;
  accessLevel: WorkspaceAccessPolicy;
}

// ─── User API ─────────────────────────────────────────────────────

export async function listUsers(): Promise<AppUserDto[]> {
  return request('/api/users', { method: 'GET' });
}

export async function getUser(userId: string): Promise<AppUserDto> {
  return request(`/api/users/${encodeURIComponent(userId)}`, { method: 'GET' });
}

export async function createUser(req: CreateUserRequest): Promise<AppUserDto> {
  return request('/api/users', { method: 'POST', data: req });
}

export async function updateUser(userId: string, req: UpdateUserRequest): Promise<AppUserDto> {
  return request(`/api/users/${encodeURIComponent(userId)}`, { method: 'PUT', data: req });
}

export async function changeUserPassword(userId: string, newPassword: string): Promise<void> {
  return request(`/api/users/${encodeURIComponent(userId)}/password`, {
    method: 'PUT', data: { newPassword },
  });
}

export async function assignUserRoles(userId: string, roleIds: string[]): Promise<AppUserDto> {
  return request(`/api/users/${encodeURIComponent(userId)}/roles`, {
    method: 'PUT', data: { roleIds },
  });
}

export async function deleteUser(userId: string): Promise<void> {
  return request(`/api/users/${encodeURIComponent(userId)}`, { method: 'DELETE' });
}

export interface UserAvatarUploadResult {
  userId?: string;
  avatar?: string;
  [key: string]: unknown;
}

/**
 * 为指定用户上传头像（multipart/form-data，字段名 file）。
 * 唯一契约地址：POST /api/users/{userId}/avatar，返回 { avatar }（新头像 URL）。
 * 上传自己需要登录；为其他用户上传需要 Admin 权限（否则 403）。
 */
export async function updateUserAvatar(
  userId: string,
  formData: FormData,
): Promise<UserAvatarUploadResult> {
  return request(`/api/users/${encodeURIComponent(userId)}/avatar`, {
    method: 'POST',
    skipErrorHandler: true, // 裁剪弹窗内提示并保留本次编辑，避免重复显示代理的错误页。
    data: formData,
    requestType: 'form',
  });
}

// ─── Role API ─────────────────────────────────────────────────────

export async function listRoles(): Promise<AppRoleDto[]> {
  return request('/api/roles', { method: 'GET' });
}

export async function createRole(req: UpsertRoleRequest): Promise<AppRoleDto> {
  return request('/api/roles', { method: 'POST', data: req });
}

export async function updateRole(roleId: string, req: UpsertRoleRequest): Promise<AppRoleDto> {
  return request(`/api/roles/${encodeURIComponent(roleId)}`, { method: 'PUT', data: req });
}

export async function deleteRole(roleId: string): Promise<void> {
  return request(`/api/roles/${encodeURIComponent(roleId)}`, { method: 'DELETE' });
}

// ─── Team API ────────────────────────────────────────────────────

export async function listTeams(): Promise<TeamDto[]> {
  return request('/api/teams', { method: 'GET' });
}

export async function getTeam(teamId: string): Promise<TeamDetailDto> {
  return request(`/api/teams/${encodeURIComponent(teamId)}`, { method: 'GET' });
}

export async function createTeam(req: UpsertTeamRequest): Promise<TeamDto> {
  return request('/api/teams', { method: 'POST', data: req });
}

export async function updateTeam(teamId: string, req: UpsertTeamRequest): Promise<TeamDto> {
  return request(`/api/teams/${encodeURIComponent(teamId)}`, { method: 'PUT', data: req });
}

export async function deleteTeam(teamId: string): Promise<void> {
  return request(`/api/teams/${encodeURIComponent(teamId)}`, { method: 'DELETE' });
}

export async function addTeamMember(teamId: string, req: AddTeamMemberRequest): Promise<TeamMemberDto> {
  return request(`/api/teams/${encodeURIComponent(teamId)}/members`, { method: 'POST', data: req });
}

export async function removeTeamMember(teamId: string, userId: string): Promise<void> {
  return request(
    `/api/teams/${encodeURIComponent(teamId)}/members/${encodeURIComponent(userId)}`,
    { method: 'DELETE' },
  );
}

// ─── Workspace (under teams) API ─────────────────────────────────

export async function listTeamWorkspaces(teamId: string): Promise<WorkspaceWithPermDto[]> {
  return request(`/api/teams/${encodeURIComponent(teamId)}/workspaces`, { method: 'GET' });
}

export async function createTeamWorkspace(
  teamId: string, req: CreateWorkspaceRequest,
): Promise<WorkspaceWithPermDto> {
  return request(`/api/teams/${encodeURIComponent(teamId)}/workspaces`, {
    method: 'POST', data: req,
  });
}

export async function getWorkspaceBySlug(workspaceId: string): Promise<WorkspaceWithPermDto> {
  return request(`/api/teams/workspaces/${encodeURIComponent(workspaceId)}`, { method: 'GET' });
}

export async function updateWorkspacePerm(
  workspaceId: string, req: UpdateWorkspaceRequest,
): Promise<WorkspaceWithPermDto> {
  return request(`/api/teams/workspaces/${encodeURIComponent(workspaceId)}`, {
    method: 'PUT', data: req,
  });
}

export async function deleteWorkspacePerm(workspaceId: string): Promise<void> {
  return request(`/api/teams/workspaces/${encodeURIComponent(workspaceId)}`, { method: 'DELETE' });
}

export async function listWorkspaceMembers(workspaceId: string): Promise<WorkspaceMemberDto[]> {
  return request(`/api/teams/workspaces/${encodeURIComponent(workspaceId)}/members`, {
    method: 'GET',
  });
}

export async function addWorkspaceMember(
  workspaceId: string, req: AddWorkspaceMemberRequest,
): Promise<WorkspaceMemberDto> {
  return request(`/api/teams/workspaces/${encodeURIComponent(workspaceId)}/members`, {
    method: 'POST', data: req,
  });
}

export async function removeWorkspaceMember(workspaceId: string, id: number): Promise<void> {
  return request(`/api/teams/workspaces/${encodeURIComponent(workspaceId)}/members/${id}`, {
    method: 'DELETE',
  });
}

// ─── Workspace-scoped Member API (via /api/workspaces) ──────────
// Used by the workspace detail page; routes are on WorkspaceApiController.

export async function listWorkspaceMemberCandidates(
  workspaceId: string,
): Promise<Pick<AppUserDto, 'userId' | 'username' | 'displayName'>[]> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/member-candidates`, {
    method: 'GET', skipErrorHandler: true,
  });
}

export async function listWorkspaceMembersDirect(workspaceId: string): Promise<WorkspaceMemberDto[]> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/members`, { method: 'GET' });
}

export async function addWorkspaceMemberDirect(
  workspaceId: string,
  req: AddWorkspaceMemberRequest,
): Promise<WorkspaceMemberDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/members`, {
    method: 'POST',
    data: req,
  });
}

export async function removeWorkspaceMemberDirect(workspaceId: string, memberId: number): Promise<void> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/members/${memberId}`,
    { method: 'DELETE' },
  );
}

// ─── WorkspaceAgent types ─────────────────────────────────────

export interface AgentToolCalling {
  mode: 'native' | 'ptc' | 'hybrid';
  managed?: boolean;
  workspace?: {
    directories: string[];
    textSearch: boolean;
    fileSearch: boolean;
    maxParallelSubCalls: number;
  } | null;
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

export interface AgentQuotaSummaryDto {
  kind: 'cli_quota' | 'provider_balance' | string;
  source: string;
  isAvailable: boolean;
  queriedAtUtc?: string | null;
  groups?: CliQuotaGroupDto[] | null;
  balance?: number | null;
  currency?: string | null;
  error?: string | null;
}

export type CliTaskExecutionMode = 'none' | 'readonly' | 'worktree';

export interface WorkspaceAgentDto {
  folderId?: string | null;
  nodeBinding?: string;
  lifecycle?: 'Resident' | 'TaskBound';
  toolCalling?: AgentToolCalling;
  quota?: AgentQuotaSummaryDto | null;
  agentId: string;
  cliInstallationId?: string;
  cliDriver?: string;
  cliModelId?: string;
  /** 当前智能体是否支持聊天框图片输入（CLI 驱动或内置视觉能力）。 */
  supportsImageInput?: boolean;
  cliAllowDelegationReadOnly?: boolean | null;
  cliAllowDelegationNativeTools?: boolean | null;
  cliTaskExecutionMode?: CliTaskExecutionMode | null;
  name: string;
  description?: string;
  displayName?: string;
  avatarId?: string;
  avatarEmoji?: string;
  avatarUrl?: string;
  sourceTemplateId?: string;
  mainSessionId?: string;
  systemPromptOverride?: string;
  preferredProviderId?: string;
  preferredModelId?: string;
  heartbeatPrompt?: string;
  isEnabled: boolean;
  isFrozen: boolean;
  createdAt: string;
  updatedAt: string;
  // 嵌入的模板配置
  systemPrompt?: string;
  userPromptTemplate?: string;
  role?: string;
  memorySearchMode?: string;
  reasoningEffort?: string;
  maxRounds?: number;
  maxElapsedSeconds?: number;
  maxToolCallsTotal?: number;
  containerImage?: string;
  memoryLlmProviderId?: string;
  memoryLlmModelId?: string;
  embeddingProviderId?: string;
  embeddingModelId?: string;
  allowFileWrite?: boolean;
  allowShellExecution?: boolean;
  allowNetworkAccess?: boolean;
  selectedCapabilityIds?: string[];
  skillPackageIds?: string[];
  allowedToolNames?: string[];
  // Smart 子代理角色模型，格式为 providerId/modelId
  explorerModel?: string;
  researcherModel?: string;
  plannerModel?: string;
  reviewerModel?: string;
  developerModel?: string;
  deployerModel?: string;
  testerModel?: string;
  /** ADR-077：可选视觉辅助模型（仅 image_reader delegate 模式），providerId/modelId */
  // Markdown 文件内容
  soulMdContent?: string;
  agentsMdContent?: string;
  toolsMdContent?: string;
  bootstrapMdContent?: string;
  memoryMdContent?: string;
  channelIds?: string[];
}

export interface CreateWorkspaceAgentRequest {
  name: string;
  cliInstallationId?: string;
  localCliDriver?: string;
  cliModelId?: string;
  /** 绑定的工作节点（'local' 或远程节点 UUID）。 */
  nodeBinding?: string;
  /** 新建时写入的 Chat 页面渠道信任模式；缺省时不写文件（保持既有受限默认）。 */
  webChatTrustMode?: 'restricted' | 'verified';
  cliAllowDelegationReadOnly?: boolean;
  cliAllowDelegationNativeTools?: boolean;
  cliTaskExecutionMode?: CliTaskExecutionMode;
  description?: string;
  displayName?: string;
  avatarId?: string;
  avatarEmoji?: string;
  avatarUrl?: string;
  sourceTemplateId?: string;
  heartbeatPrompt?: string;
  preferredProviderId?: string;
  preferredModelId?: string;
  isEnabled?: boolean;
  role?: string;
  systemPrompt?: string;
  userPromptTemplate?: string;
  memorySearchMode?: string;
  reasoningEffort?: string;
  maxRounds?: number;
  maxElapsedSeconds?: number;
  maxToolCallsTotal?: number;
  containerImage?: string;
  memoryLlmProviderId?: string;
  memoryLlmModelId?: string;
  embeddingProviderId?: string;
  embeddingModelId?: string;
  selectedCapabilityIds?: string[];
  skillPackageIds?: string[];
  soulMdContent?: string;
  agentsMdContent?: string;
  toolsMdContent?: string;
  bootstrapMdContent?: string;
  memoryMdContent?: string;
  explorerModel?: string;
  researcherModel?: string;
  plannerModel?: string;
  reviewerModel?: string;
  developerModel?: string;
  deployerModel?: string;
  testerModel?: string;
  /** ADR-077：可选视觉辅助模型（仅 image_reader delegate 模式），providerId/modelId */
}

export interface UpdateWorkspaceAgentRequest {
  toolCalling?: AgentToolCalling;
  name: string;
  cliModelId?: string;
  cliAllowDelegationReadOnly?: boolean;
  cliAllowDelegationNativeTools?: boolean;
  cliTaskExecutionMode?: CliTaskExecutionMode;
  description?: string;
  displayName?: string;
  avatarId?: string;
  avatarEmoji?: string;
  avatarUrl?: string;
  sourceTemplateId?: string;
  heartbeatPrompt?: string;
  preferredProviderId?: string;
  preferredModelId?: string;
  isEnabled: boolean;
  // Agent 自身配置
  role?: string;
  systemPrompt?: string;
  userPromptTemplate?: string;
  memorySearchMode?: string;
  reasoningEffort?: string;
  maxRounds?: number;
  maxElapsedSeconds?: number;
  maxToolCallsTotal?: number;
  containerImage?: string;
  memoryLlmProviderId?: string;
  memoryLlmModelId?: string;
  embeddingProviderId?: string;
  embeddingModelId?: string;
  allowFileWrite?: boolean;
  allowShellExecution?: boolean;
  allowNetworkAccess?: boolean;
  selectedCapabilityIds?: string[];
  skillPackageIds?: string[];
  allowedToolNames?: string[];
  explorerModel?: string;
  researcherModel?: string;
  plannerModel?: string;
  reviewerModel?: string;
  developerModel?: string;
  deployerModel?: string;
  testerModel?: string;
  /** ADR-077：可选视觉辅助模型（仅 image_reader delegate 模式），providerId/modelId */
  soulMdContent?: string;
  agentsMdContent?: string;
  toolsMdContent?: string;
  bootstrapMdContent?: string;
  memoryMdContent?: string;
}

// ─── WorkspaceAgent API ───────────────────────────────────────

export interface AgentFolder {
  id: string;
  workspaceId: string;
  parentId?: string | null;
  name: string;
  sortOrder: number;
}

function folderUrl(workspaceId: string) {
  return `/api/workspaces/${encodeURIComponent(workspaceId)}/agent-folders`;
}

export async function listAgentFolders(workspaceId: string, signal?: AbortSignal): Promise<AgentFolder[]> {
  return request(folderUrl(workspaceId), { signal, skipErrorHandler: true });
}

export async function saveAgentFolder(
  workspaceId: string, id: string | undefined, data: Pick<AgentFolder, 'name' | 'parentId' | 'sortOrder'>,
): Promise<AgentFolder> {
  return request(folderUrl(workspaceId) + (id ? `/${encodeURIComponent(id)}` : ''), {
    method: id ? 'PUT' : 'POST', data, skipErrorHandler: true,
  });
}

export async function deleteAgentFolder(workspaceId: string, id: string): Promise<void> {
  return request(`${folderUrl(workspaceId)}/${encodeURIComponent(id)}`, {
    method: 'DELETE', skipErrorHandler: true,
  });
}

export async function moveAgentToFolder(workspaceId: string, agentId: string, folderId: string | null): Promise<void> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/folder`, {
    method: 'PUT', data: { folderId }, skipErrorHandler: true,
  });
}

export async function listWorkspaceAgents(workspaceId: string, options?: { skipErrorHandler?: boolean; signal?: AbortSignal }): Promise<WorkspaceAgentDto[]> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/agents`, { method: 'GET', ...options });
}

export interface CliInstallationOption {
  installationId: string;
  name: string;
  driver: string;
  tools: string[];
}

export function listCliInstallations(workspaceId: string): Promise<CliInstallationOption[]> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/agents/cli-installations`);
}

export interface CliToolOption {
  driver: string;
  name: string;
  installed: boolean;
  version?: string;
  supported: boolean;
  canEnable: boolean;
  installations: CliInstallationOption[];
}

export function discoverCliTools(workspaceId: string): Promise<CliToolOption[]> {
  return request('/api/studio/cli-discovery', { params: { workspaceId } });
}

export function listAgentCliModels(
  workspaceId: string,
  agentId: string,
  signal?: AbortSignal,
  options?: { refresh?: boolean },
): Promise<Record<string, string>> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/cli-models`, {
    method: 'GET',
    params: options?.refresh ? { refresh: true } : undefined,
    signal,
    timeout: 35000,
    skipErrorHandler: true,
  });
}

export function listCliSourceModels(
  workspaceId: string,
  source: { installationId?: string; driver?: string },
  signal?: AbortSignal,
  options?: { refresh?: boolean },
): Promise<Record<string, string>> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/agents/cli-models`, {
    method: 'GET',
    params: {
      ...(source.installationId ? { installationId: source.installationId } : {}),
      ...(source.driver ? { driver: source.driver } : {}),
      ...(options?.refresh ? { refresh: true } : {}),
    },
    signal,
    timeout: 35000,
    skipErrorHandler: true,
  });
}

export async function getWorkspaceAgent(
  workspaceId: string, agentId: string,
): Promise<WorkspaceAgentDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}`, { method: 'GET' });
}

export async function createWorkspaceAgent(
  workspaceId: string, req: CreateWorkspaceAgentRequest,
): Promise<WorkspaceAgentDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/agents`, { method: 'POST', data: req });
}

export async function updateWorkspaceAgent(
  workspaceId: string, agentId: string, req: UpdateWorkspaceAgentRequest,
): Promise<WorkspaceAgentDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}`, {
    method: 'PUT', data: req,
  });
}

export async function freezeWorkspaceAgent(workspaceId: string, agentId: string): Promise<void> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/freeze`, { method: 'POST' });
}

export async function unfreezeWorkspaceAgent(workspaceId: string, agentId: string): Promise<void> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/unfreeze`, { method: 'POST' });
}

export async function deleteWorkspaceAgent(workspaceId: string, agentId: string): Promise<void> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}`, { method: 'DELETE' });
}

export { MANAGEMENT_CAPABILITY_ID, hasManagementGrant } from './managementGrant';

export async function setWorkspaceAgentManagementGrant(
  workspaceId: string,
  agentId: string,
  enabled: boolean,
): Promise<WorkspaceAgentDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/management-grant`,
    { method: 'PUT', data: { enabled }, skipErrorHandler: true },
  );
}

export async function setWorkspaceAgentAvatar(
  workspaceId: string,
  agentId: string,
  avatarId: string,
): Promise<WorkspaceAgentDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/avatar`,
    { method: 'PUT', data: { avatarId } },
  );
}

export async function uploadWorkspaceAgentAvatar(
  workspaceId: string,
  agentId: string,
  file: File,
): Promise<WorkspaceAgentDto> {
  const formData = new FormData();
  formData.append('file', file);
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/avatar`,
    { method: 'POST', data: formData, requestType: 'form' },
  );
}

export async function deleteWorkspaceAgentAvatar(
  workspaceId: string,
  agentId: string,
): Promise<WorkspaceAgentDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/avatar`,
    { method: 'DELETE' },
  );
}

// ─── Workflow types ───────────────────────────────────────────

export interface WorkflowDto {
  workflowId: string;
  name: string;
  description?: string;
  definitionJson?: string;
  status: string;
  isEnabled: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface UpsertWorkflowRequest {
  name: string;
  description?: string;
  definitionJson?: string;
  status: string;
  isEnabled: boolean;
}

// ─── Workflow API ─────────────────────────────────────────────

export async function listWorkflows(workspaceId: string): Promise<WorkflowDto[]> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/workflows`, { method: 'GET' });
}

export async function createWorkflow(workspaceId: string, req: UpsertWorkflowRequest): Promise<WorkflowDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/workflows`, { method: 'POST', data: req });
}

export async function updateWorkflow(workspaceId: string, workflowId: string, req: UpsertWorkflowRequest): Promise<WorkflowDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/workflows/${encodeURIComponent(workflowId)}`, {
    method: 'PUT', data: req,
  });
}

export async function deleteWorkflow(workspaceId: string, workflowId: string): Promise<void> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/workflows/${encodeURIComponent(workflowId)}`, { method: 'DELETE' });
}

// ─── KnowledgeBase types ──────────────────────────────────────

export interface KnowledgeBaseDto {
  kbId: string;
  name: string;
  description?: string;
  kbType: string;
  documentCount: number;
  isEnabled: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface UpsertKnowledgeBaseRequest {
  name: string;
  description?: string;
  kbType: string;
  isEnabled: boolean;
}

// ─── KnowledgeBase API ────────────────────────────────────────

export async function listKnowledgeBases(workspaceId: string): Promise<KnowledgeBaseDto[]> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/knowledge-bases`, { method: 'GET' });
}

export async function createKnowledgeBase(workspaceId: string, req: UpsertKnowledgeBaseRequest): Promise<KnowledgeBaseDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/knowledge-bases`, { method: 'POST', data: req });
}

export async function updateKnowledgeBase(workspaceId: string, kbId: string, req: UpsertKnowledgeBaseRequest): Promise<KnowledgeBaseDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/knowledge-bases/${encodeURIComponent(kbId)}`, {
    method: 'PUT', data: req,
  });
}

export async function deleteKnowledgeBase(workspaceId: string, kbId: string): Promise<void> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/knowledge-bases/${encodeURIComponent(kbId)}`, { method: 'DELETE' });
}

// ─── WorkspaceSkill types ─────────────────────────────────────

export interface WorkspaceSkillDto {
  skillId: string;
  name: string;
  description?: string;
  skillType: string;
  configJson?: string;
  isEnabled: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface UpsertWorkspaceSkillRequest {
  name: string;
  description?: string;
  skillType: string;
  configJson?: string;
  isEnabled: boolean;
}

// ─── WorkspaceSkill API ───────────────────────────────────────

export async function listWorkspaceSkills(workspaceId: string): Promise<WorkspaceSkillDto[]> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/skills`, { method: 'GET' });
}

export async function createWorkspaceSkill(workspaceId: string, req: UpsertWorkspaceSkillRequest): Promise<WorkspaceSkillDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/skills`, { method: 'POST', data: req });
}

export async function updateWorkspaceSkill(workspaceId: string, skillId: string, req: UpsertWorkspaceSkillRequest): Promise<WorkspaceSkillDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/skills/${encodeURIComponent(skillId)}`, {
    method: 'PUT', data: req,
  });
}

export async function deleteWorkspaceSkill(workspaceId: string, skillId: string): Promise<void> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/skills/${encodeURIComponent(skillId)}`, { method: 'DELETE' });
}

// ─── WorkspaceChannel types ───────────────────────────────────

export interface SlackChannelSettings {
  teamId: string;
  appId: string;
  credentialFile: string;
  allowedUserIds: string[];
  allowedBotUserIds?: string[];
  allowedChannelIds: string[];
}

export interface WorkspaceChannelDto {
  channelId: string;
  name: string;
  description?: string;
  providerId: string;
  providerName: string;
  channelType: string;
  boundAgentId?: string;
  appId?: string;
  hasAppSecret: boolean;
  slack?: SlackChannelSettings;
  streamingRepliesEnabled: boolean;
  ttsRepliesEnabled: boolean;
  ttsVoice: string;
  privilegedUserOpenIds: string[];
  isEnabled: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface UpsertWorkspaceChannelRequest {
  name: string;
  description?: string;
  providerId: string;
  boundAgentId?: string;
  appId?: string;
  appSecret?: string;
  slack?: SlackChannelSettings;
  streamingRepliesEnabled: boolean;
  ttsRepliesEnabled: boolean;
  ttsVoice?: string;
  privilegedUserOpenIds?: string[];
  isEnabled: boolean;
}

export interface ChannelProviderDto {
  providerId: string;
  name: string;
  channelType: string;
  description?: string;
  isBuiltIn: boolean;
  isEnabled: boolean;
  capabilities: string[];
}

export interface UpdateChannelProviderRequest {
  name: string;
  description?: string;
  isEnabled: boolean;
}

// ─── WorkspaceChannel API ─────────────────────────────────────

export async function listWorkspaceChannels(workspaceId: string): Promise<WorkspaceChannelDto[]> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/channels`, { method: 'GET' });
}

export async function createWorkspaceChannel(workspaceId: string, req: UpsertWorkspaceChannelRequest): Promise<WorkspaceChannelDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/channels`, { method: 'POST', data: req });
}

export async function updateWorkspaceChannel(workspaceId: string, channelId: string, req: UpsertWorkspaceChannelRequest): Promise<WorkspaceChannelDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/channels/${encodeURIComponent(channelId)}`, {
    method: 'PUT', data: req,
  });
}

export async function deleteWorkspaceChannel(workspaceId: string, channelId: string): Promise<void> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/channels/${encodeURIComponent(channelId)}`, { method: 'DELETE' });
}

export async function listChannelProviders(): Promise<ChannelProviderDto[]> {
  return request('/api/channel-providers', { method: 'GET' });
}

export async function updateChannelProvider(
  providerId: string,
  req: UpdateChannelProviderRequest,
): Promise<ChannelProviderDto> {
  return request(`/api/channel-providers/${encodeURIComponent(providerId)}`, {
    method: 'PUT',
    data: req,
  });
}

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

// ── ADR-056: projected cursor ──────────────────────────────────

export interface ProjectedCursor {
  sessionId: string;
  projectedThroughSequence: number;
}

/** 获取会话的投影游标（ChatMessages 已物化到该 Sequence）。 */
export async function getProjectedCursor(sessionId: string): Promise<ProjectedCursor> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/projected-cursor`, {
    method: 'GET',
  });
}

// ── P0: Conversation Bootstrap ─────────────────────────────────

export interface ConversationBootstrapResponse {
  conversation: { conversationId: string; sessionId: string };
  turns: Array<{
    turnId: string;
    status: 'active' | 'completed' | 'failed' | 'cancelled';
    userMessageId: string;
    assistantMessageId: string;
    createdAt: number;
    terminalSequence?: number | null;
    errorCode?: string | null;
    errorMessage?: string | null;
  }>;
  messages: Array<{
    id: number;
    role: string;
    content: string;
    createdAt: number;
  }>;
  lifecycleEvents: unknown[];
  /** 服务端权威的压缩运行态（会话预初始化）。缺失 = 旧后端，客户端退回事件推断。 */
  compactionRunning?: boolean;
  activeCompaction?: ActiveCompactionSnapshot | null;
  subAgentEvents: unknown[];
  snapshotCursor: number;
  hasMoreHistory: boolean;
  historyCursor: string | null;
}

/** P0: 初始化加载 — 获取 conversation 快照、turns、messages、cursor。 */
export async function getConversationBootstrap(
  conversationId: string,
  messageLimit?: number,
): Promise<ConversationBootstrapResponse> {
  const params = new URLSearchParams();
  if (messageLimit) params.set('messageLimit', String(messageLimit));
  const qs = params.toString();
  return request(`/api/conversations/${encodeURIComponent(conversationId)}/bootstrap${qs ? `?${qs}` : ''}`, {
    method: 'GET',
  });
}

/** ADR-057: 查询会话事件（用于 gap recovery）。 */
export async function getSessionEvents(
  sessionId: string,
  options?: { afterSequence?: number; limit?: number },
): Promise<{ events: unknown[]; hasMore: boolean }> {
  const params = new URLSearchParams();
  if (options?.afterSequence != null) params.set('from', String(options.afterSequence));
  if (options?.limit) params.set('limit', String(options.limit));
  const qs = params.toString();
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/events${qs ? `?${qs}` : ''}`, {
    method: 'GET',
  });
}

/** Explicit expansion of persisted failure details; never load full events on chat open. */
export async function getTurnErrorDiagnostic(sessionId: string, turnId: string): Promise<Record<string, unknown>> {
  return request(`/api/conversations/${encodeURIComponent(sessionId)}/turns/${encodeURIComponent(turnId)}/diagnostic`, {
    method: 'GET',
  });
}

// ── TR-01 / CU-02: canonical 轨迹合同（消息 UI 方案 §7.1 冻结）──
// 服务端 SessionEventsController 对 SSE/replay/bootstrap 三路径下发同一
// canonical 信封：eventId/sequence/type/occurredAt/runId/turnId/…/payload。
// 前端只消费 canonical 事件名（ConversationEventTypes），不存在
// canonical → legacy 映射；缺失必需字段按协议错误暴露（见 canonicalEvents.ts）。

/** 冻结的执行事件最小公共字段（消息 UI 方案 §7.1）。 */
export interface ExecutionEventDto {
  eventId: string;
  sequence: number;
  occurredAt: string;
  runId: string;
  turnId: string;
  step?: number;
  requestId?: string;
  type: string;
}

/** Tool-owned presentation 八类 intent（Core ToolPresentationIntentKind）。 */
export type ToolPresentationKind =
  | 'generic'
  | 'terminal'
  | 'diff'
  | 'search'
  | 'read'
  | 'web'
  | 'delegation'
  | 'job';

export interface ToolPresentationDto {
  kind: ToolPresentationKind;
  meta?: Record<string, unknown>;
}

/** 工具事件扩展字段：toolCallId 必填；缺失即协议错误。 */
export interface ToolExecutionEventDto extends ExecutionEventDto {
  toolCallId: string;
  parentToolCallId?: string;
  durationMs?: number;
  presentation?: ToolPresentationDto;
}

/** SSE 信封身份字段（canonical；voice/camera 等非信封帧可能不携带）。 */
interface ConversationEventEnvelopeBase {
  /** Redacted runtime failure report, persisted with turn.failed. */
  diagnostic?: Record<string, unknown>;
  eventId?: string;
  sequence?: number;
  /** 前端游标锚点：SSE id（committed sequence）。 */
  sequenceNum?: number;
  occurredAt?: string;
  conversationId?: string;
  commandId?: string;
  turnId?: string;
  runId?: string;
  messageId?: string;
  schemaVersion?: number;
}

export function projectConversationEventEnvelope(
  data: Record<string, unknown>,
  rawType: string,
  sequenceNum?: number,
): AdminChatStreamEvent {
  const payload =
    data.payload &&
    typeof data.payload === 'object' &&
    !Array.isArray(data.payload)
      ? (data.payload as Record<string, unknown>)
      : {};
  const terminalMessage =
    rawType === 'turn.failed' &&
    typeof payload.errorMessage === 'string'
      ? payload.errorMessage
      : undefined;
  return {
    ...data,
    ...payload,
    ...(data.conversationId != null ? { conversationId: data.conversationId } : {}),
    type: rawType as AdminChatStreamEvent['type'],
    ...(terminalMessage ? { message: terminalMessage } : {}),
    ...(sequenceNum !== undefined ? { sequenceNum } : {}),
  } as AdminChatStreamEvent;
}

/**
 * 从错误响应体里取出结构化 `code`。
 *
 * 这是区分「可恢复」与「终态」的唯一依据：SSE 的 410 既可能是
 * `snapshot_required`（服务端要求重取快照，可恢复），也可能是
 * `conversation_frozen`（会话终态）。只看状态码会让两者不可区分，
 * 于是可恢复的情况会被误当成「会话消失」。
 *
 * 读失败（非 JSON、body 已消费、测试替身无 json()）一律返回 undefined，
 * 由调用方按原有状态码逻辑处理——不得因解析失败而改变错误分类。
 */
async function readStreamErrorCode(
  resp: { json?: () => Promise<unknown> },
): Promise<string | undefined> {
  try {
    if (typeof resp.json !== 'function') return undefined;
    const body = (await resp.json()) as { code?: unknown } | null;
    return typeof body?.code === 'string' ? body.code : undefined;
  } catch {
    return undefined;
  }
}

/** SSE 订阅会话事件流（含 subagent.spawned / subagent.completed）。
 * P0 v3: 支持 Last-Event-ID 重连、generation token、cursor 校验。
 */
export function subscribeSessionEvents(
  sessionId: string,
  onEvent: (ev: AdminChatStreamEvent) => void,
  signal?: AbortSignal,
  options?: {
    onError?: (error: Error, httpStatus?: number, code?: string) => void;
    /** SSE 响应头已通过、流可读（连接健康事实）。 */
    onOpen?: () => void;
    /** SSE 注释心跳只证明连接存活，不产生会话事件或推进游标。 */
    onHeartbeat?: () => void;
    /** 流正常结束（非 abort）；调用方决定是否重连。 */
    onClose?: () => void;
    afterSequence?: number;
    generation?: number;
  },
): void {
  const onError = options?.onError;
  const generation = options?.generation;
  const url = `/api/sessions/${encodeURIComponent(sessionId)}/events/stream`;
  const token = localStorage.getItem('pudding_token');
  const headers: Record<string, string> = {};
  if (token) headers.Authorization = `Bearer ${token}`;

  // S3（时效语义）：游标是「客户端已应用到哪」的唯一权威表述，必须显式下发（含 0）。
  // 此前只在 >0 时发送，导致「显式 0（有意全量回放）」与「无游标（客户端没有权威位置）」
  // 在协议上不可区分；而服务端现在对无游标只推实时帧（fail-safe）。
  if (options?.afterSequence != null) {
    headers['Last-Event-ID'] = String(Math.max(0, options.afterSequence));
  }

  const startedAt = performance.now();
  recordPerfEvent('chat.sse.fetchStart', { sessionId, url, afterSequence: options?.afterSequence, generation });

  fetch(url, { headers, signal })
    .then(async (resp) => {
      recordPerfEvent('chat.sse.response', {
        sessionId,
        status: resp.status,
        ok: resp.ok,
        hasBody: Boolean(resp.body),
        contentType: resp.headers.get('content-type') ?? undefined,
        elapsedMs: Math.round(performance.now() - startedAt),
      });
      if (!resp.ok || !resp.body) {
        const httpStatus = resp.status;
        const code = await readStreamErrorCode(resp);
        recordPerfEvent('chat.sse.error', { sessionId, status: httpStatus, code });
        const msg = `SSE stream failed: HTTP ${httpStatus} for session ${sessionId}`;
        onError?.(new Error(msg), httpStatus, code);
        return;
      }

      const reader = resp.body.getReader();
      options?.onOpen?.();
      const decoder = new TextDecoder();
      let buf = '';
      let chunkCount = 0;
      let eventCount = 0;
      let lastEventType = '';
      let lastEventId = '';
      let lastSequenceNum = options?.afterSequence ?? 0;

      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        chunkCount++;
        const chunkText = decoder.decode(value, { stream: true });
        buf += chunkText;
        recordPerfEvent('chat.sse.chunk', {
          sessionId,
          chunkCount,
          bytes: value.byteLength,
          chars: chunkText.length,
          bufferedChars: buf.length,
        });
        const lines = buf.split('\n');
        buf = lines.pop() || '';
        for (const line of lines) {
          if (line.startsWith(':')) {
            options?.onHeartbeat?.();
          } else if (line.startsWith('id: ')) {
            // ADR-056: SSE id field carries the committed sequence number.
            lastEventId = line.slice(4).trim();
          } else if (line.startsWith('event: ')) {
            lastEventType = line.slice(7).trim();
          } else if (line.startsWith('data: ')) {
            let data: Record<string, unknown>;
            try {
              const parsed: unknown = JSON.parse(line.slice(6));
              if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
                throw new Error('Expected a session event object');
              }
              data = parsed as Record<string, unknown>;
            } catch (error) {
              recordPerfEvent('chat.sse.parseError', {
                sessionId,
                eventType: lastEventType,
                sseId: lastEventId || undefined,
                lineChars: line.length,
                error: error instanceof Error ? error.message : String(error),
              });
              continue;
            }

            // P0: Extract sequence from SSE id (primary) or data payload (fallback)
            const seqNum = /^\d+$/.test(lastEventId) ? Number(lastEventId) : (data.sequenceNum ?? data.sequence ?? undefined);
            const seq = typeof seqNum === 'number' && Number.isFinite(seqNum) ? seqNum : undefined;

            // P0: Validate SSE id == envelope sequence (if both present)
            if (seq !== undefined && data.sequence !== undefined && String(seq) !== String(data.sequence)) {
              recordPerfEvent('chat.sse.sequenceMismatch', {
                sessionId,
                sseId: lastEventId,
                dataSequence: data.sequence,
                eventType: lastEventType,
              });
            }

            // A failed consumer must not acknowledge the frame or read past it.
            try {
              await onEvent(projectConversationEventEnvelope(data, lastEventType, seq));
            } catch (error) {
              void reader.cancel().catch(() => undefined);
              throw error;
            }
            eventCount++;
            if (seq !== undefined && seq > lastSequenceNum) {
              lastSequenceNum = seq;
            }

            recordPerfEvent('chat.sse.event', {
              sessionId,
              eventType: lastEventType,
              eventCount,
              sequenceNum: seq,
              sseId: lastEventId || undefined,
              dataChars: line.length,
            });
          }
        }
      }
      recordPerfEvent('chat.sse.complete', {
        sessionId,
        chunkCount,
        eventCount,
        lastSequenceNum,
        bufferedChars: buf.length,
        elapsedMs: Math.round(performance.now() - startedAt),
      });
      options?.onClose?.();
    })
    .catch((error) => {
      recordPerfEvent('chat.sse.error', {
        sessionId,
        error: error instanceof Error ? error.message : String(error),
        aborted: signal?.aborted === true,
        elapsedMs: Math.round(performance.now() - startedAt),
      });
      if (!signal?.aborted) {
        onError?.(error instanceof Error ? error : new Error(String(error)));
      }
    });
}

// ─── Workspace Notifications SSE ─────────────────────────────

/** 工作区通知事件（页面级，独立于会话 SSE） */
export interface WorkspaceNotification {
  type: string;           // 'notification.sub_agent_completed' 等
  sessionId: string;
  workspaceId: string;
  agentId?: string;
  sessionTitle?: string;
  data?: Record<string, unknown>;
  timestamp: string;
}

/** SSE 订阅工作区通知流 */
export function subscribeWorkspaceNotifications(
  workspaceId: string,
  onNotification: (event: WorkspaceNotification) => void,
  signal?: AbortSignal,
): void {
  const url = `/api/workspaces/${encodeURIComponent(workspaceId)}/notifications/stream`;
  const token = localStorage.getItem('pudding_token');
  const headers: Record<string, string> = {};
  if (token) headers.Authorization = `Bearer ${token}`;

  fetch(url, { headers, signal })
    .then(async (resp) => {
      if (!resp.ok || !resp.body) return;
      const reader = resp.body.getReader();
      const decoder = new TextDecoder();
      let buf = '';
      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        buf += decoder.decode(value, { stream: true });
        const lines = buf.split('\n');
        buf = lines.pop() || '';
        for (const line of lines) {
          if (line.startsWith('data: ')) {
            try {
              const data = JSON.parse(line.slice(6));
              onNotification(data as WorkspaceNotification);
            } catch { /* skip malformed */ }
          }
        }
      }
    })
    .catch(() => { /* connection closed */ });
}

// ─── Chat types ───────────────────────────────────────────────

export interface AdminChatSteeringRequest {
  messageText: string;
  agentId?: string;
  sourceQueueItemId?: string;
  priority?: number;
}

export interface AdminChatSteeringResponse {
  steeringId: string;
}

export interface MessageAddressDto {
  kind: string;
  id: string;
  workspaceId?: string;
  displayName?: string;
}

export interface WorkspaceMessageSendRequest {
  content: string;
  roomId?: string;
  conversationId?: string;
  replyToMessageId?: string;
  targetAgentIds?: string[];
  audience?: 'direct' | 'room' | 'broadcast' | string;
  visibility?: 'public' | 'private' | 'system' | string;
  intent?: string;
  priority?: number;
  metadata?: Record<string, string>;
}

export interface MessageSendResult {
  messageId: string;
  roomId?: string;
  deliveryIds: string[];
}

export interface AgentMessageQueueItem {
  deliveryId: string;
  queueKind: 'message_delivery' | 'chat_turn' | string;
  messageId: string;
  workspaceId: string;
  roomId?: string;
  from: MessageAddressDto;
  target: MessageAddressDto;
  content: string;
  audience?: string;
  visibility?: string;
  messageType?: string;
  contentType?: string;
  status: 'queued' | 'delivering' | 'retrying' | 'delivered' | 'dead_letter' | 'failed' | 'cancelled' | 'expired' | string;
  priority: number;
  attemptCount: number;
  createdAt: number;
  availableAt?: number;
  leaseUntil?: number;
  readAt?: number;
  ackAt?: number;
  claimedByExecutionId?: string;
  lastError?: string;
  // ── Phase 2 投影字段（后端 commit 22f5b0bb，契约已锁定）──
  substate?: 'fresh' | 'waiting' | 'retrying' | 'delivered' | 'dead_letter' | 'failed' | 'cancelled' | 'expired' | string;
  deferCount?: number;
  executionState?: string; // 结构化 executionState（Busy/Failed/…），从 lastErrorState 列派生
  position?: number; // 队列序（0-based，priority desc + createdAt asc）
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

export interface AgentMessageQueueSnapshot {
  workspaceId: string;
  agentId: string;
  roomId?: string;
  items: AgentMessageQueueItem[];
}

export interface TokenUsageDto {
  promptTokens?: number;
  completionTokens?: number;
  totalTokens?: number;
  contextWindowTokens?: number;
  promptCacheHitTokens?: number;
  promptCacheMissTokens?: number;
}

/**
 * 单个 Turn 的耗时明细（手写冻结契约，**没有 codegen**）。
 *
 * 真源：`Source/PuddingRuntime/Services/AgentExecution/AgentTurnTimingCollector.cs`
 * 的 `ToPayload()`，随终端 `done` 帧（前端规范化为 `turn.completed`）下发并把该帧持久化/回放。
 * 键名逐字对齐后端；**全部是毫秒数**。
 *
 * 三态纪律：**没观测到的字段是 `null`（或整键缺席），不是 0**。
 * 渲染层必须把它显示成「未采集」，只有真实采到的 0 才渲染 `0 ms`。
 */
export interface TurnTimings {
  /** Turn 提交的墙钟时刻（UTC）：只用于跨进程对表，不是时长。 */
  turnStartedAtUtc?: string | null;
  /** 进入 loop 前加载/持久化会话历史的耗时。 */
  historyLoadMs?: number | null;
  /** Agent 上下文管线装配耗时（静态/工具/技能/记忆各层）。 */
  contextAssembleMs?: number | null;
  /** 上下文管线**逐阶段**耗时（阶段名 → 毫秒）。 */
  contextStagesMs?: Record<string, number> | null;
  /** 解析生效 LLM 配置的耗时。 */
  llmConfigResolveMs?: number | null;
  /** 构建发给 provider 的工具规格耗时。 */
  toolBuildMs?: number | null;
  /** 首个上下文帧就绪、可开始流式输出的时刻（相对提交）。 */
  contextReadyMs?: number | null;
  /** 首个 provider 调用交到 LLM 调用层的时刻（相对提交）。 */
  modelDispatchMs?: number | null;
  /** provider 侧：HTTP 发出 → 收到响应头的耗时。 */
  providerHeadersMs?: number | null;
  /** Provider TTFT：HTTP 发出 → 首个非空模型增量（推理/内容/工具）。 */
  providerTtftMs?: number | null;
  /** `providerTtftMs` 的计时基准：provider 派发时钟 / 本地调用时钟 / 不可用。 */
  providerTtftSource?: 'provider_dispatch' | 'local_model_call' | 'unavailable';
  /** provider 相对时刻：首个推理增量。 */
  providerFirstReasoningMs?: number | null;
  /** provider 相对时刻：首个正文增量。 */
  providerFirstContentMs?: number | null;
  /** provider 相对时刻：首个工具调用增量。 */
  providerFirstToolDeltaMs?: number | null;
  /** 端到端（相对提交）：首个助手正文帧发出的时刻。 */
  firstContentFrameMs?: number | null;
  /** provider 流内总耗时（所有轮次）。 */
  modelMs?: number | null;
  /** 工具执行总耗时（所有调用）。 */
  toolMs?: number | null;
  /** 本 Turn 的 provider 流调用次数。 */
  modelCalls?: number | null;
  /** 本 Turn 的工具调用次数。 */
  toolCalls?: number | null;
  /**
   * 同步（硬保护）压缩累计耗时；**未观察到为 null**（不用 0 掩盖）。
   * 压缩是串行阶段、能解释「受理→首增量」，但不是主模型耗时（不计入 `modelMs`）。
   */
  compactionMs?: number | null;
  /** 本 Turn 内 warm-prefix 压缩尝试次数（含延期、失败与无收益）。 */
  compactionAttempts?: number | null;
  /** 被移出发送关键路径的软维护次数（延期，不是失败，也不是「已压缩」）。 */
  deferredSoftCompactions?: number | null;
  /** 真正替换会话历史（applied）的同步压缩次数。 */
  appliedCompactions?: number | null;
  /**
   * **本次请求副本**被出站硬预算裁剪的消息条数 / 轮数（F4/F5 接缝）。
   * 它与压缩不同：完整会话记录仍然保留，只影响这一次出站副本；
   * 采到 0 表示确实没有裁剪（不许折叠成「未采集」）。
   */
  requestTrimmedMessages?: number | null;
  requestTrimmedRounds?: number | null;
  /** 首次裁剪发生的时刻（相对提交）；从未裁剪为 null。 */
  firstRequestTrimMs?: number | null;
  /** Turn 进入终态的时刻（相对提交）。 */
  completedMs?: number | null;
}

export type ContextHealthState = 'Healthy' | 'Warning' | 'Unhealthy' | 'Critical' | 'Blocking';
export type ContextCompactionLevel = 'Micro' | 'SessionMemory' | 'Full';
export type ContextCompactionMode = 'Manual' | 'Auto';

export interface ContextHealthSnapshot {
  sessionId: string;
  usedTokens: number;
  contextWindowTokens: number;
  effectiveWindowTokens: number;
  remainingTokens: number;
  usageRatio: number;
  state: ContextHealthState;
  shouldSuggestCompact: boolean;
  shouldAutoCompact: boolean;
  shouldBlockSend: boolean;
  /** 请求组装时的分层归因（上下文用量进度条分色段用）。
   *  五个桶互斥且穷尽，合计 = messageTokens；旧后端不返回时为 undefined。 */
  messageTokens?: number;
  toolDefinitionTokens?: number;
  systemMessageTokens?: number;
  historyMessageTokens?: number;
  systemPromptTokens?: number;
  compactionSummaryTokens?: number;
  conversationTokens?: number;
  toolResultTokens?: number;
  reasoningTokens?: number;
  messageCount?: number;
  toolCount?: number;
  providerPromptTokens?: number;
  providerCompletionTokens?: number;
  providerTotalTokens?: number;
  /** 用量来源（provider_usage / provider_usage_db / active_session_messages …）。
   *  与 usageConfidence 一起决定这个百分比可不可信：DB 回退用 TotalTokens（含
   *  completion），本地估算走字典，都可能明显偏离 Provider 报数。 */
  usageSource?: string;
  /** provider_reported = 可直接采信；estimated = 估算值。 */
  usageConfidence?: string;
  /**
   * F1：**上一次主请求**的 Provider 实测输入（prompt tokens，只取主调用槽位）。
   * 与 `usedTokens` 是**两个口径**：后者可能是「当前已准备好、尚未发出」请求的预算估算。
   * 两者必须并排展示、各自标注来源，不得互相覆盖（诊断 2026-10-07 §4.1 的跳变）。
   * 未采集 ⇒ undefined/null（按「未采集」处理，不用 0 冒充）。
   */
  lastMeasuredPromptTokens?: number | null;
  /** 上述实测所对应请求的原始（校准前）估算，用于解释校准系数。 */
  lastMeasuredRawEstimatedTokens?: number | null;
  /** 上述实测所属调用的身份（与日志/事件对表用）。 */
  lastMeasuredInvocationId?: string | null;
  /** 上述实测的记录时刻（ISO-8601）。 */
  lastMeasuredAtUtc?: string | null;
  usageRecordedAtUtc?: string | null;
  /** Provider 输入 token 上限；undefined = 未配置/未知（该约束不参与取小）。 */
  providerInputLimitTokens?: number | null;
  /** 容量侧给出的**实际请求输出预算**；null = 容量没给（门禁用内置回退值，见 effectiveWindowSource 的 fallback_output_reserve）。 */
  requestedOutputBudgetTokens?: number | null;
  /** 参与门禁计算的安全余量（与出站硬预算同一冻结参数）。 */
  safetyBufferTokens?: number | null;
  /**
   * 有效输入上限（effectiveWindowTokens）**为什么**比 contextWindowTokens 小。
   * 取值：output_reserve / provider_input_limit / safety_margin /
   * output_reserve_and_safety_margin / fallback_output_reserve / model_window / unknown。
   * UI 据此为「不可用于输入」的那段命名，**不得**用窗口差值反推「预留输出」。
   */
  effectiveWindowSource?: string;
  /**
   * 面板显示的**唯一**口径（后端 `ContextHealthSnapshot.Display` 投影，用户裁定 2026-10-24）。
   *
   * 主指标 = `usedTokens ÷ effectiveWindowTokens`，与压缩门禁**同一分子、同一分母**；
   * `measuredPercent` 只是次级参考（评估真实节省），不参与门禁。
   * 前端**不得**再用其它字段自行做除法——两套除法正是「面板显示 20% 而已在压缩」的来源。
   * 缺失 = 后端尚未提供（老版本），此时前端才回退到本地算式。
   */
  display?: ContextUsageDisplay | null;
}

/** 上下文用量的一层构成（键与图例一一对应，段宽 = percent）。 */
export interface ContextUsageSegment {
  key:
    | 'systemPrompt'
    | 'toolDefinitions'
    | 'compactionSummary'
    | 'conversation'
    | 'reasoning'
    | 'toolResults';
  tokens: number;
  percent: number;
}

export interface ContextUsageDisplay {
  /** 主指标分子（= usedTokens，与压缩判定同一分子）。 */
  numeratorTokens: number;
  /** 主指标分母（= effectiveWindowTokens，与压缩判定同一分母）。 */
  denominatorTokens: number;
  /** 主指标百分比（0–100，已截断）。 */
  percent: number;
  /** 与主指标同分母的可用余量（100 − percent）。 */
  remainingPercent: number;
  inputUnavailableTokens: number;
  /** 不可用于输入的部分占**模型窗口**的百分比（与主指标不同分母，不可相加）。 */
  inputUnavailablePercent: number;
  measuredNumeratorTokens?: number | null;
  measuredPercent?: number | null;
  segments: ContextUsageSegment[];
}

export interface CompactSessionRequest {
  workspaceId?: string;
  agentId?: string;
  level?: ContextCompactionLevel;
  reason?: string;
  compactionId?: string;
}

export interface ContextCompactionResult {
  outcome?: string;
  sessionId: string;
  summaryMessageId: string;
  mode: ContextCompactionMode;
  level: ContextCompactionLevel;
  beforeTokens: number;
  afterTokens: number;
  compactedMessageCount: number;
  summaryPreview: string;
  summaryMarkdown?: string;
  diagnostics?: ContextCompactionDiagnostics;
}

export interface ContextCompactionDiagnostics {
  compactionId: string;
  previousSessionId: string;
  newSessionId?: string | null;
  newSessionTitle?: string | null;
  previousLastMessageId?: string | null;
  previousLastMessageSequence?: number | null;
  activeMessageCountBefore: number;
  compactedMessageCount: number;
  keptRecentMessageCount: number;
  beforeTokens: number;
  afterTokens: number;
  summaryMessageId: string;
  summaryCharacterCount: number;
  summaryEstimatedTokens: number;
  summaryGenerator?: string;
  completedAtUtc: string;
  durationMs: number;
}

/// 压缩会话的完整响应，包含压缩结果和可选的新会话。
export interface CompactSessionResponse {
  compactionId: string;
  compaction: ContextCompactionResult;
  newSessionId: string;
  newSessionTitle: string | null;
}

/** 单轮工具调用步骤摘要（对应后端 TurnStepDto）。 */
export interface TurnStep {
  round: number;
  /** CONTINUE / DONE / WAIT / FAILED / CANCELLED */
  status: string;
  messageSummary?: string;
  toolName?: string;
  toolArgs?: string;
  toolSuccess?: boolean;
  toolError?: string;
  durationMs?: number;
}

export interface ConversationRecipientRequest {
  type: 'agent';
  agentIds: string[];
}

export type ConversationContentPart =
  | { type: 'text'; text: string }
  | { type: 'image'; artifactId: string; detail?: 'original' | 'low' | 'high' | 'auto' };

/** ADR-077：服务端 authoritative 内容部件安全摘要（回放用，不含字节/路径）。 */
export interface ConversationContentPartView {
  type: string;
  artifactId?: string | null;
  detail?: string | null;
}

export interface SubmitConversationTurnRequest {
  clientRequestId: string;
  clientMessageId: string;
  recipients: ConversationRecipientRequest;
  content: ConversationContentPart[];
  metadata?: Record<string, string>;
}

export interface ConversationAcceptanceResult {
  conversationId: string;
  messageId: string;
  turnIds: string[];
  commandIds: string[];
  acceptedSequence: number;
}

export interface VisionArtifactUploadResponse {
  artifactId: string;
  mimeType: string;
  width?: number;
  height?: number;
  capturedAt: number;
}

export type AdminChatStreamEvent = ConversationEventEnvelopeBase &
  (
  | {
      type: 'metadata';
      messageId: string;
      sessionId: string;
      routeDecisionId?: string;
      source_type?: string;
      source_id?: string;
      source_name?: string;
      agent_id?: string;
      audience?: 'agent' | 'all';
      target_agent_ids?: string;
      avatar_url?: string;
      fanout_index?: string;
      fanout_count?: string;
      inputMode?: string;
      cameraSessionId?: string;
      visionArtifactId?: string;
      visualProvider?: string;
      visualModel?: string;
      omniSessionId?: string;
      omniProvider?: string;
      omniModel?: string;
    }
  // ── canonical 事件名（ConversationEventTypes；TR-01 硬切后唯一消费名）──
  | { type: 'message.content.appended'; delta: string }
  | { type: 'message.thinking_summary.appended'; delta: string }
  | { type: 'message.completed'; reply?: string; [key: string]: unknown }
  | { type: 'message.failed'; message?: string; errorMessage?: string; errorCode?: string; [key: string]: unknown }
  | { type: 'voice_capture_status'; messageId?: string; sessionId?: string; voiceSessionId?: string; status: string; text?: string; transcript?: string; error?: string; [key: string]: unknown }
  | { type: 'voice_playback_status'; messageId?: string; sessionId?: string; voiceSessionId?: string; status: string; audioBase64?: string; sampleRate?: number; error?: string; [key: string]: unknown }
  | { type: 'camera_capture_status'; sessionId?: string; status: string; artifactId?: string; error?: string; [key: string]: unknown }
  | { type: 'visual_reasoning_status'; sessionId?: string; status: string; artifactId?: string; error?: string; [key: string]: unknown }
  | { type: 'tool.call.requested'; name: string; arguments: string; toolCallId: string; parentToolCallId?: string; presentation?: ToolPresentationDto }
  | { type: 'tool.call.completed'; name: string; exitCode: number; output: string; error?: string; toolCallId: string; parentToolCallId?: string; durationMs?: number; presentation?: ToolPresentationDto }
  | { type: 'tool.call.failed'; name: string; exitCode?: number; output?: string; error?: string; toolCallId: string; parentToolCallId?: string; durationMs?: number; presentation?: ToolPresentationDto }
  | { type: 'step'; status?: string; message?: string; [key: string]: unknown }
  | { type: 'usage.recorded'; usage: TokenUsageDto; [key: string]: unknown }
  | { type: 'context.health'; state?: ContextHealthState; usedTokens?: number; effectiveWindowTokens?: number; usageRatio?: number; [key: string]: unknown }
  | { type: 'context.compaction.started'; compactionId?: string; sessionId?: string; mode?: ContextCompactionMode; level?: ContextCompactionLevel; reason?: string; [key: string]: unknown }
  | { type: 'context.compaction.completed'; compactionId?: string; sessionId?: string; sourceSessionId?: string; newSessionId?: string; newSessionTitle?: string; compaction?: ContextCompactionResult; [key: string]: unknown }
  | { type: 'context.compaction.failed'; compactionId?: string; sessionId?: string; error?: string; errorType?: string; [key: string]: unknown }
  | { type: 'context.compaction.skipped'; compactionId?: string; sessionId?: string; reason?: string; [key: string]: unknown }
  | { type: 'turn.accepted'; turnId?: string; userMessageId?: string; assistantMessageId?: string; [key: string]: unknown }
  | { type: 'message.created'; role?: string; notification?: boolean; content?: string; messageId?: string }
  | { type: 'turn.started'; [key: string]: unknown }
  | { type: 'turn.waiting_for_tool'; [key: string]: unknown }
  | { type: 'turn.completed'; reply?: string; usage?: TokenUsageDto; traceId?: string; sessionId?: string; [key: string]: unknown }
  | { type: 'turn.failed'; message?: string; errorMessage?: string; errorCode?: string; [key: string]: unknown }
  | { type: 'turn.cancelled'; message?: string }
  | { type: 'subconscious_step'; status: 'loading' | 'thinking' | 'done'; message: string; [key: string]: unknown }
  // T-102: 子代理事件（ADR-016）
  | { type: 'subagent.spawned'; sub_agent_id: string; template?: string; model?: string; task?: string; [key: string]: unknown }
  | { type: 'subagent.delta'; sub_agent_id?: string; delta?: string; data?: string; [key: string]: unknown }
  | { type: 'subagent.thinking'; sub_agent_id?: string; delta?: string; [key: string]: unknown }
  | { type: 'subagent.tool_call'; sub_agent_id?: string; name?: string; arguments?: string; [key: string]: unknown }
  | { type: 'subagent.tool_result'; sub_agent_id?: string; name?: string; exitCode?: number; output?: string; error?: string; [key: string]: unknown }
    | { type: 'subagent.completed'; sub_agent_id: string; success?: boolean; reply?: string; error?: string; result_summary?: string; [key: string]: unknown }
  // P0#1: 工具审批事件（后端原始类型原样透传）
  | { type: 'approval.requested'; approvalId?: string; toolName?: string; tool_name?: string; riskLevel?: string; description?: string; arguments?: Record<string, unknown>; requestedAt?: string; expiresAt?: string; [key: string]: unknown }
  | { type: 'approval.resolved'; approvalId?: string; status?: string; decision?: 'allow_once' | 'always_allow' | 'deny'; reason?: string; [key: string]: unknown }
  // P1#5: Plan 模式事件（EditablePlanCard）。payload 经 projectConversationEventEnvelope 展开
  | { type: 'plan.proposal'; planId?: string; summary?: string; steps?: Array<{ id?: string; title?: string; description?: string; [key: string]: unknown }>; requestedAt?: string; [key: string]: unknown }
  | { type: 'plan.finalized'; planId?: string; decision?: 'approve_and_build' | 'manual' | 'keep_planning'; steps?: Array<{ id?: string; title?: string; description?: string; [key: string]: unknown }>; decidedBy?: string; decidedAt?: string; [key: string]: unknown }
    // T-102: 会话关闭事件（ADR-016）
  | { type: 'session.closed'; sessionId: string }
  );

// ─── Chat API ─────────────────────────────────────────────────

export async function sendWorkspaceMessage(
  workspaceId: string,
  req: WorkspaceMessageSendRequest,
): Promise<MessageSendResult> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/messages`, {
    method: 'POST',
    data: req,
  });
}

export async function getAgentMessageQueue(
  workspaceId: string,
  agentId: string,
  params?: {
    roomId?: string;
    limit?: number;
    includeTerminal?: boolean;
    includeSystem?: boolean;
  },
): Promise<AgentMessageQueueSnapshot> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/message-queue`,
    {
      method: 'GET',
      params,
    },
  );
}

/** Canonical Conversation command endpoint. HTTP 202 means accepted, never completed. */
export async function submitConversationTurn(
  workspaceId: string,
  conversationId: string,
  req: SubmitConversationTurnRequest,
  signal?: AbortSignal,
): Promise<ConversationAcceptanceResult> {
  return request(
    `/api/v1/conversations/${encodeURIComponent(conversationId)}/turns`,
    {
      method: 'POST',
      data: req,
      headers: { 'X-Workspace-Id': workspaceId },
      signal,
    },
  );
}

export interface ExecuteSystemCommandRequest {
  agentId: string;
  clientRequestId: string;
  clientMessageId: string;
  responseMessageId: string;
  commandText: string;
}

export interface SystemCommandResult {
  conversationId: string;
  clientMessageId: string;
  responseMessageId: string;
  command: string;
  message: string;
  runtimeMode: string;
}

/** Executes a system-owned command without creating an Agent turn. */
export async function executeConversationSystemCommand(
  workspaceId: string,
  conversationId: string,
  req: ExecuteSystemCommandRequest,
): Promise<SystemCommandResult> {
  return request(
    `/api/v1/conversations/${encodeURIComponent(conversationId)}/system-commands`,
    {
      method: 'POST',
      data: req,
      headers: { 'X-Workspace-Id': workspaceId },
    },
  );
}

// ── ADR-074 Goal 持久控制面（G1：持久 Goal + 多端命令，不自动续行）──────

export interface GoalSnapshot {
  goalRunId: string;
  conversationId: string;
  agentInstanceId: string;
  objective: string;
  objectiveVersion: number;
  phase:
    | 'active'
    | 'paused'
    | 'blocked'
    | 'budget_exhausted'
    | 'completed'
    | 'cancelled'
    | 'failed';
  blockedCode?: string | null;
  statusReason?: string | null;
  maxIterations: number;
  iterationsStarted: number;
  iterationsSettled: number;
  activationEpoch: number;
  aggregateVersion: number;
  lastNextAction?: string | null;
  createdAtUtc: string;
  updatedAtUtc: string;
  terminalAtUtc?: string | null;
}

export interface GoalCommandResponse {
  success: boolean;
  errorCode?: string | null;
  message: string;
  goal?: GoalSnapshot | null;
}

export type GoalAction =
  | 'status'
  | 'set'
  | 'edit'
  | 'replace'
  | 'pause'
  | 'resume'
  | 'cancel'
  | 'clear'
  | 'extend';

/** Goal 步骤进度汇总（W2 冻结契约，只读消费）。 */
export interface GoalStepProgress {
  stepsTotal: number;
  stepsPassed: number;
  stepsFailed: number;
  stepsInProgress: number;
  currentStepId?: string | null;
}

/** Goal 计划中的单个步骤。 */
export interface GoalStepItem {
  nodeId: string;
  sequenceNo: number;
  kind: string;
  title: string;
  status: string;
  startedAtUtc?: string | null;
  completedAtUtc?: string | null;
  blockerCode?: string | null;
  evidenceRefs: string[];
}

/** 目标级校验结果（非逐步校验）。 */
export interface GoalCheckItem {
  checkId: string;
  criterionId: string;
  status: string;
  exitCode?: number | null;
  summary?: string | null;
  evidenceRefs: string[];
}

/** GET /api/v1/goals/{goalId}/steps 的响应快照。 */
export interface GoalStepsSnapshot {
  goalRunId: string;
  phase: string;
  planVersion: number;
  hasPlan: boolean;
  progress: GoalStepProgress;
  steps: GoalStepItem[];
  checks: GoalCheckItem[];
}

/** Goal 拆解 TODO 单项（与 todo_read 工具同一视图，只读消费；TD-2）。 */
export interface GoalTodoItem {
  slug: string;
  title: string;
  /** pending | in_progress | completed | blocked（未知值中性降级）。 */
  status: string;
  note?: string | null;
  evidenceRef?: string | null;
  blockedReason?: string | null;
  orderIndex: number;
  startedAtUtc?: string | null;
  completedAtUtc?: string | null;
}

/** 拆解进度汇总（Agent 自述，不代表目标达成；与验收进度分列，设计 §6.3）。 */
export interface GoalTodoSummary {
  total: number;
  pending: number;
  inProgress: number;
  completed: number;
  blocked: number;
  currentSlug?: string | null;
  blockedSlugs: string[];
}

/** GET /api/v1/goals/{goalId}/todo 的响应快照。found=false = Agent 尚未写拆解（非错误）。 */
export interface GoalTodoSnapshot {
  goalRunId: string;
  found: boolean;
  listId?: string | null;
  title?: string | null;
  revision: number;
  items: GoalTodoItem[];
  summary?: GoalTodoSummary | null;
}

/** 读取会话当前 Goal（优先活动 Goal，无则返回最近终态 Goal 供回执展示）。 */
export async function getConversationGoal(
  workspaceId: string,
  conversationId: string,
): Promise<{ goal: GoalSnapshot | null }> {
  return request(
    `/api/v1/conversations/${encodeURIComponent(conversationId)}/goal`,
    {
      method: 'GET',
      headers: { 'X-Workspace-Id': workspaceId },
    },
  );
}

/** 结构化 Goal 命令（与 /goal slash 文本共用同一服务端语义与幂等键）。 */
export async function executeGoalCommand(
  workspaceId: string,
  conversationId: string,
  req: {
    agentId: string;
    clientRequestId: string;
    action: GoalAction;
    objective?: string;
    rounds?: number;
    reason?: string;
    expectedVersion?: number;
  },
): Promise<GoalCommandResponse> {
  return request(
    `/api/v1/conversations/${encodeURIComponent(conversationId)}/goals/commands`,
    {
      method: 'POST',
      data: req,
      headers: { 'X-Workspace-Id': workspaceId },
    },
  );
}

/** 读取 Goal 计划步骤（只读端点，不需要 X-Workspace-Id；404 = goal_not_found 或端点未部署）。 */
export async function getGoalSteps(goalId: string): Promise<GoalStepsSnapshot> {
  return request(`/api/v1/goals/${encodeURIComponent(goalId)}/steps`, {
    method: 'GET',
    skipErrorHandler: true,
  });
}

/** 读取 Goal 归属 Agent 的拆解 TODO（只读；归属 Agent 由服务端从 goal 解析，不传 agent）。 */
export async function getGoalTodo(goalId: string): Promise<GoalTodoSnapshot> {
  return request(`/api/v1/goals/${encodeURIComponent(goalId)}/todo`, {
    method: 'GET',
    skipErrorHandler: true,
  });
}

export async function awaitConversationTurn(
  conversationId: string,
  turnId: string,
  afterSequence: number,
  timeoutMs = 120_000,
): Promise<{ reply: string }> {
  const controller = new AbortController();
  let accumulatedReply = '';

  return new Promise((resolve, reject) => {
    const finish = (action: () => void) => {
      window.clearTimeout(timeout);
      controller.abort();
      action();
    };
    const timeout = window.setTimeout(
      () => finish(() => reject(new Error('等待智能体回复超时'))),
      timeoutMs,
    );

    subscribeSessionEvents(
      conversationId,
      (event) => {
        const eventTurnId = 'turnId' in event ? event.turnId : undefined;
        if (eventTurnId && eventTurnId !== turnId) return;

                if (event.type === 'message.content.appended') {
          accumulatedReply += event.delta;
          return;
        }
        if (event.type === 'turn.completed') {
          finish(() => resolve({
            reply: event.reply?.trim() || accumulatedReply.trim(),
          }));
          return;
        }
        if (event.type === 'turn.failed') {
          finish(() => reject(new Error(event.message || '智能体执行失败')));
          return;
        }
        if (event.type === 'turn.cancelled') {
          finish(() => reject(new Error(event.message || '智能体执行已取消')));
        }
      },
      controller.signal,
      {
        afterSequence,
        onError: (error) => finish(() => reject(error)),
      },
    );
  });
}

export interface CancelConversationTurnResult {
  conversationId: string;
  turnId: string;
  status: string;
}

/**
 * ADR-059：请求协作式取消正在运行的 canonical Turn。
 * 服务端在下一个执行边界消费 CancelRequested 控制命令；返回 200 仅代表
 * “取消已受理”，实际中断由 turn.cancelled 事件投影确认。Turn 不存在或
 * 已结束时返回 400，由调用方按竞态处理。
 */
export async function cancelConversationTurn(
  workspaceId: string,
  conversationId: string,
  turnId: string,
): Promise<CancelConversationTurnResult> {
  return request(
    `/api/v1/conversations/${encodeURIComponent(conversationId)}/turns/${encodeURIComponent(turnId)}/cancel`,
    {
      method: 'POST',
      headers: { 'X-Workspace-Id': workspaceId },
    },
  );
}

export async function createChatSteeringMessage(
  workspaceId: string,
  conversationId: string,
  turnId: string,
  req: AdminChatSteeringRequest,
): Promise<AdminChatSteeringResponse> {
  return request(
    `/api/v1/conversations/${encodeURIComponent(conversationId)}/turns/${encodeURIComponent(turnId)}/steering`,
    {
      method: 'POST',
      data: {
        text: req.messageText,
        priority: req.priority,
        agentId: req.agentId,
        sourceQueueItemId: req.sourceQueueItemId,
      },
      headers: { 'X-Workspace-Id': workspaceId },
    },
  );
}

export async function uploadVisionArtifact(
  workspaceId: string,
  file: Blob,
  metadata?: { width?: number; height?: number; capturedAt?: number },
  signal?: AbortSignal,
): Promise<VisionArtifactUploadResponse> {
  const form = new FormData();
  form.append('file', file, 'camera-frame.jpg');
  if (metadata?.width != null) form.append('width', String(metadata.width));
  if (metadata?.height != null) form.append('height', String(metadata.height));
  if (metadata?.capturedAt != null) form.append('capturedAt', String(metadata.capturedAt));

  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/vision-artifacts`, {
    method: 'POST',
    data: form,
    signal,
  });
}

export interface CliSessionUsage {
  driver: string;
  modelId?: string | null;
  recordedAt: string;
  inputTokens?: number | null;
  outputTokens?: number | null;
  cacheReadTokens?: number | null;
  cacheHitRatio?: number | null;
  contextUsedTokens?: number | null;
  contextWindowTokens?: number | null;
  contextSource?: 'cli' | 'request' | 'text' | null;
  windowEstimated: boolean;
}

export async function getCliSessionUsage(workspaceId: string, sessionId: string): Promise<CliSessionUsage | null> {
  const result = await request<{ usage?: CliSessionUsage | null }>(
    `/api/sessions/${encodeURIComponent(sessionId)}/cli-usage`,
    { method: 'GET', params: { workspaceId }, skipErrorHandler: true },
  );
  return result.usage ?? null;
}

export async function getContextHealth(sessionId: string): Promise<ContextHealthSnapshot> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/context-health`, {
    method: 'GET',
    // 409 `context_window_unresolved` 是**已知的暂时不可用**（早期会话未绑定 Agent 实例），
    // 不是故障：全局 request 错误处理若照常弹 toast，会在每次打开这类会话时产生错误噪音。
    // 调用方（IntentConsole）已经按服务态纪律把它降级为 unknown/未配置，这里只关掉全局 toast。
    skipErrorHandler: true,
  });
}

export interface CacheDiagnosticsReport {
  sessionId: string;
  analyzedEventCount: number;
  distinctPrefixHashCount: number;
  status: string;
  averageCacheHitRate?: number | null;
  cacheHitTokens: number;
  cacheMissTokens: number;
  cacheEligibleTokens: number;
  firstChurnAtUtc?: string | null;
  firstChurnReason?: string | null;
  firstChurnSource?: string | null;
}

export async function getCacheDiagnostics(
  sessionId: string,
  limit = 50,
): Promise<CacheDiagnosticsReport> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/cache-diagnostics`, {
    method: 'GET',
    params: { limit },
  });
}

/** 潜意识运行时快照（`GET /api/debug/subconscious/debug`，SubconsciousDebugApiController）。
 *  `state` 的已知取值只有 `running` / `paused`（后端 `SubconsciousRuntimeStates`）；
 *  该端点受 `Subconscious:DebugApiEnabled` 门控，**关闭时返回 404**（≠「未启用潜意识」）。 */
export interface SubconsciousRuntimeControlSnapshotDto {
  state: string;
  isPaused?: boolean;
  lastCommand?: string | null;
  reason?: string | null;
  requestedBy?: string | null;
  updatedAtUtc?: string;
}

export async function getSubconsciousDebugState(): Promise<SubconsciousRuntimeControlSnapshotDto> {
  return request('/api/debug/subconscious/debug', { method: 'GET' });
}

export async function compactSession(
  sessionId: string,
  req: CompactSessionRequest,
): Promise<CompactSessionResponse> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/compact`, {
    method: 'POST',
    data: req,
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

// ─── Memory Library Admin API (ADR-030) ──────────────────────────

export async function listAgentMemoryLibraries(workspaceId: string, agentId: string): Promise<
  { libraryId: string; workspaceId: string; agentId?: string; name: string; description?: string; createdAt: number; updatedAt: number }[]
> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/libraries`);
}

export async function ensureAgentDefaultMemoryLibrary(workspaceId: string, agentId: string): Promise<
  { libraryId: string; workspaceId: string; agentId?: string; name: string; description?: string; createdAt: number; updatedAt: number }
> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/libraries/default`, {
    method: 'POST',
  });
}

export async function getAgentMemoryLibraryTree(
  workspaceId: string,
  agentId: string,
  libraryId: string,
): Promise<
  { id: string; parentId: string | null; type: string; title: string; summary?: string; status: string; bookId?: string; children: any[] }[]
> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/libraries/${encodeURIComponent(libraryId)}/tree`);
}

export async function getAgentMemoryBookPage(
  workspaceId: string,
  agentId: string,
  bookId: string,
): Promise<{
  workspaceId: string;
  libraryId: string;
  bookId: string;
  title: string;
  summary?: string;
  status: string;
  chapters: { chapterId: string; bookId: string; title: string; content: string; contentType: string; importance: number; createdAt: number; updatedAt: number }[];
}> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/books/${encodeURIComponent(bookId)}`);
}

export async function searchAgentMemoryLibrary(
  workspaceId: string,
  agentId: string,
  query: string,
  topK = 20,
): Promise<
  { bookId: string; chapterId: string; bookTitle: string; snippet: string; score: number }[]
> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/search`, {
    params: { query, topK },
  });
}

// ─── Memory Library Write API ──────────────────────────────────

export async function createAgentMemoryTreeNode(workspaceId: string, agentId: string, req: {
  libraryId: string;
  parentNodeId?: string;
  name: string;
  summary?: string;
  nodeType: string;
}): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/tree-nodes`, {
    method: 'POST',
    data: { ...req, workspaceId },
  });
}

export async function createAgentMemoryBook(workspaceId: string, agentId: string, req: {
  libraryId: string;
  nodeId?: string;
  title: string;
  summary?: string;
}): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/books`, {
    method: 'POST',
    data: { ...req, workspaceId },
  });
}

export async function updateAgentMemoryBook(
  workspaceId: string,
  agentId: string,
  bookId: string,
  req: { title: string; summary?: string },
): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/books/${encodeURIComponent(bookId)}`, {
    method: 'PUT', data: req,
  });
}

export async function createAgentMemoryChapter(workspaceId: string, agentId: string, req: {
  bookId: string;
  title: string;
  content: string;
  importance: number;
}): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/chapters`, {
    method: 'POST', data: req,
  });
}

export async function updateAgentMemoryChapter(
  workspaceId: string,
  agentId: string,
  chapterId: string,
  req: { title: string; content: string; importance: number },
): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/chapters/${encodeURIComponent(chapterId)}`, {
    method: 'PUT', data: req,
  });
}

export async function archiveAgentMemoryBook(workspaceId: string, agentId: string, bookId: string): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/books/${encodeURIComponent(bookId)}/archive`, {
    method: 'POST',
  });
}

export async function archiveAgentMemoryChapter(workspaceId: string, agentId: string, chapterId: string): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/chapters/${encodeURIComponent(chapterId)}/archive`, {
    method: 'POST',
  });
}

// ─── Memory Library Sources & Pointers ──────────────────────────

export async function listAgentMemorySources(
  workspaceId: string,
  agentId: string,
  ownerType: string,
  ownerId: string,
): Promise<{ sourceReferenceId: string; ownerType: string; ownerId: string; targetType: string; targetId: string; targetRange?: string; label?: string; createdAt: number }[]> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/sources`, {
    params: { ownerType, ownerId },
  });
}

export async function listAgentMemoryPointers(
  workspaceId: string,
  agentId: string,
  sourceType: string,
  sourceId: string,
): Promise<{
  outgoing: { pointerId: string; targetType: string; targetId: string; targetLabel?: string; description?: string }[];
  backlinks: { pointerId: string; targetType: string; targetId: string; targetLabel?: string; description?: string }[];
}> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/pointers`, {
    params: { sourceType, sourceId },
  });
}

// ─── Tool Approval Governance ───────────────────────────────────

// 来源枚举必须与后端 ToolApprovalAllowlistRuleSource 保持同步：
// BuiltIn=0 / AuditAgent=1 / Human=2 / **Classifier=3**（后端 34e41dfb 追加）。
// 漏掉 classifier 会让「分类器落的规则」在管理端丢失来源标识（无标签文案/无配色/无法筛选）。
export type ToolApprovalAllowlistSource = 'built_in' | 'audit_agent' | 'human' | 'classifier';
export type ToolApprovalAllowlistStatus = 'enabled' | 'disabled';

export interface ToolApprovalAllowlistRuleDto {
  ruleId: string;
  workspaceId?: string;
  toolId: string;
  command?: string;
  argumentsJson?: string;
  source: ToolApprovalAllowlistSource;
  status: ToolApprovalAllowlistStatus;
  approvedByAgentInstanceId?: string;
  approvedByUserId?: string;
  approvalTicketId?: string;
  reason?: string;
  createdAtUtc: string;
  updatedAtUtc?: string;
  disabledAtUtc?: string;
  hitCount: number;
  lastHitAtUtc?: string;
}

export interface ToolApprovalAllowlistRuleMutation {
  workspaceId?: string;
  toolId: string;
  command?: string;
  argumentsJson?: string;
  source: ToolApprovalAllowlistSource;
  status: ToolApprovalAllowlistStatus;
  approvedByAgentInstanceId?: string;
  approvedByUserId?: string;
  approvalTicketId?: string;
  reason?: string;
}

export interface ToolApprovalAuditEventDto {
  eventId: string;
  eventType: string;
  workspaceId?: string;
  sessionId?: string;
  agentInstanceId?: string;
  userId?: string;
  toolId?: string;
  command?: string;
  argumentsJson?: string;
  originalCommand?: string;
  originalArgumentsJson?: string;
  ticketId?: string;
  allowlistRuleId?: string;
  allowlistRuleCommand?: string;
  allowlistRuleArgumentsJson?: string;
  allowlistRuleHitCount?: number;
  decision?: string;
  source?: ToolApprovalAllowlistSource;
  reviewerModel?: string;
  reason?: string;
  createdAtUtc: string;
}

export interface ToolApprovalStatsDto {
  ticketSubmittedCount: number;
  ticketApprovedCount: number;
  ticketDeniedCount: number;
  ticketNeedHumanCount: number;
  ticketMatchedCount?: number;
  ticketConsumedCount?: number;
  ticketMismatchCount?: number;
  implicitApprovedCount?: number;
  implicitDeniedCount?: number;
  allowlistHitCount: number;
  allowlistRuleCount: number;
  enabledAllowlistRuleCount: number;
  builtInAllowlistRuleCount: number;
  dynamicAllowlistRuleCount: number;
}

export async function listToolApprovalAllowlist(params?: {
  workspaceId?: string;
  toolId?: string;
  status?: ToolApprovalAllowlistStatus;
}): Promise<{ items: ToolApprovalAllowlistRuleDto[] }> {
  return request('/api/tool-approval/allowlist', { method: 'GET', params });
}

export async function createToolApprovalAllowlistRule(
  req: ToolApprovalAllowlistRuleMutation,
): Promise<ToolApprovalAllowlistRuleDto> {
  return request('/api/tool-approval/allowlist', { method: 'POST', data: req });
}

export async function updateToolApprovalAllowlistRule(
  ruleId: string,
  req: ToolApprovalAllowlistRuleMutation,
): Promise<ToolApprovalAllowlistRuleDto> {
  return request(`/api/tool-approval/allowlist/${encodeURIComponent(ruleId)}`, {
    method: 'PUT',
    data: req,
  });
}

export async function disableToolApprovalAllowlistRule(ruleId: string): Promise<void> {
  return request(`/api/tool-approval/allowlist/${encodeURIComponent(ruleId)}`, {
    method: 'DELETE',
  });
}

export async function listToolApprovalAuditEvents(params?: {
  workspaceId?: string;
  toolId?: string;
  eventType?: string;
  limit?: number;
}): Promise<{ items: ToolApprovalAuditEventDto[] }> {
  return request('/api/tool-approval/audit-events', { method: 'GET', params });
}

export async function getToolApprovalStats(): Promise<ToolApprovalStatsDto> {
  return request('/api/tool-approval/stats', { method: 'GET' });
}

// ─── Classifier Health API（安全分类器方案 v2 §8.2 / §10 D6，切片 S6b-2 消费）──

// 健康档位：后端 ClassifierHealth 枚举的稳定小写字符串（wire 不暴露数值）。
// 服务端权威（§8.2 硬性要求）：前端只透传该档位，不得由本地状态推断或伪造；
// 未知（unknown / configured=false / 请求失败）一律不得当作健康。
export type ClassifierHealthState = 'unknown' | 'healthy' | 'degraded' | 'unavailable';

export interface ClassifierHealthItemDto {
  classifierId: string;
  health: ClassifierHealthState;
  detail?: string;
  consecutiveFailures: number;
  lastCheckedAtUtc?: string;
  lastLatencyMs?: number;
}

export interface ClassifierHealthSnapshotDto {
  configured: boolean;
  classifiers: ClassifierHealthItemDto[];
}

/** 读取分类器健康只读快照（端点 [Authorize]，令牌由全局请求拦截器注入）。 */
export async function getClassifierHealth(): Promise<ClassifierHealthSnapshotDto> {
  return request('/api/classifier-health', { method: 'GET' });
}

// ─── Session Tool Approval Decision API (P0#1 审批卡片 + 临时租约/自演进规则) ──

export type SessionApprovalDecision =
  | 'allow_once'
  | 'always_allow'
  | 'deny'
  | 'approve'
  | 'approve_lease'
  | 'reject';

export type ApprovalLeaseScope = 'agent_workspace_tool' | 'current_task';

export interface SessionApprovalDecisionRequest {
  approvalId: string;
  decision: SessionApprovalDecision;
  reason?: string;
  comment?: string;
  leaseMinutes?: 15 | 30 | 60;
  leaseScope?: ApprovalLeaseScope;
  suggestAutoRule?: boolean;
  idempotencyKey?: string;
}

export interface SessionApprovalDecisionResult {
  approvalId: string;
  status: 'approved' | 'denied';
  decision: SessionApprovalDecision;
  leaseId?: string;
}

/** 提交工具审批决策（允许一次 / 始终允许 / 拒绝）。 */
export async function decideSessionApproval(
  sessionId: string,
  req: SessionApprovalDecisionRequest,
): Promise<SessionApprovalDecisionResult> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/decide`, {
    method: 'POST',
    data: req,
  });
}

// ─── Session Plan Decision API (P1#5 Plan 模式卡片) ─────────────

export type SessionPlanDecision =
  | 'approve_and_build'
  | 'manual'
  | 'keep_planning';

export interface SessionPlanStepRequest {
  id: string;
  title: string;
  description?: string;
}

export interface SessionPlanDecisionRequest {
  planId: string;
  decision: SessionPlanDecision;
  /** 用户编辑/排序后的最终步骤（可选）。 */
  steps?: SessionPlanStepRequest[];
}

export interface SessionPlanDecisionResult {
  planId: string;
  status: 'finalized';
  decision: SessionPlanDecision;
}

/** 提交计划决定（批准并构建 / 逐步执行 / 继续完善计划）。 */
export async function decideSessionPlan(
  sessionId: string,
  req: SessionPlanDecisionRequest,
): Promise<SessionPlanDecisionResult> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/plan-decide`, {
    method: 'POST',
    data: req,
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



// ─── WorkspaceTask API（TB-04 §5.1，对齐 TB-03 冻结端点）─────────────────
// URL 基座：/api/workspaces/{workspaceId}/tasks（TaskController）
// GET 用 params、写操作用 data；路径段 encodeURIComponent。

export { taskOrganization } from './taskOrganizationApi';

export async function listTaskCatalog(workspaceId: string, params: TaskCatalogParams): Promise<TaskCatalogPage> {
  return request('/api/workspaces/' + encodeURIComponent(workspaceId) + '/tasks/catalog', {
    method: 'GET',
    params,
  });
}

export async function listTasks(
  workspaceId: string,
  params: ListTasksParams,
): Promise<TaskPageDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/tasks`, {
    method: 'GET',
    params,
  });
}

export async function getTaskSchedulerStatus(
  workspaceId: string,
): Promise<TaskSchedulerStatusDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/task-scheduling/auto-dispatch/status`,
    { method: 'GET' },
  );
}

export async function updateTaskSchedulerPolicy(
  workspaceId: string,
  body: TaskSchedulerPolicyUpdateRequest,
): Promise<TaskSchedulerStatusDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/task-scheduling/auto-dispatch/policy`,
    { method: 'PUT', data: body },
  );
}

export async function executeTaskSchedulerAction(
  workspaceId: string,
  action: 'pause' | 'resume',
  expectedRevision: number,
): Promise<TaskSchedulerStatusDto>;
export async function executeTaskSchedulerAction(
  workspaceId: string,
  action: 'scan' | 'repair',
): Promise<TaskSchedulerActionResultDto>;
export async function executeTaskSchedulerAction(
  workspaceId: string,
  action: 'pause' | 'resume' | 'scan' | 'repair',
  expectedRevision?: number,
): Promise<TaskSchedulerStatusDto | TaskSchedulerActionResultDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/task-scheduling/auto-dispatch/actions/${action}`,
    {
      method: 'POST',
      data:
        typeof expectedRevision === 'number'
          ? { expectedRevision }
          : {},
    },
  );
}

export async function evaluateTaskAutoDispatch(
  workspaceId: string,
  limit = 100,
): Promise<TaskAutoDispatchCandidateDecisionDto[]> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/task-scheduling/auto-dispatch/evaluate`,
    { method: 'GET', params: { limit } },
  );
}

export async function createTask(
  workspaceId: string,
  body: CreateTaskRequest,
): Promise<TaskDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/tasks`, {
    method: 'POST',
    data: body,
  });
}

export async function getTask(
  workspaceId: string,
  taskId: string,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}`,
    { method: 'GET' },
  );
}

export async function updateTask(
  workspaceId: string,
  taskId: string,
  body: PatchTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}`,
    { method: 'PATCH', data: body },
  );
}

export async function deleteTask(
  workspaceId: string,
  taskId: string,
): Promise<TaskDeleteResult> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}`,
    { method: 'DELETE' },
  );
}

export async function convertTask(
  workspaceId: string,
  taskId: string,
  body: ConvertTaskRequest,
): Promise<ConvertTaskResult> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/convert`,
    { method: 'POST', data: body },
  );
}

export async function getConvertedFromTask(
  workspaceId: string,
  taskId: string,
): Promise<{ sourceTaskId?: string }> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/converted-from`,
    { method: 'GET' },
  );
}

export async function batchUpdateTasks(
  workspaceId: string,
  body: BatchUpdateTasksRequest,
): Promise<BatchUpdateTasksResult> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/batch`,
    { method: 'POST', data: body },
  );
}

export async function assignTask(
  workspaceId: string,
  taskId: string,
  body: AssignTaskRequest,
  review?: 'inline',
): Promise<TaskDto> {
  if (!review) await reviewTaskResources(workspaceId, taskId);
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/assign`,
    { method: 'POST', data: body },
  );
}

export async function runNowTask(
  workspaceId: string,
  taskId: string,
  body: RunNowTaskRequest,
  review?: 'inline',
): Promise<TaskDto> {
  if (!review) await reviewTaskResources(workspaceId, taskId);
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/run-now`,
    { method: 'POST', data: body },
  );
}

export async function taskConclusionAction(
  workspaceId: string,
  taskId: string,
  action: 'accept' | 'resolve-discussion' | 'stop-execution' | 'complete-todo' | 'undo-complete-todo',
  expectedVersion: number,
  expectedVerificationId?: string,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/${action}`,
    { method: 'POST', data: { expectedVersion, expectedVerificationId }, skipErrorHandler: true },
  );
}

export async function closeTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/close`,
    { method: 'POST', data: body },
  );
}

export async function cancelTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/cancel`,
    { method: 'POST', data: body },
  );
}

export async function reopenTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/reopen`,
    { method: 'POST', data: body },
  );
}

export async function archiveTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/archive`,
    { method: 'POST', data: body },
  );
}

export async function markFailedTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/mark-failed`,
    { method: 'POST', data: body },
  );
}

export async function resumeTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/resume`,
    { method: 'POST', data: body },
  );
}

export async function requeueTask(
  workspaceId: string,
  taskId: string,
  body: CommandTaskRequest,
): Promise<TaskDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/requeue`,
    { method: 'POST', data: body },
  );
}

export async function listTaskComments(
  workspaceId: string,
  taskId: string,
): Promise<TaskCommentDto[]> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/comments`,
    { method: 'GET' },
  );
}

export async function createTaskComment(
  workspaceId: string,
  taskId: string,
  body: CreateTaskCommentRequest,
): Promise<TaskCommentDto> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/tasks/${encodeURIComponent(taskId)}/comments`,
    { method: 'POST', data: body },
  );
}

// ─── Access Token Management（ADR-075 第三方任务看板凭据）──────────────

export type ExternalAccessTokenStatusWire =
  | 'Active'
  | 'Expired'
  | 'Revoked'
  | 'OwnerDisabled';

export interface ExternalAccessTokenDto {
  tokenId: string;
  keyId: string;
  displayPrefix: string;
  name: string;
  ownerUserId: string;
  version: number;
  createdAtUtc: string;
  expiresAtUtc: string;
  revokedAtUtc?: string | null;
  revokedByUserId?: string | null;
  revocationReason?: string | null;
  lastUsedAtUtc?: string | null;
  scopes: string[];
  workspaces: string[];
  status: ExternalAccessTokenStatusWire;
}

/** 创建响应是唯一包含 accessToken 明文的响应；关闭 Secret Modal 后不可恢复。 */
export interface CreatedAccessTokenDto extends ExternalAccessTokenDto {
  accessToken: string;
}

export interface ExternalAccessTokenListResult {
  items: ExternalAccessTokenDto[];
  total: number;
  page: number;
  pageSize: number;
}

export interface ListAccessTokensParams {
  status?: ExternalAccessTokenStatusWire;
  ownerUserId?: string;
  workspaceId?: string;
  scope?: string;
  page?: number;
  pageSize?: number;
}

export interface CreateAccessTokenRequest {
  name: string;
  workspaceIds: string[];
  scopes: string[];
  lifetimeDays?: number;
}

export interface RenameAccessTokenRequest {
  name: string;
  expectedVersion: number;
}

export interface RevokeAccessTokenRequest {
  expectedVersion: number;
  reason?: string;
}

export interface ExternalApiStatusDto {
  enabled: boolean;
  publicBaseUrl?: string | null;
  requireHttps: boolean;
  defaultTokenLifetimeDays: number;
  maxTokenLifetimeDays: number;
  maxActiveTokensPerOwner: number;
  boundBaseUrl: string;
}

export async function getExternalApiStatus(): Promise<ExternalApiStatusDto> {
  return request('/api/admin/access-tokens/status', { method: 'GET' });
}

export async function listAccessTokens(
  params?: ListAccessTokensParams,
): Promise<ExternalAccessTokenListResult> {
  return request('/api/admin/access-tokens', { method: 'GET', params });
}

export async function createAccessToken(
  req: CreateAccessTokenRequest,
): Promise<CreatedAccessTokenDto> {
  return request('/api/admin/access-tokens', { method: 'POST', data: req });
}

export async function getAccessTokenDetail(
  tokenId: string,
): Promise<ExternalAccessTokenDto> {
  return request(
    `/api/admin/access-tokens/${encodeURIComponent(tokenId)}`,
    { method: 'GET' },
  );
}

export async function renameAccessToken(
  tokenId: string,
  req: RenameAccessTokenRequest,
): Promise<ExternalAccessTokenDto> {
  return request(
    `/api/admin/access-tokens/${encodeURIComponent(tokenId)}`,
    { method: 'PATCH', data: req },
  );
}

export async function revokeAccessToken(
  tokenId: string,
  req: RevokeAccessTokenRequest,
): Promise<ExternalAccessTokenDto> {
  return request(
    `/api/admin/access-tokens/${encodeURIComponent(tokenId)}/revoke`,
    { method: 'POST', data: req },
  );
}

export interface ActiveCompactionSnapshot {
  compactionId: string;
  startedAt: string;
  stage?: 'preparing' | 'prepared' | 'waiting' | 'applying';
  background?: boolean;
  manual?: boolean;
  completedParts?: number;
  totalParts?: number;
  merging?: boolean;
}
export async function getCompactionStatus(sessionId: string): Promise<{ activeCompaction: ActiveCompactionSnapshot | null }> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/compaction-status`, { method: 'GET', timeout: 10_000 });
}

// ─── Skill Hub API ─────────────────────────────────────────────
// 契约来源：Docs/12_features/SKILL-Hub技能中心与EVO-MAP设计方案-2026-09-21.md §5（冻结，不得改名）
// 函数签名：同文档 §7.2（冻结）；调用惯例与本文件既有段落完全一致。

export interface HubSkillSummaryDto {
  skillId: string;
  name: string;
  summary?: string | null;
  description?: string | null;
  tags: string[];
  keywords: string[];
  latestVersion: string;
  status: string;
  visibility: string;
  ownerWorkspaceId?: string | null;
  sourceAgentId?: string | null;
  originKind: string;
  versionCount: number;
  installCount: number;
  publishCount: number;
  latestContentHash?: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface HubSkillVersionDto {
  skillId: string;
  version: string;
  contentHash: string;
  evolutionAction: string;
  parentVersion?: string | null;
  relatedSkillIds: string[];
  publishedByAgentId?: string | null;
  publishedByWorkspaceId?: string | null;
  publishNote?: string | null;
  contentBytes: number;
  createdAt: string;
}

/** 单版本全文（GET /skills/{skillId}/versions/{version} 额外返回 SkillMarkdown） */
export interface HubSkillVersionFullDto extends HubSkillVersionDto {
  skillMarkdown: string;
}

export interface HubSkillDetailDto {
  skill: HubSkillSummaryDto;
  versions: HubSkillVersionDto[];
  recentInstalls: HubSkillInstallDto[];
}

export interface HubSkillInstallDto {
  skillId: string;
  agentInstanceId: string;
  workspaceId?: string | null;
  installedVersion: string;
  contentHash?: string | null;
  installedBy: string;
  installedAt: string;
  updatedAt: string;
}

export interface HubSkillEventDto {
  id: number;
  skillId: string;
  version?: string | null;
  eventType: string;
  actorKind: string;
  actorId?: string | null;
  workspaceId?: string | null;
  payloadJson?: string | null;
  createdAt: string;
}

export interface HubSkillActionCountDto {
  action: string;
  count: number;
}

export interface HubSkillStatsDto {
  totalSkills: number;
  activeSkills: number;
  retiredSkills: number;
  totalVersions: number;
  totalInstalls: number;
  distinctAgents: number;
  evolvedSkills: number;
  evolutionActionCounts: HubSkillActionCountDto[];
  topInstalled: HubSkillSummaryDto[];
  generatedAt: string;
}

// ── EVO MAP ────────────────────────────────────────────────────

export interface EvoMapNodeDto {
  nodeId: string; // "{SkillId}@{Version}"
  skillId: string;
  version: string;
  evolutionAction: string;
  parentNodeId?: string | null; // null = 根节点
  name: string;
  status: string;
  publishedByAgentId?: string | null;
  createdAt: string;
  contentBytes: number;
  installCount: number;
}

export interface EvoMapEdgeDto {
  fromNodeId: string;
  toNodeId: string;
  action: string;
}

export interface EvoMapDto {
  nodes: EvoMapNodeDto[];
  edges: EvoMapEdgeDto[];
  generatedAt: string;
}

export interface HubSkillUpdateDto {
  skillId: string;
  name: string;
  installedVersion: string;
  latestVersion: string;
  latestEvolutionAction: string;
  latestPublishedAt: string;
  publishNote?: string | null;
}

// ── 请求体 / 查询参数 ──────────────────────────────────────────

export interface UpdateHubSkillMetaRequest {
  name?: string;
  summary?: string;
  description?: string;
  tags?: string[];
  keywords?: string[];
  status?: string;
  visibility?: string;
}

export interface ListHubSkillsParams {
  query?: string;
  tag?: string;
  status?: string;
  page?: number;
  pageSize?: number;
}

export interface ListHubInstallsParams {
  agentInstanceId?: string;
  skillId?: string;
  page?: number;
  pageSize?: number;
}

export interface ListHubEventsParams {
  skillId?: string;
  limit?: number;
}

// ── 函数（§7.2 冻结签名）─────────────────────────────────────

// ── 响应形状守卫（2026-09-21 白屏事故加固）────────────────────
// 背景：宿主 SPA 静态回退会把「未命中的 /api/* 路由」以 200 + text/html 返回。
// 前端若把该 HTML 字符串直接塞进数组状态，组件的 `.map()` 会抛
// `x.map is not a function` 并整页白屏，且错误信息完全不可读。
// 冻结签名不变，仅在 API 边界做一次形状断言，把「静默错值」升级为「可读异常」。

function describeShape(value: unknown): string {
  if (value === null) return 'null';
  if (value === undefined) return 'undefined';
  if (Array.isArray(value)) return 'array';
  if (typeof value === 'string') {
    const body = value.trim();
    if (body.startsWith('<')) {
      return `HTML 文本（${value.length} 字符，疑似 SPA 静态回退页）`;
    }
    return `字符串（${value.length} 字符）`;
  }
  return typeof value;
}

const SHAPE_HINT =
  '请确认该 API 端点已在当前宿主进程中生效；端点不存在时，请求可能被静态路由回退成 HTML。';

/** 把失败原因压成一行可读文本（含 HTTP 状态码），用于区分「端点未部署 / 未鉴权 / 回退成 HTML」。 */
function describeHttpError(err: unknown): string {
  const anyErr = err as {
    response?: { status?: number; headers?: Record<string, unknown>; data?: unknown };
    message?: string;
  };
  const status = anyErr?.response?.status;
  if (typeof status === 'number') {
    const rawCt = anyErr?.response?.headers?.['content-type'];
    const ct = typeof rawCt === 'string' ? ` ${rawCt}` : '';
    const body = anyErr?.response?.data ? ` 响应体：${describeShape(anyErr.response.data)}` : '';
    return `HTTP ${status}${ct}${body}`;
  }
  return anyErr?.message ? `无响应：${anyErr.message}` : '原因未知';
}

/**
 * SKILL Hub 统一请求入口：端点路径只写一次，失败时把「路径 + HTTP 状态码」写进错误文案，
 * 避免再出现「只报 HTML 字符数、需反推是哪个 URL」的排障成本。
 */
async function hubRequest<T>(
  path: string,
  label: string,
  shape: 'array' | 'object',
  options?: { method?: 'GET' | 'PATCH' | 'DELETE'; data?: unknown; params?: unknown },
): Promise<T> {
  let data: unknown;
  try {
    data = await request(path, {
      method: options?.method ?? 'GET',
      data: options?.data,
      params: options?.params,
    });
  } catch (err) {
    throw new Error(`${label}（${path}）：请求失败 —— ${describeHttpError(err)}。${SHAPE_HINT}`);
  }

  if (shape === 'array') {
    if (!Array.isArray(data)) {
      throw new Error(
        `${label}（${path}）：服务端返回的不是数组，实际为 ${describeShape(data)}。${SHAPE_HINT}`,
      );
    }
    return data as T;
  }

  if (data === null || typeof data !== 'object' || Array.isArray(data)) {
    throw new Error(
      `${label}（${path}）：服务端返回的不是对象，实际为 ${describeShape(data)}。${SHAPE_HINT}`,
    );
  }
  return data as T;
}

export async function getSkillHubStats(): Promise<HubSkillStatsDto> {
  return hubRequest<HubSkillStatsDto>('/api/skill-hub/stats', '加载概览指标', 'object');
}

export async function listHubSkills(params?: ListHubSkillsParams): Promise<HubSkillSummaryDto[]> {
  return hubRequest<HubSkillSummaryDto[]>('/api/skill-hub/skills', '加载技能库', 'array', {
    params,
  });
}

export async function getHubSkill(skillId: string): Promise<HubSkillDetailDto> {
  return hubRequest<HubSkillDetailDto>(
    `/api/skill-hub/skills/${encodeURIComponent(skillId)}`,
    '加载技能详情',
    'object',
  );
}

export async function getHubSkillVersion(
  skillId: string,
  version: string,
): Promise<HubSkillVersionFullDto> {
  return hubRequest<HubSkillVersionFullDto>(
    `/api/skill-hub/skills/${encodeURIComponent(skillId)}/versions/${encodeURIComponent(version)}`,
    '加载版本全文',
    'object',
  );
}

export async function getHubSkillLineage(skillId: string): Promise<EvoMapDto> {
  return hubRequest<EvoMapDto>(
    `/api/skill-hub/skills/${encodeURIComponent(skillId)}/lineage`,
    '加载进化血缘',
    'object',
  );
}

export async function getHubLineage(skillIds?: string[]): Promise<EvoMapDto> {
  return hubRequest<EvoMapDto>('/api/skill-hub/lineage', '加载 EVO MAP', 'object', {
    params: skillIds && skillIds.length > 0 ? { skillIds: skillIds.join(',') } : undefined,
  });
}

export async function updateHubSkillMeta(
  skillId: string,
  req: UpdateHubSkillMetaRequest,
): Promise<HubSkillSummaryDto> {
  return hubRequest<HubSkillSummaryDto>(
    `/api/skill-hub/skills/${encodeURIComponent(skillId)}`,
    '更新技能元数据',
    'object',
    { method: 'PATCH', data: req },
  );
}

export async function retireHubSkill(skillId: string): Promise<void> {
  return request(`/api/skill-hub/skills/${encodeURIComponent(skillId)}`, { method: 'DELETE' });
}

export async function listHubInstalls(
  params?: ListHubInstallsParams,
): Promise<HubSkillInstallDto[]> {
  return hubRequest<HubSkillInstallDto[]>('/api/skill-hub/installs', '加载安装台账', 'array', {
    params,
  });
}

export async function listHubEvents(params?: ListHubEventsParams): Promise<HubSkillEventDto[]> {
  return hubRequest<HubSkillEventDto[]>('/api/skill-hub/events', '加载审计事件', 'array', {
    params,
  });
}

// ── 写路径（2026-09-21 追加）────────────────────────────────────
// 契约来源：SkillHubController.cs 实际路由（类级 [Route("api/skill-hub")]）
//   POST /api/skill-hub/skills                      → PublishHubSkillRequest
//   POST /api/skill-hub/skills/{skillId}/versions   → PublishHubSkillRequest（服务端以路由 skillId 为准）
//   POST /api/skill-hub/installs                    → RegisterInstallRequest
//   GET  /api/skill-hub/updates?agentInstanceId=    → ListUpdatesAsync(agentInstanceId)
// 既有 hubRequest 的 method 联合类型只覆盖 'GET' | 'PATCH' | 'DELETE'（冻结签名，不做改动），
// 因此这里追加 hubWriteRequest：POST 端点复用同一套「路径 + HTTP 状态码 + 形状断言」错误文案，
// 保证写失败时也能直接读出是哪个端点在报错。

/** 发布新技能请求体（对齐 C# PuddingCode.Skills.PublishHubSkillRequest）。 */
export interface PublishHubSkillRequest {
  skillId: string;
  name: string;
  summary?: string | null;
  description?: string | null;
  tags?: string[] | null;
  keywords?: string[] | null;
  version: string;
  skillMarkdown: string;
  manifestJson?: string | null;
  evolutionAction?: string | null;
  parentVersion?: string | null;
  relatedSkillIds?: string[] | null;
  publishedByAgentId?: string | null;
  publishedByWorkspaceId?: string | null;
  publishNote?: string | null;
  evidenceJson?: string | null;
  visibility?: string;
}

/**
 * 发布新版本请求体：后端复用 PublishHubSkillRequest（SkillId 取路由，Name 不参与校验），
 * 前端只声明该端点实际读取的字段，避免调用方被迫填写服务端忽略的 name。
 */
export interface PublishHubSkillVersionRequest {
  version: string;
  skillMarkdown: string;
  evolutionAction?: string | null;
  parentVersion?: string | null;
  relatedSkillIds?: string[] | null;
  publishedByAgentId?: string | null;
  publishedByWorkspaceId?: string | null;
  publishNote?: string | null;
  evidenceJson?: string | null;
}

/** 登记安装请求体（对齐 C# PuddingCode.Skills.RegisterInstallRequest；按 skillId + agentInstanceId upsert）。 */
export interface RegisterHubInstallRequest {
  skillId: string;
  agentInstanceId: string;
  workspaceId?: string | null;
  installedVersion: string;
  contentHash?: string | null;
  installedBy?: string | null;
}

/** 写端点统一入口：文案风格与 hubRequest 完全一致，额外允许 POST。 */
async function hubWriteRequest<T>(path: string, label: string, data: unknown): Promise<T> {
  let payload: unknown;
  try {
    payload = await request(path, { method: 'POST', data });
  } catch (err) {
    throw new Error(`${label}（${path}）：请求失败 —— ${describeHttpError(err)}。${SHAPE_HINT}`);
  }

  if (payload === null || typeof payload !== 'object' || Array.isArray(payload)) {
    throw new Error(
      `${label}（${path}）：服务端返回的不是对象，实际为 ${describeShape(payload)}。${SHAPE_HINT}`,
    );
  }
  return payload as T;
}

/** POST /api/skill-hub/skills — 发布新技能（SkillId 已存在 → 409）。 */
export async function publishHubSkill(req: PublishHubSkillRequest): Promise<HubSkillSummaryDto> {
  return hubWriteRequest<HubSkillSummaryDto>('/api/skill-hub/skills', '发布技能', req);
}

/** POST /api/skill-hub/skills/{skillId}/versions — 发布新版本 / 进化（版本号已存在 → 409）。 */
export async function publishHubSkillVersion(
  skillId: string,
  req: PublishHubSkillVersionRequest,
): Promise<HubSkillVersionDto> {
  return hubWriteRequest<HubSkillVersionDto>(
    `/api/skill-hub/skills/${encodeURIComponent(skillId)}/versions`,
    '发布技能新版本',
    req,
  );
}

/** POST /api/skill-hub/installs — 登记安装台账。 */
export async function registerHubInstall(
  req: RegisterHubInstallRequest,
): Promise<HubSkillInstallDto> {
  return hubWriteRequest<HubSkillInstallDto>('/api/skill-hub/installs', '登记安装', req);
}

/** GET /api/skill-hub/updates?agentInstanceId= — 指定 Agent 实例的待更新清单（本地版本落后于最新版本）。 */
export async function listHubUpdates(agentInstanceId: string): Promise<HubSkillUpdateDto[]> {
  return hubRequest<HubSkillUpdateDto[]>('/api/skill-hub/updates', '加载待更新清单', 'array', {
    params: { agentInstanceId },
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
