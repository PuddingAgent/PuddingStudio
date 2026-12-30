import {
  BookOutlined,
  UpOutlined,
  DownOutlined,
  CheckSquareOutlined,
  CloseOutlined,
  EnterOutlined,
  FileOutlined,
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
import CommandPalette, {
  filterCommands,
  SEARCH_COMMANDS,
} from '@/pages/chat/components/CommandPalette';
import { findFiles, findTasks } from './workspaceSearch';
import { FilePreview } from './FilePreview';
import {
  listSessions,
  listWorkspaceAgents,
  searchMemoryNotes,
  searchMessages,
} from '@/services/platform/api';
import {
  buildWorkspacePath,
  resolveDefaultAgent,
} from '@/utils/workspaceNavigation';
import type { SearchScope, SearchStart } from './searchTypes';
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
  file: <FileOutlined />,
  history: <HistoryOutlined />,
  important: <StarFilled />,
  library: <BookOutlined />,
  topic: <TagOutlined />,
  agent: <UserOutlined />,
  task: <CheckSquareOutlined />,
};
const kinds = Object.keys(labels) as Kind[];
const pageSize = 4;

type Source<T> = { key: string; value?: T; failed?: boolean; denied?: boolean };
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
        .catch((error) => {
          const status = error?.response?.status;
          if (!signal.aborted)
            setState({
              key,
              failed: true,
              denied: status === 403 || status === 404,
            });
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
    denied: active?.denied,
    retry: () => {
      setState(undefined);
      setRetry((n) => n + 1);
    },
  };
}

