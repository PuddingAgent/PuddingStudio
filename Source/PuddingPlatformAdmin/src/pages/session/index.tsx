import {
  CalendarOutlined,
  HistoryOutlined,
  MessageOutlined,
  ReloadOutlined,
  RightOutlined,
  SearchOutlined,
  TableOutlined,
} from '@ant-design/icons';
import { history, useLocation } from '@umijs/max';
import {
  Alert,
  Badge,
  Button,
  Empty,
  Input,
  Pagination,
  Segmented,
  Select,
  Spin,
  Tooltip,
  Typography,
} from 'antd';
import * as React from 'react';
import { useEffect, useMemo, useState } from 'react';
import { useSearchScope } from '@/components/GlobalSearch';
import {
  listSessions,
  listWorkspaceAgents,
  listWorkspaces,
  type SessionRecord,
  type WorkspaceAgentDto,
  type WorkspaceWithPermDto,
} from '@/services/platform/api';
import {
  buildChatPath,
  buildWorkspacePath,
  parseWorkspaceRouteContext,
  readRecentWorkspaceVisit,
  resolveDefaultWorkspace,
} from '@/utils/workspaceNavigation';
import './session.less';

const statuses = ['Active', 'Idle', 'Completed', 'Failed', 'Frozen'] as const;
const labels = ['活跃', '空闲', '已完成', '失败', '已冻结'];
const colors = [
  'processing',
  'default',
  'success',
  'error',
  'warning',
] as const;
const types = ['ServiceSession', 'TaskSession', 'AuditSession'] as const;
const pageSize = 20;
function statusIndex(s: SessionRecord) {
  return typeof s.status === 'number' ? s.status : statuses.indexOf(s.status);
}
function typeLabel(s: SessionRecord) {
  if (
    s.principalKind === 'channel' ||
    String(s.principalKind) === 'bound-channel'
  )
    return '渠道会话';
  const index =
    typeof s.sessionType === 'number'
      ? s.sessionType
      : types.indexOf(s.sessionType);
  return ['日常对话', '任务会话', '审计会话'][index] || '对话';
}
function owner(s: SessionRecord) {
  return (
    s.agentInstanceId ||
    (s.principalKind === 'agent' ? s.principalId : undefined)
  );
}
const dateTime = new Intl.DateTimeFormat('zh-CN', {
  year: 'numeric',
  month: '2-digit',
  day: '2-digit',
  hour: '2-digit',
  minute: '2-digit',
  hour12: false,
});
function time(value: string) {
  const d = new Date(value);
  return Number.isFinite(d.getTime()) ? dateTime.format(d) : '时间未知';
}

