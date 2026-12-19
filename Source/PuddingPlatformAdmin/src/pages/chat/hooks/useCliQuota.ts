import { useCallback, useEffect, useRef, useState } from 'react';
import { getCliQuota } from '@/services/platform/api';
import type {
  AgentQuotaSummaryDto,
  CliQuotaDto,
  CliQuotaGroupDto,
} from '@/services/platform/api';
import { usePollingLoader } from './usePollingLoader';

/** CLI 额度低频轮询间隔（5 分钟；避开频繁拉起 ~12s 的 agy usage）。 */
const CLI_QUOTA_REFRESH_INTERVAL_MS = 5 * 60 * 1000;

export function isAgyDriver(driver?: string | null): boolean {
  if (!driver) return false;
  const normalized = driver.trim().toLowerCase();
  return normalized === 'antigravity' || normalized === 'agy';
}

export function normalizeCliQuotaTool(toolOrDriver?: string | null): string | undefined {
  if (!toolOrDriver) return undefined;
  return isAgyDriver(toolOrDriver) ? 'agy' : undefined;
}

export function toAgentQuotaSummary(quota: CliQuotaDto): AgentQuotaSummaryDto | null {
  if (!quota.isAvailable || !quota.groups?.length) return null;
  return {
    kind: 'cli_quota',
    source: quota.tool,
    isAvailable: true,
    queriedAtUtc: quota.queriedAtUtc,
    groups: quota.groups,
  };
}

interface StoredCliQuotaState {
  groups?: CliQuotaGroupDto[];
  queriedAtUtc?: string;
  errorText?: string;
  loading: boolean;
  seq: number;
  hasFetched: boolean;
}

const quotaStore = new Map<string, StoredCliQuotaState>();
const listeners = new Map<string, Set<() => void>>();

function getStoreEntry(tool: string): StoredCliQuotaState {
  let entry = quotaStore.get(tool);
  if (!entry) {
    entry = { loading: false, seq: 0, hasFetched: false };
    quotaStore.set(tool, entry);
  }
  return entry;
}

function notifyTool(tool: string): void {
  const subs = listeners.get(tool);
  if (!subs) return;
  for (const listener of subs) listener();
}

function subscribeTool(tool: string, listener: () => void): () => void {
  let subs = listeners.get(tool);
  if (!subs) {
    subs = new Set();
    listeners.set(tool, subs);
  }
  subs.add(listener);
  return () => {
    subs?.delete(listener);
    if (subs && subs.size === 0) listeners.delete(tool);
  };
}

function seedFromAgentCache(
  tool: string,
  groups?: CliQuotaGroupDto[] | null,
  queriedAtUtc?: string | null,
): void {
  if (!groups || groups.length === 0) return;
  const entry = getStoreEntry(tool);
  // 仅当尚无更新数据时用 agent list 缓存做首屏种子，避免旧列表覆盖刚刷新的数据
  if (entry.groups && entry.groups.length > 0 && entry.queriedAtUtc && queriedAtUtc) {
    if (Date.parse(entry.queriedAtUtc) >= Date.parse(queriedAtUtc)) return;
  }
  if (!entry.hasFetched || !entry.groups?.length) {
    quotaStore.set(tool, {
      ...entry,
      groups,
      queriedAtUtc: queriedAtUtc ?? entry.queriedAtUtc,
      errorText: undefined,
    });
    notifyTool(tool);
  }
}

async function fetchToolQuota(tool: string, forceRefresh: boolean): Promise<CliQuotaDto | null> {
  const prev = getStoreEntry(tool);
  const seq = prev.seq + 1;
  quotaStore.set(tool, { ...prev, loading: true, seq });
  notifyTool(tool);

  try {
    const dto = await getCliQuota(tool, forceRefresh);
    const current = getStoreEntry(tool);
    if (current.seq !== seq) return dto;

    if (dto.isAvailable && dto.groups?.length) {
      quotaStore.set(tool, {
        groups: dto.groups,
        queriedAtUtc: dto.queriedAtUtc,
        errorText: undefined,
        loading: false,
        seq,
        hasFetched: true,
      });
    } else {
      // 失败不伪造：清空旧数值让展示层呈现「—」，并保留可读错误提示
      quotaStore.set(tool, {
        groups: undefined,
        queriedAtUtc: dto.queriedAtUtc,
        errorText: dto.error || '额度暂不可用',
        loading: false,
        seq,
        hasFetched: true,
      });
    }
    notifyTool(tool);
    return dto;
  } catch (err: unknown) {
    const current = getStoreEntry(tool);
    if (current.seq !== seq) return null;
    quotaStore.set(tool, {
      groups: undefined,
      queriedAtUtc: undefined,
      errorText: err instanceof Error ? err.message : String(err),
      loading: false,
      seq,
      hasFetched: true,
    });
    notifyTool(tool);
    return null;
  }
}

