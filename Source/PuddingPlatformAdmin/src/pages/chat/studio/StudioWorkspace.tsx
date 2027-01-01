import {
  ApartmentOutlined,
  CheckCircleOutlined,
  CloseOutlined,
  CodeOutlined,
  DownOutlined,
  EditOutlined,
  ExclamationCircleOutlined,
  FileTextOutlined,
  FolderOpenOutlined,
  GithubOutlined,
  LoadingOutlined,
  MessageOutlined,
  OrderedListOutlined,
  PushpinFilled,
  QuestionCircleOutlined,
  SearchOutlined,
} from '@ant-design/icons';
import { Dropdown, Input, Popover } from 'antd';
import { GitHubContext } from '@/components/github/GitHubNavigation';
import { formatTaskDisplayKey } from '@/components/tasks/taskNumber';
import { itemName } from '@/components/github/githubApi';
import React, { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { ProfileAvatar } from '../components/ProfileAvatar';
import { SidePanelResizer } from '../components/SidePanelResizer';
import { anchorText, baseName } from '../references/resourceRef';
import { getAgentName } from '../utils/chatStateUtils';
import { FileDrawer } from './FileDrawer';
import { ResourceView, SidePreview } from './ResourceView';
import { type Studio, TaskDetailContent, useStudio } from './StudioContext';
import {
  canPreview,
  estimateTabWidth,
  movePage,
  pinPage,
  type Tab,
  visibleKeys,
} from './tabModel';
import { progress } from './taskProgress';
import { useStudioPanels } from './useStudioPanels';
import './workspace.less';

// One deferred workbench chunk. The detail view never imports its host.
export const taskTools = {
  StudioSubtasks: React.lazy(async () => ({
    default: (await import('../../workspace-tasks')).StudioSubtasks,
  })),
  TaskChecklist: React.lazy(async () => ({
    default: (await import('../../workspace-tasks')).TaskChecklist,
  })),
  TaskConversion: React.lazy(async () => ({
    default: (await import('../../workspace-tasks')).TaskConversion,
  })),
  TaskConflictDetails: React.lazy(async () => ({
    default: (await import('../../workspace-tasks')).TaskConflictDetails,
  })),
};

const WorkspaceTasksPanel =
  process.env.NODE_ENV === 'test'
    ? (require('../../workspace-tasks')
        .WorkspaceTasksPanel as typeof import('../../workspace-tasks').WorkspaceTasksPanel)
    : React.lazy(async () => ({
        default: (await import('../../workspace-tasks')).WorkspaceTasksPanel,
      }));

const TaskEditor = process.env.NODE_ENV === 'test'
  ? (require('./EditTask') as typeof import('./EditTask')).EditTask
  : React.lazy(async () => ({ default: (await import('./EditTask')).EditTask }));

// Keep each editor mounted across navigation to preserve undo history, cursor and uploads.
export function TaskEditorTabs() {
  const studio = useStudio()!;
  if (studio.readOnly) return null;
  return <>{studio.tabs.deck.items.map(({ page, key }) =>
    page.kind === 'task-editor' && page.workspaceId === studio.workspaceId && (
      <div className="ps-editor" key={key} hidden={key !== studio.tabs.current.key}>
        <React.Suspense fallback="正在打开任务编辑器…">
          <TaskEditor studio={studio} tabKey={key} page={page} />
        </React.Suspense>
      </div>
    ),
  )}</>;
}

export function TaskContent() {
  const studio = useStudio()!;
  if (studio.tabs.current.page.kind !== 'tasks') return <TaskDetailContent />;
  return (
    <React.Suspense fallback="正在加载任务…">
      <WorkspaceTasksPanel
        embedded
        workspaceId={studio.workspaceId}
        studio={studio}
      />
    </React.Suspense>
  );
}

const GitDiffTabView = React.lazy(() =>
  process.env.NODE_ENV === 'test'
    ? Promise.resolve(require('@/components/git/GitDiffTabView') as typeof import('@/components/git/GitDiffTabView'))
    : import('@/components/git/GitDiffTabView'),
);

const GitHubItemTabView = React.lazy(() =>
  process.env.NODE_ENV === 'test'
    ? Promise.resolve(require('@/components/github/GitHubItemTabView') as typeof import('@/components/github/GitHubItemTabView'))
    : import('@/components/github/GitHubItemTabView'),
);

const Editor = React.lazy(async () => ({
  default: (await import('@/components/pipeline/WorkflowStudioView'))
    .WorkflowStudioView,
}));

const MobileBottomNav =
  process.env.NODE_ENV === 'test'
    ? null
    : React.lazy(() => import('./MobileBottomNav'));

function describe(tab: Tab, studio: Studio) {
  const { page, key } = tab;
  let label = '',
    status = '',
    tone = '',
    unread = 0,
    draft = false;
  let icon: React.ReactNode;
  switch (page.kind) {
    case 'chat': {
      const agent = studio.agents.find((a) => a.agentId === page.agentId);
      const state = agent && studio.agentStatuses?.[agent.agentId];
      label = page.session
        ? page.title || '历史会话'
        : agent
          ? getAgentName(agent)
          : page.title || '对话';
      icon =
        page.session || !agent ? (
          <MessageOutlined />
        ) : (
          <ProfileAvatar agent={agent} size={21} />
        );
      unread =
        studio.unreadCounts?.[page.session || agent?.mainSessionId || ''] || 0;
      draft = studio.chatDrafts[key];
      if (!page.session && agent) {
        tone = state?.status || '';
        if (
          studio.workingAgentIds?.includes(agent.agentId) &&
          !['waiting', 'failed'].includes(tone)
        )
          tone = 'running';
        status =
          (
            {
              running: '工作中',
              failed: '出现异常',
              waiting: '等待处理',
              offline: '离线',
            } as Record<string, string>
          )[tone] || '';
      }
      break;
    }
    case 'task-editor': {
      const title = tab.editor?.title ?? page.task?.title ?? page.prefill?.title;
      const prefix = page.mode === 'edit' ? ('编辑 ' + (formatTaskDisplayKey(page.task) || '任务')) : '新建任务';
      label = title?.trim() ? prefix + ' · ' + title.trim().slice(0, 24) : prefix;
      draft = !!tab.editor?.dirty;
      icon = <EditOutlined />;
      break;
    }
    case 'tasks':
      label = '任务管理';
      icon = <OrderedListOutlined />;
      break;
    case 'workflows':
      label = '工作流编排器';
      icon = <ApartmentOutlined />;
      break;
    case 'github-item':
      label = `${itemName(page.type)} #${page.number} ${page.title || ''}`.trim();
      status = page.preview ? `${page.repository} · 预览` : page.repository;
      icon = <GithubOutlined />;
      break;
    case 'git-diff': {
      label = baseName(page.path);
      const source = {
        'working-tree':'全部改动', staged:'已暂存',unstaged:'未暂存',untracked:'未跟踪',
        commit:'提交',range:'分支对比',delivery:'交付快照',
      }[page.mode];
      status = [source, page.worktreeLabel, page.headCommit?.slice(0,8), page.path, page.preview && '预览'].filter(Boolean).join(' · ');
      icon = page.fileStatus ? <strong className="git-status" data-status={page.fileStatus}>{page.fileStatus}</strong> : <CodeOutlined />;
      break;
    }
    case 'resource': {
      const anchor = anchorText(page.ref?.anchor);
      label = baseName(page.path) + (anchor ? ' ' + anchor : '');
      icon = page.ref?.anchor?.startLine ? (
        <CodeOutlined />
      ) : (
        <FileTextOutlined />
      );
      break;
    }
    case 'detail': {
      const id = page.task?.taskId || page.taskId;
      const task = studio.tasks.find((t) => t.taskId === id) || page.task;
      const run = studio.snapshots.find((r) =>
        page.runId ? r.runId === page.runId : !!id && r.taskId === id,
      );
      const info = progress(task, run);
      tone = info.tone;
      status = info.label;
      label = task?.title || page.title || '任务详情';
      draft =
        !!(id && studio.postDrafts[id]) ||
        (!!run &&
          Object.entries(studio.drafts).some(
            ([k, v]) =>
              v.trim() && k.startsWith('[' + JSON.stringify(run.runId) + ','),
          ));
      icon =
        tone === 'running' ? (
          <LoadingOutlined />
        ) : tone === 'waiting' ? (
          <QuestionCircleOutlined />
        ) : tone === 'failed' ? (
          <ExclamationCircleOutlined />
        ) : tone === 'done' && status === '已完成' ? (
          <CheckCircleOutlined />
        ) : (
          <FileTextOutlined />
        );
    }
  }
  const hint = [
    label,
    status,
    unread && unread + ' 条未读',
    draft && '有草稿',
    tab.pinned && '已固定',
  ]
    .filter(Boolean)
    .join(' · ');
  const width = estimateTabWidth(label, Boolean(draft || unread));
  const content = (
    <>
      <span className="ps-tab-icon" data-tone={tone}>
        {icon}
        {page.kind === 'chat' &&
          ['running', 'waiting', 'failed'].includes(tone) && <i />}
        {!!unread && <b>{unread > 99 ? '99+' : unread}</b>}
      </span>
      <span className="ps-tab-name">{canPreview(page) && page.preview ? <em>{label}</em> : label}</span>
      {draft && (page.kind === 'task-editor' ? <i className="ps-draft-dot" aria-label="未保存" /> : <EditOutlined />)}
      {tab.pinned && <PushpinFilled />}
    </>
  );
  return { tab, content, hint, tone, width, status };
}

function TabBar({ studio }: { studio: Studio }) {
  const { deck, setDeck, current, activate, closeTabs } = studio.tabs;
  const strip = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(0);
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState('');
  const drag = useRef('');
  useLayoutEffect(() => {
    const el = strip.current!;
    const measure = () => setWidth(el.clientWidth);
    measure();
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(measure);
    observer.observe(el);
    return () => observer.disconnect();
  }, []);
  const items = deck.items.map((t) => describe(t, studio));
  const widths = items.map((i) => i.width);
  const available = width - 16;
  let visible = visibleKeys(deck, widths, available - 38);
  if (visible.size < items.length)
    visible = visibleKeys(deck, widths, available - 78);
  const hidden = items.filter((i) => !visible.has(i.tab.key));
  const shown = items.filter((i) => visible.has(i.tab.key));
  const waiting = hidden.filter((i) => i.tone === 'waiting').length;
  const matches = (item: (typeof items)[number]) =>
    item.hint.toLowerCase().includes(query.toLowerCase().trim());
  const sections: [string, typeof items][] = [
    ['未显示', hidden.filter(matches)],
    ['已显示', shown.filter(matches)],
    ['最近关闭', deck.closed.map((t) => describe(t, studio)).filter(matches)],
  ];
  const pick = (tab: Tab) => {
    setOpen(false);
    activate(tab.page);
  };
  const first = sections.flatMap(([, group]) => group)[0];
  const menu = (
    <div className="ps-tab-menu">
      <Input
        autoFocus
        prefix={<SearchOutlined />}
        placeholder="搜索标签和最近关闭"
        allowClear
        value={query}
        onChange={(e) => setQuery(e.target.value)}
        onPressEnter={() => first && pick(first.tab)}
      />
      <div>
        {sections.map(
          ([name, group]) =>
            group.length > 0 && (
              <React.Fragment key={name}>
                <small>
                  {name} · {group.length}
                </small>
                {group.map((i) => (
                  <button
                    key={i.tab.key}
                    title={i.hint}
                    type="button"
                    onClick={() => pick(i.tab)}
                    aria-current={current.key === i.tab.key}
                  >
                    {i.content}
                    <small>{i.status}</small>
                  </button>
                ))}
              </React.Fragment>
            ),
        )}
        {!first && (
          <button type="button" onClick={() => setQuery('')}>
            没有匹配的标签，清空搜索
          </button>
        )}
      </div>
    </div>
  );
  return (
    <div
      className="ps-strip"
      ref={strip}
      data-task-drafts={deck.closed.some(t => t.page.kind === 'task-editor') || deck.items.some(t => t.editor?.dirty)}
    >
      <div role="tablist" aria-label="工作标签">
        {shown.map(({ tab, content, hint, width: tabWidth }) => {
          const active = current.key === tab.key;
          const others = deck.items
            .filter((t) => !t.pinned && t.key !== tab.key)
            .map((t) => t.key);
          const closeable = !tab.pinned && items.length > 1;
          const close = () => closeTabs([tab.key]);
          return (
            <Dropdown
              key={tab.key}
              trigger={['contextMenu']}
              menu={{
                items: [
                  {
                    key: 'pin',
                    label: tab.pinned ? '取消固定' : '固定标签',
                    onClick: () => setDeck((d) => pinPage(d, tab.key)),
                  },
                  {
                    key: 'close',
                    label: '关闭标签',
                    disabled: !closeable,
                    onClick: close,
                  },
                  {
                    key: 'others',
                    label: '关闭其他标签',
                    disabled: !others.length,
                    onClick: () => closeTabs(others),
                  },
                  {
                    key: 'restore',
                    label: '重新打开关闭的标签',
                    disabled: !deck.closed.length,
                    onClick: () => pick(deck.closed[0]),
                  },
                ],
              }}
            >
              <div
                className="ps-tab"
                style={{ width: tabWidth }}
                data-active={active}
                draggable
                onDragStart={(e) => {
                  drag.current = tab.key;
                  e.dataTransfer.setData('text/plain', tab.key);
                }}
                onDragEnd={() => {
                  drag.current = '';
                }}
                onDragOver={(e) => {
                  if (drag.current) e.preventDefault();
                }}
                onDrop={(e) => {
                  e.preventDefault();
                  const from = drag.current;
                  setDeck((d) => movePage(d, from, tab.key));
                }}
                onMouseDown={(e) => {
                  if (e.button === 1) e.preventDefault();
                }}
                onAuxClick={(e) => {
                  if (e.button === 1 && closeable) close();
                }}
              >
                <button
                  type="button"
                  role="tab"
                  title={hint}
                  aria-label={hint}
                  aria-selected={active}
                  tabIndex={active ? 0 : -1}
                  onClick={() => pick(tab)}
                  onDoubleClick={() => {
                    if (canPreview(tab.page) && tab.page.preview)
                      activate({...tab.page, preview:false});
                  }}
                  onKeyDown={(e) => {
                    const i = deck.items.indexOf(tab),
                      n = items.length;
                    const next = (
                      {
                        ArrowRight: (i + 1) % n,
                        ArrowLeft: (i + n - 1) % n,
                        Home: 0,
                        End: n - 1,
                      } as Record<string, number>
                    )[e.key];
                    if (next !== undefined || e.key === 'Delete') {
                      e.preventDefault();
                      if (next !== undefined) pick(deck.items[next]);
                      else close();
                      requestAnimationFrame(() =>
                        strip.current
                          ?.querySelector<HTMLButtonElement>(
                            '[aria-selected=true]',
                          )
                          ?.focus(),
                      );
                    }
                  }}
                >
                  {content}
                </button>
                {closeable && (
                  <button
                    type="button"
                    className="ps-tab-close"
                    aria-label={'关闭 ' + hint}
                    onClick={close}
                  >
                    <CloseOutlined />
                  </button>
                )}
              </div>
            </Dropdown>
          );
        })}
      </div>
      <Popover
        trigger="click"
        open={open}
        destroyOnHidden
        onOpenChange={(v) => {
          setOpen(v);
          setQuery('');
        }}
        placement="bottomRight"
        content={menu}
      >
        <button
          className="ps-more"
          type="button"
          aria-expanded={open}
          aria-label={
            '全部标签，隐藏 ' +
            hidden.length +
            ' 项，' +
            waiting +
            ' 项等待处理'
          }
          title="全部标签和最近关闭"
        >
          {!!waiting && <i />}
          {hidden.length > 0 ? '+' + hidden.length : ''}
          <DownOutlined />
        </button>
      </Popover>
    </div>
  );
}
export const TASKS_SIDEBAR_AUTOCOLLAPSE_BREAKPOINT = 1440;
export const TASKS_NARROW_SIDEBAR_PREF_KEY = 'pudding.studio.tasksNarrowSidebar';

function readTasksSidebarPref(): 'open' | 'collapsed' | undefined {
  try {
    const value = sessionStorage.getItem(TASKS_NARROW_SIDEBAR_PREF_KEY);
    return value === 'open' || value === 'collapsed' ? value : undefined;
  } catch {
    return undefined;
  }
}

function writeTasksSidebarPref(value: 'open' | 'collapsed') {
  try {
    sessionStorage.setItem(TASKS_NARROW_SIDEBAR_PREF_KEY, value);
  } catch {
    // 隐私模式或存储受限时忽略持久化。
  }
}

export function StudioWorkspace({
  children,
  className = '',
  sidebar,
  sidebarOpen,
  onToggleSidebar,
}: {
  children: React.ReactNode;
  className?: string;
  sidebar?: React.ReactNode;
  sidebarOpen?: boolean;
  onToggleSidebar?: () => void;
}) {
  const studio = useStudio()!;
  const { current, deck } = studio.tabs;
  const page = current.page;
  const kind = page.kind;
  const side = studio.side;
  const panels = useStudioPanels(
    sidebarOpen,
    studio.filesOpen,
    !!side,
    !!studio.workspaceId,
  );
  const { container, narrow, overlay } = panels;
  const prevKindRef = useRef<Tab['page']['kind'] | null>(null);
  const prevSidebarOpenRef = useRef<boolean | undefined>(sidebarOpen);
  const autoCollapsedRef = useRef(false);
  const pendingAutoActionRef = useRef<'collapse' | 'expand' | null>(null);

  useEffect(() => {
    const prevKind = prevKindRef.current;
    const prevSidebarOpen = prevSidebarOpenRef.current;
    prevKindRef.current = kind;
    prevSidebarOpenRef.current = sidebarOpen;

    if (
      pendingAutoActionRef.current === 'collapse' &&
      prevSidebarOpen === true &&
      sidebarOpen === false
    ) {
      pendingAutoActionRef.current = null;
      return;
    }
    if (
      pendingAutoActionRef.current === 'expand' &&
      prevSidebarOpen === false &&
      sidebarOpen === true
    ) {
      pendingAutoActionRef.current = null;
      return;
    }

    const wasTask = prevKind === 'tasks' || prevKind === 'task-editor';
    const isTask = kind === 'tasks' || kind === 'task-editor';
    if (
      wasTask && isTask &&
      prevSidebarOpen !== undefined &&
      sidebarOpen !== undefined &&
      prevSidebarOpen !== sidebarOpen
    ) {
      autoCollapsedRef.current = false;
      writeTasksSidebarPref(sidebarOpen ? 'open' : 'collapsed');
      return;
    }

    const toggleSidebar = (target: 'collapse' | 'expand'): boolean => {
      if (onToggleSidebar) {
        onToggleSidebar();
        return true;
      }
      const label = target === 'collapse' ? '收起侧栏' : '展开侧栏';
      const btn = container.current?.querySelector<HTMLButtonElement>(
        `.ps-sidebar .ps-brand button[aria-label="${label}"]`,
      );
      if (btn) {
        btn.click();
        return true;
      }
      return false;
    };

    const viewportWidth =
      container.current?.getBoundingClientRect().width ||
      container.current?.clientWidth ||
      window.innerWidth;

    if (
      !wasTask && isTask &&
      sidebarOpen === true &&
      viewportWidth < TASKS_SIDEBAR_AUTOCOLLAPSE_BREAKPOINT &&
      readTasksSidebarPref() !== 'open'
    ) {
      if (toggleSidebar('collapse')) {
        pendingAutoActionRef.current = 'collapse';
        autoCollapsedRef.current = true;
      }
      return;
    }

    if (
      wasTask && !isTask &&
      autoCollapsedRef.current
    ) {
      autoCollapsedRef.current = false;
      if (sidebarOpen === false && toggleSidebar('expand')) {
        pendingAutoActionRef.current = 'expand';
      }
    }
  }, [kind, sidebarOpen, onToggleSidebar, container]);

  // 窄屏降级为单视图：副栏覆盖对话，对话仍保持挂载，返回后草稿和滚动位置原样保留。
  const covered = narrow && !!side;
  return (
    <GitHubContext.Provider value={{studio, overlay}}>
    <div
      ref={container}
      className={`${className} ps-studio`}
      data-sidebar={sidebarOpen}
      style={
        {
          '--ps-rail': panels.sidebar ? `${panels.sidebar.width}px` : undefined,
          '--ps-files-width': panels.files
            ? `${panels.files.width}px`
            : undefined,
        } as React.CSSProperties
      }
    >
      {sidebar}
      <div className="ps-pages">
        {panels.sidebar && (
          <SidePanelResizer
            {...panels.sidebar}
            side="left"
            label="调整智能体和会话栏宽度"
            className="ps-resizer ps-resizer-sidebar"
          />
        )}
        <TabBar studio={studio} />
        <div className="ps-body">
          <div
            className="ps-pane"
            role="tabpanel"
            data-split={!!side && !narrow}
          >
            <div
              className="ps-chat"
              hidden={kind !== 'chat'}
              inert={kind !== 'chat' || covered}
            >
              {children}
            </div>
            <TaskEditorTabs />
            {(kind === 'tasks' || kind === 'detail') && (
              <div
                key={current.key}
                className={kind === 'tasks' ? 'ps-workbench' : 'ps-task-pane'}
              >
                <TaskContent />
              </div>
            )}
            {page.kind === 'github-item' && page.workspaceId === studio.workspaceId && (
              <React.Suspense fallback="正在打开 GitHub…">
                <GitHubItemTabView key={current.key} target={page} />
              </React.Suspense>
            )}
            {page.kind === 'git-diff' && page.workspaceId === studio.workspaceId && (
              <React.Suspense fallback="正在打开改动…">
                <GitDiffTabView key={current.key} target={page}
                  onOpen={studio.openGitDiff}
                  onPin={page.preview ? studio.pinCurrentGitDiff : undefined}
                  onBack={page.mode !== 'delivery' && (overlay || !studio.filesOpen || !studio.git) ? studio.returnToGit : undefined}
                />
              </React.Suspense>
            )}
            {page.kind === 'resource' && (
              <div
                key={current.key}
                className="ps-resource"
                data-testid="resource-tab"
              >
                <ResourceView mode="tab" narrow={narrow} target={page} />
              </div>
            )}
            {deck.items.some((t) => t.page.kind === 'workflows') && (
              <div className="ps-editor" hidden={kind !== 'workflows'}>
                <React.Suspense fallback="正在加载工作流…">
                  <Editor
                    workspaceId={studio.workspaceId}
                    agents={studio.agents}
                  />
                </React.Suspense>
              </div>
            )}
            {side && <SidePreview narrow={narrow} />}
          </div>
          {studio.filesOpen && (
            <FileDrawer key={JSON.stringify(studio.directory)} narrow={overlay}>
              {panels.files && (
                <SidePanelResizer
                  {...panels.files}
                  label="调整文件和 Git 仓库栏宽度"
                  className="ps-resizer ps-resizer-files"
                />
              )}
            </FileDrawer>
          )}
          {studio.workspaceId && (
            <nav className="ps-rail" aria-label="右侧工具栏">
              <button
                type="button"
                aria-pressed={studio.filesOpen}
                aria-label="文件"
                title="文件"
                onClick={() => studio.setFilesOpen(!studio.filesOpen)}
              >
                <FolderOpenOutlined />
              </button>
            </nav>
          )}
        </div>
        {MobileBottomNav && (
          <React.Suspense fallback={null}>
            <MobileBottomNav studio={studio} />
          </React.Suspense>
        )}
      </div>
    </div>
    </GitHubContext.Provider>
  );
}
