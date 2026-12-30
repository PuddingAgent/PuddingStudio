import {
  ArrowDownOutlined,
  ArrowLeftOutlined,
  ArrowUpOutlined,
  ExportOutlined,
  LeftOutlined,
  PushpinOutlined,
  RightOutlined,
  MoreOutlined,
} from '@ant-design/icons';
import { Dropdown } from 'antd';
import type { editor } from 'monaco-editor';
import React, { useContext, useMemo, useRef, useState } from 'react';
import type {
  Comparison,
  GitDiffPageRequest,
  OpenDiff,
  Review,
} from './gitApi';
import { fileTarget, Stats } from './GitFileRow';
import { GitNavigationContext } from './GitNavigation';
import { GitEmptyState, PhysicalPath, useWidth } from './GitRead';
import { useCanWrite, useGitWrite } from './gitWrite';
import { LineNotes } from './LineNotes';
import { MonacoDiff } from './MonacoDiff';
import { type Anchor, filePatches, fragments } from './patch';

export type DiffProps = {
  target: GitDiffPageRequest;
  onOpen: OpenDiff;
  onPin?: () => void;
  onBack?: () => void;
  onPopOut?: () => void;
};

// Frozen deliveries have their own manifest and endpoint. Never substitute live paths.
export function DiffView({
  diff,
  review,
  retry,
  rootId,
  onPopOut,
}: {
  diff: Comparison;
  review: Review;
  retry: () => void;
  rootId?: string;
  onPopOut?: OpenDiff;
}) {
  const [index, select] = useState(0);
  const blocks = useMemo(() => filePatches(diff), [diff]);
  const path = diff.files[index];
  if (!rootId || !path)
    return (
      <GitEmptyState
        action={
          <button type="button" onClick={retry}>
            重新读取快照
          </button>
        }
      >
        {diff.truncated
          ? '文件清单已截断，请在本机核对交付版本。'
          : '没有可显示的内容差异，可选择其他版本。'}
      </GitEmptyState>
    );
  const target: GitDiffPageRequest = {
    workspaceId: review.workspaceId,
    rootId,
    path,
    mode: 'delivery',
    review,
    baseCommit: diff.baseCommit,
    headCommit: diff.headCommit,
    siblingFiles: diff.files.map((path) => ({ path })),
  };
  return (
    <div className="git-detail">
      <DiffContent
        key={path}
        target={target}
        diff={diff}
        index={index}
        patch={blocks[index]}
        onPopOut={onPopOut ? () => onPopOut(target) : undefined}
        onOpen={(next) => select(diff.files.indexOf(next.path))}
      />
    </div>
  );
}

const layoutKey = 'pudding.git.inline';
function inlinePreference() {
  try {
    return localStorage.getItem(layoutKey) === 'true';
  } catch {
    return false;
  }
}

