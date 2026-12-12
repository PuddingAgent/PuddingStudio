import {
  ClockCircleOutlined,
  ExclamationCircleOutlined,
  LoadingOutlined,
  MoonOutlined,
  PauseCircleOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import { history, request, useModel } from '@umijs/max';
import {
  Alert,
  Progress,
  Timeline,
  Button,
  Drawer,
  Empty,
  Segmented,
  Space,
  Spin,
  Tag,
  Tooltip,
  Typography,
  theme,
} from 'antd';
import * as React from 'react';
import { useCallback, useEffect, useRef, useState } from 'react';

type State = 'idle' | 'queued' | 'running' | 'paused' | 'failed';
type Status = {
  state: State;
  waiting: number;
  runCount: number;
  latest?: Run;
  applied: number;
  lastAt?: number;
  recent?: { status: string; updatedAt: number; retryCount: number };
};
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
type Plan = {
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
type Props = {
  workspaceId: string;
  agentId: string;
  sessionId?: string | null;
  className?: string;
  inline?: boolean;
};

const states = {
  idle: '空闲',
  running: '整理中',
  queued: '等待空闲',
  paused: '已暂停',
  failed: '整理失败',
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
type Run = {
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
type Job = {
  jobId: string;
  status: string;
  createdAt: number;
  retryCount: number;
  configuration: boolean;
};
type Records = { runs: Run[]; queue: Job[] };
const results: Record<string, string> = {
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
const mode = (value: string) =>
  value === 'catalog'
    ? '图书馆编目'
    : value === 'deep'
    ? '整理已有记忆'
    : value === 'session'
    ? '会话提取'
    : '日常整理';
const date = (ms: number) =>
  new Date(ms).toLocaleString('zh-CN', {
    month: 'numeric',
    day: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  });
const options = { skipErrorHandler: true };

function Changes({ plan }: { plan: Plan }) {
  return (
    <div style={{ overflowWrap: 'anywhere' }}>
      <Typography.Text type="secondary">
        分析 {plan.scanned} 页 · 过滤 {plan.rejected} 条 · 耗时{' '}
        {plan.durationMs} ms
      </Typography.Text>
      {!plan.changes.length && <p>没有需要写入的内容。</p>}
      {plan.changes.map((c) => {
        const actions = c.decisions.map((d) => d.action);
        return (
          <details key={c.id} style={{ paddingBlock: 8 }}>
            <summary style={{ cursor: 'pointer' }}>
              <Tag>{kinds[c.kind] || '整理'}</Tag>
              {c.title} ·{' '}
              {actions.includes('undo')
                ? '已撤销'
                : actions.includes('apply')
                ? '已自动写入'
                : '未写入'}
            </summary>
            <p>{c.reason}</p>
            {c.before && (
              <p style={{ whiteSpace: 'pre-wrap' }}>原文　{c.before}</p>
            )}
            <p style={{ whiteSpace: 'pre-wrap' }}>结果　{c.after}</p>
            <Typography.Text type="secondary">
              依据　{c.evidence}
            </Typography.Text>
          </details>
        );
      })}
    </div>
  );
}

function Trace({ run, base }: { run: Run; base: string }) {
  const [plan, setPlan] = useState<Plan>();
  const [failed, setFailed] = useState(false);
  const [expanded, setExpanded] = useState(false);
  const [attempt, retry] = useState(0);
  useEffect(() => {
    if (!run.planId || !expanded) return;
    let active = true;
    setFailed(false);
    request<Plan>(base + '/plans/' + run.planId, options)
      .then((p) => {
        if (active) setPlan(p);
      })
      .catch(() => {
        if (active) setFailed(true);
      });
    return () => {
      active = false;
    };
  }, [base, run.planId, run.state, expanded, attempt]);
  return (
    <details
      onToggle={(e) => setExpanded(e.currentTarget.open)}
      style={{
        paddingBlock: 14,
        borderBottom: '1px solid var(--pudding-admin-border,#8883)',
      }}
    >
      <summary style={{ cursor: 'pointer', lineHeight: 2 }}>
        <strong>{mode(run.mode)}</strong>　{date(run.startedAt)}　
        <Tag
          color={
            run.state === 'completed'
              ? 'success'
              : run.state === 'failed'
              ? 'error'
              : 'default'
          }
        >
          {results[run.state] || '已记录'}
        </Tag>
        <span style={{ display: 'inline-block' }}>
          {run.mode === 'catalog' ? (
            <>原文归档 {run.scanned} · 提取结论 {run.applied}</>
          ) : (
            <>扫描 {run.scanned} · 写入 {run.applied} · 跳过 {run.skipped}</>
          )}
        </span>
        　<Typography.Link>查看轨迹</Typography.Link>
      </summary>
      <p>
        {triggers[run.trigger] || '定时整理'} · 重复 {run.duplicateCount} 条 ·
        用时 {Math.max(0, run.updatedAt - run.startedAt)} ms
      </p>
      <Typography.Text type="secondary" copyable={{ text: run.id }}>
        运行编号 {run.id}
      </Typography.Text>
      <Timeline
        style={{ marginTop: 22 }}
        items={run.steps.map((step) => ({
          color: step.stage === '中断' ? 'red' : 'blue',
          children: (
            <>
              <strong>{step.stage}</strong>　
              {new Date(step.at).toLocaleTimeString()}
              <br />
              {step.detail}
            </>
          ),
        }))}
      />
      {failed ? (
        <Button onClick={() => retry((x) => x + 1)}>变更载入失败，重试</Button>
      ) : plan ? (
        <Changes plan={plan} />
      ) : (
        run.planId && <Spin />
      )}
    </details>
  );
}

export default function AutoDreamStatus(props: Props) {
  const { initialState } = useModel('@@initialState');
  if (initialState?.currentUser?.access !== 'admin') return null;
  return (
    <DreamPanel
      key={JSON.stringify([props.workspaceId, props.agentId])}
      {...props}
    />
  );
}

export function DreamPanel({
  workspaceId,
  agentId,
  sessionId,
  className,
  inline = false,
}: Props) {
  const { token } = theme.useToken();
  const base = `/api/admin/auto-dream/${encodeURIComponent(
    workspaceId,
  )}/${encodeURIComponent(agentId)}`;
  const [open, setOpen] = useState(inline);
  const [status, setStatus] = useState<Status>();
  const [plans, setPlans] = useState<Plan[]>();
  const [offset, setOffset] = useState(0);
  const [records, setRecords] = useState<Records>();
  const [tab, setTab] = useState('整理记录');
  const [error, setError] = useState('');
  const [notice, setNotice] = useState('');
  const [busy, setBusy] = useState(false);
  const generation = useRef(0);
  const reload = useCallback(async () => {
    const id = ++generation.current;
    try {
      const [summary, history, details] = await Promise.all([
        request<Status>(base + '/status', options),
        open && tab !== '变更记录'
          ? request<Records>(base + '/runs?offset=' + offset, options)
          : undefined,
        open && tab === '变更记录'
          ? request<Plan[]>(base + '/plans?offset=' + offset, options)
          : undefined,
      ]);
      if (id !== generation.current) return;
      if (!summary?.state) throw Error();
      setError('');
      setStatus(summary);
      setRecords(history);
      setPlans(details);
    } catch {
      if (id === generation.current)
        setError('暂时读不到整理记录，请检查连接后重试。');
    }
  }, [base, offset, open, tab]);
  const active = status?.state === 'running' || status?.state === 'queued';
  useEffect(() => {
    void reload();
    const tick = () => {
      if (!document.hidden) void reload();
    };
    const timer = window.setInterval(tick, active || open ? 4000 : 30000);
    document.addEventListener('visibilitychange', tick);
    return () => {
      generation.current++;
      window.clearInterval(timer);
      document.removeEventListener('visibilitychange', tick);
    };
  }, [reload, active, open]);
  async function start(current: boolean) {
    setBusy(true);
    setNotice('');
    try {
      await request(base + '/preview', {
        ...options,
        method: 'POST',
        data: { sessionId: current ? sessionId : null },
      });
      setOffset(0);
      setTab('整理记录');
      setNotice('已加入队列，后台会自动校验并写入符合条件的记忆。');
      await reload();
    } catch (e) {
      const code = (e as { response?: { status: number } }).response?.status;
      setNotice(
        code === 422
          ? '当前会话还没有可整理的用户消息。'
          : code === 409
          ? '后台整理已暂停，请检查工作区设置。'
          : '未能开始整理，请重试。',
      );
    } finally {
      setBusy(false);
    }
  }
  const state = error ? 'failed' : status?.state ?? 'idle';
  const label = 'AutoDream · 自动整理记忆 · ' + states[state];
  const icon =
    state === 'running' ? (
      <LoadingOutlined />
    ) : state === 'queued' ? (
      <ClockCircleOutlined />
    ) : state === 'failed' ? (
      <ExclamationCircleOutlined style={{ color: token.colorError }} />
    ) : state === 'paused' ? (
      <PauseCircleOutlined />
    ) : (
      <MoonOutlined />
    );
  const latest = status?.latest;
  const count =
    tab === '整理记录'
      ? records?.runs.length
      : tab === '变更记录'
      ? plans?.length
      : records?.queue.length;
  const setup = (
    <Button
      type="link"
      onClick={() =>
        history.push('/workspace/' + encodeURIComponent(workspaceId))
      }
    >
      查看智能体设置
    </Button>
  );
  const content = (
    <div
      style={{
        display: 'grid',
        gap: 14,
        overflowWrap: 'anywhere',
        gridTemplateColumns: 'minmax(0,1fr)',
      }}
    >
      {error && (
        <Alert
          type="error"
          message={error}
          action={<Button onClick={reload}>重试</Button>}
        />
      )}
      <div
        style={{
          background: token.colorFillQuaternary,
          borderRadius: 12,
          padding: 18,
        }}
      >
        <Space wrap size="large">
          <strong>
            {icon} {states[state]}
          </strong>
          <span>已整理 {status?.runCount ?? 0} 次</span>
          <span>已写入 {status?.applied ?? 0} 条</span>
          <span>排队 {status?.waiting ?? 0} 项</span>
        </Space>
        {latest && (
          <div style={{ marginTop: 10 }}>
            最近一次　{date(latest.startedAt)} · 已扫描 {latest.scanned} 页 ·
            已写入 {latest.applied} 条
            {state === 'running' && latest.total > 0 && (
              <Progress
                percent={Math.min(
                  100,
                  Math.round((100 * latest.scanned) / latest.total),
                )}
              />
            )}
          </div>
        )}
        <p>
          自动提取稳定偏好、项目决策和可复用结论。整理已有记忆时在本地分批检查重复和同源内容，保留原始记录。
        </p>
        <Space wrap>
          <Button
            type="primary"
            loading={busy}
            disabled={active || state === 'paused'}
            onClick={() => start(false)}
          >
            整理已有记忆
          </Button>
          {sessionId && (
            <Button
              disabled={active || busy || state === 'paused'}
              onClick={() => start(true)}
            >
              整理当前会话
            </Button>
          )}
          {(state === 'failed' || state === 'paused') && setup}
        </Space>
        {notice && <p role="status">{notice}</p>}
      </div>
      <Segmented
        style={{ justifySelf: 'start', maxWidth: '100%' }}
        options={['整理记录', '变更记录', '任务队列']}
        value={tab}
        onChange={(v) => {
          setOffset(0);
          setTab(String(v));
          setPlans(undefined);
          setRecords(undefined);
        }}
      />
      {tab === '整理记录' && (
        <div>
          <strong>运行轨迹</strong>
          {records?.runs.map((run) => (
            <Trace key={run.id} run={run} base={base} />
          ))}
        </div>
      )}
      {tab === '变更记录' &&
        plans?.map((p) => (
          <details key={p.id}>
            <summary style={{ cursor: 'pointer' }}>
              {date(p.createdAt)}　{mode(p.mode)} · {p.changes.length} 项记录
            </summary>
            <Changes plan={p} />
          </details>
        ))}
      {tab === '任务队列' &&
        records?.queue.map((job) => (
          <div key={job.jobId}>
            <Tag>{results[job.status] || '已记录'}</Tag>
            {date(job.createdAt)} · 重试 {job.retryCount} 次
            {job.configuration && (
              <div>智能体尚未配置可用的后台模型。{setup}</div>
            )}
            <details>
              <summary>查看任务编号</summary>
              <Typography.Text copyable>{job.jobId}</Typography.Text>
            </details>
          </div>
        ))}
      {count === undefined && !error && <Spin />}
      {count === 0 && (
        <Empty
          image={Empty.PRESENTED_IMAGE_SIMPLE}
          description={
            active
              ? '正在等待任务开始，记录将自动更新。'
              : '这里还没有记录。可以整理已有记忆，或等待下次会话结束。'
          }
        >
          <Button onClick={reload}>刷新记录</Button>
        </Empty>
      )}
      <Space>
        {offset > 0 && (
          <Button onClick={() => setOffset(offset - 20)}>上一页</Button>
        )}
        {count === 20 && (
          <Button onClick={() => setOffset(offset + 20)}>更早记录</Button>
        )}
      </Space>
    </div>
  );
  if (inline)
    return (
      <section className="memory-dream" aria-label="AutoDream 记忆成长">
        <div className="memory-dream-head">
          <h2>
            <MoonOutlined /> 记忆成长
          </h2>
          <Button icon={<ReloadOutlined />} type="text" onClick={reload}>
            刷新记录
          </Button>
        </div>
        {content}
      </section>
    );

  return (
    <>
      <Tooltip title={label}>
        <button
          type="button"
          className={className}
          aria-label={label}
          onClick={() => {
            setNotice('');
            setOpen(true);
          }}
        >
          {icon}
        </button>
      </Tooltip>
      <Drawer
        title={
          <Space>
            <MoonOutlined />
            记忆成长 · AutoDream
          </Space>
        }
        width="min(540px, 100vw)"
        open={open}
        onClose={() => setOpen(false)}
        extra={
          <Space>
            <Button
              size="small"
              onClick={() =>
                history.push(
                  '/auto-dream?' +
                    new URLSearchParams({ workspaceId, agentId }).toString(),
                )
              }
            >
              管理
            </Button>
            <Button
              type="text"
              icon={<ReloadOutlined />}
              aria-label="刷新整理记录"
              onClick={reload}
            />
          </Space>
        }
      >
        {content}
      </Drawer>
    </>
  );
}
