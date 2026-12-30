import { request } from '@umijs/max';
import type { TokenUsageDto } from './sessions/context';
import type { ConversationContentPartView } from './sessions/conversation';

export * from './sessions/events';
export * from './sessions/conversation';
export * from './sessions/context';
export * from './sessions/goals';

// ─── 类型定义（与 C# 模型对齐）───────────────────────────────────

export type SessionStatus = 'Active' | 'Idle' | 'Completed' | 'Failed' | 'Frozen';
export type SessionType = 'ServiceSession' | 'TaskSession' | 'AuditSession';
export type SessionRole = 'Main' | 'Task' | 'Branch' | 'Audit';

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
