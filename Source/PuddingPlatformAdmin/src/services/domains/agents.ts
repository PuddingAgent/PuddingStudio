import { request } from '@umijs/max';
import type { CliQuotaGroupDto } from './llm';

export * from './agents/templates';
export * from './agents/subagents';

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

export { MANAGEMENT_CAPABILITY_ID, hasManagementGrant } from '@/services/platform/managementGrant';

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
