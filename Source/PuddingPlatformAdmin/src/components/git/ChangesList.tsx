import {
  CheckCircleOutlined,
  MinusOutlined,
  PlusOutlined,
  RightOutlined,
  UnorderedListOutlined,
  ApartmentOutlined,
  ExportOutlined,
} from '@ant-design/icons';
import React, { useContext, useState } from 'react';
import type { Change, DiffFile, GitDiffPageRequest, Status } from './gitApi';
import { FileRows, fileTarget } from './GitFileRow';
import { GitEmptyState } from './GitRead';
import { GitNavigationContext } from './GitNavigation';
import type { ListProps } from './GitConsoleTypes';
import { useGitWrite } from './gitWrite';

const groups = [
  ['staged', '已暂存的更改'],
  ['unstaged', '更改'],
  ['untracked', '未跟踪'],
] as const;
type Group = (typeof groups)[number][0];

export function groupChanges(changes: Change[]) {
  const result: Record<Group, DiffFile[]> = {
    staged: [],
    unstaged: [],
    untracked: [],
  };
  for (const file of changes) {
    const { index, workingTree } = file;
    if (index === '?') result.untracked.push({ ...file, status: '?' });
    else if (
      ['DD', 'AU', 'UD', 'UA', 'DU', 'AA', 'UU'].includes(index + workingTree)
    )
      result.unstaged.push({ ...file, status: 'U' });
    else {
      if (index && index !== '.')
        result.staged.push({ ...file, status: index });
      if (workingTree && workingTree !== '.')
        result.unstaged.push({ ...file, status: workingTree });
    }
  }
  return result;
}

export function ChangesList({
  scope,
  open,
  memory,
  update,
  status,
  refresh,
  canWrite,
}: ListProps & { status: Status; refresh: () => void; canWrite: boolean }) {
  const { filter = '', tree, collapsed = [] } = memory;
  const navigation = useContext(GitNavigationContext);
  const [note, setNote] = useState('');
  const { busy, write } = useGitWrite(scope, refresh);
  const changes = groupChanges(status.changes);
  const count = changes.staged.length;
  const submit = () => {
    if (note.trim() && count && !busy)
      void write('commit', { message: note.trim() });
  };
  if (!status.changes.length && !status.truncated)
    return (
      <GitEmptyState
        action={
          <>
            <button
              type="button"
              onClick={() => update({ section: 'history', scroll: 0 })}
            >
              查看提交历史
            </button>
            <button
              type="button"
              onClick={() => update({ section: 'trees', scroll: 0 })}
            >
              切换工作树
            </button>
          </>
        }
      >
        <CheckCircleOutlined /> 工作区干净，暂无未提交改动
      </GitEmptyState>
    );
  const visible = groups.map(([mode, label]) => ({
    mode,
    label,
    files: changes[mode].filter((f) =>
      f.path.toLowerCase().includes(filter.trim().toLowerCase()),
    ),
  }));
  return (
    <>
      {canWrite && status.changes.length > 0 && (
        <div className="git-commit">
          <textarea
            rows={2}
            aria-label="提交说明"
            placeholder="输入提交说明（Ctrl+Enter 提交）"
            value={note}
            onChange={(e) => setNote(e.target.value)}
            onKeyDown={(e) => {
              if (e.ctrlKey && e.key === 'Enter') submit();
            }}
          />
          <button
            type="button"
            disabled={!count || !note.trim() || busy}
            onClick={submit}
          >
            {count ? '提交已暂存的 ' + count + ' 个文件' : '先暂存文件后再提交'}
          </button>
        </div>
      )}
      <div className="git-tools">
        <input
          type="search"
          placeholder="过滤文件…"
          aria-label="过滤文件"
          value={filter}
          onChange={(e) => update({ filter: e.target.value, scroll: 0 })}
        />
        <button
          type="button"
          title={tree ? '切换到列表' : '切换到目录树'}
          aria-label={tree ? '切换到列表' : '切换到目录树'}
          onClick={() => update({ tree: !tree })}
        >
          {tree ? <UnorderedListOutlined /> : <ApartmentOutlined />}
        </button>
      </div>
      {status.truncated && (
        <div role="alert">仓库文件较多，列表已截断。请在本机核对其余文件。</div>
      )}
      {filter && !visible.some((g) => g.files.length) && (
        <GitEmptyState
          action={
            <button type="button" onClick={() => update({ filter: '' })}>
              清空筛选
            </button>
          }
        >
          没有匹配的文件
        </GitEmptyState>
      )}
      {visible.map(({ mode, label, files }) => {
        if (!files.length) return null;
        const hidden = collapsed.includes(mode);
        const target: Omit<GitDiffPageRequest, 'path'> = {
          ...scope,
          mode,
          siblingFiles: files.map(({ path, status, originalPath }) => ({
            path,
            status,
            originalPath,
          })),
        };
        const stage = (items: DiffFile[], batch = false) => {
          if (!canWrite) return null;
          const unstage = mode === 'staged';
          const paths = [
            ...new Set(
              items.flatMap((f) =>
                f.originalPath && f.status === 'R'
                  ? [f.originalPath, f.path]
                  : [f.path],
              ),
            ),
          ];
          if (paths.length > 200) return null;
          const title =
            (unstage ? '取消暂存' : '暂存') +
            (batch ? '本组 ' + items.length + ' 个文件' : ' ' + items[0].path);
          return (
            <button
              type="button"
              disabled={busy}
              title={title}
              aria-label={title}
              onClick={() =>
                void write(unstage ? 'unstage' : 'stage', { paths })
              }
            >
              {unstage ? <MinusOutlined /> : <PlusOutlined />}
            </button>
          );
        };
        return (
          <div key={mode}>
            <div className="git-group">
              <button
                type="button"
                aria-expanded={!hidden}
                onClick={() =>
                  update({
                    collapsed: hidden
                      ? collapsed.filter((c) => c !== mode)
                      : [...collapsed, mode],
                  })
                }
              >
                <RightOutlined />
                {label}
                <small>{files.length}</small>
              </button>
              {stage(files, true)}
            </div>
            {!hidden && (
              <FileRows
                files={files}
                open={open}
                target={target}
                tree={tree}
                selected={memory.selected}
                actions={(file) => (
                  <div className="git-actions">
                    {stage([file])}
                    {navigation && !scope.worktreeId && file.status !== 'D' && (
                      <button
                        type="button"
                        title="查看原文"
                        aria-label={'查看原文 ' + file.path}
                        onClick={() =>
                          navigation.showFile(fileTarget(target, file))
                        }
                      >
                        <ExportOutlined />
                      </button>
                    )}
                  </div>
                )}
              />
            )}
          </div>
        );
      })}
    </>
  );
}
