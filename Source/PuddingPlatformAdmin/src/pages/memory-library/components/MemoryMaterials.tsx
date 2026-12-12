import * as React from 'react';
import { useEffect, useState } from 'react';
import { Button, Drawer, Input, Pagination, Spin } from 'antd';
import { InboxOutlined } from '@ant-design/icons';
import { request } from '@umijs/max';
import type { Page } from './MemoryPageTree';

type Materials = {
  total: number;
  items: { chapterId: string; createdAt: number; content: string }[];
};

export default function MemoryMaterials({
  base,
  page,
}: {
  base: string;
  page: Page;
}) {
  const [opened, setOpened] = useState(false);
  const [source, setSource] = useState(false);
  const [term, setTerm] = useState('');
  const [q, setQuery] = useState('');
  const [current, setPage] = useState(1);
  const [result, setResult] = useState<Materials>();
  const [failed, setFailed] = useState(false);
  const [attempt, retry] = useState(0);
  const numbered =
    page.kind === 'note' && /^\d{2}\.\d{2}\.\d{3,}\.\d{2} · /.test(page.title);
  useEffect(() => {
    if (!opened) return;
    let active = true;
    setFailed(false);
    setResult(undefined);
    request<Materials>(base + '/materials', {
      skipErrorHandler: true,
      params: {
        offset: (current - 1) * 20,
        q,
        noteId: source ? page.id : undefined,
      },
    })
      .then((value) => {
        if (active) setResult(value);
      })
      .catch(() => {
        if (active) setFailed(true);
      });
    return () => {
      active = false;
    };
  }, [opened, current, base, q, page.id, source, attempt]);
  const reset = (onlySource: boolean) => {
    setSource(onlySource);
    setPage(1);
    setTerm('');
    setQuery('');
  };
  return (
    <>
      <Button
        type="text"
        size="small"
        icon={<InboxOutlined />}
        onClick={() => {
          reset(numbered);
          setOpened(true);
        }}
      >
        历史素材
      </Button>
      <Drawer
        title="历史素材"
        width={520}
        open={opened}
        onClose={() => setOpened(false)}
      >
        <p>AutoDream 整理前的原文保留在这里，智能体默认不会召回。</p>
        {numbered && (
          <Button
            type="link"
            style={{ paddingInline: 0 }}
            onClick={() => reset(!source)}
          >
            {source ? '查看全部素材' : '仅看当前页原文'}
          </Button>
        )}
        <Input.Search
          placeholder="搜索原文"
          maxLength={128}
          allowClear
          value={term}
          onChange={(e) => setTerm(e.target.value)}
          onSearch={(value) => {
            setPage(1);
            setQuery(value.trim());
          }}
        />
        {failed ? (
          <p>
            暂时无法读取历史素材。
            <Button onClick={() => retry((n) => n + 1)}>重试</Button>
          </p>
        ) : !result ? (
          <Spin />
        ) : result.items.length === 0 ? (
          <p>
            {q
              ? '没有匹配的原文。'
              : source
                ? '当前页面没有关联的历史素材。'
                : '尚未归档旧记录。'}
            {q || source ? (
              <Button onClick={() => reset(false)}>查看全部素材</Button>
            ) : (
              <Button onClick={() => setOpened(false)}>返回图书馆</Button>
            )}
          </p>
        ) : (
          <>
            <p>
              {source ? '当前页来源' : '历史原文'} · {result.total} 条
            </p>
            {result.items.map((item) => (
              <details className="mn-receipt" key={item.chapterId}>
                <summary>
                  {new Date(item.createdAt).toLocaleDateString()}　
                  {item.content.slice(0, 56)}
                  {item.content.length > 56 && '…'}
                </summary>
                <pre>{item.content}</pre>
              </details>
            ))}
            <Pagination
              current={current}
              pageSize={20}
              total={result.total}
              size="small"
              hideOnSinglePage
              showSizeChanger={false}
              onChange={(n) => setPage(n)}
            />
          </>
        )}
      </Drawer>
    </>
  );
}
