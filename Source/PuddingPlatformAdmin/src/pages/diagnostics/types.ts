// ─── Diagnostics 类型定义 (ADR-023 Phase 2) ─────────────────────

/** 运行时时间线条目 */
export type RuntimeTimelineItem = {
  id: string;
  kind: 'activity' | 'event' | 'session_frame' | 'subagent_run' | 'message' | 'tool_call';
  component: string;
  operation: string;
  status: string;
  sessionId?: string;
  traceId?: string;
  runId?: string;
  eventId?: string;
  startedAtUtc: string;
  completedAtUtc?: string;
  durationMs?: number;
  summary?: string;
  error?: string;
  metadata?: Record<string, string>;
};

/** 分页时间线结果 */
export type PagedTimelineResult = {
  items: RuntimeTimelineItem[];
  page: number;
  pageSize: number;
  total: number;
};

/** 组件健康状态 */
export type ComponentHealthItem = {
  component: string;
  status: 'healthy' | 'degraded' | 'failing' | 'unknown';
  startedCount: number;
  succeededCount: number;
  failedCount: number;
  retriedCount: number;
  cancelledCount: number;
  lastSeenAtUtc?: string;
  lastError?: string;
};

/** 分页通用包装 */
export type PagedResult<T> = {
  items: T[];
  total: number;
  page: number;
  pageSize: number;
};

/** 子代理运行摘要 */
export type SubAgentRunSummary = {
  runId: string;
  parentSessionId: string;
  subSessionId: string;
  workspaceId: string;
  agentInstanceId: string;
  templateId: string;
  status: string;
  startedAt: string;
  completedAt?: string;
  totalDurationMs: number;
  totalRounds: number;
  totalToolCalls: number;
  errorMessage?: string;
};

/** 子代理运行详情 */
export type SubAgentRunDetail = {
  summary: SubAgentRunSummary;
  task?: string;
  output?: string;
  llmProfiles?: string;
  trace?: string;
  eventCount: number;
  toolCallCount: number;
};

/** 事件统计 */
export type EventStats = {
  byStatus: { status: string; count: number }[];
  byComponent: { component: string; count: number }[];
};

/** 本机平台信息 */
export type HostPlatformInfo = {
  osDescription: string;
  osArchitecture: string;
  processArchitecture: string;
  frameworkDescription: string;
  logicalProcessorCount: number;
  uptimeSeconds?: number | null;
};

/** 本机 CPU 指标 */
export type HostCpuMetrics = {
  available: boolean;
  systemUsagePercent?: number | null;
  processUsagePercent?: number | null;
  logicalProcessorCount: number;
  loadAverage1m?: number | null;
  source: string;
  unavailableReason?: string | null;
};

/** 本机内存指标 */
export type HostMemoryMetrics = {
  available: boolean;
  totalBytes?: number | null;
  availableBytes?: number | null;
  usedBytes?: number | null;
  usedPercent?: number | null;
  processWorkingSetBytes: number;
  processPrivateMemoryBytes?: number | null;
  source: string;
  unavailableReason?: string | null;
};

/** 单个磁盘驱动器容量信息 */
export type HostDiskDriveInfo = {
  name: string;
  volumeLabel?: string | null;
  driveFormat?: string | null;
  driveType: string;
  totalBytes: number;
  freeBytes: number;
  usedBytes: number;
  usedPercent: number;
  freePercent: number;
  isLowSpace: boolean;
  alertReason?: string | null;
};

/** 本机磁盘指标 */
export type HostDiskMetrics = {
  available: boolean;
  drives: HostDiskDriveInfo[];
  lowSpaceCount: number;
  lowPercentThreshold: number;
  lowFreeBytesThreshold: number;
  unavailableReason?: string | null;
};

/** 单个进程资源占用条目 */
export type HostProcessItem = {
  pid: number;
  name: string;
  workingSetBytes: number;
  cpuPercent?: number | null;
  totalProcessorTimeSeconds?: number | null;
  startedAtUtc?: string | null;
  isCurrentProcess: boolean;
};

/** 本机进程 Top 指标 */
export type HostProcessMetrics = {
  available: boolean;
  totalProcessCount: number;
  sampledProcessCount: number;
  topN: number;
  sortBy: 'memory' | 'cpu' | string;
  currentProcessId: number;
  topProcesses: HostProcessItem[];
  topByMemory: HostProcessItem[];
  topByCpu: HostProcessItem[];
  unavailableReason?: string | null;
};

/** 本机环境性能诊断快照 */
export type HostMetricsSnapshot = {
  collectedAtUtc: string;
  platform: HostPlatformInfo;
  cpu: HostCpuMetrics;
  memory: HostMemoryMetrics;
  disks: HostDiskMetrics;
  processes: HostProcessMetrics;
  warnings: string[];
};
