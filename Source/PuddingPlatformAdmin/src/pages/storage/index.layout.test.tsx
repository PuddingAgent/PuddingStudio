// ── 存储页 S3a 布局测试：首屏三行结构 + 其余内容进 Tabs ──────────────
//
// 为什么不测 scrollHeight / clientHeight：jsdom 没有布局引擎，两者恒为 0，
// 「首屏不滚动」在那里写出来必然假绿（恒真断言比没有断言更糟）。本文件只断言
// **结构位置**：谁必须在首屏容器里、谁只允许出现在 Tab 里、口径说明是否只挂在
// title 上。真实视口的一屏验证留给 S3b 的真实浏览器。
//
// 这些断言能区分「放错位置」：把 treemap 挪出首屏容器会让第 1 个用例红；
// 把口径说明放回正文会让第 2 个用例红；把 Tab 内容平铺回首页会让第 3 个用例红。

import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import * as React from 'react';
import { formatBytes } from './api';
import StoragePage from './index';

// ⚠️ 这里刻意用 `type X = import('./types').Y` 而不是 `import type { Y }`：
// 文件里出现 `jest.mock(` 时，@umijs/test 的 esbuild 转换器会先跑一遍 babel
// （只做 ESM→CJS，不剥类型），随后 esbuild 会因为「导入绑定被用在类型标注里」直接
// 抛 Cannot transform the imported binding。内联 import 类型不引入绑定，能通过。
type Snapshot = import('./types').StorageInventorySnapshot;
type DataClass = import('./types').StorageDataClass;
type RetentionPolicy = import('./types').StorageRetentionPolicy;
type DatabaseSpace = import('./types').StorageDatabaseSpace;
type CleanupJob = import('./types').StorageCleanupJob;

// rc-tabs 的指示条用 ResizeObserver 观测容器宽度；jsdom 没有这个 API。
if (!(globalThis as { ResizeObserver?: unknown }).ResizeObserver) {
  (globalThis as { ResizeObserver?: unknown }).ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
}

jest.mock('./api', () => {
  const actual = jest.requireActual('./api');
  return {
    ...actual,
    cancelCleanupJob: jest.fn(),
    confirmCleanupJob: jest.fn(),
    createCleanupPreview: jest.fn(),
    createCleanupJob: jest.fn(),
    getCompactionPlan: jest.fn(),
    getCleanupJob: jest.fn().mockRejectedValue(new Error('作业尚未可见')),
    getCleanupJobEvents: jest.fn(),
    getDatabaseSpace: jest.fn(),
    getInventoryTrend: jest.fn(),
    getProtectedObjects: jest.fn(),
    getRetentionPolicy: jest.fn(),
    getStorageDataClasses: jest.fn(),
    getStorageOverview: jest.fn(),
    listCleanupJobs: jest.fn(),
    requestInventoryRefresh: jest.fn(),
  };
});

const api = jest.requireMock('./api') as {
  getDatabaseSpace: jest.Mock;
  getInventoryTrend: jest.Mock;
  getProtectedObjects: jest.Mock;
  getRetentionPolicy: jest.Mock;
  getStorageDataClasses: jest.Mock;
  getStorageOverview: jest.Mock;
  listCleanupJobs: jest.Mock;
  createCleanupPreview: jest.Mock;
  createCleanupJob: jest.Mock;
  getCompactionPlan: jest.Mock;
  confirmCleanupJob: jest.Mock;
};

