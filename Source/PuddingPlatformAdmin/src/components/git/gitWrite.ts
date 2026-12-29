import { request } from '@umijs/max';
import { message } from 'antd';
import { useEffect, useState } from 'react';
import {
  type Capabilities,
  type GitResponse,
  gitError,
  gitUrl,
  readGit,
  type Scope,
  type WorktreeOverview,
  type WorktreeReclaimPreview,
  type WorktreeRemoveResult,
} from './gitApi';

export type ResolvedCapabilities = {
  canRead: boolean;
  canViewPhysicalPath: boolean;
  canWrite: boolean;
  canManage: boolean;
  loaded: boolean;
};

const emptyCaps: ResolvedCapabilities = {
  canRead: false,
  canViewPhysicalPath: false,
  canWrite: false,
  canManage: false,
  loaded: false,
};

export function useCapabilities(
  { workspaceId, rootId }: Scope,
  readOnly?: boolean,
): ResolvedCapabilities {
  const [state, setState] = useState<{
    url?: string;
    caps: ResolvedCapabilities;
  }>({ caps: emptyCaps });
  const url = gitUrl({ workspaceId, rootId }, 'capabilities');
  useEffect(() => {
    if (readOnly || !rootId) return;
    const controller = new AbortController();
    readGit<Capabilities>(url, controller.signal)
      .then((result) => {
        if (controller.signal.aborted) return;
        const ok = result.isRepository;
        setState({
          url,
          caps: {
            canRead: ok && result.data.canRead !== false,
            canViewPhysicalPath: ok && !!result.data.canViewPhysicalPath,
            canWrite: ok && !!result.data.canWrite,
            canManage: ok && !!result.data.canManage,
            loaded: true,
          },
        });
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setState({ url, caps: { ...emptyCaps, loaded: true } });
        }
      });
    return () => controller.abort();
  }, [url, readOnly, rootId]);

  if (readOnly) {
    return { ...emptyCaps, canRead: true, loaded: true };
  }
  if (state.url !== url) return emptyCaps;
  return state.caps;
}

export function useCanWrite(scope: Scope, readOnly?: boolean) {
  return useCapabilities(scope, readOnly).canWrite;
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
    } catch (caught) {
      message.error(gitError(caught));
    } finally {
      setBusy(false);
    }
  };
  return { busy, write };
}

export async function createBranchApi(
  scope: Scope & { rootId: string },
  payload: { name: string; startPoint?: string; checkout?: boolean },
) {
  const data: Record<string, unknown> = {
    rootId: scope.rootId,
    name: payload.name,
    checkout: !!payload.checkout,
  };
  if (scope.worktreeId) data.worktreeId = scope.worktreeId;
  if (payload.startPoint) data.startPoint = payload.startPoint;
  return request<GitResponse<unknown>>(
    gitUrl({ workspaceId: scope.workspaceId }, 'branches'),
    { method: 'POST', data, skipErrorHandler: true },
  );
}

export async function switchBranchApi(
  scope: Scope & { rootId: string },
  name: string,
) {
  const data: Record<string, unknown> = { rootId: scope.rootId, name };
  if (scope.worktreeId) data.worktreeId = scope.worktreeId;
  return request<GitResponse<unknown>>(
    gitUrl({ workspaceId: scope.workspaceId }, 'branches/switch'),
    { method: 'POST', data, skipErrorHandler: true },
  );
}

export async function deleteBranchApi(
  scope: Scope & { rootId: string },
  name: string,
) {
  return request<GitResponse<unknown>>(
    gitUrl(scope, 'branches/' + encodeURIComponent(name)),
    { method: 'DELETE', skipErrorHandler: true },
  );
}

