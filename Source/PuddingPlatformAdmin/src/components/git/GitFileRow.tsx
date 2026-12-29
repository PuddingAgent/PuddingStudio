import { FileOutlined, FolderOutlined, RightOutlined } from '@ant-design/icons';
import React from 'react';
import type { DiffFile, GitDiffPageRequest, OpenDiff } from './gitApi';

type Props = {
  files: DiffFile[];
  target: Omit<GitDiffPageRequest, 'path'>;
  open: OpenDiff;
  selected?: GitDiffPageRequest;
  tree?: boolean;
  actions?: (file: DiffFile) => React.ReactNode;
};
export function fileTarget(
  target: Props['target'],
  file: DiffFile,
): GitDiffPageRequest {
  return {
    ...target,
    path: file.path,
    originalPath: file.originalPath,
    fileStatus: file.status,
  };
}

const labels: Record<string, string> = {
  M: '修改',
  D: '删除',
  A: '新增',
  R: '重命名',
  C: '复制',
  U: '冲突',
  T: '类型变化',
  '?': '未跟踪',
};

export function Stats({ file }: { file?: DiffFile }) {
  if (!file || file.binary || file.additions == null || file.deletions == null)
    return null;
  return (
    <small className="git-stats">
      <span data-status="A">+{file.additions}</span>{' '}
      <span data-status="D">−{file.deletions}</span>
    </small>
  );
}

function GitFileRow({
  file,
  props,
  depth,
}: {
  file: DiffFile;
  props: Props;
  depth: number;
}) {
  const { tree, selected, target, open, actions } = props;
  const at = file.path.lastIndexOf('/');
  const parent = at < 0 ? '' : file.path.slice(0, at);
  const name = file.path.slice(at + 1);
  const title = [file.originalPath, file.path].filter(Boolean).join(' → ');
  const status = file.status || 'M';
  const active =
    selected?.path === file.path &&
    selected.mode === target.mode &&
    selected.headCommit === target.headCommit &&
    selected.baseCommit === target.baseCommit;
  const show = (preview: boolean) =>
    open(fileTarget({ ...target, preview }, file));
  return (
    <div
      className="git-file"
      data-active={active}
      style={{ paddingInlineStart: 6 + Math.min(depth, 6) * 10 }}
    >
      <button
        type="button"
        className="git-file-main"
        title={title}
        aria-label={(labels[status] || status) + ' · ' + title}
        aria-current={active}
        onClick={() => show(true)}
        onDoubleClick={() => show(false)}
        onKeyDown={(e) => {
          if (e.key !== 'ArrowUp' && e.key !== 'ArrowDown') return;
          const list = e.currentTarget.closest('.git-list');
          if (!list) return;
          e.preventDefault();
          const rows = Array.from(
            list.querySelectorAll<HTMLButtonElement>('.git-file-main'),
          ).filter((row) => !row.closest('details:not([open])'));
          const next =
            rows[
              rows.indexOf(e.currentTarget) + (e.key === 'ArrowUp' ? -1 : 1)
            ];
          next?.focus();
          next?.click();
        }}
      >
        <FileOutlined />
        <span className="git-ellipsis">{name}</span>
        {!tree && parent && <small className="git-ellipsis">{parent}</small>}
        <Stats file={file} />
      </button>
      {actions?.(file)}
      <b className="git-status" data-status={status}>
        {status}
      </b>
    </div>
  );
}

export function FileRows(props: Props) {
  const render = (file: DiffFile, depth: number) => (
    <GitFileRow key={file.path} file={file} props={props} depth={depth} />
  );
  if (!props.tree) return <>{props.files.map((file) => render(file, 0))}</>;
  type Folder = { dirs: Map<string, Folder>; files: DiffFile[] };
  const root: Folder = { dirs: new Map(), files: [] };
  for (const file of props.files) {
    let node = root;
    for (const part of file.path.split('/').slice(0, -1)) {
      const child: Folder = node.dirs.get(part) ?? {
        dirs: new Map(),
        files: [],
      };
      node.dirs.set(part, child);
      node = child;
    }
    node.files.push(file);
  }
  const folder = (node: Folder, depth: number): React.ReactNode => (
    <>
      {Array.from(node.dirs, ([name, child]) => (
        <details key={name} open>
          <summary style={{ paddingInlineStart: Math.min(depth, 6) * 10 + 4 }}>
            <RightOutlined />
            <FolderOutlined />
            <span className="git-ellipsis" title={name}>
              {name}
            </span>
          </summary>
          {folder(child, depth + 1)}
        </details>
      ))}
      {node.files.map((file) => render(file, depth))}
    </>
  );
  return <>{folder(root, 0)}</>;
}
