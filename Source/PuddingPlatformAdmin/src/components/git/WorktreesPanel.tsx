import {
  BranchesOutlined,
  ClearOutlined,
  DeleteOutlined,
  FolderOpenOutlined,
  LinkOutlined,
  LockOutlined,
  PlusOutlined,
  UnlockOutlined,
} from '@ant-design/icons';
import { history } from '@umijs/max';
import {
  Alert,
  Button,
  Checkbox,
  Drawer,
  Input,
  InputNumber,
  Modal,
  message,
  Typography,
} from 'antd';
import React, { useContext, useEffect, useState } from 'react';
import {
  type ConsoleMemory,
  GitNavigationContext,
  type WorktreeFilter,
} from './GitNavigation';
import { GitEmptyState, GitListSkeleton, Notice, PhysicalPath } from './GitRead';
import {
  type Branch,
  describeWorktreeProtectCode,
  gitErrorInfo,
  gitUrl,
  type Page,
  readGit,
  type Scope,
  type WorktreeListResult,
  type WorktreeOverview,
  type WorktreeReclaimPreview,
} from './gitApi';
import {
  createWorktreeApi,
  deleteWorktreeApi,
  previewReclaimWorktreesApi,
  releaseWorktreeApi,
} from './gitWrite';

export type WorktreesPanelProps = {
  scope: Scope & { rootId: string };
  memory: ConsoleMemory;
  update: (change: Partial<ConsoleMemory>) => void;
  activeWorktreeId?: string;
  canManage: boolean;
  agentName?: (id: string) => string;
  onSelectWorktree: (worktreeId: string, openChanges?: boolean) => void;
  onOpenTask?: (taskId: string, title?: string) => void;
  refresh: () => void;
};

const safeWorktreeNamePattern = /^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/;

function kindLabel(kind: string): string {
  switch (kind) {
    case 'main':
      return '主目录';
    case 'task_managed':
      return '任务托管';
    case 'registered':
      return '已登记';
    default:
      return '未登记';
  }
}

function categoryMeta(category: string): { label: string; tone: string } {
  switch (category) {
    case 'reclaimable':
      return { label: '空闲可回收', tone: 'reclaimable' };
    case 'in_use':
      return { label: '正在使用', tone: 'active' };
    case 'permanent':
      return { label: '常驻', tone: 'permanent' };
    default:
      return { label: '受保护', tone: 'protected' };
  }
}

function formatBytes(bytes?: number | null): string {
  if (bytes == null || bytes < 0) return '—';
  if (bytes < 1024) return bytes + ' B';
  if (bytes < 1024 * 1024) return (bytes / 1024).toFixed(1) + ' KB';
  if (bytes < 1024 * 1024 * 1024)
    return (bytes / (1024 * 1024)).toFixed(1) + ' MB';
  return (bytes / (1024 * 1024 * 1024)).toFixed(2) + ' GB';
}

function protectReasonLines(item: WorktreeOverview): string[] {
  if (item.protectDetails && item.protectDetails.length > 0) {
    return item.protectDetails.map((detail) =>
      describeWorktreeProtectCode(detail.code, detail.message),
    );
  }
  return (item.protectReasons ?? []).map((itemKey) =>
    describeWorktreeProtectCode(itemKey),
  );
}

function hasDirtyReason(item: WorktreeOverview): boolean {
  return (
    item.dirty === true ||
    item.dirtyCount > 0 ||
    (item.protectReasons ?? []).includes('worktree_dirty') ||
    item.protectDetails?.some(({ code }) => code === 'worktree_dirty') === true
  );
}

function canInspectChanges(item: WorktreeOverview, dirty: boolean): boolean {
  return (
    !item.prunable &&
    (item.isMain || item.kind === 'task_managed' || dirty)
  );
}

function dirtyLabel(count: number) {
  return count > 0 ? `${count} 处未提交改动` : '存在未提交改动';
}

