import { request } from '@umijs/max';

export interface AgentAdapterRow {
  tokenId: string;
  agentId: string;
  workspaceId: string;
  ak: string;
  name: string;
  version: number;
  expiresAtUtc: string;
  revokedAtUtc?: string | null;
  registeredAtUtc?: string | null;
  leaseExpiresAtUtc?: string | null;
  active: boolean;
  online: boolean;
}

export interface AgentAdapterCreateInput {
  name: string;
  workspaceId: string;
}

export interface AgentAdapterCredentials {
  agentId: string;
  workspaceId: string;
  ak: string;
  sk: string;
}

export function listAgentAdapters(page = 1, pageSize = 20) {
  return request<{ items: AgentAdapterRow[]; total: number }>('/api/admin/agent-adapters', {
    params: { page, pageSize },
  });
}

export function createAgentAdapter(data: AgentAdapterCreateInput) {
  return request<AgentAdapterCredentials>('/api/admin/agent-adapters', { method: 'POST', data });
}

export interface ExternalChatContact { agentId: string; name: string; online: boolean }
export interface ExternalChatTurn {
  sequence: number;
  messageId: string;
  text: string;
  state: string;
  reply?: string;
  reason?: string;
}
const externalChatRoot = (workspaceId: string) =>
  `/api/workspaces/${encodeURIComponent(workspaceId)}/external-chats`;

export function externalChatContacts(workspaceId: string) {
  return request<ExternalChatContact[]>(externalChatRoot(workspaceId));
}

export function externalChatHistory(workspaceId: string, agentId: string, before?: number) {
  return request<{items: ExternalChatTurn[]; before?: number | null}>(
    `${externalChatRoot(workspaceId)}/${encodeURIComponent(agentId)}/turns`, { params: { before } });
}

export function sendExternalChatTurn(workspaceId: string, agentId: string, operationId: string, text: string) {
  return request<{messageId: string}>(`${externalChatRoot(workspaceId)}/${encodeURIComponent(agentId)}/turns`,
    { method: 'POST', data: { operationId, text } });
}
