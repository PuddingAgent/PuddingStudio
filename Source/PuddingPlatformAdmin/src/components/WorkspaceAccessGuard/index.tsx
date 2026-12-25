import { history, useModel } from '@umijs/max';
import { Button, Spin } from 'antd';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { flushSync } from 'react-dom';
import { outLogin } from '@/services/ant-design-pro/api';
import {
  listWorkspaces,
  type WorkspaceUserAccessLevel,
  type WorkspaceWithPermDto,
} from '@/services/platform/api';
import {
  subscribeWorkspaceAccessDenied,
  type WorkspaceAccessDeniedEventDetail,
} from '@/utils/workspaceAccessEvents';
import {
  buildWorkspaceChatPath,
  canManageWorkspaceAccess,
  canWriteWorkspaceAccess,
  clearRecentWorkspaceVisit,
  isReadOnlyWorkspaceAccess,
  resolveWorkspaceAccess,
} from '@/utils/workspaceNavigation';

const WorkspaceAccessPanel =
  process.env.NODE_ENV === 'test'
    ? (require('./WorkspaceAccessPanel')
        .default as typeof import('./WorkspaceAccessPanel').default)
    : React.lazy(() => import('./WorkspaceAccessPanel'));

export interface WorkspaceAccessGuardContext {
  workspace: WorkspaceWithPermDto;
  workspaces: WorkspaceWithPermDto[];
  accessLevel?: WorkspaceUserAccessLevel;
  isReadOnly: boolean;
  canWrite: boolean;
  canManage: boolean;
}

export interface WorkspaceAccessRevokedDetail {
  status: 'denied' | 'empty';
  workspaceId?: string;
  message?: string;
}

export interface WorkspaceAccessGuardProps {
  /** 请求访问的目标工作空间 ID；留空时自动选择默认有权限的工作空间 */
  requestedWorkspaceId?: string;
  /** 可选：由上层传入的工作空间列表，避免重复请求；未传时由组件自行加载 */
  workspaces?: WorkspaceWithPermDto[];
  /** 可选：与 workspaces 配套的加载态 */
  workspacesLoading?: boolean;
  /** 当判定无权访问、零权限或捕获 403 workspace_access_denied 时回调，供调用方立刻清空旧态 */
  onAccessRevoked?: (detail: WorkspaceAccessRevokedDetail) => void;
  /** 点击引导页中的有权限工作空间时触发；默认跳转至该工作空间对话页 */
  onSelectWorkspace?: (workspace: WorkspaceWithPermDto) => void;
  /** 点击「刷新权限」且重新拉取完成后触发 */
  onWorkspacesRefreshed?: (workspaces: WorkspaceWithPermDto[]) => void;
  /** 可选：显式指定当前登录用户，缺省从 @@initialState 读取 */
  currentUser?: { name?: string; userid?: string; access?: string };
  children:
    | React.ReactNode
    | ((context: WorkspaceAccessGuardContext) => React.ReactNode);
}

function useSafeInitialState(): {
  currentUser?: { name?: string; userid?: string; access?: string };
  setInitialState?: (updater: (prev: any) => any) => void;
} {
  try {
    if (typeof useModel === 'function') {
      const model = useModel('@@initialState') as
        | {
            initialState?: {
              currentUser?: { name?: string; userid?: string; access?: string };
            };
            setInitialState?: (updater: (prev: any) => any) => void;
          }
        | undefined;
      return {
        currentUser: model?.initialState?.currentUser,
        setInitialState: model?.setInitialState,
      };
    }
  } catch {
    // 兼容部分测试环境未挂载 @@initialState Provider
  }
  return {};
}

