import { request } from '@umijs/max';
import { errorText } from '@/taskPresentation';
import type { WorkspaceAgentDto } from './api';

/** 本机工作节点的固定标识，与后端 DistributedNodesController 保持一致。 */
export const LOCAL_NODE_VALUE = 'local';

export type DistributedNodeState =
  | 'Offline'
  | 'Online'
  | 'Suspect'
  | 'Draining'
  | 'Fenced'
  | 'Revoked';

export interface DistributedNodeDto {
  nodeId: string;
  name: string;
  os?: string | null;
  capabilities: Record<string, string>;
  state: DistributedNodeState;
  lastHeartbeat?: string | null;
  generation: number;
  rttMs?: number | null;
  /** 节点心跳中的运行数。当前节点清单可能没有提供此项。 */
  activeRuns?: number | null;
  agentId?: string | null;
  selectable: boolean;
  draining: boolean;
}

export interface DistributedNodeListResponse {
  enabled: boolean;
  local: string;
  nodes: DistributedNodeDto[];
}

export interface DistributedNodePairResponse {
  joinCommand: string;
  expiresAt: string;
}

function nodesBaseUrl(workspaceId: string) {
  return `/api/workspaces/${encodeURIComponent(workspaceId)}/nodes`;
}

export async function listDistributedNodes(
  workspaceId: string,
): Promise<DistributedNodeListResponse> {
  return request<DistributedNodeListResponse>(nodesBaseUrl(workspaceId), {
    method: 'GET',
  });
}

export async function createDistributedNodePair(
  workspaceId: string,
): Promise<DistributedNodePairResponse> {
  return request<DistributedNodePairResponse>(`${nodesBaseUrl(workspaceId)}/pair`, {
    method: 'POST',
  });
}

export async function renameDistributedNode(
  workspaceId: string,
  nodeId: string,
  name: string,
): Promise<void> {
  await request<void>(
    `${nodesBaseUrl(workspaceId)}/${encodeURIComponent(nodeId)}/name`,
    {
      method: 'PUT',
      data: { name },
    },
  );
}

export async function setDistributedNodeDrain(
  workspaceId: string,
  nodeId: string,
  draining: boolean,
): Promise<void> {
  await request<void>(
    `${nodesBaseUrl(workspaceId)}/${encodeURIComponent(nodeId)}/drain`,
    {
      method: 'PUT',
      data: { draining },
    },
  );
}

export async function revokeDistributedNode(
  workspaceId: string,
  nodeId: string,
): Promise<void> {
  await request<void>(
    `${nodesBaseUrl(workspaceId)}/${encodeURIComponent(nodeId)}/revoke`,
    {
      method: 'POST',
    },
  );
}

export async function rebindAgentNode(
  workspaceId: string,
  agentId: string,
  nodeBinding: string,
  force = false,
): Promise<void> {
  if (force && nodeBinding !== LOCAL_NODE_VALUE) {
    throw new Error('强制解绑只能切换回本机。');
  }
  await request<void>(
    `${nodesBaseUrl(workspaceId)}/agents/${encodeURIComponent(agentId)}`,
    {
      method: 'PUT',
      data: force ? { nodeBinding, force } : { nodeBinding },
      skipErrorHandler: true,
    },
  );
}

export async function setTaskNodeOverride(
  workspaceId: string,
  taskId: string,
  nodeOverride: string | null,
): Promise<void> {
  await request<void>(
    `${nodesBaseUrl(workspaceId)}/tasks/${encodeURIComponent(taskId)}`,
    {
      method: 'PUT',
      data: { nodeOverride },
      skipErrorHandler: true,
    },
  );
}

// ─── 展示与选择辅助（纯函数）─────────────────────────────────────────────

export interface NodeStateMeta {
  label: string;
  badgeStatus: 'success' | 'warning' | 'error' | 'default';
  tagColor: string;
}

export function getNodeStateMeta(
  state: DistributedNodeState | string,
  draining = false,
): NodeStateMeta {
  if (state === 'Revoked') {
    return { label: '已吊销', badgeStatus: 'error', tagColor: 'red' };
  }
  if (draining || state === 'Draining') {
    return { label: '暂停派单', badgeStatus: 'warning', tagColor: 'orange' };
  }
  if (state === 'Online') {
    return { label: '在线', badgeStatus: 'success', tagColor: 'green' };
  }
  if (state === 'Suspect') {
    return { label: '疑似失联', badgeStatus: 'warning', tagColor: 'gold' };
  }
  if (state === 'Fenced') {
    return { label: '已隔离', badgeStatus: 'error', tagColor: 'volcano' };
  }
  return { label: '离线', badgeStatus: 'default', tagColor: 'default' };
}

const OS_DISPLAY_MAP: Record<string, string> = {
  linux: 'Linux',
  windows: 'Windows',
  macos: 'macOS',
  darwin: 'macOS',
};

export function formatNodeOsArch(
  node: Pick<DistributedNodeDto, 'os' | 'capabilities'>,
): string {
  const rawOs = (node.os || node.capabilities?.os || '').trim();
  const osLabel = rawOs ? (OS_DISPLAY_MAP[rawOs.toLowerCase()] ?? rawOs) : '';
  const arch = (node.capabilities?.arch || '').trim();
  if (osLabel && arch) return `${osLabel} / ${arch}`;
  if (osLabel) return osLabel;
  if (arch) return arch;
  return '未上报';
}

