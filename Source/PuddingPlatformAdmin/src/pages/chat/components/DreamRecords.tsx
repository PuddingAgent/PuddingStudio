import {
  BookOutlined,
  CheckOutlined,
  CloseOutlined,
  DownOutlined,
  HistoryOutlined,
  MessageOutlined,
  RightOutlined,
  SearchOutlined,
} from '@ant-design/icons';
import { request } from '@umijs/max';
import { Button, Empty, Spin, Typography } from 'antd';
import * as React from 'react';
import { useEffect, useLayoutEffect, useRef, useState } from 'react';

type Action = 'apply' | 'reject' | 'undo' | 'useful' | 'incorrect';
type Change = {
  id: string;
  kind: string;
  title: string;
  reason: string;
  before: string;
  after: string;
  evidence: string;
  sourceMessageId?: string;
  chapterId?: string;
  otherId?: string;
  decisions: { action: Action; createdAt: number }[];
};
export type Plan = {
  id: string;
  trigger: string;
  mode: string;
  sessionId?: string;
  createdAt: number;
  scanned: number;
  rejected: number;
  durationMs: number;
  inputChars: number;
  changes: Change[];
};

const triggers: Record<string, string> = {
  SessionSwitched: '切换会话',
  ContextCompacted: '上下文压缩',
  TaskCompleted: '任务完成',
  manual: '手动整理',
  idle: '空闲整理',
  periodic: '定期巡检',
  library: '自动编目',
};
const kinds: Record<string, string> = {
  create: '新增',
  update: '补充',
  supersede: '修正',
  merge: '合并',
  archive: '归档',
  reinforce: '强化',
  relate: '关联',
  skill: '技能草稿',
};

export type Run = {
  id: string;
  startedAt: number;
  updatedAt: number;
  planId?: string;
  mode: string;
  state: string;
  trigger: string;
  scanned: number;
  total: number;
  duplicateCount: number;
  applied: number;
  skipped: number;
  steps: { sequence: number; stage: string; detail: string; at: number }[];
};

export const results: Record<string, string> = {
  completed: '已完成',
  running: '整理中',
  failed: '失败',
  cancelled: '已中止',
  pending: '等待中',
  retrying: '稍后重试',
  processing: '整理中',
  dead_letter: '重试已停止',
  succeeded: '已完成',
};

export const mode = (value: string) =>
  value === 'catalog'
    ? '图书馆编目'
    : value === 'deep'
    ? '整理已有记忆'
    : value === 'session'
    ? '会话提取'
    : '日常整理';

export const date = (ms: number) =>
  new Date(ms).toLocaleString('zh-CN', {
    month: 'numeric',
    day: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  });

const options = { skipErrorHandler: true };

function duration(ms: number) {
  return ms < 1000 ? ms + ' ms' : (ms / 1000).toFixed(1) + ' 秒';
}

export function Result({ value }: { value: string }) {
  return (
    <span className="dream-result" data-state={value}>
      {results[value] || '已记录'}
    </span>
  );
}

export function Changes({ plan }: { plan: Plan }) {
  return (
    <div className="dream-changes">
      <span className="dream-muted">
        分析 {plan.scanned} 页 · 过滤 {plan.rejected} 条 · 耗时{' '}
        {duration(plan.durationMs)}
      </span>
      {!plan.changes.length && <div>没有需要写入的内容。</div>}
      {plan.changes.map((c) => {
        const actions = c.decisions.map((d) => d.action);
        return (
          <details key={c.id}>
            <summary>
              <b>{kinds[c.kind] || '整理'}</b> {c.title} ·{' '}
              {actions.includes('undo')
                ? '已撤销'
                : actions.includes('apply')
                ? '已自动写入'
                : '未写入'}
            </summary>
            <p>{c.reason}</p>
            {c.before && (
              <p>
                <b>原文</b>
                {c.before}
              </p>
            )}
            <p>
              <b>结果</b>
              {c.after}
            </p>
            {c.evidence && (
              <p className="dream-muted">
                <b>依据</b>
                {c.evidence}
              </p>
            )}
          </details>
        );
      })}
    </div>
  );
}

function PlanDetail({ url }: { url: string }) {
  const [plan, setPlan] = useState<Plan>();
  const [failed, setFailed] = useState(false);
  const [attempt, retry] = useState(0);
  useEffect(() => {
    let active = true;
    setFailed(false);
    request<Plan>(url, options)
      .then((p) => {
        if (active) setPlan(p);
      })
      .catch(() => {
        if (active) setFailed(true);
      });
    return () => {
      active = false;
    };
  }, [url, attempt]);
  if (failed)
    return (
      <Button onClick={() => retry((x) => x + 1)}>变更载入失败，重试</Button>
    );
  return plan ? <Changes plan={plan} /> : <Spin size="small" />;
}

type TraceProps = {
  base: string;
  setup: React.ReactNode;
  refresh: () => void;
};