// The inventory exposes counts for external trees. Only managed checkouts
// are accepted by the file-level status and diff endpoints.
function ExternalChanges({ item }: { item: WorktreeOverview }) {
  const dirty = hasDirtyReason(item);
  return (
    <section className="git-card" aria-label="外部工作树变更">
      <strong>{item.name}</strong>
      <span>
        <BranchesOutlined /> {item.branch || item.head?.slice(0, 8)}
      </span>
      <PhysicalPath path={item.worktreePath ?? undefined} />
      <strong>
        {dirty
          ? dirtyLabel(item.dirtyCount)
          : item.dirty === false
            ? '工作区干净，暂无未提交改动'
            : '暂时无法确认改动，请刷新后重试。'}
      </strong>
      {dirty && (
        <>
          <span>
            外部工作树仅显示摘要。请在该目录的终端运行以下命令查看文件清单。
          </span>
          <Typography.Text code copyable={{ tooltips: ['复制命令', '已复制'] }}>
            git status --short
          </Typography.Text>
        </>
      )}
    </section>
  );
}

function isCurrentSelection(
  item: WorktreeOverview,
  activeWorktreeId?: string,
): boolean {
  if (item.isMain) return !activeWorktreeId;
  return !!activeWorktreeId && item.worktreeId === activeWorktreeId;
}

// The first request either hits a recent inspection or gives us branch names
// immediately. Only a completed inspection can render management controls.
function WorktreeInventory({
  url,
  children,
}: {
  url: string;
  children: (result: { data: WorktreeListResult }) => React.ReactNode;
}) {
  const [result, setResult] = useState<WorktreeListResult>();
  const [failure, setFailure] = useState<string>();
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    const load = async () => {
      for (const route of [url + '&summary=true', url]) {
        const response = await readGit<WorktreeListResult>(route, signal);
        if (signal.aborted) return;
        if (!response.isRepository) {
          setResult(undefined);
          setFailure('当前目录没有 Git 仓库，请检查项目目录。');
          return;
        }
        setResult(response.data);
        if (!response.data.preview) return;
      }
    };
    load().catch((error) => {
      if (signal.aborted) return;
      const status = error?.response?.status;
      if (status && status < 500) setResult(undefined);
      setFailure(gitErrorInfo(error).text);
    });
    return () => controller.abort();
  }, [url, attempt]);

  const retry = () => {
    setFailure(undefined);
    setResult(undefined);
    setAttempt((n) => n + 1);
  };
  if (!result && !failure) return <GitListSkeleton />;
  return (
    <>
      {(failure || result?.stale) && (
        <Notice retry={retry}>
          {failure || '刷新失败，部分信息来自上次检查。请重试后再管理工作树。'}
        </Notice>
      )}
      {result?.preview ? (
        <>
          {!failure && <div role="status">正在检查未提交的改动和回收条件…</div>}
          <ul className="git-card-list" aria-label="工作树分支列表">
            {result.preview.map((item) => (
              <li className="git-card git-wt-card" key={item.worktreeId}>
                <strong className="git-ellipsis">{item.name}</strong>
                <div className="git-wt-meta">
                  <span className="git-ellipsis" title={item.branch || undefined}>
                    <BranchesOutlined /> {item.branch || '分离头指针'}
                  </span>
                  <code>{item.head.slice(0, 8)}</code>
                </div>
              </li>
            ))}
          </ul>
        </>
      ) : result ? (
        children({ data: result })
      ) : null}
    </>
  );
}