type Props = {
  scope: SearchScope;
  initial: SearchStart;
  onClose: () => void;
};
export default function SearchPanel({ scope, initial, onClose }: Props) {
  const input = useRef<HTMLInputElement>(null);
  const preview = useRef<HTMLDivElement>(null);
  const [query, setQuery] = useState('');
  const [composing, setComposing] = useState(false);
  const quick = initial === 'quick' || initial === 'commands';
  const [commandsOpen, setCommandsOpen] = useState(initial === 'commands');
  const [filter, setFilter] = useState<Filter>(
    initial === 'history' ? 'history' : 'all',
  );
  const [date, setDate] = useState('');
  const [selected, setSelected] = useState('');
  const [matchCount, setMatchCount] = useState(0);
  const [matchIndex, setMatchIndex] = useState(0);
  const [memoryAgent, setMemoryAgent] = useState(scope.agentId);
  const { workspaceId, onPin } = scope;
  const [expanded, setExpanded] = useState(false);
  const term = query.trim();
  const day = filter === 'history' ? date : '';
  const commands = commandsOpen ? filterCommands(term, SEARCH_COMMANDS) : [];
  const wantsHistory =
    ['all', 'history', 'topic'].includes(filter) && (!commandsOpen || !!term);
  const wantsNotes = !quick && ['all', 'important', 'library'].includes(filter);
  const sessions = useSource(
    !quick || wantsHistory ? workspaceId : '',
    (signal) => listSessions(workspaceId, { signal, skipErrorHandler: true }),
  );
  const otherAgents = useSource(
    quick || scope.agents?.length ? '' : workspaceId,
    (signal) =>
      listWorkspaceAgents(workspaceId, { signal, skipErrorHandler: true }),
  );
  const agents = scope.agents?.length ? scope.agents : otherAgents.value || [];
  const agentId =
    agents.find((a) => a.agentId === memoryAgent)?.agentId ||
    resolveDefaultAgent(agents);
  const user = useSource(quick ? '' : 'user', (signal) =>
    currentUser({ signal, skipErrorHandler: true }),
  );
  const canReadNotes = user.value?.data.access === 'admin';
  const messages = useSource(
    workspaceId && !composing && wantsHistory && (term || day)
      ? JSON.stringify([workspaceId, term, day])
      : '',
    (signal) =>
      searchMessages(workspaceId, term, {
        limit: 50,
        fromDay: day || undefined,
        toDay: day || undefined,
        searchTopics: !quick && !day,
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
  const key =
    quick && workspaceId && term && !composing
      ? JSON.stringify([workspaceId, term])
      : '';
  const files = useSource(
    filter === 'all' || filter === 'file' ? key : '',
    (signal) => findFiles(workspaceId, term, signal),
    180,
  );
  const catalog = useSource(
    filter === 'all' || filter === 'task' ? key : '',
    (signal) => findTasks(workspaceId, term, signal),
    180,
  );
  const loading =
    files.loading ||
    catalog.loading ||
    messages.loading ||
    notes.loading ||
    sessions.loading ||
    otherAgents.loading ||
    user.loading;
  const sources = [
    ['工作区文件', files],
    ['任务', catalog],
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
        files: files.value?.items,
        catalog: quick && term ? (catalog.value?.items ?? []) : undefined,
        quick,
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
      files.value,
      catalog.value,
      quick,
    ],
  );
  const available = kinds.filter((kind) => {
    if (quick) return kind === 'file' || kind === 'history' || kind === 'task';
    if (kind === 'file') return false;
    if (kind === 'task') return !!scope.openTask;
    if (kind === 'library' || kind === 'important') return canReadNotes;
    return true;
  });
  const groups = (commandsOpen && !term ? [] : available)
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
  const ids = [...commands.map((c) => c.id), ...visible.map((h) => h.id)];
  const activeIndex = Math.max(0, ids.indexOf(selected));
  const command = commands[activeIndex];
  const active = visible[activeIndex - commands.length];
  const activeId = command
    ? 'pudding-command-' + activeIndex
    : active
      ? 'pudding-result-' + (activeIndex - commands.length)
      : undefined;
  const focus = () => input.current?.focus();
  useLayoutEffect(() => {
    input.current?.focus();
  }, []);
  function chooseFilter(next: Filter) {
    setExpanded(false);
    setCommandsOpen(false);
    setFilter(next);
    setSelected('');
    focus();
    if (next !== 'history') setDate('');
  }
  function runCommand(id: string) {
    const next = SEARCH_COMMANDS.find((c) => c.id === id);
    if (next) {
      clear();
      chooseFilter(next.id);
    }
  }
  function clear() {
    setExpanded(false);
    setQuery('');
    setDate('');
    setSelected('');
    focus();
  }
  function pin(hit: Hit) {
    if (!onPin) {
      setExpanded((value) => !value);
      return;
    }
    const { quote } = hit;
    onPin({
      search: hit.file
        ? { path: hit.file.path }
        : {
            content: (
              <div className="pudding-finder pf-panel pf-summary">
                <div className="pf-preview">
                  <small>
                    {[labels[hit.kind], hit.meta].filter(Boolean).join(' · ')}
                  </small>
                  {!hit.message && (
                    <h3>
                      <Highlight text={hit.title} term={term} />
                    </h3>
                  )}
                  {hit.detail && (
                    <SearchPreview text={hit.detail} term={term} />
                  )}
                </div>
              </div>
            ),
          },
      onQuote: quote && scope.quote ? () => scope.quote?.(quote) : undefined,
    });
    onClose();
  }
  function activate(hit: Hit) {
    if (hit.file || (hit.task && !scope.openTask)) {
      pin(hit);
      return;
    }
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
      setExpanded(false);
      if (ids.length)
        setSelected(
          ids[
            (activeIndex + (e.key === 'ArrowDown' ? 1 : -1) + ids.length) %
              ids.length
          ],
        );
    } else if (e.key === 'Enter' && command) {
      e.preventDefault();
      runCommand(command.id);
    } else if (e.key === 'Enter' && active) {
      e.preventDefault();
      activate(active);
    }
  };
  const emptyText =
    !term && !day
      ? '输入关键词，查找' +
        (filter === 'all'
          ? quick
            ? '文件、对话或任务'
            : '会话、话题或记忆'
          : labels[filter]) +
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
            autoComplete="off"
            spellCheck={false}
            maxLength={256}
            ref={input}
            id="pudding-global-query"
            role="combobox"
            aria-label={
              commandsOpen ? '命令面板' : quick ? '快速查找' : '全局检索'
            }
            aria-autocomplete="list"
            aria-expanded
            aria-controls="pudding-results"
            aria-activedescendant={activeId}
            placeholder={
              commandsOpen
                ? '搜索命令或工作区内容'
                : quick
                  ? filter === 'all'
                    ? '查找文件、对话或任务'
                    : '查找' + labels[filter]
                  : '搜索会话、记忆、话题或智能体'
            }
            value={query}
            onCompositionStart={() => setComposing(true)}
            onCompositionEnd={() => setComposing(false)}
            onChange={(e) => {
              setExpanded(false);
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
        <fieldset className="pf-tabs" aria-label="搜索范围">
          {(['all', ...available] as Filter[]).map((k) => (
            <button
              key={k}
              type="button"
              aria-pressed={!commandsOpen && filter === k}
              onClick={() => chooseFilter(k)}
            >
              {k === 'all' ? '全部' : labels[k]}
            </button>
          ))}
          {quick && (
            <button
              type="button"
              aria-pressed={commandsOpen}
              onClick={() => {
                chooseFilter('all');
                setCommandsOpen(true);
              }}
            >
              命令面板
            </button>
          )}
        </fieldset>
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
                  setExpanded(false);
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
        {quick && !workspaceId && (
          <div className="pf-warning" role="alert">
            请选择要查找的工作区。{' '}
            <button
              type="button"
              onClick={() => router.push(buildWorkspacePath())}
            >
              选择工作区
            </button>
          </div>
        )}
        {(files.value?.truncated ||
          catalog.value?.isComplete === false ||
          catalog.value?.nextCursor) && (
          <div className="pf-warning" role="status">
            仅显示部分结果，请输入更具体的关键词。
            <button type="button" onClick={focus}>
              修改关键词
            </button>
          </div>
        )}
        {failures.length > 0 && (
          <div className="pf-warning" role="alert">
            {failures.map(([name]) => name).join('、')}暂时无法加载。
            {failures.some(([, s]) => s.denied) && (
              <>
                请确认工作区和访问权限。
                <button
                  type="button"
                  onClick={() => router.push(buildWorkspacePath())}
                >
                  选择工作区
                </button>
              </>
            )}
            <button
              type="button"
              onClick={() => {
                for (const [, source] of failures) source.retry();
              }}
            >
              重试
            </button>
          </div>
        )}
        <div className="pf-body" data-expanded={expanded && !!active}>
          <div
            id="pudding-results"
            role="listbox"
            aria-label="搜索结果"
            className="pf-list"
          >
            {!!commands.length && (
              <CommandPalette
                visible
                filterText={term}
                inlineCommands={commands}
                selectedIdx={command ? activeIndex : -1}
                onSelectIndex={(idx) => setSelected(commands[idx].id)}
                onSelect={(c) => runCommand(c.id)}
                onClose={onClose}
              />
            )}
            {groups.map((group) => (
              <fieldset key={group.kind} aria-label={labels[group.kind]}>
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
                    tabIndex={-1}
                    key={hit.id}
                    id={'pudding-result-' + visible.indexOf(hit)}
                    aria-selected={hit === active}
                    className="pf-item"
                    onMouseMove={quick ? undefined : () => setSelected(hit.id)}
                    onMouseDown={(e) => e.preventDefault()}
                    onClick={() =>
                      quick ? setSelected(hit.id) : activate(hit)
                    }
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
                      {quick && hit.snippet && hit.snippet !== hit.title && (
                        <small>
                          <Highlight
                            text={excerpt(hit.snippet, term, 54)}
                            term={term}
                          />
                        </small>
                      )}
                      {hit.meta && hit.meta !== hit.title && (
                        <small>{hit.meta}</small>
                      )}
                    </div>
                    {hit === active && <EnterOutlined />}
                  </div>
                ))}
              </fieldset>
            ))}
            {!active && !command && (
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
                        else if (quick && filter === 'all')
                          setCommandsOpen(true);
                        else chooseFilter('all');
                      }}
                    >
                      {term || day
                        ? '清空搜索'
                        : quick && filter === 'all'
                          ? '打开命令面板'
                          : '查看最近会话'}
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
                {!active.file && matchCount > 1 && (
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
                {active.file ? (
                  <FilePreview
                    key={active.id}
                    workspaceId={workspaceId}
                    file={active.file}
                    term={term}
                  />
                ) : (
                  active.detail &&
                  (active.message ||
                    active.excerptTitle ||
                    active.detail !== active.title) && (
                    <SearchPreview text={active.detail} term={term} />
                  )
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
                    {quick ? '添加到对话' : '引用到输入框'}
                  </button>
                )}
                {(quick || (active.task && !scope.openTask)) && (
                  <button
                    type="button"
                    className="pf-primary"
                    onClick={() => pin(active)}
                  >
                    {onPin ? '并排打开' : expanded ? '返回列表' : '放大预览'}
                  </button>
                )}
                {!active.file && (!active.task || scope.openTask) && (
                  <button
                    type="button"
                    className={quick ? undefined : 'pf-primary'}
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
                )}
              </div>
            </aside>
          )}
        </div>
        <div className="pf-foot">
          <span role="status">
            {loading
              ? '正在查找…'
              : ids.length
                ? '显示 ' + ids.length + ' 项'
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