function Trace({ run, base, setup, refresh }: TraceProps & { run: Run }) {
  const ms = Math.max(0, run.updatedAt - run.startedAt);
  return (
    <section className="dream-trace" aria-label="运行轨迹">
      <div className="dream-trace-title">
        <h3>运行轨迹</h3>
        <Typography.Text
          className="dream-id"
          copyable={{ text: run.id }}
          title={run.id}
        >
          运行编号 {run.id.slice(0, 8)}…
        </Typography.Text>
      </div>
      <div className="dream-meta">
        {mode(run.mode)} · {triggers[run.trigger] || '定时整理'} ·{' '}
        {date(run.startedAt)}
      </div>
      <div className="dream-meta">
        用时 {duration(ms)} · 重复 {run.duplicateCount} 条 · 跳过 {run.skipped}{' '}
        条
      </div>
      <ol>
        {run.steps.map((step, i) => {
          const last = i === run.steps.length - 1;
          const failed =
            step.stage === '中断' || (last && run.state === 'failed');
          const done = last && run.state === 'completed';
          return (
            <li
              key={step.sequence ?? i}
              className={failed ? 'is-failed' : done ? 'is-done' : undefined}
            >
              <span className="dream-dot">
                {failed ? <CloseOutlined /> : done ? <CheckOutlined /> : null}
              </span>
              <div>
                <strong>{step.stage}</strong>
                <time>
                  {new Date(step.at).toLocaleTimeString('zh-CN', {
                    hour12: false,
                  })}
                </time>
              </div>
              <div className="dream-step-detail">{step.detail}</div>
            </li>
          );
        })}
      </ol>
      {!run.steps.length && (
        <p>
          暂时没有步骤记录。
          <Button type="link" onClick={refresh}>
            刷新进度
          </Button>
        </p>
      )}
      {run.state === 'failed' && setup}
      {run.planId && (
        <div className="dream-write">
          <h4>记忆变更</h4>
          <PlanDetail
            key={run.planId + run.state}
            url={base + '/plans/' + encodeURIComponent(run.planId)}
          />
        </div>
      )}
    </section>
  );
}

type HistoryProps = TraceProps & {
  runs: Run[];
  paged: boolean;
};
const icons: Record<string, React.ReactNode> = {
  catalog: <BookOutlined />,
  deep: <SearchOutlined />,
  session: <MessageOutlined />,
};

export function DreamRecords({ runs, paged, ...traceProps }: HistoryProps) {
  const [filter, setFilter] = useState('全部');
  const [selected, select] = useState<string>();
  const container = useRef<HTMLDivElement>(null);
  const [wide, setWide] = useState(false);
  useLayoutEffect(() => {
    const el = container.current;
    if (!el || !window.ResizeObserver) return;
    const observer = new ResizeObserver(([entry]) =>
      setWide(entry.contentRect.width >= 890),
    );
    observer.observe(el);
    return () => observer.disconnect();
  }, []);
  const groups: Record<string, Run[]> = {
    全部: runs,
    有写入: runs.filter((r) => r.applied > 0),
    失败: runs.filter((r) => r.state === 'failed'),
  };
  const shown = groups[filter];
  const current =
    shown.find((run) => run.id === selected) ?? (wide ? shown[0] : undefined);
  const trace = current && (
    <Trace key={current.id} run={current} {...traceProps} />
  );
  return (
    <div
      ref={container}
      className={'dream-history' + (wide && current ? ' is-wide' : '')}
    >
      <div className="dream-list">
        <div className="dream-filters" role="group" aria-label="筛选整理记录">
          {paged && <span>本页</span>}
          {Object.entries(groups).map(([name, items]) => (
            <button
              type="button"
              key={name}
              aria-pressed={filter === name}
              onClick={() => {
                setFilter(name);
                select(undefined);
              }}
            >
              {name} <span>{items.length}</span>
            </button>
          ))}
        </div>
        {!shown.length && (
          <Empty
            image={Empty.PRESENTED_IMAGE_SIMPLE}
            description={
              (paged ? '本页' : '') + '没有' + filter + '的整理记录。'
            }
          >
            <Button onClick={() => setFilter('全部')}>查看全部记录</Button>
          </Empty>
        )}
        {shown.map((run) => {
          const active = run.id === current?.id;
          const catalog = run.mode === 'catalog';
          return (
            <React.Fragment key={run.id}>
              <button
                type="button"
                className="dream-row"
                aria-expanded={active}
                onClick={() => select(active && !wide ? undefined : run.id)}
              >
                <span className="dream-type" data-mode={run.mode}>
                  {icons[run.mode] || <HistoryOutlined />}
                </span>
                <span className="dream-when">
                  <strong>{mode(run.mode)}</strong>
                  <time>{date(run.startedAt)}</time>
                </span>
                <Result value={run.state} />
                <span className="dream-counts">
                  <span>
                    {catalog ? '原文归档' : '扫描'} <b>{run.scanned}</b>
                  </span>
                  <span>
                    {catalog ? '提取结论' : '写入'}{' '}
                    <b className={run.applied ? 'has-writes' : undefined}>
                      {run.applied}
                    </b>
                  </span>
                  {!catalog && (
                    <span>
                      跳过 <b>{run.skipped}</b>
                    </span>
                  )}
                </span>
                {active && !wide ? <DownOutlined /> : <RightOutlined />}
              </button>
              {active && !wide && trace}
            </React.Fragment>
          );
        })}
      </div>
      {wide && trace}
    </div>
  );
}
