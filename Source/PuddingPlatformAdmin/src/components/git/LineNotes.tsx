import { Button, Input } from 'antd';
import React, { useEffect, useMemo, useState } from 'react';
import { mergePosts, type Post, taskPosts } from '../tasks/taskPosts';
import type { Review } from './gitApi';
import type { Anchor } from './patch';

function location(review: Review, anchor: Anchor) {
  const side =
    anchor.side === 'modified'
      ? '交付稿'
      : review.previous
        ? '第 ' + review.previous.revision + ' 轮原稿'
        : '基线';
  return (
    side +
    ' 第 ' +
    anchor.start +
    (anchor.end === anchor.start ? '' : '–' + anchor.end) +
    ' 行'
  );
}

export function LineNotes({
  path,
  review,
  anchor,
}: {
  path: string;
  review: Review;
  anchor?: Anchor;
}) {
  const { workspaceId, taskId, delivery, previous, readOnly } = review;
  const api = useMemo(
    () => taskPosts(workspaceId, taskId),
    [workspaceId, taskId],
  );
  // Ordinary task posts persist the anchor across browsers. Never send a mention, code or a physical path.
  const prefix =
    '代码批注 · 第 ' +
    delivery.revision +
    ' 轮交付 · ' +
    path +
    '\n' +
    '交付编号 ' +
    delivery.deliveryId +
    (previous ? ' · 对比 ' + previous.deliveryId : '') +
    '\n';
  const [posts, setPosts] = useState<Post[]>([]);
  const [before, setBefore] = useState<number>();
  const [loading, setLoading] = useState(false);
  const [failed, setFailed] = useState(false);
  const [attempt, retry] = useState(0);
  const [cursor, page] = useState<number>();
  const [text, write] = useState('');
  const [saving, save] = useState(false);
  const [error, setError] = useState(false);
  useEffect(() => {
    let live = true;
    setLoading(true);
    setFailed(false);
    api
      .read(cursor)
      .then((result) => {
        if (!live) return;
        const notes = result.items.filter((p) => p.content?.startsWith(prefix));
        setPosts((old) => mergePosts(old, notes));
        setBefore(result.before);
      })
      .catch(() => {
        if (live) setFailed(true);
      })
      .finally(() => {
        if (live) setLoading(false);
      });
    return () => {
      live = false;
    };
  }, [api, prefix, cursor, attempt]);
  const publish = async () => {
    if (saving || !anchor || !text.trim() || readOnly) return;
    save(true);
    setError(false);
    try {
      const post = await api.publish({
        content: prefix + location(review, anchor) + '\n\n' + text.trim(),
      });
      setPosts((old) => mergePosts(old, [post]));
      write('');
    } catch {
      setError(true);
    } finally {
      save(false);
    }
  };
  return (
    <>
      {!readOnly && (
        <>
          <strong>
            {anchor
              ? location(review, anchor)
              : '在任一侧点击或拖选代码行，即可添加批注'}
          </strong>
          {anchor && (
            <>
              <Input.TextArea
                aria-label="行级批注"
                autoSize={{ minRows: 2, maxRows: 5 }}
                maxLength={2000}
                placeholder="写下建议，保存后会出现在任务讨论中"
                value={text}
                disabled={saving}
                onChange={(e) => write(e.target.value)}
              />
              <div className="ps-git-row">
                <Button
                  type="primary"
                  disabled={!text.trim()}
                  loading={saving}
                  onClick={publish}
                >
                  保存到任务讨论
                </Button>
                {error && (
                  <span role="alert">
                    未能确认批注已保存，请核对任务讨论后重试。
                  </span>
                )}
              </div>
            </>
          )}
        </>
      )}
      <details open={posts.length > 0}>
        <summary>本轮文件批注 · {posts.length}</summary>
        {posts.map((post) => (
          <article key={post.commentId}>
            <strong>
              {post.author?.displayName || '任务成员'} ·{' '}
              {new Date(post.createdAtUtc).toLocaleString()}
            </strong>
            <div style={{ whiteSpace: 'pre-wrap' }}>
              {post.content.slice(prefix.length)}
            </div>
          </article>
        ))}
        {failed ? (
          <span role="alert">
            读取讨论失败。
            <Button onClick={() => retry((n) => n + 1)}>重试</Button>
          </span>
        ) : (
          <Button
            size="small"
            loading={loading}
            onClick={() => {
              if (before) page(before);
              else {
                page(undefined);
                retry((n) => n + 1);
              }
            }}
          >
            {before ? '查找更早的批注' : '刷新批注'}
          </Button>
        )}
      </details>
    </>
  );
}
