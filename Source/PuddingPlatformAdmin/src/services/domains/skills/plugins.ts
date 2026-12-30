import { request } from '@umijs/max';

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
