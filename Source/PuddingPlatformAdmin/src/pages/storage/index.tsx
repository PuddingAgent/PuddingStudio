import { errorContent } from '@/components/RecoveryMessage';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  Alert,
  Button,
  Card,
  Checkbox,
  Col,
  Popconfirm,
  Progress,
  Row,
  Segmented,
  Select,
  Space,
  Spin,
  Table,
  Tabs,
  Tag,
  Tooltip,
  Typography,
  message,
} from 'antd';
import type { ColumnsType } from 'antd/es/table';
import {
  ClearOutlined,
  DatabaseOutlined,
  EyeOutlined,
  ReloadOutlined,
  SafetyCertificateOutlined,
  SettingOutlined,
} from '@ant-design/icons';
import { PageContainer } from '@ant-design/pro-components';
import {
  cancelCleanupJob,
  confirmCleanupJob,
  createCleanupPreview,
  formatBytes,
  formatCount,
  formatUtc,
  getCleanupJob,
  getDatabaseSpace,
  getInventoryTrend,
  getProtectedObjects,
  getRetentionPolicy,
  getStorageDataClasses,
  getStorageOverview,
  listCleanupJobs,
  requestInventoryRefresh,
} from './api';
import type {
  StorageCleanupJob,
  StorageCleanupJobStatus,
  StorageCleanupPreview,
  StorageDataClass,
  StorageDatabaseSpace,
  StorageInventoryClass,
  StorageInventorySnapshot,
  StorageInventoryTrendPoint,
  StorageRetentionPolicy,
} from './types';
import { StorageTrendChart, classColor } from './StorageOverviewCharts';
import { DirectoryBreakdown } from './DirectoryBreakdown';
import { SpaceRecovery } from './SpaceRecovery';
import { AuditDialog, CleanupResults, type CleanupRun } from './CleanupResults';
import { canClean, diskBytes, inGroup, isFileTarget, matchesPreview, measuredAfter } from './recovery';
import { StoragePolicyDrawer } from './StoragePolicyDrawer';
import { CleanupPreviewModal } from './CleanupPreviewModal';
import { DatabaseSpacePanel } from './DatabaseSpacePanel';
import { StorageStackedBars, type StackedBarRow } from './StorageStackedBars';
import { StorageTreemap, type StorageTreemapDatum } from './StorageTreemap';
import {
  AUTO_CLEANUP_HINT,
  AUTO_CLEANUP_SCHEDULING_NOTE,
  AUTO_CLEANUP_TAG_COLOR,
  resolveAutoCleanupState,
  resolveEffectiveRetention,
} from './autoCleanupState';
import type { AutoCleanupState, EffectiveRetention } from './autoCleanupState';

// ── ADR-076 Web 存储管理页 ─────────────────────────────────────
// 首屏只读缓存快照；刷新是异步 202 请求（页面保持可交互）；
// 全部数量/字节均为约数（≈），最终清理以作业结果为准。

const JOB_STATUS_TAG: Record<StorageCleanupJobStatus, { color: string; text: string }> = {
  Queued: { color: 'default', text: '排队中' },
  Running: { color: 'processing', text: '执行中' },
  PausedBusy: { color: 'warning', text: '等待空闲' },
  NeedsConfirmation: { color: 'warning', text: '待确认' },
  Cancelling: { color: 'warning', text: '取消中' },
  Completed: { color: 'success', text: '已完成' },
  Partial: { color: 'gold', text: '部分完成' },
  Failed: { color: 'error', text: '失败' },
  Cancelled: { color: 'default', text: '已取消' },
};

const OLDER_THAN_OPTIONS = [
  { value: 7, label: '早于 7 天' },
  { value: 14, label: '早于 14 天' },
  { value: 30, label: '早于 30 天' },
  { value: 90, label: '早于 90 天' },
];

const HEADLINE_TOTAL_NOTE = '后台分批统计数据目录内的文件大小，忽略链接。数据库、工作区和缓存各计一次。';
const DATABASE_ONLY_NOTE = '已识别数据库的主文件、写入日志和共享内存，目录统计还包含其他文件。';
const REUSABLE_PAGE_NOTE = '已删除数据留下的空闲页，后续写入可以复用，尚未归还磁盘。';
const TREEMAP_NOTE = '根据抽样估算各分类的相对大小，可能重叠或偏高，不能用来估算可释放空间。';
const STACKED_NOTE = '每条表示该库已统计分类的构成，右侧为文件大小。';

/** 首屏指标格：一个数字 + 一行短标签；完整口径只放在 title 里。 */
const MetricCell: React.FC<{
  testId: string;
  label: string;
  value: string;
  note: string;
  hint: string;
}> = ({ testId, label, value, note, hint }) => (
  <Card size="small" styles={{ body: { padding: 12 } }}>
    <div data-testid={testId} style={{ display: 'grid', gap: 2 }}>
      <Typography.Text type="secondary" style={{ fontSize: 12 }}>
        {label}
      </Typography.Text>
      <span title={hint} style={{ fontSize: 22, fontWeight: 600, lineHeight: 1.2, cursor: 'help' }}>
        {value}
      </span>
      <Typography.Text type="secondary" style={{ fontSize: 12 }}>
        {note}
      </Typography.Text>
    </div>
  </Card>
);