export function WorktreesPanel({
  scope,
  memory,
  update,
  activeWorktreeId,
  canManage,
  agentName,
  onSelectWorktree,
  onOpenTask,
  refresh,
}: WorktreesPanelProps) {
  const navigation = useContext(GitNavigationContext);
  const filter: WorktreeFilter = memory.worktreeFilter ?? 'all';
  const [reloadKey, setReloadKey] = useState(0);
  const [createOpen, setCreateOpen] = useState(false);
  const [releaseTarget, setReleaseTarget] = useState<WorktreeOverview | null>(
    null,
  );
  const [releaseAccepted, setReleaseAccepted] = useState(false);
  const [releaseBusy, setReleaseBusy] = useState(false);
  const [releaseHint, setReleaseHint] = useState<string>();

  const [reclaimOpen, setReclaimOpen] = useState(false);
  const [reclaimScopeIds, setReclaimScopeIds] = useState<string[] | undefined>(
    undefined,
  );

  const listUrl = gitUrl(
    { workspaceId: scope.workspaceId, rootId: scope.rootId },
    'worktrees',
    { scope: 'all' },
  );

  const triggerReload = () => {
    setReloadKey((n) => n + 1);
    refresh();
  };

  const navigateToTask = (taskId: string, title?: string | null) => {
    if (onOpenTask) {
      onOpenTask(taskId, title ?? undefined);
      return;
    }
    if (navigation?.openTask) {
      navigation.openTask(taskId, title ?? undefined);
      return;
    }
    history.push(
      '/workspace-tasks?workspace=' +
        encodeURIComponent(scope.workspaceId) +
        '&task=' +
        encodeURIComponent(taskId),
    );
  };

  const handleRelease = async () => {
    if (!releaseTarget || releaseBusy) return;
    setReleaseBusy(true);
    setReleaseHint(undefined);
    try {
      await releaseWorktreeApi(
        { workspaceId: scope.workspaceId, rootId: scope.rootId },
        releaseTarget.worktreeId,
        releaseAccepted,
      );
      message.success('已标记工作树释放');
      setReleaseTarget(null);
      triggerReload();
    } catch (caught) {
      setReleaseHint(gitErrorInfo(caught).text);
    } finally {
      setReleaseBusy(false);
    }
  };

  return (
    <div className="git-section-body">
      <WorktreeInventory key={listUrl + '#' + reloadKey} url={listUrl}>
        {({ data }) => {
          const manage = canManage && !data.stale;
          const items = data.items ?? [];
          if (memory.section === 'changes' && memory.externalWorktreeId) {
            const item = items.find(
              (tree) => tree.worktreeId === memory.externalWorktreeId,
            );
            return item && !item.prunable ? (
              <ExternalChanges item={item} />
            ) : (
              <GitEmptyState
                action={
                  <button type="button" onClick={triggerReload}>
                    重新加载
                  </button>
                }
              >
                找不到这棵工作树，可能已被移除。
              </GitEmptyState>
            );
          }
          const reclaimableTotal = items.filter((item) => item.reclaimable).length;
          const protectedTotal = items.length - reclaimableTotal;
          const filtered = items.filter((item) => {
            if (filter === 'reclaimable') return item.reclaimable;
            if (filter === 'protected') return !item.reclaimable;
            return true;
          });

          return (
            <>
              <div className="git-subtabs" role="tablist" aria-label="工作树筛选">
                {(
                  [
                    ['all', '全部 (' + items.length + ')'],
                    ['reclaimable', '可回收 (' + reclaimableTotal + ')'],
                    ['protected', '受保护 (' + protectedTotal + ')'],
                  ] as const
                ).map(([key, label]) => (
                  <button
                    key={key}
                    type="button"
                    role="tab"
                    aria-selected={filter === key}
                    onClick={() => update({ worktreeFilter: key, scroll: 0 })}
                  >
                    {label}
                  </button>
                ))}
              </div>

              {manage && (
                <div className="git-section-bar">
                  <button
                    type="button"
                    className="git-btn-primary"
                    aria-label="新建工作树"
                    onClick={() => setCreateOpen(true)}
                  >
                    <PlusOutlined /> 新建工作树
                  </button>
                  <button
                    type="button"
                    aria-label="打开回收预演"
                    onClick={() => {
                      setReclaimScopeIds(undefined);
                      setReclaimOpen(true);
                    }}
                  >
                    <ClearOutlined /> 回收预演
                    {reclaimableTotal > 0 && ' (' + reclaimableTotal + ')'}
                  </button>
                </div>
              )}

              {data.truncated && (
                <div role="alert">工作树数量较多，仅显示部分记录。</div>
              )}

              {filtered.length === 0 ? (
                <GitEmptyState
                  action={
                    filter !== 'all' ? (
                      <button
                        type="button"
                        onClick={() => update({ worktreeFilter: 'all' })}
                      >
                        显示全部工作树
                      </button>
                    ) : manage ? (
                      <button type="button" onClick={() => setCreateOpen(true)}>
                        新建工作树
                      </button>
                    ) : (
                      <span>当前仅有默认仓库视图</span>
                    )
                  }
                >
                  {filter === 'reclaimable'
                    ? '当前没有可回收的工作树'
                    : '暂无可展示的工作树'}
                </GitEmptyState>
              ) : (
                <ul className="git-card-list" aria-label="工作树全景列表">
                  {filtered.map((item) => {
                    const cat = categoryMeta(item.statusCategory);
                    const reasons = protectReasonLines(item);
                    const selectedNow = isCurrentSelection(
                      item,
                      activeWorktreeId,
                    );
                    const dirtyNow = hasDirtyReason(item);
                    const inspectable = canInspectChanges(item, dirtyNow);
                    const taskId = item.taskId ?? undefined;
                    const taskLabel =
                      item.taskDisplayKey ||
                      (taskId ? taskId.slice(0, 8) : undefined);
                    const ownerLabel = item.agentId
                      ? agentName?.(item.agentId) || item.agentId
                      : undefined;
                    const primaryBlock = reasons[0];

                    return (
                      <li
                        key={item.worktreeId}
                        className="git-card git-wt-card"
                        data-active={selectedNow}
                      >
                        <div className="git-card-head">
                          <strong className="git-ellipsis" title={item.name}>
                            <FolderOpenOutlined /> {item.name}
                          </strong>
                          <span className="git-pill" data-tone="muted">
                            {kindLabel(item.kind)}
                          </span>
                          <span className="git-pill" data-tone={cat.tone}>
                            {cat.label}
                          </span>
                        </div>

                        <div className="git-wt-meta">
                          <span
                            className="git-ellipsis"
                            title={item.branch ?? '分离头指针'}
                          >
                            <BranchesOutlined />{' '}
                            {item.detached || !item.branch
                              ? '分离头指针'
                              : item.branch}
                          </span>
                          {item.head && (
                            <Typography.Text
                              code
                              copyable={{
                                text: item.head,
                                tooltips: ['复制提交编号', '已复制'],
                              }}
                            >
                              {item.head.slice(0, 8)}
                            </Typography.Text>
                          )}
                          {item.mergedIntoDefault === true && !item.isMain && (
                            <span className="git-pill" data-tone="reclaimable">
                              已合入
                            </span>
                          )}
                          {item.locked && (
                            <span className="git-pill" data-tone="warn">
                              <LockOutlined /> 已锁定
                            </span>
                          )}
                        </div>

                        <div className="git-wt-signals">
                          {dirtyNow ? (
                            <span className="git-pill" data-tone="warn">
                              {dirtyLabel(item.dirtyCount)}
                            </span>
                          ) : item.dirty === false ? (
                            <span className="git-pill" data-tone="muted">
                              工作区干净
                            </span>
                          ) : null}
                          {item.occupied && (
                            <span className="git-pill" data-tone="active">
                              占用中
                            </span>
                          )}
                          {item.hasNestedRepository && (
                            <span className="git-pill" data-tone="warn">
                              含嵌套仓库
                            </span>
                          )}
                          {selectedNow && (
                            <span className="git-pill" data-tone="info">
                              当前查看
                            </span>
                          )}
                        </div>

                        {(taskId || ownerLabel || item.purpose) && (
                          <div className="git-wt-task">
                            {taskId && taskLabel && (
                              <button
                                type="button"
                                className="git-link-btn"
                                title={
                                  '打开关联任务 ' +
                                  taskLabel +
                                  (item.title ? ' · ' + item.title : '')
                                }
                                aria-label={'打开关联任务 ' + taskLabel}
                                onClick={() =>
                                  navigateToTask(taskId, item.title)
                                }
                              >
                                <LinkOutlined /> {taskLabel}
                                {item.title && (
                                  <span className="git-ellipsis">
                                    {item.title}
                                  </span>
                                )}
                              </button>
                            )}
                            {ownerLabel && (
                              <small className="git-ellipsis">
                                负责人：{ownerLabel}
                              </small>
                            )}
                            {item.purpose && (
                              <small className="git-ellipsis" title={item.purpose}>
                                用途：{item.purpose}
                              </small>
                            )}
                          </div>
                        )}

                        <PhysicalPath path={item.worktreePath ?? undefined} />

                        {!item.reclaimable && reasons.length > 0 && (
                          <div className="git-wt-reasons">
                            {reasons.map((text) => (
                              <div key={text} className="git-wt-reason-line">
                                {text}
                              </div>
                            ))}
                          </div>
                        )}

                        <div className="git-wt-actions">
                          {inspectable && (
                            <button
                              type="button"
                              aria-label={
                                (dirtyNow ? '查看变更 ' : '切换查看 ') +
                                item.name
                              }
                              onClick={() =>
                                onSelectWorktree(
                                  item.isMain ? '' : item.worktreeId,
                                  true,
                                )
                              }
                            >
                              {dirtyNow ? '查看变更' : '切换查看'}
                            </button>
                          )}
                          {manage &&
                            item.kind === 'registered' &&
                            item.registrationState === 'active' && (
                              <button
                                type="button"
                                aria-label={'标记释放 ' + item.name}
                                onClick={() => {
                                  setReleaseAccepted(false);
                                  setReleaseHint(undefined);
                                  setReleaseTarget(item);
                                }}
                              >
                                <UnlockOutlined /> 标记释放
                              </button>
                            )}
                          {manage && (
                            <button
                              type="button"
                              className="git-btn-danger"
                              disabled={!item.reclaimable}
                              title={
                                item.reclaimable
                                  ? '通过回收预演安全移除 ' + item.name
                                  : primaryBlock || '受保护的工作树禁止删除'
                              }
                              aria-label={'移除工作树 ' + item.name}
                              onClick={() => {
                                setReclaimScopeIds([item.worktreeId]);
                                setReclaimOpen(true);
                              }}
                            >
                              <DeleteOutlined />
                              <span>{item.reclaimable ? '移除' : '不可删'}</span>
                            </button>
                          )}
                        </div>
                      </li>
                    );
                  })}
                </ul>
              )}
            </>
          );
        }}
      </WorktreeInventory>

      {canManage && (
        <CreateWorktreeModal
          scope={{ workspaceId: scope.workspaceId, rootId: scope.rootId }}
          open={createOpen}
          onClose={() => setCreateOpen(false)}
          onCreated={triggerReload}
        />
      )}

      {canManage && (
        <ReclaimPreviewDrawer
          scope={{ workspaceId: scope.workspaceId, rootId: scope.rootId }}
          open={reclaimOpen}
          targetIds={reclaimScopeIds}
          onClose={() => setReclaimOpen(false)}
          onRemoved={triggerReload}
          onInspectChanges={(item) => {
            setReclaimOpen(false);
            onSelectWorktree(item.isMain ? '' : item.worktreeId, true);
          }}
        />
      )}

      <Modal
        title="标记释放工作树"
        open={!!releaseTarget}
        okText="确认标记释放"
        cancelText="取消"
        confirmLoading={releaseBusy}
        onOk={() => void handleRelease()}
        onCancel={() => {
          if (!releaseBusy) setReleaseTarget(null);
        }}
        destroyOnHidden
      >
        <div className="git-modal-form">
          {releaseHint && (
            <Alert showIcon type="warning" message={releaseHint} />
          )}
          <p>
            将工作树 <strong>{releaseTarget?.name}</strong> 标记为已释放后，若目录干净且满足条件即可进入回收预演。
          </p>
          <Checkbox
            checked={releaseAccepted}
            onChange={(e) => setReleaseAccepted(e.target.checked)}
          >
            同时标记为已验收（允许尚未合入默认主干时参与安全回收）
          </Checkbox>
        </div>
      </Modal>
    </div>
  );
}

