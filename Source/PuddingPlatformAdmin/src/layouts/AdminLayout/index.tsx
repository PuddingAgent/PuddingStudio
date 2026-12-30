import { ProLayout } from '@ant-design/pro-components';
import { Outlet, history, useIntl, useLocation, useModel } from '@umijs/max';
import { Alert, Button, Spin } from 'antd';
import React from 'react';
import { PortalRedirect } from '@/components/WorkspaceAccessGuard';
import { canDevelop, workspaceRoleFor } from '@/contracts/workspaceRole';
import { listWorkspaces, type WorkspaceWithPermDto } from '@/services/domains/workspaces';
import { extractWorkspaceIdFromRoute, resolveDefaultWorkspace } from '@/utils/workspaceNavigation';
import { adminRoutes } from '../../../config/routes';
import defaultSettings from '../../../config/defaultSettings';
import AdminFrame from './AdminFrame';
import { resolveAdminMenuRoutes } from './menuIcons';

const loginPath = '/user/login';
const bootstrapPath = '/bootstrap';
const showDevTools =
  process.env.NODE_ENV === 'development' &&
  typeof window !== 'undefined' &&
  new URLSearchParams(window.location.search).has('debug');

const DevSettingDrawer = React.lazy(async () => {
  const module = await import('@ant-design/pro-components');
  return { default: module.SettingDrawer };
});

const adminMenuRoutes = resolveAdminMenuRoutes(adminRoutes);

/**
 * 管理页专用壳层。
 *
 * 该组件仅作为管理路由的异步父路由加载，避免 Chat 首载执行 ProLayout
 * 以及管理页右上角操作区的运行时代码。
 */
const AdminLayout: React.FC = () => {
  const location = useLocation();
  const { formatMessage } = useIntl();
  const { initialState, setInitialState } = useModel('@@initialState');

  return (
    <ProLayout
      {...defaultSettings}
      {...initialState?.settings}
      route={{ path: '/', routes: adminMenuRoutes }}
      location={location}
      formatMessage={formatMessage}
      menu={{ locale: true }}
      menuRender={false}
      headerRender={false}
      contentStyle={{ margin: 0, padding: 0 }}
      footerRender={false}
      bgLayoutImgList={[]}
      links={[]}
      onPageChange={() => {
        if (
          !initialState?.currentUser &&
          location.pathname !== loginPath &&
          location.pathname !== bootstrapPath
        ) {
          history.push(loginPath);
        }
      }}
    >
      <AdminFrame routes={adminMenuRoutes}>
        <Outlet />
      </AdminFrame>
      {showDevTools && (
        <React.Suspense fallback={null}>
          <DevSettingDrawer
            disableUrlParams
            enableDarkTheme
            settings={initialState?.settings}
            onSettingChange={(settings) => {
              setInitialState((previousState) => ({
                ...previousState,
                settings,
              }));
            }}
          />
        </React.Suspense>
      )}
    </ProLayout>
  );
};

// 管理路由共用的父布局，拦截浏览器刷新、旧书签与跨工作区直达。
function AdminEntry() {
  const { initialState } = useModel('@@initialState');
  const { pathname, search } = useLocation();
  const user = initialState?.currentUser;
  const [attempt, setAttempt] = React.useState(0);
  const [result, setResult] = React.useState<{
    user: typeof user;
    items?: WorkspaceWithPermDto[];
  }>();
  React.useEffect(() => {
    if (!user) return;
    let active = true;
    listWorkspaces({ skipErrorHandler: true })
      .then(items => { if (active) setResult({ user, items }); })
      .catch(() => { if (active) setResult({ user }); });
    return () => { active = false; };
  }, [user, attempt]);

  if (!user) return <AdminLayout />;
  if (!result || result.user !== user) return <Spin />;
  if (!result.items) return (
    <Alert type="error" message="无法确认工作区角色，请检查网络。"
      action={<Button onClick={() => { setResult(undefined); setAttempt(n => n + 1); }}>重试</Button>} />
  );
  const requested = extractWorkspaceIdFromRoute(pathname + search);
  const fallback = resolveDefaultWorkspace(result.items);
  const selected = result.items.find(w => w.workspaceId === requested)
    ?? result.items.find(w => w.workspaceId === fallback);
  if (selected && !canDevelop(workspaceRoleFor(selected))) {
    return <PortalRedirect workspaceId={selected.workspaceId} />;
  }
  return <AdminLayout />;
}

export default AdminEntry;