interface ClassRow extends StorageInventoryClass {
  policyEnabled?: boolean;
  policyRetentionDays?: number | null;
  manualAllowed: boolean;
  description: string;
  requiresRollup: boolean;
  /** 自动清理状态（纯前端推导，见 autoCleanupState.ts）。 */
  autoCleanup: AutoCleanupState;
  /** 保留策略生效天数与可接受范围（策略值优先，回落目录默认值）。 */
  retention: EffectiveRetention;
}

const StoragePage: React.FC = () => {
  const [snapshot, setSnapshot] = useState<StorageInventorySnapshot | null>(null);
  const [dataClasses, setDataClasses] = useState<StorageDataClass[]>([]);
  const [policy, setPolicy] = useState<StorageRetentionPolicy | null>(null);
  const [protectedObjects, setProtectedObjects] = useState<string[]>([]);
  const [trend, setTrend] = useState<StorageInventoryTrendPoint[]>([]);
  // 首屏「各库构成」需要「库 → 数据类」的拆分，只有 database-space 端点提供。
  const [databaseSpaces, setDatabaseSpaces] = useState<StorageDatabaseSpace[]>([]);
  const [trendKind, setTrendKind] = useState<'disk' | 'classes'>('disk');
  const [trendDays, setTrendDays] = useState<number>(30);
  const [jobs, setJobs] = useState<StorageCleanupJob[]>([]);
  const [selectedTargets, setSelectedTargets] = useState<string[]>([]);
  const [olderThanDays, setOlderThanDays] = useState<number>(14);
  const [requested, setRequested] = useState<string[]>([]);
  const [run, setRun] = useState<CleanupRun>();
  const [audit, setAudit] = useState<StorageCleanupJob>();
  const [jobsError, setJobsError] = useState(false);
  const [preview, setPreview] = useState<StorageCleanupPreview | null>(null);
  const [previewSubmitting, setPreviewSubmitting] = useState(false);
  const [previewJobId, setPreviewJobId] = useState<string | null>(null);
  const [policyOpen, setPolicyOpen] = useState(false);
  const treeContainer = useRef<HTMLDivElement>(null);
  const [treeWidth, setTreeWidth] = useState(560);
  useEffect(() => {
    if (!treeContainer.current || typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(entries => {
      const width = Math.floor(entries[0]?.contentRect.width ?? 0);
      if (width > 0) setTreeWidth(width);
    });
    observer.observe(treeContainer.current);
    return () => observer.disconnect();
  }, []);
  const [loading, setLoading] = useState(true);
  const [tab, setTab] = useState('trend');
  const tabsRef = useRef<HTMLDivElement>(null);
  const [loadError, setLoadError] = useState(false);
  const [refreshing, setRefreshing] = useState(false);
  const refreshTimer = useRef<number | null>(null);
  const goToCleanup = () => {
    setTab('cleanup');
    tabsRef.current?.scrollIntoView?.({ block: 'start', behavior: 'smooth' });
  };
  // database-space 是三态而不是一次性布尔：测量要几秒，Core 刚重启时首次请求可能瞬时失败，
  // 静默留空态会让用户把「测不到」误读成「没有库占用明细」（2026-11-13 实测首开为空、F5 才有）。
  const [spacesStatus, setSpacesStatus] = useState<'loading' | 'ready' | 'error'>('loading');
  // 在途请求序号：StrictMode 双挂载与自动重试都会产生并发请求，只让最新一次写 state。
  const spacesRequestSeq = useRef(0);
  const spacesRetryTimer = useRef<number | null>(null);

  const refreshSeq = useRef(0);
  const loadOverview = useCallback(async () => {
    try {
      const next = await getStorageOverview();
      setSnapshot(prev => prev && prev.revision > next.revision && prev.snapshotId === next.snapshotId ? prev : next);
      return next;
    } catch {
      // 保留上一次快照。
      return undefined;
    }
  }, []);

  const jobSequence = useRef(0);
  const trackedId = useRef<string | null>(null);
  const loadJobs = useCallback(async () => {
    const seq = ++jobSequence.current;
    try {
      const recent = await listCleanupJobs(20);
      if (seq !== jobSequence.current) return;
      const id = trackedId.current;
      // 长作业可能被后续自动作业挤出最近列表，仍以本次提交的编号跟踪。
      if (id && !recent.some(job => job.jobId === id)) {
        const tracked = await getCleanupJob(id);
        if (seq !== jobSequence.current) return;
        setJobs([tracked, ...recent]);
      } else {
        setJobs(recent);
      }
      setJobsError(false);
    } catch {
      if (seq === jobSequence.current) setJobsError(true);
    }
  }, []);

  const loadPolicy = useCallback(async () => {
    try {
      setPolicy(await getRetentionPolicy());
    } catch {
      // 忽略策略瞬时失败。
    }
  }, []);

  const loadTrend = useCallback(async (days: number) => {
    try {
      setTrend(await getInventoryTrend(days));
    } catch {
      setTrend([]);
    }
  }, []);

  const loadPage = useCallback(async () => {
    setLoading(true);
    setLoadError(false);
    try {
      const [classesSnapshot, objects, overview] = await Promise.all([
        getStorageDataClasses(), getProtectedObjects(), loadOverview(), loadJobs(), loadPolicy(),
      ]);
      setDataClasses(classesSnapshot);
      setProtectedObjects(objects);
      if (!overview) setLoadError(true);
    } catch {
      setLoadError(true);
    } finally {
      setLoading(false);
    }
  }, [loadOverview, loadJobs, loadPolicy]);

  useEffect(() => { void loadPage(); }, [loadPage]);

  // 首屏渲染后不再阻塞：后台 30s 轮询快照/作业（SSE 增量通道后续接入）。
  useEffect(() => {
    const timer = window.setInterval(() => {
      void loadOverview();
      void loadJobs();
    }, 30_000);
    return () => window.clearInterval(timer);
  }, [loadOverview, loadJobs]);

  useEffect(() => {
    void loadTrend(trendDays);
  }, [trendDays, loadTrend]);

  // 首屏「各库构成」的数据：database-space 是一次显式只读测量（逐表取行数，GB 级库需要几秒）。
  // 装载时自动跑一次，失败自动重试一次——Core 刚重启时首次请求会因连接未就绪而失败。
  // Tab 里的 DatabaseSpacePanel 仍是「点按钮才测量」，两处消费同一端点。
  const loadDatabaseSpaces = useCallback(async (attempt = 0) => {
    const seq = ++spacesRequestSeq.current;
    setSpacesStatus('loading');
    try {
      const spaces = await getDatabaseSpace();
      if (spacesRequestSeq.current !== seq) return;
      setDatabaseSpaces(spaces);
      setSpacesStatus('ready');
    } catch {
      if (spacesRequestSeq.current !== seq) return;
      if (attempt < 1) {
        spacesRetryTimer.current = window.setTimeout(() => {
          void loadDatabaseSpaces(attempt + 1);
        }, 1500);
        return;
      }
      // 两次都失败：给出可见状态与手动入口，不把「测不到」伪装成「没有」。
      setSpacesStatus('error');
    }
  }, []);

  useEffect(() => {
    void loadDatabaseSpaces();
    return () => {
      // 卸载后不再写 state：递增序号作废在途请求，并清掉待触发的重试。
      spacesRequestSeq.current += 1;
      if (spacesRetryTimer.current != null) {
        window.clearTimeout(spacesRetryTimer.current);
        spacesRetryTimer.current = null;
      }
    };
  }, [loadDatabaseSpaces]);

  // 组件卸载清理快速轮询定时器（不取消 Core 侧共享估算任务）。
  useEffect(
    () => () => {
      ++refreshSeq.current;
      if (refreshTimer.current != null) window.clearTimeout(refreshTimer.current);
    },
    [],
  );

  const classRows = useMemo<ClassRow[]>(() => {
    // 恢复旧快照时新分类还没有采样值。操作权限取自最新目录。
    const classes: StorageInventoryClass[] = [...(snapshot?.classes ?? [])];
    for (const item of dataClasses) {
      if (item.manualCleanupAllowed && !classes.some(row => row.targetId === item.targetId)) {
        classes.push({ targetId: item.targetId, displayName: item.displayName, estimateState: 'Estimating' });
      }
    }
    return classes.map((entry) => {
      const definition = dataClasses.find((item) => item.targetId === entry.targetId);
      const target = policy?.targets.find((item) => item.targetId === entry.targetId);
      return {
        ...entry,
        manualAllowed: canClean(definition),
        description: definition?.description ?? '',
        requiresRollup: definition?.requiresRollupBeforeAutomatic ?? false,
        policyEnabled: target?.enabled,
        policyRetentionDays: target?.retentionDays,
        // 缺少目录时保留天数未设置。
        autoCleanup: resolveAutoCleanupState(definition ?? {}),
        retention: resolveEffectiveRetention({
          policyRetentionDays: target?.retentionDays,
          defaultRetentionDays: definition?.defaultRetentionDays ?? target?.defaultRetentionDays,
          minRetentionDays: definition?.minRetentionDays ?? target?.minRetentionDays,
          maxRetentionDays: definition?.maxRetentionDays ?? target?.maxRetentionDays,
        }),
      };
    });
  }, [snapshot, dataClasses, policy]);

  const selectableRows = useMemo(
    () => classRows.filter((row) => row.manualAllowed),
    [classRows],
  );

  const databaseTotal = useMemo(
    () => (snapshot?.databases ?? []).reduce((sum, db) => sum + db.totalBytes, 0),
    [snapshot],
  );
  const reusableTotal = useMemo(
    () => (snapshot?.databases ?? []).reduce((sum, db) => sum + db.reusableFreeBytes, 0),
    [snapshot],
  );
  const disk = snapshot?.diskUsage;
  const diskTotal = diskBytes(disk);
  const platform = snapshot?.databases.find(db => db.databaseId === 'platform');
  const knownDatabaseBytes = snapshot?.databases
    .filter(db => db.databaseId !== 'fulltext-index').reduce((sum, db) => sum + db.totalBytes, 0);

  const classBytesTotal = useMemo(
    () => classRows.reduce((sum, row) => sum + (row.estimatedBytes ?? 0), 0),
    [classRows],
  );
  const classNames = useMemo(
    () => Object.fromEntries(classRows.map((row) => [row.targetId, row.displayName])),
    [classRows],
  );

  // ── 首屏派生数据：只把已有事实映射成图形入参，不引入新口径 ──────────
  const treemapData = useMemo<StorageTreemapDatum[]>(
    () =>
      (snapshot?.classes ?? []).map((row) => ({
        targetId: row.targetId,
        label: row.displayName,
        bytes: row.estimatedBytes ?? 0,
      })),
    [snapshot],
  );

  const stackedRows = useMemo<StackedBarRow[]>(
    () =>
      databaseSpaces
        .filter((space) => space.exists)
        .map((space) => ({
          key: space.key,
          label: space.displayName,
          // 文件大小只用于右侧绝对值；占比分母取各段之和（见 StorageStackedBars 注释）。
          totalBytes: space.fileBytes,
          segments: space.dataClasses.map((dataClass) => ({
            targetId: dataClass.targetId,
            label: dataClass.displayName,
            bytes: dataClass.bytes,
          })),
        })),
    [databaseSpaces],
  );

  const refreshEstimates = useCallback(async () => {
    if (refreshTimer.current != null) window.clearTimeout(refreshTimer.current);
    const seq = ++refreshSeq.current;
    setRefreshing(true);
    try {
      const { snapshotRevision } = await requestInventoryRefresh();
      if (seq !== refreshSeq.current) return;
      let attempts = 0;
      const poll = async () => {
        const latest = await loadOverview();
        if (seq !== refreshSeq.current) return;
        if (latest && latest.revision > snapshotRevision && !latest.isRefreshing) {
          setRefreshing(false);
          refreshTimer.current = null;
          void loadDatabaseSpaces();
          void loadTrend(trendDays);
          return;
        }
        if (++attempts >= 90) {
          setRefreshing(false);
          message.warning('统计尚未完成，请稍后刷新查看。');
          return;
        }
        refreshTimer.current = window.setTimeout(poll, 2000);
      };
      refreshTimer.current = window.setTimeout(poll, 1200);
    } catch {
      if (seq !== refreshSeq.current) return;
      setRefreshing(false);
      message.error('暂时无法刷新，请稍后重试。');
    }
  }, [loadOverview, loadDatabaseSpaces, loadTrend, trendDays]);

  const lastJob = jobs.find(job => job.jobId === run?.jobId);
  useEffect(() => {
    if (!run || run.after || previewJobId || !lastJob) return;
    const after = measuredAfter(run.before, snapshot, lastJob.finishedAtUtc);
    if (after) setRun({ ...run, after });
  }, [run, snapshot, lastJob, previewJobId]);
  useEffect(() => {
    if (!previewJobId) return;
    if (lastJob && ['Completed', 'Partial', 'Cancelled', 'Failed'].includes(lastJob.status)) {
      trackedId.current = null;
      setPreviewJobId(null);
      void refreshEstimates();
      return;
    }
    const timer = window.setInterval(loadJobs, 3000);
    return () => window.clearInterval(timer);
  }, [lastJob, previewJobId, loadJobs, refreshEstimates]);

  const startPreview = async (explicitTargets?: string[]) => {
    // 快捷操作与自选范围复用同一预览。
    const targetIds = explicitTargets ?? selectedTargets;
    if (targetIds.length === 0) {
      message.warning('请先选择要清理的数据类型');
      return;
    }

    if (previewSubmitting || previewJobId) return;
    if (!targetIds.every(id => selectableRows.some(row => row.targetId === id))) {
      setSelectedTargets([]);
      message.warning('可清理范围已变化，请重新选择。');
      return;
    }
    if (targetIds.length > 1 && targetIds.some(id => inGroup(id, 'vacuum'))) {
      message.warning('请单独预览数据库空页回收，完成其他清理后再统计空页。');
      return;
    }
    setPreviewSubmitting(true);
    try {
      const created = await createCleanupPreview({ targetIds, olderThanDays });
      setRequested(targetIds);
      setPreview(created);
    } catch (error) {
      const detail = (error as { data?: { detail?: string }; message?: string }) ?? {};
      message.error(errorContent(detail.data?.detail ?? '暂时无法生成预览，请稍后重试。'));
    } finally {
      setPreviewSubmitting(false);
    }
  };

  const activeJobs = jobs.filter((job) =>
    ['Queued', 'Running', 'PausedBusy', 'NeedsConfirmation', 'Cancelling'].includes(job.status),
  );

  const reportColumns: ColumnsType<ClassRow> = [
    {
      title: '类型',
      dataIndex: 'displayName',
      width: 150,
      render: (name: string, row) => (
        <Space size={8}>
          <span aria-hidden style={{ width: 10, height: 10, borderRadius: 2, background: classColor(row.targetId), display: 'inline-block' }} />
          <span>{name}</span>
        </Space>
      ),
    },
    {
      title: '约占空间',
      dataIndex: 'estimatedBytes',
      width: 110,
      align: 'right',
      render: (bytes: number | null, row) =>
        row.estimateState === 'Updated' && bytes != null ? `≈${formatBytes(bytes)}` : '估算中',
    },
    {
      title: '占类合计',
      dataIndex: 'share',
      width: 90,
      align: 'right',
      render: (_: unknown, row) =>
        classBytesTotal > 0 && row.estimatedBytes
          ? `${((row.estimatedBytes / classBytesTotal) * 100).toFixed(1)}%`
          : '—',
    },
    {
      title: '约记录数',
      dataIndex: 'estimatedRows',
      width: 110,
      align: 'right',
      render: (rows: number | null, entry) =>
        isFileTarget(entry.targetId)
          ? rows == null
            ? '—'
            : `≈${formatCount(rows)} 文件`
          : rows == null
            ? '—'
            : `≈${formatCount(rows)}`,
    },
    {
      title: '最早数据',
      dataIndex: 'oldestUtc',
      width: 150,
      render: (value: string | null) => formatUtc(value),
    },
    {
      title: '保留策略',
      dataIndex: 'policy',
      width: 130,
      render: (_: unknown, row) => {
        const policyLabel =
          row.policyEnabled == null ? '策略未配置' : row.policyEnabled ? '策略启用' : '策略关闭';
        const sourceLabel =
          row.retention.source === 'policy'
            ? '生效值取自策略'
            : row.retention.source === 'default'
              ? '策略未设值，回落目录默认值'
              : '策略与默认值均未设置';
        const hint = [policyLabel, sourceLabel, row.retention.rangeLabel]
          .filter(Boolean)
          .join('｜');
        return (
          <Tooltip title={hint}>
            <span>{row.retention.label}</span>
          </Tooltip>
        );
      },
    },
    {
      title: '自动清理状态',
      dataIndex: 'autoCleanup',
      width: 200,
      render: (_: unknown, row) => (
        <Tooltip title={AUTO_CLEANUP_HINT[row.autoCleanup.kind]}>
          {row.autoCleanup.kind === 'available' && policy && row.policyEnabled != null ? (
            <Tag color={policy.automaticCleanupEnabled && row.policyEnabled ? 'success' : 'default'}>
              {policy.automaticCleanupEnabled && row.policyEnabled ? '策略已开启' : '策略已关闭'}
            </Tag>
          ) : <Tag color={AUTO_CLEANUP_TAG_COLOR[row.autoCleanup.tone]}>{row.autoCleanup.label}</Tag>}
        </Tooltip>
      ),
    },
    {
      title: '更新于',
      dataIndex: 'updatedAtUtc',
      width: 150,
      render: (value: string | null) => formatUtc(value),
    },
    {
      title: '状态',
      dataIndex: 'estimateState',
      width: 90,
      render: (state: string) =>
        state === 'Updated' ? (
          <Tag color="success">已更新</Tag>
        ) : state === 'Estimating' ? (
          <Tag color="processing">估算中</Tag>
        ) : (
          <Tag>暂不可用</Tag>
        ),
    },
  ];

  const jobColumns: ColumnsType<StorageCleanupJob> = [
    {
      title: '时间',
      dataIndex: 'createdAtUtc',
      width: 150,
      render: (value: string) => formatUtc(value),
    },
    {
      title: '触发',
      dataIndex: 'trigger',
      width: 80,
      render: (trigger: string) =>
        trigger === 'automatic' ? '自动' : trigger === 'manual' ? '手动' : '旧端点',
    },
    {
      title: '数据类型',
      dataIndex: 'targetIds',
      render: (ids: string[]) =>
        ids.map((id) => classNames[id] ?? id).join('、') || '—',
    },
    {
      title: '状态',
      dataIndex: 'status',
      width: 100,
      render: (status: StorageCleanupJobStatus) => {
        const tag = JOB_STATUS_TAG[status];
        return <Tag color={tag.color}>{tag.text}</Tag>;
      },
    },
    {
      title: '进度（已处理/发现）',
      dataIndex: 'progress',
      width: 220,
      render: (_: unknown, job) => {
        const total = Math.max(job.progress.discoveredRows, job.progress.processedRows, 1);
        return (
          <Space direction="vertical" size={2} style={{ width: '100%' }}>
            <Progress
              size="small"
              percent={Math.round((job.progress.processedRows / total) * 100)}
              status={job.status === 'Failed' ? 'exception' : undefined}
            />
            <Typography.Text type="secondary" style={{ fontSize: 12 }}>
              {formatCount(job.progress.processedRows)} / {formatCount(job.progress.discoveredRows)}｜删{' '}
              {formatCount(job.progress.deletedRows)}｜清字段 {formatCount(job.progress.clearedRows)}
              {job.progress.skippedRows ? '｜跳过 ' + formatCount(job.progress.skippedRows) : ''}
              {job.progress.deletedFiles ? `｜文件 ${formatCount(job.progress.deletedFiles)}` : ''}
            </Typography.Text>
          </Space>
        );
      },
    },
    {
      title: '已删文件大小',
      dataIndex: 'deletedFileBytes',
      width: 120,
      align: 'right',
      render: (_: unknown, job) => job.targetIds.some(isFileTarget) ? formatBytes(job.progress.deletedFileBytes) : '—',
    },
    {
      title: '操作',
      dataIndex: 'actions',
      width: 150,
      render: (_: unknown, job) => (
        <Space size={4}>
          {['Queued', 'Running', 'PausedBusy'].includes(job.status) ? (
            <Popconfirm
              title="确认取消？"
              description="取消在当前小批事务完成后生效。"
              onConfirm={async () => {
                try {
                  await cancelCleanupJob(job.jobId);
                  message.success('已请求取消（批次边界生效）');
                  void loadJobs();
                } catch {
                  message.error('取消请求失败');
                }
              }}
            >
              <Button size="small" danger>
                取消
              </Button>
            </Popconfirm>
          ) : null}
          {job.status === 'NeedsConfirmation' && job.targetIds.length > 0 && job.targetIds.every(id => selectableRows.some(row => row.targetId === id)) ? (
            <Popconfirm
              title="确认继续处理超出预算的数据？"
              onConfirm={async () => {
                try {
                  await confirmCleanupJob(job.jobId);
                  message.success('已确认继续');
                  void loadJobs();
                } catch {
                  message.error('确认失败');
                }
              }}
            >
              <Button size="small" type="primary">
                确认继续
              </Button>
            </Popconfirm>
          ) : null}
          <Button size="small" type="link" onClick={() => setAudit(job)}>审计记录</Button>
        </Space>
      ),
    },
  ];

  return (
    <PageContainer
      header={{
        title: '存储管理',
        subTitle: snapshot?.revision ? '更新于 ' + formatUtc(snapshot.updatedAtUtc) : undefined,
        extra: [
          <Button
            key="refresh"
            icon={<ReloadOutlined />}
            onClick={refreshEstimates}
            loading={refreshing || snapshot?.isRefreshing}
          >
            刷新估算
          </Button>,
          <Button key="policy" icon={<SettingOutlined />} onClick={() => setPolicyOpen(true)}>
            策略设置
          </Button>,
        ],
      }}
    >
      <Spin spinning={loading}>
        {loadError && <Alert type="warning" showIcon style={{ marginBottom: 12 }}
          message="存储信息未能完整加载，部分操作暂不可用。"
          action={<Button onClick={loadPage}>重新加载</Button>} />}
        {!!snapshot?.warnings?.length && (
          <Alert type="info" showIcon style={{ marginBottom: 12 }} message="部分统计可能尚未更新"
            action={<Button size="small" onClick={refreshEstimates}>重新统计</Button>}
            description={<details><summary>查看技术详情</summary>{snapshot.warnings.slice(0, 5).map(w => <div key={w}>{w}</div>)}</details>} />
        )}
        <div data-testid="storage-first-screen">
          <Row gutter={[12, 12]}>
            <Col xs={12} md={6}>
              <MetricCell testId="metric-total" label={disk?.isPartial ? '数据目录（已统计）' : '数据目录占用'}
                value={formatBytes(diskTotal)} note={disk ? '包含下方各目录' : '等待统计'} hint={HEADLINE_TOTAL_NOTE} />
            </Col>
            <Col xs={12} md={6}>
              <MetricCell testId="metric-databases" label="数据库文件"
                value={formatBytes(knownDatabaseBytes)} note="含写入日志" hint={DATABASE_ONLY_NOTE} />
            </Col>
            <Col xs={12} md={6}>
              <MetricCell testId="metric-reusable" label="数据库内空闲"
                value={formatBytes(knownDatabaseBytes ? reusableTotal : null)} note="已计入数据库文件" hint={REUSABLE_PAGE_NOTE} />
            </Col>
            <Col xs={12} md={6}>
              <MetricCell testId="metric-available" label="所在磁盘可用"
                value={formatBytes(disk?.availableBytes)} note="可直接使用" hint="数据目录所在磁盘的剩余空间" />
            </Col>
          </Row>
          <div style={{ margin: '16px 2px' }}>
            <DirectoryBreakdown snapshot={snapshot} trend={trend} spaces={databaseSpaces} refresh={refreshEstimates} choose={goToCleanup} />
          </div>
          {previewJobId && <Alert type="info" showIcon message="正在跟踪上次提交的清理，请先查看作业进度。"
            action={<Button onClick={goToCleanup}>查看进度</Button>} />}
          <SpaceRecovery targetIds={selectableRows.map(row => row.targetId)}
            freeBytes={platform?.pageSizeBytes ? platform.reusableFreeBytes : undefined}
            days={olderThanDays} setDays={setOlderThanDays} busy={previewSubmitting || !!previewJobId}
            preview={ids => void startPreview(ids)} choose={goToCleanup} />

          {/* 行2：左矩形树图（分类面积）+ 右每库堆叠条（库内构成） */}
          <Row gutter={[12, 12]} style={{ marginTop: 12 }}>
            <Col xs={24} lg={12}>
              <Card
                size="small"
                title="分类占用估算"
                extra={<span title={TREEMAP_NOTE}>仅供比较</span>}
              >
                <div ref={treeContainer} style={{ width: '100%' }}>
                  {/* 高度固定：首屏总高度要可预测，图形不随数据条数变化。 */}
                  <StorageTreemap data={treemapData} width={treeWidth} height={205} />
                  {!treemapData.some(item => item.bytes > 0) && (
                    <Button size="small" onClick={refreshEstimates}>重新估算分类</Button>
                  )}
                </div>
              </Card>
            </Col>
            <Col xs={24} lg={12}>
              <Card
                size="small"
                title="数据库构成"
                extra={<span title={STACKED_NOTE}>按分类占比</span>}
              >
                {spacesStatus === 'loading' ? (
                  <div data-testid="stacked-bars-loading" style={{ padding: '24px 0', color: '#8c8c8c' }}>
                    正在统计数据库构成…
                  </div>
                ) : spacesStatus === 'error' ? (
                  // 外层 div 承载 testid：antd Alert 是否透传 data-* 是实现细节，不拿它当判据。
                  <div data-testid="stacked-bars-error">
                    <Alert
                      type="warning"
                      showIcon
                      message="各库构成测量失败"
                      description="服务可能正在启动，请稍后重试。"
                      action={
                        <Button size="small" onClick={() => void loadDatabaseSpaces()}>
                          重新测量
                        </Button>
                      }
                    />
                  </div>
                ) : (
                  stackedRows.length > 0 ? <StorageStackedBars rows={stackedRows} /> : (
                    <Alert type="info" message="暂时没有数据库明细。"
                      action={<Button onClick={() => void loadDatabaseSpaces()}>重新测量</Button>} />
                  )
                )}
              </Card>
            </Col>
          </Row>

        </div>

        {/* 其余内容收进 Tabs：默认只渲染当前页签，首屏高度不再被它们撑开 */}
        <div ref={tabsRef} style={{ scrollMarginTop: 64 }} />
        <Tabs
          activeKey={tab}
          onChange={setTab}
          style={{ marginTop: 12 }}
          destroyOnHidden
          items={[
            {
              key: 'trend',
              label: '趋势',
              children: (
                <div data-testid="storage-tab-trend">
                  <Row gutter={[12, 12]}>
                    <Col xs={24}>
                      <Card
                        size="small"
                        title="占用趋势"
                        extra={
                          <Segmented
                            size="small"
                            value={trendDays}
                            options={[
                              { label: '7 天', value: 7 },
                              { label: '30 天', value: 30 },
                              { label: '90 天', value: 90 },
                            ]}
                            onChange={(value) => setTrendDays(value as number)}
                          />
                        }
                      >
                        <Segmented value={trendKind} onChange={setTrendKind} options={[
                          { label: '目录总量', value: 'disk' }, { label: '分类估算', value: 'classes' },
                        ]} />
                        <StorageTrendChart points={trendKind === 'disk'
                          ? trend.filter(p => p.diskTotalBytes != null).map(p => ({ ...p, classBytes: { disk: p.diskTotalBytes! } }))
                          : trend} days={trendDays} classNames={trendKind === 'disk' ? { disk: '目录总量' } : classNames} />
                        <Button size="small" onClick={() => void loadTrend(trendDays)}>更新趋势</Button>
                      </Card>
                    </Col>
                  </Row>
                </div>
              ),
            },
            {
              key: 'report',
              label: '分类报表',
              children: (
                <div data-testid="storage-tab-report">
                  <Card size="small" title="分类统计报表">
                    <Typography.Text
                      type="secondary"
                      style={{ fontSize: 12, display: 'block', marginBottom: 8 }}
                    >
                      {AUTO_CLEANUP_SCHEDULING_NOTE}
                    </Typography.Text>
                    <Table<ClassRow>
                      size="small"
                      rowKey="targetId"
                      scroll={{ x: 1100 }}
                      pagination={false}
                      dataSource={classRows}
                      columns={reportColumns}
                    />
                  </Card>
                </div>
              ),
            },
            {
              key: 'database',
              label: '数据库占用',
              children: (
                <div data-testid="storage-tab-database">
                  <Space direction="vertical" size={12} style={{ width: '100%' }}>
                    <Card size="small" title="数据库文件大小（含 WAL）">
                      <Table
                        size="small"
                        pagination={false}
                        rowKey="databaseId"
                        dataSource={snapshot?.databases ?? []}
                        columns={[
                          { title: '数据库', dataIndex: 'displayName' },
                          {
                            title: (
                              <Tooltip title="该库主文件 + WAL + 共享内存；首屏「总占用」是这些库与非数据库目录的合计">
                                <span>大小（含 WAL）</span>
                              </Tooltip>
                            ),
                            dataIndex: 'totalBytes',
                            align: 'right' as const,
                            render: (value: number) => formatBytes(value),
                          },
                          {
                            title: '可复用页',
                            dataIndex: 'reusableFreeBytes',
                            align: 'right' as const,
                            render: (value: number) => formatBytes(value),
                          },
                        ]}
                      />
                    </Card>
                    <DatabaseSpacePanel
                      databases={snapshot?.databases ?? []}
                      headlineTotalBytes={databaseTotal}
                    />
                  </Space>
                </div>
              ),
            },
            {
              key: 'cleanup',
              label: '可清理',
              children: (
                <div data-testid="storage-tab-cleanup">
                  <Space direction="vertical" size={12} style={{ width: '100%' }}>
                    {jobsError && <Alert type="warning" message="作业记录未能更新。"
                      action={<Button onClick={loadJobs}>重新读取</Button>} />}
                    {run && lastJob && !previewJobId && <CleanupResults run={run} job={lastJob}
                      refreshing={refreshing} refresh={refreshEstimates} audit={() => setAudit(lastJob)} />}
                    <Card size="small" title="可清理数据">
                        <Space wrap style={{ marginBottom: 12 }}>
                          <Select
                            aria-label="自选范围保留天数"
                            size="small"
                            value={olderThanDays}
                            options={OLDER_THAN_OPTIONS}
                            onChange={setOlderThanDays}
                            style={{ width: 120 }}
                          />
                          <Button
                            size="small"
                            type="primary"
                            danger
                            icon={<ClearOutlined />}
                            loading={previewSubmitting || !!previewJobId}
                            disabled={selectedTargets.length === 0}
                            onClick={() => void startPreview()}
                          >
                            预览所选（{selectedTargets.length}）
                          </Button>
                        </Space>
                      <Space direction="vertical" size={6} style={{ width: '100%' }}>
                        {selectableRows.length === 0 ? (
                          <Typography.Text type="secondary">尚未找到可清理类型。<Button size="small" onClick={loadPage}>重新加载</Button></Typography.Text>
                        ) : null}
                        {selectableRows.map((row) => (
                          <div
                            key={row.targetId}
                            style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}
                          >
                            <Checkbox
                              checked={selectedTargets.includes(row.targetId)}
                              onChange={(event) => {
                                setSelectedTargets((previous) =>
                                  event.target.checked
                                    ? [...previous, row.targetId]
                                    : previous.filter((id) => id !== row.targetId),
                                );
                              }}
                            >
                              <Space size={8}>
                                <span
                                  aria-hidden
                                  style={{
                                    width: 10,
                                    height: 10,
                                    borderRadius: 2,
                                    background: classColor(row.targetId),
                                    display: 'inline-block',
                                  }}
                                />
                                {row.displayName}
                              </Space>
                            </Checkbox>
                            <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                              ≈{formatBytes(row.estimatedBytes)}｜≈{formatCount(row.estimatedRows)}{' '}
                              {isFileTarget(row.targetId) ? '文件' : '条'}｜最早{' '}
                              {formatUtc(row.oldestUtc)}
                            </Typography.Text>
                            {row.requiresRollup ? (
                              <Tag color="orange">建议保留原始数据</Tag>
                            ) : null}
                          </div>
                        ))}
                        <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                          保留对话正文、作品、面板和交付物。临时目录须已过期且不再使用。空页回收请单独预览。
                        </Typography.Text>
                      </Space>
                    </Card>
                    <Card
                      size="small"
                      title={
                        <Space>
                          <DatabaseOutlined /> 清理作业与审计
                          {activeJobs.length ? (
                            <Tag color="processing">{activeJobs.length} 个进行中</Tag>
                          ) : null}
                        </Space>
                      }
                      extra={<EyeOutlined />}
                    >
                      <Table<StorageCleanupJob>
                        scroll={{ x: 920 }}
                        size="small"
                        rowKey="jobId"
                        pagination={{ pageSize: 10, hideOnSinglePage: true }}
                        locale={{ emptyText: <span>还没有作业记录。<Button type="link" onClick={loadJobs}>刷新记录</Button></span> }}
                        dataSource={jobs}
                        columns={jobColumns}
                      />
                      {previewJobId ? (
                        <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                          正在跟踪本次清理，完成后将自动更新统计。
                        </Typography.Text>
                      ) : null}
                    </Card>
                  </Space>
                </div>
              ),
            },
            {
              key: 'protected',
              label: '受保护',
              children: (
                <div data-testid="storage-tab-protected">
                  <Card
                    size="small"
                    title={
                      <Space>
                        <SafetyCertificateOutlined /> 受保护数据（不可选择）
                      </Space>
                    }
                  >
                    <Space direction="vertical" size={2}>
                      {protectedObjects.map((entry) => (
                        <Typography.Text key={entry} type="secondary" style={{ fontSize: 12 }}>
                          ● {entry}
                        </Typography.Text>
                      ))}
                      {classRows
                        .filter((row) => !row.manualAllowed)
                        .map((row) => (
                          <Typography.Text key={row.targetId} style={{ fontSize: 12 }}>
                            ● {row.displayName}：仅按独立证据保留策略治理（当前{' '}
                            {row.policyEnabled ? `${row.policyRetentionDays} 天自动归档裁剪` : '关闭'}）
                          </Typography.Text>
                        ))}
                    </Space>
                  </Card>
                </div>
              ),
            },
          ]}
        />
      </Spin>

      {preview && <CleanupPreviewModal
        key={preview.previewId}
        preview={preview}
        validScope={matchesPreview(preview, requested, dataClasses)}
        onClose={() => setPreview(null)}
        onReviewJobs={() => {
          setPreview(null);
          goToCleanup();
          void loadJobs();
        }}
        onConfirmed={(jobId) => {
          setPreview(null);
          setSelectedTargets([]);
          setRun({ jobId, before: disk });
          trackedId.current = jobId;
          setPreviewJobId(jobId);
          goToCleanup();
          void loadJobs();
        }}
      />}
      {audit && <AuditDialog job={audit} names={classNames} onClose={() => setAudit(undefined)} />}

      <StoragePolicyDrawer
        open={policyOpen}
        policy={policy}
        onClose={() => setPolicyOpen(false)}
        onSaved={() => {
          void loadPolicy();
        }}
      />
    </PageContainer>
  );
};

export default StoragePage;
