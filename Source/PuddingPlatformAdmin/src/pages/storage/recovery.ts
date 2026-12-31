import type {
  StorageCleanupPreview,
  StorageDataClass,
  StorageDiskUsage,
  StorageInventorySnapshot,
  StorageInventoryTrendPoint,
} from './types';

// 仅预览目录显式开放的已知类型，浏览器不提交路径或 SQL。
const targetGroups = {
  files: [
    'diagnostics.logs.verbose',
    'browser.code-cache',
    'browser.http-cache',
  ],
  temporary: ['runtime.cli-session-bindings', 'runtime.ptc-stale'],
  vacuum: ['storage.incremental-vacuum'],
  history: [
    'diagnostics.debug-payload',
    'diagnostics.telemetry-raw',
    'diagnostics.context-layer-raw',
    'diagnostics.runtime-activity',
    'diagnostics.event-outbox',
    'diagnostics.agent-runs',
  ],
  indexes: ['storage.redundant-indexes', 'code-index.obsolete-scopes'],
  manual: ['diagnostics.logs.error', 'diagnostics.rollups'],
};

export const inGroup = (id: string, group: keyof typeof targetGroups) =>
  targetGroups[group].includes(id);

export const isFileTarget = (id: string) =>
  inGroup(id, 'files') ||
  inGroup(id, 'temporary') ||
  id === 'diagnostics.logs.error';

export function canClean(target?: StorageDataClass) {
  return (
    target?.manualCleanupAllowed === true &&
    target.protected === false &&
    (target.safetyLevel === 'Disposable' || target.safetyLevel === 'Derived') &&
    Object.values(targetGroups).some((group) => group.includes(target.targetId))
  );
}

export function matchesPreview(
  preview: StorageCleanupPreview,
  requested: string[],
  catalog: StorageDataClass[],
) {
  const ids = new Set(preview.targets.map((t) => t.targetId));
  return (
    !!preview.previewId &&
    preview.hasCandidates &&
    preview.targets.some((t) => t.estimatedCandidateRows > 0) &&
    ids.size === requested.length &&
    ids.size === preview.targets.length &&
    requested.every(
      (id) =>
        ids.has(id) &&
        catalog.some(
          (target) =>
            target.targetId === id &&
            target.catalogVersion === preview.catalogVersion &&
            canClean(target),
        ),
    )
  );
}

export const GiB = 1024 ** 3;
export const diskBytes = (disk?: StorageDiskUsage | null) =>
  disk?.directories.reduce((sum, item) => sum + item.bytes, 0);

// 仅用完整目录总量计算净增。
export function dailyDelta(
  disk: StorageDiskUsage,
  trend: StorageInventoryTrendPoint[],
) {
  if (disk.isPartial) return;
  const yesterday = Date.parse(disk.measuredAtUtc) - 86400000;
  let distance = 3600000;
  let prior: number | undefined;
  for (const point of trend) {
    const gap = Math.abs(Date.parse(point.capturedAtUtc) - yesterday);
    if (point.diskTotalBytes != null && gap <= distance) {
      prior = point.diskTotalBytes;
      distance = gap;
    }
  }
  return prior == null ? undefined : (diskBytes(disk) ?? 0) - prior;
}

export function storageHealth(
  disk: StorageDiskUsage,
  databases: StorageInventorySnapshot['databases'],
  delta?: number,
) {
  const total = diskBytes(disk) ?? 0;
  const critical =
    total > 15 * GiB ||
    (disk.availableBytes != null && disk.availableBytes < 20 * GiB);
  const reasons: string[] = [];
  if (total > 15 * GiB) reasons.push('目录占用超过 15 GiB');
  else if (total > 12 * GiB) reasons.push('目录占用超过 12 GiB');
  if (disk.availableBytes != null && disk.availableBytes < 20 * GiB)
    reasons.push('磁盘可用空间不足 20 GiB');
  if (delta != null && delta > GiB) reasons.push('近一天增长超过 1 GiB');
  for (const db of databases) {
    if (db.pageCount && db.freePageCount > db.pageCount * 0.2)
      reasons.push(db.displayName + '空闲页超过 20%');
    if (db.walBytes > GiB / 4)
      reasons.push(db.displayName + '写入日志超过 256 MiB');
  }
  return { critical, reasons };
}

export function measuredAfter(
  before: StorageDiskUsage | null | undefined,
  snapshot: StorageInventorySnapshot | null,
  finishedAt?: string | null,
) {
  const current = snapshot?.diskUsage;
  if (!finishedAt || !current || current.isPartial || snapshot?.isRefreshing)
    return;
  const time = Date.parse(current.measuredAtUtc);
  return time >= Date.parse(finishedAt) &&
    (!before || time > Date.parse(before.measuredAtUtc))
    ? current
    : undefined;
}
