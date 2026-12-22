import { CloseOutlined, RightOutlined } from '@ant-design/icons';
import { Button, Drawer, Popover, Tooltip } from 'antd';
import React, { useState } from 'react';
import { useChatStyles } from '../styles';
import type {
  CliSessionUsage,
  ContextUsageDisplay as ContextHealthDisplay,
} from '@/services/platform/api';
import {
  describeInputUnavailableReason,
  type InputUnavailableReason,
} from './inputUnavailable';
export interface ContextUsageRingProps {
  cliUsage?: CliSessionUsage | null;
  tLimit: number;
  tUsed: number;
  tPct: number;
  compactionStatus?: string | null;
  error?: string | null;
  subAgentsRunning?: number;
  onOpenSubAgents?: () => void;
  tEffective?: number;
  tUnavailableReason?: InputUnavailableReason | null;
  tBreakdown?: ContextUsageBreakdown | null;
  usageRecordedAt?: string | null;
  usageSource?: string | null;
  usageConfidence?: string | null;
  measuredPromptTokens?: number | null;
  measuredRawTokens?: number | null;
  tMessageCount?: number;
  runtimeDetails?: React.ReactNode;
  onRetry?: () => void;
  onOpenDevDetails?: () => void;
  loading?: boolean;
  onOpenChange?: (open: boolean) => void;
  display?: ContextHealthDisplay | null;
}
export interface ContextUsageBreakdown {
  systemPrompt: number;
  toolDefinitions: number;
  compactionSummary: number;
  conversation: number;
  reasoning: number;
  toolResults: number;
}

const GROUPS = [
  { key: 'systemPrompt', label: '系统提示', color: '#5b7fd4' },
  { key: 'toolDefinitions', label: '工具定义', color: '#6f8f72' },
  { key: 'conversation', label: '对话消息', color: '#d98b28' },
  { key: 'toolResults', label: '工具结果', color: '#c26b7a' },
] as const;

const SIZE = 34;
const RING = 22;
const STROKE = 2.5;
const RADIUS = (RING - STROKE) / 2;
const CIRCUMFERENCE = 2 * Math.PI * RADIUS;

const clampPct = (value: number): number =>
  Number.isFinite(value) ? Math.max(0, Math.min(100, value)) : 0;

/** 占用色阶：与上下文反馈带同一套阈值语义（低=绿 / 中=橙 / 高=红）。 */
export const contextUsageColor = (pct: number): string =>
  pct >= 70 ? '#d84a3a' : pct >= 50 ? '#d98b28' : '#6f8f72';

/** 用量来源文案：Provider 报数可直接采信；本地估算/DB 回退可能明显偏高。 */
const usageProvenanceLabel = (
  confidence?: string | null,
  source?: string | null,
): string => {
  if (confidence === 'provider_reported') return '服务商实测';
  if (confidence === 'estimated') return '本地估算（可能偏高）';
  return source === 'provider_usage_db_layers' ? '最近一次请求记录' : '未知';
};

const formatTokens = (value: number): string =>
  value >= 1000 ? `${(value / 1000).toFixed(1)}K` : String(Math.round(value));

const knownTokens = (value: number | null | undefined): value is number =>
  typeof value === 'number' && Number.isFinite(value) && value >= 0;

