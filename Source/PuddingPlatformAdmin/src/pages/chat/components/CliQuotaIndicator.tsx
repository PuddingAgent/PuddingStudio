// ── CliQuotaIndicator：CLI 额度状态条指示器与共用格式化 ────

import { CompassOutlined } from '@ant-design/icons';
import { Popover } from 'antd';
import React from 'react';
import type {
  CliQuotaGroupDto,
  CliQuotaLimitDto,
} from '@/services/platform/api';
import { useChatStyles } from '../styles';

export const DEFAULT_AGY_QUOTA_GROUPS = [
  'Gemini Models',
  'Claude and GPT models',
] as const;

export interface ResolvedQuotaGroupView {
  groupName: string;
  weekly?: CliQuotaLimitDto;
  fiveHour?: CliQuotaLimitDto;
}

/**
 * 将后端返回的额度分组归一化为固定顺序（Gemini Models、Claude and GPT models 在前，兼容未来新增组）。
 * 无数据时仍保留两个默认组骨架，由展示层呈现「—」且绝不伪造 0%。
 */
export function resolveAgyQuotaGroups(
  groups?: CliQuotaGroupDto[] | null,
): ResolvedQuotaGroupView[] {
  const byKey = new Map<string, CliQuotaGroupDto>();
  for (const group of groups ?? []) {
    byKey.set(group.groupName.trim().toLowerCase(), group);
  }

  const orderedNames: string[] = [...DEFAULT_AGY_QUOTA_GROUPS];
  for (const group of groups ?? []) {
    const key = group.groupName.trim().toLowerCase();
    if (!orderedNames.some((n) => n.toLowerCase() === key)) {
      orderedNames.push(group.groupName);
    }
  }

  return orderedNames.map((name) => {
    const found = byKey.get(name.toLowerCase());
    const limits = found?.limits ?? [];
    const weekly = limits.find(
      (l) =>
        l.windowKind === 'weekly' ||
        l.window.toLowerCase().includes('weekly'),
    );
    const fiveHour = limits.find(
      (l) =>
        l.windowKind === 'five_hour' ||
        l.window.toLowerCase().includes('five hour') ||
        l.window.toLowerCase().includes('5h'),
    );
    return {
      groupName: found?.groupName ?? name,
      weekly,
      fiveHour,
    };
  });
}

/** 本地化短格式重置时间（MM-DD HH:mm）；无效或缺失返回 undefined。 */
export function formatQuotaResetTime(
  iso?: string | null,
): string | undefined {
  if (!iso) return undefined;
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return undefined;
  const pad = (n: number): string => String(n).padStart(2, '0');
  return `${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(
    date.getHours(),
  )}:${pad(date.getMinutes())}`;
}

/** 单条限额文本：有效值显示 `11%`，disabled 显示 `已停用`，无数据显示 `—`（不伪造）。 */
export function formatQuotaLimitValue(limit?: CliQuotaLimitDto): string {
  if (!limit) return '—';
  if (limit.isDisabled) return '已停用';
  if (limit.remainingPercent == null) return '—';
  return `${limit.remainingPercent}%`;
}

export function formatQuotaSummaryBadge(
  groups?: CliQuotaGroupDto[] | null,
): string {
  if (!groups || groups.length === 0) return '—';
  const resolved = resolveAgyQuotaGroups(groups);
  const gemini = resolved[0];
  const weekly = gemini?.weekly;
  const fiveHour = gemini?.fiveHour;
  const parts: string[] = [];
  if (weekly && !weekly.isDisabled && weekly.remainingPercent != null) {
    parts.push(`周 ${weekly.remainingPercent}%`);
  }
  if (fiveHour && !fiveHour.isDisabled && fiveHour.remainingPercent != null) {
    parts.push(`5h ${fiveHour.remainingPercent}%`);
  }
  if (parts.length > 0) return parts.join(' · ');

  // 若 Gemini 组不可用但其他组有可用值，取第一个可用百分比
  for (const group of resolved) {
    for (const limit of [group.weekly, group.fiveHour]) {
      if (limit && !limit.isDisabled && limit.remainingPercent != null) {
        return `${limit.remainingPercent}%`;
      }
    }
  }
  return '—';
}