export const WorkspaceAccessGuard: React.FC<WorkspaceAccessGuardProps> = ({
  requestedWorkspaceId,
  workspaces: externalWorkspaces,
  workspacesLoading,
  onAccessRevoked,
  onSelectWorkspace,
  onWorkspacesRefreshed,
  currentUser: currentUserProp,
  children,
}) => {
  const { currentUser: modelUser, setInitialState } = useSafeInitialState();
  const effectiveUser = currentUserProp ?? modelUser;
  const username = effectiveUser?.name || effectiveUser?.userid;
  const isGlobalAdmin = effectiveUser?.access === 'admin';

  const isControlled = externalWorkspaces !== undefined;
  const [internalWorkspaces, setInternalWorkspaces] = useState<
    WorkspaceWithPermDto[]
  >([]);
  const [internalLoading, setInternalLoading] = useState<boolean>(!isControlled);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [refreshing, setRefreshing] = useState(false);
  const [runtimeDenied, setRuntimeDenied] =
    useState<WorkspaceAccessDeniedEventDetail | null>(null);

  const fetchWorkspaces = useCallback(
    async (isManualRefresh = false) => {
      if (isManualRefresh) {
        setRefreshing(true);
      } else if (!isControlled) {
        setInternalLoading(true);
      }
      setLoadError(null);
      try {
        const list = await listWorkspaces({ skipErrorHandler: true });
        setInternalWorkspaces(list);
        setRuntimeDenied(null);
        onWorkspacesRefreshed?.(list);
      } catch (err: unknown) {
        setLoadError(
          err instanceof Error && err.message
            ? err.message
            : '加载工作空间列表失败',
        );
      } finally {
        setInternalLoading(false);
        setRefreshing(false);
      }
    },
    [isControlled, onWorkspacesRefreshed],
  );

  useEffect(() => {
    if (!isControlled) {
      void fetchWorkspaces(false);
    }
  }, [fetchWorkspaces, isControlled]);

  // 切换目标工作空间时重置运行时 403 拦截态
  useEffect(() => {
    setRuntimeDenied(null);
  }, [requestedWorkspaceId]);

  const effectiveWorkspaces =
    isControlled && !runtimeDenied ? externalWorkspaces : internalWorkspaces;
  const effectiveLoading =
    isControlled && !runtimeDenied
      ? Boolean(workspacesLoading)
      : internalLoading;

  const resolution = useMemo(
    () => resolveWorkspaceAccess(effectiveWorkspaces, requestedWorkspaceId),
    [effectiveWorkspaces, requestedWorkspaceId],
  );

  const activeWorkspaceId =
    requestedWorkspaceId?.trim() || resolution.workspace?.workspaceId;

  // 订阅全局 403 workspace_access_denied 拦截事件
  useEffect(() => {
    return subscribeWorkspaceAccessDenied((detail) => {
      const deniedId = detail.workspaceId;
      if (
        deniedId &&
        activeWorkspaceId &&
        deniedId !== activeWorkspaceId &&
        requestedWorkspaceId?.trim() !== deniedId
      ) {
        return;
      }
      setRuntimeDenied(detail);
      onAccessRevoked?.({
        status: 'denied',
        workspaceId: deniedId ?? activeWorkspaceId,
        message: detail.message,
      });
      // 刷新当前账号最新可用工作空间列表，供引导页一键切换
      void listWorkspaces({ skipErrorHandler: true })
        .then((list) => {
          setInternalWorkspaces(list);
          onWorkspacesRefreshed?.(list);
        })
        .catch(() => {
          // 保持已有列表
        });
    });
  }, [
    activeWorkspaceId,
    onAccessRevoked,
    onWorkspacesRefreshed,
    requestedWorkspaceId,
  ]);

  const effectiveStatus: 'ok' | 'denied' | 'empty' = useMemo(() => {
    if (runtimeDenied) {
      return effectiveWorkspaces.length === 0 ? 'empty' : 'denied';
    }
    return resolution.status;
  }, [effectiveWorkspaces.length, resolution.status, runtimeDenied]);

  const lastRevokedKeyRef = useRef<string | null>(null);
  useEffect(() => {
    if (effectiveLoading || loadError) return;
    if (effectiveStatus === 'ok') {
      lastRevokedKeyRef.current = null;
      return;
    }
    const deniedId = runtimeDenied?.workspaceId ?? requestedWorkspaceId;
    const key = `${effectiveStatus}:${deniedId ?? ''}:${runtimeDenied?.message ?? ''}`;
    if (lastRevokedKeyRef.current === key) return;
    lastRevokedKeyRef.current = key;
    onAccessRevoked?.({
      status: effectiveStatus,
      workspaceId: deniedId,
      message: runtimeDenied?.message,
    });
  }, [
    effectiveLoading,
    effectiveStatus,
    loadError,
    onAccessRevoked,
    requestedWorkspaceId,
    runtimeDenied,
  ]);

  const handleSelectWorkspace = useCallback(
    (workspace: WorkspaceWithPermDto) => {
      setRuntimeDenied(null);
      if (onSelectWorkspace) {
        onSelectWorkspace(workspace);
        return;
      }
      history.replace(buildWorkspaceChatPath(workspace.workspaceId));
    },
    [onSelectWorkspace],
  );

  const handleSwitchAccount = useCallback(async () => {
    try {
      await outLogin();
    } catch {
      // 忽略登出请求异常，确保清理本地登录态
    }
    localStorage.removeItem('pudding_token');
    clearRecentWorkspaceVisit();
    if (setInitialState) {
      flushSync(() => {
        setInitialState((prev: any) => ({ ...prev, currentUser: undefined }));
      });
    }
    history.replace('/user/login');
  }, [setInitialState]);

  if (effectiveLoading) {
    return (
      <div
        role="status"
        style={{
          minHeight: 240,
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'center',
          gap: 10,
          padding: 32,
        }}
      >
        <Spin />
        <span>正在校验工作空间权限…</span>
      </div>
    );
  }

  if (loadError && effectiveWorkspaces.length === 0) {
    return (
      <div
        style={{
          minHeight: 240,
          display: 'flex',
          flexDirection: 'column',
          alignItems: 'center',
          justifyContent: 'center',
          gap: 12,
          padding: 32,
        }}
      >
        <span>{loadError}</span>
        <Button type="primary" onClick={() => void fetchWorkspaces(true)}>
          重试
        </Button>
      </div>
    );
  }

  if (effectiveStatus !== 'ok' || !resolution.workspace) {
    const deniedId = runtimeDenied?.workspaceId ?? requestedWorkspaceId;
    const accessibleList = runtimeDenied
      ? effectiveWorkspaces.filter((w) => w.workspaceId !== deniedId)
      : resolution.availableWorkspaces;
    const mode = accessibleList.length === 0 ? 'empty' : 'denied';
    return (
      <React.Suspense
        fallback={
          <div style={{ padding: 32, textAlign: 'center' }}>
            <Spin />
          </div>
        }
      >
        <WorkspaceAccessPanel
          mode={mode}
          requestedWorkspaceId={deniedId}
          deniedMessage={runtimeDenied?.message}
          availableWorkspaces={accessibleList}
          username={username}
          refreshing={refreshing}
          onRefresh={() => void fetchWorkspaces(true)}
          onSelectWorkspace={handleSelectWorkspace}
          onSwitchAccount={() => void handleSwitchAccount()}
        />
      </React.Suspense>
    );
  }

  const workspace = resolution.workspace;
  const accessLevel = workspace.currentUserAccessLevel;
  const context: WorkspaceAccessGuardContext = {
    workspace,
    workspaces: effectiveWorkspaces,
    accessLevel,
    isReadOnly: isReadOnlyWorkspaceAccess(accessLevel),
    canWrite: canWriteWorkspaceAccess(accessLevel),
    canManage: canManageWorkspaceAccess(accessLevel, isGlobalAdmin),
  };

  return (
    <>
      {typeof children === 'function' ? children(context) : children}
    </>
  );
};

export default WorkspaceAccessGuard;
