import { request } from '@umijs/max';
import { message } from 'antd';
import { useEffect, useState } from 'react';
import { gitError, gitUrl, readGit, type Scope } from './gitApi';

export function useCanWrite(
  { workspaceId, rootId }: Scope,
  readOnly?: boolean,
) {
  const [allowed, allow] = useState<string>();
  const url = gitUrl({ workspaceId, rootId }, 'capabilities');
  useEffect(() => {
    if (readOnly || !rootId) return;
    const controller = new AbortController();
    readGit<{ canWrite: boolean }>(url, controller.signal)
      .then((result) => {
        if (!controller.signal.aborted)
          allow(result.isRepository && result.data.canWrite ? url : undefined);
      })
      .catch(() => {
        if (!controller.signal.aborted) allow(undefined);
      });
    return () => controller.abort();
  }, [url, readOnly, rootId]);
  return !readOnly && allowed === url;
}

export function useGitWrite(
  { workspaceId, rootId, worktreeId }: Scope,
  refresh: () => void,
) {
  const [busy, setBusy] = useState(false);
  const write = async (
    action: 'stage' | 'unstage' | 'commit',
    payload: { paths: string[] } | { message: string },
  ) => {
    if (busy || !rootId) return;
    setBusy(true);
    try {
      await request(gitUrl({ workspaceId }, action), {
        method: 'POST',
        data: { rootId, worktreeId, ...payload },
        skipErrorHandler: true,
      });
      if (action === 'commit') message.success('已提交暂存的改动');
      refresh();
    } catch (error) {
      message.error(gitError(error));
    } finally {
      setBusy(false);
    }
  };
  return { busy, write };
}
