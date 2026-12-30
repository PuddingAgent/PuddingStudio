import { CheckOutlined, DownOutlined } from '@ant-design/icons';
import { Dropdown, Typography } from 'antd';
import React, { useCallback, useEffect, useId, useRef, useState } from 'react';
import {
  type Branch,
  type Commit,
  type DiffFile,
  type Page,
  gitUrl,
  gitError,
  readGit,
} from './gitApi';
import type { ListProps } from './GitConsoleTypes';
import { FileRows } from './GitFileRow';
import { GitEmptyState, GitListSkeleton, GitRead, Notice } from './GitRead';

// Mount keyed by the selected comparison. A manifest is filtered for visibility
// AFTER paging, whereas a history page can be shortened by the byte budget.
function usePages<T>(
  url: (offset: number, first?: T) => string,
  step: number,
  restore = 0,
) {
  const [items, setItems] = useState<T[]>([]);
  const [next, setNext] = useState<number>();
  const [request, load] = useState({ offset: 0 });
  const [warning, warn] = useState(false);
  const [loading, setLoading] = useState(true);
  const [failure, fail] = useState('');
  const endpoint = url(request.offset, request.offset ? items[0] : undefined);
  const restoreTo = useRef(restore);
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    setLoading(true);
    fail('');
    readGit<Page<T>>(endpoint, signal)
      .then((result) => {
        if (signal.aborted) return;
        if (!result.isRepository) throw new Error();
        const page = result.data;
        const offset = request.offset + (step || page.items.length);
        const more =
          page.hasMore &&
          offset > request.offset &&
          offset < (step ? 2000 : 100001);
        setItems((old) =>
          request.offset ? [...old, ...page.items] : page.items,
        );
        setNext(more ? offset : undefined);
        warn((old) => old || page.truncated);
        if (more && (offset < restoreTo.current || !page.items.length))
          load({ offset });
        else setLoading(false);
      })
      .catch((error) => {
        if (!signal.aborted) {
          fail(gitError(error));
          setLoading(false);
        }
      });
    return () => controller.abort();
  }, [endpoint, request]);
  const footer = failure ? (
    <Notice retry={() => load({ ...request })}>{failure}</Notice>
  ) : loading ? (
    <GitListSkeleton />
  ) : next != null ? (
    <button
      type="button"
      className="git-more"
      onClick={() => load({ offset: next })}
    >
      {step ? '加载更多文件' : '加载更多提交'}（已加载 {items.length} 条）
    </button>
  ) : null;
  return {
    items,
    footer,
    warning,
    empty: !items.length && !loading && !failure,
    loadedThrough: request.offset + step,
  };
}

export function ManifestList({
  scope,
  open,
  memory,
  update,
  from,
  to,
  onClose,
}: ListProps & { from?: string; to: string; onClose: () => void }) {
  const mode = from ? 'range' : 'commit';
  const { items, footer, warning, empty, loadedThrough } = usePages<DiffFile>(
    (offset) =>
      gitUrl(scope, 'diff/files', { kind: mode, from, to, offset, limit: 200 }),
    200,
    memory.manifestCount,
  );
  const target = {
    ...scope,
    mode,
    baseCommit: from,
    headCommit: to,
    siblingFiles: items.map(
      ({ path, status, originalPath, additions, deletions, binary }) => ({
        path,
        status,
        originalPath,
        additions,
        deletions,
        binary,
      }),
    ),
  } as const;
  const additions = items.reduce((sum, f) => sum + (f.additions || 0), 0);
  const deletions = items.reduce((sum, f) => sum + (f.deletions || 0), 0);
  return (
    <>
      {items.length > 0 && (
        <div className="git-count">
          已列出 {items.length} 个文件 ·{' '}
          <span data-status="A">+{additions}</span>{' '}
          <span data-status="D">−{deletions}</span>
        </div>
      )}
      {warning && (
        <div role="alert">文件清单已截断，请在本机核对超出上限的文件。</div>
      )}
      {empty && (
        <GitEmptyState
          action={
            <button type="button" onClick={onClose}>
              返回列表
            </button>
          }
        >
          没有可显示的文件差异
        </GitEmptyState>
      )}
      <FileRows
        files={items}
        target={target}
        selected={memory.selected}
        open={(file) => {
          update({
            manifestCount: loadedThrough,
          });
          open(file);
        }}
      />
      {footer}
    </>
  );
}

