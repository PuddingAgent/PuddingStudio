import { Avatar, type AvatarProps } from 'antd';
import React, { useEffect, useState } from 'react';

// <img> 无法带上登录令牌。仅为本站受保护的头像发起认证请求。
const privatePath = /^\/(?:api\/workspaces\/[^/?#\\]+\/agents\/[^/?#\\]+\/avatar|user-avatars\/[^/?#\\]+)(?:\?[^#]*)?$/;
const active = new Map<string, {
  users: number;
  image: Promise<string | undefined>;
  abort: AbortController;
}>();

function acquire(src: string, token: string) {
  const key = JSON.stringify([src, token]);
  let entry = active.get(key);
  if (!entry) {
    const abort = new AbortController();
    const image = fetch(src, {
      headers: { Authorization: `Bearer ${token}` },
      mode: 'same-origin',
      redirect: 'error',
      signal: abort.signal,
    }).then(async (response) => {
      if (!response.ok) return undefined;
      const blob = await response.blob();
      if (!/^image\/(?:png|jpeg|webp|gif)$/i.test(blob.type)) return undefined;
      return URL.createObjectURL(blob);
    }).catch(() => undefined);
    entry = { image, abort, users: 0 };
    active.set(key, entry);
  }
  entry.users++;
  const shared = entry;
  return {
    image: shared.image,
    release() {
      if (--shared.users) return;
      active.delete(key);
      shared.abort.abort();
      void shared.image.then((url) => {
        if (url) URL.revokeObjectURL(url);
      });
    },
  };
}

export function useAvatarImage(src?: string | null): string | undefined {
  const needsAuth = !!src && privatePath.test(src);
  const token = needsAuth ? localStorage.getItem('pudding_token') : null;
  const [loaded, setLoaded] = useState<{ src: string; token: string; url: string }>();
  useEffect(() => {
    if (!token || !src) return;
    let current = true;
    const handle = acquire(src, token);
    void handle.image.then((url) => {
      if (current && url) setLoaded({ src, token, url });
    });
    return () => {
      current = false;
      handle.release();
    };
  }, [src, token]);
  if (!needsAuth || !token) return src || undefined;
  return loaded && loaded.src === src && loaded.token === token ? loaded.url : undefined;
}

export function AvatarImage({ src, ...props }: Omit<AvatarProps, 'src'> & { src?: string | null }) {
  const image = useAvatarImage(src);
  return <Avatar {...props} src={image} />;
}