export default function SessionPage() {
  const { search } = useLocation();
  const route = parseWorkspaceRouteContext(search);
  const [workspaces, setWorkspaces] = useState<WorkspaceWithPermDto[]>();
  const [workspace, setWorkspace] = useState('');
  const [agents, setAgents] = useState<WorkspaceAgentDto[]>([]);
  const [sessions, setSessions] = useState<SessionRecord[]>();
  const [workspaceError, setWorkspaceError] = useState(false);
  const [failed, setFailed] = useState(false);
  const [retry, setRetry] = useState(0);
  const [query, setQuery] = useState('');
  const [agent, setAgent] = useState<string>();
  const [status, setStatus] = useState<number>();
  const [view, setView] = useState('list');
  const [page, setPage] = useState(1);
  const recent = useMemo(readRecentWorkspaceVisit, []);
  const refresh = () => setRetry((x) => x + 1);
  const reset = () => {
    setQuery('');
    setAgent(undefined);
    setStatus(undefined);
    setPage(1);
  };
  useEffect(() => {
    let active = true;
    setWorkspaceError(false);
    listWorkspaces({ skipErrorHandler: true })
      .then((ws) => {
        if (!active) return;
        setWorkspaces(ws);
        setWorkspace((previous) =>
          previous === '*'
            ? previous
            : resolveDefaultWorkspace(
                ws,
                previous || route.workspaceId || recent?.workspaceId,
              ) || '',
        );
      })
      .catch(() => {
        if (active) setWorkspaceError(true);
      });
    return () => {
      active = false;
    };
  }, [retry, route.workspaceId, recent]);
  useEffect(() => {
    if (!workspace) return;
    const controller = new AbortController();
    const options = { signal: controller.signal, skipErrorHandler: true };
    setFailed(false);
    setSessions(undefined);
    setAgents([]);
    listSessions(workspace === '*' ? undefined : workspace, options)
      .then((list) => {
        if (!options.signal.aborted)
          setSessions(
            [...list].sort(
              (a, b) => Date.parse(b.lastActiveAt) - Date.parse(a.lastActiveAt),
            ),
          );
      })
      .catch(() => {
        if (!options.signal.aborted) setFailed(true);
      });
    if (workspace !== '*')
      listWorkspaceAgents(workspace, options)
        .then((rows) => {
          if (!options.signal.aborted) setAgents(rows);
        })
        .catch(() => {
          /* Sessions remain usable with their recorded titles. */
        });
    return () => controller.abort();
  }, [workspace, retry]);
  const searchWorkspace =
    workspace === '*'
      ? resolveDefaultWorkspace(workspaces || [], recent?.workspaceId)
      : workspace;
  const openSearch = useSearchScope({
    workspaceId: searchWorkspace || '',
    agentId: agent,
    agents,
  });
  const names = new Map(
    agents.map((a) => [a.agentId, a.displayName || a.name]),
  );
  const workspaceNames = new Map(
    workspaces?.map((w) => [w.workspaceId, w.name]),
  );
  const term = query.trim().toLowerCase();
  const filtered = (sessions || []).filter(
    (s) =>
      (!agent || owner(s) === agent) &&
      (status === undefined || statusIndex(s) === status) &&
      (!term ||
        [s.title, s.sessionId, s.channelId, names.get(owner(s) || '')].some(
          (t) => t?.toLowerCase().includes(term),
        )),
  );
  const currentPage = Math.min(
    page,
    Math.max(1, Math.ceil(filtered.length / pageSize)),
  );
  const visible = filtered.slice(
    (currentPage - 1) * pageSize,
    currentPage * pageSize,
  );
  const open = (s: SessionRecord) =>
    history.push(
      buildChatPath({
        workspaceId: s.workspaceId,
        agentId: owner(s),
        sessionId: s.sessionId,
      }),
    );
  const chooseWorkspace = (next: string) => {
    reset();
    setWorkspace(next);
  };
  const hasFilter = !!term || !!agent || status !== undefined;
  return (
    <section className="session-browser" aria-label="会话记录">
      <header>
        <div>
          <h1>会话记录</h1>
          {sessions && <span>{filtered.length} 个会话</span>}
        </div>
        <Button
          icon={<SearchOutlined />}
          onClick={() => openSearch('history')}
          disabled={!searchWorkspace}
        >
          搜索消息正文 <kbd>Ctrl K</kbd>
        </Button>
      </header>
      {workspaceError ? (
        <Alert
          type="error"
          showIcon
          message="暂时无法读取工作区，请检查连接。"
          action={<Button onClick={refresh}>重试</Button>}
        />
      ) : !workspaces ? (
        <Spin />
      ) : !workspaces.length ? (
        <Empty description="还没有可用的工作区。">
          <Button onClick={() => history.push(buildWorkspacePath())}>
            管理工作区
          </Button>
        </Empty>
      ) : (
        <>
          <div className="sb-tools">
            <Input
              placeholder="筛选标题、智能体或会话编号"
              aria-label="筛选会话"
              value={query}
              allowClear
              prefix={<SearchOutlined />}
              onChange={(e) => {
                setQuery(e.target.value);
                setPage(1);
              }}
            />
            <Select
              aria-label="工作区"
              showSearch
              optionFilterProp="label"
              value={workspace}
              onChange={chooseWorkspace}
              options={[
                { value: '*', label: '全部工作区' },
                ...workspaces.map((w) => ({
                  value: w.workspaceId,
                  label: w.name || w.workspaceId,
                })),
              ]}
            />
            {workspace !== '*' && (
              <Select
                aria-label="智能体"
                placeholder="全部智能体"
                value={agent}
                allowClear
                showSearch
                optionFilterProp="label"
                onChange={(v) => {
                  setAgent(v);
                  setPage(1);
                }}
                options={agents.map((a) => ({
                  value: a.agentId,
                  label: a.displayName || a.name,
                }))}
              />
            )}
            <Select
              aria-label="状态"
              placeholder="全部状态"
              value={status}
              allowClear
              onChange={(v) => {
                setStatus(v);
                setPage(1);
              }}
              options={labels.map((label, value) => ({ label, value }))}
            />
            <div className="sb-switch">
              <Segmented
                value={view}
                onChange={setView}
                options={[
                  { value: 'list', label: '列表', icon: <TableOutlined /> },
                  { value: 'time', label: '时间线', icon: <HistoryOutlined /> },
                ]}
              />
              <Tooltip title="刷新会话">
                <Button
                  aria-label="刷新会话"
                  icon={<ReloadOutlined />}
                  onClick={refresh}
                />
              </Tooltip>
            </div>
          </div>
          {failed ? (
            <Alert
              type="error"
              showIcon
              message="会话加载失败，请检查连接或切换工作区。"
              action={<Button onClick={refresh}>重试</Button>}
            />
          ) : !sessions ? (
            <div className="sb-blank">
              <Spin />
            </div>
          ) : !visible.length ? (
            <Empty
              className="sb-blank"
              description={
                hasFilter
                  ? '没有符合这些条件的会话。'
                  : '当前工作区还没有会话。'
              }
            >
              {hasFilter ? (
                <Button onClick={reset}>清除筛选</Button>
              ) : (
                <Button
                  type="primary"
                  onClick={() =>
                    history.push(
                      buildChatPath({ workspaceId: searchWorkspace }),
                    )
                  }
                >
                  开始对话
                </Button>
              )}
            </Empty>
          ) : (
            <>
              <div
                className={
                  'sb-records ' + (view === 'time' ? 'sb-timeline' : '')
                }
              >
                {view === 'list' && (
                  <div className="sb-grid sb-heading">
                    <span>会话</span>
                    <span>智能体</span>
                    <span>状态</span>
                    <span>最近活跃</span>
                  </div>
                )}
                {visible.map((s, i) => {
                  const title = s.title?.trim() || typeLabel(s);
                  const name = names.get(owner(s) || '');
                  const timeText = time(s.lastActiveAt);
                  const day = timeText.split(' ')[0];
                  const index = statusIndex(s);
                  const meta = [
                    workspace === '*' ? workspaceNames.get(s.workspaceId) : '',
                    typeLabel(s) !== title ? typeLabel(s) : '',
                    s.channelId !== 'admin-chat' ? s.channelId : '',
                  ]
                    .filter(Boolean)
                    .join(' · ');
                  return (
                    <React.Fragment key={s.workspaceId + ':' + s.sessionId}>
                      {view === 'time' &&
                        (i === 0 ||
                          time(visible[i - 1].lastActiveAt).split(' ')[0] !==
                            day) && (
                          <h2>
                            <CalendarOutlined /> {day}
                          </h2>
                        )}
                      <div className="sb-grid sb-row">
                        <div className="sb-name">
                          <MessageOutlined />
                          <div>
                            <button
                              type="button"
                              onClick={() => open(s)}
                              title={title}
                            >
                              {title}
                            </button>
                            <small>{meta}</small>
                          </div>
                        </div>
                        <span className="sb-agent" title={name}>
                          {name || '—'}
                        </span>
                        <Badge
                          status={colors[index] || 'default'}
                          text={labels[index] || '未知'}
                        />
                        <time
                          dateTime={s.lastActiveAt}
                          title={'创建于 ' + time(s.createdAt)}
                        >
                          {view === 'time'
                            ? timeText.split(' ')[1] || timeText
                            : timeText}
                        </time>
                        <div className="sb-actions">
                          <Typography.Text
                            copyable={{
                              text: s.sessionId,
                              tooltips: ['复制会话编号', '已复制'],
                            }}
                          />
                          <Button
                            size="small"
                            type="text"
                            aria-label={'打开会话 ' + title}
                            icon={<RightOutlined />}
                            onClick={() => open(s)}
                          />
                        </div>
                      </div>
                    </React.Fragment>
                  );
                })}
              </div>
              <Pagination
                align="end"
                size="small"
                pageSize={pageSize}
                current={currentPage}
                onChange={setPage}
                total={filtered.length}
                showSizeChanger={false}
                hideOnSinglePage
              />
            </>
          )}
        </>
      )}
    </section>
  );
}
