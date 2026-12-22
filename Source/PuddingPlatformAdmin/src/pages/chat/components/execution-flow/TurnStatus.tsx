import React, { useEffect, useState } from 'react';
import type { ExecutionFlowProjection } from '../../projections/executionFlowProjector';
import { useExecutionFlowStyles } from '../../styles/execution-flow.styles';
import { TurnStatusOrb } from './TurnStatusOrb';

// ── TurnStatus 类型（canonical 事件字段派生）───────────────────────────────

export type TurnStatusKind =
  | 'queued'
  | 'pending'
  | 'running'
  | 'succeeded'
  | 'failed'
  | 'cancelled';

/** 运行中阶段：全部来自已知事实，不推断模型内心状态。 */
export type TurnPhase =
  | 'connecting'
  | 'reasoning'
  | 'executing'
  | 'delegating'
  | 'answering';

export interface TurnStatus {
  kind: TurnStatusKind;
  /** running 时有效：当前阶段（来自已知事实）。 */
  phase?: TurnPhase;
  /** 终态事件 canonical id（派生自投影终态节点）。 */
  terminalEventId?: string;
}

/** 阶段文案（§5.1 固定五类）。 */
export const TURN_STATUS_PHASE_COPY: Record<TurnPhase, string> = {
  connecting: '正在连接模型',
  reasoning: '正在推理',
  executing: '正在执行工具',
  delegating: '正在等待子智能体',
  answering: '正在生成回答',
};

const TERMINAL_KINDS: ReadonlySet<TurnStatusKind> = new Set([
  'succeeded',
  'failed',
  'cancelled',
]);

/**
 * 从 CU-04 ExecutionFlowProjection 输出派生 TurnStatus（canonical 路径）：
 * 终态节点 → succeeded/failed/cancelled；无节点时依据 accepted/started，未知才 pending；
 * 最后节点 kind → 对应阶段；retry/未知节点 → connecting（重连/等待模型）。
 */
export function deriveTurnStatusFromProjection(
  projection: ExecutionFlowProjection,
): TurnStatus {
  const { terminal, nodes } = projection;
  if (terminal) {
    return {
      kind:
        terminal.state === 'completed'
          ? 'succeeded'
          : terminal.state === 'failed'
            ? 'failed'
            : 'cancelled',
      terminalEventId: terminal.firstEventId,
    };
  }
  const last = nodes[nodes.length - 1];
  if (!last) {
    if (projection.lifecycle === 'started') {
      return { kind: 'running', phase: 'connecting' };
    }
    return { kind: projection.lifecycle === 'accepted' ? 'queued' : 'pending' };
  }
  const phase: TurnPhase =
    last.kind === 'reasoning'
      ? 'reasoning'
      : last.kind === 'tool'
        ? 'executing'
        : last.kind === 'delegation'
          ? 'delegating'
          : last.kind === 'message'
            ? 'answering'
            : 'connecting';
  return { kind: 'running', phase };
}

/** 消息渲染层的已知事实（AgentMessageBubble 消费点输入）。 */
export interface TurnStatusFacts {
  /** turn 是否仍在运行（false = 终态已落定，TurnStatus 不渲染）。 */
  active: boolean;
  /** 是否有可见执行事件（reasoning/tool/delegation/answer 内容等）。 */
  hasVisibleEvents: boolean;
  /** 最近活动阶段；有可见事件但阶段未知时回落 connecting。 */
  phase?: TurnPhase;
}

/** 从消息渲染层已知事实派生 TurnStatus（非投影完整输入时的消费点路径）。 */
export function deriveTurnStatusFromFacts(facts: TurnStatusFacts): TurnStatus {
  if (!facts.active) return { kind: 'succeeded' };
  if (!facts.hasVisibleEvents) return { kind: 'pending' };
  return { kind: 'running', phase: facts.phase ?? 'connecting' };
}

// ── TurnStatus 组件 ────────────────────────────────────────────────────────

/** 运行时钟显示阈值（秒）；不足 15s 不显示计时（§5.1）。 */
export const TURN_STATUS_CLOCK_THRESHOLD_SECONDS = 15;

function formatElapsed(seconds: number): string {
  if (seconds < 60) return `${seconds}s`;
  const rest = seconds % 60;
  return `${Math.floor(seconds / 60)}m${rest ? `${rest}s` : ''}`;
}

export interface TurnStatusProps {
  status: TurnStatus;
  turnStartedAt: number;
  clockThresholdSeconds?: number;
  now?: number;
}

export const TurnStatus: React.FC<TurnStatusProps> = ({
  status, turnStartedAt, clockThresholdSeconds = TURN_STATUS_CLOCK_THRESHOLD_SECONDS, now,
}) => {
  const { styles } = useExecutionFlowStyles();
  if (TERMINAL_KINDS.has(status.kind)) return null;
  const waiting = status.kind === 'queued' || status.kind === 'pending';
  const label = status.kind === 'queued' ? '排队中'
    : status.kind === 'pending' ? '准备回复'
    : TURN_STATUS_PHASE_COPY[status.phase ?? 'connecting'];

  return (
    <span className={styles.turnStatusRow} data-testid="turn-status">
      {waiting ? (
        <span className={styles.waitingDots} aria-hidden="true"><i /><i /><i /></span>
      ) : (
        <TurnStatusOrb phase={status.phase} />
      )}
      <span className={styles.turnStatusLabel} aria-live="polite" data-testid="turn-status-label">
        {label}
      </span>
      <TurnElapsedLabel
        startedAt={turnStartedAt}
        waiting={waiting}
        threshold={clockThresholdSeconds}
        className={styles.turnStatusElapsed}
        now={now}
      />
    </span>
  );
};

// Keep the ticking clock outside the live region and the message body.
export interface TurnElapsedLabelProps {
  waiting?: boolean;
  threshold?: number;
  /** 持久化 turn 起点（毫秒时间戳）。 */
  startedAt: number;
  /** 样式类（复用头部 agentTimeText）。 */
  className?: string;
  /** 测试注入当前时间；未传时内部每秒 tick。 */
  now?: number;
}

export const TurnElapsedLabel: React.FC<TurnElapsedLabelProps> = ({
  waiting = false,
  threshold = 0,
  startedAt,
  className,
  now: nowProp,
}) => {
  const [now, setNow] = useState(() => nowProp ?? Date.now());

  useEffect(() => {
    if (nowProp !== undefined) return undefined;
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [nowProp]);

  const current = nowProp ?? now;
  const elapsedSeconds =
    Number.isFinite(startedAt) && startedAt > 0
      ? Math.max(0, Math.floor((current - startedAt) / 1000))
      : 0;

  if (elapsedSeconds < threshold) return null;
  return (
    <span className={className} data-testid="turn-elapsed-label">
      {waiting ? '已等待' : '已处理'} {formatElapsed(elapsedSeconds)}
    </span>
  );
};

export default React.memo(TurnStatus);
