import { errorContent } from '@/components/RecoveryMessage';
import * as React from 'react';
import { useEffect, useMemo, useState } from 'react';
import { request } from '@umijs/max';
import {
  Button,
  Input,
  Drawer,
  Tooltip,
  Spin,
  Empty,
  Alert,
  Modal,
  message,
} from 'antd';
import {
  MenuFoldOutlined,
  MenuUnfoldOutlined,
  SearchOutlined,
  StarOutlined,
  HistoryOutlined,
  PlusOutlined,
  FileTextOutlined,
  CodeOutlined,
} from '@ant-design/icons';
import {
  archiveAgentMemoryChapter,
  archiveAgentMemoryBook,
  ensureAgentDefaultMemoryLibrary,
  searchAgentMemoryLibrary,
} from '@/services/platform/api';
import MemoryPageTree, {
  type Page,
  isImportant,
  pagePath,
} from './components/MemoryPageTree';
import MemoryPageEditor, { quiet } from './components/MemoryPageEditor';

type Props = {
  workspaceId: string;
  agentId: string;
  initialChapterId?: string;
  toolbar: React.ReactNode;
  extras: React.ReactNode;
  onDirty: (dirty: boolean) => void;
};
type Receipt = {
  chapterId: string;
  title: string;
  content: string;
  createdAt: number;
};
type Item = { chapterId: string; snippet: string };
function Receipts({ base }: { base: string }) {
  const [items, setItems] = useState<Receipt[]>();
  const [offset, setOffset] = useState(0);
  const [failed, setFailed] = useState(false);
  const [attempt, retry] = useState(0);
  useEffect(() => {
    let active = true;
    setFailed(false);
    setItems(undefined);
    request<Receipt[]>(base + '/receipts?offset=' + offset, quiet)
      .then((r) => {
        if (active) setItems(r);
      })
      .catch(() => {
        if (active) setFailed(true);
      });
    return () => {
      active = false;
    };
  }, [offset, attempt, base]);
  return (
    <>
      <p>以下是历史终端执行记录，已从默认检索和自动整理中排除。</p>
      {failed ? (
        <Button onClick={() => retry((x) => x + 1)}>加载失败，重试</Button>
      ) : !items ? (
        <Spin />
      ) : !items.length ? (
        <Button onClick={() => retry((x) => x + 1)}>
          这里没有历史命令，刷新
        </Button>
      ) : (
        items.map((r) => (
          <details className="mn-receipt" key={r.chapterId}>
            <summary>
              {new Date(r.createdAt).toLocaleDateString()}　{r.title}
            </summary>
            <pre>{r.content}</pre>
          </details>
        ))
      )}
      {offset > 0 && (
        <Button onClick={() => setOffset(offset - 30)}>上一页</Button>
      )}
      {items?.length === 30 && (
        <Button onClick={() => setOffset(offset + 30)}>下一页</Button>
      )}
    </>
  );
}
export default function Notebook({
  workspaceId,
  agentId,
  initialChapterId,
  toolbar,
  extras,
  onDirty,
}: Props) {
  const base =
    '/api/admin/memory-notes/' +
    encodeURIComponent(workspaceId) +
    '/' +
    encodeURIComponent(agentId);
  const [outline, setOutline] = useState<Page[]>();
  const [version, reload] = useState(0);
  const [error, setError] = useState('');
  const [selected, select] = useState('');
  const [create, creating] = useState(false);
  const [expanded, expand] = useState(new Set<string>());
  const [pinned, pin] = useState(
    () =>
      window.innerWidth > 900 &&
      localStorage.getItem('memory-tree') !== 'closed',
  );
  const [drawer, show] = useState(false);
  const [logs, showLogs] = useState(false);
  const [dirty, setDirty] = useState(false);
  const [query, search] = useState('');
  const [mode, filter] = useState('全部页面');
  const [results, setResults] = useState<Item[]>([]);
  const [searchFailed, fail] = useState(false);
  const [limit, setLimit] = useState(50);
  const [pending, busy] = useState(false);
  const [retrySearch, retry] = useState(0);
  const mark = (val: boolean) => {
    setDirty(val);
    onDirty(val);
  };
  const confirmLeave = () =>
    !dirty || window.confirm('本页有未保存的修改，放弃后离开？');
  useEffect(() => {
    if (!dirty) return;
    const before = (e: BeforeUnloadEvent) => {
      e.preventDefault();
      e.returnValue = '';
    };
    window.addEventListener('beforeunload', before);
    return () => window.removeEventListener('beforeunload', before);
  }, [dirty]);
  useEffect(() => {
    let active = true;
    setError('');
    request<Page[]>(base + '/outline', quiet)
      .then((rows) => {
        if (!active) return;
        setOutline(rows);
        const roots = rows.filter((p) => p.kind === 'library');
        expand(new Set(roots.map((p) => p.id)));
        const start =
          rows.find((p) => p.kind === 'note' && p.id === initialChapterId) ||
          rows
            .filter((p) => p.kind === 'note')
            .sort(
              (a, b) =>
                Number(isImportant(b)) - Number(isImportant(a)) ||
                b.updatedAt - a.updatedAt,
            )[0] ||
          rows.find((p) => p.kind === 'book') ||
          rows[0];
        if (start) {
          select(start.id);
          expand(
            new Set([
              ...roots.map((p) => p.id),
              ...pagePath(start.id, new Map(rows.map((p) => [p.id, p])))
                .slice(0, -1)
                .map((p) => p.id),
            ]),
          );
        }
      })
      .catch(() => {
        if (active) setError('目录加载失败，请检查连接。');
      });
    return () => {
      active = false;
    };
  }, [base, version, initialChapterId]);
  const pages = useMemo(
    () => new Map((outline || []).map((p) => [p.id, p])),
    [outline],
  );
  const children = useMemo(() => {
    const groups = new Map<string, Page[]>();
    pages.forEach((p) => {
      const id = p.parentId && pages.has(p.parentId) ? p.parentId : '';
      const items = groups.get(id) || [];
      items.push(p);
      groups.set(id, items);
    });
    return groups;
  }, [pages]);
  const notes = useMemo(
    () =>
      [...pages.values()]
        .filter((p) => p.kind === 'note')
        .sort((a, b) => b.updatedAt - a.updatedAt),
    [pages],
  );
  const input = query.trim();
  useEffect(() => {
    setLimit(50);
    fail(false);
    setResults([]);
    busy(Boolean(input));
    if (!input) return;
    let active = true;
    const timer = window.setTimeout(() => {
      searchAgentMemoryLibrary(workspaceId, agentId, input, 50)
        .then((r) => {
          if (active) setResults(r);
        })
        .catch(() => {
          if (active) fail(true);
        })
        .finally(() => {
          if (active) busy(false);
        });
    }, 300);
    return () => {
      active = false;
      window.clearTimeout(timer);
    };
  }, [input, workspaceId, agentId, retrySearch, mode]);
  const snippets = new Map(results.map((p) => [p.chapterId, p.snippet]));
  const listed = input
    ? [...pages.values()].filter(
        (p) =>
          p.title.toLowerCase().includes(input.toLowerCase()) ||
          snippets.has(p.id),
      )
    : mode === '重要记忆'
    ? notes.filter(isImportant)
    : notes;
  function reveal(p: Page, asChild = false) {
    if (!confirmLeave()) return;
    mark(false);
    select(p.id);
    creating(asChild);
    show(false);
    const trail = pagePath(p.id, pages);
    expand((prev) => new Set([...prev, ...trail.map((x) => x.id)]));
  }
  function update(p: Page) {
    mark(false);
    creating(false);
    select(p.id);
    setOutline((rows) =>
      create
        ? [...(rows || []), { ...p, content: undefined }]
        : rows?.map((row) =>
            row.id === p.id ? { ...p, content: undefined } : row,
          ),
    );
    if (create) {
      filter('全部页面');
      search('');
      message.success('子页已保存');
    }
  }
  function archive(p: Page) {
    Modal.confirm({
      title: '归档这页记忆？',
      content: '归档后将从页面树和默认检索中移除，原文会保留。',
      okText: '归档',
      cancelText: '取消',
      onOk: async () => {
        try {
          if (p.kind === 'note')
            await archiveAgentMemoryChapter(workspaceId, agentId, p.id);
          else await archiveAgentMemoryBook(workspaceId, agentId, p.id);
          reload((x) => x + 1);
        } catch {
          message.error('归档失败，请刷新后重试。');
        }
      },
    });
  }
  const page = pages.get(selected);
  const side = (
    <>
      <Input
        allowClear
        variant="filled"
        size="small"
        prefix={<SearchOutlined />}
        placeholder="搜索标题和正文"
        aria-label="搜索标题和正文"
        value={query}
        onChange={(e) => search(e.target.value)}
      />
      <div className="mn-nav">
        {['全部页面', '重要记忆', '最近更新'].map((v, i) => (
          <button
            key={v}
            type="button"
            aria-pressed={!input && mode === v}
            onClick={() => {
              filter(v);
              search('');
              setLimit(50);
            }}
          >
            {
              [
                <FileTextOutlined key="all" />,
                <StarOutlined key="star" />,
                <HistoryOutlined key="recent" />,
              ][i]
            }
            {v}
            <small>
              {i === 1
                ? notes.filter(isImportant).length
                : i === 0
                ? pages.size
                : ''}
            </small>
          </button>
        ))}
      </div>
      <div className="mn-tree">
        {input || mode !== '全部页面' ? (
          <>
            {pending && <Spin size="small" />}
            {searchFailed && (
              <Button size="small" onClick={() => retry((x) => x + 1)}>
                正文搜索失败，重试
              </Button>
            )}
            {listed.slice(0, limit).map((p) => (
              <button
                type="button"
                key={p.id}
                className="mn-result"
                aria-current={p.id === selected ? 'page' : undefined}
                onClick={() => reveal(p)}
              >
                <strong>{p.title}</strong>
                <small>
                  {snippets.get(p.id) || pages.get(p.parentId || '')?.title}
                </small>
              </button>
            ))}
            {listed.length > limit && (
              <Button type="link" onClick={() => setLimit(limit + 50)}>
                显示更多
              </Button>
            )}
            {!pending && !listed.length && (
              <Empty
                image={Empty.PRESENTED_IMAGE_SIMPLE}
                description={input ? '没有匹配的页面。' : '这里还没有笔记。'}
              >
                <Button
                  onClick={() => {
                    filter('全部页面');
                    search('');
                  }}
                >
                  查看全部页面
                </Button>
              </Empty>
            )}
          </>
        ) : (
          <MemoryPageTree
            selected={selected}
            expanded={expanded}
            childrenByPage={children}
            open={reveal}
            add={(p) => reveal(p, true)}
            toggle={(id) =>
              expand((prev) => {
                const next = new Set(prev);
                if (!next.delete(id)) next.add(id);
                return next;
              })
            }
          />
        )}
      </div>
      <Button
        type="text"
        size="small"
        className="mn-log-link"
        icon={<CodeOutlined />}
        onClick={() => {
          show(false);
          showLogs(true);
        }}
      >
        历史终端记录
      </Button>
    </>
  );
  if (error)
    return (
      <Alert
        type="error"
        message={errorContent(error)}
        action={<Button onClick={() => reload((x) => x + 1)}>重试</Button>}
      />
    );
  return (
    <div className="mn-app">
      <div className="mn-bar">
        <Tooltip title={pinned ? '收起目录' : '展开目录'}>
          <Button
            size="small"
            type="text"
            aria-label="切换页面目录"
            icon={pinned ? <MenuFoldOutlined /> : <MenuUnfoldOutlined />}
            onClick={() => {
              if (
                window.innerWidth <= 900 ||
                document.querySelector('.mn-app')!.clientWidth < 680
              ) {
                show(true);
                return;
              }
              pin(!pinned);
              localStorage.setItem('memory-tree', pinned ? 'closed' : 'open');
            }}
          />
        </Tooltip>
        {toolbar}
        <span className="mn-fill" />
        {extras}
        {page && (
          <Button
            type="primary"
            size="small"
            icon={<PlusOutlined />}
            onClick={() => reveal(page, true)}
          >
            新建子页
          </Button>
        )}
      </div>
      {!outline ? (
        <Spin />
      ) : !page ? (
        <Empty description="这个智能体还没有记忆页。">
          <Button
            type="primary"
            onClick={async () => {
              try {
                await ensureAgentDefaultMemoryLibrary(workspaceId, agentId);
                reload((x) => x + 1);
              } catch {
                message.error('创建失败，请重试。');
              }
            }}
          >
            创建记忆图书馆
          </Button>
        </Empty>
      ) : (
        <div className="mn-work">
          <aside className={'mn-rail' + (pinned ? '' : ' mn-closed')}>
            <div className="mn-side">{!drawer && side}</div>
          </aside>
          <MemoryPageEditor
            key={page.id + String(create) + version}
            {...{
              workspaceId,
              agentId,
              base,
              page,
              pages,
              create,
              update,
              archive,
            }}
            open={reveal}
            dirty={mark}
            add={(p) => reveal(p, true)}
            path={pagePath(page.id, pages)}
            childrenList={children.get(page.id) || []}
            cancel={() => reveal(page)}
          />
        </div>
      )}
      <Drawer
        open={drawer}
        destroyOnHidden
        placement="left"
        width="min(86vw,320px)"
        title="页面目录"
        onClose={() => show(false)}
        styles={{ body: { padding: 0 } }}
      >
        <div className="mn-side">{drawer && side}</div>
      </Drawer>
      <Drawer
        open={logs}
        destroyOnHidden
        title="历史终端记录"
        width="min(95vw,580px)"
        onClose={() => showLogs(false)}
      >
        <Receipts base={base} />
      </Drawer>
    </div>
  );
}
