import { request } from '@umijs/max';

export type ModelSourceKind = 'api' | 'cli';
export type CliDriver = 'codex' | 'antigravity' | 'dsh' | 'claude';
export type CliModelSource = 'discovered' | 'manual';
export type ModelRoutingStrategy =
  | 'priority_overflow'
  | 'weighted_rr'
  | 'least_busy'
  | 'cost_first';
export type PoolAgentAcquisitionMode =
  | 'reuse_then_spawn'
  | 'always_spawn_task_bound'
  | 'reuse_resident_only';
export type StageAgentAcquisitionMode =
  | 'inherit_pool'
  | PoolAgentAcquisitionMode;
export type ModelPoolScope = 'global' | 'workspace';

export interface ModelParameters {
  reasoningEffort?: string | null;
  thinkingMode?: string | null;
  temperature?: number | null;
  maxOutputTokens?: number | null;
  extra?: Record<string, unknown> | null;
}

export interface PriceWindowConfig {
  windowKey: string;
  timeZoneId: string;
  startLocalTime: string;
  endLocalTime: string;
  daysOfWeek: string[];
  isOffPeak: boolean;
  effectiveAtUtc?: string | null;
  expiresAtUtc?: string | null;
}

export interface UnifiedModel {
  sourceKind: ModelSourceKind;
  providerId: string;
  modelId: string;
  providerName: string;
  name: string;
  isAvailable: boolean;
  capabilityTags: string[];
  providerMaxConcurrent: number;
  maxConcurrent: number;
  priceWindows: PriceWindowConfig[];
}

export interface SystemCliTool {
  driver: CliDriver;
  name: string;
  supported: boolean;
  executable?: string | null;
  node?: string | null;
}

export interface CliProviderModel {
  modelId: string;
  name: string;
  enabled: boolean;
  source: CliModelSource;
  capabilityTags: string[];
  maxConcurrent: number;
  defaultParameters?: ModelParameters | null;
  priceWindows: PriceWindowConfig[];
}

export interface CliProvider {
  providerId: string;
  name: string;
  driver: CliDriver;
  executable?: string | null;
  node?: string | null;
  desktopAccount: boolean;
  isEnabled: boolean;
  maxConcurrent: number;
  models: CliProviderModel[];
  lastDiscoveredAtUtc?: string | null;
}

export interface ModelPoolMember {
  memberId: string;
  sourceKind: ModelSourceKind;
  providerId: string;
  modelId: string;
  priority: number;
  weight: number;
  maxConcurrent: number;
  enabled: boolean;
  parameters?: ModelParameters | null;
}

export interface ModelPool {
  poolId: string;
  scope: ModelPoolScope;
  name: string;
  description?: string | null;
  isSystem: boolean;
  isEnabled: boolean;
  allowCodeWrite: boolean;
  routingStrategy: ModelRoutingStrategy;
  agentAcquisitionMode: PoolAgentAcquisitionMode;
  maxConcurrent: number;
  excludedModelPatterns: string[];
  members: ModelPoolMember[];
  version: number;
  updatedAtUtc?: string | null;
}

export interface ModelPoolCandidatePreview {
  memberId: string;
  sourceKind: ModelSourceKind;
  providerId: string;
  modelId: string;
  maxConcurrent: number;
}

const enc = encodeURIComponent;

function send<T>(url: string, method = 'GET', data?: unknown): Promise<T> {
  return request<T>(url, {
    method,
    skipErrorHandler: true,
    ...(data === undefined ? {} : { data }),
  });
}

export function listUnifiedModelCatalog(): Promise<UnifiedModel[]> {
  return send<UnifiedModel[]>('/api/llm/model-catalog');
}

export function listCliProviders(): Promise<CliProvider[]> {
  return send<CliProvider[]>('/api/llm/cli-providers');
}

export function scanSystemCliTools(): Promise<SystemCliTool[]> {
  return send<SystemCliTool[]>('/api/llm/cli-providers/scan', 'POST');
}

export function getCliProvider(providerId: string): Promise<CliProvider> {
  return send<CliProvider>(`/api/llm/cli-providers/${enc(providerId)}`);
}

