import { request } from '@umijs/max';
import type {
  CompactionPlan,
  StorageCleanupJob,
  StorageCleanupJobEvent,
  StorageCleanupPreview,
  StorageCleanupPreviewRequest,
  StorageDataClass,
  StorageDatabaseSpace,
  StorageInventoryRefreshStatus,
  StorageInventorySnapshot,
  StorageInventoryTrendPoint,
  StorageRetentionPolicy,
  StorageRetentionPolicyUpdateRequest,
} from './types';

// ── ADR-076 语义存储管理 API（同源 Core，登录态 Admin JWT 自动携带）──
// 注意：只消费缓存快照与有界估算；刷新是异步 202 请求，不阻塞 UI。

export async function getCompactionPlan(): Promise<CompactionPlan> {
  return request('/api/admin/storage/compaction/plan', { method: 'GET', skipErrorHandler: true });
}

export async function getStorageOverview(): Promise<StorageInventorySnapshot> {
  const data = await request<StorageInventorySnapshot>('/api/admin/storage/overview', { method: 'GET' });
  return {
    ...data,
    classes: data.classes.map(row => ({
      ...row,
      estimateState: wireEnum(row.estimateState, ['Estimating', 'Updated', 'Unavailable'] as const),
    })),
  };
}

export async function getStorageDataClasses(): Promise<StorageDataClass[]> {
  const data = await request<StorageDataClass[]>('/api/admin/storage/data-classes', { method: 'GET' });
  return data.map(row => ({
    ...row,
    safetyLevel: wireEnum(row.safetyLevel, ['Disposable', 'Derived', 'Evidence', 'UserData'] as const),
  }));
}

export async function getProtectedObjects(): Promise<string[]> {
  return request('/api/admin/storage/protected-objects', { method: 'GET' });
}

export async function requestInventoryRefresh(): Promise<StorageInventoryRefreshStatus> {
  return request('/api/admin/storage/inventory/refresh', { method: 'POST' });
}

export async function getInventoryTrend(days: number): Promise<StorageInventoryTrendPoint[]> {
  return request(`/api/admin/storage/inventory/history?days=${days}`, { method: 'GET' });
}

export async function getRetentionPolicy(): Promise<StorageRetentionPolicy> {
  return request('/api/admin/storage/retention-policy', { method: 'GET' });
}

export async function updateRetentionPolicy(
  req: StorageRetentionPolicyUpdateRequest,
): Promise<StorageRetentionPolicy> {
  return request('/api/admin/storage/retention-policy', { method: 'PUT', data: req });
}

export async function createCleanupPreview(
  req: StorageCleanupPreviewRequest,
): Promise<StorageCleanupPreview> {
  return request('/api/admin/storage/cleanup/previews', { method: 'POST', data: req });
}

export async function createCleanupJob(previewId: string): Promise<{ jobId: string }> {
  return request('/api/admin/storage/cleanup/jobs', {
    method: 'POST',
    data: { previewId, requestId: `web-${previewId}` },
  });
}

// MVC 默认按整数序列化枚举，顺序与 StorageAdministrationContracts.cs 一致。
function wireEnum<T extends string>(value: T | number, names: readonly T[]): T {
  const name = typeof value === 'number' ? names[value] : value;
  if (!names.includes(name)) throw new Error('存储服务返回了未知状态，请刷新后重试。');
  return name;
}

export async function listCleanupJobs(limit = 20): Promise<StorageCleanupJob[]> {
  const data = await request<StorageCleanupJob[]>(`/api/admin/storage/cleanup/jobs?limit=${limit}`, { method: 'GET' });
  return data.map(normalizeJob);
}

export async function getCleanupJob(jobId: string): Promise<StorageCleanupJob> {
  return normalizeJob(await request<StorageCleanupJob>(
    `/api/admin/storage/cleanup/jobs/${encodeURIComponent(jobId)}`, { method: 'GET', skipErrorHandler: true },
  ));
}

function normalizeJob(job: StorageCleanupJob): StorageCleanupJob {
  return {
    ...job,
    status: wireEnum(job.status, [
      'Queued', 'Running', 'PausedBusy', 'NeedsConfirmation', 'Cancelling',
      'Completed', 'Partial', 'Failed', 'Cancelled',
    ] as const),
  };
}

export async function cancelCleanupJob(jobId: string): Promise<void> {
  return request(`/api/admin/storage/cleanup/jobs/${jobId}/cancel`, { method: 'POST' });
}

export async function confirmCleanupJob(jobId: string): Promise<void> {
  return request(`/api/admin/storage/cleanup/jobs/${jobId}/confirm`, { method: 'POST' });
}

export async function getCleanupJobEvents(jobId: string): Promise<StorageCleanupJobEvent[]> {
  return request(`/api/admin/storage/cleanup/jobs/${jobId}/events`, { method: 'GET' });
}

export async function getDatabaseSpace(): Promise<StorageDatabaseSpace[]> {
  return request('/api/admin/storage/database-space', { method: 'GET' });
}

// ── 展示工具 ────────────────────────────────────────────────────

export function formatBytes(bytes?: number | null): string {
  if (bytes === null || bytes === undefined) return '—';
  if (bytes < 1024) return `${bytes} B`;
  const units = ['KB', 'MB', 'GB', 'TB'];
  let value = bytes;
  let unit = -1;
  do {
    value /= 1024;
    unit++;
  } while (value >= 1024 && unit < units.length - 1);
  return `${value >= 100 ? value.toFixed(0) : value.toFixed(1)} ${units[unit]}`;
}

export function formatCount(count?: number | null): string {
  if (count === null || count === undefined) return '—';
  if (count >= 100_000_000) return `${(count / 100_000_000).toFixed(1)} 亿`;
  if (count >= 10_000) return `${(count / 10_000).toFixed(1)} 万`;
  return count.toLocaleString('zh-CN');
}

export function formatUtc(iso?: string | null): string {
  if (!iso) return '—';
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return '—';
  return date.toLocaleString('zh-CN', { hour12: false });
}