function CreateWorktreeModal({
  scope,
  open,
  onClose,
  onCreated,
}: {
  scope: { workspaceId: string; rootId: string };
  open: boolean;
  onClose: () => void;
  onCreated: () => void;
}) {
  const [name, setName] = useState('');
  const [branch, setBranch] = useState('');
  const [createBranch, setCreateBranch] = useState(true);
  const [baseRef, setBaseRef] = useState('');
  const [purpose, setPurpose] = useState('');
  const [branches, setBranches] = useState<Branch[]>([]);
  const [busy, setBusy] = useState(false);
  const [hint, setHint] = useState<string>();

  useEffect(() => {
    if (!open) return;
    setName('');
    setBranch('');
    setCreateBranch(true);
    setBaseRef('');
    setPurpose('');
    setHint(undefined);
    const controller = new AbortController();
    readGit<Page<Branch>>(gitUrl(scope, 'branches'), controller.signal)
      .then((res) => {
        if (controller.signal.aborted || !res.isRepository) return;
        const list = res.data.items ?? [];
        setBranches(list);
        const current = list.find((b) => b.current) ?? list[0];
        if (current) setBaseRef(current.name);
      })
      .catch(() => {
        if (!controller.signal.aborted) setBranches([]);
      });
    return () => controller.abort();
  }, [open, scope.workspaceId, scope.rootId]);

  const handleSubmit = async () => {
    const trimmedName = name.trim();
    const trimmedBranch = branch.trim();
    if (!safeWorktreeNamePattern.test(trimmedName) || trimmedName.includes('..') || trimmedName.endsWith('.')) {
      setHint('工作树名称仅支持字母、数字、点、下划线和连字符，不能含连续点。');
      return;
    }
    if (!trimmedBranch) {
      setHint('请输入或选择目标分支名称。');
      return;
    }
    setBusy(true);
    setHint(undefined);
    try {
      await createWorktreeApi(scope, {
        name: trimmedName,
        branch: trimmedBranch,
        createBranch,
        baseRef: createBranch ? baseRef.trim() || undefined : undefined,
        purpose: purpose.trim() || undefined,
      });
      message.success('已创建工作树');
      onClose();
      onCreated();
    } catch (caught) {
      setHint(gitErrorInfo(caught).text);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal
      title="新建工作树"
      open={open}
      okText="创建"
      cancelText="取消"
      confirmLoading={busy}
      onOk={() => void handleSubmit()}
      onCancel={() => {
        if (!busy) onClose();
      }}
      destroyOnHidden
    >
      <div className="git-modal-form">
        <Alert
          showIcon
          type="info"
          message="目录由系统在受控路径下自动创建，不会修改主目录文件。"
        />
        {hint && <Alert showIcon type="warning" message={hint} />}
        <div className="git-field">
          <label htmlFor="git-wt-name">工作树名称</label>
          <Input
            id="git-wt-name"
            aria-label="工作树名称"
            placeholder="例如 wt-verify-ui"
            value={name}
            onChange={(e) => {
              setName(e.target.value);
              if (hint) setHint(undefined);
            }}
          />
        </div>
        <Checkbox
          checked={createBranch}
          onChange={(e) => {
            setCreateBranch(e.target.checked);
            if (!e.target.checked && !branch && branches.length > 0) {
              const unused = branches.find((b) => !b.current && !b.worktreeId);
              if (unused) setBranch(unused.name);
            }
          }}
        >
          同时创建新分支
        </Checkbox>
        <div className="git-field">
          <label htmlFor="git-wt-branch">
            {createBranch ? '新分支名称' : '检出已有分支'}
          </label>
          {createBranch ? (
            <Input
              id="git-wt-branch"
              aria-label="目标分支名称"
              placeholder="例如 feat/verify-ui"
              value={branch}
              onChange={(e) => {
                setBranch(e.target.value);
                if (hint) setHint(undefined);
              }}
            />
          ) : (
            <select
              id="git-wt-branch"
              aria-label="目标分支名称"
              className="git-select"
              value={branch}
              onChange={(e) => setBranch(e.target.value)}
            >
              <option value="">请选择本地分支</option>
              {branches.map((b) => (
                <option key={b.name} value={b.name}>
                  {b.name} ({b.commit.slice(0, 8)})
                </option>
              ))}
            </select>
          )}
        </div>
        {createBranch && (
          <div className="git-field">
            <label htmlFor="git-wt-base">起始分支或提交（可选）</label>
            <select
              id="git-wt-base"
              aria-label="起始分支或提交"
              className="git-select"
              value={baseRef}
              onChange={(e) => setBaseRef(e.target.value)}
            >
              <option value="">默认使用当前提交</option>
              {branches.map((b) => (
                <option key={b.name} value={b.name}>
                  {b.name} ({b.commit.slice(0, 8)})
                </option>
              ))}
            </select>
          </div>
        )}
        <div className="git-field">
          <label htmlFor="git-wt-purpose">用途说明（可选）</label>
          <Input
            id="git-wt-purpose"
            aria-label="用途说明"
            placeholder="例如 独立验证分支改动"
            value={purpose}
            onChange={(e) => setPurpose(e.target.value)}
          />
        </div>
      </div>
    </Modal>
  );
}

function ReclaimPreviewDrawer({
  scope,
  open,
  targetIds,
  onClose,
  onRemoved,
  onInspectChanges,
}: {
  scope: { workspaceId: string; rootId: string };
  open: boolean;
  targetIds?: string[];
  onClose: () => void;
  onRemoved: () => void;
  onInspectChanges: (item: WorktreeOverview) => void;
}) {
  const [includeBuildOutputs, setIncludeBuildOutputs] = useState(false);
  const [idleDays, setIdleDays] = useState(0);
  const [loading, setLoading] = useState(false);
  const [preview, setPreview] = useState<WorktreeReclaimPreview | null>(null);
  const [faultText, setFaultText] = useState<string>();
  const [selectedIds, setSelectedIds] = useState<string[]>([]);
  const [stepTwoConfirm, setStepTwoConfirm] = useState(false);
  const [removing, setRemoving] = useState(false);

  const runPreview = async (opts?: {
    caches?: boolean;
    days?: number;
  }) => {
    const caches = opts?.caches ?? includeBuildOutputs;
    const days = opts?.days ?? idleDays;
    setLoading(true);
    setFaultText(undefined);
    setStepTwoConfirm(false);
    try {
      const response = await previewReclaimWorktreesApi(scope, {
        worktreeIds: targetIds,
        includeBuildOutputs: caches,
        idleDays: days,
      });
      const data = response.data;
      setPreview(data);
      setSelectedIds(
        data.items
          .filter((item) => item.reclaimable && !!item.confirmToken)
          .map((item) => item.worktreeId),
      );
    } catch (caught) {
      setFaultText(gitErrorInfo(caught).text);
      setPreview(null);
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    if (!open) return;
    setIncludeBuildOutputs(false);
    setIdleDays(0);
    setStepTwoConfirm(false);
    void runPreview({ caches: false, days: 0 });
  }, [open, scope.workspaceId, scope.rootId, targetIds?.join(',')]);

  const reclaimableItems = (preview?.items ?? []).filter(
    (item) => item.reclaimable && !!item.confirmToken,
  );
  const blockedItems = (preview?.items ?? []).filter(
    (item) => !item.reclaimable || !item.confirmToken,
  );
  const chosenItems = reclaimableItems.filter((item) =>
    selectedIds.includes(item.worktreeId),
  );

  const toggleItem = (id: string, checked: boolean) => {
    setStepTwoConfirm(false);
    setSelectedIds((old) =>
      checked ? [...new Set([...old, id])] : old.filter((v) => v !== id),
    );
  };

  const executeRemoval = async () => {
    if (!chosenItems.length || removing) return;
    setRemoving(true);
    setFaultText(undefined);
    let successCount = 0;
    let firstFailure: string | undefined;
    for (const item of chosenItems) {
      if (!item.confirmToken) continue;
      try {
        await deleteWorktreeApi(
          scope,
          item.worktreeId,
          item.confirmToken,
          includeBuildOutputs,
        );
        successCount++;
      } catch (caught) {
        if (!firstFailure) firstFailure = gitErrorInfo(caught).text;
      }
    }
    setRemoving(false);
    setStepTwoConfirm(false);
    if (successCount > 0) {
      message.success('已安全移除 ' + successCount + ' 个工作树（分支已保留）');
      onRemoved();
    }
    if (firstFailure) {
      setFaultText(firstFailure);
      await runPreview();
    } else if (successCount > 0) {
      onClose();
    }
  };

  return (
    <Drawer
      title="工作树回收预演"
      open={open}
      width={440}
      onClose={() => {
        if (!removing) onClose();
      }}
      destroyOnHidden
    >
      <div className="ps-git git-reclaim-drawer">
        <div className="git-reclaim-controls">
          <Checkbox
            checked={includeBuildOutputs}
            disabled={loading || removing}
            onChange={(e) => {
              const next = e.target.checked;
              setIncludeBuildOutputs(next);
              void runPreview({ caches: next });
            }}
          >
            允许清理常见构建产物缓存
          </Checkbox>
          <div className="git-reclaim-row">
            <label htmlFor="git-reclaim-idle-days">空闲冷却天数</label>
            <InputNumber
              id="git-reclaim-idle-days"
              aria-label="空闲冷却天数"
              size="small"
              min={0}
              max={365}
              value={idleDays}
              disabled={loading || removing}
              onChange={(value) => setIdleDays(Number(value ?? 0))}
            />
            <Button
              size="small"
              disabled={loading || removing}
              onClick={() => void runPreview()}
            >
              重新预演
            </Button>
          </div>
        </div>

        {faultText && <Alert showIcon type="warning" message={faultText} />}

        {loading ? (
          <GitListSkeleton />
        ) : preview ? (
          <>
            <div className="git-reclaim-summary" data-testid="reclaim-summary">
              <span>
                可回收 <strong>{preview.reclaimableCount}</strong> 个 · 受保护{' '}
                <strong>{preview.blockedCount}</strong> 个
              </span>
              <small>
                预计释放 {formatBytes(preview.totalEstimatedBytes)} ·
                仅移除工作树目录，分支与提交记录保持不变
              </small>
            </div>

            <section className="git-reclaim-section">
              <h4>可回收工作树（{reclaimableItems.length}）</h4>
              {reclaimableItems.length === 0 ? (
                <div className="git-muted-note">
                  当前条件下没有可直接回收的工作树。
                </div>
              ) : (
                reclaimableItems.map((item) => {
                  const checked = selectedIds.includes(item.worktreeId);
                  return (
                    <div
                      key={item.worktreeId}
                      className="git-card git-reclaim-item"
                    >
                      <Checkbox
                        checked={checked}
                        disabled={removing}
                        onChange={(e) =>
                          toggleItem(item.worktreeId, e.target.checked)
                        }
                      >
                        <strong>{item.name}</strong>
                      </Checkbox>
                      <div className="git-wt-meta">
                        <span>{item.branch ?? '分离头指针'}</span>
                        <code>{item.head.slice(0, 8)}</code>
                        <small>{formatBytes(item.estimatedBytes)}</small>
                      </div>
                    </div>
                  );
                })
              )}
            </section>

            {reclaimableItems.length > 0 && (
              <div className="git-reclaim-confirm">
                {!stepTwoConfirm ? (
                  <Button
                    type="primary"
                    danger
                    block
                    disabled={chosenItems.length === 0 || removing}
                    onClick={() => setStepTwoConfirm(true)}
                  >
                    下一步：确认移除已选 {chosenItems.length} 个工作树
                  </Button>
                ) : (
                  <div className="git-reclaim-confirm-box">
                    <Alert
                      showIcon
                      type="warning"
                      message={
                        '即将使用本次预演确认凭证安全移除 ' +
                        chosenItems.length +
                        ' 个工作树目录，Git 分支将完整保留。'
                      }
                    />
                    <div className="git-reclaim-confirm-actions">
                      <Button
                        disabled={removing}
                        onClick={() => setStepTwoConfirm(false)}
                      >
                        返回检查
                      </Button>
                      <Button
                        type="primary"
                        danger
                        loading={removing}
                        onClick={() => void executeRemoval()}
                      >
                        确认执行回收
                      </Button>
                    </div>
                  </div>
                )}
              </div>
            )}

            <section className="git-reclaim-section">
              <h4>不可回收原因（{blockedItems.length}）</h4>
              {blockedItems.length === 0 ? (
                <div className="git-muted-note">本次预演中没有受保护阻止项。</div>
              ) : (
                blockedItems.map((item) => {
                  const reasons = protectReasonLines(item);
                  const dirtyNow = hasDirtyReason(item);
                  return (
                    <div
                      key={item.worktreeId}
                      className="git-card git-reclaim-blocked"
                    >
                      <div className="git-card-head">
                        <strong className="git-ellipsis">{item.name}</strong>
                        <span
                          className="git-pill"
                          data-tone={categoryMeta(item.statusCategory).tone}
                        >
                          {categoryMeta(item.statusCategory).label}
                        </span>
                      </div>
                      <div className="git-wt-reasons">
                        {reasons.map((text) => (
                          <div key={text} className="git-wt-reason-line">
                            {text}
                          </div>
                        ))}
                      </div>
                      {dirtyNow && !item.prunable && (
                        <div className="git-wt-actions">
                          <button
                            type="button"
                            onClick={() => onInspectChanges(item)}
                          >
                            查看变更
                          </button>
                        </div>
                      )}
                    </div>
                  );
                })
              )}
            </section>
          </>
        ) : null}
      </div>
    </Drawer>
  );
}
