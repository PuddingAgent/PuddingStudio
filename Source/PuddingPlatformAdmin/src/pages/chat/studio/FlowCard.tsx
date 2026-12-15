import React, { useEffect, useMemo, useRef, useState } from 'react';
import {
  ApartmentOutlined,
  CheckCircleFilled,
  DownOutlined,
  RightOutlined,
  PauseCircleFilled,
  RollbackOutlined,
  SettingOutlined,
  UpOutlined,
} from '@ant-design/icons';
import { Avatar, Button, Tooltip } from 'antd';
import {
  getPipelineRun,
  subscribePipelineRunStream,
} from '../../workspace-tasks/pipelineApi';
import {
  normalizeNodeStatus,
  normalizeRunStatus,
  NODE_STATUS_LABELS,
  RUN_STATUS_LABELS,
} from '@/services/platform/taskStatus';
import {
  type TaskPipelineRunRecord as Run,
  type TaskPipelineNodeRunRecord as Node,
} from '../../workspace-tasks/pipelineTypes';
import type { Studio } from './StudioContext';
import { layoutFlow } from './flowLayout';

export const needsApproval = (state: string) =>
  ['awaitingStartApproval', 'awaitingHandoffApproval'].includes(state);
export const needsUser = (state: string) =>
  needsApproval(state) || state === 'awaitingHumanInput';
export const finished = (run: Run) =>
  ['completed', 'failed', 'cancelled'].includes(normalizeRunStatus(run.status));

export function useLiveRun(
  run: Run | undefined,
  apply: (snapshot: Run) => void,
  stream = true,
) {
  const id = run?.runId;
  const workspace = run?.workspaceId;
  const done = run && finished(run);
  useEffect(() => {
    if (!id || !workspace || done) return;
    let alive = true;
    let lastUpdate = 0;
    const receive = (value: Run) => {
      if (alive && value.workspaceId === workspace && value.runId === id) {
        lastUpdate = Date.now();
        apply(value);
      }
    };
    const unsubscribe = stream
      ? subscribePipelineRunStream(workspace, id, receive)
      : undefined;
    // Resume after a sleeping desktop or an interrupted event stream.
    const recover = () => {
      if (!document.hidden && Date.now() - lastUpdate > 20000) {
        lastUpdate = Date.now();
        void getPipelineRun(workspace, id)
          .then(receive)
          .catch(() => {});
      }
    };
    const timer = window.setInterval(recover, 25000);
    document.addEventListener('visibilitychange', recover);
    return () => {
      alive = false;
      unsubscribe?.();
      window.clearInterval(timer);
      document.removeEventListener('visibilitychange', recover);
    };
  }, [id, workspace, done, apply, stream]);
}

type Step = Pick<Node, 'nodeId' | 'title' | 'status'>;
type Diagram = Pick<Run, 'title' | 'definition' | 'edgeDecisions'> & {
  status?: Run['status'];
  nodes: Step[];
};

function stepInfo(studio: Studio, run: Diagram, node: Step) {
  const spec = run.definition?.nodes.find((n) => n.nodeId === node.nodeId);
  const owner = studio.agents.find((a) => a.agentId === spec?.targetAgentId);
  const state = normalizeNodeStatus(node.status);
  const waiting = needsUser(state);
  const name = owner?.displayName || owner?.name || spec?.agentProfile?.role;
  const label =
    run.status === undefined
      ? spec?.kind === 'humanGate'
        ? '人工确认'
        : name || '查看说明'
      : waiting
        ? needsApproval(state)
          ? '等你决定'
          : '等你回复'
        : ['ready', 'pending', 'completed'].includes(state) && name
          ? name
          : NODE_STATUS_LABELS[state];
  const tone = waiting
    ? 'wait'
    : ['pending', 'skipped', 'cancelled'].includes(state)
      ? 'muted'
      : state === 'failed'
        ? 'failed'
        : state === 'completed'
          ? 'done'
          : 'active';
  return { state, waiting, label, tone, name, owner };
}

