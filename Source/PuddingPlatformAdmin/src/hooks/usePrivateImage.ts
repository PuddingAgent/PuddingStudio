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

function usePrivateImage(path?: string) {
  const token = path ? localStorage.getItem('pudding_token') : null;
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
  const url = useSyncExternalStore(
    subscribe,
    () => active.get(key)?.url,
    () => undefined,
  );
  return {
    url,
    hasToken: !!token,
    onError() {
      const entry = active.get(key);
      if (entry && url && entry.url === url) update(entry, null);
    },
    retry() {
      if (token !== localStorage.getItem('pudding_token')) {
        refreshToken();
        return;
      }
      const entry = active.get(key);
      if (!path || !token || !entry || entry.url !== null) return;
      update(entry, undefined);
      const separator = path.includes('?') ? '&' : '?';
      void download(entry, `${path}${separator}retry=${Date.now()}`, token);
    },
  };
}

export function useAvatarImage(src?: string | null): string | undefined {
  const path = src && avatarPath.test(src) ? src : undefined;
  const image = usePrivateImage(path);
  return image.hasToken ? (image.url ?? undefined) : src || undefined;
}

export function useVisionImage(src?: string) {
  const path = src && visionArtifactPath(src);
  const image = usePrivateImage(path);
  return {
    src: path ? (image.url ?? undefined) : src,
    failed: !!path && (!image.hasToken || image.url === null),
    onError: image.onError,
    retry: image.retry,
  };
}
