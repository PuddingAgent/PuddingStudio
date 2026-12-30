import { request } from '@umijs/max';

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