export function FlowCard({
  selected,
  studio,
  run,
  expanded,
  compact = false,
  onDetails,
  inspect,
}: {
  selected?: string;
  studio: Studio;
  run: Diagram;
  expanded?: boolean;
  compact?: boolean;
  onDetails?: () => void;
  inspect: (id: string) => void;
}) {
  const { positions, rows, count, edges, returns } = useMemo(
    () => layoutFlow(run),
    [run],
  );
  const [folded, fold] = useState(compact);
  const canvas = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(0);
  useEffect(() => {
    const el = canvas.current;
    if (!el || typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(([entry]) =>
      setWidth(entry.contentRect.width),
    );
    observer.observe(el);
    return () => observer.disconnect();
  }, [folded]);
  const gap = count > 4 ? 24 : 40;
  const pitch = 74;
  const cell = Math.min(
    208,
    Math.max(136, (width - (count - 1) * gap) / count),
  );
  const height = rows * pitch + 26;
  const graphWidth = count * (cell + gap) - gap;
  const completed = new Set(
    run.nodes
      .filter((n) => normalizeNodeStatus(n.status) === 'completed')
      .map((n) => n.nodeId),
  );
  const title = run.definition?.title || run.title || '工作流';
  const focus =
    run.nodes.find((n) => needsUser(normalizeNodeStatus(n.status))) ||
    run.nodes.find((n) =>
      ['running', 'failed', 'verifying'].includes(
        normalizeNodeStatus(n.status),
      ),
    );
  const step = positions.get(selected ?? focus?.nodeId ?? '');
  const phase = run.status === undefined ? undefined : normalizeRunStatus(run.status);
  const showStatus = phase && ['completed', 'failed', 'cancelled', 'paused'].includes(phase);
  // Scroll only the graph, never the surrounding conversation or the document.
  useEffect(() => {
    const el = canvas.current;
    if (!el || !step || !width) return;
    el.scrollLeft = step.x * (cell + gap) - (width - cell) / 2;
    el.scrollTop = step.y * pitch - (el.clientHeight - pitch) / 2;
  }, [step?.x, step?.y, width, folded, cell, gap]);

  return (
    <section
      className="ps-flow"
      aria-label={
        (run.status === undefined ? '工作流预览 · ' : '工作流进度 · ') + title
      }
    >
      <div className="ps-flow-bar">
        <button
          type="button"
          className="ps-link ps-flow-name"
          aria-expanded={!folded}
          title={title}
          onClick={() => fold(!folded)}
        >
          <ApartmentOutlined />
          <strong>{title}</strong>
          {folded ? <DownOutlined /> : <UpOutlined />}
        </button>
        <span
          className="ps-progress"
          role="status"
          title={
            run.status === undefined
              ? '还未启动'
              : RUN_STATUS_LABELS[normalizeRunStatus(run.status)]
          }
        >
          {folded && focus && onDetails && !showStatus && (
            <span className="ps-flow-step">
              {focus.title} · {stepInfo(studio, run, focus).label}
            </span>
          )}
          {run.status === undefined
            ? '预览 · ' + run.nodes.length + ' 步'
            : onDetails && showStatus && phase
              ? RUN_STATUS_LABELS[phase]
              : completed.size + ' / ' + run.nodes.length + ' 已完成'}
        </span>
        {onDetails ? (
          <Button
            type="text"
            size="small"
            aria-label={'查看工作流详情 · ' + title}
            onClick={onDetails}
          >
            详情 <RightOutlined />
          </Button>
        ) : (
          <Tooltip title="打开工作流工作台">
            <Button
              type="text"
              size="small"
              aria-label="编排工作流"
              icon={<SettingOutlined />}
              onClick={studio.workflows}
            >
              <span className="ps-label">编排</span>
            </Button>
          </Tooltip>
        )}
      </div>
      {!folded && (
        <div
          ref={canvas}
          className="ps-canvas"
          style={{ maxHeight: expanded ? 'var(--ps-canvas-height, 62vh)' : 285 }}
        >
          <div className="ps-plan" style={{ width: graphWidth, height }}>
            <svg width={graphWidth} height={height} aria-hidden="true">
              {edges.map((edge) => {
                const start = positions.get(edge.fromNodeId)!;
                const end = positions.get(edge.toNodeId)!;
                const x = start.x * (gap + cell) + cell;
                const y = start.y * pitch + 47;
                const toX = end.x * (gap + cell);
                const toY = end.y * pitch + 47;
                const live =
                  completed.has(edge.fromNodeId) &&
                  !run.edgeDecisions?.some(
                    (d) => d.edgeId === edge.edgeId && d.decision === 'Pruned',
                  );
                const path =
                  end.x === start.x + 1
                    ? [
                        'M',
                        x,
                        y,
                        'C',
                        x + gap * 0.64,
                        y,
                        toX - gap * 0.64,
                        toY,
                        toX,
                        toY,
                      ]
                    : [
                        'M',
                        x,
                        y,
                        'Q',
                        x + 14,
                        y,
                        x + 14,
                        y - 14,
                        'V',
                        14,
                        'Q',
                        x + 14,
                        6,
                        x + 6,
                        6,
                        'H',
                        toX - 6,
                        'Q',
                        toX - 14,
                        6,
                        toX - 14,
                        14,
                        'V',
                        toY - 14,
                        'Q',
                        toX - 14,
                        toY,
                        toX,
                        toY,
                      ];
                return (
                  <path
                    key={edge.edgeId}
                    d={path.join(' ')}
                    stroke={live ? '#7bb79f' : 'currentColor'}
                    strokeDasharray={live ? undefined : '3 4'}
                    fill="none"
                    strokeWidth="1.5"
                  />
                );
              })}
            </svg>
            {run.nodes.map((node) => {
              const pos = positions.get(node.nodeId)!;
              const { state, tone, name, owner, label, waiting } = stepInfo(
                studio,
                run,
                node,
              );
              return (
                <button
                  type="button"
                  key={node.nodeId}
                  aria-pressed={
                    selected === undefined
                      ? undefined
                      : selected === node.nodeId
                  }
                  data-tone={tone}
                  className="ps-node"
                  title={[
                    node.title,
                    name,
                    run.status !== undefined && NODE_STATUS_LABELS[state],
                  ]
                    .filter(Boolean)
                    .join(' · ')}
                  aria-label={
                    node.title +
                    '，' +
                    (run.status === undefined
                      ? label
                      : NODE_STATUS_LABELS[state])
                  }
                  onClick={() => inspect(node.nodeId)}
                  style={{
                    width: cell,
                    left: pos.x * (gap + cell),
                    top: 16 + pos.y * pitch,
                  }}
                >
                  {waiting ? (
                    <PauseCircleFilled className="ps-pause" />
                  ) : (
                    <Avatar
                      size={28}
                      src={
                        owner?.avatarId === 'neutral' ||
                        owner?.avatarUrl?.endsWith('/agent-avatar-neutral.png')
                          ? undefined
                          : owner?.avatarUrl
                      }
                      className="ps-avatar"
                    >
                      {name?.slice(0, 1) || <ApartmentOutlined />}
                    </Avatar>
                  )}
                  <span className="ps-node-text">
                    <strong>{node.title}</strong>
                    <small>{label}</small>
                  </span>
                  {state === 'completed' && (
                    <CheckCircleFilled className="ps-check" />
                  )}
                </button>
              );
            })}
          </div>
        </div>
      )}
      {!folded && returns.length > 0 && (
        <div className="ps-return-path">
          <RollbackOutlined />
          <span>
            回退路径　
            {returns
              .map((edge) => {
                const from = run.nodes.find(
                  (n) => n.nodeId === edge.fromNodeId,
                );
                const to = run.nodes.find((n) => n.nodeId === edge.toNodeId);
                return from?.title + ' → ' + to?.title;
              })
              .join('、')}
          </span>
        </div>
      )}
    </section>
  );
}

export default function TimelineFlow({
  studio,
  run,
  compact,
}: {
  studio: Studio;
  run: Run;
  compact: boolean;
}) {
  const folded = compact || finished(run);
  const inspect = (id?: string) => studio.open('graph', undefined, id, run.runId);
  return (
    <div className="ps-inline">
      <FlowCard
        key={folded ? 'compact' : 'current'}
        compact={folded}
        studio={studio}
        run={run}
        inspect={inspect}
        onDetails={() => inspect()}
      />
    </div>
  );
}