const snapshot: Snapshot = {
  snapshotId: 's-1',
  diskUsage: {
    measuredAtUtc: '2026-11-13T08:00:00Z', availableBytes: 1234567890, isPartial: false,
    directories: [
      { key: 'databases', displayName: '数据库目录', bytes: 3_000_000_000, files: 3 },
      { key: 'workspaces', displayName: '工作区', bytes: 2_000_000_000, files: 3 },
      { key: 'fulltext-index', displayName: '全文索引', bytes: 400_000_000, files: 50 },
    ],
  },
  revision: 7,
  schemaVersion: 1,
  capturedAtUtc: '2026-11-13T08:00:00Z',
  updatedAtUtc: '2026-11-13T08:00:00Z',
  databases: [
    {
      databaseId: 'platform',
      displayName: '平台库',
      relativePath: 'platform.db',
      mainBytes: 3_000_000_000,
      walBytes: 0,
      sharedMemoryBytes: 0,
      totalBytes: 3_000_000_000,
      pageSizeBytes: 4096,
      pageCount: 732_422,
      freePageCount: 50_000,
      reusableFreeBytes: 204_800_000,
    },
    {
      databaseId: 'fulltext-index',
      displayName: '全文检索索引',
      relativePath: 'index',
      mainBytes: 400_000_000,
      walBytes: 0,
      sharedMemoryBytes: 0,
      totalBytes: 400_000_000,
      pageSizeBytes: 0,
      pageCount: 0,
      freePageCount: 0,
      reusableFreeBytes: 0,
    },
  ],
  classes: [
    {
      targetId: 'diagnostics.telemetry-raw',
      displayName: '遥测原始数据',
      estimatedBytes: 800_000_000,
      estimatedRows: 1_730_155,
      estimateState: 'Updated',
      updatedAtUtc: '2026-11-13T08:00:00Z',
    },
    {
      targetId: 'evidence.conversation-events',
      displayName: '会话事件证据',
      estimatedBytes: 1_500_000_000,
      estimatedRows: 4_000_480,
      estimateState: 'Updated',
      updatedAtUtc: '2026-11-13T08:00:00Z',
    },
    {
      targetId: 'storage.redundant-indexes',
      displayName: '冗余索引',
      estimatedBytes: 200_000_000,
      estimatedRows: 0,
      estimateState: 'Updated',
      updatedAtUtc: '2026-11-13T08:00:00Z',
    },
  ],
  isRefreshing: false,
  warnings: [],
};

const dataClasses: DataClass[] = [
  {
    targetId: 'diagnostics.telemetry-raw',
    displayName: '遥测原始数据',
    description: '性能遥测原始事件',
    safetyLevel: 'Disposable',
    safetyLevelName: '可丢弃',
    catalogVersion: 3,
    manualCleanupAllowed: true,
    automaticCleanupAllowed: true,
    protected: false,
    requiresRollupBeforeAutomatic: false,
  },
  {
    targetId: 'evidence.conversation-events',
    displayName: '会话事件证据',
    description: '会话事件日志',
    safetyLevel: 'Evidence',
    safetyLevelName: '证据',
    catalogVersion: 3,
    manualCleanupAllowed: false,
    automaticCleanupAllowed: true,
    protected: true,
    requiresRollupBeforeAutomatic: false,
  },
  {
    targetId: 'storage.redundant-indexes',
    displayName: '冗余索引',
    description: '重复与孤儿索引',
    safetyLevel: 'Derived',
    safetyLevelName: '可重建',
    catalogVersion: 3,
    manualCleanupAllowed: true,
    automaticCleanupAllowed: false,
    protected: false,
    requiresRollupBeforeAutomatic: false,
  },
];

const policy: RetentionPolicy = {
  policyRevision: 2,
  automaticCleanupEnabled: true,
  runIntervalHours: 24,
  startupDelaySeconds: 60,
  targets: [],
  warnings: [],
};

const databaseSpaces: DatabaseSpace[] = [
  {
    key: 'platform',
    displayName: '平台库',
    databaseFile: 'platform.db',
    exists: true,
    fileBytes: 3_000_000_000,
    pageSize: 4096,
    pageCount: 732_422,
    perTableAvailable: true,
    spaceSource: 'dbstat',
    dataClasses: [
      {
        targetId: 'diagnostics.telemetry-raw',
        displayName: '遥测原始数据',
        safetyLevel: 'Disposable',
        manualCleanupAllowed: true,
        bytes: 800_000_000,
        pages: 195_313,
        tables: ['telemetry_metric_events'],
      },
      {
        targetId: 'evidence.conversation-events',
        displayName: '会话事件证据',
        safetyLevel: 'Evidence',
        manualCleanupAllowed: false,
        bytes: 1_500_000_000,
        pages: 366_211,
        tables: ['conversation_events'],
      },
    ],
  },
];

const jobs: CleanupJob[] = [];

// 只声明用得到的那一个方法：这里不能写 ReturnType<typeof render>——
// 同一个文件里有 jest.mock(，类型标注引用导入绑定会被 esbuild 直接拒掉（见文件头注释）。
let rendered: { unmount: () => void } | null = null;

// 显式卸载：页面装载时会起一个 30 s 的概览轮询定时器，靠自动 cleanup 也能清，
// 但显式 unmount 让「本用例到底留下了什么」不依赖 RTL 的隐式行为。
afterEach(() => {
  rendered?.unmount();
  rendered = null;
});

