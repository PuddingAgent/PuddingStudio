import { useCallback, useReducer, useSyncExternalStore } from 'react';
import { visionArtifactPath } from '../utils/visionArtifact';

const avatarPath =
  /^\/(?:api\/workspaces\/[^/?#\\]+\/agents\/[^/?#\\]+\/avatar|user-avatars\/[^/?#\\]+)(?:\?[^#]*)?$/;

// 同一登录会话内，缩略图、预览和编排节点共用下载。最后一个视图卸载时释放。
interface ImageEntry {
  listeners: Set<() => void>;
  abort: AbortController;
  url?: string | null; // undefined 加载中，null 失败
}
const active = new Map<string, ImageEntry>();

function update(entry: ImageEntry, url: ImageEntry['url']) {
  if (entry.url) URL.revokeObjectURL(entry.url);
  entry.url = url;
  for (const notify of entry.listeners) notify();
}

async function download(entry: ImageEntry, path: string, token: string) {
  const { signal } = entry.abort;
  try {
    const response = await fetch(path, {
      headers: { Authorization: `Bearer ${token}` },
      mode: 'same-origin',
      redirect: 'error',
      cache: 'no-store',
      signal,
    });
    const blob = response.ok ? await response.blob() : null;
    if (signal.aborted) return;
    const valid = blob && /^image\/(?:png|jpeg|webp|gif|bmp)$/i.test(blob.type);
    update(entry, valid ? URL.createObjectURL(blob) : null);
  } catch {
    if (!signal.aborted) update(entry, null);
  }
}

function retryPath(path: string, retryKey: number) {
  const url = new URL(path, window.location.origin);
  url.searchParams.set('retry', String(retryKey));
  return url.pathname + url.search;
}

function loginToken() {
  try {
    return localStorage.getItem('pudding_token');
  } catch {
    // 浏览器可能已禁用站点存储，按未登录处理。
    return null;
  }
}

type ImageStatus = 'idle' | 'loading' | 'loaded' | 'error';

// 普通图片直接交给浏览器。受保护的图片只有在认证下载成功后才交给 <img>。
export function useProtectedImage(src?: string | null, retryKey?: number) {
  const avatar = !!src && avatarPath.test(src);
  const source = src && (avatar ? src : visionArtifactPath(src));
  const path =
    source && retryKey !== undefined ? retryPath(source, retryKey) : source;
  const token = path ? loginToken() : null;
  const [, refreshToken] = useReducer((n: number) => n + 1, 0);
  const key = JSON.stringify([path, token]);
  const subscribe = useCallback(
    (notify: () => void) => {
      if (!path || !token) return () => {};
      let entry = active.get(key);
      if (!entry) {
        entry = { listeners: new Set(), abort: new AbortController() };
        active.set(key, entry);
        void download(entry, path, token);
      }
      entry.listeners.add(notify);
      return () => {
        entry.listeners.delete(notify);
        if (entry.listeners.size) return;
        active.delete(key);
        entry.abort.abort();
        if (entry.url) URL.revokeObjectURL(entry.url);
      };
    },
    [key, path, token],
  );
  const blobUrl = useSyncExternalStore(
    subscribe,
    () => active.get(key)?.url,
    () => undefined,
  );
  // 未登录时保留已有头像的默认回退行为，视觉图片不能退回匿名请求。
  const direct = !path || (avatar && !token);
  const url = direct ? src || undefined : (blobUrl ?? undefined);
  const status: ImageStatus = !src
    ? 'idle'
    : url
      ? 'loaded'
      : !token || blobUrl === null
        ? 'error'
        : 'loading';
  return {
    url,
    status,
    onError() {
      const entry = active.get(key);
      if (entry && url && entry.url === url) update(entry, null);
    },
    retry() {
      if (!path) return;
      if (token !== loginToken()) {
        refreshToken();
        return;
      }
      const entry = active.get(key);
      if (!token || !entry || entry.url !== null) return;
      update(entry, undefined);
      void download(entry, retryPath(path, Date.now()), token);
    },
  };
}

export function useAvatarImage(src?: string | null): string | undefined {
  return useProtectedImage(src).url;
}

export function useVisionImage(src?: string) {
  const image = useProtectedImage(src);
  return {
    src: image.url,
    failed: image.status === 'error',
    onError: image.onError,
    retry: image.retry,
  };
}
