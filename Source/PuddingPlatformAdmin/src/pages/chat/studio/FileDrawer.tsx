import {
  CloseOutlined,
  FileOutlined,
  FolderFilled,
  FolderOpenFilled,
  PlusOutlined,
  ReloadOutlined,
  SearchOutlined,
} from '@ant-design/icons';
import { Button, Input, message } from 'antd';
import React, { useEffect, useRef, useState } from 'react';
import {
  addDirectoryToContext,
  addFileToContext,
  type Confirm,
} from '../references/addToContext';
import {
  detectShape,
  fileError,
  FileApiError,
  listDirectory,
  LINE_LIMIT,
  readLines,
  type FileEntry,
  type DirectoryListing,
} from '../references/fileTreeApi';
import { formatSize } from '../references/referenceDrafts';
import type { ResourceRef } from '../references/resourceRef';
import { useStudio } from './StudioContext';

type Folder = { path: string; rootId?: string };
type TreeProps = {
  folder: Folder;
  filter?: string;
  depth: number;
  select: (folder: Folder) => void;
  open: (entry: FileEntry, tab: boolean) => void;
  add: (ref: ResourceRef) => void;
  onRoot?: (id: string) => void;
};

// 每层独立分页，折叠、刷新或切换筛选时取消旧请求。
function Tree({ folder, filter, depth, select, open, add, onRoot }: TreeProps) {
  const { workspaceId, setShape } = useStudio()!;
  const { path, rootId } = folder;
  const boundRoot = useRef(rootId);
  const [page, setPage] = useState<DirectoryListing>();
  const [expanded, setExpanded] = useState(new Set<string>());
  const [offset, setOffset] = useState(0);
  const [attempt, retry] = useState(0);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    setLoading(true);
    setError('');
    listDirectory(workspaceId, path, {
      rootId: boundRoot.current,
      filter,
      offset,
      signal,
    })
      .then((data) => {
        if (signal.aborted) return;
        boundRoot.current = data.rootId;
        onRoot?.(data.rootId);
        setPage((previous) =>
          offset && previous
            ? { ...data, items: [...previous.items, ...data.items] }
            : data,
        );
        if (detectShape(data.items) === 'code') setShape('code');
        else if (!path && !offset && !filter) setShape('docs');
      })
      .catch((err) => {
        if (signal.aborted) return;
        setError(fileError(err));
        if (err instanceof FileApiError && err.status === 503)
          setShape('unbound');
      })
      .finally(() => {
        if (!signal.aborted) setLoading(false);
      });
    return () => controller.abort();
  }, [workspaceId, path, rootId, filter, offset, attempt, setShape]);
  return (
    <ul
      role={depth ? 'group' : 'tree'}
      aria-label={depth ? undefined : '工作区文件'}
    >
      {page?.items.map((entry) => {
        const dir = entry.isDirectory;
        const child = { path: entry.path, rootId: page.rootId };
        const ref: ResourceRef | null | undefined = dir
          ? {
              workspaceId,
              rootId: page.rootId,
              stableId: entry.path,
              resourceType: 'directory',
            }
          : entry.resourceRef;
        const visible = expanded.has(entry.path);
        return (
          <li
            key={entry.path}
            role="treeitem"
            aria-expanded={dir ? visible : undefined}
            aria-level={depth + 1}
            className="ps-file-row"
          >
            <div style={{ paddingLeft: 8 + Math.min(depth, 7) * 14 }}>
              <button
                type="button"
                className="ps-file-main"
                title={[
                  entry.path,
                  entry.mtime && new Date(entry.mtime).toLocaleString(),
                ]
                  .filter(Boolean)
                  .join(' · ')}
                onClick={() => {
                  if (!dir) return open(entry, false);
                  const next = new Set(expanded);
                  if (visible) next.delete(entry.path);
                  else next.add(entry.path);
                  setExpanded(next);
                  select(visible ? { path, rootId: page.rootId } : child);
                }}
                onDoubleClick={() => !dir && open(entry, true)}
              >
                {dir ? (
                  visible ? (
                    <FolderOpenFilled />
                  ) : (
                    <FolderFilled />
                  )
                ) : (
                  <FileOutlined />
                )}
                <span>{entry.name}</span>
                {!dir && typeof entry.size === 'number' && (
                  <small>{formatSize(entry.size)}</small>
                )}
              </button>
              {ref && (dir || entry.canReadLines) && (
                <button
                  type="button"
                  className="ps-file-add"
                  aria-label={`添加到对话 ${entry.name}`}
                  title="添加到对话"
                  onClick={() => add(ref)}
                >
                  <PlusOutlined />
                </button>
              )}
            </div>
            {visible && (
              <Tree
                folder={child}
                depth={depth + 1}
                select={select}
                open={open}
                add={add}
              />
            )}
          </li>
        );
      })}
      {loading ? (
        <li className="ps-file-hint">正在加载目录…</li>
      ) : error ? (
        <li className="ps-files-empty" role="alert">
          {error}
          <Button type="link" size="small" onClick={() => retry((n) => n + 1)}>
            重试
          </Button>
        </li>
      ) : !page?.items.length ? (
        <li className="ps-file-hint">
          {filter
            ? '本层没有匹配项，请清除筛选或更换关键词'
            : '目录为空，可刷新查看变化'}
        </li>
      ) : (
        page.nextOffset != null && (
          <li>
            <Button
              size="small"
              type="link"
              onClick={() => setOffset(page.nextOffset!)}
            >
              加载更多
            </Button>
          </li>
        )
      )}
    </ul>
  );
}

