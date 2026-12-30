import { history, useModel } from '@umijs/max';
import { Button, Spin } from 'antd';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { flushSync } from 'react-dom';
import { canDevelop, roleAccessLevel, workspaceRoleFor } from '@/contracts/workspaceRole';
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
  buildPortalPath,
  workspaceLandingPath,
  canManageWorkspaceAccess,
  canWriteWorkspaceAccess,
  clearRecentWorkspaceVisit,
  getCurrentUserCacheKey,
  isReadOnlyWorkspaceAccess,
  readRecentWorkspaceVisit,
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
  /** 研发入口在挂载业务子树之前分流到反馈门户。 */
  developmentOnly?: boolean;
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

export const WorkspaceAccessGuard: React.FC<WorkspaceAccessGuardProps> = (props) => {
  const { initialState, setInitialState } = useModel('@@initialState');
  const currentUser = props.currentUser ?? initialState?.currentUser;
  const handleSwitchAccount = useCallback(async () => {
    try {
      await outLogin();
    } catch {
      // 登出请求失败时仍要清理本地登录态。
    }
    localStorage.removeItem('pudding_token');
    clearRecentWorkspaceVisit();
    flushSync(() => {
      setInitialState((prev) => ({ ...prev, currentUser: undefined }));
    });
    history.replace('/user/login');
  }, [setInitialState]);

  // 切号时同步卸载旧内容和权限列表，旧账号的在途请求只能更新已卸载的实例。
  return (
    <WorkspaceAccessScope
      key={JSON.stringify([getCurrentUserCacheKey(currentUser), props.requestedWorkspaceId])}
      {...props}
      currentUser={currentUser}
      onSwitchAccount={handleSwitchAccount}
    />
  );
};

const WorkspaceAccessScope: React.FC<WorkspaceAccessGuardProps & {
  onSwitchAccount: () => void;
}> = ({
  requestedWorkspaceId,
  developmentOnly,
  workspaces: externalWorkspaces,
  workspacesLoading,
  onAccessRevoked,
  onSelectWorkspace,
  onWorkspacesRefreshed,
  currentUser: effectiveUser,
  onSwitchAccount,
  children,
}) => {
  const currentUserId = getCurrentUserCacheKey(effectiveUser);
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

  const revision = useRef(0);
  useEffect(() => () => { revision.current++; }, []);

  const fetchWorkspaces = useCallback(
    async (isManualRefresh = false) => {
      const request = ++revision.current;
      if (isManualRefresh) {
        setRefreshing(true);
      } else if (!isControlled) {
        setInternalLoading(true);
      }
      setLoadError(null);
      try {
        const list = await listWorkspaces({ skipErrorHandler: true });
        if (request !== revision.current) return;
        setInternalWorkspaces(list);
        setRuntimeDenied(null);
        onWorkspacesRefreshed?.(list);
      } catch {
        if (request === revision.current) setLoadError('无法加载工作空间，请检查连接后重试。');
      } finally {
        if (request === revision.current) {
          setInternalLoading(false);
          setRefreshing(false);
        }
      }
    },
    [isControlled, onWorkspacesRefreshed],
  );

  useEffect(() => {
    if (!isControlled) {
      void fetchWorkspaces(false);
    }
  }, [fetchWorkspaces, isControlled]);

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

  const refreshingDenied = useRef(false);
  // 订阅全局 403 workspace_access_denied 拦截事件
  useEffect(() => {
    return subscribeWorkspaceAccessDenied((detail) => {
      if (runtimeDenied || effectiveLoading || !activeWorkspaceId) return false;
      if (detail.workspaceId && detail.workspaceId !== activeWorkspaceId) return false;
      setRuntimeDenied({ ...detail, workspaceId: activeWorkspaceId });
      if (refreshingDenied.current) return true;
      refreshingDenied.current = true;
      const request = ++revision.current;
      setInternalWorkspaces(effectiveWorkspaces);
      // 旧列表即使仍含被撤权的工作空间也不能恢复子页面，只有用户手动刷新才重新放行。
      void listWorkspaces({ skipErrorHandler: true })
        .then((list) => {
          if (request === revision.current) setInternalWorkspaces(list);
        })
        .catch(() => {
          // 列表刷新失败时仍可使用面板上的刷新和切换账号入口。
        })
        .finally(() => {
          refreshingDenied.current = false;
        });
      return true;
    });
  }, [
    activeWorkspaceId,
    effectiveLoading,
    effectiveWorkspaces,
    runtimeDenied,
  ]);

  const deniedId = runtimeDenied?.workspaceId ?? requestedWorkspaceId;
  const accessibleList = runtimeDenied
    ? resolution.availableWorkspaces.filter((w) => w.workspaceId !== deniedId)
    : resolution.availableWorkspaces;
  const effectiveStatus = runtimeDenied
    ? (accessibleList.length ? 'denied' : 'empty')
    : resolution.status;

  const lastRevokedKeyRef = useRef<string | null>(null);
  useEffect(() => {
    if (effectiveLoading || loadError) return;
    if (effectiveStatus === 'ok') {
      lastRevokedKeyRef.current = null;
      return;
    }
    const key = `${effectiveStatus}:${deniedId ?? ''}:${runtimeDenied?.message ?? ''}`;
    if (lastRevokedKeyRef.current === key) return;
    lastRevokedKeyRef.current = key;
    const recent = readRecentWorkspaceVisit(currentUserId);
    if (recent && (effectiveStatus === 'empty' || recent.workspaceId === deniedId)) {
      clearRecentWorkspaceVisit();
    }
    onAccessRevoked?.({
      status: effectiveStatus,
      workspaceId: deniedId,
      message: runtimeDenied?.message,
    });
  }, [
    currentUserId,
    effectiveLoading,
    effectiveStatus,
    loadError,
    onAccessRevoked,
    requestedWorkspaceId,
    runtimeDenied,
  ]);

  const handleSelectWorkspace = useCallback(
    (workspace: WorkspaceWithPermDto) => {
      if (onSelectWorkspace) {
        onSelectWorkspace(workspace);
        return;
      }
      history.replace(workspaceLandingPath(workspace));
    },
    [onSelectWorkspace],
  );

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
          onSwitchAccount={onSwitchAccount}
        />
      </React.Suspense>
    );
  }

  const workspace = resolution.workspace;
  const role = workspaceRoleFor(workspace);
  if (developmentOnly && !canDevelop(role)) {
    return <PortalRedirect workspaceId={workspace.workspaceId} />;
  }
  const accessLevel = workspace.currentUserRole?.trim() ? roleAccessLevel(role) : workspace.currentUserAccessLevel;
  const context: WorkspaceAccessGuardContext = {
    workspace,
    workspaces: effectiveWorkspaces,
    accessLevel,
    isReadOnly: isReadOnlyWorkspaceAccess(accessLevel),
    canWrite: canWriteWorkspaceAccess(accessLevel),
    canManage: workspace.currentUserRole?.trim() ? role === 'manager' : canManageWorkspaceAccess(accessLevel, isGlobalAdmin),
  };

  return (
    <>
      {typeof children === 'function' ? children(context) : children}
    </>
  );
};

export function PortalRedirect({ workspaceId }: { workspaceId: string }) {
  useEffect(() => {
    history.replace(buildPortalPath(workspaceId));
  }, [workspaceId]);
  return <Spin />;
}

export default WorkspaceAccessGuard;
