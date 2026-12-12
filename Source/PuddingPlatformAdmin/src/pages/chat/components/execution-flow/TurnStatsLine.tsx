import React from 'react';
import type { TurnMetrics } from '../../hooks/useTurnMetrics';
import { useExecutionFlowStyles } from '../../styles/execution-flow.styles';
import { formatDurationMs } from '../../utils/formatDuration';

export interface TurnStatsLineProps extends Partial<Omit<TurnMetrics, 'toolCount'>> {
  reasoningSegments?: number | null;
  toolCount?: number | null;
}

const count = (value: number) => value.toLocaleString('en-US');
const money = (value: number, exact = false) =>
  !exact && value > 0 && value < 0.0001 ? '<$0.0001' :
    '$' + value.toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: exact ? 10 : 4 });

export const buildTurnStatsParts = ({
  reasoningSegments, toolCount, totalDurationMs, providerTtftMs,
  totalTokens, modelCalls, priceUsd,
}: TurnStatsLineProps): string[] => {
  const parts: string[] = [];
  const measured = modelCalls != null;
  if (providerTtftMs != null && Number.isFinite(providerTtftMs) && providerTtftMs >= 0) {
    const delay = providerTtftMs < 1000 ? Math.round(providerTtftMs) + ' ms'
      : (providerTtftMs / 1000).toFixed(2) + ' s';
    parts.push('首个 Token ' + delay);
  } else if (measured) parts.push('首个 Token 未记录');
  if (reasoningSegments && reasoningSegments > 0) parts.push(`${reasoningSegments} 步思考`);
  if (toolCount != null && toolCount >= 0) parts.push(`工具 ${toolCount} 次`);
  if (totalTokens != null && Number.isSafeInteger(totalTokens) && totalTokens >= 0) {
    parts.push(`${count(totalTokens)} tokens`);
  } else if (measured) parts.push('用量未记录');
  if (priceUsd && priceUsd.total > 0) parts.push(`预估费用 ${money(priceUsd.total)}`);
  else if (measured) parts.push('费用未核实');
  const duration = formatDurationMs(totalDurationMs);
  if (duration) parts.push('处理 ' + duration);
  return parts;
};

export const TurnStatsLine: React.FC<TurnStatsLineProps> = (props) => {
  const { styles } = useExecutionFlowStyles();
  const parts = buildTurnStatsParts(props);
  if (parts.length === 0) return null;
  const { modelCalls, pricedCalls, priceUsd, promptTokens, completionTokens } = props;
  const line = parts.map(part => <span key={part}>{part}</span>);
  if (modelCalls == null) {
    return <div className={styles.statsLine} data-testid="turn-stats-line">{line}</div>;
  }

  return (
    <details className={styles.statsDetails}>
      <summary className={styles.statsLine} data-testid="turn-stats-line" title="查看本轮用量与费用明细">
        {line}
      </summary>
      <div className={styles.statsBreakdown}>
        {modelCalls > 0 && (
          <div>模型调用 {modelCalls} 次
            {promptTokens != null && ` · 输入 ${count(promptTokens)}`}
            {completionTokens != null && ` · 输出 ${count(completionTokens)}`}
          </div>
        )}
        {priceUsd && priceUsd.total > 0 ? (
          <>
            <div>输入（未命中）{money(priceUsd.input, true)} · 缓存命中 {money(priceUsd.cacheHit, true)} · 输出 {money(priceUsd.output, true)}</div>
            <div>共 {money(priceUsd.total, true)}，按本轮各次调用记录的美元单价估算，实际扣费以服务商账单为准。</div>
          </>
        ) : (
          <div>{modelCalls > 0 ? `仅核实 ${pricedCalls ?? 0}/${modelCalls} 次调用的费用，无法确认合计。` : '本轮没有可核对的计费记录。'}</div>
        )}
        <div>首个 Token 从发起模型请求计时，处理时长从本轮开始执行计时。</div>
      </div>
    </details>
  );
};

export default React.memo(TurnStatsLine);
