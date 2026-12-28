import { errorContent } from '@/components/RecoveryMessage';
import { WorkspaceAccessGuard } from '@/components/WorkspaceAccessGuard';
import { history, useLocation, useModel } from '@umijs/max';
import { Alert, App, Button, Spin } from 'antd';
import React from 'react';
import {
  listWorkspaces,
  type WorkspaceWithPermDto,
} from '@/services/platform/api';
import {
  buildWorkspaceChatPath,
  buildWorkspacePath,
  getCurrentUserCacheKey,
  parseWorkspaceRouteContext,
  readRecentWorkspaceVisit,
  resolveWorkspaceAccess,
  resolveWorkspaceRedirect,
  resolveWorkspaceEntryPath,
} from '@/utils/workspaceNavigation';

const pageStyles: Record<string, React.CSSProperties> = {
  shell: {
    minHeight: '100vh',
    display: 'flex',
    alignItems: 'center',
    justifyContent: 'center',
    background: 'var(--warm-beige)',
    color: 'var(--text-primary)',
    padding: 24,
  },
  panel: {
    width: 'min(420px, 100%)',
    display: 'flex',
    flexDirection: 'column',
    alignItems: 'center',
    gap: 16,
    textAlign: 'center',
  },
  title: {
    margin: 0,
    fontSize: 18,
    fontWeight: 650,
  },
  description: {
    margin: 0,
    fontSize: 13,
    lineHeight: '20px',
    color: 'var(--text-secondary)',
  },
};

const WorkspaceEntry: React.FC = () => {
  const location = useLocation();
  const { message } = App.useApp();
  const { initialState } = useModel('@@initialState');
  const currentUser = initialState?.currentUser;
  const currentUserId = getCurrentUserCacheKey(currentUser);
  const requestedWorkspaceId = React.useMemo(
    () => parseWorkspaceRouteContext(location.search).workspaceId,
    [location.search],
  );

  const [workspaces, setWorkspaces] = React.useState<
    WorkspaceWithPermDto[] | null
  >(null);
  const [error, setError] = React.useState<string | null>(null);
  const [retryKey, setRetryKey] = React.useState(0);

  const navigateFromWorkspaces = React.useCallback(
    (items: WorkspaceWithPermDto[]) => {
      const access = resolveWorkspaceAccess(items, requestedWorkspaceId);
      if (requestedWorkspaceId && access.status === 'denied') {
        const next = resolveWorkspaceRedirect(items, buildWorkspaceChatPath(requestedWorkspaceId));
        if (next.notice) {
          message.info(next.notice);
          history.replace(next.target);
          return;
        }
      }
      if (access.status !== 'ok') {
        setWorkspaces(items);
        return;
      }
      if (requestedWorkspaceId && access.workspace) {
        history.replace(buildWorkspaceChatPath(access.workspace.workspaceId));
        return;
      }
      const recent = readRecentWorkspaceVisit(currentUserId);
      history.replace(resolveWorkspaceEntryPath(items, recent));
    },
    [currentUserId, requestedWorkspaceId, message],
  );

  React.useEffect(() => {
    let active = true;
    (async () => {
      setError(null);
      setWorkspaces(null);
      try {
        const items = await listWorkspaces({ skipErrorHandler: true });
        if (!active) return;
        navigateFromWorkspaces(items);
      } catch (e: unknown) {
        if (!active) return;
        setError(e instanceof Error ? e.message : '加载工作区失败');
      }
    })();

    return () => {
      active = false;
    };
  }, [navigateFromWorkspaces, retryKey]);

  if (workspaces !== null) {
    return (
      <main style={{ minHeight: '100vh', background: 'var(--warm-beige)' }}>
        <WorkspaceAccessGuard
          requestedWorkspaceId={requestedWorkspaceId}
          workspaces={workspaces}
          workspacesLoading={false}
          currentUser={currentUser}
          onWorkspacesRefreshed={(refreshed) => {
            navigateFromWorkspaces(refreshed);
          }}
          onSelectWorkspace={(ws) => {
            history.replace(buildWorkspaceChatPath(ws.workspaceId));
          }}
        >
          {null}
        </WorkspaceAccessGuard>
      </main>
    );
  }

  return (
    <main style={pageStyles.shell}>
      <section style={pageStyles.panel} aria-label="进入 PuddingStudio 工作台">
        {!error ? (
          <>
            <Spin />
            <h1 style={pageStyles.title}>正在进入工作台</h1>
            <p style={pageStyles.description}>正在校验工作空间权限并恢复最近会话。</p>
          </>
        ) : (
          <>
            <Alert type="error" showIcon message="无法进入工作台" description={errorContent(error)} />
            <Button type="primary" onClick={() => setRetryKey((value) => value + 1)}>
              重试
            </Button>
            <Button type="link" onClick={() => history.replace(buildWorkspacePath())}>
              查看工作区
            </Button>
          </>
        )}
      </section>
    </main>
  );
};

const WorkspaceEntryWrapper: React.FC = () => {
  const { initialState } = useModel('@@initialState');
  const { search } = useLocation();
  return (
    <App>
      <WorkspaceEntry key={JSON.stringify([getCurrentUserCacheKey(initialState?.currentUser), search])} />
    </App>
  );
};

export default WorkspaceEntryWrapper;