export function DiffContent({
  target,
  onOpen,
  onPin,
  onBack,
  onPopOut,
  diff,
  index,
  patch,
}: DiffProps & {
  diff: Comparison;
  index: number;
  patch?: string;
}) {
  const { path, review, mode, siblingFiles: files = [] } = target;
  const { ref, width } = useWidth();
  const [inline, setInline] = useState(inlinePreference);
  const [anchor, select] = useState<Anchor>();
  const navigation = useContext(GitNavigationContext);
  const editorRef = useRef<editor.IStandaloneDiffEditor>(null);
  const hunks = useMemo(() => (patch ? fragments(patch) : []), [patch]);
  const cursor = files.findIndex((f) => f.path === path);
  const file = files[cursor];
  const status = diff.fileStatus ?? target.fileStatus;
  const physical = diff.physicalPaths?.[index];
  const wide = !width || width >= 760;
  const move = (offset: number) => {
    const next = files[cursor + offset];
    if (next) onOpen(fileTarget({ ...target, preview: true }, next));
  };
  const switchMode = (mode: GitDiffPageRequest['mode']) =>
    onOpen({ ...target, mode, preview: true });
  const live = ['working-tree', 'unstaged', 'staged'].includes(mode);
  const binary =
    diff.binary || (!hunks.length && patch?.includes('Binary files '));
  const canStage = useCanWrite(
    target,
    !navigation || navigation.readOnly || !(live || mode === 'untracked'),
  );
  const { busy, write } = useGitWrite(target, () => navigation?.refresh());
  const stats = useMemo(() => {
    if (!patch || diff.truncated || !hunks.length) return file;
    if (file?.additions != null && file.deletions != null) return file;
    let additions = 0,
      deletions = 0;
    for (const line of patch.slice(patch.indexOf('@@ ')).split('\n')) {
      if (line.startsWith('+')) additions++;
      if (line.startsWith('-')) deletions++;
    }
    return { path, additions, deletions };
  }, [patch, diff.truncated, hunks, file, path]);
  const title = [diff.originalPath || target.originalPath, path]
    .filter(Boolean)
    .join(' → ');
  const actions = [
    ...(canStage && status && index >= 0
      ? [
          {
            key: 'stage',
            label: mode === 'staged' ? '取消暂存' : '暂存此文件',
            disabled: busy,
            onClick: () =>
              void write(mode === 'staged' ? 'unstage' : 'stage', {
                paths:
                  status === 'R' && diff.originalPath
                    ? [diff.originalPath, path]
                    : [path],
              }),
          },
        ]
      : []),
    ...(live
      ? (
          [
            ['working-tree', '全部改动'],
            ['staged', '已暂存'],
            ['unstaged', '未暂存'],
          ] as const
        ).map(([key, label]) => ({
          key,
          label,
          disabled: mode === key,
          onClick: () => switchMode(key),
        }))
      : []),
    ...(navigation?.quote && patch && !diff.truncated && !binary
      ? [
          {
            key: 'quote',
            label: '引用改动到对话',
            onClick: () => navigation.quote?.(target, patch),
          },
        ]
      : []),
    ...(navigation && !target.worktreeId && mode !== 'delivery'
      ? [
          {
            key: 'open',
            label: '查看当前文件原文',
            onClick: () => navigation.showFile(target),
          },
        ]
      : []),
  ];
  return (
    <div className="git-reader" ref={ref}>
      <div className="git-toolbar">
        {onBack && (
          <button
            type="button"
            title="返回变更列表"
            aria-label="返回变更列表"
            onClick={onBack}
          >
            <ArrowLeftOutlined />
          </button>
        )}
        {status && (
          <b className="git-status" data-status={status}>
            {status}
          </b>
        )}
        <span className="git-ellipsis git-title" title={title}>
          {path}
        </span>
        <PhysicalPath path={physical} />
        <Stats file={stats} />
        {wide && (
          <button
            type="button"
            aria-label="切换行内或并排"
            onClick={() => {
              setInline(!inline);
              try {
                localStorage.setItem(layoutKey, String(!inline));
              } catch {
                /* 会话内生效 */
              }
            }}
          >
            {inline ? '并排' : '行内'}
          </button>
        )}
        {!!hunks.length && (
          <>
            <button
              type="button"
              aria-label="上一处改动"
              title="上一处改动"
              onClick={() => editorRef.current?.goToDiff('previous')}
            >
              <ArrowUpOutlined />
            </button>
            <button
              type="button"
              aria-label="下一处改动"
              title="下一处改动"
              onClick={() => editorRef.current?.goToDiff('next')}
            >
              <ArrowDownOutlined />
            </button>
          </>
        )}
        {files.length > 1 && (
          <>
            <button
              type="button"
              aria-label="上一文件"
              title="上一文件"
              disabled={cursor <= 0}
              onClick={() => move(-1)}
            >
              <LeftOutlined />
            </button>
            <small>
              {cursor + 1}/{files.length}
            </small>
            <button
              type="button"
              aria-label="下一文件"
              title="下一文件"
              disabled={cursor < 0 || cursor >= files.length - 1}
              onClick={() => move(1)}
            >
              <RightOutlined />
            </button>
          </>
        )}
        {onPin && (
          <button
            type="button"
            title="固定标签"
            aria-label="固定标签"
            onClick={onPin}
          >
            <PushpinOutlined />
          </button>
        )}
        {onPopOut && (
          <button
            type="button"
            title="在标签页展开"
            aria-label="在标签页展开"
            onClick={onPopOut}
          >
            <ExportOutlined />
          </button>
        )}
        {!!actions.length && (
          <Dropdown trigger={['click']} menu={{ items: actions }}>
            <button type="button" title="更多操作" aria-label="更多操作">
              <MoreOutlined />
            </button>
          </Dropdown>
        )}
      </div>
      {diff.truncated && (
        <div role="alert">补丁已截断，完整改动请在本机核对。仍可切换文件。</div>
      )}
      {review && (
        <small>
          锁定交付快照 ·{' '}
          {review.previous
            ? '第 ' + review.previous.revision + ' 轮'
            : '交付基线'}{' '}
          → 第 {review.delivery.revision} 轮
        </small>
      )}
      {hunks.length && !binary ? (
        <MonacoDiff
          {...{ hunks, path, editorRef }}
          sideBySide={wide && !inline}
          onSelect={select}
        />
      ) : (
        <GitEmptyState
          action={
            onBack ? (
              <button type="button" onClick={onBack}>
                返回列表
              </button>
            ) : (
              <button
                type="button"
                onClick={() => navigator.clipboard.writeText(path)}
              >
                复制相对路径
              </button>
            )
          }
        >
          {binary
            ? '二进制文件无法显示文本差异，请在本机查看。'
            : patch
              ? '没有完整的文本片段，请查看原始改动。'
              : '当前范围没有可显示的文本差异。'}
        </GitEmptyState>
      )}
      {patch && (
        <details className="git-raw">
          <summary>查看原始改动</summary>
          <pre>{patch}</pre>
        </details>
      )}
      {review && !!hunks.length && !binary && (
        <div className="git-notes">
          <LineNotes {...{ path, review, anchor }} />
        </div>
      )}
    </div>
  );
}