export function FileDrawer({
  narrow,
  confirm,
}: {
  narrow: boolean;
  confirm?: Confirm;
}) {
  const studio = useStudio()!;
  const root = useRef<string | undefined>(studio.directory?.rootId);
  const [query, setQuery] = useState('');
  const [filter, setFilter] = useState('');
  const [folder, select] = useState<Folder>(studio.directory ?? { path: '' });
  const [revision, refresh] = useState(0);
  const pending = useRef<AbortController | null>(null);
  useEffect(() => () => pending.current?.abort(), [studio.referenceScope]);
  useEffect(() => {
    const timer = setTimeout(() => setFilter(query.trim()), 200);
    return () => clearTimeout(timer);
  }, [query]);
  const active = filter
    ? { ...folder, rootId: folder.rootId ?? root.current }
    : (studio.directory ?? { path: '' });
  const open = (entry: FileEntry, tab: boolean) => {
    if (narrow) studio.setFilesOpen(false);
    const target = {
      path: entry.path,
      ref: entry.resourceRef ?? undefined,
      canPreview: entry.canPreview,
    };
    if (tab) studio.openResource(target);
    else studio.openSide(target);
  };
  const add = async (ref: ResourceRef) => {
    pending.current?.abort();
    pending.current = new AbortController();
    const { signal } = pending.current;
    const host = {
      workspaceId: studio.workspaceId,
      scope: studio.referenceScope,
      references: studio.references,
      confirm,
    };
    try {
      let result;
      if (ref.resourceType === 'directory')
        result = await addDirectoryToContext(host, ref, signal);
      else {
        const data = await readLines(ref, 1, LINE_LIMIT, signal);
        if (signal.aborted) return;
        if (data.totalLines > data.endLine) {
          studio.openSide({ path: ref.stableId, ref });
          if (narrow) studio.setFilesOpen(false);
          message.info('文件超过 500 行，请在预览中选择需要的行段');
          return;
        }
        result = await addFileToContext(host, { ref, content: data.content });
      }
      if (signal.aborted) return;
      if (result.status === 'added')
        message.success('已添加到对话草稿，尚未发送');
      if (result.status === 'duplicate') message.info('这条引用已经在草稿里');
      if (result.status === 'failed') message.error(result.reason);
      if (narrow && result.status === 'added') studio.setFilesOpen(false);
    } catch (error) {
      if (!signal.aborted) message.error(fileError(error));
    }
  };
  return (
    <aside
      className="ps-files"
      data-narrow={narrow}
      aria-label="文件抽屉"
      data-testid="file-drawer"
    >
      <header>
        <strong>文件</strong>
        <Button
          type="text"
          size="small"
          icon={<ReloadOutlined />}
          aria-label="刷新文件列表"
          onClick={() => {
            root.current = undefined;
            studio.setDirectory(undefined);
            select({ path: '' });
            setQuery('');
            setFilter('');
            refresh((n) => n + 1);
          }}
        />
        <Button
          type="text"
          size="small"
          icon={<CloseOutlined />}
          aria-label="关闭文件抽屉"
          onClick={() => studio.setFilesOpen(false)}
        />
      </header>
      <Input
        allowClear
        size="small"
        prefix={<SearchOutlined />}
        placeholder="按文件名过滤"
        aria-label="按文件名过滤"
        maxLength={128}
        value={query}
        onChange={(e) => setQuery(e.target.value)}
      />
      <div className="ps-file-hint" style={{ overflowWrap: 'anywhere' }}>
        筛选范围 · {folder.path || '根目录'}
        {(folder.path || filter) && (
          <Button
            type="link"
            size="small"
            onClick={() => {
              studio.setDirectory(undefined);
              select({ path: '' });
              setQuery('');
              setFilter('');
            }}
          >
            返回根目录
          </Button>
        )}
      </div>
      <div className="ps-files-body">
        <Tree
          onRoot={(id) => {
            root.current = id;
          }}
          key={JSON.stringify([active.path, filter, revision])}
          folder={active}
          filter={filter || undefined}
          depth={0}
          select={(f) => {
            if (!filter) select(f);
          }}
          open={open}
          add={(ref) => void add(ref)}
        />
      </div>
    </aside>
  );
}
