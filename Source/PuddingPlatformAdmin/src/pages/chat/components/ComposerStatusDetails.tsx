import React from 'react';
import type { TurnTimings } from '@/services/platform/api';
import { useChatStyles } from '../styles';
import type { RuntimeServiceSignals } from './serviceStatus';
import TurnTimingPanel from './TurnTimingPanel';

/** Composer 的聊天状态 */
export type ChatStatus =
  | 'idle'
  | 'initializing'
  | 'composing'
  | 'thinking'
  | 'tool_executing'
  | 'streaming'
  | 'completed'
  | 'error';

/** 缓存命中率的**口径**：窗口 vs 全会话（两者数值可能不同，必须标注是哪一个）。 */
export type CacheHitRateScope = 'windowed' | 'session';

/** Composer 运行时摘要视图模型 */
export interface ComposerRuntimeSummary extends RuntimeServiceSignals {
  status: ChatStatus;
  statusLabel: string;
  /** 缓存命中率，统一使用 **0-100 百分比**口径（后端 `TTL` 契约是 0-1 比例，换算在上游）。 */
  cacheHitRate?: number;
  /** 该命中率的口径；`undefined` ⇒ 不知道来自哪个口径，不标注。 */
  cacheHitRateScope?: CacheHitRateScope;
  /** `windowed` 口径的样本条数（后端 `analyzedEventCount`）。 */
  cacheHitRateSampleCount?: number;
  /** 本 Turn 的后端耗时明细（`turn.completed` 帧携带）；未采集 ⇒ 该面板不渲染。 */
  turnTimings?: TurnTimings;
  /** 最近一次 usage（输入/输出 token）；未采集 ⇒ 面板按「未采集」渲染。 */
  usage?: { promptTokens?: number; completionTokens?: number };
}

interface ComposerStatusDetailsProps {
  summary: ComposerRuntimeSummary;
}

/** 服务状态 → 圆点色（IMG01：改用 §3 语义 token，不再用暖灰/暖琥珀字面量） */
const SERVICE_COLOR: Record<string, string> = {
  available: 'var(--pudding-status-success)',
  idle: 'var(--pudding-chat-border-strong)',
  running: 'var(--pudding-status-success)',
  building: 'var(--pudding-status-warning)',
  warning: 'var(--pudding-status-warning)',
  // 容量压力用「需注意」的橙色，**不用**故障红：上下文该整理了，服务并没有坏。
  capacity: 'var(--pudding-status-warning)',
  error: 'var(--pudding-status-error)',
  disabled: 'var(--pudding-chat-border-strong)',
  // `unknown`（没采到）沿用 `disabled` 的中性灰：它既不是故障，也不是「关」。
  unknown: 'var(--pudding-chat-border-strong)',
};

/** 服务状态 → 文案 */
const SERVICE_LABEL: Record<string, string> = {
  available: '可用',
  idle: '待机',
  running: '运行中',
  building: '建立中',
  warning: '需注意',
  // 容量压力必须与故障区分文案：旧文案「上下文服务异常」把 75% 输入压力
  // 说成了服务故障（诊断报告 §4.2），会让用户去排查一个没坏的服务。
  capacity: '建议整理上下文',
  error: '异常',
  disabled: '未启用',
  // 「没采到」必须与「未启用」不同文案，否则不可知会被读成关。
  unknown: '未知',
};

const fmtCacheHitRate = (rate?: number): string => {
  if (rate === undefined || !Number.isFinite(rate) || rate < 0) return '待计算';
  return `${Math.min(100, Math.round(rate))}%`;
};

/**
 * 缓存命中率**口径**标注：窗口（带样本条数）vs 全会话。
 *
 * 两个口径的数值可能不同（窗口只看最近 N 条事件，会话是累计），所以必须把
 * 「当前显示的是哪一个」写在数值旁边，而不是让窗口值静默覆盖会话值。
 * 口径未知（老调用点没传）⇒ 不标注，也不猜。
 */
export const formatCacheHitRateScope = (
  scope?: CacheHitRateScope,
  sampleCount?: number,
): string | undefined => {
  if (scope === 'windowed') {
    return typeof sampleCount === 'number' && Number.isFinite(sampleCount)
      ? `最近 ${sampleCount} 条`
      : '近期请求';
  }
  if (scope === 'session') return '全会话';
  return undefined;
};

const ComposerStatusDetails: React.FC<ComposerStatusDetailsProps> = ({
  summary,
}) => {
  const { styles } = useChatStyles();
  const services = [
    { label: '上下文服务', state: summary.contextService },
    { label: '后台记忆整理', state: summary.backgroundMemory },
    { label: '索引', state: summary.index },
    { label: '模型服务', state: summary.modelService },
  ];
  const scope = formatCacheHitRateScope(
    summary.cacheHitRateScope,
    summary.cacheHitRateSampleCount,
  );
  const status =
    summary.statusLabel.replace(/^·\s*/, '') ||
    (summary.status === 'composing' ? '输入中' : '就绪');
  return (
    <>
      <strong>运行状态</strong>
      <div className={styles.contextUsagePanelRow}>
        <span>当前状态</span>
        <span>{status}</span>
      </div>
      <div className={styles.contextUsagePanelRow}>
        <span>缓存命中</span>
        <span>
          {[fmtCacheHitRate(summary.cacheHitRate), scope]
            .filter(Boolean)
            .join(' · ')}
        </span>
      </div>
      {services.map(({ label, state }) => (
        <div key={label} className={styles.contextUsagePanelRow}>
          <span>{label}</span>
          <span className={styles.contextStatusValue}>
            <span
              className={styles.composerStatusDetailsDot}
              style={{ background: SERVICE_COLOR[state] }}
            />
            {SERVICE_LABEL[state]}
          </span>
        </div>
      ))}
      {(summary.turnTimings || summary.usage) && (
        <strong>本轮耗时与用量</strong>
      )}
      <TurnTimingPanel timings={summary.turnTimings} usage={summary.usage} />
    </>
  );
};

export default ComposerStatusDetails;