/** 把首屏容器与「首屏之外」分开取：结构断言的判据只能是「在哪棵子树里」。 */
async function renderPage() {
  rendered = render(<StoragePage />);
  const firstScreen = await screen.findByTestId('storage-first-screen');
  await waitFor(() => {
    expect(within(firstScreen).getAllByTestId('treemap-cell').length).toBeGreaterThan(0);
    expect(within(firstScreen).getAllByTestId('stacked-row').length).toBeGreaterThan(0);
  });
  return firstScreen;
}

describe('存储页首屏结构（S3a）', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    api.getStorageOverview.mockResolvedValue(snapshot);
    api.getStorageDataClasses.mockResolvedValue(dataClasses);
    api.getProtectedObjects.mockResolvedValue(['会话事件证据：受 ADR-076 保护']);
    api.getRetentionPolicy.mockResolvedValue(policy);
    api.getInventoryTrend.mockResolvedValue([]);
    api.listCleanupJobs.mockResolvedValue(jobs);
    api.getDatabaseSpace.mockResolvedValue(databaseSpaces);
  });

  it('首屏包含指标、目录占用、回收入口和图表，趋势与报表放在页签中', async () => {
    const firstScreen = await renderPage();

    // 行1：四个指标格都在首屏容器内。
    for (const testId of ['metric-total', 'metric-databases', 'metric-available', 'metric-reusable']) {
      expect(within(firstScreen).getByTestId(testId)).toBeTruthy();
    }

    // 行2：treemap 与每库堆叠条都在首屏容器内（renderPage 已等到它们出现）。
    expect(within(firstScreen).queryAllByTestId('treemap-cell').length).toBeGreaterThan(1);
    expect(within(firstScreen).queryAllByTestId('stacked-row').length).toBeGreaterThan(0);

    // 三种操作分离，独立检查，不能把它们的大小相加。
    expect(
      within(firstScreen)
        .getAllByTestId('reclaim-item')
        .map((element) => element.getAttribute('data-segment-key')),
    ).toEqual(['files', 'vacuum', 'retention']);

    // 趋势图在文档里（默认页签就是它），但**不能**在首屏容器里 —— 这一条能抓「又挪回首屏」。
    expect(within(firstScreen).queryByTestId('storage-tab-trend')).toBeNull();
    expect(screen.getByTestId('storage-tab-trend')).toBeTruthy();

    // 分类报表默认不渲染（非当前页签 + destroyOnHidden）。
    expect(screen.queryByTestId('storage-tab-report')).toBeNull();
    expect(within(firstScreen).queryByTestId('storage-tab-report')).toBeNull();

    // 首屏里不应出现报表表格的表头列名，否则说明报表被平铺回了首屏。
    expect(within(firstScreen).queryByText('占类合计')).toBeNull();
    expect(within(firstScreen).queryByText('分类统计报表')).toBeNull();
  });

  it('目录总量包含工作区且不重复计算数据库和索引，分类合计不冒充可释放空间', async () => {
    const firstScreen = await renderPage();
    expect(within(firstScreen).getByTestId('metric-total').textContent).toContain(formatBytes(5_400_000_000));
    expect(within(firstScreen).getByTestId('metric-available').textContent).toContain(formatBytes(1_234_567_890));
    expect(within(firstScreen).getByTestId('directory-breakdown').textContent).toContain('工作区');
    expect(firstScreen.textContent).not.toContain('保留策略可清理');
    expect(firstScreen.textContent).not.toContain(formatBytes(2_500_000_000));
  });

  it('五个页签的内容默认不在首屏，切到对应页签后才出现（可清理的勾选入口全程可达）', async () => {
    const firstScreen = await renderPage();

    // 默认页签是「趋势」：可清理的勾选框还不存在。
    expect(screen.queryByRole('checkbox')).toBeNull();
    for (const testId of [
      'storage-tab-trend',
      'storage-tab-report',
      'storage-tab-database',
      'storage-tab-cleanup',
      'storage-tab-protected',
    ]) {
      expect(within(firstScreen).queryByTestId(testId)).toBeNull();
    }

    // 切到「可清理」：勾选框、预览按钮（禁用态）都从 Tab 里出现。
    fireEvent.click(screen.getByRole('tab', { name: '可清理' }));
    const cleanupTab = await screen.findByTestId('storage-tab-cleanup');
    const checkboxes = within(cleanupTab).getAllByRole('checkbox');
    expect(checkboxes.length).toBeGreaterThan(0);
    const previewButton = screen.getByRole('button', { name: /预览所选/ }) as HTMLButtonElement;
    expect(previewButton.disabled).toBe(true);

    // 勾选一个类型 → 预览按钮变为可用（清理入口在 Tab 里仍然可达）。
    fireEvent.click(checkboxes[0]);
    await waitFor(() => {
      expect((screen.getByRole('button', { name: /预览所选/ }) as HTMLButtonElement).disabled).toBe(
        false,
      );
    });

    // 切回「趋势」后，可清理页签被销毁（destroyOnHidden），不会在后台撑高页面。
    fireEvent.click(screen.getByRole('tab', { name: '趋势' }));
    await waitFor(() => {
      expect(screen.queryByTestId('storage-tab-cleanup')).toBeNull();
    });
  });

  it('分类报表与数据库占用（含 DatabaseSpacePanel）分别在各自页签里，页头刷新/策略入口保留', async () => {
    await renderPage();

    // 页头两个入口（刷新估算 / 策略设置）仍然存在。
    expect(screen.getByRole('button', { name: /刷新估算/ })).toBeTruthy();
    expect(screen.getByRole('button', { name: /策略设置/ })).toBeTruthy();

    fireEvent.click(screen.getByRole('tab', { name: '分类报表' }));
    const reportTab = await screen.findByTestId('storage-tab-report');
    expect(within(reportTab).getByText('分类统计报表')).toBeTruthy();
    expect(within(reportTab).getAllByText('占类合计').length).toBeGreaterThan(0);

    fireEvent.click(screen.getByRole('tab', { name: '数据库占用' }));
    const databaseTab = await screen.findByTestId('storage-tab-database');
    expect(within(databaseTab).getByText('数据库文件大小（含 WAL）')).toBeTruthy();
    // DatabaseSpacePanel 自带「点按钮才测量」的入口，说明它被整体搬进 Tab 而没有被改写。
    expect(within(databaseTab).getByRole('button', { name: /查看数据库占用/ })).toBeTruthy();
  });

  it('快捷操作分离记录和索引，排除受保护内容且不自动执行', async () => {
    api.createCleanupPreview.mockResolvedValue({ targets: [], warnings: [], hasCandidates: false });
    await renderPage();
    fireEvent.click(screen.getByRole('button', { name: '预览失效索引' }));
    await waitFor(() => expect(api.createCleanupPreview).toHaveBeenCalledWith({
      targetIds: ['storage.redundant-indexes'], olderThanDays: 14,
    }));
    fireEvent.click(await screen.findByText('返回调整范围'));
    fireEvent.click(screen.getByText('预览旧记录'));
    await waitFor(() => expect(api.createCleanupPreview).toHaveBeenLastCalledWith({
      targetIds: ['diagnostics.telemetry-raw'], olderThanDays: 14,
    }));
    expect(api.createCleanupJob).not.toHaveBeenCalled();
  });

  it('日志与缓存按最新目录预览，不包含错误日志，即使最新快照缺少缓存', async () => {
    const files = ['diagnostics.logs.verbose', 'browser.code-cache', 'diagnostics.logs.error'];
    api.getStorageDataClasses.mockResolvedValue([...dataClasses, ...files.map(targetId => ({ ...dataClasses[0], targetId }))]);
    api.createCleanupPreview.mockResolvedValue({ targets: [{ targetId: 'browser.code-cache', displayName: '网页缓存',
      estimatedCandidateRows: 2, estimatedBytes: 4096 }], warnings: [], hasCandidates: true });
    await renderPage();
    fireEvent.click(screen.getByText('预览文件和大小'));
    await waitFor(() => expect(api.createCleanupPreview).toHaveBeenCalledWith({ targetIds: files.slice(0, 2), olderThanDays: 14 }));
    expect(await screen.findByText(/预计移除文件约 4.0 KB/)).toBeTruthy();
    expect(api.createCleanupJob).not.toHaveBeenCalled();
  });

  it.each([
    ['runtime.cli-session-bindings', '预览临时目录'],
    ['storage.incremental-vacuum', '预览增量回收'],
    ['diagnostics.event-outbox', '预览旧记录'],
  ])('显式开放 %s 后必须勾选并再次确认，不接受其他目标', async (targetId, label) => {
    api.getStorageDataClasses.mockResolvedValue([targetId, 'crafts', 'panels', 'output', 'diagnostics.conversation']
      .map(id => ({ ...dataClasses[0], targetId: id })));
    api.createCleanupPreview.mockResolvedValue({ previewId: 'frozen', catalogVersion: 3,
      expiresAtUtc: new Date(Date.now() + 60000).toISOString(), warnings: [], hasCandidates: true,
      targets: [{ targetId, displayName: '本次回收', estimatedCandidateRows: 1, estimatedBytes: 4096 }] });
    api.createCleanupJob.mockResolvedValue({ jobId: 'accepted' });
    await renderPage();
    fireEvent.click(screen.getByText(label));
    const next = await screen.findByRole('button', { name: '核对并继续' });
    expect(api.createCleanupPreview).toHaveBeenCalledWith({ targetIds: [targetId], olderThanDays: 14 });
    expect((next as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByRole('checkbox', { name: /我已核对/ }));
    fireEvent.click(next);
    expect(api.createCleanupJob).not.toHaveBeenCalled();
    fireEvent.click(screen.getByText('确认执行'));
    await screen.findByTestId('storage-tab-cleanup');
    expect(api.createCleanupJob).toHaveBeenCalledTimes(1);
    expect(api.createCleanupJob).toHaveBeenCalledWith('frozen');
  });

  it('预览过期不允许勾选或提交', async () => {
    api.createCleanupPreview.mockResolvedValue({ previewId: 'expired', catalogVersion: 3, expiresAtUtc: '2000-01-01',
      targets: [{ targetId: dataClasses[0].targetId, estimatedCandidateRows: 5 }], warnings: [], hasCandidates: true });
    await renderPage();
    fireEvent.click(screen.getByText('预览旧记录'));
    expect(await screen.findByText(/预览已过期/)).toBeTruthy();
    expect(screen.queryByText('核对并继续')).toBeNull();
    expect(api.createCleanupJob).not.toHaveBeenCalled();
  });

  it('离线压缩只检查条件，空间不足时不显示可执行命令', async () => {
    api.getCompactionPlan.mockResolvedValue({ freePageBytes: 2, availableBytes: 10, requiredBytes: 20, command: 'do-not-execute' });
    await renderPage();
    fireEvent.click(screen.getByText('检查压缩条件'));
    expect(await screen.findByText(/临时空间至少需要/)).toBeTruthy();
    expect(screen.queryByText('do-not-execute')).toBeNull();
    expect(api.createCleanupPreview).not.toHaveBeenCalled();
    expect(api.createCleanupJob).not.toHaveBeenCalled();
  });
});

