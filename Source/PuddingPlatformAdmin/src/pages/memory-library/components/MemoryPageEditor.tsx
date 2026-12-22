import { errorContent } from '@/components/RecoveryMessage';
import * as React from 'react';
import { useEffect, useState } from 'react';
import {
  Alert,
  Button,
  Dropdown,
  Input,
  Popover,
  Segmented,
  Spin,
  Tooltip,
} from 'antd';
import {
  EditOutlined,
  MoreOutlined,
  PlusOutlined,
  StarFilled,
  StarOutlined,
} from '@ant-design/icons';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { request } from '@umijs/max';
import type { Page } from './MemoryPageTree';
import { isImportant } from './MemoryPageTree';
import MemoryInspector from './MemoryInspector';
import MemoryMaterials from './MemoryMaterials';

export const quiet = { skipErrorHandler: true };
export const docPath = (base: string, p: Page) =>
  base + '/document/' + p.kind + '/' + encodeURIComponent(p.id);
type Props = {
  workspaceId: string;
  agentId: string;
  base: string;
  page: Page;
  path: Page[];
  childrenList: Page[];
  pages: Map<string, Page>;
  create: boolean;
  open: (p: Page) => void;
  update: (p: Page) => void;
  add: (p: Page) => void;
  dirty: (value: boolean) => void;
  archive: (p: Page) => void;
  cancel: () => void;
};
export default function MemoryPageEditor({
  base,
  page,
  path,
  childrenList,
  create,
  open,
  update,
  add,
  dirty,
  archive,
  cancel,
  ...scope
}: Props) {
  const [doc, setDoc] = useState<Page>();
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [attempt, retry] = useState(0);
  const [view, setView] = useState(create ? '编辑' : '阅读');
  const [title, setTitle] = useState('');
  const [body, setBody] = useState('');
  const [limit, setLimit] = useState(24);
  const editing = view !== '阅读';
  const source = docPath(base, page);
  function reset(p: Page) {
    setDoc(p);
    setTitle(p.title);
    setBody(p.content || '');
    setError('');
    dirty(false);
  }
  useEffect(() => {
    if (create) return;
    let active = true;
    request<Page>(source, quiet)
      .then((p) => {
        if (active) reset(p);
      })
      .catch(() => {
        if (active) setError('这个页面暂时无法打开，可能已被更新。');
      });
    return () => {
      active = false;
    };
  }, [source, attempt, create]);
  async function save() {
    if (!title.trim()) {
      setError('请填写页面标题后再保存。');
      return;
    }
    if (busy) return;
    setBusy(true);
    try {
      const saved = await request<Page>(source + (create ? '/children' : ''), {
        ...quiet,
        method: create ? 'POST' : 'PUT',
        data: { title: title.trim(), content: body, updatedAt: doc?.updatedAt },
      });
      reset(saved);
      setView('阅读');
      update({ ...saved, parentId: create ? page.id : page.parentId });
    } catch (e) {
      setError(
        (e as { response?: { status?: number } }).response?.status === 409
          ? '此页已有新版本。请复制草稿，取消编辑后刷新，再合并修改。'
          : '保存失败，草稿仍在。请检查连接后重试。',
      );
    } finally {
      setBusy(false);
    }
  }
  async function star() {
    if (!doc || busy) return;
    setBusy(true);
    try {
      const changed = await request<Pick<Page, 'importance' | 'updatedAt'>>(
        base + '/pages/' + page.id + '/important',
        { ...quiet, method: 'PUT', data: { important: !isImportant(doc) } },
      );
      const next = { ...page, ...doc, ...changed, parentId: page.parentId };
      reset(next);
      update(next);
    } catch {
      setError('重要标记没有保存，请重试。');
    } finally {
      setBusy(false);
    }
  }
  if (!doc && !create)
    return error ? (
      <Alert
        type="error"
        message={errorContent(error)}
        action={<Button onClick={() => retry((x) => x + 1)}>重试</Button>}
      />
    ) : (
      <Spin />
    );
  const trail = create ? path : path.slice(0, -1);
  const starLabel = isImportant(page) ? '取消重要标记' : '标为重要记忆';
  const startEdit = () => {
    setView('编辑');
    setError('');
  };
  return (
    <section
      className="mn-doc"
      onKeyDown={(e) => {
        if (editing && (e.ctrlKey || e.metaKey) && e.key === 's') {
          e.preventDefault();
          void save();
        }
      }}
    >
      <div className="mn-status">
        <div className="mn-crumbs">
          {trail.slice(-2).map((p) => (
            <React.Fragment key={p.id}>
              <button type="button" title={p.title} onClick={() => open(p)}>
                {p.title}
              </button>
              <span>/</span>
            </React.Fragment>
          ))}
          <Popover
            mouseEnterDelay={0.35}
            content={
              <div className="mn-pop">
                <strong>{page.title}</strong>
                <p>
                  {new Date(page.updatedAt).toLocaleString()} 更新 ·{' '}
                  {childrenList.length} 个子页
                </p>
                <div>{doc?.content?.slice(0, 340)}</div>
              </div>
            }
          >
            <strong tabIndex={0}>{create ? '新页面' : page.title}</strong>
          </Popover>
        </div>
        {!editing && <MemoryMaterials key={base + page.id} base={base} page={page} />}
        {editing ? (
          <>
            <Segmented
              size="small"
              options={['编辑', '预览']}
              value={view}
              onChange={(v) => setView(String(v))}
            />
            <Button
              type="text"
              size="small"
              disabled={busy}
              onClick={() => {
                if (create) cancel();
                else if (doc) {
                  reset(doc);
                  setView('阅读');
                }
              }}
            >
              取消
            </Button>
            <Button type="primary" size="small" loading={busy} onClick={save}>
              保存
            </Button>
          </>
        ) : (
          <>
            {page.kind === 'note' && (
              <Tooltip title={starLabel}>
                <Button
                  type="text"
                  size="small"
                  aria-label={starLabel}
                  loading={busy}
                  onClick={star}
                  icon={
                    isImportant(page) ? (
                      <StarFilled className="mn-gold" />
                    ) : (
                      <StarOutlined />
                    )
                  }
                />
              </Tooltip>
            )}
            <Button
              type="text"
              size="small"
              icon={<EditOutlined />}
              onClick={startEdit}
            >
              编辑
            </Button>

            {['note', 'book'].includes(page.kind) && !childrenList.length && (
              <Dropdown
                trigger={['click']}
                menu={{
                  items: [{ key: 'archive', label: '归档此页', danger: true }],
                  onClick: () => archive(page),
                }}
              >
                <Button
                  type="text"
                  size="small"
                  aria-label="页面操作"
                  icon={<MoreOutlined />}
                />
              </Dropdown>
            )}
          </>
        )}
      </div>
      <div className="mn-scroll">
        <article className="mn-paper">
          {error && (
            <Alert
              message={errorContent(error)}
              type="warning"
              action={
                <Button size="small" onClick={editing ? save : star}>
                  重试
                </Button>
              }
            />
          )}
          {view === '编辑' ? (
            <>
              <Input
                className="mn-title"
                variant="borderless"
                aria-label="页面标题"
                autoFocus
                maxLength={200}
                value={title}
                placeholder="无标题"
                onChange={(e) => {
                  setTitle(e.target.value);
                  dirty(true);
                }}
              />
              <Input.TextArea
                className="mn-source"
                variant="borderless"
                autoSize={{ minRows: 16 }}
                aria-label="Markdown 正文"
                placeholder="使用 Markdown 记录内容，按 Ctrl + S 保存"
                value={body}
                onChange={(e) => {
                  setBody(e.target.value);
                  dirty(true);
                }}
              />
            </>
          ) : (
            <>
              <h1>{title || '无标题'}</h1>
              {body === title ? null : body ? (
                <div className="mn-markdown">
                  <ReactMarkdown
                    remarkPlugins={[remarkGfm]}
                    components={{
                      img: ({ alt }) => <span>{alt || '图片'}</span>,
                    }}
                  >
                    {body}
                  </ReactMarkdown>
                </div>
              ) : (
                <Button type="text" icon={<EditOutlined />} onClick={startEdit}>
                  这页还没有正文，开始写作
                </Button>
              )}
            </>
          )}
          {!editing && (
            <>
              {!!childrenList.length && (
                <section className="mn-links">
                  <h3>
                    子页面 <small>{childrenList.length}</small>
                  </h3>
                  {childrenList.slice(0, limit).map((p) => (
                    <button
                      type="button"
                      className="mn-child"
                      key={p.id}
                      onClick={() => open(p)}
                    >
                      {isImportant(p) ? (
                        <StarFilled className="mn-gold" />
                      ) : (
                        '↳'
                      )}{' '}
                      {p.title}
                    </button>
                  ))}
                  {limit < childrenList.length && (
                    <Button type="link" onClick={() => setLimit(limit + 40)}>
                      显示更多子页
                    </Button>
                  )}
                </section>
              )}
              {page.kind === 'library' && !childrenList.length && (
                <Button onClick={() => add(page)} icon={<PlusOutlined />}>
                  写第一篇笔记
                </Button>
              )}
              {page.kind !== 'library' && (
                <MemoryInspector
                  {...scope}
                  page={page}
                  base={base}
                  open={open}
                />
              )}
            </>
          )}
        </article>
      </div>
    </section>
  );
}
