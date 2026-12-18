import {
  BookOutlined,
  UpOutlined,
  DownOutlined,
  CheckSquareOutlined,
  CloseOutlined,
  EnterOutlined,
  HistoryOutlined,
  MessageOutlined,
  RightOutlined,
  SearchOutlined,
  StarFilled,
  TagOutlined,
  UserOutlined,
} from '@ant-design/icons';
import { history as router } from '@umijs/max';
import { Modal, Spin } from 'antd';
import * as React from 'react';
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { currentUser } from '@/services/ant-design-pro/api';
import {
  listSessions,
  listWorkspaceAgents,
  searchMemoryNotes,
  searchMessages,
} from '@/services/platform/api';
import { buildWorkspacePath, resolveDefaultAgent } from '@/utils/workspaceNavigation';
import type { SearchScope, SearchStart } from './index';
import {
  agentName,
  collectHits,
  excerpt,
  labels,
  type Filter,
  type Hit,
  type Kind,
} from './searchModel';
import { Highlight, SearchPreview } from './SearchPreview';
import './search.less';

const icons = {
  history: <HistoryOutlined />,
  important: <StarFilled />,
  library: <BookOutlined />,
  topic: <TagOutlined />,
  agent: <UserOutlined />,
  task: <CheckSquareOutlined />,
};
const kinds = Object.keys(labels) as Kind[];
const pageSize = 4;

type Source<T> = { key: string; value?: T; failed?: boolean };
// The key describes the entire request. Never render previous results between a
// query/scope change and its effect, even if the HTTP client ignores cancellation.
function useSource<T>(
  key: string,
  fetcher: (signal: AbortSignal) => Promise<T>,
  delay = 0,
) {
  const [state, setState] = useState<Source<T>>();
  const [retry, setRetry] = useState(0);
  const load = useRef(fetcher);
  useLayoutEffect(() => {
    load.current = fetcher;
  });
  useEffect(() => {
    if (!key) {
      setState(undefined);
      return;
    }
    const controller = new AbortController();
    const { signal } = controller;
    const timer = window.setTimeout(() => {
      load
        .current(signal)
        .then((value) => {
          if (!signal.aborted) setState({ key, value });
        })
        .catch(() => {
          if (!signal.aborted) setState({ key, failed: true });
        });
    }, delay);
    return () => {
      window.clearTimeout(timer);
      controller.abort();
    };
  }, [key, delay, retry]);
  const active = state?.key === key ? state : undefined;
  return {
    value: active?.value,
    loading: !!key && !active,
    failed: !!active?.failed,
    retry: () => {
      setState(undefined);
      setRetry((n) => n + 1);
    },
  };
}

