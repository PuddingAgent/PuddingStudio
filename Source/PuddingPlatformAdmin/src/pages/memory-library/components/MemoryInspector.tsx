import * as React from 'react';
import { useState, useEffect } from 'react';
import { Button, Select, Popconfirm, Spin, message } from 'antd';
import { LinkOutlined, DisconnectOutlined } from '@ant-design/icons';
import { request } from '@umijs/max';
import {
  listAgentMemorySources,
  listAgentMemoryPointers,
} from '@/services/platform/api';
import type { Page } from './MemoryPageTree';
type Edge = {
  relationId: string;
  chapterId: string;
  incoming: boolean;
  editable: boolean;
  description?: string;
};
type Links = {
  source: { sourceSessionId?: string; sourceMessageId?: string };
  edges: Edge[];
};
type Props = {
  workspaceId: string;
  agentId: string;
  base: string;
  page: Page;
  pages: Map<string, Page>;
  open: (p: Page) => void;
};
export default function MemoryInspector({
  workspaceId,
  agentId,
  base,
  page,
  pages,
  open,
}: Props) {
  const [data, setData] = useState<{
    links?: Links;
    pointers: Awaited<ReturnType<typeof listAgentMemoryPointers>>;
    sources: Awaited<ReturnType<typeof listAgentMemorySources>>;
  }>();
  const [failure, setFailure] = useState(false);
  const [adding, setAdding] = useState(false);
  const [version, refresh] = useState(0);
  const path = base + '/pages/' + page.id + '/links';
  const kind =
    page.kind === 'note'
      ? 'chapter'
      : page.kind === 'book'
      ? 'book'
      : 'tree_node';
  useEffect(() => {
    let active = true;
    setFailure(false);
    Promise.all([
      kind === 'chapter'
        ? request<Links>(path, { skipErrorHandler: true })
        : undefined,
      listAgentMemoryPointers(workspaceId, agentId, kind, page.id),
      listAgentMemorySources(workspaceId, agentId, kind, page.id),
    ])
      .then(([links, pointers, sources]) => {
        if (active) setData({ links, pointers, sources });
      })
      .catch(() => {
        if (active) setFailure(true);
      });
    return () => {
      active = false;
    };
  }, [path, version, kind, page.id, workspaceId, agentId]);
  const change = async (id: string, method: 'POST' | 'DELETE') => {
    try {
      await request(path + '/' + encodeURIComponent(id), {
        method,
        skipErrorHandler: true,
      });
      setAdding(false);
      refresh((x) => x + 1);
    } catch {
      message.error('关联未能更新，请重试。');
    }
  };
  if (failure)
    return (
      <Button onClick={() => refresh((x) => x + 1)}>
        关联读取失败，点此重试
      </Button>
    );
  if (!data) return <Spin size="small" />;
  const { links, pointers, sources } = data;
  const source = links?.source;
  return (
    <section className="mn-links">
      <div className="mn-flex">
        <h3>关联页面</h3>
        {links && (
          <Button
            size="small"
            type="text"
            icon={<LinkOutlined />}
            onClick={() => setAdding(!adding)}
          >
            {adding ? '收起' : '添加关联'}
          </Button>
        )}
      </div>
      {adding && (
        <Select
          showSearch
          autoFocus
          style={{ width: '100%' }}
          placeholder="按标题选择已有记忆"
          optionFilterProp="label"
          value={null}
          notFoundContent={
            <Button type="link" onClick={() => setAdding(false)}>
              没有匹配的记忆，返回页面
            </Button>
          }
          options={[...pages.values()]
            .filter(
              (p) =>
                p.kind === 'note' &&
                p.id !== page.id &&
                !links?.edges.some((e) => e.chapterId === p.id),
            )
            .map((p) => ({
              label:
                p.title +
                ' · ' +
                (pages.get(p.parentId || '')?.title || '笔记'),
              value: p.id,
            }))}
          onChange={(id) => change(String(id), 'POST')}
        />
      )}
      {links?.edges.map((e) => {
        const target = pages.get(e.chapterId);
        return (
          target && (
            <div className="mn-flex" key={e.relationId}>
              <button
                type="button"
                className="mn-child"
                title={e.description}
                onClick={() => open(target)}
              >
                {e.incoming ? '被引用 · ' : '关联 · '}
                {target.title}
              </button>
              {e.editable && (
                <Popconfirm
                  title="解除这两页的关联？"
                  onConfirm={() => change(e.relationId, 'DELETE')}
                >
                  <Button
                    type="text"
                    aria-label="解除关联"
                    icon={<DisconnectOutlined />}
                  />
                </Popconfirm>
              )}
            </div>
          )
        );
      })}
      {[...pointers.outgoing, ...pointers.backlinks].map((p) => {
        const target = pages.get(p.targetId);
        return target ? (
          <button
            key={p.pointerId}
            type="button"
            className="mn-child"
            onClick={() => open(target)}
          >
            {target.title}
          </button>
        ) : null;
      })}
      {(source?.sourceMessageId ||
        source?.sourceSessionId ||
        sources.length > 0) && (
        <details>
          <summary>查看来源</summary>
          {source?.sourceSessionId && <p>会话编号　{source.sourceSessionId}</p>}
          {source?.sourceMessageId && <p>消息编号　{source.sourceMessageId}</p>}
          {sources.map((s) => (
            <p key={s.sourceReferenceId}>{s.label || s.targetId}</p>
          ))}
        </details>
      )}
    </section>
  );
}
