import { request } from '@umijs/max';
import type { WorkspaceRole } from '@/contracts/workspaceRole';
import type { AppUserDto } from './admin';

export * from './workspaces/tasks';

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

export type WorkspaceAccessPolicy = 'None' | 'ReadOnly' | 'Write' | 'Manage';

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
  currentUserRole?: WorkspaceRole | null;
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

export interface WorkspaceMemberDto {
  id: number;
  userId: string;
  username: string;
  displayName?: string;
  accessLevel: WorkspaceAccessPolicy;
  role?: WorkspaceRole | null;
}

export interface AddWorkspaceMemberRequest {
  userId: string;
  role: WorkspaceRole;
  accessLevel: WorkspaceAccessPolicy;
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

export async function updateWorkspaceMemberRole(
  workspaceId: string,
  memberId: number,
  role: WorkspaceRole,
): Promise<void> {
  await request(`/api/workspaces/${encodeURIComponent(workspaceId)}/members/${memberId}/role`, {
    method: 'PUT',
    data: { role },
  });
}

export async function removeWorkspaceMemberDirect(workspaceId: string, memberId: number): Promise<void> {
  return request(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/members/${memberId}`,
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