export async function createRemoteApi(
  scope: Scope & { rootId: string },
  payload: { name: string; url: string; pushUrl?: string },
) {
  const data: Record<string, unknown> = {
    rootId: scope.rootId,
    name: payload.name,
    url: payload.url,
  };
  if (scope.worktreeId) data.worktreeId = scope.worktreeId;
  if (payload.pushUrl) data.pushUrl = payload.pushUrl;
  return request<GitResponse<unknown>>(
    gitUrl({ workspaceId: scope.workspaceId }, 'remotes'),
    { method: 'POST', data, skipErrorHandler: true },
  );
}

export async function updateRemoteApi(
  scope: Scope & { rootId: string },
  payload: { name: string; url: string; pushUrl?: string },
) {
  const data: Record<string, unknown> = {
    rootId: scope.rootId,
    name: payload.name,
    url: payload.url,
  };
  if (scope.worktreeId) data.worktreeId = scope.worktreeId;
  if (payload.pushUrl) data.pushUrl = payload.pushUrl;
  return request<GitResponse<unknown>>(
    gitUrl({ workspaceId: scope.workspaceId }, 'remotes'),
    { method: 'PATCH', data, skipErrorHandler: true },
  );
}

export async function deleteRemoteApi(
  scope: Scope & { rootId: string },
  name: string,
) {
  return request<GitResponse<unknown>>(gitUrl(scope, 'remotes', { name }), {
    method: 'DELETE',
    skipErrorHandler: true,
  });
}

export async function createWorktreeApi(
  scope: { workspaceId: string; rootId: string },
  payload: {
    name: string;
    branch: string;
    createBranch: boolean;
    baseRef?: string;
    purpose?: string;
    taskId?: string;
  },
) {
  const data: Record<string, unknown> = {
    rootId: scope.rootId,
    name: payload.name,
    branch: payload.branch,
    createBranch: payload.createBranch,
  };
  if (payload.baseRef) data.baseRef = payload.baseRef;
  if (payload.purpose) data.purpose = payload.purpose;
  if (payload.taskId) data.taskId = payload.taskId;
  return request<GitResponse<WorktreeOverview>>(
    gitUrl({ workspaceId: scope.workspaceId }, 'worktrees'),
    { method: 'POST', data, skipErrorHandler: true },
  );
}

export async function releaseWorktreeApi(
  scope: { workspaceId: string; rootId: string },
  worktreeId: string,
  accepted: boolean,
) {
  return request<GitResponse<WorktreeOverview>>(
    gitUrl(
      { workspaceId: scope.workspaceId },
      'worktrees/' + encodeURIComponent(worktreeId) + '/release',
    ),
    {
      method: 'POST',
      data: { rootId: scope.rootId, accepted },
      skipErrorHandler: true,
    },
  );
}

export async function previewReclaimWorktreesApi(
  scope: { workspaceId: string; rootId: string },
  payload: {
    worktreeIds?: string[];
    includeBuildOutputs?: boolean;
    idleDays?: number;
  } = {},
) {
  const data: Record<string, unknown> = {
    rootId: scope.rootId,
    includeBuildOutputs: !!payload.includeBuildOutputs,
    idleDays: payload.idleDays ?? 0,
  };
  if (payload.worktreeIds && payload.worktreeIds.length > 0) {
    data.worktreeIds = payload.worktreeIds;
  }
  return request<GitResponse<WorktreeReclaimPreview>>(
    gitUrl({ workspaceId: scope.workspaceId }, 'worktrees/reclaim/preview'),
    { method: 'POST', data, skipErrorHandler: true },
  );
}

export async function deleteWorktreeApi(
  scope: { workspaceId: string; rootId: string },
  worktreeId: string,
  confirmToken: string,
  includeBuildOutputs = false,
) {
  return request<GitResponse<WorktreeRemoveResult>>(
    gitUrl(
      { workspaceId: scope.workspaceId, rootId: scope.rootId },
      'worktrees/' + encodeURIComponent(worktreeId),
      {
        confirmToken,
        includeBuildOutputs: includeBuildOutputs ? 'true' : undefined,
      },
    ),
    { method: 'DELETE', skipErrorHandler: true },
  );
}
