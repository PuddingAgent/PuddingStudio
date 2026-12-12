import {
  CheckOutlined,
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
  Badge,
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

type State = 'idle' | 'queued' | 'running' | 'paused' | 'failed' | 'review';
type Status = {
  state: State;
  waiting: number;
  pending: number;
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
  review: '待确认',
};
const triggers: Record<string, string> = {
  SessionSwitched: '切换会话',
  ContextCompacted: '上下文压缩',
  TaskCompleted: '任务完成',
  manual: '手动整理',
  idle: '空闲整理',
  periodic: '定期巡检',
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
const actions: Record<Action, string> = {
  apply: '已应用',
  reject: '已忽略',
  undo: '已撤销',
  useful: '有帮助',
  incorrect: '不准确',
};
const date = (ms: number) =>
  new Date(ms).toLocaleString('zh-CN', {
    month: 'numeric',
    day: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  });
const options = { skipErrorHandler: true };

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
  const [tab, setTab] = useState('全部记录');
  const [error, setError] = useState('');
  const [notice, setNotice] = useState('');
  const [busy, setBusy] = useState('');
  const generation = useRef(0);

  const reload = useCallback(async () => {
    const id = ++generation.current;
    try {
      const [summary, records] = await Promise.all([
        request<Status>(base + '/status', options),
        open
          ? request<Plan[]>(base + '/plans?offset=' + offset, options)
          : undefined,
      ]);
      if (id !== generation.current) return;
      if (!summary?.state || (open && !Array.isArray(records)))
        throw new Error();
      setStatus(summary);
      setPlans(records);
      setError('');
    } catch {
      if (id === generation.current)
        setError('暂时无法读取整理记录，请检查连接后重试。');
    }
  }, [base, open, offset]);

  const active = status?.state === 'queued' || status?.state === 'running';
  useEffect(() => {
    void reload();
    const tick = () => {
      if (!document.hidden) void reload();
    };
    const timer = window.setInterval(tick, active && open ? 4000 : 30000);
    document.addEventListener('visibilitychange', tick);
    return () => {
      generation.current++;
      window.clearInterval(timer);
      document.removeEventListener('visibilitychange', tick);
    };
  }, [reload, active]);

  async function submit(path: string, data: object, id: string) {
    if (busy) return;
    setBusy(id);
    setNotice('');
    try {
      await request(base + path, { ...options, method: 'POST', data });
      if (path === '/preview') {
        setOffset(0);
        setTab('全部记录');
        setNotice('已加入队列。后台会在空闲时生成建议，确认前不会改动记忆。');
      }
      await reload();
    } catch (exception) {
      const code = (exception as { response?: { status?: number } }).response
        ?.status;
      setError(
        code === 409
          ? '内容已变化或受到保护，原文已保留。请刷新后重新核对。'
          : code === 422
          ? '当前会话还没有可整理的消息，可先整理已有记忆。'
          : '操作没有完成，请刷新后重试。',
      );
    } finally {
      setBusy('');
    }
  }

  const state = error ? 'failed' : status?.state ?? 'idle';
  const label = `AutoDream · 自动整理记忆 · ${states[state]}${
    status?.pending ? ' · ' + status.pending + ' 条待确认' : ''
  }`;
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
  const review = tab === '待确认';
  const entries = plans
    ?.map((p) => ({
      ...p,
      changes: p.changes.filter((c) => !review || !c.decisions.length),
    }))
    .filter((p) => !review || p.changes.length);
  const preview = (current: boolean) => (
    <Button
      key={String(current)}
      type={current ? 'default' : 'primary'}
      disabled={!!busy || active || state === 'paused'}
      loading={busy === (current ? 'session' : 'deep')}
      onClick={() =>
        submit(
          '/preview',
          { sessionId: current ? sessionId : null },
          current ? 'session' : 'deep',
        )
      }
    >
      {current ? '整理当前会话' : '整理已有记忆'}
    </Button>
  );

  function card(plan: Plan, c: Change) {
    const has = (action: Action) =>
      c.decisions.some((d) => d.action === action);
    const applied = has('apply') && !has('undo');
    const button = (action: Action, text: string) => (
      <Button
        type={action === 'apply' ? 'primary' : 'default'}
        size="small"
        disabled={!!busy}
        loading={busy === c.id + action}
        onClick={() =>
          submit(
            '/plans/' + plan.id + '/changes/' + c.id,
            { action },
            c.id + action,
          )
        }
      >
        {text}
      </Button>
    );
    return (
      <article
        key={c.id}
        style={{
          margin: '12px 0',
          padding: 16,
          borderRadius: 12,
          border: '1px solid ' + token.colorBorderSecondary,
          overflowWrap: 'anywhere',
        }}
      >
        <Space wrap>
          <Tag color="blue">{kinds[c.kind]}</Tag>
          <strong>{c.title}</strong>
          {has('undo') ? (
            <Tag>已撤销</Tag>
          ) : applied ? (
            <Tag color="green">已应用</Tag>
          ) : has('reject') ? (
            <Tag>已忽略</Tag>
          ) : null}
        </Space>
        <div
          style={{ margin: '10px 0', whiteSpace: 'pre-wrap', lineHeight: 1.65 }}
        >
          {c.before && (
            <div style={{ padding: 10, background: token.colorFillQuaternary }}>
              <b>原文　</b>
              {c.before}
            </div>
          )}
          <div style={{ padding: 10, background: token.colorSuccessBg }}>
            <b>建议　</b>
            {c.after}
          </div>
        </div>
        <p>{c.reason}</p>
        <details style={{ color: token.colorTextSecondary, marginBottom: 12 }}>
          <summary style={{ cursor: 'pointer' }}>查看依据与处理记录</summary>
          <p>
            {c.sourceMessageId ? '用户原话' : '相关章节'} · {c.evidence}
          </p>
          {c.otherId && <div>相关章节编号 · {c.otherId}</div>}
          {c.sourceMessageId && <div>消息编号 · {c.sourceMessageId}</div>}
          {c.decisions
            .slice()
            .sort((a, b) => a.createdAt - b.createdAt)
            .map((d) => (
              <div key={d.action}>
                {date(d.createdAt)}　{actions[d.action]}
              </div>
            ))}
        </details>
        <Space wrap>
          {!c.decisions.length && (
            <>
              {button('apply', c.kind === 'skill' ? '保留草稿' : '应用建议')}
              {button('reject', '忽略')}
            </>
          )}
          {applied && button('undo', '撤销')}
          {applied && !has('useful') && !has('incorrect') && (
            <>
              {button('useful', '有帮助')}
              {button('incorrect', '不准确')}
            </>
          )}
          {applied && (has('useful') || has('incorrect')) && (
            <Typography.Text type="secondary">
              <CheckOutlined /> 已记录反馈
            </Typography.Text>
          )}
        </Space>
      </article>
    );
  }

  const content = (
    <>
      <div
        style={{
          borderRadius: 14,
          padding: 18,
          background: token.colorFillQuaternary,
          marginBottom: 18,
        }}
      >
        <Space wrap>
          <Badge
            status={
              state === 'failed' ? 'error' : active ? 'processing' : 'default'
            }
            text={states[state]}
          />
          <Typography.Text type="secondary">
            {status?.lastAt
              ? '最近整理 ' + date(status.lastAt)
              : '尚无整理记录'}
          </Typography.Text>
        </Space>
        <div style={{ display: 'flex', gap: 32, margin: '14px 0' }}>
          {[
            [status?.pending, '待确认'],
            [status?.applied, '已应用'],
            [status?.waiting, '排队中'],
          ].map(([value, name]) => (
            <div key={name}>
              <div style={{ fontSize: 24, fontWeight: 600 }}>
                {value ?? '—'}
              </div>
              <Typography.Text type="secondary">{name}</Typography.Text>
            </div>
          ))}
        </div>
        {status?.recent && status.recent.retryCount > 0 && (
          <Typography.Text type="secondary">
            最近一次任务已重试 {status.recent.retryCount} 次 ·{' '}
            {date(status.recent.updatedAt)}
          </Typography.Text>
        )}
        <p>
          只整理当前智能体的记忆。手动整理会话时，最多读取最近 12
          条用户消息。确认后才会改动记忆，可逐条撤销。
        </p>
        <Space wrap>
          {preview(false)}
          {sessionId && preview(true)}
        </Space>
      </div>
      {error && (
        <Alert
          type="error"
          showIcon
          message={error}
          action={
            <Button size="small" onClick={reload}>
              刷新
            </Button>
          }
        />
      )}
      {!error && state === 'failed' && (
        <Alert
          type="warning"
          showIcon
          message="上次整理未完成，可重新生成建议。"
          action={preview(false)}
        />
      )}
      {state === 'paused' && (
        <Alert
          type="info"
          message="后台整理已暂停，仍可查看和处理已有建议。"
          action={
            <Button size="small" onClick={reload}>
              检查状态
            </Button>
          }
        />
      )}
      {notice && active && <Alert type="info" message={notice} />}
      <Segmented
        block
        options={['全部记录', '待确认']}
        value={tab}
        onChange={(v) => setTab(String(v))}
        style={{ marginBlock: 16 }}
      />
      {!plans && !error && <Spin />}
      {entries?.length === 0 && !error && (
        <Empty
          description={
            review
              ? '本页没有待确认的建议'
              : '暂无记录，可手动发起整理或等待会话切换。'
          }
        >
          {review ? (
            <Button onClick={() => setTab('全部记录')}>查看全部记录</Button>
          ) : offset ? (
            <Button onClick={() => setOffset(0)}>回到最新记录</Button>
          ) : (
            <Button onClick={reload}>检查进度</Button>
          )}
        </Empty>
      )}
      {entries?.map((plan) => (
        <section key={plan.id} style={{ marginBottom: 24 }}>
          <Space wrap>
            {plan.mode === 'deep' && <Tag>深度整理</Tag>}
            <strong>{triggers[plan.trigger] ?? '记忆整理'}</strong>
            <Typography.Text type="secondary">
              {date(plan.createdAt)}
            </Typography.Text>
          </Space>
          <div
            style={{
              fontSize: 13,
              color: token.colorTextSecondary,
              marginTop: 4,
            }}
          >
            检查 {plan.scanned} 个章节 · 过滤 {plan.rejected} 条建议 ·{' '}
            {(plan.durationMs / 1000).toFixed(1)} 秒
          </div>
          {plan.sessionId && (
            <details
              style={{
                color: token.colorTextSecondary,
                overflowWrap: 'anywhere',
              }}
            >
              <summary style={{ cursor: 'pointer' }}>
                {plan.sessionId === sessionId ? '来自当前会话' : '查看来源会话'}
              </summary>
              {plan.sessionId}
            </details>
          )}
          {plan.changes.length ? (
            plan.changes.map((c) => card(plan, c))
          ) : (
            <p>本次无需修改。</p>
          )}
        </section>
      ))}
      <Space>
        {offset > 0 && (
          <Button onClick={() => setOffset(offset - 20)}>上一页</Button>
        )}
        {plans?.length === 20 && (
          <Button onClick={() => setOffset(offset + 20)}>更早记录</Button>
        )}
      </Space>
    </>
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
          <Badge dot={!!status?.pending} color={token.colorPrimary}>
            {icon}
          </Badge>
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