export function extractNodeCapabilityTags(
  capabilities?: Record<string, string> | null,
): string[] {
  if (!capabilities) return [];
  const tags: string[] = [];
  if (capabilities.shell) {
    tags.push(`终端: ${capabilities.shell}`);
  }
  if (capabilities.git?.toLowerCase() === 'true') {
    tags.push('Git');
  }
  for (const [key, value] of Object.entries(capabilities)) {
    if (key === 'os' || key === 'arch' || key === 'shell' || key === 'git') {
      continue;
    }
    if (!value) continue;
    tags.push(value.toLowerCase() === 'true' ? key : `${key}: ${value}`);
  }
  return tags;
}

export interface NodeSelectabilityOptions {
  canAdmin: boolean;
  currentAgentId?: string;
}

export function getNodeDisabledReason(
  node: DistributedNodeDto,
  options: NodeSelectabilityOptions,
): string | null {
  const isCurrentBinding = Boolean(
    options.currentAgentId && node.agentId === options.currentAgentId,
  );
  if (node.state === 'Revoked') return '已吊销';
  if (node.draining || node.state === 'Draining') return '暂停派单';
  if (node.agentId && !isCurrentBinding) return '已占用';
  if (node.state === 'Offline') return '离线';
  if (node.state === 'Suspect') return '疑似失联';
  if (node.state === 'Fenced') return '已隔离';
  if (!options.canAdmin) return '仅管理员可选';
  if (!node.selectable && !isCurrentBinding) return '暂不可用';
  return null;
}

export function isRemoteNodeSelectable(
  node: DistributedNodeDto,
  options: NodeSelectabilityOptions,
): boolean {
  return getNodeDisabledReason(node, options) === null;
}

export function agentNodeDriver(
  agent?: Pick<WorkspaceAgentDto, 'cliDriver' | 'cliInstallationId'>,
) {
  return agent?.cliDriver || (agent?.cliInstallationId ? 'unknown' : undefined);
}

/** 节点上报的是可执行文件名，反重力的驱动名和命令名不同。 */
export function missingNodeCli(
  node: DistributedNodeDto,
  cliDriver?: string,
): string | undefined {
  const driver = cliDriver?.trim().toLowerCase();
  if (!driver || driver === 'api') return;
  const key = driver === 'antigravity' ? 'agy' : driver;
  if (key === 'unknown') {
    return ['codex', 'agy'].some(
      (name) => node.capabilities?.[`cli.${name}`]?.toLowerCase() === 'true',
    ) ? undefined : '所需的命令行工具';
  }
  if (node.capabilities?.[`cli.${key}`]?.toLowerCase() === 'true') return;
  return key === 'codex' ? 'Codex' : key === 'agy' ? '反重力（AGY）' : driver;
}

/** 仅推荐具备所需工具的空闲节点，找不到时回到本机。 */
export function pickRecommendedNode(
  response: DistributedNodeListResponse,
  canAdmin: boolean,
  cliDriver?: string,
): string {
  const localValue = response.local || LOCAL_NODE_VALUE;
  if (!response.enabled || !canAdmin) {
    return localValue;
  }
  const candidates = response.nodes
    .filter((node) => isRemoteNodeSelectable(node, { canAdmin: true }) && !missingNodeCli(node, cliDriver))
    .sort(
      (a, b) =>
        (a.rttMs ?? Number.MAX_SAFE_INTEGER) -
        (b.rttMs ?? Number.MAX_SAFE_INTEGER),
    );
  return candidates[0]?.nodeId ?? localValue;
}

export function formatRelativeHeartbeat(
  isoTime?: string | null,
  nowMs: number = Date.now(),
): string {
  if (!isoTime) return '暂无心跳';
  const ts = new Date(isoTime).getTime();
  if (Number.isNaN(ts)) return '暂无心跳';
  const diffSec = Math.max(0, Math.floor((nowMs - ts) / 1000));
  if (diffSec < 60) return `${diffSec} 秒前`;
  const diffMin = Math.floor(diffSec / 60);
  if (diffMin < 60) return `${diffMin} 分钟前`;
  const diffHour = Math.floor(diffMin / 60);
  if (diffHour < 24) return `${diffHour} 小时前`;
  return `${Math.floor(diffHour / 24)} 天前`;
}

export function formatCountdownSeconds(remainingSeconds: number): string {
  if (remainingSeconds <= 0) return '已过期';
  const mins = Math.floor(remainingSeconds / 60);
  const secs = remainingSeconds % 60;
  if (mins > 0) {
    return `${mins} 分 ${String(secs).padStart(2, '0')} 秒`;
  }
  return `${secs} 秒`;
}

export function extractNodeApiError(err: unknown, fallback: string): string {
  if (err && typeof err === 'object') {
    const resp = (err as { response?: { data?: { message?: string } } }).response;
    if (resp?.data?.message) return errorText(resp.data.message, fallback);
    const data = (err as { data?: { message?: string } }).data;
    if (data?.message) return errorText(data.message, fallback);
  }
  return errorText(err, fallback);
}