type Props = { scope: SearchScope; initial: SearchStart; onClose: () => void };
export default function SearchPanel({ scope, initial, onClose }: Props) {
  const input = useRef<HTMLInputElement>(null);
  const preview = useRef<HTMLDivElement>(null);
  const [query, setQuery] = useState('');
  const [composing, setComposing] = useState(false);
  const [filter, setFilter] = useState<Filter>(initial);
  const [date, setDate] = useState('');
  const [selected, setSelected] = useState('');
  const [matchCount, setMatchCount] = useState(0);
  const [matchIndex, setMatchIndex] = useState(0);
  const [memoryAgent, setMemoryAgent] = useState(scope.agentId);
  const { workspaceId } = scope;
  const term = query.trim();
  const day = filter === 'history' ? date : '';
  const wantsHistory = ['all', 'history', 'topic'].includes(filter);
  const wantsNotes = ['all', 'important', 'library'].includes(filter);
  const sessions = useSource(workspaceId, (signal) =>
    listSessions(workspaceId, { signal, skipErrorHandler: true }),
  );
  const otherAgents = useSource(
    scope.agents?.length ? '' : workspaceId,
    (signal) =>
      listWorkspaceAgents(workspaceId, { signal, skipErrorHandler: true }),
  );
  const agents = scope.agents?.length ? scope.agents : otherAgents.value || [];
  const agentId =
    agents.find((a) => a.agentId === memoryAgent)?.agentId ||
    resolveDefaultAgent(agents);
  const user = useSource('user', (signal) =>
    currentUser({ signal, skipErrorHandler: true }),
  );
  const canReadNotes = user.value?.data.access === 'admin';
  const messages = useSource(
    !composing && wantsHistory && (term || day)
      ? JSON.stringify([workspaceId, term, day])
      : '',
    (signal) =>
      searchMessages(workspaceId, term, {
        limit: 50,
        fromDay: day || undefined,
        toDay: day || undefined,
        searchTopics: !day,
        signal,
      }),
    180,
  );
  const notes = useSource(
    !composing && canReadNotes && agentId && wantsNotes && term
      ? JSON.stringify([workspaceId, agentId, term])
      : '',
    (signal) => searchMemoryNotes(workspaceId, agentId!, term, signal),
    180,
  );
  const loading =
    messages.loading ||
    notes.loading ||
    sessions.loading ||
    otherAgents.loading ||
    user.loading;
  const sources = [
    ['会话列表', sessions],
    ['会话历史', messages],
    ['记忆图书馆', notes],
    ['智能体', otherAgents],
    ['账号信息', user],
  ] as const;
  const failures = sources.filter(([, source]) => source.failed);
  const hits = useMemo(
    () =>
      collectHits({
        scope,
        agents,
        agentId,
        sessions: sessions.value || [],
        notes: notes.value || [],
        history: messages.value,
        term,
        day,
      }),
    [
      scope,
      agents,
      agentId,
      sessions.value,
      notes.value,
      messages.value,
      term,
      day,
    ],
  );
  const available = kinds.filter((kind) => {
    if (kind === 'task') return !!scope.openTask;
    if (kind === 'library' || kind === 'important') return canReadNotes;
    return true;
  });
  const groups = available
    .filter((kind) => filter === 'all' || kind === filter)
    .map((kind) => {
      const matches = hits.filter(
        (h) =>
          h.kind === kind || (filter === 'library' && h.kind === 'important'),
      );
      return {
        kind,
        total: matches.length,
        items:
          filter !== 'all'
            ? matches
            : kind === 'history' && matches.some((h) => h.message)
              ? [
                  ...matches.filter((h) => !h.message).slice(0, 1),
                  ...matches.filter((h) => h.message),
                ].slice(0, pageSize)
              : matches.slice(0, pageSize),
      };
    })
    .filter((g) => g.total);
  const visible = groups.flatMap((g) => g.items);
  const active = visible.find((h) => h.id === selected) || visible[0];
  const activeIndex = visible.indexOf(active);
  const activeId = active ? 'pudding-result-' + activeIndex : undefined;
  const focus = () => input.current?.focus();
  function chooseFilter(next: Filter) {
    setFilter(next);
    setSelected('');
    focus();
    if (next !== 'history') setDate('');
  }
  function clear() {
    setQuery('');
    setDate('');
    setSelected('');
    focus();
  }
  function activate(hit: Hit) {
    if (hit.task) scope.openTask?.(hit.task);
    else if (hit.path) {
      if (scope.navigate) scope.navigate(hit.path);
      else router.push(hit.path);
    }
    onClose();
  }
  useEffect(() => {
    if (activeId)
      document.getElementById(activeId)?.scrollIntoView?.({ block: 'nearest' });
  }, [activeId, active?.id]);
  function showMatch(index: number) {
    const pane = preview.current;
    if (!pane) return;
    const marks = pane.querySelectorAll('mark');
    setMatchCount(marks.length);
    const next = marks.length ? (index + marks.length) % marks.length : 0;
    setMatchIndex(next);
    pane.querySelector('.pf-current')?.classList.remove('pf-current');
    const mark = marks[next];
    if (!mark) {
      pane.scrollTop = 0;
      return;
    }
    mark.classList.add('pf-current');
    const offset =
      mark.getBoundingClientRect().top - pane.getBoundingClientRect().top;
    pane.scrollTop = Math.max(
      0,
      pane.scrollTop + offset - pane.clientHeight / 3,
    );
  }
  useLayoutEffect(() => {
    showMatch(0);
  }, [active?.id, active?.detail, term]);
  const onKeyDown = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (e.nativeEvent.isComposing || composing || e.keyCode === 229) return;
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault();
      if (visible.length)
        setSelected(
          visible[
            (activeIndex + (e.key === 'ArrowDown' ? 1 : -1) + visible.length) %
              visible.length
          ].id,
        );
    } else if (e.key === 'Enter' && active) {
      e.preventDefault();
      activate(active);
    }
  };
  const emptyText =
    !term && !day
      ? '输入关键词，查找' +
        (filter === 'all' ? '会话、话题或记忆' : labels[filter]) +
        '。'
      : '没有找到匹配的内容，试试更短的关键词。';
  const memoryEmpty =
    !agentId && (filter === 'important' || filter === 'library');
  return (
    <Modal
      open
      title={null}
      aria-label="全局检索"
      closable={false}
      footer={null}
      onCancel={onClose}
      afterOpenChange={(open) => {
        if (open) focus();
      }}
      width={880}
      zIndex={2200}
      rootClassName="pudding-finder"
      styles={{ content: { padding: 0, overflow: 'hidden' } }}
    >
      <div
        className="pf-panel"
        onKeyDown={(e) => {
          if (e.key !== 'Tab') e.stopPropagation();
          if (e.key === 'Escape' && !e.nativeEvent.isComposing && !composing) {
            e.preventDefault();
            onClose();
          }
        }}
      >
        <div className="pf-query">
          <SearchOutlined />
          <input
            autoFocus
            autoComplete="off"
            spellCheck={false}
            maxLength={256}
            ref={input}
            id="pudding-global-query"
            role="combobox"
            aria-label="全局检索"
            aria-autocomplete="list"
            aria-expanded
            aria-controls="pudding-results"
            aria-activedescendant={activeId}
            placeholder="搜索会话、记忆、话题或智能体"
            value={query}
            onCompositionStart={() => setComposing(true)}
            onCompositionEnd={() => setComposing(false)}
            onChange={(e) => {
              setQuery(e.target.value);
              setSelected('');
            }}
            onKeyDown={onKeyDown}
          />
          {loading && <Spin size="small" />}
          {query && (
            <button
              type="button"
              title="清空搜索"
              aria-label="清空搜索"
              onClick={clear}
            >
              <CloseOutlined />
            </button>
          )}
          <button type="button" aria-label="关闭全局检索" onClick={onClose}>
            <kbd>Esc</kbd>
          </button>
        </div>
        <div className="pf-tabs" aria-label="搜索范围">
          {(['all', ...available] as Filter[]).map((k) => (
            <button
              key={k}
              type="button"
              aria-pressed={filter === k}
              onClick={() => chooseFilter(k)}
            >
              {k === 'all' ? '全部' : labels[k]}
            </button>
          ))}
        </div>
        <div className="pf-scope">
          <span>工作区 · {workspaceId}</span>
          {filter === 'history' && (
            <label>
              日期{' '}
              <input
                type="date"
                aria-label="会话日期"
                value={date}
                onChange={(e) => {
                  setDate(e.target.value);
                  setSelected('');
                }}
              />
            </label>
          )}
          {wantsNotes && canReadNotes && agents.length > 0 && (
            <label>
              记忆来自
              <select
                aria-label="检索哪个智能体的记忆"
                value={agentId || ''}
                onChange={(e) => {
                  setMemoryAgent(e.target.value);
                  setSelected('');
                  focus();
                }}
              >
                {agents.map((a) => (
                  <option key={a.agentId} value={a.agentId}>
                    {agentName(a)}
                  </option>
                ))}
              </select>
            </label>
          )}
        </div>
        {failures.length > 0 && (
          <div className="pf-warning" role="alert">
            {failures.map(([name]) => name).join('、')}暂时无法加载。
            <button
              type="button"
              onClick={() => failures.forEach(([, s]) => s.retry())}
            >
              重试
            </button>
          </div>
        )}
        <div className="pf-body">
          <div
            id="pudding-results"
            role="listbox"
            aria-label="搜索结果"
            className="pf-list"
          >
            {groups.map((group) => (
              <div
                key={group.kind}
                role="group"
                aria-label={labels[group.kind]}
              >
                <div className="pf-heading">
                  {!term && !day && group.kind === 'history'
                    ? '最近会话'
                    : labels[group.kind]}
                  <span>
                    {group.total}
                    {group.kind === 'history' && messages.value?.hasMore
                      ? '+'
                      : ''}
                  </span>
                  {group.total > group.items.length && (
                    <button
                      type="button"
                      onClick={() => chooseFilter(group.kind)}
                    >
                      展开结果 <RightOutlined />
                    </button>
                  )}
                </div>
                {group.items.map((hit) => (
                  <div
                    role="option"
                    key={hit.id}
                    id={'pudding-result-' + visible.indexOf(hit)}
                    aria-selected={hit === active}
                    className="pf-item"
                    onMouseMove={() => setSelected(hit.id)}
                    onMouseDown={(e) => e.preventDefault()}
                    onClick={() => activate(hit)}
                  >
                    <span className={'pf-icon pf-' + hit.kind}>
                      {hit.message ? <MessageOutlined /> : icons[hit.kind]}
                    </span>
                    <div>
                      <strong>
                        <Highlight
                          text={excerpt(hit.title, term, 54)}
                          term={term}
                        />
                      </strong>
                      {hit.meta && hit.meta !== hit.title && (
                        <small>{hit.meta}</small>
                      )}
                    </div>
                    {hit === active && <EnterOutlined />}
                  </div>
                ))}
              </div>
            ))}
            {!active && (
              <div className="pf-empty" role="status">
                {loading ? (
                  <>
                    <Spin size="small" />
                    正在查找…
                  </>
                ) : memoryEmpty ? (
                  <>
                    这个工作区暂无智能体。
                    <button
                      type="button"
                      onClick={() => router.push(buildWorkspacePath())}
                    >
                      管理工作区
                    </button>
                  </>
                ) : (
                  <>
                    {failures.length ? '部分内容未能加载。' : emptyText}
                    <button
                      type="button"
                      onClick={() => {
                        if (term || day) clear();
                        else chooseFilter('all');
                      }}
                    >
                      {term || day ? '清空搜索' : '查看最近会话'}
                    </button>
                  </>
                )}
              </div>
            )}
          </div>
          {active && (
            <aside className="pf-preview" aria-label="内容预览" key={active.id}>
              <div className="pf-caption">
                {icons[active.kind]} {labels[active.kind]}
                {matchCount > 1 && (
                  <div className="pf-matches">
                    <span aria-live="polite">
                      {matchIndex + 1} / {matchCount}
                    </span>
                    <button
                      type="button"
                      aria-label="上一处匹配"
                      onClick={() => showMatch(matchIndex - 1)}
                    >
                      <UpOutlined />
                    </button>
                    <button
                      type="button"
                      aria-label="下一处匹配"
                      onClick={() => showMatch(matchIndex + 1)}
                    >
                      <DownOutlined />
                    </button>
                  </div>
                )}
              </div>
              <div ref={preview} className="pf-preview-text">
                {!active.message && !active.excerptTitle && (
                  <h3>
                    <Highlight text={active.title} term={term} />
                  </h3>
                )}
                {active.meta && <small>{active.meta}</small>}
                {active.detail &&
                  (active.message ||
                    active.excerptTitle ||
                    active.detail !== active.title) && (
                    <SearchPreview text={active.detail} term={term} />
                  )}
              </div>
              <div className="pf-actions">
                {active.quote && scope.quote && (
                  <button
                    type="button"
                    onClick={() => {
                      scope.quote?.(active.quote!);
                      onClose();
                    }}
                  >
                    引用到输入框
                  </button>
                )}
                <button
                  type="button"
                  className="pf-primary"
                  onClick={() => activate(active)}
                >
                  {active.kind === 'library' || active.kind === 'important'
                    ? '打开原文'
                    : active.kind === 'task'
                      ? '查看任务'
                      : active.kind === 'agent'
                        ? '开始对话'
                        : '打开会话'}{' '}
                  <RightOutlined />
                </button>
              </div>
            </aside>
          )}
        </div>
        <div className="pf-foot">
          <span role="status">
            {loading
              ? '正在查找…'
              : visible.length
                ? '显示 ' + visible.length + ' 项'
                : ''}
          </span>
          <span>
            <kbd>↑</kbd> <kbd>↓</kbd> 选择
          </span>
          <span>
            <kbd>Enter</kbd> 打开
          </span>
          <span>
            <kbd>Esc</kbd> 关闭
          </span>
        </div>
      </div>
    </Modal>
  );
}