function ago(date: string) {
  const minutes = Math.floor((Date.now() - Date.parse(date)) / 60000);
  if (minutes < 1) return '刚刚';
  if (minutes < 60) return minutes + ' 分钟前';
  if (minutes < 1440) return Math.floor(minutes / 60) + ' 小时前';
  return new Date(date).toLocaleDateString();
}

function HistoryBranchPicker({
  items,
  branch,
  update,
}: Pick<ListProps, 'update'> & { items: Branch[]; branch?: string }) {
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState('');
  const [active, setActive] = useState(0);
  const trigger = useRef<HTMLButtonElement>(null);
  const search = useRef<HTMLInputElement>(null);
  const focusSearch = useCallback(
    (input: HTMLInputElement | null) => {
      search.current = input;
      if (open) input?.focus({ preventScroll: true });
    },
    [open],
  );
  const listId = useId();
  const current = items.find((item) => item.current)?.name;
  const selected = branch ?? current;
  const label = selected ?? '当前提交';
  const term = query.trim().toLowerCase();
  // Keep a route back to HEAD even when no local branch is checked out.
  const names = [
    current,
    ...items.filter((b) => !b.current).map((b) => b.name),
  ].filter((name) => (name ?? '当前提交').toLowerCase().includes(term));
  const activeId = names.length ? `${listId}-${active}` : undefined;
  useEffect(() => {
    if (open && activeId)
      document.getElementById(activeId)?.scrollIntoView?.({ block: 'nearest' });
  }, [open, activeId, term]);
  function filter(value: string) {
    setQuery(value);
    setActive(0);
  }
  function select(name?: string) {
    setOpen(false);
    const list = trigger.current?.closest('.git-list');
    if (list) list.scrollTop = 0;
    update({
      selected: undefined,
      historyBranch: name === current ? undefined : name,
      historyFrom: undefined,
      expanded: undefined,
      historyCount: 0,
      manifestCount: 0,
      scroll: 0,
    });
  }
  function handleKey(event: React.KeyboardEvent) {
    if (event.nativeEvent.isComposing) return;
    const { key } = event;
    if (key === 'Escape') {
      setOpen(false);
      trigger.current?.focus({ preventScroll: true });
    } else if (key === 'Enter' && names.length) {
      select(names[active]);
    } else if ((key === 'ArrowDown' || key === 'ArrowUp') && names.length) {
      const step = key === 'ArrowDown' ? 1 : -1;
      setActive((i) => (i + step + names.length) % names.length);
    } else return;
    event.preventDefault();
    event.stopPropagation();
  }
  return (
    <Dropdown
      trigger={['click']}
      open={open}
      onOpenChange={(next) => {
        if (next) filter('');
        setOpen(next);
      }}
      getPopupContainer={() => document.body}
      placement="bottomLeft"
      align={{ overflow: { shiftX: true, adjustY: true } }}
      overlayStyle={{ zIndex: 1100 }}
      destroyOnHidden
      popupRender={() => (
        <div className="ps-git git-menu git-history-menu">
          <input
            ref={focusSearch}
            role="combobox"
            aria-label="搜索分支"
            placeholder="搜索分支"
            aria-expanded={open}
            aria-controls={listId}
            aria-autocomplete="list"
            aria-activedescendant={activeId}
            value={query}
            onChange={(event) => filter(event.target.value)}
            onKeyDown={handleKey}
          />
          <div id={listId} role="listbox" aria-label="历史分支">
            {names.map((name, index) => (
              <button
                type="button"
                key={name ?? ''}
                id={`${listId}-${index}`}
                role="option"
                tabIndex={-1}
                aria-selected={name === selected}
                data-active={index === active}
                data-current={name === current}
                title={name ?? '当前提交'}
                onClick={() => select(name)}
              >
                <span className="git-ellipsis">{name ?? '当前提交'}</span>
                {name && name === current && <small>当前</small>}
                {name === selected && <CheckOutlined aria-hidden />}
              </button>
            ))}
          </div>
          {!names.length && (
            <GitEmptyState
              action={
                <button
                  type="button"
                  onClick={() => {
                    filter('');
                    search.current?.focus();
                  }}
                >
                  清空搜索
                </button>
              }
            >
              没有匹配的分支
            </GitEmptyState>
          )}
        </div>
      )}
    >
      <button
        type="button"
        ref={trigger}
        aria-label="筛选历史分支"
        aria-haspopup="listbox"
        aria-expanded={open}
        title={label}
      >
        <span className="git-ellipsis">{label}</span>
        <DownOutlined />
      </button>
    </Dropdown>
  );
}