export function createCliProvider(body: CliProvider): Promise<CliProvider> {
  return send<CliProvider>('/api/llm/cli-providers', 'POST', body);
}

export function updateCliProvider(
  providerId: string,
  body: CliProvider,
): Promise<CliProvider> {
  return send<CliProvider>(
    `/api/llm/cli-providers/${enc(providerId)}`,
    'PUT',
    body,
  );
}

export function deleteCliProvider(providerId: string): Promise<void> {
  return send<void>(`/api/llm/cli-providers/${enc(providerId)}`, 'DELETE');
}

export function refreshCliProvider(providerId: string): Promise<CliProvider> {
  return send<CliProvider>(
    `/api/llm/cli-providers/${enc(providerId)}/refresh`,
    'POST',
  );
}

export function listGlobalModelPools(): Promise<ModelPool[]> {
  return send<ModelPool[]>('/api/llm/model-pools');
}

export function getGlobalModelPool(poolId: string): Promise<ModelPool> {
  return send<ModelPool>(`/api/llm/model-pools/${enc(poolId)}`);
}

export function createGlobalModelPool(body: ModelPool): Promise<ModelPool> {
  return send<ModelPool>('/api/llm/model-pools', 'POST', body);
}

export function updateGlobalModelPool(
  poolId: string,
  body: ModelPool,
): Promise<ModelPool> {
  return send<ModelPool>(
    `/api/llm/model-pools/${enc(poolId)}`,
    'PUT',
    body,
  );
}

export function deleteGlobalModelPool(poolId: string): Promise<void> {
  return send<void>(`/api/llm/model-pools/${enc(poolId)}`, 'DELETE');
}

export function listWorkspaceModelPools(
  workspaceId: string,
): Promise<ModelPool[]> {
  return send<ModelPool[]>(
    `/api/workspaces/${enc(workspaceId)}/model-pools`,
  );
}

export function getWorkspaceModelPool(
  workspaceId: string,
  poolId: string,
): Promise<ModelPool> {
  return send<ModelPool>(
    `/api/workspaces/${enc(workspaceId)}/model-pools/${enc(poolId)}`,
  );
}

export function createWorkspaceModelPool(
  workspaceId: string,
  body: ModelPool,
): Promise<ModelPool> {
  return send<ModelPool>(
    `/api/workspaces/${enc(workspaceId)}/model-pools`,
    'POST',
    body,
  );
}

export function updateWorkspaceModelPool(
  workspaceId: string,
  poolId: string,
  body: ModelPool,
): Promise<ModelPool> {
  return send<ModelPool>(
    `/api/workspaces/${enc(workspaceId)}/model-pools/${enc(poolId)}`,
    'PUT',
    body,
  );
}

export function deleteWorkspaceModelPool(
  workspaceId: string,
  poolId: string,
  expectedVersion: number,
): Promise<void> {
  return send<void>(
    `/api/workspaces/${enc(workspaceId)}/model-pools/${enc(poolId)}?expectedVersion=${enc(String(expectedVersion))}`,
    'DELETE',
  );
}

export function previewWorkspaceModelPoolCandidates(
  workspaceId: string,
  poolId: string,
): Promise<ModelPoolCandidatePreview[]> {
  return send<ModelPoolCandidatePreview[]>(
    `/api/workspaces/${enc(workspaceId)}/model-pools/${enc(poolId)}/candidates`,
  );
}

export function modelPoolError(cause: unknown): string {
  const e = cause as {
    data?: { error?: string };
    response?: { data?: { error?: string }; status?: number };
    status?: number;
  };
  const serverText = e?.response?.data?.error ?? e?.data?.error;
  if (typeof serverText === 'string' && serverText.trim()) {
    return serverText.trim();
  }
  const status = e?.response?.status ?? e?.status;
  if (status === 403) return '你没有修改权限，请联系管理员。';
  if (status === 404) return '找不到指定条目，请刷新列表。';
  if (status === 409) return '标识已存在或内容已变更，请刷新列表后重试。';
  if (status === 502) return '无法读取模型列表，请检查本机工具后重试。';
  if (status === 504) return '读取模型列表超时，请稍后重试。';
  return '暂时无法完成操作，请刷新后重试。';
}
