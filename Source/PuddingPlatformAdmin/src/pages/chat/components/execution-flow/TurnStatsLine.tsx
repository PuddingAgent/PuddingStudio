import { formatTokenCost } from '@/utils/tokenCost';
import React from 'react';
import type { TurnMetrics } from '../../hooks/useTurnMetrics';
import { useExecutionFlowStyles } from '../../styles/execution-flow.styles';
import { formatDurationMs } from '../../utils/formatDuration';
import { agentSource } from '../agentSource';

export interface TurnStatsLineProps extends Partial<Omit<TurnMetrics, 'toolCount'>> {
  reasoningSegments?: number | null;
  toolCount?: number | null;
}

const count = (value: number) => value.toLocaleString('en-US');
export const buildTurnStatsParts = ({
  reasoningSegments, toolCount, totalDurationMs, providerTtftMs,
  totalTokens, modelCalls, price, providerId, modelId, modelName,
}: TurnStatsLineProps): string[] => {
  const parts: string[] = [];
  const cli = providerId?.startsWith('cli:') ? providerId.slice(4) : undefined;
  const model = modelName?.trim() || modelId?.trim();
  if (cli) parts.push(`${agentSource(cli).label} · ${model || '型号未记录'}`);
  else if (model) parts.push(`API · ${model}`);
  else if (providerId) parts.push('API · 型号未记录');
  const measured = modelCalls != null;
  const firstLabel = cli ? '首次响应' : '首个 Token';
  if (providerTtftMs != null && Number.isFinite(providerTtftMs) && providerTtftMs >= 0) {
    const delay = providerTtftMs < 1000 ? Math.round(providerTtftMs) + ' ms'
      : (providerTtftMs / 1000).toFixed(2) + ' s';
    parts.push(firstLabel + ' ' + delay);
  } else if (measured) parts.push(firstLabel + ' 未记录');
  if (reasoningSegments && reasoningSegments > 0) parts.push(`${reasoningSegments} 步思考`);
  if (toolCount != null && toolCount >= 0) parts.push(`工具 ${toolCount} 次`);
  if (totalTokens != null && Number.isSafeInteger(totalTokens) && totalTokens >= 0) {
    parts.push(`${count(totalTokens)} tokens`);
  } else if (measured) parts.push('用量未记录');
  if (price && price.total > 0) parts.push(`预估费用 ${formatTokenCost(price.total, price.currency, 'compact')}`);
  else if (measured) parts.push('费用未核实');
  const duration = formatDurationMs(totalDurationMs);
  if (duration) parts.push('处理 ' + duration);
  return parts;
};

const amount = (value: number, currency?: string) => (
  <span title={formatTokenCost(value, currency, 'detail')}>
    {formatTokenCost(value, currency, 'compact')}
  </span>
);

export const TurnStatsLine: React.FC<TurnStatsLineProps> = (props) => {
  const { styles } = useExecutionFlowStyles();
  const parts = buildTurnStatsParts(props);
  if (parts.length === 0) return null;
  const { modelCalls, pricedCalls, price, promptTokens, completionTokens } = props;
  const line = parts.map(part => <span key={part}>{part}</span>);
  if (modelCalls == null) {
    return <div className={styles.statsLine} data-testid="turn-stats-line">{line}</div>;
  }

  return (
    <details className={styles.statsDetails}>
      <summary className={styles.statsLine} data-testid="turn-stats-line" title={price && price.total > 0
        ? `预估费用 ${formatTokenCost(price.total, price.currency, 'detail')} · 查看本轮明细`
        : '查看本轮用量与费用明细'}>
        {line}
      </summary>
      <div className={styles.statsBreakdown}>
        {props.modelId && props.modelName && props.modelName !== props.modelId && (
          <div style={{ overflowWrap: 'anywhere' }}>模型名称 {props.modelId}</div>
        )}
        {modelCalls > 0 && (
          <div>模型调用 {modelCalls} 次
            {promptTokens != null && ` · 输入 ${count(promptTokens)}`}
            {completionTokens != null && ` · 输出 ${count(completionTokens)}`}
          </div>
        )}
        {price && price.total > 0 ? (
          <>
            <div>
              输入（未命中）{amount(price.input, price.currency)}
              {' · '}缓存命中 {amount(price.cacheHit, price.currency)}
              {' · '}输出 {amount(price.output, price.currency)}
            </div>
            <div>共 {amount(price.total, price.currency)}，实际扣费以服务商账单为准。</div>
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
