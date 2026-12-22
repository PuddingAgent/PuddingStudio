import { errorContent } from '@/components/RecoveryMessage';
import {
  ClockCircleOutlined,
  DatabaseOutlined,
  HistoryOutlined,
  InfoCircleOutlined,
  OrderedListOutlined,
  SyncOutlined,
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
  Button,
  Drawer,
  Empty,
  Space,
  Spin,
  Tooltip,
  Typography,
  theme,
} from 'antd';
import {
  Changes,
  date,
  DreamRecords,
  mode,
  Result,
  results,
  type Plan,
  type Run,
} from './DreamRecords';
import './AutoDreamStatus.less';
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
type Props = {
  workspaceId: string;
  agentId: string;
  sessionId?: string | null;
  className?: string;
  inline?: boolean;
  toolbar?: React.ReactNode;
};

const states = {
  idle: '空闲',
  running: '整理中',
  queued: '等待空闲',
  paused: '已暂停',
  failed: '整理失败',
};
type Job = {
  jobId: string;
  status: string;
  createdAt: number;
  retryCount: number;
  configuration: boolean;
};
type Records = { runs: Run[]; queue: Job[] };
const options = { skipErrorHandler: true };
const explanation =
  '自动提取稳定偏好、项目决策和可复用结论。手动整理会检查重复和同源内容，自动写入符合条件的记忆，并保留原始记录。';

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
  toolbar,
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
  const [refreshing, setRefreshing] = useState(false);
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
  async function refresh() {
    setRefreshing(true);
    try {
      await reload();
    } finally {
      setRefreshing(false);
    }
  }
  function changePage(nextTab: string, nextOffset: number) {
    if (tab === nextTab && offset === nextOffset) return;
    setPlans(undefined);
    setRecords(undefined);
    setTab(nextTab);
    setOffset(nextOffset);
  }
  async function start(current: boolean) {
    setBusy(true);
    setNotice('');
    try {
      await request(base + '/preview', {
        ...options,
        method: 'POST',
        data: { sessionId: current ? sessionId : null },
      });
      setRecords(undefined);
      changePage('整理记录', 0);
      setNotice('已加入队列，后台会自动校验并写入符合条件的记忆。');
      if (tab === '整理记录' && !offset) await reload();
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
  const state = status?.state ?? 'idle';
  const stateText = error ? '连接异常' : status ? states[state] : '加载中';
  const label = 'AutoDream · 自动整理记忆 · ' + stateText;
  const icon = error ? (
    <ExclamationCircleOutlined style={{ color: token.colorError }} />
  ) : state === 'running' ? (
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
  const statusTag = (
    <span
      className="dream-result"
      data-state={error ? 'failed' : status?.state}
    >
      {stateText}
    </span>
  );
  const content = (
    <section className="dream-panel" aria-label="AutoDream 记忆成长">
      <div className="dream-head">
        <div className="dream-heading">
          {inline && (
            <h2>
              <MoonOutlined /> 记忆成长
            </h2>
          )}
          {statusTag}
          <Tooltip title={explanation}>
            <Button
              type="text"
              size="small"
              aria-label="了解记忆整理"
              icon={<InfoCircleOutlined />}
            />
          </Tooltip>
        </div>
        {toolbar}
      </div>
      {error && (
        <Alert
          type="error"
          message={errorContent(error)}
          action={<Button onClick={refresh}>重试</Button>}
        />
      )}
      <div className="dream-summary">
        <div className="dream-stats">
          <div>
            <span>
              <HistoryOutlined /> 累计整理
            </span>
            <strong>{status?.runCount ?? '—'}</strong> 次
          </div>
          <div>
            <span>
              <DatabaseOutlined /> 已写入
            </span>
            <strong>{status?.applied ?? '—'}</strong> 条
          </div>
          <div>
            <span>
              <OrderedListOutlined /> 排队中
            </span>
            <strong>{status?.waiting ?? '—'}</strong> 项
          </div>
        </div>
        {latest && (
          <div className="dream-latest">
            <span>最近一次 · {date(latest.startedAt)}</span>
            <div>
              {latest.state === 'failed' || latest.state === 'cancelled'
                ? mode(latest.mode) + ' · ' + results[latest.state]
                : latest.mode === 'catalog'
                ? '原文归档 ' +
                  latest.scanned +
                  ' 条 · 提取结论 ' +
                  latest.applied +
                  ' 条'
                : '扫描 ' +
                  latest.scanned +
                  ' 页 · 写入 ' +
                  latest.applied +
                  ' 条'}
            </div>
            {state === 'running' &&
              latest.state === 'running' &&
              latest.total > 0 && (
                <Progress
                  size="small"
                  percent={Math.min(
                    100,
                    Math.round((100 * latest.scanned) / latest.total),
                  )}
                />
              )}
          </div>
        )}
        <div className="dream-actions">
          {inline && (
            <Tooltip title="刷新记录">
              <Button
                icon={<ReloadOutlined />}
                aria-label="刷新记录"
                loading={refreshing}
                onClick={refresh}
              />
            </Tooltip>
          )}
          <Button
            type="primary"
            icon={<SyncOutlined spin={active} />}
            loading={busy}
            disabled={active || state === 'paused' || !status || !!error}
            onClick={() => start(false)}
          >
            整理已有记忆
          </Button>
          {sessionId && (
            <Button
              disabled={
                active || busy || state === 'paused' || !status || !!error
              }
              onClick={() => start(true)}
            >
              整理当前会话
            </Button>
          )}
        </div>
      </div>
      {(state === 'failed' || state === 'paused') && (
        <Alert
          type="warning"
          showIcon
          message={
            state === 'paused'
              ? '后台整理已暂停，恢复后可以继续整理。'
              : '最近的整理未完成，可在下方查看详情或重新整理。'
          }
          action={setup}
        />
      )}
      {notice && <div role="status">{notice}</div>}
      <div className="dream-tabs" role="group" aria-label="记忆记录">
        {['整理记录', '变更记录', '任务队列'].map((name) => (
          <button
            key={name}
            type="button"
            aria-pressed={tab === name}
            onClick={() => changePage(name, 0)}
          >
            {name}
          </button>
        ))}
      </div>
      {tab === '整理记录' && !!records?.runs.length && (
        <DreamRecords
          runs={records.runs}
          base={base}
          setup={setup}
          refresh={refresh}
          paged={offset > 0 || (status?.runCount ?? 0) > records.runs.length}
        />
      )}
      {tab === '变更记录' &&
        plans?.map((p) => (
          <details className="dream-plan" key={p.id}>
            <summary>
              <strong>{mode(p.mode)}</strong>
              <time>{date(p.createdAt)}</time>
              <span
                className={p.changes.length ? 'dream-count' : 'dream-muted'}
              >
                {p.changes.length ? p.changes.length + ' 项变更' : '无变更'}
              </span>
            </summary>
            <Changes plan={p} />
          </details>
        ))}
      {tab === '任务队列' &&
        records?.queue.map((job) => (
          <div className="dream-job" key={job.jobId}>
            <Result value={job.status} />
            <time>{date(job.createdAt)}</time>
            <span>
              {job.retryCount ? '重试 ' + job.retryCount + ' 次' : '未重试'}
            </span>
            <Typography.Text copyable={{ text: job.jobId }} title={job.jobId}>
              任务编号 {job.jobId.slice(0, 8)}…
            </Typography.Text>
            {job.configuration && (
              <div>智能体尚未配置可用的后台模型。{setup}</div>
            )}
          </div>
        ))}
      {count === undefined && !error && <Spin />}
      {count === 0 && (
        <Empty
          image={Empty.PRESENTED_IMAGE_SIMPLE}
          description={
            offset
              ? '已经没有更早的记录了。'
              : active
              ? '正在等待任务开始，记录将自动更新。'
              : tab === '任务队列'
              ? '还没有排过队的任务。'
              : tab === '变更记录'
              ? '还没有记忆变更，整理后可在这里查看写入结果。'
              : '还没有整理记录。可以整理已有记忆，或等待下次会话结束。'
          }
        >
          {!offset && <Button onClick={refresh}>刷新记录</Button>}
        </Empty>
      )}
      {(offset > 0 || count === 20) && (
        <Space>
          {offset > 0 && (
            <Button onClick={() => changePage(tab, offset - 20)}>上一页</Button>
          )}
          {count === 20 &&
            (tab !== '整理记录' ||
              offset + count < (status?.runCount ?? 0)) && (
              <Button onClick={() => changePage(tab, offset + 20)}>
                更早记录
              </Button>
            )}
        </Space>
      )}
    </section>
  );
  if (inline) return content;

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
              onClick={refresh}
              loading={refreshing}
            />
          </Space>
        }
      >
        {open && content}
      </Drawer>
    </>
  );
}
