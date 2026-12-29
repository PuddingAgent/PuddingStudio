import {
  BranchesOutlined,
  CheckOutlined,
  CloudOutlined,
  DeleteOutlined,
  EditOutlined,
  PlusOutlined,
  SwapOutlined,
} from '@ant-design/icons';
import { Alert, Button, Checkbox, Dropdown, Input, Modal, message, Typography } from 'antd';
import React, { useState } from 'react';
import type { ListProps } from './GitConsolePanel';
import type { BranchTab } from './GitNavigation';
import { GitEmptyState, GitRead } from './GitRead';
import { ManifestList } from './HistoryList';
import {
  type Branch,
  type GitErrorInfo,
  gitErrorInfo,
  gitUrl,
  type Page,
  type Remote,
} from './gitApi';
import {
  createBranchApi,
  createRemoteApi,
  deleteBranchApi,
  deleteRemoteApi,
  switchBranchApi,
  updateRemoteApi,
} from './gitWrite';

export type BranchesAndRemotesProps = ListProps & {
  canWrite: boolean;
  canManage: boolean;
  refresh: () => void;
};

const subTabs: readonly [BranchTab, string][] = [
  ['local', '本地分支'],
  ['compare', '分支对比'],
  ['remotes', '远程仓库'],
];

const remoteNamePattern = /^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/;

function hasControlChar(value: string): boolean {
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i);
    if (code <= 31 || code === 127) return true;
  }
  return false;
}

