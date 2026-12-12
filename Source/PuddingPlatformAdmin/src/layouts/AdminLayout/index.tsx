import { ProLayout } from '@ant-design/pro-components';
import { Outlet, history, useIntl, useLocation, useModel } from '@umijs/max';
import React from 'react';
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

export default AdminLayout;