export function HistoryList(props: ListProps) {
  const { scope, memory, update } = props;
  const restoredHead = useRef(memory.historyFrom);
  const {
    historyBranch: branch,
    historyFilter: filter = '',
    expanded,
  } = memory;
  const { items, footer, warning, empty } = usePages<Commit>(
    (offset, first) =>
      gitUrl(scope, 'history', {
        offset,
        limit: 20,
        from: first?.commit ?? restoredHead.current,
        branch: first || restoredHead.current ? undefined : branch,
      }),
    0,
    memory.historyCount,
  );
  const matches = items.filter((i) =>
    (i.subject + ' ' + i.commit)
      .toLowerCase()
      .includes(filter.toLowerCase().trim()),
  );
  const choose = (sha?: string) =>
    update({ expanded: sha, manifestCount: 0, historyCount: items.length });
  return (
    <>
      <div className="git-tools git-history-tools">
        <GitRead<Page<Branch>> url={gitUrl(scope, 'branches')}>
          {({ data }) => (
            <HistoryBranchPicker
              items={data.items}
              branch={branch}
              update={update}
            />
          )}
        </GitRead>
        <input
          type="search"
          placeholder="搜索标题或提交编号"
          aria-label="搜索提交"
          value={filter}
          onChange={(e) => update({ historyFilter: e.target.value, scroll: 0 })}
        />
      </div>
      {warning && (
        <div role="alert">部分提交未能完整读取，请继续加载或切换分支。</div>
      )}
      {empty && (
        <GitEmptyState
          action={
            <button
              type="button"
              onClick={() => update({ section: 'changes', scroll: 0 })}
            >
              查看变更
            </button>
          }
        >
          还没有可查看的提交
        </GitEmptyState>
      )}
      {!matches.length && items.length > 0 && (
        <GitEmptyState
          action={
            <button type="button" onClick={() => update({ historyFilter: '' })}>
              清空搜索
            </button>
          }
        >
          已加载的提交中没有匹配项
        </GitEmptyState>
      )}
      {matches.map(({ commit, subject, author, date }) => {
        const active = expanded === commit;
        return (
          <div key={commit} className="git-history">
            <div className="git-event" data-active={active}>
              <button
                type="button"
                title={subject}
                aria-expanded={active}
                onClick={() => choose(active ? undefined : commit)}
              >
                <span className="git-ellipsis">{subject || '无标题提交'}</span>
                <small
                  className="git-ellipsis"
                  title={new Date(date).toLocaleString()}
                >
                  {author} · {ago(date)}
                </small>
              </button>
              <Typography.Text
                code
                copyable={{
                  text: commit,
                  tooltips: ['复制完整提交编号', '已复制'],
                }}
              >
                {commit.slice(0, 8)}
              </Typography.Text>
            </div>
            {active && (
              <ManifestList
                {...props}
                to={commit}
                onClose={() => choose()}
                open={(file) => {
                  update({
                    historyCount: items.length,
                    historyFrom: items[0]?.commit,
                  });
                  props.open(file);
                }}
              />
            )}
          </div>
        );
      })}
      {footer}
    </>
  );
}