function validateBranchInput(name: string): string | null {
  const trimmed = name.trim();
  if (!trimmed) return '请输入分支名称。';
  if (
    trimmed.length > 128 ||
    trimmed === 'HEAD' ||
    trimmed === '@' ||
    trimmed.startsWith('-') ||
    trimmed.endsWith('.') ||
    trimmed.includes('..') ||
    trimmed.includes('@{') ||
    hasControlChar(trimmed) ||
    /[\s~^:?*[\\]/.test(trimmed) ||
    trimmed
      .split('/')
      .some((seg) => !seg || seg.startsWith('.') || seg.endsWith('.lock'))
  ) {
    return '分支名称无效，请使用字母、数字、斜杠、点、下划线或连字符，且不要以连字符开头或包含连续点。';
  }
  return null;
}

function validateRemoteUrlInput(raw: string): string | null {
  const trimmed = raw.trim();
  if (!trimmed) return '请输入远程仓库地址。';
  if (hasControlChar(trimmed) || trimmed === '[redacted]') {
    return '远程地址无效，请使用不含账号密码或访问令牌的 HTTPS、SSH 或 git@ 地址。';
  }
  const lower = trimmed.toLowerCase();
  if (lower.startsWith('file://') || lower.startsWith('ext::') || lower.startsWith('http://')) {
    return '远程地址无效，请使用不含账号密码或访问令牌的 HTTPS、SSH 或 git@ 地址。';
  }
  if (lower.startsWith('https://') || lower.startsWith('ssh://')) {
    try {
      const parsed = new URL(trimmed);
      if (parsed.username && lower.startsWith('https://')) {
        return '请勿在 HTTPS 远程地址中包含账号密码或访问令牌。';
      }
      if (parsed.password) {
        return '请勿在远程地址中包含明文密码或访问令牌。';
      }
      if (!parsed.hostname || !parsed.pathname || parsed.pathname === '/') {
        return '远程地址格式不完整，请检查主机名与仓库路径。';
      }
      return null;
    } catch {
      return '远程地址格式无效，请检查后重试。';
    }
  }
  if (/^git@[A-Za-z0-9.-]+:[A-Za-z0-9._/-]+$/.test(trimmed)) {
    return null;
  }
  return '远程地址无效，请使用不含账号密码或访问令牌的 HTTPS、SSH 或 git@ 地址。';
}

function branchDeleteBlockText(
  branch: Branch,
  currentWorktreeId?: string,
): string | null {
  if (branch.current) return '不能删除当前检出的分支。';
  if (branch.isProtected || branch.name === 'master' || branch.name === 'main') {
    return '受保护的主干分支不能删除。';
  }
  if (branch.worktreeId && branch.worktreeId !== currentWorktreeId) {
    return '该分支正被其他工作树占用，请先在对应工作树切换分支。';
  }
  return null;
}

function branchSwitchBlockText(
  branch: Branch,
  currentWorktreeId?: string,
): string | null {
  if (branch.current) return '已在当前分支。';
  if (branch.worktreeId && branch.worktreeId !== currentWorktreeId) {
    return '其他工作树正在使用该分支，请先在对应工作树切换分支。';
  }
  return null;
}

function isDirtyFailure(info: GitErrorInfo | null): boolean {
  return info?.code === 'worktree_dirty';
}

function remoteRepoSlug(remote: Remote): string | undefined {
  return remote.gitHubRepository ?? remote.githubRepository ?? undefined;
}

function isRedactedUrl(url?: string | null): boolean {
  return !url || url === '[redacted]';
}

export function BranchesAndRemotes(props: BranchesAndRemotesProps) {
  const { scope, memory, update, canManage, refresh } = props;
  const activeTab: BranchTab = memory.branchTab ?? 'local';
  const [localVersion, bumpLocal] = useState(0);
  const [remoteVersion, bumpRemote] = useState(0);

  const selectTab = (tab: BranchTab) => {
    update({ branchTab: tab, scroll: 0 });
  };

  return (
    <div className="git-section-body">
      <div className="git-subtabs" role="tablist" aria-label="分支与远程视图">
        {subTabs.map(([key, label]) => (
          <button
            key={key}
            type="button"
            role="tab"
            aria-selected={activeTab === key}
            onClick={() => selectTab(key)}
          >
            {label}
          </button>
        ))}
      </div>

      {activeTab === 'local' && (
        <LocalBranchesTab
          {...props}
          reloadKey={localVersion}
          onChanged={() => {
            bumpLocal((n) => n + 1);
            refresh();
          }}
        />
      )}

      {activeTab === 'compare' && (
        <BranchCompareTab {...props} reloadKey={localVersion} />
      )}

      {activeTab === 'remotes' && (
        <RemotesTab
          scope={scope}
          canManage={canManage}
          reloadKey={remoteVersion}
          onChanged={() => {
            bumpRemote((n) => n + 1);
          }}
        />
      )}
    </div>
  );
}

function LocalBranchesTab({
  scope,
  memory,
  update,
  canWrite,
  canManage,
  reloadKey,
  onChanged,
}: BranchesAndRemotesProps & {
  reloadKey: number;
  onChanged: () => void;
}) {
  const filter = memory.branchFilter ?? '';
  const [busyName, setBusyName] = useState<string>();
  const [fault, setFault] = useState<GitErrorInfo | null>(null);

  const [createOpen, setCreateOpen] = useState(false);
  const [newName, setNewName] = useState('');
  const [startPoint, setStartPoint] = useState('');
  const [checkoutAfter, setCheckoutAfter] = useState(true);
  const [createBusy, setCreateBusy] = useState(false);
  const [createHint, setCreateHint] = useState<string>();

  const [deleteTarget, setDeleteTarget] = useState<Branch | null>(null);
  const [deleteBusy, setDeleteBusy] = useState(false);
  const [deleteHint, setDeleteHint] = useState<string>();

  return (
    <GitRead<Page<Branch>>
      key={reloadKey}
      url={gitUrl(scope, 'branches')}
    >
      {({ data: { items, truncated } }) => {
        const current = items.find((b) => b.current);
        const others = items.filter((b) => !b.current);
        const keyword = filter.trim().toLowerCase();
        const filteredOthers = keyword
          ? others.filter(
              (b) =>
                b.name.toLowerCase().includes(keyword) ||
                b.commit.toLowerCase().includes(keyword),
            )
          : others;

        const openCreate = () => {
          setNewName('');
          setStartPoint(current?.name ?? items[0]?.name ?? '');
          setCheckoutAfter(true);
          setCreateHint(undefined);
          setCreateOpen(true);
        };

        const handleCreate = async () => {
          const invalid = validateBranchInput(newName);
          if (invalid) {
            setCreateHint(invalid);
            return;
          }
          setCreateBusy(true);
          setCreateHint(undefined);
          try {
            await createBranchApi(scope, {
              name: newName.trim(),
              startPoint: startPoint || undefined,
              checkout: checkoutAfter,
            });
            message.success(
              checkoutAfter ? '已创建并切换到新分支' : '已创建新分支',
            );
            setCreateOpen(false);
            setFault(null);
            onChanged();
          } catch (caught) {
            const info = gitErrorInfo(caught);
            setCreateHint(info.text);
          } finally {
            setCreateBusy(false);
          }
        };

        const handleSwitch = async (branch: Branch) => {
          if (busyName) return;
          setBusyName(branch.name);
          setFault(null);
          try {
            await switchBranchApi(scope, branch.name);
            message.success('已切换分支');
            onChanged();
          } catch (caught) {
            const info = gitErrorInfo(caught);
            setFault(info);
          } finally {
            setBusyName(undefined);
          }
        };

        const handleDelete = async () => {
          if (!deleteTarget || deleteBusy) return;
          setDeleteBusy(true);
          setDeleteHint(undefined);
          try {
            await deleteBranchApi(scope, deleteTarget.name);
            message.success('已安全删除分支');
            setDeleteTarget(null);
            setFault(null);
            onChanged();
          } catch (caught) {
            const info = gitErrorInfo(caught);
            setDeleteHint(info.text);
          } finally {
            setDeleteBusy(false);
          }
        };

        const jumpCompare = (branch: Branch) => {
          const baseCommit = current?.commit ?? items[0]?.commit;
          update({
            branchTab: 'compare',
            base: baseCommit,
            compare: branch.commit,
            manifestCount: 0,
            selected: undefined,
            scroll: 0,
          });
        };

        return (
          <>
            {fault && (
              <div className="git-inline-alert">
                <Alert
                  showIcon
                  type="warning"
                  message={fault.text}
                  closable
                  onClose={() => setFault(null)}
                  action={
                    isDirtyFailure(fault) ? (
                      <Button
                        size="small"
                        onClick={() => update({ section: 'changes', scroll: 0 })}
                      >
                        查看变更
                      </Button>
                    ) : undefined
                  }
                />
              </div>
            )}

            {current ? (
              <div
                className="git-branch-current"
                data-testid="current-branch-card"
              >
                <div className="git-branch-current-head">
                  <span className="git-pill" data-tone="active">
                    当前分支
                  </span>
                  <strong className="git-ellipsis" title={current.name}>
                    <BranchesOutlined /> {current.name}
                  </strong>
                  {canWrite && (
                    <button
                      type="button"
                      className="git-btn-primary"
                      aria-label="新建分支"
                      onClick={openCreate}
                    >
                      <PlusOutlined /> 新建
                    </button>
                  )}
                </div>
                <div className="git-branch-current-meta">
                  <Typography.Text
                    code
                    copyable={{
                      text: current.commit,
                      tooltips: ['复制提交编号', '已复制'],
                    }}
                  >
                    {current.commit.slice(0, 8)}
                  </Typography.Text>
                  {current.upstream && (
                    <span className="git-ellipsis" title={current.upstream}>
                      上游 {current.upstream}
                    </span>
                  )}
                  {!!current.ahead && (
                    <span className="git-pill" data-tone="info">
                      领先 {current.ahead}
                    </span>
                  )}
                  {!!current.behind && (
                    <span className="git-pill" data-tone="warn">
                      落后 {current.behind}
                    </span>
                  )}
                </div>
              </div>
            ) : (
              <div className="git-branch-current" data-testid="detached-branch-card">
                <div className="git-branch-current-head">
                  <span className="git-pill" data-tone="warn">
                    分离头指针
                  </span>
                  <span className="git-ellipsis">当前未指向本地分支</span>
                  {canWrite && (
                    <button
                      type="button"
                      className="git-btn-primary"
                      aria-label="新建分支"
                      onClick={openCreate}
                    >
                      <PlusOutlined /> 新建
                    </button>
                  )}
                </div>
              </div>
            )}

            {others.length > 0 && (
              <div className="git-tools">
                <input
                  type="search"
                  placeholder="搜索本地分支…"
                  aria-label="搜索本地分支"
                  value={filter}
                  onChange={(e) =>
                    update({ branchFilter: e.target.value, scroll: 0 })
                  }
                />
              </div>
            )}

            {truncated && (
              <div role="alert">分支数量较多，仅显示部分本地分支。</div>
            )}

            {others.length === 0 ? (
              <GitEmptyState
                action={
                  canWrite ? (
                    <button type="button" onClick={openCreate}>
                      新建分支
                    </button>
                  ) : (
                    <button
                      type="button"
                      onClick={() => update({ section: 'history', scroll: 0 })}
                    >
                      查看提交历史
                    </button>
                  )
                }
              >
                暂无其他本地分支
              </GitEmptyState>
            ) : filteredOthers.length === 0 ? (
              <GitEmptyState
                action={
                  <button
                    type="button"
                    onClick={() => update({ branchFilter: '' })}
                  >
                    清空筛选
                  </button>
                }
              >
                没有匹配的本地分支
              </GitEmptyState>
            ) : (
              <ul className="git-card-list" aria-label="其他本地分支">
                {filteredOthers.map((branch) => {
                  const occupiedElsewhere =
                    !!branch.worktreeId &&
                    branch.worktreeId !== scope.worktreeId;
                  const switchReason = branchSwitchBlockText(
                    branch,
                    scope.worktreeId,
                  );
                  const deleteReason = branchDeleteBlockText(
                    branch,
                    scope.worktreeId,
                  );
                  const isBusy = busyName === branch.name;
                  return (
                    <li
                      key={branch.name}
                      className="git-branch-row"
                    >
                      <div className="git-branch-row-main">
                        <div className="git-branch-row-top">
                          <span className="git-ellipsis" title={branch.name}>
                            {branch.name}
                          </span>
                          <code>{branch.commit.slice(0, 8)}</code>
                        </div>
                        <div className="git-branch-row-tags">
                          {(branch.isProtected ||
                            branch.name === 'master' ||
                            branch.name === 'main') && (
                            <span className="git-pill" data-tone="muted">
                              受保护
                            </span>
                          )}
                          {occupiedElsewhere && (
                            <span className="git-pill" data-tone="warn">
                              其他工作树占用
                            </span>
                          )}
                        </div>
                      </div>
                      <div className="git-branch-row-actions">
                        {current && (
                          <button
                            type="button"
                            title={'与当前分支对比 ' + branch.name}
                            aria-label={'对比分支 ' + branch.name}
                            onClick={() => jumpCompare(branch)}
                          >
                            <SwapOutlined />
                          </button>
                        )}
                        {canWrite && (
                          <button
                            type="button"
                            disabled={!!switchReason || !!busyName}
                            title={switchReason ?? '切换到 ' + branch.name}
                            aria-label={'切换分支 ' + branch.name}
                            onClick={() => void handleSwitch(branch)}
                          >
                            <CheckOutlined />
                            <span>{isBusy ? '切换中' : '切换'}</span>
                          </button>
                        )}
                        {canManage && (
                          <button
                            type="button"
                            className="git-btn-danger"
                            disabled={!!deleteReason || !!busyName}
                            title={deleteReason ?? '安全删除分支 ' + branch.name}
                            aria-label={'删除分支 ' + branch.name}
                            onClick={() => {
                              setDeleteHint(undefined);
                              setDeleteTarget(branch);
                            }}
                          >
                            <DeleteOutlined />
                          </button>
                        )}
                      </div>
                    </li>
                  );
                })}
              </ul>
            )}

            <Modal
              title="新建本地分支"
              open={createOpen}
              okText="创建"
              cancelText="取消"
              confirmLoading={createBusy}
              onOk={() => void handleCreate()}
              onCancel={() => {
                if (!createBusy) setCreateOpen(false);
              }}
              destroyOnHidden
            >
              <div className="git-modal-form">
                {createHint && (
                  <Alert showIcon type="warning" message={createHint} />
                )}
                <div className="git-field">
                  <label htmlFor="git-new-branch-name">新分支名称</label>
                  <Input
                    id="git-new-branch-name"
                    aria-label="新分支名称"
                    placeholder="例如 feat/login-polish"
                    value={newName}
                    onChange={(e) => {
                      setNewName(e.target.value);
                      if (createHint) setCreateHint(undefined);
                    }}
                    onPressEnter={() => void handleCreate()}
                  />
                  <small>
                    仅支持字母、数字、斜杠、点、下划线和连字符，不能以连字符开头或含连续点。
                  </small>
                </div>
                <div className="git-field">
                  <label htmlFor="git-new-branch-start">起始分支</label>
                  <select
                    id="git-new-branch-start"
                    aria-label="起始分支"
                    className="git-select"
                    value={startPoint}
                    onChange={(e) => setStartPoint(e.target.value)}
                  >
                    {items.map((b) => (
                      <option key={b.name} value={b.name}>
                        {b.name} ({b.commit.slice(0, 8)})
                      </option>
                    ))}
                  </select>
                </div>
                <Checkbox
                  checked={checkoutAfter}
                  onChange={(e) => setCheckoutAfter(e.target.checked)}
                >
                  创建后立即切换到该分支
                </Checkbox>
              </div>
            </Modal>

            <Modal
              title="安全删除本地分支"
              open={!!deleteTarget}
              okText="确认安全删除"
              okButtonProps={{ danger: true }}
              cancelText="取消"
              confirmLoading={deleteBusy}
              onOk={() => void handleDelete()}
              onCancel={() => {
                if (!deleteBusy) setDeleteTarget(null);
              }}
              destroyOnHidden
            >
              <div className="git-modal-form">
                {deleteHint && (
                  <Alert showIcon type="warning" message={deleteHint} />
                )}
                <p>
                  确定要删除分支 <strong>{deleteTarget?.name}</strong> 吗？
                </p>
                <small>
                  仅执行安全删除，只会删除已合并的分支；若存在未合并提交将被安全阻止，不会强删。
                </small>
              </div>
            </Modal>
          </>
        );
      }}
    </GitRead>
  );
}

function BranchCompareTab(
  props: BranchesAndRemotesProps & { reloadKey: number },
) {
  const { scope, memory, update, reloadKey } = props;
  return (
    <GitRead<Page<Branch>>
      key={reloadKey}
      url={gitUrl(scope, 'branches')}
    >
      {({ data: { items, truncated } }) => {
        if (items.length < 2) {
          return (
            <GitEmptyState
              action={
                <button
                  type="button"
                  onClick={() => update({ branchTab: 'local', scroll: 0 })}
                >
                  返回本地分支
                </button>
              }
            >
              至少需要两个本地分支才能对比
            </GitEmptyState>
          );
        }
        const right =
          items.find((b) => b.commit === memory.compare) ??
          items.find((b) => b.current) ??
          items[0];
        const left =
          items.find((b) => b.commit === memory.base) ??
          items.find((b) => b.name !== right.name) ??
          items[0];
        const select = (base: string, compare: string) =>
          update({
            base,
            compare,
            manifestCount: 0,
            selected: undefined,
            scroll: 0,
          });
        const field = (label: string, branch: Branch, isBase: boolean) => (
          <Dropdown
            trigger={['click']}
            menu={{
              items: items.map((item) => ({
                key: item.name,
                label:
                  (item.current ? '● ' : '') +
                  item.name +
                  ' · ' +
                  item.commit.slice(0, 8),
                onClick: () =>
                  select(
                    isBase ? item.commit : left.commit,
                    isBase ? right.commit : item.commit,
                  ),
              })),
            }}
          >
            <button
              type="button"
              title={branch.name}
              aria-label={label + '分支'}
            >
              <span className="git-compare-tag">{label}</span>
              <strong className="git-ellipsis">{branch.name}</strong>
              <code>{branch.commit.slice(0, 8)}</code>
            </button>
          </Dropdown>
        );
        return (
          <>
            <div
              className="git-compare-direction"
              data-testid="compare-direction"
            >
              <span className="git-ellipsis">
                {left.name} ← {right.name}
              </span>
            </div>
            <div className="git-branches">
              <div>
                {field('基准', left, true)}
                {field('对比', right, false)}
              </div>
              <button
                type="button"
                title="对调基准与对比分支"
                aria-label="对调分支"
                onClick={() => select(right.commit, left.commit)}
              >
                <SwapOutlined rotate={90} />
              </button>
            </div>
            {truncated && <div role="alert">分支较多，仅显示部分分支。</div>}
            {left.commit === right.commit ? (
              <GitEmptyState
                action={
                  <button
                    type="button"
                    onClick={() =>
                      update({ base: undefined, compare: undefined })
                    }
                  >
                    重置选择
                  </button>
                }
              >
                两个分支指向同一提交，暂无差异
              </GitEmptyState>
            ) : (
              <ManifestList
                key={left.commit + ':' + right.commit}
                {...props}
                from={left.commit}
                to={right.commit}
                onClose={() => update({ branchTab: 'local', scroll: 0 })}
              />
            )}
          </>
        );
      }}
    </GitRead>
  );
}

function RemotesTab({
  scope,
  canManage,
  reloadKey,
  onChanged,
}: {
  scope: ListProps['scope'];
  canManage: boolean;
  reloadKey: number;
  onChanged: () => void;
}) {
  const [editorMode, setEditorMode] = useState<'create' | 'edit' | null>(null);
  const [remoteName, setRemoteName] = useState('');
  const [fetchUrl, setFetchUrl] = useState('');
  const [pushUrl, setPushUrl] = useState('');
  const [redactedNotice, setRedactedNotice] = useState(false);
  const [saveBusy, setSaveBusy] = useState(false);
  const [formHint, setFormHint] = useState<string>();

  const [deleteTarget, setDeleteTarget] = useState<Remote | null>(null);
  const [deleteBusy, setDeleteBusy] = useState(false);
  const [deleteHint, setDeleteHint] = useState<string>();

  const openCreate = () => {
    setEditorMode('create');
    setRemoteName('');
    setFetchUrl('');
    setPushUrl('');
    setRedactedNotice(false);
    setFormHint(undefined);
  };

  const openEdit = (remote: Remote) => {
    const hiddenFetch = isRedactedUrl(remote.fetchUrl);
    const hiddenPush = !!remote.pushUrl && isRedactedUrl(remote.pushUrl);
    setEditorMode('edit');
    setRemoteName(remote.name);
    setFetchUrl(hiddenFetch ? '' : (remote.fetchUrl ?? ''));
    setPushUrl(hiddenPush ? '' : (remote.pushUrl ?? ''));
    setRedactedNotice(hiddenFetch || hiddenPush);
    setFormHint(undefined);
  };

  const handleSave = async () => {
    const trimmedName = remoteName.trim();
    if (editorMode === 'create' && !remoteNamePattern.test(trimmedName)) {
      setFormHint(
        '远程名称仅支持字母、数字、点、下划线和连字符，长度不超过 64 位。',
      );
      return;
    }
    const urlInvalid = validateRemoteUrlInput(fetchUrl);
    if (urlInvalid) {
      setFormHint(urlInvalid);
      return;
    }
    const trimmedPush = pushUrl.trim();
    if (trimmedPush) {
      const pushInvalid = validateRemoteUrlInput(trimmedPush);
      if (pushInvalid) {
        setFormHint(pushInvalid);
        return;
      }
    }
    setSaveBusy(true);
    setFormHint(undefined);
    try {
      const payload = {
        name: trimmedName,
        url: fetchUrl.trim(),
        pushUrl: trimmedPush || undefined,
      };
      if (editorMode === 'create') {
        await createRemoteApi(scope, payload);
        message.success('已添加远程仓库');
      } else {
        await updateRemoteApi(scope, payload);
        message.success('已更新远程地址');
      }
      setEditorMode(null);
      onChanged();
    } catch (caught) {
      setFormHint(gitErrorInfo(caught).text);
    } finally {
      setSaveBusy(false);
    }
  };

  const handleDelete = async () => {
    if (!deleteTarget || deleteBusy) return;
    setDeleteBusy(true);
    setDeleteHint(undefined);
    try {
      await deleteRemoteApi(scope, deleteTarget.name);
      message.success('已删除远程仓库配置');
      setDeleteTarget(null);
      onChanged();
    } catch (caught) {
      setDeleteHint(gitErrorInfo(caught).text);
    } finally {
      setDeleteBusy(false);
    }
  };

  return (
    <GitRead<Page<Remote>>
      key={reloadKey}
      url={gitUrl(scope, 'remotes')}
    >
      {({ data: { items, truncated } }) => (
        <>
          {canManage && (
            <div className="git-section-bar">
              <span className="git-section-summary">
                共 {items.length} 个远程配置
              </span>
              <button
                type="button"
                className="git-btn-primary"
                aria-label="添加远程仓库"
                onClick={openCreate}
              >
                <PlusOutlined /> 添加远程
              </button>
            </div>
          )}

          {truncated && (
            <div role="alert">远程配置较多，仅显示部分记录。</div>
          )}

          {items.length === 0 ? (
            <GitEmptyState
              action={
                canManage ? (
                  <button type="button" onClick={openCreate}>
                    添加远程仓库
                  </button>
                ) : (
                  <span>请联系管理员配置远程仓库</span>
                )
              }
            >
              当前仓库尚未配置远程地址
            </GitEmptyState>
          ) : (
            <ul className="git-card-list" aria-label="远程仓库列表">
              {items.map((remote) => {
                const repoSlug = remoteRepoSlug(remote);
                const hiddenFetch = isRedactedUrl(remote.fetchUrl);
                const showPush =
                  !!remote.pushUrl && remote.pushUrl !== remote.fetchUrl;
                const hiddenPush = showPush && isRedactedUrl(remote.pushUrl);
                return (
                  <li
                    key={remote.name}
                    className="git-card"
                  >
                    <div className="git-card-head">
                      <strong className="git-ellipsis" title={remote.name}>
                        <CloudOutlined /> {remote.name}
                      </strong>
                      {repoSlug && (
                        <span className="git-pill" data-tone="info" title={repoSlug}>
                          GitHub
                        </span>
                      )}
                      {remote.isDefaultGitHub && (
                        <span className="git-pill" data-tone="active">
                          默认
                        </span>
                      )}
                      {canManage && (
                        <div className="git-card-actions">
                          <button
                            type="button"
                            title={'编辑远程 ' + remote.name}
                            aria-label={'编辑远程 ' + remote.name}
                            onClick={() => openEdit(remote)}
                          >
                            <EditOutlined />
                          </button>
                          <button
                            type="button"
                            className="git-btn-danger"
                            title={'删除远程 ' + remote.name}
                            aria-label={'删除远程 ' + remote.name}
                            onClick={() => {
                              setDeleteHint(undefined);
                              setDeleteTarget(remote);
                            }}
                          >
                            <DeleteOutlined />
                          </button>
                        </div>
                      )}
                    </div>
                    <div className="git-remote-url">
                      <small>拉取</small>
                      {hiddenFetch ? (
                        <span className="git-muted-note">
                          包含敏感信息的地址已隐藏
                        </span>
                      ) : (
                        <>
                          <span
                            className="git-ellipsis"
                            title={remote.fetchUrl ?? undefined}
                          >
                            {remote.fetchUrl}
                          </span>
                          <Typography.Text
                            copyable={{
                              text: remote.fetchUrl ?? '',
                              tooltips: ['复制远程地址', '已复制'],
                            }}
                          />
                        </>
                      )}
                    </div>
                    {showPush && (
                      <div className="git-remote-url">
                        <small>推送</small>
                        {hiddenPush ? (
                          <span className="git-muted-note">
                            包含敏感信息的地址已隐藏
                          </span>
                        ) : (
                          <>
                            <span
                              className="git-ellipsis"
                              title={remote.pushUrl ?? undefined}
                            >
                              {remote.pushUrl}
                            </span>
                            <Typography.Text
                              copyable={{
                                text: remote.pushUrl ?? '',
                                tooltips: ['复制推送地址', '已复制'],
                              }}
                            />
                          </>
                        )}
                      </div>
                    )}
                  </li>
                );
              })}
            </ul>
          )}

          <Modal
            title={editorMode === 'create' ? '添加远程仓库' : '修改远程仓库地址'}
            open={!!editorMode}
            okText={editorMode === 'create' ? '添加' : '保存'}
            cancelText="取消"
            confirmLoading={saveBusy}
            onOk={() => void handleSave()}
            onCancel={() => {
              if (!saveBusy) setEditorMode(null);
            }}
            destroyOnHidden
          >
            <div className="git-modal-form">
              <Alert
                showIcon
                type="info"
                message="仅支持 HTTPS、SSH 或 git@ 格式地址，请勿填入账号密码或访问令牌。"
              />
              {redactedNotice && (
                <Alert
                  showIcon
                  type="warning"
                  message="原地址含敏感凭据已被隐藏，请重新填写不含凭据的仓库地址。"
                />
              )}
              {formHint && (
                <Alert showIcon type="warning" message={formHint} />
              )}
              <div className="git-field">
                <label htmlFor="git-remote-name">远程名称</label>
                <Input
                  id="git-remote-name"
                  aria-label="远程名称"
                  placeholder="例如 origin 或 upstream"
                  disabled={editorMode === 'edit'}
                  value={remoteName}
                  onChange={(e) => {
                    setRemoteName(e.target.value);
                    if (formHint) setFormHint(undefined);
                  }}
                />
              </div>
              <div className="git-field">
                <label htmlFor="git-remote-url">仓库地址</label>
                <Input
                  id="git-remote-url"
                  aria-label="仓库地址"
                  placeholder="https://github.com/org/repo.git 或 git@github.com:org/repo.git"
                  value={fetchUrl}
                  onChange={(e) => {
                    setFetchUrl(e.target.value);
                    if (formHint) setFormHint(undefined);
                  }}
                />
              </div>
              <div className="git-field">
                <label htmlFor="git-remote-push-url">推送地址（可选）</label>
                <Input
                  id="git-remote-push-url"
                  aria-label="推送地址"
                  placeholder="留空则与仓库地址一致"
                  value={pushUrl}
                  onChange={(e) => {
                    setPushUrl(e.target.value);
                    if (formHint) setFormHint(undefined);
                  }}
                />
              </div>
            </div>
          </Modal>

          <Modal
            title="删除远程仓库配置"
            open={!!deleteTarget}
            okText="确认删除"
            okButtonProps={{ danger: true }}
            cancelText="取消"
            confirmLoading={deleteBusy}
            onOk={() => void handleDelete()}
            onCancel={() => {
              if (!deleteBusy) setDeleteTarget(null);
            }}
            destroyOnHidden
          >
            <div className="git-modal-form">
              {deleteHint && (
                <Alert showIcon type="warning" message={deleteHint} />
              )}
              <p>
                确定要移除本地远程配置 <strong>{deleteTarget?.name}</strong> 吗？
              </p>
              <small>此操作仅删除本地仓库配置，不会影响远端代码库。</small>
            </div>
          </Modal>
        </>
      )}
    </GitRead>
  );
}
