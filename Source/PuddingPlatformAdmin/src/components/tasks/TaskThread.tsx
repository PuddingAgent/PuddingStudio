import React, { useEffect, useState } from 'react';
import { Button } from 'antd';
import { PaperClipOutlined, DownloadOutlined } from '@ant-design/icons';
import { mergePosts, type Post, type TaskPosts } from './taskPosts';

export function usePosts(api: Pick<TaskPosts, 'read'>, enabled: boolean) {
  const [posts, setPosts] = useState<Post[]>([]);
  const [before, setBefore] = useState<number>();
  const [busy, setBusy] = useState(true);
  const [error, setError] = useState(false);
  const [rev, refresh] = React.useReducer((n) => n + 1, 0);
  const [paging, setPaging] = useState(false);
  useEffect(() => {
    if (!enabled) return;
    let live = true;
    let timer: number | undefined;
    async function read() {
      try {
        if (document.hidden && timer !== undefined) return;
        const data = await api.read();
        if (!live) return;
        setPosts((old) => mergePosts(old, data.items));
        setBefore((old) => old ?? data.before ?? 0);
        setError(false);
      } catch {
        if (live) setError(true);
      } finally {
        if (live) {
          setBusy(false);
          timer = window.setTimeout(read, 15000);
        }
      }
    }
    void read();
    return () => {
      live = false;
      window.clearTimeout(timer);
    };
  }, [api, rev, enabled]);
  const older = async () => {
    if (paging || !before) return;
    setPaging(true);
    try {
      const data = await api.read(before);
      setPosts((old) => mergePosts(old, data.items));
      setBefore(data.before || 0);
      setError(false);
    } catch {
      setError(true);
    } finally {
      setPaging(false);
    }
  };
  return {
    posts,
    busy,
    error,
    refresh,
    append: (post: Post) => setPosts((old) => mergePosts(old, [post])),
    more: before ? (
      <Button type="link" loading={paging} onClick={older}>
        加载更早的讨论
      </Button>
    ) : null,
  };
}

export function Attachment({ api, post }: { api: Pick<TaskPosts, 'file'>; post: Post }) {
  const [failed, fail] = useState(false);
  const [loading, setLoading] = useState(false);
  const [preview, show] = useState('');
  useEffect(
    () => () => {
      if (preview) URL.revokeObjectURL(preview);
    },
    [preview],
  );
  const image = /\.(png|jpe?g|webp|gif)$/i.test(post.fileName || '');
  const fetchFile = async (view: boolean) => {
    setLoading(true);
    fail(false);
    try {
      const file = await api.file(post);
      if (!(file instanceof Blob) || file.size !== post.fileSize)
        throw new Error();
      if (view) {
        show(URL.createObjectURL(file));
        return;
      }
      const url = URL.createObjectURL(file);
      const link = document.createElement('a');
      link.href = url;
      link.download = post.fileName!;
      link.click();
      window.setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch {
      fail(true);
    } finally {
      setLoading(false);
    }
  };
  return (
    <div className="ps-attached">
      <Button
        loading={loading}
        icon={<PaperClipOutlined />}
        onClick={() => void fetchFile(image)}
      >
        {post.fileName} · {Math.ceil(post.fileSize / 1024)} KB
      </Button>
      {image && (
        <Button
          type="text"
          aria-label="下载附件"
          icon={<DownloadOutlined />}
          onClick={() => void fetchFile(false)}
        />
      )}
      {preview && (
        <button
          type="button"
          className="ps-image"
          onClick={() => show('')}
          title="收起图片"
        >
          <img
            src={preview}
            alt={post.fileName}
            onError={() => {
              show('');
              fail(true);
            }}
          />
        </button>
      )}
      {failed && (
        <Button type="link" onClick={() => void fetchFile(false)}>
          附件暂时无法打开，重试下载
        </Button>
      )}
    </div>
  );
}
