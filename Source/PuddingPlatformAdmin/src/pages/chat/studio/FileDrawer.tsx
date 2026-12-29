import {
  CloseOutlined,
  DownloadOutlined,
  ExpandOutlined,
  CompressOutlined,
  FileOutlined,
  FolderFilled,
  FolderOpenFilled,
  LoadingOutlined,
  PlusOutlined,
  ReloadOutlined,
  SearchOutlined,
} from '@ant-design/icons';
import { Button, Dropdown, Input, message, Segmented } from 'antd';
import React, { useEffect, useRef, useState } from 'react';
import { GitView } from '@/components/git/GitButton';
import { useDeliverableDownload } from '../documents/downloadFile';
import {
  type AddResult,
  addDirectoryToContext,
  addFileToContext,
  type Confirm,
} from '../references/addToContext';
import {
  type DirectoryListing,
  detectShape,
  FileApiError,
  type FileEntry,
  fileError,
  LINE_LIMIT,
  listDirectory,
  readLines,
} from '../references/fileTreeApi';
import { formatSize } from '../references/referenceDrafts';
import type { ResourceRef } from '../references/resourceRef';
import { getAgentName } from '../utils/chatStateUtils';
import { useStudio } from './StudioContext';

type Folder = { path: string; rootId?: string };
type TreeProps = {
  narrow: boolean;
  folder: Folder;
  filter?: string;
  depth: number;
  select: (folder: Folder) => void;
  open: (entry: FileEntry, tab: boolean) => void;
  add: (ref: ResourceRef) => void;
  onRoot?: (id: string) => void;
};

function FileRow({
  workspaceId,
  rootId,
  entry,
  depth,
  narrow,
  open,
  add,
  children,
}: Pick<TreeProps, 'open' | 'add' | 'depth' | 'narrow'> & {
  workspaceId: string;
  rootId: string;
  entry: FileEntry;
  children: React.ReactNode;
}) {
  const { downloading, download } = useDeliverableDownload(
    workspaceId,
    entry.path,
    entry.name,
    rootId,
    entry.isDirectory,
  );
  const label = entry.isDirectory ? '打包下载' : '下载';
  const row = (
    <div style={{ paddingLeft: 8 + Math.min(depth, 7) * 14 }}>
      {children}
      <button
        type="button"
        className="ps-file-add"
        aria-label={`${label} ${entry.name}`}
        title={label}
        disabled={downloading}
        style={{ opacity: narrow || downloading ? 1 : undefined }}
        onClick={download}
      >
        {downloading ? <LoadingOutlined /> : <DownloadOutlined />}
      </button>
    </div>
  );
  if (entry.isDirectory) return row;
  const ref = entry.canReadLines && entry.resourceRef;
  return (
    <Dropdown
      trigger={['contextMenu']}
      menu={{
        items: [
          { key: 'preview', label: '预览' },
          { key: 'tab', label: '在新标签页打开' },
          {
            key: 'download',
            label: '下载文件',
            icon: <DownloadOutlined />,
            disabled: downloading,
          },
          { key: 'copy', label: '复制相对路径' },
          ...(ref ? [{ key: 'add', label: '添加到对话' }] : []),
        ],
        onClick: async ({ key }) => {
          if (key === 'preview' || key === 'tab') open(entry, key === 'tab');
          if (key === 'download') await download();
          if (key === 'add' && ref) add(ref);
          if (key === 'copy') {
            try {
              await navigator.clipboard.writeText(entry.path);
              message.success('已复制相对路径');
            } catch {
              message.error('无法访问剪贴板，请允许复制后重试');
            }
          }
        },
      }}
    >
      {row}
    </Dropdown>
  );
}