interface CliQuotaIndicatorProps {
  groups?: CliQuotaGroupDto[];
  queriedAtUtc?: string;
  loading?: boolean;
  error?: boolean;
  detail?: string;
}

const CliQuotaIndicator: React.FC<CliQuotaIndicatorProps> = ({
  groups,
  queriedAtUtc,
  loading = false,
  error = false,
  detail,
}) => {
  const { styles } = useChatStyles();
  const hasData = Boolean(groups && groups.length > 0);
  const isError = error && !hasData;
  const display = formatQuotaSummaryBadge(groups);
  const resolvedGroups = resolveAgyQuotaGroups(groups);
  const queriedTime = formatQuotaResetTime(queriedAtUtc);

  const labelClassName = isError
    ? `${styles.balanceBadgeLabel} ${styles.balanceBadgeLabelError}`
    : styles.balanceBadgeLabel;

  const hoverCard = (
    <div className={styles.balanceCard} style={{ minWidth: 260 }}>
      <div className={styles.balanceCardHeader}>
        <CompassOutlined style={{ color: '#099268', fontSize: 14 }} />
        <span>反重力额度</span>
      </div>
      <div className={styles.balanceCardDivider} />
      <div
        style={{
          display: 'flex',
          flexDirection: 'column',
          gap: 8,
          fontSize: 12,
        }}
      >
        {resolvedGroups.map((group) => (
          <div key={group.groupName}>
            <div
              style={{
                fontWeight: 600,
                color: 'var(--pudding-chat-text)',
                marginBottom: 2,
              }}
            >
              {group.groupName}
            </div>
            <div className={styles.balanceCardMetaRow}>
              <span className={styles.balanceCardMetaLabel}>周额度</span>
              <span className={styles.balanceCardMetaValue}>
                {formatQuotaLimitValue(group.weekly)}
                {group.weekly && !group.weekly.isDisabled && group.weekly.resetAtUtc
                  ? ` · 重置 ${formatQuotaResetTime(group.weekly.resetAtUtc) ?? ''}`
                  : ''}
              </span>
            </div>
            <div className={styles.balanceCardMetaRow}>
              <span className={styles.balanceCardMetaLabel}>5h 额度</span>
              <span className={styles.balanceCardMetaValue}>
                {formatQuotaLimitValue(group.fiveHour)}
                {group.fiveHour &&
                !group.fiveHour.isDisabled &&
                group.fiveHour.resetAtUtc
                  ? ` · 重置 ${formatQuotaResetTime(group.fiveHour.resetAtUtc) ?? ''}`
                  : ''}
              </span>
            </div>
          </div>
        ))}
        {queriedTime && (
          <div className={styles.balanceCardMetaRow}>
            <span className={styles.balanceCardMetaLabel}>更新时间</span>
            <span className={styles.balanceCardMetaValue}>{queriedTime}</span>
          </div>
        )}
      </div>
      {detail && <div className={styles.balanceCardFooter}>{detail}</div>}
    </div>
  );

  return (
    <Popover
      trigger={['hover', 'click']}
      placement="top"
      arrow={false}
      styles={{
        body: {
          padding: 0,
          background: 'transparent',
          boxShadow: 'none',
          borderRadius: 'var(--pudding-chat-radius-md)',
        },
      }}
      content={hoverCard}
    >
      <span className={styles.balanceBadgeGroup}>
        <span className={loading ? styles.balanceBadgeSpin : undefined}>
          <CompassOutlined style={{ color: '#099268', fontSize: 13 }} />
        </span>
        <span className={labelClassName}>{display}</span>
      </span>
    </Popover>
  );
};

export default CliQuotaIndicator;