const ContextUsageRing: React.FC<ContextUsageRingProps> = ({
  cliUsage,
  tLimit,
  tUsed,
  tPct,
  tEffective,
  tUnavailableReason,
  tBreakdown,
  usageRecordedAt,
  usageSource,
  usageConfidence,
  measuredPromptTokens,
  measuredRawTokens,
  tMessageCount,
  display,
  compactionStatus,
  error,
  loading,
  subAgentsRunning = 0,
  onOpenSubAgents,
  runtimeDetails,
  onRetry,
  onOpenDevDetails,
  onOpenChange,
}) => {
  const { styles } = useChatStyles();
  const [view, setView] = useState<'closed' | 'usage' | 'details'>('closed');
  const open = view === 'usage';
  const effective = display?.denominatorTokens ?? tEffective;
  const measured = display?.measuredNumeratorTokens ?? measuredPromptTokens;
  // 有服务端显示值时沿用压缩判定的口径。仅缺少显示值时用上次实测输入或总窗口估算。
  const hasMeasurement =
    !display &&
    knownTokens(measured) &&
    !!effective &&
    Number.isFinite(effective) &&
    effective > 0;
  const used = display?.numeratorTokens ?? (hasMeasurement ? measured : tUsed);
  const limit =
    display?.denominatorTokens ?? (hasMeasurement ? effective : tLimit);
  const pct = clampPct(
    display?.percent ?? (limit > 0 ? (used / limit) * 100 : tPct),
  );
  const estimated = !hasMeasurement && usageConfidence !== 'provider_reported';
  const notStarted = tMessageCount === 0 && used === 0;
  const configured = limit > 0 && !notStarted;
  const cli = cliUsage !== undefined;
  const scope = cliUsage?.driver === 'codex' ? '上次请求' : '本轮';
  const ratio = cliUsage?.cacheHitRatio;
  const cache =
    knownTokens(ratio) && ratio <= 1
      ? `${Number((ratio * 100).toFixed(1))}%`
      : '未提供';
  const partial = knownTokens(cliUsage?.contextUsedTokens)
    ? {
        label: '已用上下文',
        value: `${cliUsage.contextSource === 'cli' ? '' : '≈'}${formatTokens(cliUsage.contextUsedTokens)}`,
      }
    : knownTokens(cliUsage?.inputTokens)
      ? { label: `${scope}输入`, value: formatTokens(cliUsage.inputTokens) }
      : knownTokens(cliUsage?.outputTokens)
        ? { label: `${scope}输出`, value: formatTokens(cliUsage.outputTokens) }
        : null;
  const empty = error
    ? '用量暂时不可用'
    : loading
      ? '正在刷新…'
      : notStarted
        ? '发送第一条消息后可查看用量'
        : cli
          ? '还没有本次会话的用量记录'
          : '暂无用量数据';
  const color = contextUsageColor(pct);
  const dash = configured ? (pct / 100) * CIRCUMFERENCE : 0;
  const amount = `${formatTokens(used)} / ${formatTokens(limit)}`;
  const provenance = estimated
    ? '估算用量'
    : hasMeasurement
      ? '上次请求实测输入'
      : '实测用量';
  const percentLabel = `${estimated ? '≈' : ''}${pct.toFixed(1)}%`;
  const usageSummary = configured
    ? `上下文用量 ${percentLabel} · ${amount}（${provenance}）`
    : partial
      ? `${partial.label} ${partial.value} · 缓存命中 ${cache}`
      : `上下文用量 · ${empty}`;

  const hoverSummary = compactionStatus ? usageSummary + ' · ' + compactionStatus : usageSummary;

  // 摘要与推理并入对话。服务端已有各段占比，只有缺少 display 时才按本地构成分摊。
  const parts =
    display?.segments ??
    Object.entries(tBreakdown ?? {}).map(([key, tokens]) => ({ key, tokens }));
  const buckets = {
    systemPrompt: 0,
    toolDefinitions: 0,
    conversation: 0,
    toolResults: 0,
  };
  for (const part of parts) {
    const group =
      part.key === 'reasoning' || part.key === 'compactionSummary'
        ? 'conversation'
        : part.key;
    const value = 'percent' in part ? part.percent : part.tokens;
    if (Object.hasOwn(buckets, group) && knownTokens(value)) {
      buckets[group as keyof typeof buckets] += value;
    }
  }
  const total = Object.values(buckets).reduce((a, b) => a + b, 0);
  const segments = GROUPS.filter(
    (group) => pct > 0 && buckets[group.key] > 0,
  ).map((group) => ({
    ...group,
    percent: display ? buckets[group.key] : (pct * buckets[group.key]) / total,
  }));
  const reserved =
    display?.inputUnavailableTokens ??
    (effective && effective > 0 ? Math.max(0, tLimit - effective) : 0);
  const reservedPct =
    display?.inputUnavailablePercent ??
    (tLimit > 0 ? (100 * reserved) / tLimit : 0);
  const setPanelOpen = (next: boolean) => {
    setView(next ? 'usage' : 'closed');
    onOpenChange?.(next);
  };
  const row = (label: string, value: React.ReactNode) => (
    <div className={styles.contextUsagePanelRow}>
      <span>{label}</span>
      <span>{value}</span>
    </div>
  );

  const cliSource =
    cliUsage?.contextSource === 'cli'
      ? '命令行工具实测'
      : cliUsage?.contextSource === 'request'
        ? '按最后一次请求估算'
        : '按可见对话文本估算';
  const panel = (
    <div className={styles.contextUsagePanel} data-testid="context-usage-panel">
      <div className={styles.contextUsagePanelHeader}>
        <strong className={styles.contextUsagePanelTitle}>上下文用量</strong>
        <button
          type="button"
          className={styles.contextUsageAction}
          aria-haspopup="dialog"
          onClick={() => {
            setView('details');
            onOpenChange?.(false);
          }}
        >
          详情 <RightOutlined aria-hidden="true" />
        </button>
        <button
          type="button"
          className={styles.contextUsageAction}
          aria-label="关闭上下文用量面板"
          onClick={() => setPanelOpen(false)}
        >
          <CloseOutlined />
        </button>
      </div>
      {configured && (
        <>
          <div
            className={styles.contextUsagePanelHeadline}
            data-testid="context-usage-window-occupancy"
            title={provenance}
          >
            <strong className={styles.contextUsagePanelPct}>
              {percentLabel}
            </strong>
            <span className={styles.contextUsagePanelUsed}>{amount}</span>
          </div>
          <div className={styles.contextUsagePanelProgress} aria-hidden="true">
            {segments.length ? (
              segments.map((s) => (
                <span
                  key={s.key}
                  className={styles.contextUsagePanelSegment}
                  style={{ width: `${s.percent}%`, background: s.color }}
                />
              ))
            ) : (
              <span
                className={styles.contextUsagePanelProgressBar}
                style={{ width: `${pct}%`, background: color }}
              />
            )}
          </div>
          {segments.length > 0 && (
            <div
              className={styles.contextUsagePanelLegend}
              data-testid="context-usage-legend"
            >
              {segments.map((s) => (
                <div key={s.key} className={styles.contextUsagePanelLegendRow}>
                  <span
                    className={styles.contextUsagePanelLegendDot}
                    style={{ background: s.color }}
                  />
                  <span className={styles.contextUsagePanelLegendLabel}>
                    {s.label}
                  </span>
                  <span className={styles.contextUsagePanelLegendValue}>
                    {s.percent < 0.1 ? '<0.1' : s.percent.toFixed(1)}%
                  </span>
                </div>
              ))}
            </div>
          )}
        </>
      )}
      {compactionStatus && row('上下文整理', compactionStatus)}
      {!configured && partial && row(partial.label, partial.value)}
      {cliUsage && (configured || partial) && row(`${scope}缓存命中`, cache)}
      {((!configured && !partial) || error) && (
        <div className={styles.contextUsagePanelEmpty} role="status">
          {configured || partial ? '刷新失败，暂用已有数据' : empty}
          {onRetry && !loading && (!notStarted || error) && (
            <button
              type="button"
              className={styles.contextUsageAction}
              onClick={onRetry}
            >
              重试
            </button>
          )}
        </div>
      )}
    </div>
  );
  return (
    <>
      <Popover
        content={panel}
        placement="topRight"
        trigger="click"
        arrow={false}
        open={open}
        onOpenChange={setPanelOpen}
      >
        <Tooltip title={open ? null : hoverSummary} placement="topRight">
          <button
            type="button"
            className={styles.contextUsageRing}
            data-testid="context-usage-ring"
            aria-label={hoverSummary}
            aria-expanded={open}
          >
            <svg
              width={RING}
              height={RING}
              viewBox={`0 0 ${RING} ${RING}`}
              aria-hidden="true"
            >
              <circle
                cx={RING / 2}
                cy={RING / 2}
                r={RADIUS}
                fill="none"
                stroke="color-mix(in srgb, var(--pudding-chat-text-muted) 22%, transparent)"
                strokeWidth={STROKE}
              />
              <circle
                cx={RING / 2}
                cy={RING / 2}
                r={RADIUS}
                fill="none"
                stroke={color}
                strokeWidth={STROKE}
                strokeLinecap="round"
                strokeDasharray={`${dash} ${CIRCUMFERENCE}`}
                transform={`rotate(-90 ${RING / 2} ${RING / 2})`}
              />
            </svg>
          </button>
        </Tooltip>
      </Popover>
      {view === 'details' && (
        <Drawer
          title="上下文详情"
          open
          width="min(400px, 100vw)"
          styles={{ body: { padding: 16 } }}
          onClose={() => setView('closed')}
          footer={
            (onOpenSubAgents || onOpenDevDetails) && (
              <div className={styles.contextUsageActions}>
                {onOpenSubAgents && (
                  <Button
                    type="text"
                    data-testid="context-usage-subagents"
                    onClick={() => {
                      setView('closed');
                      onOpenSubAgents();
                    }}
                  >
                    管理子智能体
                    {subAgentsRunning > 0 && ` · ${subAgentsRunning} 个运行中`}
                  </Button>
                )}
                {onOpenDevDetails && (
                  <Button
                    type="text"
                    onClick={() => {
                      setView('closed');
                      onOpenDevDetails();
                    }}
                  >
                    查看运行诊断
                  </Button>
                )}
              </div>
            )
          }
        >
          <div
            className={styles.contextUsageDiagnostics}
            data-testid="context-usage-diagnostics"
          >
            <strong>上下文用量</strong>
            {configured &&
              row('已用 / 可用上限', cli && estimated ? `≈${amount}` : amount)}
            {cliUsage && (
              <>
                {!configured &&
                  knownTokens(cliUsage.contextUsedTokens) &&
                  partial &&
                  row(partial.label, partial.value)}
                {knownTokens(cliUsage.contextUsedTokens) &&
                  row('上下文来源', cliSource)}
                {cliUsage.windowEstimated &&
                  row('窗口上限来源', '本地同名模型配置')}
                {knownTokens(cliUsage.inputTokens) &&
                  row(`${scope}输入`, formatTokens(cliUsage.inputTokens))}
                {knownTokens(cliUsage.outputTokens) &&
                  row(`${scope}输出`, formatTokens(cliUsage.outputTokens))}
                {knownTokens(cliUsage.cacheReadTokens) &&
                  row('读取缓存', formatTokens(cliUsage.cacheReadTokens))}
                {row(`${scope}缓存命中`, cache)}
              </>
            )}
            {configured &&
              display &&
              row('剩余空间', `${display.remainingPercent.toFixed(1)}%`)}
            {reserved > 0 &&
              row(
                describeInputUnavailableReason(tUnavailableReason),
                `${formatTokens(reserved)}（占窗口 ${reservedPct.toFixed(1)}%）`,
              )}
            {knownTokens(measuredRawTokens) &&
              row('原始估算', formatTokens(measuredRawTokens))}
            {knownTokens(measured) &&
              row('上次请求实测输入', formatTokens(measured))}
            {usageRecordedAt &&
              row(
                '用量采样时间',
                new Date(usageRecordedAt).toLocaleString('zh-CN', {
                  hour12: false,
                }),
              )}
            {!cli &&
              (usageConfidence || usageSource) &&
              row(
                '数据来源',
                usageProvenanceLabel(usageConfidence, usageSource),
              )}
            {usageSource === 'provider_usage_db_layers' &&
              row('分项来源', '最近一次请求记录')}
            {compactionStatus && row('压缩', compactionStatus)}
            {error && row('刷新失败', error)}
            {!configured && !partial && !error && row('用量', empty)}
            {runtimeDetails}
          </div>
        </Drawer>
      )}
    </>
  );
};

export default React.memo(ContextUsageRing);
export { SIZE as CONTEXT_USAGE_RING_SIZE };
