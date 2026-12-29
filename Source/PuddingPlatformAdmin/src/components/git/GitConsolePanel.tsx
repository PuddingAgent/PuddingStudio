import {
  BranchesOutlined,
  DiffOutlined,
  DownOutlined,
  ExportOutlined,
  FolderOpenOutlined,
  GithubOutlined,
  HistoryOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import { Dropdown, Typography } from 'antd';
import React, { useContext, useLayoutEffect, useRef, useState } from 'react';
import { BranchesAndRemotes } from './BranchesAndRemotes';
import { ChangesList } from './ChangesList';
import {
  type Checkout,
  gitUrl,
  type OpenDiff,
  type Page,
  type Scope,
  type Status,
  type Target,
} from './gitApi';
import { GitButton } from './GitButton';
import GitDiffTabView from './GitDiffTabView';
import {
  type ConsoleMemory,
  GitNavigationContext,
  type Section,
} from './GitNavigation';
import { GitEmptyState, GitRead, PhysicalPath, useWidth } from './GitRead';
import { useCapabilities } from './gitWrite';
import { HistoryList } from './HistoryList';
import { WorktreesPanel } from './WorktreesPanel';
import './git.less';

export type ConsoleProps = Scope & {
  task?: Target;
  readOnly?: boolean;
  agentName?: (id: string) => string;
  onOpen?: OpenDiff;
  onPopOut?: OpenDiff;
  memory?: React.RefObject<ConsoleMemory>;
};
export type ListProps = {
  scope: Scope & { rootId: string };
  memory: ConsoleMemory;
  update: (change: Partial<ConsoleMemory>) => void;
  open: OpenDiff;
};
const sections = [
  ['changes', '变更', '变更', DiffOutlined],
  ['history', '历史', '历史', HistoryOutlined],
  ['branches', '分支与远程', '分支', BranchesOutlined],
  ['trees', '工作树', '树', FolderOpenOutlined],
  ['github', 'GitHub', 'GH', GithubOutlined],
] as const;

function GitConsoleHeader({
  treeMenu,
  select,
  treeLabel,
  branch,
  status,
  choose,
  refresh,
  path,
}: {
  treeMenu: { key: string; label: string }[];
  select: (id: string) => void;
  treeLabel: string;
  branch: string;
  status: Status;
  choose: (section: Section) => void;
  refresh: () => void;
  path?: string;
}) {
  return (
    <div className="git-header">
      <div className="git-header-row">
        <Dropdown
          trigger={['click']}
          menu={{ items: treeMenu, onClick: ({ key }) => select(key) }}
        >
          <button type="button" aria-label="选择工作树" title={treeLabel}>
            <span className="git-ellipsis">{treeLabel}</span>
            <DownOutlined />
          </button>
        </Dropdown>
        <button
          type="button"
          className="git-branch"
          title={branch + ' · 查看分支'}
          onClick={() => choose('branches')}
        >
          <BranchesOutlined />
          <span
            className="git-ellipsis"
            data-status={status.detached ? 'U' : undefined}
          >
            {branch}
          </span>
          {!!status.ahead && '↑' + status.ahead}
        </button>
        {status.head && (
          <Typography.Text
            copyable={{
              text: status.head,
              tooltips: ['复制完整提交编号', '已复制'],
            }}
          />
        )}
        <button
          type="button"
          title="刷新仓库状态与当前列表"
          aria-label="刷新仓库状态与当前列表"
          onClick={refresh}
        >
          <ReloadOutlined />
        </button>
      </div>
      <PhysicalPath path={path} />
    </div>
  );
}

function GitNavBar({
  section,
  status,
  trees,
  choose,
}: {
  section: Section;
  status: Status;
  trees: number;
  choose: (key: Section) => void;
}) {
  return (
    <nav className="git-nav" aria-label="仓库导航">
      {sections.map(([key, label, short, Icon]) => {
        const count =
          key === 'changes'
            ? status.changes.length
            : key === 'trees' && trees > 1
              ? trees
              : 0;
        return (
          <button
            key={key}
            type="button"
            aria-current={section === key}
            title={label}
            aria-label={label}
            onClick={() => choose(key)}
          >
            <Icon />
            <span className="git-nav-label">{short}</span>
            {count > 0 && (
              <small
                data-status={
                  key === 'changes' && status.hasConflicts ? 'U' : undefined
                }
              >
                {count > 99 ? '99+' : count}
              </small>
            )}
          </button>
        );
      })}
    </nav>
  );
}

function GitList({
  memory,
  children,
}: {
  memory: ConsoleMemory;
  children: React.ReactNode;
}) {
  const list = useRef<HTMLDivElement>(null);
  const restore = useRef(memory.scroll ?? 0);
  useLayoutEffect(() => {
    const el = list.current;
    if (!el?.firstElementChild) return;
    const apply = () => {
      if (!restore.current) return;
      el.scrollTop = restore.current;
      if (el.scrollTop >= restore.current) restore.current = 0;
    };
    apply();
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(apply);
    observer.observe(el.firstElementChild);
    return () => observer.disconnect();
  }, []);
  return (
    <div
      className="git-list"
      ref={list}
      onWheel={() => {
        restore.current = 0;
      }}
      onTouchStart={() => {
        restore.current = 0;
      }}
      onScroll={(e) => {
        if (!restore.current) memory.scroll = e.currentTarget.scrollTop;
      }}
    >
      <div>{children}</div>
    </div>
  );
}

export function GitConsolePanel(
  props: ConsoleProps & { onReview: (task: Target) => void },
) {
  const {
    workspaceId,
    rootId,
    task,
    onOpen,
    onPopOut,
    agentName,
    onReview,
    readOnly,
  } = props;
  const navigation = useContext(GitNavigationContext);
  const local = useRef<ConsoleMemory>({});
  const store = props.memory ?? local;
  const [, render] = useState(0);
  const { ref, width } = useWidth(true);
  const wide = width >= 680;
  const [revision, reload] = useState(0);
  const refresh = () => {
    store.current.historyFrom = undefined;
    if (navigation) navigation.refresh();
    else reload((n) => n + 1);
  };
  const update = (change: Partial<ConsoleMemory>) => {
    Object.assign(store.current, change);
    render((n) => n + 1);
  };
  return (
    <div className="ps-git git-console" ref={ref} data-wide={wide}>
      <GitRead<Page<Checkout>>
        key={navigation?.revision ?? revision}
        url={gitUrl({ workspaceId, rootId }, 'worktrees')}
      >
        {({ data, rootId: root, projectPath }) => {
          const memory = store.current;
          const related = task
            ? data.items.filter((item) => item.taskId === task.taskId)
            : [];
          const selected =
            memory.worktreeId === undefined
              ? (related.find((item) => item.occupied) ?? related[0])
              : data.items.find(
                  (item) => item.worktreeId === memory.worktreeId,
                );
          if (memory.worktreeId && !selected)
            return (
              <GitEmptyState
                action={
                  <button
                    type="button"
                    onClick={() => {
                      store.current = { worktreeId: '' };
                      render((n) => n + 1);
                    }}
                  >
                    查看项目主目录
                  </button>
                }
              >
                所选工作树已不可用
              </GitEmptyState>
            );
          const scope = {
            workspaceId,
            rootId: root,
            worktreeId: selected?.worktreeId,
          };
          const label = (t: Checkout) =>
            [
              t.branch,
              t.agentId ? agentName?.(t.agentId) || t.agentId : '执行者待确认',
              t.occupied ? '占用中' : '空闲',
              t.locked && 'Git 已锁定',
            ]
              .filter(Boolean)
              .join(' · ');
          const select = (id: string, nextSection?: Section) => {
            store.current = {
              rootId: root,
              worktreeId: id,
              section: nextSection ?? memory.section,
            };
            render((n) => n + 1);
          };
          const treeMenu = [
            { key: '', label: '项目主目录' },
            ...data.items.map((item) => ({
              key: item.worktreeId,
              label: item.title + ' · ' + label(item),
            })),
          ];
          return (
            <GitRead<Status> url={gitUrl(scope, 'status')}>
              {({ data: status }) => {
                const section = memory.section ?? 'changes';
                const choose = (section: Section) =>
                  update({
                    section,
                    scroll: 0,
                    selected: undefined,
                    manifestCount: 0,
                  });
                const branch =
                  status.branch || status.head?.slice(0, 8) || '尚无提交';
                const treeLabel = selected?.title || '主目录';
                const reviewTarget =
                  selected && selected.taskId !== task?.taskId
                    ? selected
                    : task;
                const open: OpenDiff = (req) => {
                  const target = { ...req, worktreeLabel: treeLabel };
                  update({
                    rootId: root,
                    worktreeId: scope.worktreeId ?? '',
                    selected: target,
                  });
                  if (!wide || req.preview === false) onOpen?.(target);
                };
                const active = memory.selected;
                const detail =
                  active &&
                  active.workspaceId === workspaceId &&
                  active.rootId === root &&
                  active.worktreeId === scope.worktreeId
                    ? active
                    : undefined;
                const listProps = { scope, memory, update, open };
                const pop = onPopOut ?? onOpen;
                const standalone = !onOpen && !wide && !!detail;
                return (
                  <>
                    {!standalone && (
                      <div className="git-master">
                        <GitConsoleHeader
                          {...{
                            branch,
                            treeLabel,
                            treeMenu,
                            select,
                            status,
                            choose,
                            refresh,
                          }}
                          path={selected ? selected.worktreePath : projectPath}
                        />
                        <GitNavBar
                          section={section}
                          status={status}
                          trees={data.items.length}
                          choose={choose}
                        />
                        <GitList key={section} memory={memory}>
                          {reviewTarget && (
                            <div className="git-context">
                              {selected ? (
                                <span
                                  className="git-ellipsis"
                                  title={label(selected)}
                                >
                                  {label(selected)} ·{' '}
                                  {selected.head?.slice(0, 8)}
                                </span>
                              ) : task && memory.worktreeId === undefined ? (
                                '这张任务卡没有可查看的工作树，当前显示项目主目录。'
                              ) : null}
                              {onOpen ? (
                                <GitButton
                                  workspaceId={workspaceId}
                                  getRoot={() => root}
                                  task={reviewTarget}
                                  readOnly={readOnly}
                                  agentName={agentName}
                                />
                              ) : (
                                <button
                                  type="button"
                                  onClick={() => onReview(reviewTarget)}
                                >
                                  查看交付快照
                                </button>
                              )}
                            </div>
                          )}
                          {data.truncated && (
                            <span>工作树较多，仅显示部分记录。</span>
                          )}
                          {section === 'changes' && (
                            <Changes
                              {...listProps}
                              status={status}
                              refresh={refresh}
                              readOnly={readOnly}
                            />
                          )}
                          {section === 'history' && (
                            <HistoryList
                              key={memory.historyBranch ?? ''}
                              {...listProps}
                            />
                          )}
                          {section === 'branches' && (
                            <BranchesSection
                              {...listProps}
                              refresh={refresh}
                              readOnly={readOnly}
                            />
                          )}
                          {section === 'trees' && (
                            <WorktreesSection
                              scope={scope}
                              memory={memory}
                              update={update}
                              activeWorktreeId={scope.worktreeId}
                              readOnly={readOnly}
                              agentName={agentName}
                              onSelectWorktree={(id, openChanges) =>
                                select(id, openChanges ? 'changes' : undefined)
                              }
                              refresh={refresh}
                            />
                          )}
                          {section === 'github' && (
                            <GitEmptyState
                              action={
                                <button
                                  type="button"
                                  onClick={() => choose('changes')}
                                >
                                  查看变更
                                </button>
                              }
                            >
                              此处暂未开放 GitHub 访问
                            </GitEmptyState>
                          )}
                        </GitList>
                      </div>
                    )}
                    {(wide || standalone) &&
                      (detail ? (
                        <GitDiffTabView
                          key={JSON.stringify([
                            detail.mode,
                            detail.path,
                            detail.baseCommit,
                            detail.headCommit,
                          ])}
                          target={detail}
                          onOpen={open}
                          onBack={
                            standalone
                              ? () => update({ selected: undefined })
                              : undefined
                          }
                          onPopOut={
                            pop
                              ? () => pop({ ...detail, preview: false })
                              : undefined
                          }
                        />
                      ) : (
                        <div className="git-detail">
                          <GitEmptyState
                            action={
                              <button
                                type="button"
                                onClick={() => choose('history')}
                              >
                                <ExportOutlined /> 浏览提交历史
                              </button>
                            }
                          >
                            选择左侧文件查看改动
                          </GitEmptyState>
                        </div>
                      ))}
                  </>
                );
              }}
            </GitRead>
          );
        }}
      </GitRead>
    </div>
  );
}

function Changes(
  props: ListProps & {
    status: Status;
    refresh: () => void;
    readOnly?: boolean;
  },
) {
  const { canWrite } = useCapabilities(props.scope, props.readOnly);
  return <ChangesList {...props} canWrite={canWrite} />;
}

function BranchesSection(
  props: ListProps & {
    refresh: () => void;
    readOnly?: boolean;
  },
) {
  const { canWrite, canManage } = useCapabilities(props.scope, props.readOnly);
  return (
    <BranchesAndRemotes
      {...props}
      canWrite={canWrite}
      canManage={canManage}
    />
  );
}

function WorktreesSection(props: {
  scope: Scope & { rootId: string };
  memory: ConsoleMemory;
  update: (change: Partial<ConsoleMemory>) => void;
  activeWorktreeId?: string;
  readOnly?: boolean;
  agentName?: (id: string) => string;
  onSelectWorktree: (worktreeId: string, openChanges?: boolean) => void;
  refresh: () => void;
}) {
  const { canManage } = useCapabilities(props.scope, props.readOnly);
  return <WorktreesPanel {...props} canManage={canManage} />;
}