/** 仅供单元测试重置模块级共享额度缓存。 */
export function resetCliQuotaStoreForTest(): void {
  quotaStore.clear();
  listeners.clear();
}

export interface UseCliQuotaOptions {
  /** 来自 WorkspaceAgentDto.quota 的非阻塞首屏缓存种子。 */
  initialGroups?: CliQuotaGroupDto[] | null;
  initialQueriedAtUtc?: string | null;
  /** 递增序号（如 Agent 跑完一轮任务后 +1），触发强制刷新。 */
  refreshSignal?: number;
  /** 是否开启 5 分钟低频后台轮询（默认 true；资料卡按需打开时可关）。 */
  enablePolling?: boolean;
}

export interface CliQuotaState {
  groups?: CliQuotaGroupDto[];
  queriedAtUtc?: string;
  errorText?: string;
  loading: boolean;
  /** 刷新额度（默认 force=true 绕过服务端缓存）。 */
  refresh: (force?: boolean) => Promise<CliQuotaDto | null>;
}

/**
 * 订阅并刷新本机 CLI 额度（本期支持 agy）。
 * ChatMain 状态条与 AgentProfilePopover 共享同一内存态，
 * 任一处点击刷新或 Agent 跑完一轮自动刷新后，两处立即同步更新。
 */
export function useCliQuota(
  toolOrDriver: string | undefined,
  enabled: boolean,
  options: UseCliQuotaOptions = {},
): CliQuotaState {
  const {
    initialGroups,
    initialQueriedAtUtc,
    refreshSignal = 0,
    enablePolling = true,
  } = options;
  const tool = normalizeCliQuotaTool(toolOrDriver);
  const [, setVersion] = useState(0);
  const lastSignalRef = useRef(refreshSignal);

  useEffect(() => {
    if (!tool) return;
    seedFromAgentCache(tool, initialGroups, initialQueriedAtUtc);
  }, [tool, initialGroups, initialQueriedAtUtc]);

  useEffect(() => {
    if (!tool) return;
    return subscribeTool(tool, () => setVersion((v) => v + 1));
  }, [tool]);

  const refresh = useCallback(
    (force = true): Promise<CliQuotaDto | null> => {
      if (!tool) return Promise.resolve(null);
      return fetchToolQuota(tool, force);
    },
    [tool],
  );

  // 启用时若尚未拉取且无首屏种子，则拉一次（走服务端缓存，不强制跑子进程）
  useEffect(() => {
    if (!tool || !enabled) return;
    const entry = getStoreEntry(tool);
    if (!entry.hasFetched && !entry.loading && !entry.groups?.length) {
      void fetchToolQuota(tool, false);
    }
  }, [tool, enabled]);

  // 轮次完成信号递增 → 强制刷新额度（refresh=true）
  useEffect(() => {
    if (refreshSignal === lastSignalRef.current) return;
    lastSignalRef.current = refreshSignal;
    if (!tool || !enabled || refreshSignal <= 0) return;
    void fetchToolQuota(tool, true);
  }, [tool, enabled, refreshSignal]);

  const pollLoad = useCallback(() => {
    if (!tool || !enabled) return;
    void fetchToolQuota(tool, false);
  }, [tool, enabled]);

  usePollingLoader(
    pollLoad,
    enabled && !!tool && enablePolling,
    CLI_QUOTA_REFRESH_INTERVAL_MS,
    [tool],
  );

  if (!tool) {
    return {
      groups: undefined,
      queriedAtUtc: undefined,
      errorText: undefined,
      loading: false,
      refresh,
    };
  }

  const entry = quotaStore.get(tool);
  const effectiveGroups =
    entry?.groups ?? (entry?.hasFetched ? undefined : initialGroups ?? undefined);
  const effectiveQueriedAt =
    entry?.queriedAtUtc ??
    (entry?.hasFetched ? undefined : initialQueriedAtUtc ?? undefined);

  return {
    groups: effectiveGroups,
    queriedAtUtc: effectiveQueriedAt,
    errorText: entry?.errorText,
    loading: entry?.loading ?? false,
    refresh,
  };
}