// database-space 是「逐表测量」，Core 刚重启时首次请求会失败。这两个用例锁住
// 「失败不许静默留空态」：一个锁自动重试一次，一个锁可见错误 + 手动重新测量。
describe('各库构成的冷启动恢复（首屏不静默留空）', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    // clearAllMocks 只清 calls，**不清 once 队列**：上一条用例若提前失败，
    // 残留的 mockResolvedValueOnce 会被这一条消费，制造与产品无关的假红/假绿。
    api.getDatabaseSpace.mockReset();
    api.getStorageOverview.mockResolvedValue(snapshot);
    api.getStorageDataClasses.mockResolvedValue(dataClasses);
    api.getProtectedObjects.mockResolvedValue([]);
    api.getRetentionPolicy.mockResolvedValue(policy);
    api.getInventoryTrend.mockResolvedValue([]);
    api.listCleanupJobs.mockResolvedValue(jobs);
  });

  it('首次失败会自动重试一次，成功后显示各库构成而不是空态', async () => {
    api.getDatabaseSpace
      .mockRejectedValueOnce(new Error('cold start'))
      .mockResolvedValueOnce(databaseSpaces);

    rendered = render(<StoragePage />);
    const firstScreen = await screen.findByTestId('storage-first-screen');

    await waitFor(
      () => {
        expect(within(firstScreen).queryAllByTestId('stacked-row').length).toBeGreaterThan(0);
      },
      { timeout: 4000 },
    );
    expect(api.getDatabaseSpace).toHaveBeenCalledTimes(2);
    expect(screen.queryByTestId('stacked-bars-error')).toBeNull();
  });

  it('两次都失败时给出可见错误与重新测量入口，点击后恢复', async () => {
    api.getDatabaseSpace.mockRejectedValue(new Error('cold start'));

    rendered = render(<StoragePage />);
    const firstScreen = await screen.findByTestId('storage-first-screen');

    await waitFor(() => expect(screen.getByTestId('stacked-bars-error')).toBeTruthy(), {
      timeout: 4000,
    });

    api.getDatabaseSpace.mockResolvedValueOnce(databaseSpaces);
    fireEvent.click(screen.getByRole('button', { name: '重新测量' }));

    await waitFor(
      () => {
        expect(within(firstScreen).queryAllByTestId('stacked-row').length).toBeGreaterThan(0);
      },
      { timeout: 4000 },
    );
    expect(screen.queryByTestId('stacked-bars-error')).toBeNull();
  });
});
