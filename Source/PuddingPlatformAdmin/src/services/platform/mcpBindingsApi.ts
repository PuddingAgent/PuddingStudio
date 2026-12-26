import { request } from '@umijs/max';

export const MCP_PERMISSION_GROUPS = {
  IDENTITY: 'hub.identity',
  PEER_MESSAGING: 'hub.peer_messaging',
  TASK_READ: 'hub.task.read',
  TASK_COMMENT: 'hub.task.comment',
  TASK_MANAGE: 'hub.task.manage',
  AGENT_MANAGE: 'hub.agent.manage',
  MEMORY_SEARCH: 'hub.memory.search',
} as const;

export type McpPermissionGroup =
  (typeof MCP_PERMISSION_GROUPS)[keyof typeof MCP_PERMISSION_GROUPS];

export const ALL_MCP_PERMISSION_GROUPS: readonly McpPermissionGroup[] = [
  MCP_PERMISSION_GROUPS.IDENTITY,
  MCP_PERMISSION_GROUPS.PEER_MESSAGING,
  MCP_PERMISSION_GROUPS.TASK_READ,
  MCP_PERMISSION_GROUPS.TASK_COMMENT,
  MCP_PERMISSION_GROUPS.TASK_MANAGE,
  MCP_PERMISSION_GROUPS.AGENT_MANAGE,
  MCP_PERMISSION_GROUPS.MEMORY_SEARCH,
];

export const DEFAULT_MCP_PERMISSION_GROUPS: readonly McpPermissionGroup[] = [
  MCP_PERMISSION_GROUPS.IDENTITY,
  MCP_PERMISSION_GROUPS.PEER_MESSAGING,
  MCP_PERMISSION_GROUPS.TASK_READ,
  MCP_PERMISSION_GROUPS.TASK_COMMENT,
];

export interface ExternalAgentBudgetPolicyDto {
  messageBudget: number;
  hopBudget: number;
}

export interface ExternalAgentBindingDto {
  agentId: string;
  workspaceId: string;
  actorId: string;
  displayName: string;
  enabled: boolean;
  allowedHubPermissions: string[];
  allowedToolPacks: string[];
  budgetPolicy: ExternalAgentBudgetPolicyDto;
  tokenActive: boolean;
  createdAt: string;
  tokenIssuedAt?: string | null;
  tokenRevokedAt?: string | null;
}

export interface McpServerEntryDto {
  type: string;
  url: string | null;
  headers: Record<string, string>;
}

export interface McpBindingConnectionDto {
  agentId: string;
  workspaceId: string;
  displayName: string;
  allowedHubPermissions: string[];
  enabled: boolean;
  tokenActive: boolean;
  listening: boolean;
  url: string | null;
  httpToolsUrl: string | null;
  mcpServers: {
    pudding?: McpServerEntryDto;
    [serverName: string]: McpServerEntryDto | undefined;
  };
  instructions: string;
}

export interface McpBindingIssueDto {
  binding: ExternalAgentBindingDto;
  tokenOnce: string;
  connection: McpBindingConnectionDto;
}

export interface McpBindingSettingsRequest {
  displayName?: string;
  allowedHubPermissions?: string[];
  budgetPolicy?: ExternalAgentBudgetPolicyDto;
  enabled?: boolean;
}

export type McpBindAddress = '127.0.0.1' | '0.0.0.0';

export interface McpServerSettingsDto {
  bindAddress: McpBindAddress;
  activeBindAddress: McpBindAddress | null;
  enabled: boolean;
  port: number;
  defaultPort: number;
  activePort?: number | null;
  listening: boolean;
  url?: string | null;
  portFromConfigFile: boolean;
}

const basePath = (workspaceId: string) =>
  `/api/workspaces/${encodeURIComponent(workspaceId)}/mcp-bindings`;

const serverSettingsPath = (workspaceId: string) =>
  `/api/workspaces/${encodeURIComponent(workspaceId)}/mcp-server-settings`;

export async function getMcpServerSettings(
  workspaceId: string,
  options?: { signal?: AbortSignal; skipErrorHandler?: boolean },
): Promise<McpServerSettingsDto> {
  return request(serverSettingsPath(workspaceId), {
    method: 'GET',
    skipErrorHandler: true,
    ...options,
  });
}

export async function updateMcpServerSettings(
  workspaceId: string,
  port: number,
  bindAddress: McpBindAddress,
  options?: { skipErrorHandler?: boolean },
): Promise<McpServerSettingsDto> {
  return request(serverSettingsPath(workspaceId), {
    method: 'PUT',
    data: { port, bindAddress },
    skipErrorHandler: true,
    ...options,
  });
}

export async function listMcpBindings(
  workspaceId: string,
  options?: { signal?: AbortSignal; skipErrorHandler?: boolean },
): Promise<ExternalAgentBindingDto[]> {
  return request(basePath(workspaceId), {
    method: 'GET',
    skipErrorHandler: true,
    ...options,
  });
}

export async function getMcpBinding(
  workspaceId: string,
  agentId: string,
  options?: { signal?: AbortSignal; skipErrorHandler?: boolean },
): Promise<ExternalAgentBindingDto> {
  return request(`${basePath(workspaceId)}/${encodeURIComponent(agentId)}`, {
    method: 'GET',
    skipErrorHandler: true,
    ...options,
  });
}

export async function createMcpBinding(
  workspaceId: string,
  settings: McpBindingSettingsRequest,
  options?: { skipErrorHandler?: boolean },
): Promise<McpBindingIssueDto> {
  return request(basePath(workspaceId), {
    method: 'POST',
    data: settings,
    skipErrorHandler: true,
    ...options,
  });
}

export async function updateMcpBinding(
  workspaceId: string,
  agentId: string,
  settings: McpBindingSettingsRequest,
  options?: { skipErrorHandler?: boolean },
): Promise<ExternalAgentBindingDto> {
  return request(`${basePath(workspaceId)}/${encodeURIComponent(agentId)}`, {
    method: 'PATCH',
    data: settings,
    skipErrorHandler: true,
    ...options,
  });
}

export async function resetMcpBinding(
  workspaceId: string,
  agentId: string,
  options?: { skipErrorHandler?: boolean },
): Promise<McpBindingIssueDto> {
  return request(
    `${basePath(workspaceId)}/${encodeURIComponent(agentId)}/reset`,
    {
      method: 'POST',
      skipErrorHandler: true,
      ...options,
    },
  );
}

export async function revokeMcpBinding(
  workspaceId: string,
  agentId: string,
  options?: { skipErrorHandler?: boolean },
): Promise<ExternalAgentBindingDto> {
  return request(
    `${basePath(workspaceId)}/${encodeURIComponent(agentId)}/revoke`,
    {
      method: 'POST',
      skipErrorHandler: true,
      ...options,
    },
  );
}

export async function deleteMcpBinding(
  workspaceId: string,
  agentId: string,
  options?: { skipErrorHandler?: boolean },
): Promise<void> {
  return request(`${basePath(workspaceId)}/${encodeURIComponent(agentId)}`, {
    method: 'DELETE',
    skipErrorHandler: true,
    ...options,
  });
}

export async function getMcpBindingConnection(
  workspaceId: string,
  agentId: string,
  options?: { signal?: AbortSignal; skipErrorHandler?: boolean },
): Promise<McpBindingConnectionDto> {
  return request(
    `${basePath(workspaceId)}/${encodeURIComponent(agentId)}/connection`,
    {
      method: 'GET',
      skipErrorHandler: true,
      ...options,
    },
  );
}
