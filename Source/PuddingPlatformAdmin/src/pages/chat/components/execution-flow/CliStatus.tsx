import React from 'react';
import type { ExecutionFlowProjection, ToolNode } from '../../projections/executionFlowProjector';
import type { TimelineItem } from '../../types';
import { useExecutionFlowStyles } from '../../styles/execution-flow.styles';
import { agentSource } from '../agentSource';
import { TurnElapsedLabel, type TurnPhase } from './TurnStatus';
import { TurnStatusOrb } from './TurnStatusOrb';

interface CliStatusProps {
  driver: string;
  startedAt: number;
  answering: boolean;
  items?: TimelineItem[];
  projection?: ExecutionFlowProjection;
}

interface Stage {
  phase: TurnPhase;
  label: string;
  since: number;
}

const timestamp = (value?: string) => value ? Date.parse(value) : 0;

export function cliStage({ startedAt, answering, items, projection }: CliStatusProps): Stage {
  // During reconnect the compact snapshot and the live stream can overlap.
  const running = new Map<string, { name?: string; at: number }>();
  const ended = new Set<string>();
  let last: Stage = { phase: 'connecting', label: '正在连接', since: startedAt };
  function change(phase: TurnPhase, label: string, at: number) {
    if (at && at < last.since) return;
    if (last.label !== label) last = { phase, label, since: at || startedAt };
  }
  function thought(text: string, at: number) {
    const body = text.replace(/^CLI · [^\n]+ · 正在连接\s*/, '').trim();
    if (!body) return;
    const step = body.match(/第 \d+ 步 · [^\n]+/g)?.pop();
    change('reasoning', step || '正在思考', at);
  }
  function tool(id: string, name: string | undefined, at: number, done: boolean, failed: boolean) {
    if (done) {
      ended.add(id);
      running.delete(id);
      change('reasoning', failed ? '工具失败，等待后续处理' : '正在处理结果', at);
    } else if (!ended.has(id)) running.set(id, { name, at });
  }
  function visit(node: ToolNode) {
    const at = timestamp(node.occurredAt);
    tool(node.toolCallId, node.name, at ? at + (node.durationMs ?? 0) : 0,
      node.state !== 'running', node.state === 'failed');
    node.children?.forEach(visit);
  }
  for (const node of projection?.nodes ?? []) {
    if (node.kind === 'tool') visit(node);
    if (node.kind === 'reasoning') thought(node.text, timestamp(node.occurredAt));
    if (node.kind === 'message') change('answering', '正在生成回复', timestamp(node.occurredAt));
  }
  for (const item of items ?? []) {
    if (item.type === 'thinking') thought(item.text ?? '', item.timestamp);
    if ((item.type === 'tool_call' || item.type === 'tool_result') && item.toolCallId) {
      tool(item.toolCallId, item.name, item.timestamp, item.type === 'tool_result',
        item.status === 'failed' || (item.exitCode ?? 0) !== 0);
    }
  }
  if (running.size) {
    const current = Array.from(running.values()).pop()!;
    const count = running.size > 1 ? ' 等 ' + running.size + ' 项' : '';
    return { phase: 'executing', label: '正在执行 ' + (current.name || '工具') + count, since: current.at || startedAt };
  }
  if (answering && !projection?.nodes.some(n => n.kind === 'message')) {
    return { phase: 'answering', label: '正在生成回复', since: last.since };
  }
  return last;
}

export const CliStatus: React.FC<CliStatusProps> = props => {
  const { styles } = useExecutionFlowStyles();
  const { phase, label, since } = cliStage(props);
  const title = agentSource(props.driver).label + ' · ' + label;
  return (
    <span className={styles.turnStatusRow} data-testid="cli-status" title={title}>
      <TurnStatusOrb phase={phase} />
      <span aria-live="polite" className={styles.turnStatusLabel}>{title}</span>
      <TurnElapsedLabel startedAt={since} className={styles.turnStatusElapsed} />
    </span>
  );
};