// 每层独立分页，折叠、刷新或切换筛选时取消旧请求。
function Tree({
  narrow,
  folder,
  filter,
  depth,
  select,
  open,
  add,
  onRoot,
}: TreeProps) {
  const { workspaceId, setShape } = useStudio()!;
  const { path, rootId } = folder;
  const boundRoot = useRef(rootId);
  const [page, setPage] = useState<DirectoryListing>();
  const [expanded, setExpanded] = useState(new Set<string>());
  const [offset, setOffset] = useState(0);
  const [attempt, retry] = useState(0);
  const [loading, setLoading] = useState(true);
  const [failure, setFailure] = useState<FileApiError | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    setLoading(true);
    setFailure(null);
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
        setFailure(err instanceof FileApiError ? err : new FileApiError(0));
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
            tabIndex={-1}
            aria-expanded={dir ? visible : undefined}
            aria-level={depth + 1}
            className="ps-file-row"
          >
            <FileRow
              workspaceId={workspaceId}
              rootId={page.rootId}
              entry={entry}
              depth={depth}
              open={open}
              add={add}
              narrow={narrow}
            >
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
            </FileRow>
            {visible && (
              <Tree
                narrow={narrow}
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
      ) : failure ? (
        <li className="ps-files-empty" role="alert">
          {fileError(failure)}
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
  children,
  narrow,
  confirm,
}: {
  children?: React.ReactNode;
  narrow: boolean;
  confirm?: Confirm;
}) {
  const studio = useStudio()!;
  const root = useRef<string | undefined>(studio.directory?.rootId);
  const { git, setGit } = studio;
  const [expanded, expand] = useState(false);
  const gitProps = {
    workspaceId: studio.workspaceId,
    readOnly: studio.readOnly,
    agentName: (id: string) => {
      const agent = studio.agents.find((item) => item.agentId === id);
      return agent ? getAgentName(agent) : id;
    },
  };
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
      let result: AddResult;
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
      if (result.status === 'failed')
        message.error(
          ref.resourceType === 'directory'
            ? '无法添加这个目录，请刷新文件列表后重试'
            : '无法添加这份文件，请刷新文件列表后重新选择',
        );
      if (narrow && result.status === 'added') studio.setFilesOpen(false);
    } catch (error) {
      if (!signal.aborted) message.error(fileError(error));
    }
  };
  return (
    <aside
      className="ps-files"
      data-narrow={narrow}
      style={git && expanded ? {position:'absolute',inset:0,width:'100%',zIndex:8,margin:0} : undefined}
      aria-label="文件抽屉"
      data-testid="file-drawer"
    >
      {(!git || !expanded) && children}
      <header>
        <Segmented
          size="small"
          options={['文件', 'Git 仓库']}
          value={git ? 'Git 仓库' : '文件'}
          onChange={(tab) => {
            expand(false);
            setGit(tab === '文件' ? undefined : { rootId: root.current });
          }}
        />
        {git ? (
          <Button type="text" size="small" icon={expanded ? <CompressOutlined/> : <ExpandOutlined/>}
            title={expanded ? '还原仓库窗口' : '在大窗口查看仓库'}
            aria-label={expanded ? '还原仓库窗口' : '在大窗口查看仓库'}
            onClick={() => expand(!expanded)}/>
        ) : (
          <Button
            type="text"
            size="small"
            icon={<ReloadOutlined />}
            aria-label="刷新文件列表"
            onClick={() => {
              studio.gitConsoleState.current = {};
              root.current = undefined;
              studio.setDirectory(undefined);
              select({ path: '' });
              setQuery('');
              setFilter('');
              refresh((n) => n + 1);
            }}
          />
        )}
        <Button
          type="text"
          size="small"
          icon={<CloseOutlined />}
          aria-label="关闭文件抽屉"
          onClick={() => studio.setFilesOpen(false)}
        />
      </header>
      {git && (
        <div className="ps-files-body" style={{display:'flex', overflow:'hidden'}}>
          <React.Suspense fallback="正在打开仓库…">
            <GitView {...gitProps} rootId={git.rootId}
              memory={studio.gitConsoleState}
              onOpen={(target) => {
                studio.openGitDiff(target);
                if(narrow || expanded) studio.setFilesOpen(false);
              }}
            />
          </React.Suspense>
        </div>
      )}
      <div className="ps-file-browser" hidden={!!git}>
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
            narrow={narrow}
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
      </div>
    </aside>
  );
}
