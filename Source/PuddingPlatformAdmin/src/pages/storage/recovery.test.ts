import {
  canClean,
  dailyDelta,
  diskBytes,
  GiB,
  matchesPreview,
  measuredAfter,
  storageHealth,
} from './recovery';
import type {
  StorageCleanupPreview,
  StorageDataClass,
  StorageDiskUsage,
  StorageInventorySnapshot,
} from './types';

const disk = (bytes: number): StorageDiskUsage => ({
  directories: [{ key: 'runtime', displayName: '运行时文件', bytes, files: 1 }],
  measuredAtUtc: '2026-12-30T00:00:00Z',
  availableBytes: 20 * GiB,
  isPartial: false,
});

it('12 和 15 GiB 严格按方案取大于，低磁盘可用、单日净增和库内告警独立生效', () => {
  expect(storageHealth(disk(12 * GiB), []).reasons).toHaveLength(0);
  expect(storageHealth(disk(12 * GiB + 1), []).reasons).toHaveLength(1);
  expect(storageHealth(disk(15 * GiB), []).critical).toBe(false);
  expect(storageHealth(disk(15 * GiB + 1), []).critical).toBe(true);
  expect(storageHealth({ ...disk(1), availableBytes: 0 }, []).critical).toBe(
    true,
  );
  expect(
    storageHealth(
      disk(1),
      [
        {
          displayName: '库',
          freePageCount: 21,
          pageCount: 100,
          walBytes: GiB,
        } as StorageInventorySnapshot['databases'][number],
      ],
      GiB + 1,
    ).reasons,
  ).toHaveLength(3);
});

it('历史只用约 24 小时前的完整目录总量，忽略分类重叠和不完整点', () => {
  const point = {
    capturedAtUtc: '2026-12-29T00:00:00Z',
    classBytes: { a: 123 },
    databaseTotalBytes: 30,
  };
  expect(dailyDelta(disk(900), [point])).toBeUndefined();
  expect(dailyDelta(disk(900), [{ ...point, diskTotalBytes: 700 }])).toBe(200);
  expect(
    dailyDelta({ ...disk(900), isPartial: true }, [
      { ...point, diskTotalBytes: 700 },
    ]),
  ).toBeUndefined();
  expect(
    dailyDelta(disk(900), [
      { ...point, capturedAtUtc: '2026-12-28', diskTotalBytes: 700 },
    ]),
  ).toBeUndefined();
});

it('缺少终态时间、旧统计、刷新中和不完整统计都不能用于作业后对比', () => {
  const before = disk(100);
  const current = {
    diskUsage: { ...disk(50), measuredAtUtc: '2026-12-31T08:00:00Z' },
  } as StorageInventorySnapshot;
  const finished = '2026-12-31T07:00:00Z';
  expect(measuredAfter(before, current)).toBeUndefined();
  expect(
    measuredAfter(before, { ...current, diskUsage: before }, finished),
  ).toBeUndefined();
  expect(
    measuredAfter(before, { ...current, isRefreshing: true }, finished),
  ).toBeUndefined();
  expect(
    measuredAfter(
      before,
      { ...current, diskUsage: { ...current.diskUsage!, isPartial: true } },
      finished,
    ),
  ).toBeUndefined();
  expect(diskBytes(measuredAfter(before, current, finished))).toBe(50);
});

const target = {
  targetId: 'diagnostics.event-outbox',
  catalogVersion: 2,
  manualCleanupAllowed: true,
  protected: false,
  safetyLevel: 'Disposable',
} as StorageDataClass;
it('未知目标、用户材料、证据和受保护项即便错误开启手动权限也不可选', () => {
  for (const targetId of [
    'crafts',
    'panels',
    'output',
    'runtime.unknown',
    'diagnostics.messages',
    'evidence.conversation-events',
  ]) {
    expect(canClean({ ...target, targetId })).toBe(false);
  }
  expect(canClean({ ...target, protected: true })).toBe(false);
  expect(canClean({ ...target, safetyLevel: 'UserData' })).toBe(false);
  expect(canClean({ ...target, safetyLevel: 'Evidence' })).toBe(false);
  expect(canClean({ ...target, manualCleanupAllowed: false })).toBe(false);
});

it('仅完整、同版本、仍有候选的原始预览可以提交', () => {
  const preview = {
    previewId: 'p',
    catalogVersion: 2,
    hasCandidates: true,
    targets: [{ targetId: target.targetId, estimatedCandidateRows: 3 }],
  } as StorageCleanupPreview;
  const ids = [target.targetId];
  expect(matchesPreview(preview, ids, [target])).toBe(true);
  expect(matchesPreview(preview, [...ids, 'runtime.ptc-stale'], [target])).toBe(
    false,
  );
  expect(matchesPreview({ ...preview, catalogVersion: 3 }, ids, [target])).toBe(
    false,
  );
  expect(
    matchesPreview(
      { ...preview, targets: [...preview.targets, ...preview.targets] },
      ids,
      [target],
    ),
  ).toBe(false);
  expect(
    matchesPreview({ ...preview, hasCandidates: false }, ids, [target]),
  ).toBe(false);
  expect(matchesPreview(preview, ids, [{ ...target, protected: true }])).toBe(
    false,
  );
});
